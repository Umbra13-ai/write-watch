# Write Watch Project Standards

These are the project rules for Write Watch. They sit at level 3 of the precedence in `ENGINEERING_STANDARDS.md`: they add to its defaults and narrow them for this project. Read both files in full before any coding task.

## The project

- Write Watch is a Windows desktop app: C# on .NET 10 and Windows Forms. It watches how much each app writes to the PC's drives and alerts when an app writes an unreasonable amount.
- `src/WriteWatch.Core` holds the engine: measuring (process counters, and the kernel-event sensor in `Sensor/`), the history files, the alert rules, settings, and the drive and SSD health readers. It has no UI code.
- `src/WriteWatch` holds the app: the tray icon, notifications, the window, the `--headless` report mode and the `--sensor` entry point.
- `src/WriteWatch.Tests` holds the xUnit tests.
- `src/installer/WriteWatch.iss` is the Inno Setup script that makes `dist/WriteWatchSetup.exe`. It also creates and removes the "Write Watch Sensor" task (runs as SYSTEM from startup).
- `docs/GUIDE.md` (also the in-app Help, embedded at build time), `docs/SETUP.md`, `README.md` and `CHANGELOG.md` are the user documentation.

## Commands

Run from the repo root.

| Purpose | Command |
|---|---|
| Build | `dotnet build src/WriteWatch.sln -c Debug` |
| Test (all) | `dotnet test src/WriteWatch.Tests --no-build` |
| Publish the app | `dotnet publish src/WriteWatch -c Release -o dist/publish` |
| Build the installer | `ISCC.exe /Q src/installer/WriteWatch.iss` (Inno Setup 6), after publishing |
| Third-party notices | `python src/installer/notices/make_notices.py`, after any package change |
| Remake the icon | `python src/WriteWatch/Assets/make_icon.py` |
| Turn on the git hooks | `git config core.hooksPath .githooks` (once per clone) |

## Rules

### Building and testing
- Run the full test suite before every commit. The pre-commit hook does this.
- Finish every code change by publishing and rebuilding `dist/WriteWatchSetup.exe`. Report the installer's path, build time and SHA-256 with the change.
- Run the full test suite against the exact code that goes into an installer or a release.
- Test with a separate data folder (`WriteWatch.exe --headless --data-dir <folder>` or `WriteWatch.exe --data-dir <folder>`), never against the owner's real data folder.
- Never run the sensor (`--sensor`), anything elevated, or the installer on the owner's PC unless the owner asks. Never register or change scheduled tasks or services there. The kernel-event code can only be checked on a PC where the owner has installed it.
- Stop only the processes you started. A running copy of Write Watch locks its build output; build around it, don't stop the owner's copy.

### Installing and releasing
- Install Write Watch on the owner's PC only when the owner says "install it".
- Show the owner screenshots of every window change before an install or a release. Take them from a test copy with its own data folder.
- Push and release only when the owner asks.
- Bump only the last version number for ordinary fixes and features (1.0.0 to 1.0.1). Keep `<Version>` in `src/WriteWatch/WriteWatch.csproj`, `src/WriteWatch.Core/WriteWatch.Core.csproj` and `MyAppVersion` in the installer script in step.
- Write a dated `CHANGELOG.md` entry for every release.

### Keeping the repository clean
- Keep real people's names, agent names, private paths, email addresses and account details out of code, tests, docs and commit messages. Use example names in tests and docs: Ada, Bram, Cleo, Dov.
- Never commit `SPEC-*.md`, `CODE-REVIEW-*.md`, `FIX-PLAN-*.md` or PDFs.
- Never commit secrets, tokens or keys. Write Watch needs none.

### Code
- Keep the engine free of UI code. The app calls the engine; the engine never calls the app.
- Every alert limit, interval and keep period is a setting in `AppSettings`, with its allowed range in `SettingsRules.Ranges`. Don't hard-code a threshold.
- Every alert says why it fired: the app, the program path, the amount, the time window, the limit, the drive, and how it was measured. `AlertRules` is the one place the rules live.
- The monitor must write little: save history in batches (`SaveEveryMinutes`), append rather than rewrite, and keep the self-measurement in the status line working.
- Write Watch never uses the network. Don't add code that does.
- The sensor (`--sensor`) runs as SYSTEM from a startup task (never as the user with highest privileges: the user's environment could inject code). It refuses to run as anything else, keeps .NET start-up hooks off, writes no files, opens no windows, answers only read-only questions over its pipe, and stays as small as it is. Anything that can run without administrator rights belongs in the app.
- The product's display name lives in one place: `Product.Name` in `src/WriteWatch.Core/Product.cs`, plus `MyAppName` in `src/installer/WriteWatch.iss` (the sensor task name is built from it). Use them, never the name as a literal, in code. Internal identifiers (`WriteWatch.exe`, the `WriteWatch` data folder, pipe and mutex names) are not display text.
- Colors the app draws itself come from `Palette` in `src/WriteWatch/AppTheme.cs`, with a light and a dark value that each keep text at 4.5:1 contrast or better. Standard controls take Windows Forms' color mode; don't set fixed colors on them.
- Update the guide, setup guide, README and change log in the same change when user-visible behavior changes.
- Keep the user-facing wording plain: say what the user sees and what to do.

## Where the general standards don't fit

- **Responsive layouts (Section 7):** Write Watch is a desktop app with no web or mobile views. Check window changes at the default window size and at the minimum size instead.
- **Databases and migrations (Sections 11 and 13):** Write Watch has no database. Its settings are a JSON file and its history is plain tab-separated text in the user's data folder. Treat a change to a file's shape as a migration: read old files correctly, keep unknown settings fields, and test loading a file from the previous version.
- **Formatting checks:** the repository does not use `dotnet format`.
