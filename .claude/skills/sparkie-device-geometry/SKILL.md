---
name: sparkie-device-geometry
description: Add or update Govee device SKUs, natural-shape physical segment layouts, orientation calibration permutations, and segment-to-screen region mappings in Sparkie.
---

# Adding & Updating Sparkie Device Geometry and Calibration

## 1. Model Catalog (`src/Sparkie.Core/Devices/ModelCatalog.cs`)
- Add or update the SKU entry with:
  - Friendly model name, default segment count (transport-aware if BLE vs LAN Razer differs, e.g. `H6022`), default `BleStreamMode`, and `LanStreamMode` (if LAN Control is supported).
  - Natural `DeviceShapeKind` (`DualLightBars`, `TvPerimeter`, `LedStrip`, `TableLamp`, `FloorLamp`, `CurtainGrid`, `PanelCluster`, `Bulb`, `SingleZoneBar`).
- Ensure `ModelCatalog` SKU matching supports non-hex alphanumeric SKUs (e.g. `H617C`).

## 2. Natural-Shape Geometry (`src/Sparkie.Core/Layout/DeviceGeometry.cs`)
- `DeviceGeometryBuilder.Build(DeviceConfig)` produces normalized physical segment positions, aspect ratios, and logical part headers (e.g. `"Left bar"` / `"Right bar"` for `DualLightBars`, `"Top"` / `"Left"` / `"Right"` / `"Bottom"` for `TvPerimeter`).
- Handle custom/arbitrary segment counts (including odd `N` and unknown SKUs) gracefully without throwing or producing `NaN`/overlapping geometry.

## 3. Calibration & Permutations (`src/Sparkie.Core/Layout/SegmentCalibration.cs`)
- Physical calibration maps visual segment indices to hardware segment indices via a deterministic `VisualToHardware` permutation (validated & repaired on load in `AppConfig.Normalize`).
- `ApplyReverse`, `ApplyFlipHorizontal`, `ApplyFlipVertical`, and `ApplyRotate90` must remain deterministic and compute transforms against the post-rotation geometry.
- Interactive calibration uses `DeviceTestRunner.RunStaticFrameAsync` to light raw hardware segment indices one at a time while the user clicks where they see it in `DeviceShapeView`.

## 4. Screen-Region Mapping (`src/Sparkie.Core/Layout/SegmentRegionMapping.cs`, `LayoutBuilder.cs`)
- Per-segment `SegmentRegions` overrides integrate into `LayoutBuilder.ResolveVisualZones(DeviceConfig)` and must preserve full backward compatibility with v1 run/group configs.
- Always clamp coordinates through `RectN.Clamped()` (safe against `NaN`/`Infinity`).

## 5. Required Tests
Update or add tests in:
- `tests/Sparkie.Core.Tests/GeometryAndCalibrationTests.cs` (all catalog SKUs, odd `N`, unknown SKU, permutation round-trips, region mapping).
- `tests/Sparkie.App.Tests/LayoutVisualizationAndCalibrationTests.cs` (headless Avalonia `DeviceShapeView` hit-testing, calibration wizard flow, screen-preview drag selection, zero binding errors).
