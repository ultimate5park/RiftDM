# FluxDM v23.1 (.NET 10 LTS • Radial Progress Dialog • Wi-Fi Disconnect • UI Polish)

High-performance, Native AOT Windows download manager with dynamic work-stealing segmentation, pure C# MP4/HLS muxing, Mica/Acrylic/Frosted Glass theming, Standard & Radial progress dialogs, and Chrome/Edge Manifest V3 integration.

## What's New in v23.1
- **Radial Progress Dialog (`DownloadWindow` + `Settings → Appearance`):** Choose between **Standard** and **Radial** progress dialog styles under **Settings → Appearance**, or toggle live on any open progress window via the title bar switch icon. Features a compact `280px` circular progress ring (`Avalonia.Controls.Shapes.Arc`) with bold percentage, compact size readout, live speed/ETA, and one-click access to Speed Limit & On-Completion options.
- **Disconnect Wi-Fi on Completion (`SystemPowerHelper.DisconnectWiFi`):** Added **"Disconnect Wi-Fi when done"** under `DownloadWindow → On Completion` (uses non-admin `netsh wlan disconnect` cleanly without disabling the wireless adapter).
- **Trash-Checkmark `Clear Done` Icon (`MainWindow.axaml`):** Replaced the `Clear Done` toolbar icon with a matching trash can containing a checkmark inside.
- **Preserved Compact Checkbox Scale (`0.6`):** Locked `CheckBox.listCheck` to `scale(0.6)` with a balanced `22px` checkbox column width.
