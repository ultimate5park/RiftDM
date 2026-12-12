# FluxDM v23.6 (.NET 10 LTS • Proxy Settings • Smart Start/Stop Queue)

High-performance, Native AOT Windows download manager with dynamic work-stealing segmentation, automatic category folder sorting, HTTP/HTTPS/SOCKS5 proxy support, smart queue controls, pure C# MP4/HLS muxing, Mica/Acrylic/Frosted Glass theming, Standard & Radial progress dialogs, and Chrome/Edge Manifest V3 integration.

## What's New in v23.6
- **Network Tab & Full Proxy Support (`Engine/ProxyConfig.cs` + `Settings → Network`):**
  - Choose between **System Proxy**, **No Proxy (Direct)**, and **Manual Proxy** (`HTTP`, `HTTPS`, `SOCKS5`) with configurable port, local bypass, and optional DPAPI-encrypted proxy authentication.
  - Applies live without restarting across `FastEngine`, `NativeHlsEngine`, `YtDlpRunner` (`--proxy` / `--proxy ""`), `SpeedTestRunner`, and update checks.
- **Smart Start / Stop Queue Toggle (`MainWindow` + `DownloadManager`):**
  - Automatically adapts based on both the active sidebar queue and the selected download's queue—switching seamlessly between **Start Queue** and an amber **Stop Queue** button with context-aware tooltips (`Start Night Queue` / `Stop Main Queue` / `Stop all running queues`).
- **18 Automated CI Tests (`Tests/EngineTests.cs`):** Added unit tests covering `ProxyConfig` (`Direct`, `System`, `SOCKS5` URL-encoded auth) and per-queue `StartQueue`/`StopQueue` state management.
