using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using FluxDM.Engine;

namespace FluxDM;

public partial class DownloadWindow : Window
{
    private static readonly IBrush BlueFill = new SolidColorBrush(Color.Parse("#0099E5"));
    private static readonly IBrush GreenFill = new SolidColorBrush(Color.Parse("#22C55E"));
    private static readonly IBrush AmberText = new SolidColorBrush(Color.Parse("#FBBF24"));
    private static readonly IBrush CyanText = new SolidColorBrush(Color.Parse("#38BDF8"));
    private static readonly IBrush GreenText = new SolidColorBrush(Color.Parse("#4ADE80"));
    private static readonly IBrush RedText = new SolidColorBrush(Color.Parse("#F87171"));

    private readonly string _url;
    private readonly string _saveDir;
    private readonly string _requestedName;
    private readonly int _connections;
    private readonly AppSettingsData _settings;

    private readonly DispatcherTimer _uiTimer;
    private readonly Queue<(DateTime Time, long Bytes)> _samples = new();
    private readonly CancellationTokenSource _probeCts = new();

    private FastEngine? _engine;
    private long _total = -1;
    private string _filePath = string.Empty;
    private string _lastSavedPath = string.Empty;
    private double _activeSeconds;
    private DateTime _resumeTime;
    private bool _isTiming;
    private bool _isDone;
    private double _progressFraction;

