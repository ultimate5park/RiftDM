# FluxDM v12 (Step 3: Chrome & Edge Browser Extension + Native Messaging)

Compact, Native AOT download manager for Windows built with C# (.NET 8) and Avalonia UI, paired with a Manifest V3 Chrome & Edge integration extension.

## What's New in v12
- **Built-In Native Messaging Host (`Engine/NativeMessagingHost.cs` + `Engine/NativeHostRegistrar.cs`):** `FluxDM.exe` handles Chrome/Edge Native Messaging directly over stdio with zero extra executables and auto-registers per-user registry keys (`HKCU`, no admin prompt) for Chrome, Edge, Brave, and Chromium on startup.
- **Chrome & Edge Manifest V3 Extension (`Extension/`):**
  - Fixed Extension ID (`dnmbdiljmelkbohlemefliegngobllim`) so Native Messaging works automatically on every PC.
  - Automatic download interception with cookies, `Referer`, `User-Agent`, and filename handoff (with safe browser fallback if FluxDM is unreachable).
  - IDM-style floating **"Download video"** panel (Shadow DOM isolated) + toolbar popup listing detected direct videos, parsed HLS `.m3u8` quality variants, DASH streams, and site quality presets (`4K`, `1440p`, `1080p`, `720p`, `480p`, `360p`, `Audio Only`).
  - Right-click **"Download with FluxDM"** context menu for links, media, and video pages.
- **Bundled CI Artifact:** GitHub Actions bundles `Extension/` right beside `FluxDM.exe` inside `FluxDM-win-x64-NativeAOT.zip`.
