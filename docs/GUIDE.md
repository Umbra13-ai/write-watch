# Write Watch guide

Write Watch keeps an eye on how much each app writes to your drives, and tells you when one writes an unreasonable amount. SSDs wear out by the amount written to them: a program with a bug that writes many gigabytes an hour can use up years of a drive's rated life in weeks. Write Watch makes that visible and alerts you early.

It runs in the tray. Double-click the tray icon (a drive with a down arrow) to open the window. Closing the window keeps Write Watch running; **Quit** is on the tray icon's right-click menu.

## The window

**Top writers.** The apps that wrote the most in the **last 5 minutes**, **last hour**, **today** (since midnight), **last 24 hours**, **last 7 days**, or **last 30 days**, with each app's live rate (**Last min**), share of the total, comparison with its **7-day daily average** (**vs 7d avg**), **average write size**, the drive and volume letters it wrote to, and the program's full path. Switch the view to **Top folders (24h)** to see the heaviest destination folders across all apps. Filter by drive or app/path text, click any column header to sort, click **Copy summary** to copy a plain-text report, or right-click a row to jump to **App history**, open the top folder in Explorer, copy the program path, or ignore the app. Selecting an app fills the detail panel below the list with its program paths, volumes, write pattern (ops and average write size), spawning parent processes, top 5 written folders, and top file extensions. The line under the list compares the apps' total with what the drives received and shows the current hourly pace and 7-day daily average.

**App history.** One app's writes as a bar chart: the last 2 hours by minute, the last 7 days by hour, or the last 90 days by day. The dashed red line is the app's alert limit for that view. Below the chart: the app's totals and 7-day daily average, write operations and average write size, drive volumes, every program path seen for it, spawning parent processes, top 8 written folders (with bytes and share), top file extensions (exact measurement), and the limits that apply to it.

**Drives.** Every disk in the PC: its model, how fast it is being written now (last minute), how much it took today, in the last 7 days, and on average per day (7d), and, for NVMe SSDs, the drive's own lifetime counters: **Lifetime written** (TBW), **Lifetime read**, **Life used**, **Available spare** (and threshold), **Temperature**, **Power-on hours**, **Critical warnings**, **Unsafe shutdowns**, **Media errors**, and **Host write/read commands**. The chart shows the selected drive's daily writes for the last 30 days, and the pane beside it summarizes NVMe SMART health, projected yearly TBW and estimated years of rated endurance remaining, and the day-by-day history of lifetime writes.

**Alerts.** Every alert, newest first. Select one to read why it fired; **Show this app's history** opens the app's chart.

**Settings.** Every limit, interval and keep period (see below). **Save settings** checks and applies them at once.

**Help.** This guide, the version, and **Open data folder**.

The status bar shows how Write Watch is measuring, any notes about problems, and how much Write Watch itself has written since it started.

## How it measures

Write Watch has two ways to measure, and always says which one it is using (status bar, the banner on Top writers, and every alert).

### Exact: kernel disk events (needs the sensor)

When setup's **Measure exact disk writes** is ticked, a small helper, the **Write Watch sensor**, starts with Windows and runs as SYSTEM (Setup.md explains why). It listens to Windows' own kernel event tracing (ETW) for:

- **Disk writes** (DiskIo): every write that reaches a physical disk's driver, with the disk number and the file. **These are what is counted.**
- **File writes** (FileIo): which program wrote to which file. These are never counted themselves; they are used to find out who to charge for a disk write.
- **Processes and threads**: which program each write came from.

Each disk write is charged to the program whose thread issued it. Most programs' writes first go into Windows' file cache and reach the disk a few seconds later, written by the System process. Those are charged to the program that last wrote to the same file. Writes whose program can't be found (file system bookkeeping, the page file) are shown as **System**.

So the exact numbers are bytes that really reached the disk, per program and per disk. Writes to network shares never reach a local disk and are not counted. Data a program writes and deletes before Windows flushes it is not counted either, because it never wore the SSD.

How accurate: the totals per disk match what the disk received. The split between programs is right for direct writes and for cached writes to a file only one program writes; when two programs write the same file in turn, a flush is charged to the one that wrote last. The SSD may write more internally than it receives (write amplification); no program can see that, but the lifetime counter on the Drives page includes everything the drive was sent.

If a measurement window spans a change of method, its alert uses the stored measurements. An alert combining both sources is approximate. When the app starts after a long break, it includes the last partial hour and day in its next history roll-up.

### Approximate: process write counters (no administrator rights)

Without the sensor, Write Watch reads each process's own write counter every few seconds, the same number Task Manager shows. It is a good guide to which program is writing a lot, but it is approximate:

- It counts everything a program asked Windows to write: files on local disks, but also network shares, pipes and devices, and data later overwritten or deleted before it reached the disk.
- It misses writes made through memory-mapped files.
- It can't say which drive.
- Windows doesn't show these counters for services and system processes to a program without administrator rights. On a typical PC that is over a hundred processes (antivirus, search indexing, Windows Update, other services). Their writes are not in the app list, but they are in the drive totals, which come from the drives themselves.

### Drive totals and SSD health

Drive totals always come from each disk's own Windows counter (bytes written since the PC started), read every few seconds. They count every write the disk received from every program.

The SSD's lifetime counters come from its NVMe health log ("Data Units Written": 1 unit = 512,000 bytes). Windows lets ordinary programs read it on many PCs; when it doesn't, the sensor reads it. SATA SSDs report this in vendor-specific ways and are not read; their rows say "not available".

