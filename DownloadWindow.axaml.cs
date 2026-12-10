using System;
using System.Diagnostics;
using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using FluxDM.Engine;

namespace FluxDM;

public partial class DownloadWindow : Window
{
    private static IBrush BlueFill => (Avalonia.Application.Current?.Resources["BrushAccent"] as IBrush) ?? ThemeManager.StatusActiveBrush;
    private static IBrush GreenFill => ThemeManager.StatusCompletedBrush;
    private static IBrush AmberText => ThemeManager.StatusWarningBrush;
    private static IBrush CyanText => ThemeManager.StatusActiveBrush;
    private static IBrush GreenText => ThemeManager.StatusCompletedBrush;
    private static IBrush RedText => ThemeManager.StatusErrorBrush;

    private readonly string _downloadId;
    private readonly string? _standaloneCompletedPath;
    private readonly DispatcherTimer _uiTimer;
    private bool _wasActiveInWindow;
    private bool _handledCompletion;
    private bool _syncingLimitUi;

    public DownloadWindow() : this(string.Empty) { }

    public DownloadWindow(string downloadId)
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);
        _downloadId = downloadId;
        _standaloneCompletedPath = null;

        var settings = DownloadManager.Instance.Settings;
        AutoCloseCheck.IsChecked = settings.AutoCloseWhenFinished;
        AutoCloseCheck.IsCheckedChanged += (_, _) =>
        {
            settings.AutoCloseWhenFinished = AutoCloseCheck.IsChecked == true;
            AppSettings.Save(settings);
        };

        InitSpeedLimitControls();

        TitleBar.PointerPressed += OnTitleBarPointerPressed;
        MinBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        CloseBtn.Click += (_, _) => Close();

        OpenFileBtn.Click += OnOpenFileClick;
        PauseBtn.Click += OnPauseOrResumeOrFolderClick;
        CancelBtn.Click += OnCancelOrCloseClick;

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _uiTimer.Tick += (_, _) => RefreshView();

        Opened += (_, _) =>
        {
            RefreshView();
            _uiTimer.Start();
        };

        Closed += (_, _) => _uiTimer.Stop();
    }

    private DownloadWindow(string standaloneFilePath, bool isDiskFile)
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);
        _downloadId = string.Empty;
        _standaloneCompletedPath = standaloneFilePath;

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };

        TitleBar.PointerPressed += OnTitleBarPointerPressed;
        MinBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        CloseBtn.Click += (_, _) => Close();

        OpenFileBtn.Click += OnOpenFileClick;
        PauseBtn.Click += (_, _) => OpenStandaloneFolder();
        CancelBtn.Click += (_, _) => Close();

        SpeedLimitRow.IsVisible = false;
        AutoCloseCheck.IsVisible = false;

        Opened += (_, _) => RenderStandaloneCompleted();
    }

    public static DownloadWindow ForCompletedDiskFile(string filePath)
    {
        return new DownloadWindow(filePath, isDiskFile: true);
    }

    private void RenderStandaloneCompleted()
    {
        if (string.IsNullOrWhiteSpace(_standaloneCompletedPath)) return;
        string name = Path.GetFileName(_standaloneCompletedPath);
        long size = File.Exists(_standaloneCompletedPath) ? new FileInfo(_standaloneCompletedPath).Length : 0;

        Title = $"Download Complete - {name}";
        FileNameText.Text = name;
        StatusText.Text = "Completed (already on disk)";
        StatusText.Foreground = GreenText;
        SpeedText.Text = "Done";
        EtaText.Text = "ETA: 00:00:00";
        SizeText.Text = $"{FormatSize(size)} / {FormatSize(size)}  (100.0%)";
        SetProgressBar(1.0, true);

        OpenFileBtn.IsVisible = File.Exists(_standaloneCompletedPath);
        PauseBtn.Content = "Open Folder";
        PauseBtn.IsEnabled = true;
        CancelBtn.Content = "Close";
        CancelBtn.IsEnabled = true;
    }

    private void InitSpeedLimitControls()
    {
        _syncingLimitUi = true;
        try
        {
            var item = DownloadManager.Instance.GetById(_downloadId);
            int cap = item?.Record.SpeedLimitKBps ?? 0;
            bool enabled = cap > 0;
            LimitSpeedCheck.IsChecked = enabled;
            LimitSpeedBox.Value = enabled ? cap : DownloadManager.Instance.Settings.SpeedLimitKBps;
            LimitSpeedBox.IsEnabled = enabled;
        }
        finally
        {
            _syncingLimitUi = false;
        }

        LimitSpeedCheck.IsCheckedChanged += (_, _) => ApplyInlineSpeedLimit();
        LimitSpeedBox.ValueChanged += _ => ApplyInlineSpeedLimit();
    }

    private void ApplyInlineSpeedLimit()
    {
        if (_syncingLimitUi || string.IsNullOrWhiteSpace(_downloadId)) return;
        bool on = LimitSpeedCheck.IsChecked == true;
        LimitSpeedBox.IsEnabled = on;
        DownloadManager.Instance.SetDownloadSpeedLimit(_downloadId, on ? LimitSpeedBox.Value : 0);
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void OnOpenFileClick(object? sender, RoutedEventArgs e)
    {
        string? path = !string.IsNullOrWhiteSpace(_standaloneCompletedPath)
            ? _standaloneCompletedPath
            : DownloadManager.Instance.GetById(_downloadId)?.Record.FinalPath;

        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch { }
        }
    }

    private void OpenStandaloneFolder()
    {
        if (string.IsNullOrWhiteSpace(_standaloneCompletedPath)) return;
        try
        {
            if (File.Exists(_standaloneCompletedPath))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_standaloneCompletedPath}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private void OnPauseOrResumeOrFolderClick(object? sender, RoutedEventArgs e)
    {
        var item = DownloadManager.Instance.GetById(_downloadId);
        if (item == null) return;

        switch (item.Record.Status)
        {
            case DownloadStatus.Downloading:
                DownloadManager.Instance.Pause(_downloadId);
                break;

            case DownloadStatus.Paused:
            case DownloadStatus.Queued:
            case DownloadStatus.Failed:
            case DownloadStatus.Cancelled:
                _handledCompletion = false;
                _wasActiveInWindow = true;
                DownloadManager.Instance.StartOrResume(_downloadId);
                break;

            case DownloadStatus.Completed:
                OpenSavedFolder(item);
                break;
        }

        RefreshView();
    }

    private void OnCancelOrCloseClick(object? sender, RoutedEventArgs e)
    {
        var item = DownloadManager.Instance.GetById(_downloadId);
        if (item == null || item.Record.Status is DownloadStatus.Completed or DownloadStatus.Cancelled or DownloadStatus.Failed)
        {
            Close();
            return;
        }

        DownloadManager.Instance.Cancel(_downloadId);
        RefreshView();
    }

    private static void OpenSavedFolder(ManagedDownload item)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(item.Record.FinalPath) && File.Exists(item.Record.FinalPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.Record.FinalPath}\"") { UseShellExecute = true });
            }
            else if (Directory.Exists(item.Record.SaveDir))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{item.Record.SaveDir}\"") { UseShellExecute = true });
            }
        }
        catch { }
    }

    private void SetProgressBar(double fraction, bool mergingOrDone)
    {
        double clamped = Math.Clamp(fraction, 0.0, 1.0);
        BarFill.Background = mergingOrDone ? GreenFill : BlueFill;
        if (BarFill.Parent is Control parent && parent.Bounds.Width > 0)
            BarFill.Width = parent.Bounds.Width * clamped;
    }

    private void RefreshView()
    {
        var item = DownloadManager.Instance.GetById(_downloadId);
        if (item == null)
        {
            Close();
            return;
        }

        var rec = item.Record;
        FileNameText.Text = string.IsNullOrWhiteSpace(rec.ResolvedFileName) && rec.Status == DownloadStatus.Probing
            ? (rec.UseYtDlp ? "Extracting video info..." : "Fetching file info...")
            : item.DisplayName;

        long total = rec.TotalBytes;
        long done = rec.DownloadedBytes;

        if (rec.Status is DownloadStatus.Probing or DownloadStatus.Downloading or DownloadStatus.Merging)
            _wasActiveInWindow = true;

        bool isCompleted = rec.Status == DownloadStatus.Completed;
        SpeedLimitRow.IsVisible = !isCompleted;
        OpenFileBtn.IsVisible = isCompleted && !string.IsNullOrWhiteSpace(rec.FinalPath) && File.Exists(rec.FinalPath);

        switch (rec.Status)
        {
            case DownloadStatus.Probing:
                StatusText.Text = !string.IsNullOrWhiteSpace(item.LiveStatusOverride)
                    ? item.LiveStatusOverride
                    : "Contacting server...";
                StatusText.Foreground = CyanText;
                SpeedText.Text = "Speed: 0 B/s";
                EtaText.Text = "ETA: --:--:--";
                SizeText.Text = "0 B / --  (0.0%)";
                PauseBtn.IsEnabled = false;
                PauseBtn.Content = "Pause";
                CancelBtn.IsEnabled = true;
                CancelBtn.Content = "Cancel";
                SetProgressBar(0, false);
                break;

            case DownloadStatus.Downloading:
                if (!string.IsNullOrWhiteSpace(item.LiveStatusOverride))
                    StatusText.Text = item.LiveStatusOverride;
                else if (rec.UseYtDlp)
                    StatusText.Text = "Downloading (yt-dlp)";
                else
                    StatusText.Text = item.Engine != null ? $"Downloading ({item.Engine.Active} conns)" : "Downloading";

                StatusText.Foreground = CyanText;
                SpeedText.Text = $"Speed: {FormatSize(item.SpeedBytesPerSec)}/s";
                PauseBtn.IsEnabled = rec.RangesSupported || rec.UseYtDlp;
                PauseBtn.Content = "Pause";
                CancelBtn.IsEnabled = true;
                CancelBtn.Content = "Cancel";

                if (total > 0)
                {
                    double frac = Math.Clamp((double)done / total, 0.0, 1.0);
                    SetProgressBar(frac, false);
                    string eta = rec.UseYtDlp && item.YtDlpEtaSeconds >= 0
                        ? TimeSpan.FromSeconds(item.YtDlpEtaSeconds).ToString(@"hh\:mm\:ss")
                        : (item.SpeedBytesPerSec > 0
                            ? TimeSpan.FromSeconds(Math.Max(0, (total - done) / item.SpeedBytesPerSec)).ToString(@"hh\:mm\:ss")
                            : "--:--:--");
                    EtaText.Text = $"ETA: {eta}";
                    SizeText.Text = $"{FormatSize(done)} / {FormatSize(total)}  ({frac * 100.0:F1}%)";
                    Title = $"{frac * 100.0:F0}% - {FileNameText.Text}";
                }
                else if (rec.UseYtDlp && item.YtDlpPercent > 0)
                {
                    double frac = Math.Clamp(item.YtDlpPercent / 100.0, 0.0, 1.0);
                    SetProgressBar(frac, false);
                    string eta = item.YtDlpEtaSeconds >= 0
                        ? TimeSpan.FromSeconds(item.YtDlpEtaSeconds).ToString(@"hh\:mm\:ss")
                        : "--:--:--";
                    EtaText.Text = $"ETA: {eta}";
                    SizeText.Text = $"{FormatSize(done)}  ({item.YtDlpPercent:F1}%)";
                    Title = $"{item.YtDlpPercent:F0}% - {FileNameText.Text}";
                }
                else
                {
                    EtaText.Text = "ETA: --:--:--";
                    SizeText.Text = FormatSize(done);
                }
                break;

            case DownloadStatus.Pausing:
                StatusText.Text = "Pausing...";
                StatusText.Foreground = AmberText;
                SpeedText.Text = "Speed: 0 B/s";
                PauseBtn.IsEnabled = false;
                PauseBtn.Content = "Pausing...";
                break;

            case DownloadStatus.Paused:
                StatusText.Text = "Paused";
                StatusText.Foreground = AmberText;
                SpeedText.Text = "Speed: 0 B/s";
                EtaText.Text = "ETA: --:--:--";
                PauseBtn.IsEnabled = true;
                PauseBtn.Content = "Resume";
                CancelBtn.IsEnabled = true;
                CancelBtn.Content = "Cancel";
                if (total > 0)
                {
                    double frac = Math.Clamp((double)done / total, 0.0, 1.0);
                    SetProgressBar(frac, false);
                    SizeText.Text = $"{FormatSize(done)} / {FormatSize(total)}  ({frac * 100.0:F1}%)";
                }
                break;

            case DownloadStatus.Merging:
                StatusText.Text = "Finalizing file...";
                StatusText.Foreground = GreenText;
                SpeedText.Text = "Renaming";
                EtaText.Text = string.Empty;
                PauseBtn.IsEnabled = false;
                CancelBtn.IsEnabled = true;
                SetProgressBar(1.0, true);
                break;

            case DownloadStatus.Completed:
                Title = $"Download Complete - {FileNameText.Text}";
                StatusText.Text = "Completed";
                StatusText.Foreground = GreenText;
                SetProgressBar(1.0, true);
                double avg = item.ActiveSeconds > 0 ? rec.DownloadedBytes / item.ActiveSeconds : 0;
                SpeedText.Text = avg > 0 ? $"Avg: {FormatSize(avg)}/s" : "Done";
                EtaText.Text = "ETA: 00:00:00";
                SizeText.Text = $"{FormatSize(rec.DownloadedBytes)} / {FormatSize(rec.DownloadedBytes)}  (100.0%)";
                PauseBtn.Content = "Open Folder";
                PauseBtn.IsEnabled = !string.IsNullOrWhiteSpace(rec.FinalPath) && File.Exists(rec.FinalPath);
                CancelBtn.Content = "Close";
                CancelBtn.IsEnabled = true;

                // Only auto-close if the download actually finished while this window was watching it
                if (!_handledCompletion)
                {
                    _handledCompletion = true;
                    if (_wasActiveInWindow && AutoCloseCheck.IsChecked == true)
                        Close();
                }
                break;

            case DownloadStatus.Cancelled:
                StatusText.Text = "Cancelled";
                StatusText.Foreground = AmberText;
                SpeedText.Text = "Speed: 0 B/s";
                EtaText.Text = "ETA: --:--:--";
                PauseBtn.Content = "Restart";
                PauseBtn.IsEnabled = true;
                CancelBtn.Content = "Close";
                CancelBtn.IsEnabled = true;
                break;

            case DownloadStatus.Failed:
                StatusText.Text = "Failed: " + (rec.Error ?? "Download incomplete.");
                StatusText.Foreground = RedText;
                SpeedText.Text = "Speed: 0 B/s";
                EtaText.Text = "ETA: --:--:--";
                PauseBtn.Content = "Retry";
                PauseBtn.IsEnabled = true;
                CancelBtn.Content = "Close";
                CancelBtn.IsEnabled = true;
                break;

            default:
                StatusText.Text = "Queued";
                StatusText.Foreground = CyanText;
                PauseBtn.Content = "Start";
                PauseBtn.IsEnabled = true;
                CancelBtn.Content = "Cancel";
                CancelBtn.IsEnabled = true;
                break;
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
