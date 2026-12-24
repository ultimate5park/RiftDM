using RiftDM.Engine;
using Avalonia.Controls;

namespace RiftDM;

public sealed record ClearCompletedChoice(bool Confirmed, bool DeleteFiles, bool DontAskAgain, bool PermanentDelete = false);

public partial class ClearCompletedDialog : Window
{
    public ClearCompletedDialog() : this(0, false) { }

    public ClearCompletedDialog(int completedCount, bool defaultDeleteFiles)
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);

        MessageText.Text = completedCount == 1
            ? "Remove 1 completed download from the list?"
            : $"Remove {completedCount} completed downloads from the list?";

        DeleteFilesCheck.IsChecked = defaultDeleteFiles;
        PermanentDeleteCheck.IsVisible = defaultDeleteFiles;
        DeleteFilesCheck.IsCheckedChanged += (_, _) =>
        {
            PermanentDeleteCheck.IsVisible = DeleteFilesCheck.IsChecked == true;
            if (DeleteFilesCheck.IsChecked != true)
                PermanentDeleteCheck.IsChecked = false;
        };

        TitleBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        };

        CloseBtn.Click += (_, _) => Close(new ClearCompletedChoice(false, false, false));
        CancelBtn.Click += (_, _) => Close(new ClearCompletedChoice(false, false, false));
        ConfirmBtn.Click += (_, _) => Close(new ClearCompletedChoice(
            Confirmed: true,
            DeleteFiles: DeleteFilesCheck.IsChecked == true,
            DontAskAgain: DontAskAgainCheck.IsChecked == true,
            PermanentDelete: DeleteFilesCheck.IsChecked == true && PermanentDeleteCheck.IsChecked == true));
    }
}
