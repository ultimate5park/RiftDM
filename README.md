# FluxDM v17

Compact, Native AOT download manager for Windows with live customizable themes synced to Chrome & Edge, pure C# MP4/HLS muxing, and fast multi-segment transfers.

## What's New in v17
- **Compact Tabbed Settings (`SettingsDialog`):** Reorganized Settings into 5 clean tabs (**General**, **Transfers**, **Appearance**, **Browser**, **About**) in a tight `560×404` dialog.
- **Live Theme & Color Engine (`Engine/ThemeManager.cs`):** Switch between **Dark** and **Light** modes and customize **Background** and **Accent / Button** colors (swatches or hex) with instant live preview across every desktop window AND automatic sync to the Chrome & Edge extension popup and floating media panel.
- **About Tab & Update Checker:** Displays FluxDM version, runtime architecture, and a live **Check for Updates** button backed by the GitHub Releases API.
- **Polished Main Window & System Tray:**
  - Removed Speed Limit from the System Tray menu.
  - Removed column header hover tooltips; hovering over any transfer row displays its full filename.
  - Removed the `Navigation` label from the expanded sidebar and made the hamburger toggle tooltip switch dynamically between `Expand` and `Collapse`.
  - Standardized toolbar, menu, sidebar, and dialog labels to clean Windows utility conventions.
