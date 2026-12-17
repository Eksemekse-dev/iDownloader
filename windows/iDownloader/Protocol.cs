using System.Net.Sockets;

namespace iDownloader;

/// <summary>
/// Protokół iDownloader (wszystkie liczby little-endian).
///
/// Każde połączenie zaczyna się od "hello" (21 B):
///   "IDL1" | rola (0 = kontrolne, 1 = dane) | id sesji (16 B)
///
/// Połączenie kontrolne dodatkowo wysyła:
///   u16 długość nazwy | nazwa UTF-8 | u64 rozmiar pliku | u32 rozmiar kawałka | u32 liczba kawałków
/// iPhone odpowiada 1 bajtem statusu: 0 = OK, 1 = zajęty, 2 = brak miejsca, 3 = błędne dane.
/// Po odebraniu całego pliku iPhone wysyła na połączeniu kontrolnym: 0x01 | u64 zapisane bajty.
///
/// Połączenia danych wysyłają ramki:
///   u32 indeks kawałka (0xFFFFFFFF = koniec strumienia) | u8 flagi (bit0 = raw deflate)
///   | u32 rozmiar po rozpakowaniu | u32 rozmiar ładunku | ładunek
/// </summary>
public static class Proto
{
    public const ushort Port = 52001;
    public static readonly byte[] Magic = "IDL1"u8.ToArray();
    public const byte RoleControl = 0;
    public const byte RoleData = 1;
    public const uint EndIndex = 0xFFFFFFFF;
    public const int FrameHeader = 13;
    public const int HelloSize = 21;
    public const byte FlagDeflate = 1;
    public const int DefaultChunk = 4 * 1024 * 1024;

    public static async Task ReadExactAsync(Socket s, Memory<byte> buf, CancellationToken ct)
    {
        int got = 0;
        while (got < buf.Length)
        {
            int n = await s.ReceiveAsync(buf[got..], SocketFlags.None, ct);
            if (n == 0) throw new IOException("iPhone zamknął połączenie.");
            got += n;
        }
    }

    public static async Task SendAllAsync(Socket s, ReadOnlyMemory<byte> buf, CancellationToken ct)
    {
        int sent = 0;
        while (sent < buf.Length)
            sent += await s.SendAsync(buf[sent..], SocketFlags.None, ct);
    }
}

public static class Fmt
{
    public static string Bytes(long b)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        double v = b; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{v:0} {u[i]}" : $"{v:0.00} {u[i]}";
    }

    public static string Time(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
}
