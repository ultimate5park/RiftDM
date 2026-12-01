# FluxDM

Lightweight, IDM-style multi-connection download manager built with C# (.NET Native AOT) and Avalonia UI.

## Features
- Dynamic multi-connection segmented downloading (up to 32 threads) using pooled `HttpClient` sockets
- Safe temporary chunk storage in `%APPDATA%\FluxDM\Temp` (protected from Windows temp cleaners)
- Sequential 4 MB buffered chunk merging + automatic duplicate renaming (`file_2.ext`, `file_3.ext`)
- Pause & Resume with byte-accurate disk verification and dynamic connection count changes
- Live multi-segment visual progress bar (custom vector control, 0% idle CPU)
- Auto-paste URL from clipboard + one-click Show in Folder

## Online Build (Zero Local Installs)
1. Push these files to a GitHub repository.
2. Open the **Actions** tab and wait ~2 minutes for **Build FluxDM (Windows Native AOT)** to finish.
3. Download **FluxDM-win-x64-NativeAOT.zip** from the workflow run's Artifacts section, extract, and run `FluxDM.exe`.
