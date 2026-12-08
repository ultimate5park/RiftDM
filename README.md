# FluxDM v8

Ultra-lightweight, Native AOT download manager for Windows built with C# (.NET 8) and Avalonia UI.

## What's New in v8
- **Zero Build Warnings:** Fixed nullable annotations in `RefreshAddressDialog` and `CaptureWindow`, and excluded `Benchmark/` from `FluxDM.csproj` so `Benchmark/Program.cs` no longer conflicts with the app entry point.
- **IDM-Style Save As & Real File Names:** Removed the separate File Name box, Queue dropdown, and yt-dlp UI controls from the Add URL dialog. Pasting a URL automatically probes the server (including raw `Content-Disposition`, query-string filenames, and `Content-Type` fallbacks) and populates the real filename directly inside **Save As**, where you can edit it inline.
- **Clean Add URL Flow:** Uses **Start Download**, **Download Later**, and **Cancel**; **Add to Queue** stays in the Main Window right-click menu. `yt-dlp` streaming detection runs silently in the backend by default.
- **Settings Dialog & System Tray:** Added a full **Settings** dialog (default folder, connections, max concurrent, auto-close, tray behavior, clear-completed confirmation reset, and tools folder) plus a Windows System Tray icon with quick actions (`Show FluxDM`, `Add URL...`, `Start Queue`, `Pause All`, `Settings...`, `Exit FluxDM`) so active downloads and scheduled queues continue quietly in the background.
