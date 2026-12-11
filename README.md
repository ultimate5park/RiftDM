# FluxDM v21 (.NET 10 LTS • Modern UI Refresh • Multi-Select • Zero Warnings)

High-performance, Native AOT Windows download manager with dynamic work-stealing segmentation, pure C# MP4/HLS muxing, Mica/Acrylic/Frosted Glass theming, and Chrome/Edge Manifest V3 integration.

## What's New in v21
- **Frameless Icon-Above-Label Command Bar (`MainWindow`):** Replaced boxed text toolbar buttons with clean monochrome vector icons above compact labels and a highlighted `New Download` pill.
- **Two-Line Transfer Rows & Multi-Select Checkboxes (`DownloadRowViewModel` + `MainWindow`):** Crisp `42px` rows featuring file-type vector icons, secondary category/queue subtitles, human-friendly relative timestamps (`59s ago`, `Yesterday`), row checkboxes + Select All header checkbox, and batch Resume/Pause/Cancel/Remove/Queue assignment.
- **Clutter-Free Completed Separation & Live Sidebar Counts:** Completed transfers automatically leave Queue lists and stay neatly in the **Completed** tab (defaulting to the clean **Unfinished** workspace, configurable under **Settings → General**), with grouped sidebar cards and live item counters on `Unfinished`, `Completed`, `All Transfers`, and every Queue.
- **CaptureWindow Inline Probe Indicator:** Added a one-click **Paste** icon button, an inline status bar showing detected file size + green **Resumable (`✓`)** badge, and a one-click **Re-probe (`↻`)** button.
- **Zero GitHub Actions Build Warnings:** Fixed CS8602 nullability warning in `DownloadManager.AddDownload` and migrated all `IClipboard.GetTextAsync()` calls to Avalonia 11.3's `ClipboardExtensions.TryGetTextAsync()`.
