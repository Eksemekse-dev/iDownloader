using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace iDownloader;

public partial class MainWindow : Window
{
    UsbDevice? _device;
    string? _file;
    CancellationTokenSource? _cts;
    readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(2) };

    public MainWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            await RefreshDeviceAsync();
            _poll.Tick += async (_, _) => { if (_cts == null) await RefreshDeviceAsync(); };
            _poll.Start();
        };
    }

    async Task RefreshDeviceAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var list = await UsbMux.ListDevicesAsync(timeout.Token);
            _device = list.FirstOrDefault();
            txtDevice.Text = _device == null
                ? "Nie wykryto iPhone'a. Podłącz kabel, odblokuj telefon i wybierz „Zaufaj temu komputerowi”."
                : $"Wykryto iPhone'a (nr seryjny {_device.Serial}). Łącze USB: {_device.SpeedBps / 1_000_000} Mb/s.";
        }
        catch (Exception ex)
        {
            _device = null;
            txtDevice.Text = ex.Message;
        }
        UpdateButtons();
    }

    void UpdateButtons()
    {
        btnSend.IsEnabled = _file != null && _device != null && _cts == null;
        btnCancel.IsEnabled = _cts != null;
    }

    void Log(string line) { txtLog.AppendText(line + Environment.NewLine); txtLog.ScrollToEnd(); }

    void SetFile(string path)
    {
        if (_cts != null || !File.Exists(path)) return;
        _file = path;
        txtFile.Text = $"{System.IO.Path.GetFileName(path)}\n{Fmt.Bytes(new FileInfo(path).Length)}";
        UpdateButtons();
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Wybierz plik do wysłania" };
        if (dlg.ShowDialog(this) == true) SetFile(dlg.FileName);
    }

    void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0) SetFile(files[0]);
    }

    void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    async void Send_Click(object sender, RoutedEventArgs e)
    {
        if (_file == null || _device == null || _cts != null) return;

        var pack = (PackMode)cmbPack.SelectedIndex;
        int streams = int.Parse((string)((ComboBoxItem)cmbStreams.SelectedItem).Content);
        int deviceId = _device.DeviceId;
        var sender2 = new Sender { Pack = pack, Streams = streams };

        _cts = new CancellationTokenSource();
        UpdateButtons();
        bar.Value = 0;
        Log($"Start: {System.IO.Path.GetFileName(_file)} ({streams} strumienie, kompresja: {pack})");

        var progress = new Progress<TransferStats>(s =>
        {
            double pct = s.TotalBytes == 0 ? 0 : 100.0 * s.RawBytes / s.TotalBytes;
            bar.Value = pct;
            double ratio = s.WireBytes > 0 ? (double)s.RawBytes / s.WireBytes : 1;
            txtStats.Text =
                $"{Fmt.Bytes(s.RawBytes)} / {Fmt.Bytes(s.TotalBytes)} ({pct:0}%)\n" +
                $"Prędkość: {Fmt.Bytes((long)s.RawSpeed)}/s (przez kabel {Fmt.Bytes((long)s.WireSpeed)}/s, kompresja ×{ratio:0.00})\n" +
                $"Upłynęło: {Fmt.Time(s.Elapsed)}" + (s.Eta is { } eta ? $"   Pozostało: {Fmt.Time(eta)}" : "");
        });

        try
        {
            await sender2.SendAsync(_file, ct => UsbMux.ConnectAsync(deviceId, Proto.Port, ct), progress, _cts.Token);
            bar.Value = 100;
            Log("Gotowe — plik jest na iPhonie (Pliki → Na moim iPhonie → iDownloader).");
        }
        catch (OperationCanceledException)
        {
            Log("Anulowano.");
        }
        catch (Exception ex)
        {
            Log("Błąd: " + ex.Message);
            MessageBox.Show(this, ex.Message, "iDownloader", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            UpdateButtons();
        }
    }
}
