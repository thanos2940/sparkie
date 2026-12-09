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

## 4. Publishing a Standalone Release `Sparkie.exe`
If the user currently has `Sparkie.exe` running (which locks `bin\Release` or an earlier `publish` folder), publish using a temporary `OutputPath` and a fresh unlocked `publish*` folder (all `/publish*/` folders are gitignored):
```powershell
dotnet publish src/Sparkie.App -c Release -r win-x64 -p:SparkieTargetWindows=true `
  -p:OutputPath="$env:TEMP\sparkie-pub\" -o P:\Projects\Sparkie\publish
```
Remind the user to **right-click the Sparkie system-tray icon → Quit** before launching the new exe (closing the window minimizes to tray and keeps the old process alive).

## 5. Testing Standards
- Keep tests deterministic: avoid tight wall-clock timing assertions or tie-dependent ordering assertions.
- Never delete or weaken existing tests to make CI green; fix the underlying cause.
- Verify zero Avalonia compiled-binding errors in `Sparkie.App.Tests` (`UiHarness.BindingErrors`).
