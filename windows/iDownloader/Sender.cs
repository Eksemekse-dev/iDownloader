using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text;

namespace iDownloader;

public enum PackMode { Off, Fast, Strong, Max }

public record TransferStats(
    long RawBytes, long WireBytes, long TotalBytes,
    double RawSpeed, double WireSpeed, TimeSpan Elapsed, TimeSpan? Eta);

public sealed class Sender
{
    public int Streams { get; init; } = 4;
    public int ChunkSize { get; init; } = Proto.DefaultChunk;
    public PackMode Pack { get; init; } = PackMode.Strong;

    public async Task SendAsync(
        string path,
        Func<CancellationToken, Task<Socket>> connect,
        IProgress<TransferStats> progress,
        CancellationToken ct)
    {
        long size = new FileInfo(path).Length;
        if (size == 0) throw new IOException("Plik jest pusty.");
        uint chunks = (uint)((size + ChunkSize - 1) / ChunkSize);
        byte[] session = Guid.NewGuid().ToByteArray();

        var sockets = new List<Socket>();
        using var reg = ct.Register(() =>
        {
            lock (sockets)
                foreach (var s in sockets) { try { s.Dispose(); } catch { } }
        });

        async Task<Socket> OpenAsync()
        {
            var s = await connect(ct);
            lock (sockets) sockets.Add(s);
            return s;
        }

        byte[] Hello(byte role)
        {
            var h = new byte[Proto.HelloSize];
            Proto.Magic.CopyTo(h, 0);
            h[4] = role;
            session.CopyTo(h, 5);
            return h;
        }

        try
        {
            // 1) połączenie kontrolne + metadane pliku
            var control = await OpenAsync();
            var name = Encoding.UTF8.GetBytes(Path.GetFileName(path));
            var meta = new byte[Proto.HelloSize + 2 + name.Length + 16];
            Hello(Proto.RoleControl).CopyTo(meta, 0);
            int o = Proto.HelloSize;
            BinaryPrimitives.WriteUInt16LittleEndian(meta.AsSpan(o), (ushort)name.Length); o += 2;
            name.CopyTo(meta, o); o += name.Length;
            BinaryPrimitives.WriteUInt64LittleEndian(meta.AsSpan(o), (ulong)size); o += 8;
            BinaryPrimitives.WriteUInt32LittleEndian(meta.AsSpan(o), (uint)ChunkSize); o += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(meta.AsSpan(o), chunks);
            await Proto.SendAllAsync(control, meta, ct);

            var status = new byte[1];
            await Proto.ReadExactAsync(control, status, ct);
            if (status[0] != 0)
                throw new IOException(status[0] switch
                {
                    1 => "iPhone jest zajęty innym transferem.",
                    2 => "Za mało wolnego miejsca na iPhonie.",
                    _ => "iPhone odrzucił transfer (błędne dane).",
                });

            // 2) strumienie danych
            var level = Pack switch
            {
                PackMode.Fast => CompressionLevel.Fastest,
                PackMode.Strong => CompressionLevel.Optimal,
                PackMode.Max => CompressionLevel.SmallestSize,
                _ => CompressionLevel.NoCompression,
            };
            bool packing = Pack != PackMode.Off;

            long next = -1, raw = 0, wire = 0;
            int skipPacking = 0; // ile kolejnych kawałków wysłać bez próby kompresji (dane nieściśliwe)
            int poorStreak = 0;

            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var clock = Stopwatch.StartNew();

            async Task Worker()
            {
                var sock = await OpenAsync();
                await Proto.SendAllAsync(sock, Hello(Proto.RoleData), ct);

                // bufor ramki: nagłówek + miejsce na najgorszy przypadek wyjścia deflate
                var frame = new byte[Proto.FrameHeader + ChunkSize + ChunkSize / 8 + 1024];
                var rawBuf = new byte[ChunkSize];

                while (true)
                {
                    long idx = Interlocked.Increment(ref next);
                    if (idx >= chunks) break;
                    ct.ThrowIfCancellationRequested();

                    long off = idx * ChunkSize;
                    int len = (int)Math.Min(ChunkSize, size - off);
                    int got = 0;
                    while (got < len)
                    {
                        int n = RandomAccess.Read(file, rawBuf.AsSpan(got, len - got), off + got);
                        if (n == 0) throw new IOException("Plik zmienił się w trakcie wysyłania.");
                        got += n;
                    }

                    byte flags = 0;
                    int payLen = len;
                    bool tryPack = packing;
                    if (packing && Volatile.Read(ref skipPacking) > 0)
                    {
                        Interlocked.Decrement(ref skipPacking);
                        tryPack = false;
                    }

                    if (tryPack)
                    {
                        using var ms = new MemoryStream(frame, Proto.FrameHeader, frame.Length - Proto.FrameHeader, writable: true);
                        using (var ds = new DeflateStream(ms, level, leaveOpen: true))
                            ds.Write(rawBuf, 0, len);
                        int packed = (int)ms.Position;

                        if (packed < len * 0.95)
                        {
                            flags = Proto.FlagDeflate;
                            payLen = packed;
                            Volatile.Write(ref poorStreak, 0);
                        }
                        else if (Interlocked.Increment(ref poorStreak) >= 3)
                        {
                            // dane wyglądają na już skompresowane — przez jakiś czas nie marnujemy CPU
                            Volatile.Write(ref skipPacking, 48);
                            Volatile.Write(ref poorStreak, 0);
                        }
                    }
                    if (flags == 0)
                        rawBuf.AsSpan(0, len).CopyTo(frame.AsSpan(Proto.FrameHeader));

                    BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0), (uint)idx);
                    frame[4] = flags;
                    BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(5), (uint)len);
                    BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(9), (uint)payLen);
                    await Proto.SendAllAsync(sock, frame.AsMemory(0, Proto.FrameHeader + payLen), ct);

