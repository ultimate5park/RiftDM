using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using RiftDM.Engine;

namespace RiftDM.Models;

public sealed class DownloadRowViewModel : INotifyPropertyChanged
{
    private static IBrush BrushCyan => ThemeManager.StatusActiveBrush;
    private static IBrush BrushGreen => ThemeManager.StatusCompletedBrush;
    private static IBrush BrushAmber => ThemeManager.StatusWarningBrush;
    private static IBrush BrushRed => ThemeManager.StatusErrorBrush;
    private static IBrush BrushMuted => ThemeManager.StatusMutedBrush;

    // Pre-parsed 16x16 category vector icons (zero allocation per row, 100% AOT safe)
    private static readonly Geometry IconVideo = Geometry.Parse("M 1.5,4 A 1.5,1.5 0 0 1 3,2.5 H 9.5 A 1.5,1.5 0 0 1 11,4 V 12 A 1.5,1.5 0 0 1 9.5,13.5 H 3 A 1.5,1.5 0 0 1 1.5,12 Z M 11,6.5 L 14.5,4.2 V 11.8 L 11,9.5 Z");
    private static readonly Geometry IconCompressed = Geometry.Parse("M 3,2 H 13 A 1,1 0 0 1 14,3 V 13 A 1,1 0 0 1 13,14 H 3 A 1,1 0 0 1 2,13 V 3 A 1,1 0 0 1 3,2 Z M 8,2 V 14 M 6.5,4.5 H 9.5 M 6.5,7 H 9.5 M 6.5,9.5 H 9.5");
    private static readonly Geometry IconPrograms = Geometry.Parse("M 2,2 H 7 V 7 H 2 Z M 9,2 H 14 V 7 H 9 Z M 2,9 H 7 V 14 H 2 Z M 9,9 H 14 V 14 H 9 Z");
    private static readonly Geometry IconDocuments = Geometry.Parse("M 3.5,1.5 H 10 L 13,4.5 V 14.5 H 3.5 Z M 10,1.5 V 4.5 H 13 M 5.5,7.5 H 11 M 5.5,10 H 11 M 5.5,12.2 H 9");
    private static readonly Geometry IconMusic = Geometry.Parse("M 6,12.5 A 2,1.6 0 1 1 2,12.5 A 2,1.6 0 1 1 6,12.5 M 14,11 A 2,1.6 0 1 1 10,11 A 2,1.6 0 1 1 14,11 M 6,12.5 V 3.5 L 14,2 V 11");
    private static readonly Geometry IconOther = Geometry.Parse("M 3.5,1.5 H 10 L 13,4.5 V 14.5 H 3.5 Z M 10,1.5 V 4.5 H 13");

    public string Id { get; }
    public ColumnLayoutState Layout { get; }

    private bool _isSelected;
    private string _fileName = string.Empty;
    private string _subtitleText = string.Empty;
    private Geometry _categoryIconData = IconOther;
    private string _sizeText = "—";
    private string _statusText = "Queued";
    private string _speedText = string.Empty;
    private string _etaText = string.Empty;
    private string _percentText = "0%";
    private double _progressValue;
    private bool _showProgressBar;
    private bool _showCompletedBadge;
    private bool _showProgressTextOnly = true;
    private string _queueName = "Main Queue";
    private string _category = "Other";
    private string _sourceText = "Direct";
    private string _dateAddedText = string.Empty;
    private string _saveDirText = string.Empty;
    private string _urlText = string.Empty;
    private IBrush _statusBrush = ThemeManager.StatusMutedBrush;
    private IBrush _progressBrush = ThemeManager.ProgressActiveBrush;
    private DownloadStatus _status;

    public event Action<DownloadRowViewModel>? SelectionToggled;

