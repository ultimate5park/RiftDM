using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FluxDM.Engine;

namespace FluxDM;

public partial class CaptureWindow : Window
{
    private static readonly Regex HttpUrlRegex = new(@"^https?://\S+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly DispatcherTimer _clipTimer;
    private string _lastClipUrl = string.Empty;
    private string _autoName = string.Empty;

    public CaptureWindow()
    {
        InitializeComponent();

        DirBox.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

        TitleBar.PointerPressed += OnTitleBarPointerPressed;
        MinBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        CloseBtn.Click += (_, _) => Close();

        UrlBox.TextChanged += OnUrlTextChanged;
        BrowseBtn.Click += OnBrowseClick;
        StartBtn.Click += OnStartClick;
        LaterBtn.Click += OnLaterClick;
        CancelBtn.Click += (_, _) => Close();

        Opened += OnWindowOpened;
        Closed += (_, _) => _clipTimer.Stop();

        _clipTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        _clipTimer.Tick += async (_, _) => await TryAutoPasteClipboardAsync();
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        await TryAutoPasteClipboardAsync();
        _clipTimer.Start();
    }

    private void OnUrlTextChanged(object? sender, TextChangedEventArgs e)
    {
        string url = UrlBox.Text?.Trim() ?? string.Empty;
        if (NameBox.Text == _autoName || string.IsNullOrWhiteSpace(NameBox.Text))
        {
            string guessed = FastEngine.GuessFileNameFromUrl(url);
            _autoName = guessed;
            NameBox.Text = guessed;
        }
    }

    private async Task TryAutoPasteClipboardAsync()
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard == null) return;
            string? raw = await clipboard.GetTextAsync();
            if (string.IsNullOrWhiteSpace(raw)) return;

            string clip = raw.Trim();
            if (HttpUrlRegex.IsMatch(clip) && clip != _lastClipUrl)
            {
                _lastClipUrl = clip;
                if ((UrlBox.Text?.Trim() ?? string.Empty) != clip)
                {
                    UrlBox.Text = clip;
                    NoticeText.Text = "URL captured from clipboard.";
                }
            }
        }
        catch
        {
            // Ignore transient clipboard lock
        }
    }

    private async void OnBrowseClick(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Download Folder",
            AllowMultiple = false
        });

        if (folders.Count > 0)
        {
            string? path = folders[0].TryGetLocalPath();
            if (!string.IsNullOrEmpty(path))
                DirBox.Text = path;
        }
    }

    private void OnStartClick(object? sender, RoutedEventArgs e)
    {
        string url = UrlBox.Text?.Trim() ?? string.Empty;
        if (!HttpUrlRegex.IsMatch(url))
        {
            NoticeText.Text = "Please enter a valid http:// or https:// URL.";
            return;
        }

        string saveDir = DirBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(saveDir))
            saveDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

        string customName = NameBox.Text?.Trim() ?? string.Empty;

        _clipTimer.Stop();

        var downloadWin = new DownloadWindow(url, saveDir, customName, connections: 8);
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = downloadWin;
        }

        downloadWin.Show();
        Close();
    }

    private void OnLaterClick(object? sender, RoutedEventArgs e)
    {
        string url = UrlBox.Text?.Trim() ?? string.Empty;
        if (!HttpUrlRegex.IsMatch(url))
        {
            NoticeText.Text = "Enter a valid URL before saving to Download Later.";
            return;
        }

        string saveDir = DirBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(saveDir))
            saveDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

        string fileName = NameBox.Text?.Trim() ?? string.Empty;

        try
        {
            QueueStore.Add(url, saveDir, fileName);
            NoticeText.Text = "Saved to Download Later queue (%APPDATA%\\FluxDM\\queue.json).";
        }
        catch (Exception ex)
        {
            NoticeText.Text = "Could not save to queue: " + ex.Message;
        }
    }
}
