# FluxDM v23.4 (.NET 10 LTS • Build Fix • Foreground Browser Prompt)

High-performance, Native AOT Windows download manager with dynamic work-stealing segmentation, pure C# MP4/HLS muxing, Mica/Acrylic/Frosted Glass theming, Standard & Radial progress dialogs, and Chrome/Edge Manifest V3 integration.

## What's New in v23.4
- **Fixed Build Error (`Engine/YtDlpRunner.cs`):** Corrected `vEngine.PartPath` / `aEngine.PartPath` to `vEngine.PartFilePath` / `aEngine.PartFilePath` to match `FastEngine.PartFilePath`.
- **Browser Download Prompt Always Opens in Front (`Engine/WindowForegroundHelper.cs` + `MainWindow.axaml.cs`):**
  - Detaches extension-triggered `CaptureWindow` prompts from a background `MainWindow` so they no longer inherit the background Z-order behind Chrome/Edge.
  - Uses a Native AOT Win32 foreground helper (`Topmost` pulse + `AttachThreadInput` + `SetForegroundWindow`, releasing `Topmost` after 180 ms) so download prompts and auto-started progress windows reliably pop up right on top of the browser.
