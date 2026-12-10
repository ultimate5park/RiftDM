using FluxDM.Engine;
using Avalonia.Controls;

namespace FluxDM;

public sealed record ClearCompletedChoice(bool Confirmed, bool DeleteFiles, bool DontAskAgain);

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
            DontAskAgain: DontAskAgainCheck.IsChecked == true));
    }
}
