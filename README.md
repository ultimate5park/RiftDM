# FluxDM v9

Compact, Native AOT download manager for Windows built with C# (.NET 8) and Avalonia UI.

## What's New in v9
- **Compact, Refined UI (`MainWindow`):** Tightened window dimensions (`880×500`), slim 26px toolbar buttons, crisp 28px download rows, removed the search filter box, and pinned Settings to the bottom of the navigation rail.
- **Windows 11 Task Manager–Style Collapsible Sidebar:** Starts collapsed to a sleek 44px icon rail; click the three-line hamburger button (`≡`) to expand into collapsible **DOWNLOADS**, **CATEGORIES**, and **QUEUES** sections.
- **Minimal Add URL Window (`CaptureWindow`):** Removed the `Options (Headers & Connections)` expander from the UI while retaining silent backend header handoff for the browser extension.
- **Safe Custom Queue Deletion (`DeleteQueueDialog`):** Delete any custom queue from the sidebar right-click menu or Scheduler (Main Queue stays protected/undeletable). Prompts to either permanently delete that queue's downloads (and files) or move them safely to Main Queue.
- **Custom Slim Numeric Steppers (`Controls/CompactStepper`):** Replaced Avalonia's bulky default `NumericUpDown` spinners with compact, thin-chevron numeric steppers across Settings and Scheduler.
