# Sparkie — Vision & Architecture Memory

## Product Vision
Sparkie aims to be the best local, zero-cloud, low-latency ambient lighting sync app for Govee lights on Windows — matching or beating Govee's own DreamView experience while giving power users full control over mixed Wi-Fi and Bluetooth setups:

1. **Instant, Lag-Free Reactivity:**
   - Capture directly from the GPU via DXGI Desktop Duplication (including 16-bit scRGB HDR with live Windows SDR white-level tracking) and automatically recover back to DXGI after UAC prompts, `Win+L`, fullscreen switches, or sleep/resume.
   - Never accumulate stale frames in OS Bluetooth driver buffers (`bthport.sys`), even when multiple BLE lights share one Windows adapter.
   - Adaptive **One-Euro** temporal smoothing: hides subtle flicker on slow scenes while keeping near-zero lag on pans and instant snapping on scene cuts at *any* brightness.

2. **Accurate & Vivid Colour Calibration:**
   - Linear-light zone averaging (`FrameSampler` SAT) + linear-light white balance (per-light Kelvin temperature + RGB gains) and saturation.
   - **Relative brightness** (inspired by Govee DreamView): lifts dim and mid-tone screen colours so dark scenes still glow richly while keeping exact hue ratios and true black off.
   - Per-light **Gamma**, soft-knee black level, optional minimum backlight floor, and an interactive **5-step Guided Colour Calibration** flow on the Lights page.

3. **Natural-Shape Device Visualization, Calibration & Direct Screen Mapping:**
   - Every supported Govee SKU is visualized in its **natural physical shape** (`DeviceGeometry.cs` + `DeviceShapeView.cs`): e.g. Flow Pro as two 6-segment columns, TV backlights as perimeter strips, lamps as vertical rings/columns, strips as linear chains, bulbs as single orbs.
   - Users can place lights in any physical orientation (vertical, horizontal, flipped, reversed) and run an **interactive segment calibration wizard** that lights one hardware segment at a time so the user clicks where they physically see it (`SegmentCalibration.cs` -> deterministic `VisualToHardware` permutation).
   - Users select segments directly on the natural-shape device view (click, Ctrl+Click, Shift+Click, marquee drag, or part headers) and drag-draw or assign the exact screen region each segment samples from (`SegmentRegionMapping.cs` + `ScreenPreview.cs`), or select/move/resize areas right on the stage.
   - When no preset matches the real light (e.g. gaming bars with front/back/bottom segments), users **arrange segments freely** on a snapping grid canvas with layout tools, place-by-lighting and undo (`CustomSegmentLayout`, `ArrangeGrid`, `LayoutHistory`); lights with many segments (100+) get zoom/pan, sparse number tags, a draw-a-line tool that spreads a run along a clicked path, block-at-a-time picking, parts of N and a grid that refines itself when tidying, merge any segments (`SegmentGroup.Members`), and see the **current selection lit white on the real light** (rest dark) while placing.
   - The **segment counter** (`SegmentCountProbe`) finds a light's real segment count by yes/no questions while lighting one segment at a time: catalog guess first, then binary search (BLE/ptReal masks ignore bits past the end).

## Architectural Boundaries
- **`Sparkie.Core` (pure .NET 10, cross-platform):**
  - Owns all protocols, colour math, layout/geometry/calibration models, `SegmentScheduler`, `SyncEngine`, `DeviceTestRunner`, config normalization/migration, and Govee cloud name matching.
  - All time-sensitive loops accept injectable/internal timeouts or virtual time (`TimeProvider` / internal overrides) so unit tests stay fast and deterministic.
  - `EngineSnapshot` publishes immutable `PublishedColors` with both hardware-order `Colors` and visual-order `VisualColors`.
- **`Sparkie.Platform.Windows` (`net10.0-windows10.0.22621.0`):**
  - Conditionally compiled when `SparkieTargetWindows=true` (automatic on Windows hosts).
  - Owns DXGI/GDI capture, `DisplayConfig` P/Invoke, WinRT BLE (`WinRtBleLink`, `WinRtBleScanner`), and Windows timer/power-throttling helpers.
- **`Sparkie.App` (Avalonia 12 + CommunityToolkit.Mvvm):**
  - Strictly uses compiled bindings (`x:DataType`).
  - `MainViewModel` coordinates `SyncEngine`, `DeviceTestRunner`, and calibration outputs under `_testGate` / `_syncGate` so sync, test patterns, colour calibration, and segment calibration are mutually exclusive and cleanly disposed on window close / OS `ShutdownRequested`.
  - Preview layer rebuilds are skipped when on non-preview pages (Lights/Settings/Log); per-light `VisualColors` are pushed only while Live sync, Layout, Lights or the tray flyout (`IsTrayFlyoutVisible`) is showing.
  - **Updates are seamless and in place** (`MainViewModel.Updates.cs`): checks on start (2.5 s) and every 12 h while `CheckForUpdatesOnLaunch` ("Check for updates automatically"), downloads quietly, and shows the banner only when ready (or failed / can't self-update). **Restart & update** quits via `App.QuitCoreAsync(restartForUpdate)`, which starts the downloaded exe's `UpdateInstaller` (Core) with an `UpdateTicket` carrying `StartHidden`/`ResumeSync`; the next start reads `update-result.json` (`TakeOutcome`, fresh for 2 min) to resume and show *Sparkie is updated to x.y.z*. Never send people to the release page to install; it's only **What's new**, or the fallback for copies that can't replace themselves (`dotnet run`, `Sparkie.dll` beside the exe).

## UX Principles (2026 redesign)
- **Plain language by default.** Live sync shows a power button (`PowerButtonText` "Sync on"/"Sync off"), a plain status line (`SyncHeadline`; off = "Off — your lights are back to normal") and four sliders. Technical facts (`DetailFacts`: capture, screen fps, light updates/s, colour work ms, black-bar state) and per-light `DetailsLine` sit behind the **Details** toggle (`SyncPageViewModel.ShowDetails`, not persisted). Never show latency/delay figures: the engine does not measure them.
- **Part/All** is `ColorSettings.SyncMode` (Core, persisted as `"syncMode"`). In All mode `SyncEngine` computes the letterbox-trimmed screen average once per frame and fills every segment with it; output/transport code is unchanged.
- **Reaction speed** is a UI-only mapping (`ReactionSpeedScale`) onto `ColorSettings.SmoothingMs`; adaptive smoothing, snap and black bars stay on Settings.
- **Smooth blend** (`ColorSettings.Transition = TransitionStyle.Blend`, persisted `"transition"`, default `Responsive`) replaces snap + One-Euro with `CriticallyDampedBlend` (exact critically damped step, ω = 1.58/τ so 95 % at 3τ like the EMA) for Govee-like eased fades; toggled on Live sync and Settings. Blend runs in OKLab (`OkLab`, no lightness dip between vivid colours) with a per-segment committed target that only moves when the screen colour is more than `ColorSettings.BlendDeadband` (OKLab ΔE, default 0.02, UI "Ignore small changes", quadratic 0..0.15) away; on arrival it snaps to the exact committed sRGB so rounding never flickers.
- Raw-frame owners (walk, identify wizard, selection light, segment counter) are mutually exclusive: `MainViewModel.IsStaticFrameOwned` gates `RunStaticFrameAsync`, and device edits never restart a test pattern over a static frame.
- Lights page = list + detail with Overview / Connection / Colour tabs (`SelectedDetailTab`); Layout = 3 steps (Shape, Orientation walk, Screen areas) with the old tools under Advanced; tray left-click opens `TrayFlyoutWindow` (Windows border, opaque), right-click keeps the native menu.
