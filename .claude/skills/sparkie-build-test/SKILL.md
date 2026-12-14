---
name: sparkie-build-test
description: Build, run deterministic tests, capture/inspect headless Avalonia UI screenshots, and publish standalone Windows Sparkie.exe without lock collisions.
---

# Sparkie Build, Test & Publish Workflow

## 1. .NET 10 SDK Path (Windows)
If `dotnet --list-sdks` returns empty because `C:\Program Files\dotnet` only has runtimes, prepend the user-installed SDK before running `dotnet`:
```powershell
$env:PATH = "$env:LOCALAPPDATA\Microsoft\dotnet;" + $env:PATH
dotnet --list-sdks
```

## 2. Full Verification (Required Before Committing)
Run the full Windows-targeted build and test suite and verify **0 warnings, 0 errors, all tests passing**:
```powershell
dotnet test Sparkie.sln -p:SparkieTargetWindows=true
```
For a strict clean rebuild check:
```powershell
dotnet build Sparkie.sln -p:SparkieTargetWindows=true -m:1 --no-incremental
dotnet test Sparkie.sln -p:SparkieTargetWindows=true --no-build
```

## 3. Headless UI Screenshots
To generate and visually inspect screenshots of every page via `Sparkie.App.Tests`:
```powershell
$env:SPARKIE_SCREENSHOTS = "$env:TEMP\sparkie-screenshots"
dotnet test tests/Sparkie.App.Tests/Sparkie.App.Tests.csproj -p:SparkieTargetWindows=true
```
Inspect generated PNGs for clipping, truncation, overlap, or contrast issues. Never commit screenshots into the repo.

Screenshots written (1280x840 unless noted; `*-narrow` are at the 1000 px minimum width):
- Pages at rest: `idle-*` (one per page), `idle-sync-details`, `idle-sync-narrow`.
- Live sync: `sync-running`, `sync-running-lights`, `sync-running-details`, `sync-running-all` (All mode).
- Lights: `lights-overview`, `lights-connection`, `lights-colour`, `lights-syncing`, `lights-testing`, `lights-discovery`, `lights-narrow`, `discovery`, `discovery-key`, `discovery-names`, `calibration` (guided colour calibration).
- Layout: `layout-step1`, `layout-step1-confirm`, `layout-step2` (walk), `layout-step3`, `layout-stage-many`, `layout-running`, `layout-combined`, `layout-combined-list`, `layout-narrow`, `layout-narrow-step1`.
- Tray flyout: `tray-flyout-idle`, `tray-flyout-on`, `tray-flyout-on-all`, `tray-flyout-window` (the real `TrayFlyoutWindow`).

The real tray flyout (placement near the clock, hide on focus loss, Windows 11 border) can only be checked in a real run: quit any running `Sparkie.exe` from the tray first (single instance), then `dotnet run --project src/Sparkie.App -p:SparkieTargetWindows=true`.

## 4. Publishing a Standalone Release `Sparkie.exe`
If the user currently has `Sparkie.exe` running (which locks `bin\Release` or an earlier `publish` folder), publish using a temporary `OutputPath` and a fresh unlocked `publish*` folder (all `/publish*/` folders are gitignored):
```powershell
dotnet publish src/Sparkie.App -c Release -r win-x64 -p:SparkieTargetWindows=true `
  -p:OutputPath="$env:TEMP\sparkie-pub\" -o P:\Projects\Sparkie\publish
```
Remind the user to **right-click the Sparkie system-tray icon → Quit** before launching the new exe (closing the window minimizes to tray and keeps the old process alive).

### Checking self-update by hand
Tests cover the installer with fakes (`UpdateInstallerTests`, `UpdateUiTests`); only Windows can show the real swap, UAC prompt and relaunch. The release being installed must itself contain the installer (0.2.0 or later): Sparkie 0.1.x ignores `--install-update`. To try the installer without GitHub, publish two versions (`-p:Version=0.2.0 -o $env:TEMP\sp-old` and `-p:Version=0.2.1 -o $env:TEMP\sp-new`), write a ticket and run the new exe:
```powershell
@{ stagedPath = "$env:TEMP\sp-new\Sparkie.exe"; targetPath = "$env:TEMP\sp-old\Sparkie.exe"; processId = 999999
   fromVersion = "0.2.0"; toVersion = "0.2.1"; relaunch = $true; allowElevation = $true
   outcomePath = "$env:LOCALAPPDATA\Sparkie\update-result.json" } | ConvertTo-Json | Set-Content "$env:TEMP\ticket.json"
& "$env:TEMP\sp-new\Sparkie.exe" --install-update "$env:TEMP\ticket.json"
```
`processId` 999999 is a process that doesn't exist, so the installer doesn't wait. Sparkie 0.2.1 should open from `sp-old` and say *Sparkie is updated to 0.2.1*.

## 5. Testing Standards
- Keep tests deterministic: avoid tight wall-clock timing assertions or tie-dependent ordering assertions.
- Never delete or weaken existing tests to make CI green; fix the underlying cause.
- Verify zero Avalonia compiled-binding errors in `Sparkie.App.Tests` (`UiHarness.BindingErrors`).
