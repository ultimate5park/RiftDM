using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using FluxDM.Engine;

namespace FluxDM.Models;

public sealed class DownloadRowViewModel : INotifyPropertyChanged
{
    private static readonly IBrush BrushCyan = new SolidColorBrush(Color.Parse("#38BDF8"));
    private static readonly IBrush BrushGreen = new SolidColorBrush(Color.Parse("#4ADE80"));
    private static readonly IBrush BrushAmber = new SolidColorBrush(Color.Parse("#FBBF24"));
    private static readonly IBrush BrushRed = new SolidColorBrush(Color.Parse("#F87171"));
    private static readonly IBrush BrushMuted = new SolidColorBrush(Color.Parse("#94A3B8"));

    public string Id { get; }
    public ColumnLayoutState Layout { get; }

    private string _fileName = string.Empty;
    private string _sizeText = "—";
    private string _statusText = "Queued";
    private string _speedText = string.Empty;
    private string _etaText = string.Empty;
    private string _percentText = "0%";
    private double _progressValue;
    private bool _showProgressBar;
    private bool _showProgressTextOnly = true;
    private string _category = "Other";
    private string _sourceText = "Direct";
    private string _dateAddedText = string.Empty;
    private string _saveDirText = string.Empty;
    private string _urlText = string.Empty;
    private IBrush _statusBrush = BrushMuted;
    private DownloadStatus _status;

    public DownloadRowViewModel(ManagedDownload item, ColumnLayoutState layout)
    {
        Id = item.Record.Id;
        Layout = layout;
        UpdateFrom(item);
    }

    public string FileName { get => _fileName; private set => SetField(ref _fileName, value); }
    public string SizeText { get => _sizeText; private set => SetField(ref _sizeText, value); }
    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }
    public string SpeedText { get => _speedText; private set => SetField(ref _speedText, value); }
    public string EtaText { get => _etaText; private set => SetField(ref _etaText, value); }
    public string PercentText { get => _percentText; private set => SetField(ref _percentText, value); }
    public double ProgressValue { get => _progressValue; private set => SetField(ref _progressValue, value); }
    public bool ShowProgressBar { get => _showProgressBar; private set => SetField(ref _showProgressBar, value); }
    public bool ShowProgressTextOnly { get => _showProgressTextOnly; private set => SetField(ref _showProgressTextOnly, value); }
    public string Category { get => _category; private set => SetField(ref _category, value); }
    public string SourceText { get => _sourceText; private set => SetField(ref _sourceText, value); }
    public string DateAddedText { get => _dateAddedText; private set => SetField(ref _dateAddedText, value); }
    public string SaveDirText { get => _saveDirText; private set => SetField(ref _saveDirText, value); }
    public string UrlText { get => _urlText; private set => SetField(ref _urlText, value); }
    public IBrush StatusBrush { get => _statusBrush; private set => SetField(ref _statusBrush, value); }
    public DownloadStatus Status { get => _status; private set => SetField(ref _status, value); }

    public void UpdateFrom(ManagedDownload item)
    {
        var rec = item.Record;
        Status = rec.Status;
        FileName = item.DisplayName;
        Category = rec.Category;
        SourceText = rec.UseYtDlp ? "yt-dlp" : "Direct";
        DateAddedText = rec.AddedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        SaveDirText = rec.SaveDir;
        UrlText = rec.Url;

        long total = rec.TotalBytes;
        long done = rec.DownloadedBytes;

        double pct = 0;
        bool hasKnownProgress = false;

        if (rec.Status == DownloadStatus.Completed)
        {
            pct = 100.0;
            hasKnownProgress = true;
            SizeText = (total > 0 ? FormatSize(total) : (done > 0 ? FormatSize(done) : "—"));
        }
        else if (total > 0)
        {
            pct = Math.Clamp((double)done / total * 100.0, 0.0, 100.0);
            hasKnownProgress = true;
            SizeText = FormatSize(total);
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

        // Only show the graphical progress bar while actively downloading/paused/finalizing;
        // once completed or idle, show clean tabular values matching each column type.
        bool activeBar = rec.Status is DownloadStatus.Downloading or DownloadStatus.Paused or DownloadStatus.Pausing or DownloadStatus.Merging
                         && hasKnownProgress;
        ShowProgressBar = activeBar;
        ShowProgressTextOnly = !activeBar;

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
                    StatusText = item.LiveStatusOverride;
                else if (rec.UseYtDlp)
                    StatusText = "Downloading (yt-dlp)";
                else
                    StatusText = item.Engine != null ? $"Downloading ({item.Engine.Active})" : "Downloading";
                StatusBrush = BrushCyan;
                SpeedText = item.SpeedBytesPerSec > 0 ? $"{FormatSize(item.SpeedBytesPerSec)}/s" : string.Empty;

                if (rec.UseYtDlp && item.YtDlpEtaSeconds >= 0)
                {
                    EtaText = TimeSpan.FromSeconds(item.YtDlpEtaSeconds).ToString(@"hh\:mm\:ss");
                }
                else if (total > 0 && item.SpeedBytesPerSec > 0)
                {
                    EtaText = TimeSpan.FromSeconds(Math.Max(0, (total - done) / item.SpeedBytesPerSec)).ToString(@"hh\:mm\:ss");
                }
                else
                {
                    EtaText = string.Empty;
                }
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
    }

    public static string FormatSize(double b)
    {
        if (b >= 1024d * 1024 * 1024) return $"{b / (1024d * 1024 * 1024):N2} GB";
        if (b >= 1024d * 1024) return $"{b / (1024d * 1024):N2} MB";
        if (b >= 1024d) return $"{b / 1024d:N1} KB";
        return $"{(int)b} B";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
