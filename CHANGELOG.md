# What's new in Write Watch

## 1.0.2 (December 14, 2026)

- **Unified legacy v1.0.0 history with `.exe` app names.** Earlier versions recorded Exact-mode app names without `.exe` (such as `postgres`, `go`, `link`), which split existing history away from v1.0.1's canonical `.exe` names and left older rows with blank `Program` and `Avg write` columns. Legacy extensionless rows now merge cleanly into their canonical `.exe` entry across **Top writers**, **vs 7d avg**, and **App history** charts, and `Program` paths populate immediately.
- **More complete ETW path resolution:**
  - Snapshots all already-running processes when the sensor starts so long-lived services and apps have full paths and parent processes from the first event.
  - Translates NT kernel device paths (`\Device\HarddiskVolumeX\...`) to DOS drive paths (`C:\...`) via `QueryDosDeviceW` for both executables and written files/folders.
  - Falls back to the ETW command line for short-lived child processes that exit before `OpenProcess` can query them, and to `FileIOWrite` file names when `DiskIOWrite` omits the file path.

## 1.0.1 (December 14, 2026)

- **Fixed blank Program paths in Exact mode.** The ETW sensor now resolves bare process names reported by Windows kernel events to full executable paths, populating the **Program** column and enabling folder-based **App groups** in Exact mode.
- **Richer Top writers view:**
  - New time windows: **Last 5 min**, **Last hour**, **Today**, **Last 24 hours**, **Last 7 days**, and **Last 30 days**.
  - New columns: **Last min** (live write rate), **vs 7d avg** (today's writes compared with the app's 7-day daily average), **Avg write** (average write operation size), volume-aware **Drive** (exact drive letters written to, e.g. `C:` vs `G:`), and right-aligned numeric columns so **Share** no longer clips.
  - **View toggle** between **By app** and **Top folders (24h)** across all apps, plus **Drive** and **Filter** controls, sortable column headers, **Copy summary**, and a right-click menu (**Show app history**, **Open top folder**, **Copy program path**, **Ignore app**).
  - **Inline detail panel** at the bottom of Top writers showing the selected app's program paths, drive volumes, write pattern (operations and average write size), parent processes (**Spawned by**), top 5 written folders with share, and top file extensions (`.wal`, `.tmp`, `.obj`, etc.).
  - Summary bar now includes the current hourly write pace and 7-day daily average.
- **Expanded App history details:** Shows the app's 7-day daily average, write operations and average write size, drive volumes, spawning parent processes, top 8 written folders with bytes and share, and top file extensions.
- **Expanded NVMe SSD health and wear projections (Drives tab and `--headless`):**
  - Parses **Temperature (°C)**, **Critical Warning** flags, **Available Spare** & threshold, **Host Write/Read Commands**, **Unsafe Shutdowns**, and **Media Errors** from the NVMe SMART health log (backward-compatible with existing `health.tsv` files).
  - Adds **7d avg/day**, **Lifetime read**, **Spare**, and **Temp** columns to the Drives table, plus a **Wear & Endurance Projection** panel estimating yearly TBW and rated years remaining based on recent daily writes.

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
