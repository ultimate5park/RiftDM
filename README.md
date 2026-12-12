# FluxDM v23.2 (.NET 10 LTS • Fast Deno Fix • Unified Compact UI • Merged Sidebar Tree)

High-performance, Native AOT Windows download manager with dynamic work-stealing segmentation, pure C# MP4/HLS muxing, Mica/Acrylic/Frosted Glass theming, Standard & Radial progress dialogs, and Chrome/Edge Manifest V3 integration.

## What's New in v23.2
- **Fixed YouTube 5-Minute Setup Loop & `videoplayback` Error (`Engine/YtDlpRunner.cs` + `Extension/background.js`):**
  - Fixed `ParseExpectedSha256` to parse Deno's Windows PowerShell `Get-FileHash` `.zip.sha256sum` format (previously causing repeated 43 MB re-downloads on every attempt) and added a cross-process setup `Mutex` so extension probes and the desktop app never collide.
  - Added `/videoplayback` stream guards so raw `googlevideo` stream URLs never hit `yt-dlp`'s `[generic]` extractor.
- **Unified Compact Checkboxes (`0.6` Scale, `12×12` Box) Across the Entire App (`App.axaml`):** Custom AOT-safe `CheckBox` `ControlTemplate` gives every checkbox in `MainWindow`, `SettingsDialog`, `DownloadWindow`, and all popups the exact same crisp `12×12` box with accent sync, unscaled text, and zero `32px` vertical bloat.
- **Fixed-Height Compact Progress Dialog Tabs & Cleaner Power Dropdown (`DownloadWindow`):** Switching between `Status`, `Speed Limit`, and `On Completion` now keeps the exact same window height, with compact spacing and `Restart` removed (leaving `Shut down`, `Sleep`, `Hibernate`).
- **Zero Clipping in Settings (`SettingsDialog`):** Compact density with `ScrollViewer` safety eliminates the cut-off bottom option in **Settings → General**.
- **Merged `All Downloads` Category Tree Sidebar (`MainWindow`):** Consolidated categories cleanly inside the collapsible `All Downloads` tree (with `Unfinished` and `Finished` right beneath in the same card) and widened the expanded sidebar to `158px`.
