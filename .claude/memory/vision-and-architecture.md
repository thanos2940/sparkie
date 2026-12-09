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
   - Users select segments directly on the natural-shape device view (click, Ctrl+Click, Shift+Click, marquee drag, or part headers) and drag-draw or assign the exact screen region each segment samples from (`SegmentRegionMapping.cs` + `ScreenPreview.cs`).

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
  - Preview layer rebuilds and device colour-strip updates are skipped when on non-preview pages (Lights/Settings/Log).
