# FluxDM v23.5.1 (.NET 10 LTS • Download Complete Dialog • Auto Category Folders)

High-performance, Native AOT Windows download manager with dynamic work-stealing segmentation, automatic category folder sorting, pure C# MP4/HLS muxing, Mica/Acrylic/Frosted Glass theming, Standard & Radial progress dialogs, and Chrome/Edge Manifest V3 integration.

## What's New in v23.5.1
- **Dedicated Download Complete Dialog (`DownloadCompleteDialog`):** When an active download completes, the progress dialog closes automatically and opens a clean, theme-synced **Download Complete** window showing the downloaded size (`MB` + exact `Bytes`), read-only **`Saved as`** path, and four one-click actions (**`Open`**, **`Open with...`**, **`Open folder`**, **`Close`**).
- **Automatic Category Subfolders (`AppSettings` + `CaptureWindow` + `DownloadManager`):** Automatically creates `Archives`, `Audio`, `Documents`, `Other`, `Software`, and `Videos` inside your default `Downloads` folder (or custom folder chosen in **Settings → General**) and routes each transfer into its matching folder based on file type—without overwriting your global default folder.
- **Safer Right-Click Menu (`MainWindow`):** Moved **`Remove...`** up beside `Add to Queue` so **`Properties`** stays anchored safely at the very bottom.
- **Cleaner Remove Confirmation (`DeleteDownloadDialog`):** Matched the compact, uncluttered layout of `ClearCompletedDialog` and shortened the checkbox text to **`Don't ask me this again`**.
