# Setting up Write Watch

## Install

1. Run `WriteWatchSetup.exe`. Windows asks for administrator approval: setup requires the default location at `C:\Program Files\Write Watch` and, if you keep the first box ticked, creates the sensor task.
2. Choose the options:
   - **Measure exact disk writes** (ticked): creates the **Write Watch Sensor** task (see below) and starts it straight away. Untick it to use only the approximate measurement, which needs no administrator rights.
   - **Start Write Watch in the tray when I sign in** (ticked).
   - **Create a Desktop shortcut** (not ticked).
3. Finish. Write Watch opens. The status bar says **Measuring: kernel disk events (exact)** when the sensor is running, or **process write counters (approximate)** when it isn't.

## Why a SYSTEM task, and what it can do

Exact measuring reads Windows' kernel event tracing, which only administrators may start. There were four ways to give Write Watch that:

| Way | Trade-off |
|---|---|
| Run the whole app as administrator | The window, notifications and file dialogs would all run with full rights. Far more code with full rights than needed. |
| A sign-in task that runs the sensor as you, with highest privileges | Small, but the sensor would start with your account's environment. Any program running as you can set environment variables that make a .NET program load extra code at start, which would turn that into a way to gain administrator rights without asking. Rejected for that reason. |
| A Windows service | Runs as SYSTEM, but needs its own service code, install and update handling. More than this needs. |
| **A task that runs only the small sensor as SYSTEM, from startup (chosen)** | Only the sensor has full rights, and it starts with SYSTEM's own clean environment, not yours. The window, the alerts and all saving run as you, without full rights. |

What the sensor (`WriteWatch.exe --sensor`) does and doesn't do:

- It starts when Windows starts, runs as the SYSTEM account with no window, and runs whether or not anyone is signed in. One sensor serves the whole PC.
- It refuses to run as anything other than SYSTEM, so starting it by hand does nothing.
- It runs one kernel event session named `WriteWatch-Sensor`, counting disk writes per program.
- It writes no files and uses no network. Its .NET start-up hooks are switched off in the build, and it loads nothing from your temp folder.
- It answers the Write Watch app over a local pipe. The pipe refuses connections from other PCs and is open only to people signed in at this PC (and to administrators and SYSTEM). The sensor only answers questions ("what was written", "SSD health"); there is no command that makes it change anything.
- The app checks that the pipe it talks to is owned by SYSTEM before trusting its numbers, so an ordinary program can't pretend to be the sensor.
- If the sensor stops with an error, Task Scheduler restarts it up to 3 times, a minute apart.

The trade-off: a program with full rights runs all the time, and its program file is the one in `C:\Program Files\Write Watch`. Only administrators can change files there, so other programs can't swap it for their own. The sensor can see which files every program writes to (it needs that to charge cache flushes to the right program); it keeps only per-program totals and, for the busiest folder, folder names, and makes those results available to local programs running as signed-in users. The pipe is shared across sessions. Reading a batch consumes it, so use one monitor at a time.

If two people are signed in at once and both run Write Watch, they share the one sensor: each app takes the writes counted since anyone last asked, so each sees only part of them. On a one-person PC this never comes up.

The approximate measurement needs none of this. You can untick the sensor at setup (or run setup again without it, which removes the task) and still get alerts, with the limits described in the guide.

### Checking the task

- Task Scheduler (`taskschd.msc`), Task Scheduler Library: **Write Watch Sensor**. Its action is `"C:\Program Files\Write Watch\WriteWatch.exe" --sensor`, its trigger is **At startup**, and it runs as **SYSTEM**.
- In Write Watch, the status bar says **exact** when the sensor is answering. If it says **approximate** with "Sensor: The sensor is not running.", start the task from Task Scheduler (right-click, **Run**) or restart the PC.

## Update

Run the new `WriteWatchSetup.exe`. Setup stops the sensor and closes Write Watch first, replaces the files, recreates the task with your choice and starts it again. Your settings and history are kept.

## Uninstall

Settings, Apps, **Write Watch**, Uninstall. The uninstaller stops and deletes the sensor task, removes the program and the tray start-up entry. Your data in `%LOCALAPPDATA%\WriteWatch` is left in place; delete that folder yourself if you don't want the history.

## Alert notes for another alert system

To have each alert also dropped as a Markdown note into a folder another tool watches: Settings, tick **Also write each alert as a Markdown note into this folder**, choose the folder, **Save settings**. Each note is named `write-watch-alert-<date>-<time>-<app>.md` and holds the alert's title, time, rule, amount and reason. This is off by default.

## Privacy

Write Watch never uses the network. Everything it records stays in `%LOCALAPPDATA%\WriteWatch` on this PC: per-program write amounts, program paths, drive models and serial numbers, the SSDs' health counters, and alert history. In exact mode, recent folder names, file extensions, drive letters, and spawning parent process names are kept in memory for up to 24 hours.
