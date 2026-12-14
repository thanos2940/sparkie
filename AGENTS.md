# Sparkie — Agent Guide

Sparkie is a Windows desktop application that syncs Govee lights to the screen in real time over **Wi-Fi (Govee LAN API / DreamView Razer UDP)** and **Bluetooth LE**.

## Vision
Build the fastest, most responsive, and easiest-to-calibrate screen-synced lighting app for Govee hardware on Windows:
- **Zero-lag responsiveness:** Stay locked to live screen frames without OS Bluetooth buffer buildup, cursor-only capture stalls, or fixed-lag smoothing.
- **True-to-screen & vivid colour:** Linear-light zone averaging, HDR scRGB support, linear-light white balance/Kelvin/saturation, Govee-style **Relative brightness** for rich dim scenes, **One-Euro** adaptive smoothing, and a 5-step **Guided Colour Calibration** flow.
- **Physical-first layout & mapping:** Visualize every supported Govee device in its **natural physical shape** (e.g., Flow Pro as two 6-segment columns, TV backlights as perimeter strips), calibrate physical orientation/segment order interactively against real hardware, and pick segments directly on the device shape to assign where they sample from the screen.

## Repository Layout
- `src/Sparkie.Core` — Cross-platform core (no Windows dependencies):
  - `Ble/`, `Lan/`, `Protocol/`: Govee BLE 20-byte XOR frames, AES-128-GCM v2 handshake, LAN JSON, DreamView Razer `BB ... B0/B1/B2`, `ptReal` batching.
  - `Color/`: Linear-light `Srgb`, `ColorProcessor`, `OneEuroFilter`, `ColorTemperature`, `CalibrationPresets`, `RelativeBrightness`.
  - `Capture/`: `FrameSampler` (zero-alloc summed-area table), `ScRgb` HDR conversion, `LetterboxDetector`.
  - `Layout/`: `DeviceGeometry` (natural shapes for all 20 SKUs), `SegmentCalibration` (`VisualToHardware` permutation), `SegmentRegionMapping`, `LayoutBuilder`, `CustomSegmentLayout` + `ArrangeGrid` (hand-arranged segments and their snapping grid tools), `SegmentGroup` (merges, typed segment ranges), `SegmentSpread` (level-aware area slicing), `LayoutHistory` (undo/redo of a light's layout).
  - `Devices/`: `ModelCatalog`, `DeviceConfig`, `SegmentScheduler`, `LightOutputBase`.
  - `Engine/`: `SyncEngine`, `DeviceTestRunner`, `EngineSnapshot`.
  - `Cloud/`: Govee developer API light-name import & matcher.
- `src/Sparkie.Platform.Windows` — DXGI Desktop Duplication (with HDR & automatic recovery from transient interruptions), GDI fallback, `DisplayConfig` SDR white level, WinRT Bluetooth LE (`WinRtBleLink`, `WinRtBleScanner`), and 1 ms timer / power-throttling opt-out.
- `src/Sparkie.App` — Avalonia 12 desktop UI with **compiled bindings** (`x:DataType`) and `CommunityToolkit.Mvvm`.
- `tests/Sparkie.Core.Tests` — Protocol vectors, colour math, geometry/calibration, latency/performance, and simulated LAN/BLE end-to-end tests.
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
3. **Continuous `AA 01` keep-alive:** Send `AA 01` every ~1.5 s **even while colour frames are actively streaming**; Govee BLE firmware drops clients after 10–55 s without it, and `AA 01` notifications also power the live RTT queue-drain fence.
4. **BLE anti-lag flow control:** Keep `PrepareAsync` (passive shared watcher) and `NegotiateAsync` outside `_connectGate`; switch to `Balanced` when `>= 3` BLE links are active; throttle sibling BLE lights during GATT paging; use `WriteValueAsync` for `WriteWithoutResponse` and post-write backpressure spacing.
5. **DXGI Auto recovery:** Never permanently downgrade DXGI HDR to SDR GDI on transient `DXGI_ERROR_ACCESS_LOST` / `E_ACCESSDENIED` interruptions.

## Project Memory & Skills
- `.claude/memory/vision-and-architecture.md` — Product vision, UX principles, and architectural boundaries.
- `.claude/memory/hardware-findings.md` — Verified real-hardware quirks, firmware versions, and protocol behaviour.
- `.claude/skills/sparkie-build-test/SKILL.md` — Build, test, screenshot inspection, and publish workflow.
- `.claude/skills/govee-ble-hardware-probe/SKILL.md` — Live BLE diagnostics & hardware verification workflow.
- `.claude/skills/sparkie-device-geometry/SKILL.md` — Adding/updating device SKUs, natural shapes, calibration, and region mapping.
