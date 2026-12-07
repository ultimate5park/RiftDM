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

    private string _fileName = string.Empty;
    private string _sizeText = "--";
    private string _statusText = "Queued";
    private string _speedText = string.Empty;
    private string _etaText = string.Empty;
    private string _percentText = "0%";
    private double _progressValue;
    private string _category = "Other";
    private IBrush _statusBrush = BrushMuted;
    private DownloadStatus _status;

    public DownloadRowViewModel(ManagedDownload item)
    {
        Id = item.Record.Id;
        UpdateFrom(item);
    }

    public string FileName { get => _fileName; private set => SetField(ref _fileName, value); }
    public string SizeText { get => _sizeText; private set => SetField(ref _sizeText, value); }
    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }
    public string SpeedText { get => _speedText; private set => SetField(ref _speedText, value); }
    public string EtaText { get => _etaText; private set => SetField(ref _etaText, value); }
    public string PercentText { get => _percentText; private set => SetField(ref _percentText, value); }
    public double ProgressValue { get => _progressValue; private set => SetField(ref _progressValue, value); }
    public string Category { get => _category; private set => SetField(ref _category, value); }
    public IBrush StatusBrush { get => _statusBrush; private set => SetField(ref _statusBrush, value); }
    public DownloadStatus Status { get => _status; private set => SetField(ref _status, value); }

    public void UpdateFrom(ManagedDownload item)
    {
        var rec = item.Record;
        Status = rec.Status;
        FileName = item.DisplayName;
        Category = rec.Category;

        long total = rec.TotalBytes;
        long done = rec.DownloadedBytes;

        if (total > 0)
        {
            double pct = Math.Clamp((double)done / total * 100.0, 0.0, 100.0);
            ProgressValue = pct;
            PercentText = $"{pct:F1}%";
            SizeText = FormatSize(total);
        }
        else if (rec.Status == DownloadStatus.Completed)
        {
            ProgressValue = 100;
            PercentText = "100%";
            SizeText = FormatSize(done);
        }
        else
        {
            ProgressValue = 0;
            PercentText = "--";
            SizeText = done > 0 ? FormatSize(done) : "--";
        }

        switch (rec.Status)
        {
            case DownloadStatus.Downloading:
                StatusText = item.Engine != null ? $"Downloading ({item.Engine.Active})" : "Downloading";
                StatusBrush = BrushCyan;
                SpeedText = $"{FormatSize(item.SpeedBytesPerSec)}/s";
                EtaText = (total > 0 && item.SpeedBytesPerSec > 0)
                    ? TimeSpan.FromSeconds(Math.Max(0, (total - done) / item.SpeedBytesPerSec)).ToString(@"hh\:mm\:ss")
                    : "--:--:--";
                break;

            case DownloadStatus.Probing:
                StatusText = "Connecting...";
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
                ProgressValue = 100;
                PercentText = "100%";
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
