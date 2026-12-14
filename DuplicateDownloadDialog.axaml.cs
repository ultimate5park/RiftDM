using System.IO;
using Avalonia.Controls;
using RiftDM.Engine;
using RiftDM.Models;

namespace RiftDM;

public sealed record DuplicateDialogChoice(bool Confirmed, DuplicateAction Action, bool RememberChoice);

public partial class DuplicateDownloadDialog : Window
{
    public DuplicateDownloadDialog() : this(new DuplicateCheckResult(null, null), "file.bin") { }

    public DuplicateDownloadDialog(DuplicateCheckResult dup, string incomingName)
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);

        if (dup.ExistingDownload != null)
        {
            var item = dup.ExistingDownload;
            var rec = item.Record;
            ExistingNameText.Text = item.DisplayName;
            string sizeStr = rec.TotalBytes > 0
                ? $"{DownloadRowViewModel.FormatSize(rec.DownloadedBytes)} / {DownloadRowViewModel.FormatSize(rec.TotalBytes)}"
                : DownloadRowViewModel.FormatSize(rec.DownloadedBytes);
            string loc = !string.IsNullOrWhiteSpace(rec.FinalPath)
                ? (Path.GetDirectoryName(rec.FinalPath) ?? rec.SaveDir)
                : rec.SaveDir;
            ExistingMetaText.Text = $"In RiftDM ({rec.Status})   •   {sizeStr}   •   {loc}";
            ToolTip.SetTip(ExistingMetaText, !string.IsNullOrWhiteSpace(rec.FinalPath) ? rec.FinalPath : loc);

            OptShowOrResume.Content = rec.Status == DownloadStatus.Completed
                ? "Download is already complete — show Download Complete dialog"
                : "Resume existing download instead of creating a duplicate";
        }
        else if (!string.IsNullOrWhiteSpace(dup.ExistingFilePath))
        {
            ExistingNameText.Text = Path.GetFileName(dup.ExistingFilePath);
            long len = File.Exists(dup.ExistingFilePath) ? new FileInfo(dup.ExistingFilePath).Length : 0;
            string folder = Path.GetDirectoryName(dup.ExistingFilePath) ?? dup.ExistingFilePath;
            ExistingMetaText.Text = $"Existing file ({DownloadRowViewModel.FormatSize(len)})   •   {folder}";
            ToolTip.SetTip(ExistingMetaText, dup.ExistingFilePath);
            OptShowOrResume.Content = "File already exists — show Download Complete dialog";
        }
        else
        {
            ExistingNameText.Text = incomingName;
            ExistingMetaText.Text = "Duplicate entry found.";
        }

        TitleBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        };

        CloseBtn.Click += (_, _) => Close(new DuplicateDialogChoice(false, DuplicateAction.Ask, false));
        CancelBtn.Click += (_, _) => Close(new DuplicateDialogChoice(false, DuplicateAction.Ask, false));
        OkBtn.Click += (_, _) =>
        {
            DuplicateAction action = OptNumbered.IsChecked == true
                ? DuplicateAction.AddNumbered
                : (OptOverwrite.IsChecked == true ? DuplicateAction.Overwrite : DuplicateAction.ShowCompleteOrResume);

            Close(new DuplicateDialogChoice(true, action, RememberCheck.IsChecked == true));
        };
    }
}
