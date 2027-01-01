# Sparkie — Agent Guide

Sparkie is a Windows desktop application that syncs Govee lights to the screen in real time over **Wi-Fi (Govee LAN API / DreamView Razer UDP)** and **Bluetooth LE**.

## Vision
Build the fastest, most responsive, and easiest-to-calibrate screen-synced lighting app for Govee hardware on Windows:
- **Zero-lag responsiveness:** Stay locked to live screen frames without OS Bluetooth buffer buildup, cursor-only capture stalls, or fixed-lag smoothing.
- **True-to-screen & vivid colour:** Linear-light zone averaging, HDR scRGB support, linear-light white balance/Kelvin/saturation, Govee-style **Relative brightness** for rich dim scenes, **One-Euro** adaptive smoothing, and a 5-step **Guided Colour Calibration** flow.
- **Physical-first layout & mapping:** Visualize every supported Govee device in its **natural physical shape** (e.g., Flow Pro as two 6-segment columns, TV backlights as perimeter strips), calibrate physical orientation/segment order interactively against real hardware, and pick segments directly on the device shape to assign where they sample from the screen.

## Repository Layout
- `src/Sparkie.Core` — Cross-platform core (no Windows dependencies):
  - `Ble/`, `Lan/`, `Protocol/`: Govee BLE 20-byte XOR frames, AES-128-GCM v2 handshake, LAN JSON, DreamView Razer `BB ... B0/B1/B2`, `ptReal` batching. `Ble/BleFlowController` decides how fast each Bluetooth light gets messages.
  - `Color/`: Linear-light `Srgb`, `ColorProcessor`, `OneEuroFilter`, `ColorTemperature`, `CalibrationPresets`, `RelativeBrightness`.
  - `Capture/`: `FrameSampler` (zero-alloc summed-area table), `ScRgb` HDR conversion, `LetterboxDetector`.
  - `Layout/`: `DeviceGeometry` (natural shapes for all 20 SKUs), `SegmentCalibration` (`VisualToHardware` permutation), `SegmentRegionMapping`, `LayoutBuilder`, `CustomSegmentLayout` + `ArrangeGrid` (hand-arranged segments and their snapping grid tools), `SegmentGroup` (merges, typed segment ranges), `SegmentSpread` (level-aware area slicing), `LayoutHistory` (undo/redo of a light's layout).
  - `Devices/`: `ModelCatalog` (`models.json`, embedded; `%APPDATA%\Sparkie\models.json` overrides it), `DeviceConfig`, `SegmentScheduler`, `LightOutputBase`.
  - `Engine/`: `SyncEngine`, `FrameDelayLine` (per-light `SyncDelayMs`; no delay line exists at 0), `DeviceTestRunner`, `EngineSnapshot`.
  - `Cloud/`: Govee developer API light-name import & matcher, device scenes (`GoveeDeviceScene`, `GoveeSceneCache`), `ISecretStore` for the API key (DPAPI on Windows; the key must never reach `config.json` or the log). Lights in `LightingMode.DeviceScene` have no engine slot; use `SyncEngine.UpdateConfigAndReleaseAsync` so Razer streaming is off before the scene starts.
  - `Updates/`: `GitHubReleaseClient` (latest release, download, `MZ` + SHA-256 verification) and `UpdateInstaller` (the downloaded exe's own install mode; see *Self-update* below).
- `src/Sparkie.Platform.Windows` — DXGI Desktop Duplication (with HDR & automatic recovery from transient interruptions), Windows Graphics Capture (single windows, rotated displays), GDI as last fallback, `DisplayConfig` SDR white level, WinRT Bluetooth LE (`WinRtBleLink`, `WinRtBleScanner`), and 1 ms timer / power-throttling opt-out / process priority while syncing.
- `src/Sparkie.App` — Avalonia 12 desktop UI with **compiled bindings** (`x:DataType`) and `CommunityToolkit.Mvvm`. `Services/AppUpdater` keeps downloads in `%LOCALAPPDATA%\Sparkie\Updates` and starts the installer; `Services/SystemUpdateProcesses` is its Windows side (PID wait, UAC `runas`, relaunch); `ViewModels/MainViewModel.Updates.cs` drives background download, the banner and **Restart & update**.
- `tests/Sparkie.Core.Tests` — Protocol vectors, colour math, geometry/calibration, latency/performance, and simulated LAN/BLE end-to-end tests. `BleFlowControlTests` run the real Bluetooth sender against simulated radios on a simulated clock (`Fakes/SimulatedBleRadio.cs`). Timing tests must not depend on the machine: put Bluetooth ones on `Fakes/SimulatedBle.cs`, and measure computing time with `ThreadCpuTime`.
- `tests/Sparkie.App.Tests` — Avalonia Headless Skia UI tests (supports `SPARKIE_SCREENSHOTS=<dir>`).

## Build, Test & Publish
- Requires **.NET 10 SDK** (`dotnet --list-sdks`). On machines where `C:\Program Files\dotnet` only has runtimes, prepend the user SDK path (e.g. `$env:LOCALAPPDATA\Microsoft\dotnet`) to `PATH`.
- Cross-platform tests: `dotnet test Sparkie.sln`
- Full Windows build & tests (must be **0 warnings, 0 errors**): `dotnet test Sparkie.sln -p:SparkieTargetWindows=true`
- Standalone Release exe: `dotnet publish src/Sparkie.App -c Release -r win-x64 -p:SparkieTargetWindows=true -o publish`
- **Never weaken or delete existing tests to get green** — fix the root cause and keep tests deterministic (avoid tight wall-clock assertions).

## Critical Hardware & Protocol Invariants (Do Not Regress!)
See `.claude/memory/hardware-findings.md` for full real-hardware evidence. Key non-negotiable rules:
1. **BLE hardware brightness on connect:** Send **`33 04 64` (`100`) ONLY** — never send `33 04 FE` or `33 04 FF` after it (verified on real `H6008` and `H6199` hardware to actively *dim* the light).
2. **`H6008` `SingleColorAlt` (`33 05 0D`) RGB cap:** Cap R/G/B bytes at **`254` (`0xFE`)** in `BleLightOutput` (verified on real `H6008` FW `1.00.59`: `FF FF FF` is noticeably dimmer than `FE FE FE`).
3. **Continuous `AA 01` keep-alive:** Send `AA 01` every ~1.5 s **even while colour frames are actively streaming**; Govee BLE firmware drops clients after 10–55 s without it. Busy lights get it more often, because the answers show `BleFlowController` how much the connection carries.
4. **BLE anti-lag flow control:** Keep `PrepareAsync` (passive shared watcher) and `NegotiateAsync` outside `_connectGate`; use `Balanced` for every link when there are `>= 3` BLE lights, counted by `BleLinkSpeedPolicy` from `PrepareAsync` until 2 min after a loss; use `WriteValueAsync` for `WriteWithoutResponse` and post-write backpressure spacing. Every message of a streaming light goes through `BleFlowController`, and during another light's GATT paging it holds connected lights at 4 messages/s, faster only on quick answers and never after a failed attempt. Change its limits only with `BleFlowControlTests` in view: a limit that helps one kind of connection easily ruins another.
5. **DXGI Auto recovery:** Never permanently downgrade DXGI HDR to SDR GDI on transient `DXGI_ERROR_ACCESS_LOST` / `E_ACCESSDENIED` interruptions.

## Self-update (Do Not Regress!)
1. **Install in place, never via the browser.** A release must publish `Sparkie.exe` and `Sparkie.exe.sha256` (`release.yml`). The app downloads in the background; **Restart & update** (or quitting with an update ready) starts the *downloaded* exe as `Sparkie.exe --install-update <ticket.json>`, which waits for the old PID, copies itself to `Sparkie.exe.new` and renames it over the exe in one step (keeps `Sparkie.exe.old` until the new one has run 15 s without failing), relaunches non-elevated, and writes `update-result.json` for the next start.
2. **The installer protocol crosses versions:** the old version writes the ticket, the new version reads it. Keep `--install-update <ticket> [--elevated]` and the camelCase `UpdateTicket`/`UpdateOutcome` JSON backward compatible: only add optional fields.
3. `Program.Main` handles `--install-update` **before** `SingleInstance` and Avalonia. The closing Sparkie starts the installer **before** it tears down (so a failed start leaves it running), and a protected folder's UAC prompt is requested at once (while Sparkie is still in front); the elevated run waits for the old PID itself.
4. Quitting with an update ready installs silently only when the folder needs no permission; a UAC prompt only ever follows **Restart & update**.

## Project Memory & Skills
- `.claude/memory/vision-and-architecture.md` — Product vision, UX principles, and architectural boundaries.
- `.claude/memory/hardware-findings.md` — Verified real-hardware quirks, firmware versions, and protocol behaviour.
- `.claude/skills/sparkie-build-test/SKILL.md` — Build, test, screenshot inspection, and publish workflow.
- `.claude/skills/govee-ble-hardware-probe/SKILL.md` — Live BLE diagnostics & hardware verification workflow.
- `.claude/skills/sparkie-device-geometry/SKILL.md` — Adding/updating device SKUs, natural shapes, calibration, and region mapping.
