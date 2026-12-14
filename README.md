# Write Watch

**Know which app is wearing out your SSD.** Write Watch is a small Windows tray app that measures how much each app writes to your drives and alerts you when one writes an unreasonable amount.

SSDs wear out by the amount written to them. Bugs that make a program write far too much do happen: a graphics driver's companion app that kept rewriting files, an AI coding tool reported to have written hundreds of terabytes to one user's drive. These go unnoticed because nothing on Windows tells you. Write Watch does.

## What it does

- **Top writers**: which apps wrote the most over the last 5 minutes, last hour, today, 24 hours, 7 days or 30 days — with live rate, comparison against each app's 7-day average, average write size, volume-aware drive letters, full program paths, sortable columns, search/drive filters, a **Top folders (24h)** view, and an inline detail pane (top folders, file extensions, write pattern, and spawning parent processes).
- **App history**: a chart of any app's writes by minute, hour or day, with its alert limit drawn on it, plus 7-day daily average, write pattern, volumes, parent processes, top written folders, and top file extensions.
- **Drives**: each disk's write rate, today / 7-day / 7d-average totals, and for NVMe SSDs the drive's lifetime writes (TBW) and reads, life used, temperature, spare percentage, critical warnings, unsafe shutdowns, media errors, power-on hours, and projected yearly TBW / rated years remaining.
- **Alerts** as Windows notifications when an app writes more than 10 GB in an hour, 50 GB in a day, or over 25 MB/s for 5 minutes, or when a drive takes more than 100 GB in a day. Every limit is a setting, every app can have its own limits or be ignored, and an alert doesn't repeat within its cooldown (6 hours). Every alert says why: the app, the program path, the amount, the time window, the limit, the drive and how it was measured.
- **Optional alert notes**: each alert can also be written as a Markdown file into a folder you choose, for other alert tools to pick up.
- **Light on the drive it protects**: history is kept per minute for 2 days, per hour for 90 days and per day for 2 years, written in batches and pruned automatically. Write Watch shows how much it writes itself.
- **Light, Dark or System theme**: System (the default) follows Windows' app mode and switches as soon as Windows does.
- **No network, no account.** Everything stays on your PC.

## How it measures

With the optional **sensor** (setup's "Measure exact disk writes"), Write Watch counts bytes that really reached each disk, from Windows' kernel disk events, and charges each write to the program that caused it, including data Windows flushes from its cache later. Without it, Write Watch uses each process's own write counter, which needs no administrator rights but is approximate. The app shows the current method. Alerts covering both methods are marked approximate. [docs/GUIDE.md](docs/GUIDE.md) explains both, and [docs/SETUP.md](docs/SETUP.md) explains the sensor's SYSTEM task and its security trade-off.

## Install

Run `WriteWatchSetup.exe` and follow [docs/SETUP.md](docs/SETUP.md). Windows 10 or 11, 64-bit. Nothing else to install: the .NET runtime is included.

## Build

Needs the .NET 10 SDK and, for the installer, Inno Setup 6.

```
dotnet build src/WriteWatch.sln -c Debug
dotnet test src/WriteWatch.Tests --no-build
dotnet publish src/WriteWatch -c Release -o dist/publish
ISCC.exe /Q src/installer/WriteWatch.iss
```

The installer is written to `dist/WriteWatchSetup.exe`. Contributors and coding agents: read `ENGINEERING_STANDARDS.md` and `PROJECT_STANDARDS.md` first.

## License

MIT. Copyright (c) 2026 Umbra. Third-party components and their licenses are listed in `src/WriteWatch/THIRD-PARTY-NOTICES.txt`.
