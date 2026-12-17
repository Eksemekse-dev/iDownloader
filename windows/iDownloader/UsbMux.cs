using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace iDownloader;

public record UsbDevice(int DeviceId, string Serial, long SpeedBps);

/// <summary>
/// Klient usbmuxd. Usługa „Apple Mobile Device Service” (instaluje ją aplikacja Urządzenia Apple
/// ze Sklepu Microsoft albo iTunes) nasłuchuje na 127.0.0.1:27015 i potrafi otworzyć
/// tunel TCP przez kabel USB do dowolnego portu nasłuchującego na iPhonie.
/// </summary>
public static class UsbMux
{
    const int MuxPort = 27015;

    static async Task<Socket> OpenAsync(CancellationToken ct)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await s.ConnectAsync(IPAddress.Loopback, MuxPort, ct);
            return s;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            s.Dispose();
            throw new IOException("Nie działa usługa Apple Mobile Device. Zainstaluj aplikację „Urządzenia Apple” (Sklep Microsoft) lub iTunes.");
        }
    }

    static string Plist(string type, string extra = "") =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
        "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
        "<plist version=\"1.0\"><dict>" +
        "<key>BundleID</key><string>dev.eksemekse.idownloader</string>" +
        "<key>ClientVersionString</key><string>iDownloader</string>" +
        "<key>MessageType</key><string>" + type + "</string>" +
        "<key>ProgName</key><string>iDownloader</string>" + extra +
        "</dict></plist>\n";

    static async Task SendPlistAsync(Socket s, string body, uint tag, CancellationToken ct)
    {
        var payload = Encoding.UTF8.GetBytes(body);
        var buf = new byte[16 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0), (uint)buf.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), 1);   // wersja: plist
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), 8);   // typ: plist
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12), tag);
        payload.CopyTo(buf, 16);
        await Proto.SendAllAsync(s, buf, ct);
    }

    static async Task<string> RecvPlistAsync(Socket s, CancellationToken ct)
    {
        var head = new byte[16];
        await Proto.ReadExactAsync(s, head, ct);
        int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(head) - 16;
        if (len < 0 || len > 4 * 1024 * 1024) throw new IOException("Nieprawidłowa odpowiedź usbmuxd.");
        var body = new byte[len];
        await Proto.ReadExactAsync(s, body, ct);
        return Encoding.UTF8.GetString(body);
    }

    public static async Task<List<UsbDevice>> ListDevicesAsync(CancellationToken ct)
    {
        using var s = await OpenAsync(ct);
        await SendPlistAsync(s, Plist("ListDevices"), 1, ct);
        var xml = await RecvPlistAsync(s, ct);

        using var reader = XmlReader.Create(new StringReader(xml),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        var doc = XDocument.Load(reader);
        var root = ParseDict(doc.Root!.Element("dict")!);

        var result = new List<UsbDevice>();
        if (root.TryGetValue("DeviceList", out var o) && o is List<object?> list)
        {
            foreach (var item in list)
            {
                if (item is not Dictionary<string, object?> d) continue;
                if (d.GetValueOrDefault("Properties") is not Dictionary<string, object?> p) continue;
                if ((p.GetValueOrDefault("ConnectionType") as string) != "USB") continue;
                int id = Convert.ToInt32(p.GetValueOrDefault("DeviceID") ?? d.GetValueOrDefault("DeviceID") ?? 0);
                string serial = p.GetValueOrDefault("SerialNumber") as string ?? "?";
                long speed = Convert.ToInt64(p.GetValueOrDefault("ConnectionSpeed") ?? 0L);
                result.Add(new UsbDevice(id, serial, speed));
            }
        }
        return result;
    }

    /// <summary>Otwiera tunel USB do portu na iPhonie. Zwrócony gniazdo jest zwykłym strumieniem TCP.</summary>
    public static async Task<Socket> ConnectAsync(int deviceId, ushort port, CancellationToken ct)
    {
        var s = await OpenAsync(ct);
        try
        {
            ushort be = (ushort)((port << 8) | (port >> 8)); // usbmuxd chce portu w kolejności sieciowej
            await SendPlistAsync(s, Plist("Connect",
                $"<key>DeviceID</key><integer>{deviceId}</integer><key>PortNumber</key><integer>{be}</integer>"), 2, ct);
            var reply = await RecvPlistAsync(s, ct);
            var m = Regex.Match(reply, @"<key>Number</key>\s*<integer>(\d+)</integer>");
            int code = m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : -1;
            if (code != 0)
                throw new IOException(code switch
                {
                    2 => "iPhone nie jest podłączony.",
                    3 => "Aplikacja iDownloader na iPhonie nie odpowiada. Uruchom ją, odblokuj ekran i zostaw otwartą.",
                    _ => $"Błąd usbmuxd (kod {code}).",
                });
            s.SendBufferSize = 1 << 20;
            s.ReceiveBufferSize = 1 << 20;
            return s;
        }
        catch
        {
            s.Dispose();
            throw;
        }
    }

    static object? ParseValue(XElement e) => e.Name.LocalName switch
    {
        "dict" => ParseDict(e),
        "array" => e.Elements().Select(ParseValue).ToList(),
        "integer" => long.Parse(e.Value, CultureInfo.InvariantCulture),
        "real" => double.Parse(e.Value, CultureInfo.InvariantCulture),
        "string" => e.Value,
        "true" => true,
        "false" => false,
        _ => e.Value,
    };

    static Dictionary<string, object?> ParseDict(XElement d)
    {
        var r = new Dictionary<string, object?>();
        var els = d.Elements().ToList();
        for (int i = 0; i + 1 < els.Count; i += 2) r[els[i].Value] = ParseValue(els[i + 1]);
        return r;
    }
}
