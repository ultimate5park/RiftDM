using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using RiftDM.Engine;
using RiftDM.Models;

namespace RiftDM;

public partial class FilePropertiesDialog : Window
{
    private readonly string _downloadId;
    private CancellationTokenSource? _hashCts;
    private string? _computedSha256;

    public FilePropertiesDialog() : this(string.Empty) { }

    public FilePropertiesDialog(string downloadId)
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);
        _downloadId = downloadId;

        TitleBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        };

        CloseBtn.Click += (_, _) => Close();
        CancelBtn.Click += (_, _) => Close();
        OpenFolderBtn.Click += OnOpenFolderClick;
        CopyUrlBtn.Click += OnCopyUrlClick;
        VerifyHashBtn.Click += OnVerifyHashClick;
        ExpectedHashBox.TextChanged += (_, _) => UpdateHashComparisonDisplay();
        SaveBtn.Click += OnSaveClick;
        Closed += (_, _) => { try { _hashCts?.Cancel(); } catch { } _hashCts?.Dispose(); };
        LocalSpeedLimitCheck.IsCheckedChanged += (_, _) =>
        {
            LocalSpeedLimitBox.IsEnabled = LocalSpeedLimitCheck.IsChecked == true;
        };

        Populate();
    }

    private void Populate()
    {
        var item = DownloadManager.Instance.GetById(_downloadId);
        if (item == null)
        {
            Close();
            return;
        }

        var rec = item.Record;
        PropFileNameText.Text = item.DisplayName;

        string sizeStr = rec.TotalBytes > 0
            ? $"{DownloadRowViewModel.FormatSize(rec.DownloadedBytes)} / {DownloadRowViewModel.FormatSize(rec.TotalBytes)} ({item.EffectiveProgressPercent:F1}%)"
            : DownloadRowViewModel.FormatSize(rec.DownloadedBytes);
        PropSummaryText.Text = $"Status: {rec.Status}   •   Size: {sizeStr}";

        // Select category
        int catIdx = 5;
        for (int i = 0; i < CategoryBox.Items.Count; i++)
        {
            if (CategoryBox.Items[i] is ComboBoxItem cbi &&
                string.Equals(cbi.Content?.ToString(), rec.Category, StringComparison.OrdinalIgnoreCase))
            {
                catIdx = i;
                break;
            }
        }
        CategoryBox.SelectedIndex = catIdx;

        // Populate queues
        QueueBox.Items.Clear();
        var queues = DownloadManager.Instance.GetQueues();
        int qSel = 0;
        for (int i = 0; i < queues.Count; i++)
        {
            QueueBox.Items.Add(new ComboBoxItem { Content = queues[i].Name, Tag = queues[i].Id });
            if (string.Equals(queues[i].Id, rec.QueueId, StringComparison.OrdinalIgnoreCase))
                qSel = i;
        }
        if (QueueBox.Items.Count > 0) QueueBox.SelectedIndex = qSel;

        string localPath = !string.IsNullOrWhiteSpace(rec.FinalPath)
            ? rec.FinalPath
            : (!string.IsNullOrWhiteSpace(rec.ResolvedFileName) ? Path.Combine(rec.SaveDir, rec.ResolvedFileName) : rec.SaveDir);
        SavePathBox.Text = localPath;

        bool isActive = rec.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging;
        AddressBox.Text = rec.Url;
        AddressBox.IsReadOnly = isActive;

        RefererBox.Text = rec.Headers?.Referer ?? rec.PageUrl ?? string.Empty;
        DescriptionBox.Text = rec.Description ?? string.Empty;

        bool hasLocalCap = rec.SpeedLimitKBps > 0;
        LocalSpeedLimitCheck.IsChecked = hasLocalCap;
        LocalSpeedLimitBox.Value = hasLocalCap ? rec.SpeedLimitKBps : DownloadManager.Instance.Settings.SpeedLimitKBps;
        LocalSpeedLimitBox.IsEnabled = hasLocalCap;

        ResumeCapText.Text = $"Resume capability: {(rec.RangesSupported ? "Yes" : "No")}";
        EngineMetaText.Text = rec.UseYtDlp
            ? "Engine: Native Media / Stream"
            : $"Engine: Direct Sparse Dynamic ({rec.Connections} conns)";

        AddedDateText.Text = $"Added: {rec.AddedUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
        CompletedDateText.Text = rec.CompletedUtc.HasValue
            ? $"Completed: {rec.CompletedUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm}"
            : "Completed: —";

        bool fileReady = rec.Status == DownloadStatus.Completed && !string.IsNullOrWhiteSpace(rec.FinalPath) && File.Exists(rec.FinalPath);
        ChecksumSection.IsVisible = fileReady;
    }

    private void OnOpenFolderClick(object? sender, RoutedEventArgs e)
    {
        var item = DownloadManager.Instance.GetById(_downloadId);
        if (item == null) return;
        try
        {
            if (!string.IsNullOrWhiteSpace(item.Record.FinalPath) && File.Exists(item.Record.FinalPath))
            {
                Process.Start(new ProcessStartInfo(SystemPowerHelper.ExplorerExePath, $"/select,\"{item.Record.FinalPath}\"") { UseShellExecute = true });
            }
            else if (Directory.Exists(item.Record.SaveDir))
            {
                Process.Start(new ProcessStartInfo(SystemPowerHelper.ExplorerExePath, $"\"{item.Record.SaveDir}\"") { UseShellExecute = true });
            }
        }
        catch { }
    }

    private async void OnCopyUrlClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var clip = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clip != null && !string.IsNullOrWhiteSpace(AddressBox.Text))
                await clip.SetTextAsync(AddressBox.Text.Trim());
        }
        catch { }
    }

    private async void OnVerifyHashClick(object? sender, RoutedEventArgs e)
    {
        var item = DownloadManager.Instance.GetById(_downloadId);
        string? path = item?.Record.FinalPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        if (!string.IsNullOrEmpty(_computedSha256))
        {
            UpdateHashComparisonDisplay();
            return;
        }

        VerifyHashBtn.IsEnabled = false;
        HashResultText.IsVisible = true;
        HashResultText.Foreground = ThemeManager.StatusActiveBrush;
        HashResultText.Text = "Calculating SHA-256...";

        _hashCts?.Cancel();
        _hashCts?.Dispose();
        _hashCts = new CancellationTokenSource();
        var token = _hashCts.Token;

        try
        {
            string hex = await Task.Run(async () =>
            {
                await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 512 * 1024, useAsync: true);
                byte[] hash = await SHA256.HashDataAsync(fs, token).ConfigureAwait(false);
                return Convert.ToHexString(hash).ToLowerInvariant();
            }, token);

            _computedSha256 = hex;
            UpdateHashComparisonDisplay();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            HashResultText.Foreground = ThemeManager.StatusErrorBrush;
            HashResultText.Text = "Hash failed: " + ex.Message;
        }
        finally
        {
            VerifyHashBtn.IsEnabled = true;
        }
    }

    private void UpdateHashComparisonDisplay()
    {
        if (string.IsNullOrEmpty(_computedSha256)) return;

        HashResultText.IsVisible = true;
        string expected = (ExpectedHashBox.Text ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(expected))
        {
            HashResultText.Foreground = ThemeManager.StatusMutedBrush;
            HashResultText.Text = _computedSha256;
            ToolTip.SetTip(HashResultText, _computedSha256);
        }
        else if (string.Equals(expected, _computedSha256, StringComparison.OrdinalIgnoreCase))
        {
            HashResultText.Foreground = ThemeManager.StatusCompletedBrush;
            HashResultText.Text = $"Verified — SHA-256 matches ({_computedSha256[..16]}...)";
            ToolTip.SetTip(HashResultText, _computedSha256);
        }
        else
        {
            HashResultText.Foreground = ThemeManager.StatusErrorBrush;
            HashResultText.Text = $"Mismatch — file hash is {_computedSha256[..16]}...";
            ToolTip.SetTip(HashResultText, _computedSha256);
        }
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        string? cat = (CategoryBox.SelectedItem as ComboBoxItem)?.Content?.ToString();
        string? qid = (QueueBox.SelectedItem as ComboBoxItem)?.Tag as string;
        int cap = LocalSpeedLimitCheck.IsChecked == true ? LocalSpeedLimitBox.Value : 0;

        DownloadManager.Instance.UpdateProperties(
            _downloadId,
            AddressBox.Text,
            RefererBox.Text,
            cat,
            qid,
            DescriptionBox.Text,
            cap);

        Close();
    }
}