    public DownloadWindow(string url, string saveDir, string requestedName, int connections = 8)
    {
        InitializeComponent();

        _url = url;
        _saveDir = saveDir;
        _requestedName = requestedName?.Trim() ?? string.Empty;
        _connections = Math.Clamp(connections, 1, 32);

        _settings = AppSettings.Load();
        AutoCloseCheck.IsChecked = _settings.AutoCloseWhenFinished;
        AutoCloseCheck.IsCheckedChanged += (_, _) =>
        {
            _settings.AutoCloseWhenFinished = AutoCloseCheck.IsChecked == true;
            AppSettings.Save(_settings);
        };

        FileNameText.Text = string.IsNullOrWhiteSpace(_requestedName)
            ? "Fetching file info..."
            : FastEngine.SanitizeFileName(_requestedName);

        TitleBar.PointerPressed += OnTitleBarPointerPressed;
        MinBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        CloseBtn.Click += (_, _) => Close();

        PauseBtn.Click += OnPauseOrFolderClick;
        CancelBtn.Click += OnCancelOrCloseClick;

        Opened += OnWindowOpened;
        Closing += OnWindowClosing;

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _uiTimer.Tick += OnUiTick;
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        StatusText.Text = "Contacting server...";
        StatusText.Foreground = CyanText;

        FileProbeInfo info;
        try
        {
            info = await FastEngine.ProbeAsync(_url, _probeCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _isDone = true;
            StatusText.Text = "Failed: " + ex.Message;
            StatusText.Foreground = RedText;
            PauseBtn.IsEnabled = false;
            CancelBtn.Content = "Close";
            return;
        }

        // Rename only if user manually entered a name, and never modify/lose the original extension
        string finalName = FastEngine.ApplyCustomFileName(_requestedName, info.Name);

        FileNameText.Text = finalName;
        Title = $"FluxDM - {finalName}";

        Directory.CreateDirectory(_saveDir);
        _filePath = Path.Combine(_saveDir, finalName);
        _total = info.Total;

        int conn = (!info.Ranges || info.Total <= 0) ? 1 : _connections;
        _engine = new FastEngine(_url, _filePath, info.Total, info.Ranges, conn);

        _activeSeconds = 0;
        _resumeTime = DateTime.UtcNow;
        _isTiming = true;
        _samples.Clear();
        _samples.Enqueue((DateTime.UtcNow, 0));

        PauseBtn.IsEnabled = _engine.RangesSupported;
        PauseBtn.Content = "Pause";
        StatusText.Text = "Downloading";
        StatusText.Foreground = CyanText;

        _engine.Start();
        _uiTimer.Start();
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        _uiTimer.Stop();
        try { _probeCts.Cancel(); } catch { }

        if (_engine != null && !_isDone)
        {
            _engine.Stop();
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (_engine.Active > 0 && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(40);
            }
            _engine.CleanupTemp();
        }
    }

    private void OnPauseOrFolderClick(object? sender, RoutedEventArgs e)
    {
        if (_isDone)
        {
            OpenSavedFolder();
            return;
        }

        if (_engine == null) return;

        if (_engine.State == EngineState.Downloading)
        {
            if (_isTiming)
            {
                _activeSeconds += (DateTime.UtcNow - _resumeTime).TotalSeconds;
                _isTiming = false;
            }
            PauseBtn.IsEnabled = false;
            PauseBtn.Content = "Pausing...";
            StatusText.Text = "Pausing...";
            StatusText.Foreground = AmberText;
            _engine.Pause();
        }
        else if (_engine.State == EngineState.Paused)
        {
            PauseBtn.Content = "Pause";
            _samples.Clear();
            _samples.Enqueue((DateTime.UtcNow, _engine.Done));
            _resumeTime = DateTime.UtcNow;
            _isTiming = true;
            StatusText.Text = "Downloading";
            StatusText.Foreground = CyanText;
            _engine.Resume(_connections);
        }
    }

    private void OnCancelOrCloseClick(object? sender, RoutedEventArgs e)
    {
        if (_isDone)
        {
            Close();
            return;
        }

        try { _probeCts.Cancel(); } catch { }

        if (_engine == null)
        {
            Close();
            return;
        }

        StatusText.Text = "Cancelling...";
        StatusText.Foreground = AmberText;
        PauseBtn.IsEnabled = false;
        CancelBtn.IsEnabled = false;
        _engine.Stop();
    }

    private void OpenSavedFolder()
    {
        try
        {
            if (!string.IsNullOrEmpty(_lastSavedPath) && File.Exists(_lastSavedPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastSavedPath}\"") { UseShellExecute = true });
            }
            else if (Directory.Exists(_saveDir))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_saveDir}\"") { UseShellExecute = true });
            }
        }
        catch { }
    }

    private void SetProgressBar(double fraction, bool mergingOrDone)
    {
        _progressFraction = Math.Clamp(fraction, 0.0, 1.0);
        BarFill.Background = mergingOrDone ? GreenFill : BlueFill;
        if (BarFill.Parent is Control parent && parent.Bounds.Width > 0)
        {
            BarFill.Width = parent.Bounds.Width * _progressFraction;
        }
    }

    private void OnUiTick(object? sender, EventArgs e)
    {
        if (_engine == null) return;
        var st = _engine.State;

        if (st == EngineState.Downloading)
        {
            long done = _engine.Done;
            var now = DateTime.UtcNow;
            _samples.Enqueue((now, done));
            while (_samples.Count > 1 && (now - _samples.Peek().Time).TotalSeconds > 5)
            {
                _samples.Dequeue();
            }

            var oldest = _samples.Peek();
            double dt = (now - oldest.Time).TotalSeconds;
            double speed = dt > 0 ? (done - oldest.Bytes) / dt : 0;

            StatusText.Text = "Downloading";
            StatusText.Foreground = CyanText;
            SpeedText.Text = $"Speed: {FormatSize(speed)}/s";

            if (_total > 0)
            {
                double frac = Math.Clamp((double)done / _total, 0.0, 1.0);
                SetProgressBar(frac, false);
                string eta = speed > 0
                    ? TimeSpan.FromSeconds(Math.Max(0, (_total - done) / speed)).ToString(@"hh\:mm\:ss")
                    : "--:--:--";
                EtaText.Text = $"ETA: {eta}";
                SizeText.Text = $"{FormatSize(done)} / {FormatSize(_total)}  ({frac * 100.0:F1}%)";
                Title = $"{frac * 100.0:F0}% - {FileNameText.Text}";
            }
            else
            {
                EtaText.Text = "ETA: --:--:--";
                SizeText.Text = $"{FormatSize(done)}";
            }
        }
        else if (st == EngineState.Pausing)
        {
            StatusText.Text = "Pausing...";
            StatusText.Foreground = AmberText;
            SpeedText.Text = "Speed: 0 B/s";
        }
        else if (st == EngineState.Paused)
        {
            if (_isTiming)
            {
                _activeSeconds += (DateTime.UtcNow - _resumeTime).TotalSeconds;
                _isTiming = false;
            }
            PauseBtn.Content = "Resume";
            PauseBtn.IsEnabled = true;
            StatusText.Text = "Paused";
            StatusText.Foreground = AmberText;
            SpeedText.Text = "Speed: 0 B/s";
            EtaText.Text = "ETA: --:--:--";
        }
        else if (st == EngineState.Merging)
        {
            if (_isTiming)
            {
                _activeSeconds += (DateTime.UtcNow - _resumeTime).TotalSeconds;
                _isTiming = false;
            }
            PauseBtn.IsEnabled = false;
            StatusText.Text = "Merging chunks...";
            StatusText.Foreground = GreenText;
            SpeedText.Text = "Rebuilding file";
            EtaText.Text = string.Empty;

            long mTotal = _total > 0 ? _total : _engine.Done;
            if (mTotal > 0)
            {
                double frac = Math.Clamp((double)_engine.MergedBytes / mTotal, 0.0, 1.0);
                SetProgressBar(frac, true);
                SizeText.Text = $"{FormatSize(_engine.MergedBytes)} / {FormatSize(mTotal)}  ({frac * 100.0:F1}%)";
            }
        }
        else if (st is EngineState.Completed or EngineState.Cancelled or EngineState.Failed)
        {
            FinishDownload();
        }
    }

    private void FinishDownload()
    {
        _uiTimer.Stop();
        _isDone = true;

        if (_isTiming)
        {
            _activeSeconds += (DateTime.UtcNow - _resumeTime).TotalSeconds;
            _isTiming = false;
        }

        if (_engine == null) return;

        CancelBtn.IsEnabled = true;
        CancelBtn.Content = "Close";

        if (_engine.State == EngineState.Completed)
        {
            string saved = string.IsNullOrEmpty(_engine.FinalPath) ? _filePath : _engine.FinalPath;
            _lastSavedPath = saved;
            FileNameText.Text = Path.GetFileName(saved);
            Title = $"Done - {FileNameText.Text}";

            SetProgressBar(1.0, true);
            StatusText.Text = "Completed";
            StatusText.Foreground = GreenText;

            double avg = _activeSeconds > 0 ? _engine.Done / _activeSeconds : 0;
            SpeedText.Text = $"Avg: {FormatSize(avg)}/s";
            EtaText.Text = "ETA: 00:00:00";
            SizeText.Text = $"{FormatSize(_engine.Done)} / {FormatSize(_engine.Done)}  (100.0%)";

            PauseBtn.Content = "Open Folder";
            PauseBtn.IsEnabled = File.Exists(saved);

            if (AutoCloseCheck.IsChecked == true)
            {
                Close();
            }
        }
        else if (_engine.State == EngineState.Cancelled)
        {
            StatusText.Text = "Cancelled";
            StatusText.Foreground = AmberText;
            SpeedText.Text = "Speed: 0 B/s";
            EtaText.Text = "ETA: --:--:--";
            PauseBtn.IsEnabled = false;
        }
        else
        {
            StatusText.Text = "Failed: " + (_engine.Error ?? "Download incomplete.");
            StatusText.Foreground = RedText;
            SpeedText.Text = "Speed: 0 B/s";
            EtaText.Text = "ETA: --:--:--";
            PauseBtn.IsEnabled = false;
        }
    }

    private static string FormatSize(double b)
    {
        if (b >= 1024d * 1024 * 1024) return $"{b / (1024d * 1024 * 1024):N3} GB";
        if (b >= 1024d * 1024) return $"{b / (1024d * 1024):N2} MB";
        if (b >= 1024d) return $"{b / 1024d:N1} KB";
        return $"{(int)b} B";
    }
}
