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

    static byte[] BuildManifest(IReadOnlyList<FileItem> files)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        foreach (var f in files)
        {
            var p = Encoding.UTF8.GetBytes(f.RelPath);
            if (p.Length == 0 || p.Length > ushort.MaxValue)
                throw new IOException($"Zbyt długa ścieżka: {f.RelPath}");
            w.Write((ushort)p.Length);
            w.Write(p);
            w.Write((ulong)f.Size);
        }
        w.Flush();
        return ms.ToArray();
    }

    /// <summary>Wysyła całą paczkę plików. Zwraca nazwę folderu (z datą), który utworzył iPhone.</summary>
    public async Task<string> SendAsync(
        IReadOnlyList<FileItem> files,
        Func<CancellationToken, Task<Socket>> connect,
        IProgress<TransferStats> progress,
        CancellationToken ct)
    {
        if (files.Count == 0) throw new IOException("Nie wybrano żadnych plików.");

        long size = files.Sum(f => f.Size);

        // pliki niepuste, w kolejności; każdy zajmuje kolejne numery kawałków
        var dataFiles = files.Where(f => f.Size > 0).ToArray();
        var starts = new long[dataFiles.Length];
        long chunks = 0;
        for (int i = 0; i < dataFiles.Length; i++)
        {
            starts[i] = chunks;
            chunks += (dataFiles[i].Size + ChunkSize - 1) / ChunkSize;
        }
        if (chunks >= Proto.EndIndex) throw new IOException("Zbyt duża paczka.");

        FileItem Locate(long idx, out long local)
        {
            int i = Array.BinarySearch(starts, idx);
            if (i < 0) i = ~i - 1;
            local = idx - starts[i];
            return dataFiles[i];
        }

        byte[] manifest = BuildManifest(files);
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
            // 1) połączenie kontrolne + nagłówek paczki + manifest
            var control = await OpenAsync();
            var head = new byte[Proto.HelloSize + 4 + 4 + 4 + 8 + 4];
            Hello(Proto.RoleControl).CopyTo(head, 0);
            int o = Proto.HelloSize;
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(o), (uint)files.Count); o += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(o), (uint)ChunkSize); o += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(o), (uint)chunks); o += 4;
            BinaryPrimitives.WriteUInt64LittleEndian(head.AsSpan(o), (ulong)size); o += 8;
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(o), (uint)manifest.Length);
            await Proto.SendAllAsync(control, head, ct);
            await Proto.SendAllAsync(control, manifest, ct);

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

                    var fi = Locate(idx, out long local);
                    long off = local * ChunkSize;
                    int len = (int)Math.Min(ChunkSize, fi.Size - off);

                    try
                    {
                        using var h = File.OpenHandle(fi.FullPath, FileMode.Open, FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete);
                        int got = 0;
                        while (got < len)
                        {
                            int n = RandomAccess.Read(h, rawBuf.AsSpan(got, len - got), off + got);
                            if (n == 0) throw new IOException("plik zmienił się w trakcie wysyłania");
                            got += n;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new IOException($"Nie mogę odczytać pliku „{fi.RelPath}”: {ex.Message}");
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

            string folderName;
            try
            {
                int workers = (int)Math.Min(Math.Max(1, Streams), Math.Max(1, chunks));
                if (chunks > 0)
                    await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Task.Run(Worker, ct)));

                // 4) czekamy aż iPhone potwierdzi zapis całej paczki i poda nazwę folderu
                var done = new byte[9 + 2];
                await Proto.ReadExactAsync(control, done, ct);
                if (done[0] != 1) throw new IOException("iPhone nie potwierdził odbioru plików.");
                int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(done.AsSpan(9));
                var nameBytes = new byte[nameLen];
                if (nameLen > 0) await Proto.ReadExactAsync(control, nameBytes, ct);
                folderName = Encoding.UTF8.GetString(nameBytes);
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
            return folderName;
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
