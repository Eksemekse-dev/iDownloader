using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace iDownloader;

public partial class MainWindow : Window
{
    UsbDevice? _device;
    CancellationTokenSource? _cts;
    readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(2) };

    readonly ObservableCollection<string> _items = new();
    ScanResult? _scan;
    CancellationTokenSource? _scanCts;
    bool _scanning;

    public MainWindow()
    {
        InitializeComponent();
        lstItems.ItemsSource = _items;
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
        bool idle = _cts == null;
        panelEdit.IsEnabled = idle;
        btnSend.IsEnabled = idle && !_scanning && _device != null && _scan is { Files.Count: > 0 };
        btnCancel.IsEnabled = !idle;
    }

    void Log(string line) { txtLog.AppendText(line + Environment.NewLine); txtLog.ScrollToEnd(); }

    // ---------- wybór plików i folderów ----------

    void AddPaths(IEnumerable<string> paths)
    {
        if (_cts != null) return;
        bool changed = false;
        foreach (var p in paths)
        {
            if (!(Directory.Exists(p) || File.Exists(p))) continue;
            if (_items.Any(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase))) continue;
            _items.Add(p);
            changed = true;
        }
        if (changed) _ = RescanAsync();
    }

    async Task RescanAsync()
    {
        _scanCts?.Cancel();
        var cts = _scanCts = new CancellationTokenSource();
        _scan = null;

        if (_items.Count == 0)
        {
            _scanning = false;
            txtSummary.Text = "Przeciągnij tu foldery lub pliki albo użyj przycisków. Foldery są wysyłane razem z podfolderami.";
            UpdateButtons();
            return;
        }

        _scanning = true;
        txtSummary.Text = "Skanuję foldery…";
        UpdateButtons();
        var paths = _items.ToList();

        try
        {
            var result = await Task.Run(() => Scanner.Scan(paths, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;
            _scan = result;

            var text = $"Foldery: {result.Folders} · Pliki: {result.Files.Count} · Razem: {Fmt.Bytes(result.TotalBytes)}";
            if (result.Files.Count == 0) text += "\nNie znaleziono żadnych plików do wysłania.";
            if (result.Skipped.Count > 0)
            {
                text += $"\nPominięto {result.Skipped.Count} plików (brak dostępu lub używane przez inny program).";
                foreach (var s in result.Skipped.Take(5)) Log("Pominięto: " + s);
                if (result.Skipped.Count > 5) Log($"…i {result.Skipped.Count - 5} kolejnych.");
            }
            txtSummary.Text = text;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            txtSummary.Text = "Błąd skanowania: " + ex.Message;
        }
        finally
        {
            if (_scanCts == cts)
            {
                _scanning = false;
                UpdateButtons();
            }
        }
    }

    void AddFolders_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Wybierz foldery do wysłania", Multiselect = true };
        if (dlg.ShowDialog(this) == true) AddPaths(dlg.FolderNames);
    }

    void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Wybierz pliki do wysłania", Multiselect = true };
        if (dlg.ShowDialog(this) == true) AddPaths(dlg.FileNames);
    }

    void RemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null) return;
        foreach (var s in lstItems.SelectedItems.Cast<string>().ToList()) _items.Remove(s);
        _ = RescanAsync();
    }

    void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null) return;
        _items.Clear();
        _ = RescanAsync();
    }

    void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = _cts == null && e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) AddPaths(paths);
    }

    // ---------- wysyłanie ----------

    void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    async void Send_Click(object sender, RoutedEventArgs e)
    {
        if (_scan is not { Files.Count: > 0 } scan || _device == null || _cts != null) return;

        var pack = (PackMode)cmbPack.SelectedIndex;
        int streams = int.Parse((string)((ComboBoxItem)cmbStreams.SelectedItem).Content);
        int deviceId = _device.DeviceId;
        var sender2 = new Sender { Pack = pack, Streams = streams };

        _cts = new CancellationTokenSource();
        UpdateButtons();
        bar.Value = 0;
        Log($"Start: {scan.Files.Count} plików, {Fmt.Bytes(scan.TotalBytes)} ({streams} strumienie, kompresja: {pack})");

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
            string folder = await sender2.SendAsync(scan.Files,
                ct => UsbMux.ConnectAsync(deviceId, Proto.Port, ct), progress, _cts.Token);
            bar.Value = 100;
            Log($"Gotowe — zapisano na iPhonie: Pliki → Na moim iPhonie → iDownloader → {folder}");
        }
        catch (OperationCanceledException)
        {
            Log("Anulowano. Na iPhonie zostają tylko pliki odebrane w całości.");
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