                    Interlocked.Add(ref raw, len);
                    Interlocked.Add(ref wire, Proto.FrameHeader + payLen);
                }

                var end = new byte[Proto.FrameHeader];
                BinaryPrimitives.WriteUInt32LittleEndian(end, Proto.EndIndex);
                await Proto.SendAllAsync(sock, end, ct);
            }

            // 3) raportowanie postępu
            using var repCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            TransferStats Snapshot(ref long lastRaw, ref long lastWire, ref TimeSpan lastT, ref double smRaw, ref double smWire)
            {
                var t = clock.Elapsed;
                long r = Interlocked.Read(ref raw), w = Interlocked.Read(ref wire);
                double dt = Math.Max((t - lastT).TotalSeconds, 0.001);
                double ir = (r - lastRaw) / dt, iw = (w - lastWire) / dt;
                smRaw = smRaw == 0 ? ir : smRaw * 0.8 + ir * 0.2;
                smWire = smWire == 0 ? iw : smWire * 0.8 + iw * 0.2;
                lastRaw = r; lastWire = w; lastT = t;
                TimeSpan? eta = smRaw > 1 ? TimeSpan.FromSeconds((size - r) / smRaw) : null;
                return new TransferStats(r, w, size, smRaw, smWire, t, eta);
            }

            var reporter = Task.Run(async () =>
            {
                long lr = 0, lw = 0; var lt = TimeSpan.Zero; double sr = 0, sw = 0;
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
                try
                {
                    while (await timer.WaitForNextTickAsync(repCts.Token))
                        progress.Report(Snapshot(ref lr, ref lw, ref lt, ref sr, ref sw));
                }
                catch (OperationCanceledException) { }
            });

            try
            {
                await Task.WhenAll(Enumerable.Range(0, Math.Max(1, Streams)).Select(_ => Task.Run(Worker, ct)));

                // 4) czekamy aż iPhone potwierdzi zapis całego pliku
                var done = new byte[9];
                await Proto.ReadExactAsync(control, done, ct);
                if (done[0] != 1) throw new IOException("iPhone nie potwierdził odbioru pliku.");
            }
            finally
            {
                repCts.Cancel();
                await reporter;
            }

            long fr = Interlocked.Read(ref raw), fw = Interlocked.Read(ref wire);
            var total = clock.Elapsed;
            progress.Report(new TransferStats(fr, fw, size, fr / Math.Max(total.TotalSeconds, 0.001),
                fw / Math.Max(total.TotalSeconds, 0.001), total, TimeSpan.Zero));
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        finally
        {
            lock (sockets)
                foreach (var s in sockets) { try { s.Dispose(); } catch { } }
        }
    }
}
