# FluxDM v22 (.NET 10 LTS • UI & Extension Polish • Zero Compiler Warnings)

High-performance, Native AOT Windows download manager with dynamic work-stealing segmentation, pure C# MP4/HLS muxing, Mica/Acrylic/Frosted Glass theming, and Chrome/Edge Manifest V3 integration.

## What's New in v22
- **Unified Command Bar & Search (`MainWindow`):** Replaced the wide `New Download` pill with a matching **`Add URL`** icon-above-label button (chain icon + `Add URL` below) and added a live **`Search downloads...`** box on the right side of the command bar.
- **Refined List Checkboxes & Columns:** Scaled row and header checkboxes down by 20% (`CheckBox.listCheck`) and removed the redundant `Engine` column/sort option.
- **Consistent App-Wide Typography (`App.axaml`):** Standardized `ContextMenu`, `MenuItem`, `CheckBox`, and `RadioButton` font sizes to `12px` so right-click column and row menus match the rest of the application.
- **One-Click Cancel in Progress Dialog (`DownloadWindow`):** Clicking **Cancel** now cancels the active transfer and closes the progress window immediately.
- **Instant Extension Video Detection & Site Pause (`Extension/` v1.5.0):**
  - Fixed **Pause on `<site>`** so checking it immediately hides the floating video panel as well as pausing download interception on that site.
  - Added a read-only `MAIN`-world page metadata extractor (`page_probe.js`) that reads already-loaded YouTube player formats and sizes in **< 30 ms** (while caching `yt-dlp` EJS solver components locally), making the floating video panel appear almost instantaneously.
- **Zero GitHub Actions Compiler Warnings:** Fixed CS8602 nullability warning in `DownloadManager.cs` and replaced obsolete `IClipboard.GetTextAsync()` calls with `ClipboardExtensions.TryGetTextAsync()`.
