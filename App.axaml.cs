using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using RiftDM.Engine;

namespace RiftDM;

public partial class App : Application
{
    private TrayIcon? _trayIcon;
    private NativeMenu? _trayMenu;
    private NativeMenuItem? _restoreSingleOrSubItem;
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

            AppVersionInfo.SetBuildChannel(RiftBuildInfo.BuildChannel);
            DownloadManager.Instance.Initialize();
            ThemeManager.ApplyToApplication(DownloadManager.Instance.Settings);
            StartupHelper.SyncPathIfEnabled(DownloadManager.Instance.Settings.StartWithWindows);
            NativeHostRegistrar.RegisterForCurrentUser(DownloadManager.Instance.Settings.ExtraExtensionId);
            AutoUpdateScheduler.Instance.Start(RiftBuildInfo.RepoSlug);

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
            using var iconStream = AssetLoader.Open(new Uri("avares://RiftDM/Assets/riftdm.ico"));
            var trayIcon = new TrayIcon
            {
                Icon = new WindowIcon(iconStream),
                ToolTipText = AppVersionInfo.IsPreRelease ? $"RiftDM {AppVersionInfo.DisplayVersionWithV}" : "RiftDM",
                IsVisible = true
            };

            var menu = new NativeMenu();

            var showItem = new NativeMenuItem("Open RiftDM");
            showItem.Click += (_, _) => _mainWindow?.RestoreFromTray();
            menu.Items.Add(showItem);

            var restoreItem = new NativeMenuItem("Restore") { IsVisible = false };
            menu.Items.Add(restoreItem);
            _restoreSingleOrSubItem = restoreItem;

            var addUrlItem = new NativeMenuItem("New Download...");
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

            menu.Items.Add(new NativeMenuItemSeparator());

            var settingsItem = new NativeMenuItem("Settings...");
            settingsItem.Click += (_, _) =>
            {
                _mainWindow?.RestoreFromTray();
                _mainWindow?.OpenSettingsDialog();
            };
            menu.Items.Add(settingsItem);

            menu.Items.Add(new NativeMenuItemSeparator());

            var exitItem = new NativeMenuItem("Exit");
            exitItem.Click += (_, _) => RequestFullExit();
            menu.Items.Add(exitItem);

            menu.Opening += (_, _) => RefreshTrayMenu();
            _trayMenu = menu;
            trayIcon.Menu = menu;
            trayIcon.Clicked += (_, _) => _mainWindow?.RestoreFromTray();

            _trayIcon = trayIcon;
            TrayIcon.SetIcons(this, new TrayIcons { trayIcon });
            RefreshTrayMenu();
        }
        catch { }
    }

    public void RefreshTrayMenu()
    {
        if (_trayMenu == null || _restoreSingleOrSubItem == null || _mainWindow == null)
            return;

        try
        {
            int idx = _trayMenu.Items.IndexOf(_restoreSingleOrSubItem);
            if (idx < 0) return;

            var hidden = _mainWindow.GetHiddenDownloadDialogs();
            NativeMenuItem next;
            if (hidden.Count == 0)
            {
                next = new NativeMenuItem("Restore") { IsVisible = false };
            }
            else if (hidden.Count == 1)
            {
                var (id, label) = hidden[0];
                next = new NativeMenuItem($"Restore: {label}");
                next.Click += (_, _) => _mainWindow?.RestoreHiddenDownloadDialog(id);
            }
            else
            {
                var sub = new NativeMenu();
                foreach (var (id, label) in hidden)
                {
                    string targetId = id;
                    var item = new NativeMenuItem(label);
                    item.Click += (_, _) => _mainWindow?.RestoreHiddenDownloadDialog(targetId);
                    sub.Items.Add(item);
                }
                sub.Items.Add(new NativeMenuItemSeparator());
                var allItem = new NativeMenuItem("Restore All");
                allItem.Click += (_, _) => _mainWindow?.RestoreAllHiddenDownloadDialogs();
                sub.Items.Add(allItem);

                next = new NativeMenuItem($"Restore ({hidden.Count})") { Menu = sub };
            }

            _trayMenu.Items[idx] = next;
            _restoreSingleOrSubItem = next;
        }
        catch { }
    }

    public void UpdateTrayTooltip(string text)
    {
        if (_trayIcon != null)
            _trayIcon.ToolTipText = text;
    }

    public void RequestFullExit()
    {
        try { AutoUpdateScheduler.Instance.Stop(); } catch { }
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
