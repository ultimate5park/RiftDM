using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FluxDM.Engine;

namespace FluxDM;

public partial class MainWindow : Window
{
    private static readonly Regex HttpUrlRegex = new(@"^https?://\S+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _clipTimer;

    private FastEngine? _engine;
    private long _total = -1;
    private string _filePath = string.Empty;
    private string _lastSavedPath = string.Empty;
    private string _autoName = string.Empty;
    private string _lastClipUrl = string.Empty;

    private double _activeSeconds;
    private DateTime _resumeTime;
    private bool _isTiming;
    private readonly Queue<(DateTime Time, long Bytes)> _samples = new();

    public MainWindow()
    {
        InitializeComponent();

        DirBox.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        TempPathText.Text = "Temp chunks: " + FastEngine.BaseTempRoot;

        BrowseBtn.Click += OnBrowseClick;
        StartBtn.Click += OnStartClick;
        PauseBtn.Click += OnPauseClick;
        CancelBtn.Click += OnCancelClick;
        OpenFolderBtn.Click += OnOpenFolderClick;
        UrlBox.TextChanged += OnUrlTextChanged;
        Opened += OnWindowOpened;
        Closing += OnWindowClosing;

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _uiTimer.Tick += OnUiTick;

        _clipTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _clipTimer.Tick += async (_, _) => await TryAutoPasteClipboardAsync();
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        await TryAutoPasteClipboardAsync();
        _clipTimer.Start();
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        _uiTimer.Stop();
        _clipTimer.Stop();
        if (_engine != null)
        {
            _engine.Stop();
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (_engine.Active > 0 && DateTime.UtcNow < deadline)
            {
                System.Threading.Thread.Sleep(40);
            }
            _engine.CleanupTemp();
        }
    }

    private void OnUrlTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (NameBox.Text == _autoName)
        {
            NameBox.Text = string.Empty;
            _autoName = string.Empty;
        }
    }

    private async Task TryAutoPasteClipboardAsync()
    {
        if (AutoPasteCheck.IsChecked != true || !UrlBox.IsEnabled) return;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard == null) return;
            string? raw = await clipboard.GetTextAsync();
            if (string.IsNullOrWhiteSpace(raw)) return;

