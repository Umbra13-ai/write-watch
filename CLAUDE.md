# Write Watch

Follow both standards files in full:

@ENGINEERING_STANDARDS.md
@PROJECT_STANDARDS.md

## Commands (run from the repo root)

- Build: `dotnet build src/WriteWatch.sln -c Debug`
- Test: `dotnet test src/WriteWatch.Tests --no-build`
- Publish: `dotnet publish src/WriteWatch -c Release -o dist/publish`
- Installer: `ISCC.exe /Q src/installer/WriteWatch.iss` (Inno Setup 6, after publishing) makes `dist/WriteWatchSetup.exe`
- Git hooks: `git config core.hooksPath .githooks` (once per clone)
