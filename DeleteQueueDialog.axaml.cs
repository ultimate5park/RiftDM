using FluxDM.Engine;
using Avalonia.Controls;

namespace FluxDM;

public sealed record DeleteQueueChoice(bool Confirmed, bool PermanentlyDeleteDownloads);

public partial class DeleteQueueDialog : Window
{
    public DeleteQueueDialog() : this("Queue", 0) { }

    public DeleteQueueDialog(string queueName, int downloadCount)
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);

        TitleText.Text = $"Delete queue \"{queueName}\"?";

        if (downloadCount == 0)
        {
            SubText.Text = "This queue has no downloads.";
            PermanentDeleteCheck.IsVisible = false;
            FallbackNote.IsVisible = false;
        }
        else
        {
            SubText.Text = downloadCount == 1
                ? "This queue contains 1 download."
                : $"This queue contains {downloadCount} downloads.";
        }

        TitleBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        };

        CloseBtn.Click += (_, _) => Close(new DeleteQueueChoice(false, false));
        CancelBtn.Click += (_, _) => Close(new DeleteQueueChoice(false, false));
        DeleteBtn.Click += (_, _) => Close(new DeleteQueueChoice(
            Confirmed: true,
            PermanentlyDeleteDownloads: downloadCount > 0 && PermanentDeleteCheck.IsChecked == true));
    }
}