    public DownloadRowViewModel(ManagedDownload item, ColumnLayoutState layout)
    {
        Id = item.Record.Id;
        Layout = layout;
        UpdateFrom(item);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            SelectionToggled?.Invoke(this);
        }
    }

    public void SetSelectedSilently(bool selected)
    {
        if (_isSelected == selected) return;
        _isSelected = selected;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
    }

    public string FileName { get => _fileName; private set => SetField(ref _fileName, value); }
    public string SubtitleText { get => _subtitleText; private set => SetField(ref _subtitleText, value); }
    public Geometry CategoryIconData { get => _categoryIconData; private set => SetField(ref _categoryIconData, value); }
    public string SizeText { get => _sizeText; private set => SetField(ref _sizeText, value); }
    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }
    public string SpeedText { get => _speedText; private set => SetField(ref _speedText, value); }
    public string EtaText { get => _etaText; private set => SetField(ref _etaText, value); }
    public string PercentText { get => _percentText; private set => SetField(ref _percentText, value); }
    public double ProgressValue { get => _progressValue; private set => SetField(ref _progressValue, value); }
    public bool ShowProgressBar { get => _showProgressBar; private set => SetField(ref _showProgressBar, value); }
    public bool ShowCompletedBadge { get => _showCompletedBadge; private set => SetField(ref _showCompletedBadge, value); }
    public bool ShowProgressTextOnly { get => _showProgressTextOnly; private set => SetField(ref _showProgressTextOnly, value); }
    public string QueueName { get => _queueName; private set => SetField(ref _queueName, value); }
    public string Category { get => _category; private set => SetField(ref _category, value); }
    public string SourceText { get => _sourceText; private set => SetField(ref _sourceText, value); }
    public string DateAddedText { get => _dateAddedText; private set => SetField(ref _dateAddedText, value); }
    public string SaveDirText { get => _saveDirText; private set => SetField(ref _saveDirText, value); }
    public string UrlText { get => _urlText; private set => SetField(ref _urlText, value); }
    public IBrush StatusBrush { get => _statusBrush; private set => SetField(ref _statusBrush, value); }
    public IBrush ProgressBrush { get => _progressBrush; private set => SetField(ref _progressBrush, value); }
    public DownloadStatus Status { get => _status; private set => SetField(ref _status, value); }

    public void UpdateFrom(ManagedDownload item)
    {
        var rec = item.Record;
        Status = rec.Status;
        FileName = item.DisplayName;
        QueueName = DownloadManager.Instance.GetQueueName(rec.QueueId);
        Category = rec.Category;
        SourceText = rec.UseYtDlp ? "Stream" : (FtpDownloadEngine.IsSecureFtpUrl(rec.Url) ? "FTPS" : (FtpDownloadEngine.IsFtpUrl(rec.Url) ? "FTP" : "Direct"));
        DateAddedText = FormatRelativeDate(rec.AddedUtc);
        SaveDirText = rec.SaveDir;
        UrlText = rec.Url;

        string friendlyCat = rec.Category switch
        {
            "Compressed" => "Archives",
            "Programs" => "Software",
            "Music" => "Audio",
            _ => string.IsNullOrWhiteSpace(rec.Category) ? "Other" : rec.Category
        };

        bool isCustomQueue = !string.IsNullOrWhiteSpace(rec.QueueId) &&
                             !string.Equals(rec.QueueId, DownloadQueue.MainQueueId, StringComparison.OrdinalIgnoreCase) &&
                             rec.Status != DownloadStatus.Completed;
        SubtitleText = isCustomQueue ? $"{friendlyCat}  •  {QueueName}" : friendlyCat;

        CategoryIconData = rec.Category switch
        {
            "Video" => IconVideo,
            "Compressed" => IconCompressed,
            "Programs" => IconPrograms,
            "Documents" => IconDocuments,
            "Music" => IconMusic,
            _ => IconOther
        };

        long total = rec.TotalBytes;
        long done = rec.DownloadedBytes;
        if (rec.Status is DownloadStatus.Downloading or DownloadStatus.Merging)
        {
            if (item.FtpEngine != null)
            {
                long liveDone = item.FtpEngine.Done;
                if (liveDone > done) done = liveDone;
                if (total <= 0 && item.FtpEngine.Total > 0) total = item.FtpEngine.Total;
            }
            else if (item.Engine != null && !rec.UseYtDlp)
            {
                long liveDone = item.Engine.Done;
                if (liveDone > done) done = liveDone;
                if (total <= 0 && item.Engine.Total > 0) total = item.Engine.Total;
            }
            else if (item.YtDlp != null)
            {
                long liveYtDone = item.YtDlp.DownloadedBytes;
                if (liveYtDone > done) done = liveYtDone;
                if (total <= 0 && item.YtDlp.TotalBytes > 0) total = item.YtDlp.TotalBytes;
            }
        }

        double pct = 0;
        bool hasKnownProgress = false;

        if (rec.Status == DownloadStatus.Completed)
        {
            pct = 100.0;
            hasKnownProgress = true;
            SizeText = total > 0 ? FormatSize(total) : (done > 0 ? FormatSize(done) : "—");
        }
        else if (total > 0)
        {
            pct = Math.Clamp((double)done / total * 100.0, 0.0, 100.0);
            hasKnownProgress = true;
            SizeText = done > 0 && done < total
                ? FormatProgressSize(done, total)
                : FormatSize(total);
        }
        else if (rec.UseYtDlp && item.YtDlpPercent > 0)
        {
            pct = Math.Clamp(item.YtDlpPercent, 0.0, 100.0);
            hasKnownProgress = true;
            SizeText = done > 0 ? FormatSize(done) : "—";
        }
        else
        {
            SizeText = done > 0 ? FormatSize(done) : "—";
        }

        ProgressValue = pct;

        bool isCompleted = rec.Status == DownloadStatus.Completed;
        bool activeBar = !isCompleted && hasKnownProgress && (
            rec.Status is DownloadStatus.Downloading or DownloadStatus.Paused or DownloadStatus.Pausing or DownloadStatus.Merging ||
            (rec.Status == DownloadStatus.Failed && done > 0));
        ShowCompletedBadge = isCompleted;
        ShowProgressBar = activeBar;
        ShowProgressTextOnly = !isCompleted && !activeBar;

        PercentText = rec.Status switch
        {
            DownloadStatus.Completed => "100%",
            DownloadStatus.Queued => "0%",
            _ => hasKnownProgress ? $"{pct:F1}%" : "—"
        };

        switch (rec.Status)
        {
            case DownloadStatus.Downloading:
                if (!string.IsNullOrWhiteSpace(item.LiveStatusOverride))
                {
                    StatusText = item.LiveStatusOverride.StartsWith("Downloading video", StringComparison.OrdinalIgnoreCase)
                        ? "Downloading"
                        : item.LiveStatusOverride;
                }
                else if (rec.UseYtDlp)
                    StatusText = "Downloading";
                else
                    StatusText = item.Engine != null ? $"Downloading ({item.Engine.Active})" : "Downloading";
                StatusBrush = BrushCyan;
                SpeedText = item.SpeedBytesPerSec > 0 ? $"{FormatSize(item.SpeedBytesPerSec)}/s" : string.Empty;

                if (rec.UseYtDlp && item.YtDlpEtaSeconds >= 0)
                    EtaText = FormatEta(item.YtDlpEtaSeconds);
                else if (total > 0 && item.SpeedBytesPerSec > 0)
                    EtaText = FormatEta(Math.Max(0, (total - done) / item.SpeedBytesPerSec));
                else
                    EtaText = string.Empty;
                break;

            case DownloadStatus.Probing:
                StatusText = !string.IsNullOrWhiteSpace(item.LiveStatusOverride) ? item.LiveStatusOverride : "Connecting...";
                StatusBrush = BrushCyan;
                SpeedText = string.Empty;
                EtaText = string.Empty;
                break;

            case DownloadStatus.Pausing:
                StatusText = "Pausing...";
                StatusBrush = BrushAmber;
                SpeedText = string.Empty;
                EtaText = string.Empty;
                break;

            case DownloadStatus.Paused:
                StatusText = "Paused";
                StatusBrush = BrushAmber;
                SpeedText = string.Empty;
                EtaText = string.Empty;
                break;

            case DownloadStatus.Merging:
                StatusText = "Finalizing...";
                StatusBrush = BrushGreen;
                SpeedText = string.Empty;
                EtaText = string.Empty;
                break;

            case DownloadStatus.Completed:
                StatusText = "Completed";
                StatusBrush = BrushGreen;
                SpeedText = string.Empty;
                EtaText = string.Empty;
                break;

            case DownloadStatus.Cancelled:
                StatusText = "Cancelled";
                StatusBrush = BrushAmber;
                SpeedText = string.Empty;
                EtaText = string.Empty;
                break;

            case DownloadStatus.Failed:
                StatusText = string.IsNullOrWhiteSpace(rec.Error) ? "Failed" : "Failed: " + rec.Error;
                StatusBrush = BrushRed;
                SpeedText = string.Empty;
                EtaText = string.Empty;
                break;

            default:
                StatusText = "Queued";
                StatusBrush = BrushMuted;
                SpeedText = string.Empty;
                EtaText = string.Empty;
                break;
        }

        ProgressBrush = rec.Status switch
        {
            DownloadStatus.Merging or DownloadStatus.Completed => ThemeManager.ProgressCompletedBrush,
            DownloadStatus.Paused or DownloadStatus.Pausing or DownloadStatus.Cancelled => ThemeManager.ProgressPausedBrush,
            DownloadStatus.Failed => ThemeManager.ProgressErrorBrush,
            _ => ThemeManager.ProgressActiveBrush
        };
    }

    public static string FormatRelativeDate(DateTime addedUtc)
    {
        var elapsed = DateTime.UtcNow - addedUtc;
        if (elapsed.TotalSeconds < 10) return "Just now";
        if (elapsed.TotalSeconds < 60) return $"{(int)elapsed.TotalSeconds}s ago";
        if (elapsed.TotalMinutes < 60)
        {
            int m = (int)elapsed.TotalMinutes;
            return m == 1 ? "1 min ago" : $"{m} mins ago";
        }
        if (elapsed.TotalHours < 24)
        {
            int h = (int)elapsed.TotalHours;
            return h == 1 ? "1 hour ago" : $"{h} hours ago";
        }
        if (elapsed.TotalDays < 2) return "Yesterday";
        return addedUtc.ToLocalTime().ToString("yyyy-MM-dd");
    }

    public static string FormatSize(double b)
    {
        if (b >= 1024d * 1024 * 1024) return $"{b / (1024d * 1024 * 1024):N2} GB";
        if (b >= 1024d * 1024) return $"{b / (1024d * 1024):N2} MB";
        if (b >= 1024d) return $"{b / 1024d:N1} KB";
        return $"{(int)b} B";
    }

    public static string FormatProgressSize(long done, long total)
    {
        const double gb = 1024d * 1024 * 1024;
        const double mb = 1024d * 1024;
        const double kb = 1024d;
        if (total >= gb) return $"{done / gb:0.0}/{total / gb:0.0} GB";
        if (total >= mb) return $"{done / mb:0.0}/{total / mb:0.0} MB";
        if (total >= kb) return $"{done / kb:0.#}/{total / kb:0.#} KB";
        return $"{done}/{total} B";
    }

    public static string FormatEta(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
            return string.Empty;
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (ts.TotalSeconds < 60)
            return $"{(int)Math.Ceiling(ts.TotalSeconds)}s";
        if (ts.TotalHours < 1)
            return ts.Seconds > 0 ? $"{ts.Minutes}m {ts.Seconds:00}s" : $"{ts.Minutes}m";
        if (ts.TotalDays < 1)
            return $"{(int)ts.TotalHours}h {ts.Minutes:00}m";
        return $"{(int)ts.TotalDays}d {ts.Hours:00}h";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
