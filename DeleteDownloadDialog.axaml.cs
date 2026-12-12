using Avalonia.Controls;
using FluxDM.Engine;

namespace FluxDM;

public sealed record DeleteDownloadChoice(bool Confirmed, bool DeleteFiles, bool DontAskAgain);

public partial class DeleteDownloadDialog : Window
{
    public DeleteDownloadDialog() : this("file.bin", 1, true, false) { }

    public DeleteDownloadDialog(string singleFileName, int count, bool anyFileOnDisk, bool defaultDeleteFiles)
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);

        if (count == 1)
        {
            TitleText.Text = $"Remove \"{singleFileName}\"?";
            SubText.Text = "Active transfers will be stopped and removed from your list.";
        }
        else
        {
            TitleText.Text = $"Remove {count} selected transfers?";
            SubText.Text = "Any active transfers in the selection will be stopped and removed from your list.";
        }

        DeleteFilesCheck.IsVisible = anyFileOnDisk;
        DeleteFilesCheck.IsChecked = anyFileOnDisk && defaultDeleteFiles;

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
            DontAskAgain: DontAskCheck.IsChecked == true));
    }
}
