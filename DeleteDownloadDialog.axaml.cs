using Avalonia.Controls;
using RiftDM.Engine;

namespace RiftDM;

public sealed record DeleteDownloadChoice(bool Confirmed, bool DeleteFiles, bool DontAskAgain, bool PermanentDelete = false);

public partial class DeleteDownloadDialog : Window
{
    public DeleteDownloadDialog() : this("file.bin", 1, true, false) { }

    public DeleteDownloadDialog(string singleFileName, int count, bool anyFileOnDisk, bool defaultDeleteFiles)
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);

        MessageText.Text = count == 1
            ? $"Remove \"{singleFileName}\" from the list?"
            : $"Remove {count} selected downloads from the list?";

        DeleteFilesCheck.IsVisible = anyFileOnDisk;
        DeleteFilesCheck.IsChecked = anyFileOnDisk && defaultDeleteFiles;
        PermanentDeleteCheck.IsVisible = anyFileOnDisk && DeleteFilesCheck.IsChecked == true;
        DeleteFilesCheck.IsCheckedChanged += (_, _) =>
        {
            PermanentDeleteCheck.IsVisible = anyFileOnDisk && DeleteFilesCheck.IsChecked == true;
            if (DeleteFilesCheck.IsChecked != true)
                PermanentDeleteCheck.IsChecked = false;
        };

        TitleBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        };

        CloseBtn.Click += (_, _) => Close(new DeleteDownloadChoice(false, false, false));
        CancelBtn.Click += (_, _) => Close(new DeleteDownloadChoice(false, false, false));
        ConfirmBtn.Click += (_, _) => Close(new DeleteDownloadChoice(
            Confirmed: true,
            DeleteFiles: anyFileOnDisk && DeleteFilesCheck.IsChecked == true,
            DontAskAgain: DontAskCheck.IsChecked == true,
            PermanentDelete: anyFileOnDisk && DeleteFilesCheck.IsChecked == true && PermanentDeleteCheck.IsChecked == true));
    }
}
