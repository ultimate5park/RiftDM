using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using FluxDM.Engine;

namespace FluxDM;

public partial class App : Application
{
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _traySpeedLimitItem;
    private MainWindow? _mainWindow;
    private IClassicDesktopStyleApplicationLifetime? _desktop;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            DownloadManager.Instance.Initialize();
            StartupHelper.SyncPathIfEnabled(DownloadManager.Instance.Settings.StartWithWindows);
            NativeHostRegistrar.RegisterForCurrentUser(DownloadManager.Instance.Settings.ExtraExtensionId);

            _mainWindow = new MainWindow(Program.StartupRequest, RequestFullExit);

            bool launchHidden = Program.StartMinimized && Program.StartupRequest == null;
            if (!launchHidden)
            {
                desktop.MainWindow = _mainWindow;
            }

            SetupSystemTray();
        }

        base.OnFrameworkInitializationCompleted();
    }

    public void EnsureMainWindowAttached()
    {
        if (_desktop != null && _mainWindow != null && _desktop.MainWindow == null)
        {
            _desktop.MainWindow = _mainWindow;
        }
    }

    private void SetupSystemTray()
    {
        try
        {
            using var iconStream = AssetLoader.Open(new Uri("avares://FluxDM/Assets/fluxdm.ico"));
            var trayIcon = new TrayIcon
            {
                Icon = new WindowIcon(iconStream),
                ToolTipText = "FluxDM",
                IsVisible = true
            };

            var menu = new NativeMenu();

            var showItem = new NativeMenuItem("Show FluxDM");
            showItem.Click += (_, _) => _mainWindow?.RestoreFromTray();
            menu.Items.Add(showItem);

            var addUrlItem = new NativeMenuItem("Add URL...");
            addUrlItem.Click += (_, _) =>
            {
                _mainWindow?.RestoreFromTray();
                _mainWindow?.OpenCaptureDialog(null);
            };
            menu.Items.Add(addUrlItem);

            menu.Items.Add(new NativeMenuItemSeparator());

            var startQueueItem = new NativeMenuItem("Start Queue");
            startQueueItem.Click += (_, _) => DownloadManager.Instance.StartQueue();
            menu.Items.Add(startQueueItem);

            var pauseAllItem = new NativeMenuItem("Pause All");
            pauseAllItem.Click += (_, _) => DownloadManager.Instance.PauseAll();
            menu.Items.Add(pauseAllItem);

            _traySpeedLimitItem = new NativeMenuItem
            {
                ToggleType = NativeMenuItemToggleType.CheckBox
            };
            _traySpeedLimitItem.Click += (_, _) =>
            {
                var s = DownloadManager.Instance.Settings;
                DownloadManager.Instance.SetGlobalSpeedLimit(!s.SpeedLimitEnabled, s.SpeedLimitKBps);
                RefreshTraySpeedLimitLabel();
            };
            menu.Items.Add(_traySpeedLimitItem);
            RefreshTraySpeedLimitLabel();

            menu.Items.Add(new NativeMenuItemSeparator());

            var settingsItem = new NativeMenuItem("Settings...");
            settingsItem.Click += (_, _) =>
            {
                _mainWindow?.RestoreFromTray();
                _mainWindow?.OpenSettingsDialog();
            };
            menu.Items.Add(settingsItem);

            menu.Items.Add(new NativeMenuItemSeparator());

            var exitItem = new NativeMenuItem("Exit FluxDM");
            exitItem.Click += (_, _) => RequestFullExit();
            menu.Items.Add(exitItem);

            trayIcon.Menu = menu;
            trayIcon.Clicked += (_, _) => _mainWindow?.RestoreFromTray();

            _trayIcon = trayIcon;
            TrayIcon.SetIcons(this, new TrayIcons { trayIcon });
        }
        catch { }
    }

    public void RefreshTraySpeedLimitLabel()
    {
        if (_traySpeedLimitItem == null) return;
        var s = DownloadManager.Instance.Settings;
        _traySpeedLimitItem.IsChecked = s.SpeedLimitEnabled;
        _traySpeedLimitItem.Header = s.SpeedLimitEnabled
            ? $"Speed Limit ({s.SpeedLimitKBps} KB/s)"
            : $"Speed Limit (Off — {s.SpeedLimitKBps} KB/s)";
    }

    public void UpdateTrayTooltip(string text)
    {
        if (_trayIcon != null)
            _trayIcon.ToolTipText = text;
    }

    public void RequestFullExit()
    {
        try
        {
            if (_trayIcon != null)
            {
                _trayIcon.IsVisible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
                TrayIcon.SetIcons(this, new TrayIcons());
            }
        }
        catch { }

        _mainWindow?.PerformTrueShutdownAndClose();
        _desktop?.Shutdown();
    }
}
