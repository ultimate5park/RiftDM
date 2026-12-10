# FluxDM v19

Compact, Native AOT download manager for Windows with native Mica / Acrylic / Frosted Glass transparency effects, sleek independent always-on-top Refresh Address workflow, pure C# MP4/HLS muxing, and Chrome/Edge integration.

## What's New in v19
- **Ultra-Clean, Independent, Always-On-Top Refresh Address Panel (`RefreshAddressDialog` + `MainWindow`):**
  - Half-size frameless compact panel (`344px` wide, draggable anywhere) with title bar, helper paragraph, and bottom status text removed.
  - Compact readable `Waiting for download link: <filename>`, kept `Source Page` + `Open Page` row, and centered `Stop Waiting` button.
  - Stays `Topmost` over the browser and opens independently of `MainWindow` so minimizing FluxDM never hides the waiting panel.
  - Once a new link is captured, switches cleanly to show **only** the confirmation card (`Yes, Resume` / `No, Keep Waiting`).
- **Windows Transparency Effects (`Engine/ThemeManager.cs` + `SettingsDialog`):**
  - Choose between **Solid**, **Mica**, **Acrylic**, and **Frosted Glass** under **Settings → Appearance** with instant live preview across every FluxDM window (with automatic opaque fallback when Windows disables transparency) and synced frosted backdrop blur in the Chrome/Edge floating video panel.