            string clip = raw.Trim();
            if (HttpUrlRegex.IsMatch(clip) && clip != _lastClipUrl)
            {
                _lastClipUrl = clip;
                if ((UrlBox.Text?.Trim() ?? string.Empty) != clip)
                {
                    UrlBox.Text = clip;
                    StatusText.Text = "URL auto-pasted from clipboard. Click Start to download.";
                }
            }
        }
        catch
        {
            // Ignore transient clipboard lock from other apps
        }
    }

    private async void OnBrowseClick(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Download Folder",
            AllowMultiple = false
        });

        if (folders.Count > 0)
        {
            string? path = folders[0].TryGetLocalPath();
            if (!string.IsNullOrEmpty(path))
                DirBox.Text = path;
        }
    }

    private void OnOpenFolderClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (!string.IsNullOrEmpty(_lastSavedPath) && File.Exists(_lastSavedPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastSavedPath}\"") { UseShellExecute = true });
            }
            else if (!string.IsNullOrWhiteSpace(DirBox.Text) && Directory.Exists(DirBox.Text))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{DirBox.Text}\"") { UseShellExecute = true });
            }
        }
        catch { }
    }
    private async void OnStartClick(object? sender, RoutedEventArgs e)
    {
        string url = UrlBox.Text?.Trim() ?? string.Empty;
        if (!HttpUrlRegex.IsMatch(url))
        {
            StatusText.Text = "Enter a valid http:// or https:// URL.";
            return;
        }

        StartBtn.IsEnabled = false;
        OpenFolderBtn.IsEnabled = false;
        StatusText.Text = "Contacting server...";
        StatsText.Text = string.Empty;
        PercentText.Text = "0.0%";
        SegBar.Reset();

        FileProbeInfo info;
        try
        {
            info = await FastEngine.ProbeAsync(url);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Failed: " + ex.Message;
            StartBtn.IsEnabled = true;
            return;
        }

        if (string.IsNullOrWhiteSpace(NameBox.Text))
        {
            NameBox.Text = info.Name;
            _autoName = info.Name;
        }

        string cleanName = FastEngine.SanitizeFileName(NameBox.Text);
        NameBox.Text = cleanName;

        string dir = DirBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        Directory.CreateDirectory(dir);

        _filePath = Path.Combine(dir, cleanName);
        _total = info.Total;

        int conn = (int)(ConnBox.Value ?? 8);
        if (!info.Ranges || info.Total <= 0) conn = 1;

        _engine = new FastEngine(url, _filePath, info.Total, info.Ranges, conn);
        _activeSeconds = 0;
        _resumeTime = DateTime.UtcNow;
        _isTiming = true;
        _samples.Clear();
        _samples.Enqueue((DateTime.UtcNow, 0));

        PauseBtn.IsEnabled = _engine.RangesSupported;
        PauseBtn.Content = "Pause";
        CancelBtn.IsEnabled = true;
        UrlBox.IsEnabled = false;
        DirBox.IsEnabled = false;
        NameBox.IsEnabled = false;
        BrowseBtn.IsEnabled = false;
        ConnBox.IsEnabled = false;

        string note = _engine.RangesSupported ? string.Empty : " (server does not support resume)";
        StatusText.Text = $"Downloading with up to {conn} connection(s)...{note}";

        _engine.Start();
        _uiTimer.Start();
    }

    private void OnPauseClick(object? sender, RoutedEventArgs e)
    {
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
            StatusText.Text = "Pausing connections...";
            _engine.Pause();
        }
        else if (_engine.State == EngineState.Paused)
        {
            int conn = (int)(ConnBox.Value ?? 8);
            PauseBtn.Content = "Pause";
            ConnBox.IsEnabled = false;
            _samples.Clear();
            _samples.Enqueue((DateTime.UtcNow, _engine.Done));
            _resumeTime = DateTime.UtcNow;
            _isTiming = true;
            StatusText.Text = $"Resuming with up to {conn} connection(s)...";
            _engine.Resume(conn);
        }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        if (_engine == null) return;
        StatusText.Text = "Cancelling...";
        PauseBtn.IsEnabled = false;
        CancelBtn.IsEnabled = false;
        _engine.Stop();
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

            var snap = _engine.GetSegmentsSnapshot();
            if (_total > 0)
            {
                double frac = Math.Clamp((double)done / _total, 0.0, 1.0);
                SegBar.UpdateDownload(snap, _total, frac);
                PercentText.Text = $"{frac * 100.0:F1}%";
                string eta = speed > 0
                    ? TimeSpan.FromSeconds(Math.Max(0, (_total - done) / speed)).ToString(@"hh\:mm\:ss")
                    : "--:--:--";
                StatsText.Text = $"{FormatSize(done)} / {FormatSize(_total)}   {FormatSize(speed)}/s   ETA {eta}   conns: {_engine.Active}   chunks: {_engine.ChunkCount}   reconn: {_engine.Restarts}";
            }
            else
            {
                SegBar.UpdateDownload(snap, 0, 0);
                PercentText.Text = "--";
                StatsText.Text = $"{FormatSize(done)}   {FormatSize(speed)}/s   conns: {_engine.Active}";
            }
        }
        else if (st == EngineState.Pausing)
        {
            StatusText.Text = $"Pausing... waiting for {_engine.Active} connection(s) to flush.";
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
            ConnBox.IsEnabled = true;
            StatusText.Text = "Paused. Adjust connections if needed, then click Resume.";
            if (_total > 0)
            {
                double frac = Math.Clamp((double)_engine.Done / _total, 0.0, 1.0);
                SegBar.UpdateDownload(_engine.GetSegmentsSnapshot(), _total, frac);
                PercentText.Text = $"{frac * 100.0:F1}%";
                StatsText.Text = $"{FormatSize(_engine.Done)} / {FormatSize(_total)}   PAUSED   chunks on disk: {_engine.ChunkCount}";
            }
        }
        else if (st == EngineState.Merging)
        {
            if (_isTiming)
            {
                _activeSeconds += (DateTime.UtcNow - _resumeTime).TotalSeconds;
                _isTiming = false;
            }
            PauseBtn.IsEnabled = false;
            PauseBtn.Content = "Pause";
            ConnBox.IsEnabled = false;
            StatusText.Text = $"Merging {_engine.ChunkCount} temporary chunk(s) into final file...";
            long mTotal = _total > 0 ? _total : _engine.Done;
            if (mTotal > 0)
            {
                double frac = Math.Clamp((double)_engine.MergedBytes / mTotal, 0.0, 1.0);
                SegBar.UpdateMerging(frac);
                PercentText.Text = $"{frac * 100.0:F1}%";
                StatsText.Text = $"Rebuilding file: {FormatSize(_engine.MergedBytes)} / {FormatSize(mTotal)}";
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
        if (_isTiming)
        {
            _activeSeconds += (DateTime.UtcNow - _resumeTime).TotalSeconds;
            _isTiming = false;
        }

        ResetControls();
        if (_engine == null) return;

        if (_engine.State == EngineState.Completed)
        {
            SegBar.UpdateMerging(1.0);
            PercentText.Text = "100.0%";
            string saved = string.IsNullOrEmpty(_engine.FinalPath) ? _filePath : _engine.FinalPath;
            _lastSavedPath = saved;
            OpenFolderBtn.IsEnabled = File.Exists(saved);
            double avg = _activeSeconds > 0 ? _engine.Done / _activeSeconds : 0;
            StatusText.Text = "Done: " + saved;
            StatsText.Text = $"Size: {FormatSize(_engine.Done)}   Avg: {FormatSize(avg)}/s   Chunks: {_engine.ChunkCount}   Reconn: {_engine.Restarts}";
        }
        else if (_engine.State == EngineState.Cancelled)
        {
            SegBar.Reset();
            PercentText.Text = "0.0%";
            StatusText.Text = "Cancelled. Temporary files removed.";
            StatsText.Text = string.Empty;
        }
        else
        {
            StatusText.Text = "Failed: " + (_engine.Error ?? "Download incomplete.");
        }
    }

    private void ResetControls()
    {
        StartBtn.IsEnabled = true;
        PauseBtn.IsEnabled = false;
        PauseBtn.Content = "Pause";
        CancelBtn.IsEnabled = false;
        UrlBox.IsEnabled = true;
        DirBox.IsEnabled = true;
        NameBox.IsEnabled = true;
        BrowseBtn.IsEnabled = true;
        ConnBox.IsEnabled = true;
    }

    private static string FormatSize(double b)
    {
        if (b >= 1024d * 1024 * 1024) return $"{b / (1024d * 1024 * 1024):N2} GB";
        if (b >= 1024d * 1024) return $"{b / (1024d * 1024):N2} MB";
        if (b >= 1024d) return $"{b / 1024d:N1} KB";
        return $"{(int)b} B";
    }
}