## Alerts

An alert fires when, for any app:

| Rule | Default | Setting |
|---|---|---|
| It wrote more than X in the last 60 minutes | 10 GB | App writes per hour |
| It wrote more than Y in the last 24 hours | 50 GB | App writes per day |
| It wrote faster than Z in each of the last N complete minutes | 25 MB/s for 5 minutes | Sustained rate and minutes |

and when any drive took more than **100 GB in the last 24 hours** from all programs together (setting: drive writes per day).

Why these defaults: a busy developer PC writes roughly 20 to 60 GB a day in all, and a consumer 1 TB SSD is typically rated for about 600 TB over five years, about 330 GB a day. One app writing more than 10 GB in an hour, or 50 GB in a day, is unusual enough to look at. The sustained rule catches a runaway writer within minutes, before it reaches the hourly limit. The drive rule catches heavy writing spread over many programs.

Set any limit to **0** to turn that rule off. Every limit can be changed for one app under **Per-app limits** (leave a cell empty to use the general limit; 0 turns that rule off for that app). Apps on the **ignore list** are still measured and shown, but never alert.

**No repeats.** After an alert, the same rule doesn't alert again for the same app (or drive) until the **cooldown** has passed (default 6 hours), even if Write Watch restarts.

**What an alert says.** Every alert says which app, how much it wrote, over what time, the limit it passed, the program's full path, the drive, the busiest folder (exact measurement), and how it was measured. For example:

> agent.exe wrote 12.4 GB in the last 60 minutes, over its per-hour limit of 10.0 GB. Program: C:\Apps\Agent\agent.exe. Drive: Disk 0 (C:). Busiest folder: C:\Users\Ada\AppData\Local\Agent\cache. Measured from kernel disk events (bytes that reached the disk).

Alerts appear as Windows notifications (turn off with **Show Windows notifications**); clicking one opens its details. The tray icon gets a red dot until you look at the Alerts page.

**Alert notes (off by default).** Tick **Also write each alert as a Markdown note** and choose a folder, and each alert is also saved there as a short `.md` file, for example so another alert system that watches that folder can pass it on.

## App names and groups

All processes of the same program file count as one app, named by the file name (for example `chrome.exe` for every Chrome process). To count several programs as one app, for example all the processes of one product, add an **app group** with a name and a folder: every program under that folder then counts toward the group. A group for a subfolder wins over one for its parent. Groups apply to writes from the moment they are saved; earlier history keeps the names it was recorded with.

## Settings

| Setting | Default | Allowed |
|---|---|---|
| App writes per hour | 10 GB | 0 (off) and up |
| App writes per day | 50 GB | 0 (off) and up |
| Sustained rate | 25 MB/s | 0 (off) and up |
| ...for at least | 5 minutes | 1 to 1440 |
| Drive writes per day | 100 GB | 0 (off) and up |
| Cooldown | 6 hours | 0.1 to 720 |
| Measure every | 5 seconds | 1 to 60 |
| Save history every | 10 minutes | 1 to 60 |
| Read SSD lifetime counters every | 60 minutes | 5 to 1440 |
| Keep per-minute detail | 2 days | 2 to 14 |
| Keep hourly history | 90 days | 7 to 3650 |
| Keep daily history and SSD readings | 730 days | 30 to 36500 |
| Keep alert history | 365 days | 1 to 36500 |
| Theme | System | System, Light or Dark |

**Theme.** **System** follows Windows' app mode (Settings, Personalization, Colors, "Choose your app mode") and switches as soon as you change it in Windows; **Light** and **Dark** stay fixed. The window, its title bar, the chart and the tray menu follow the theme. When the theme changes while the window is open, Write Watch redraws it in place, on the same page. A few parts Windows draws itself, such as the notifications, keep Windows' own look.

Sizes are decimal, like drive makers use: 1 GB = 1,000,000,000 bytes, 1 TB = 1,000 GB.

A value outside its range is put back to its default, and the status bar says so. Settings are saved in `settings.json` in the data folder; settings this version doesn't know are kept.

## Your data

Everything is in `%LOCALAPPDATA%\WriteWatch`:

- `settings.json`: your settings.
- `minutes\`: per-minute amounts, one file per day, kept 2 days.
- `hours\`: per-hour amounts, one file per month.
- `days\`: per-day amounts, one file per year.
- `health.tsv`: the SSDs' lifetime counters, a line each time they move.
- `alerts.jsonl`: alert history.
- `apps.json`: the program paths seen for each app.
- `state.json`: where the roll-ups have got to.

Old files are removed automatically after their keep period. History is written in batches (every 10 minutes by default) by appending, so Write Watch itself writes little. The status bar shows the real figure. Write Watch never uses the network.

Uninstalling leaves this folder in place; delete it yourself if you don't want the history.

## Command line

- `WriteWatch.exe --tray`: start in the tray without opening the window (used at sign-in).
- `WriteWatch.exe --data-dir <folder>`: use another data folder (for testing).
- `WriteWatch.exe --headless --run-seconds <n> --report <file> [--data-dir <folder>] [--no-sensor]`: measure for n seconds with no window or notifications, then write a plain-text report of the top writers, drives and alerts.
- `WriteWatch.exe --sensor`: the sensor. It is started by the "Write Watch Sensor" task and runs only as SYSTEM; started any other way it refuses and exits.
