using System;
using System.Diagnostics;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using FluxDM.Engine;
using FluxDM.Models;

namespace FluxDM;

public partial class FilePropertiesDialog : Window
{
    private readonly string _downloadId;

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
        SaveBtn.Click += OnSaveClick;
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
            ? "Engine: yt-dlp (streaming)"
            : $"Engine: Direct Sparse 8 MB ({rec.Connections} conns)";

        AddedDateText.Text = $"Added: {rec.AddedUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
        CompletedDateText.Text = rec.CompletedUtc.HasValue
            ? $"Completed: {rec.CompletedUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm}"
            : "Completed: —";
    }

    private void OnOpenFolderClick(object? sender, RoutedEventArgs e)
    {
        var item = DownloadManager.Instance.GetById(_downloadId);
        if (item == null) return;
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
