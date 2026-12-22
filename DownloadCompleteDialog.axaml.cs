using System;
using System.Diagnostics;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using RiftDM.Engine;

namespace RiftDM;

public partial class DownloadCompleteDialog : Window
{
    private readonly string _filePath;

    public DownloadCompleteDialog() : this(string.Empty, 0) { }

    public DownloadCompleteDialog(string filePath, long downloadedBytes)
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);

        _filePath = filePath ?? string.Empty;
        bool exists = !string.IsNullOrWhiteSpace(_filePath) && File.Exists(_filePath);

        long finalBytes = downloadedBytes;
        if (finalBytes <= 0 && exists)
        {
            try { finalBytes = new FileInfo(_filePath).Length; } catch { }
        }

        string fileName = !string.IsNullOrWhiteSpace(_filePath) ? Path.GetFileName(_filePath) : "Download";
        Title = $"Download Complete - {fileName}";

        SizeSummaryText.Text = $"Downloaded {FormatSize(finalBytes)} ({finalBytes:N0} Bytes)";
        SavedPathBox.Text = _filePath;
        ToolTip.SetTip(SavedPathBox, _filePath);

        OpenBtn.IsEnabled = exists;
        OpenWithBtn.IsEnabled = exists;
        OpenFolderBtn.IsEnabled = exists || (!string.IsNullOrWhiteSpace(_filePath) && Directory.Exists(Path.GetDirectoryName(_filePath)));

        TitleBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        };

        MinBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        CloseTitleBtn.Click += (_, _) => Close();
        CloseBtn.Click += (_, _) => Close();
        OpenBtn.Click += OnOpenClick;
        OpenWithBtn.Click += OnOpenWithClick;
        OpenFolderBtn.Click += OnOpenFolderClick;
    }

    private void OnOpenClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_filePath) || !File.Exists(_filePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo(_filePath) { UseShellExecute = true });
            Close();
        }
        catch { }
    }

    private void OnOpenWithClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_filePath) || !File.Exists(_filePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo(SystemPowerHelper.SystemExePath("rundll32.exe"), $"shell32.dll,OpenAs_RunDLL \"{_filePath}\"")
            {
                UseShellExecute = false
            });
        }
        catch { }
    }

    private void OnOpenFolderClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_filePath) && File.Exists(_filePath))
            {
                Process.Start(new ProcessStartInfo(SystemPowerHelper.ExplorerExePath, $"/select,\"{_filePath}\"") { UseShellExecute = true });
                Close();
            }
            else
            {
                string? dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    Process.Start(new ProcessStartInfo(SystemPowerHelper.ExplorerExePath, $"\"{dir}\"") { UseShellExecute = true });
                    Close();
                }
            }
        }
        catch { }
    }

    private static string FormatSize(long b)
    {
        if (b >= 1024L * 1024 * 1024) return $"{b / (1024d * 1024 * 1024):N2} GB";
        if (b >= 1024L * 1024) return $"{b / (1024d * 1024):N2} MB";
        if (b >= 1024L) return $"{b / 1024d:N1} KB";
        return $"{b} B";
    }
}
