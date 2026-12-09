# FluxDM v18

Compact, Native AOT download manager for Windows with live customizable themes synced to Chrome & Edge, pure C# MP4/HLS muxing, and IDM-style automatic download address refresh.

## What's New in v18
- **Cleaner Appearance Picker (`SettingsDialog`):** Removed raw hex code boxes and expanded the palette to **12 curated Background colors** (8 Dark + 4 Light) and **12 Accent / Button colors** with named hover tooltips and live preview across desktop and Chrome/Edge.
- **Plain-English Browser Settings:** Renamed `Reinstall Host` / `Native Messaging host` jargon to **`Reconnect Browser`** with clear user-facing descriptions.
- **IDM-Style Waiting Refresh Address Dialog (`RefreshAddressDialog` + `MainWindow`):** Clicking **Refresh Download Address...** opens the source page and shows a compact waiting window (`Waiting for download link: <filename.ext>`) with the **Source Page** bar (`Open Page`) and a **Stop Waiting** button. While waiting, FluxDM automatically intercepts any new download link from Chrome/Edge or clipboard and prompts **`Yes, Resume Download`** / **`No, Keep Waiting`** so you never overwrite the wrong link or lose downloaded progress.
