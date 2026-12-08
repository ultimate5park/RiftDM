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
        RegisterHostBtn.Click += OnRegisterHostClick;
        OpenExtFolderBtn.Click += OnOpenExtFolderClick;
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

        StartWithWindowsCheck.IsChecked = s.StartWithWindows || StartupHelper.IsRegistered();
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
        ExtStatusText.Text = File.Exists(NativeHostRegistrar.ManifestPath)
            ? "Chrome & Edge host active"
            : "Click Repair Link to register host";
    }

    private void OnRegisterHostClick(object? sender, RoutedEventArgs e)
    {
        bool ok = NativeHostRegistrar.RegisterForCurrentUser(DownloadManager.Instance.Settings.ExtraExtensionId);
        ExtStatusText.Text = ok
            ? "Re-registered for Chrome, Edge & Brave!"
            : "Registration failed — check permissions.";
    }

    private void OnOpenExtFolderClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            string dir = NativeHostRegistrar.ExtensionFolderPath;
            if (!Directory.Exists(dir)) dir = AppContext.BaseDirectory;
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch { }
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

        bool startWin = StartWithWindowsCheck.IsChecked == true;
        StartupHelper.SetEnabled(startWin);
        s.StartWithWindows = startWin;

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
