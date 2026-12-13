# What's new in Write Watch

## 1.0.0 (December 13, 2026)

The first version.

- **Per-app write measuring**, two ways: exact (kernel disk events through the optional sensor, charged to the program that caused each write, per disk) and approximate (each process's own write counter, no administrator rights). The app always says which one it is using.
- **Top writers** for the last hour, today and the last 7 days; **App history** charts by minute, hour and day; **Drives** with write rates, daily totals and, for NVMe SSDs, lifetime writes (TBW), life used and power-on hours over time.
- **Alerts** for an app's writes per hour (10 GB), per day (50 GB) and sustained rate (25 MB/s for 5 minutes), and a drive's writes per day (100 GB). Ignore list, per-app limits, a cooldown (6 hours) that survives restarts, and a full reason in every alert. Windows notifications that open the alert's details, and a red dot on the tray icon.
- **App groups** count every program under a folder as one app.
- **Optional alert notes**: each alert as a Markdown file in a folder you choose (off by default).
- **Compact history**: per minute for 2 days, per hour for 90 days, per day for 2 years, written in batches and pruned automatically; the status bar shows how much Write Watch writes itself.
- **Setup** installs to Program Files, can create the sensor's task (runs as SYSTEM from startup), and can start Write Watch in the tray at sign-in. Uninstall removes the task and keeps your data.
- **Light, Dark or System theme** (Settings, Look). System, the default, follows Windows' app mode and switches live when Windows changes.
- `--headless` mode writes a plain-text report without opening any window.
