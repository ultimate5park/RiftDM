using System;
using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using FluxDM.Engine;

namespace FluxDM;

public partial class SettingsDialog : Window
{
    public SettingsDialog()
    {
        InitializeComponent();
        LoadFromSettings();

        TitleBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        };

        GlobalSpeedLimitCheck.IsCheckedChanged += (_, _) =>
        {
            GlobalSpeedLimitBox.IsEnabled = GlobalSpeedLimitCheck.IsChecked == true;
        };

        CloseBtn.Click += (_, _) => Close();
        CancelBtn.Click += (_, _) => Close();
        BrowseDirBtn.Click += OnBrowseDirClick;
        OpenToolsBtn.Click += OnOpenToolsClick;
        SaveBtn.Click += OnSaveClick;
    }

    private void LoadFromSettings()
    {
        var s = DownloadManager.Instance.Settings;
        DefaultDirBox.Text = s.DefaultSaveDir;
        DefaultConnBox.Value = s.DefaultConnections;
        AdaptiveCheck.IsChecked = s.AdaptiveConnections;
        MaxConcBox.Value = s.MaxConcurrentDownloads;
        AutoCloseCheck.IsChecked = s.AutoCloseWhenFinished;

        GlobalSpeedLimitCheck.IsChecked = s.SpeedLimitEnabled;
        GlobalSpeedLimitBox.Value = s.SpeedLimitKBps;
        GlobalSpeedLimitBox.IsEnabled = s.SpeedLimitEnabled;

        CloseToTrayCheck.IsChecked = s.CloseToTray;
        MinimizeToTrayCheck.IsChecked = s.MinimizeToTray;
        AskBeforeClearCheck.IsChecked = !s.SkipClearCompletedConfirm;
        ClearDeleteFilesCheck.IsChecked = s.ClearCompletedAlsoDeleteFiles;

        string targetTag = s.DuplicateDownloadAction.ToString();
        int selIdx = 0;
        for (int i = 0; i < DuplicateActionBox.Items.Count; i++)
        {
            if (DuplicateActionBox.Items[i] is ComboBoxItem cbi &&
                string.Equals(cbi.Tag?.ToString(), targetTag, StringComparison.OrdinalIgnoreCase))
            {
                selIdx = i;
                break;
            }
        }
        DuplicateActionBox.SelectedIndex = selIdx;

        string ytStatus = YtDlpDetector.FindExecutable("yt-dlp.exe") != null ? "Installed" : "Auto-downloads on first video";
        string ffStatus = YtDlpDetector.FindExecutable("ffmpeg.exe") != null ? "Installed" : "Optional (drop in Tools folder for 1080p+)";
        ToolsStatusText.Text = $"yt-dlp: {ytStatus}\nffmpeg: {ffStatus}";
    }

    private async void OnBrowseDirClick(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Default Download Folder",
            AllowMultiple = false
        });

        if (folders.Count > 0)
        {
            string? path = folders[0].TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
                DefaultDirBox.Text = path;
        }
    }

    private void OnOpenToolsClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.ToolsRoot);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppSettings.ToolsRoot}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        var s = DownloadManager.Instance.Settings;
        string dir = DefaultDirBox.Text?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(dir))
            s.DefaultSaveDir = dir;

        s.DefaultConnections = DefaultConnBox.Value;
        s.AdaptiveConnections = AdaptiveCheck.IsChecked == true;
        s.MaxConcurrentDownloads = MaxConcBox.Value;
        s.AutoCloseWhenFinished = AutoCloseCheck.IsChecked == true;

        if (DuplicateActionBox.SelectedItem is ComboBoxItem cbi &&
            Enum.TryParse<DuplicateAction>(cbi.Tag?.ToString(), true, out var dupAct))
        {
            s.DuplicateDownloadAction = dupAct;
        }

        s.CloseToTray = CloseToTrayCheck.IsChecked == true;
        s.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
        s.SkipClearCompletedConfirm = AskBeforeClearCheck.IsChecked != true;
        s.ClearCompletedAlsoDeleteFiles = ClearDeleteFilesCheck.IsChecked == true;

        DownloadManager.Instance.SetGlobalSpeedLimit(
            GlobalSpeedLimitCheck.IsChecked == true,
            GlobalSpeedLimitBox.Value);

        if (Application.Current is App app)
            app.RefreshTraySpeedLimitLabel();

        Close();
    }
}
