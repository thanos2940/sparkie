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

### Hand-arranged segments (`src/Sparkie.Core/Layout/CustomSegmentLayout.cs`)
- `DeviceConfig.CustomLayout` (node `v` = visual segment `v`, normalized bounds + optional `Part` name) overrides every preset: `DeviceGeometryBuilder.Build` returns `DeviceShapeKind.Custom` (keep it the **last** enum member). Orientation is ignored for custom layouts (`RebuildForOrientation` returns them unchanged).
- `ToLayout(n)` tolerates segment-count changes: extra segments line up along the bottom (`"New segments"` part), surplus nodes are ignored; `EnsureCount` materializes them before editing.
- `FromLayout` seeds from the preset, widening/heightening the canvas to `[MinArrangeAspect 1.5, MaxArrangeAspect 2.0]` while keeping every node's pixel size and spacing.
- **Invariant:** when arranging starts (`LayoutPageViewModel.StartArrangeAsync`), a non-identity resolved `VisualToHardware` is frozen into `Calibration.VisualToHardware`, because Flip/Rotate are computed by reflecting node *positions*; moving tiles must never rewire the light.

## 3. Calibration & Permutations (`src/Sparkie.Core/Layout/SegmentCalibration.cs`)
- Physical calibration maps visual segment indices to hardware segment indices via a deterministic `VisualToHardware` permutation (validated & repaired on load in `AppConfig.Normalize`).
- `ApplyReverse`, `ApplyFlipHorizontal`, `ApplyFlipVertical`, and `ApplyRotate90` must remain deterministic and compute transforms against the post-rotation geometry.
- Interactive calibration uses `DeviceTestRunner.RunStaticFrameAsync` to light raw hardware segment indices one at a time while the user clicks where they see it in `DeviceShapeView`.

## 4. Screen-Region Mapping (`src/Sparkie.Core/Layout/SegmentRegionMapping.cs`, `LayoutBuilder.cs`)
- Per-segment `SegmentRegions` overrides integrate into `LayoutBuilder.ResolveVisualZones(DeviceConfig)` and must preserve full backward compatibility with v1 run/group configs.
- Always clamp coordinates through `RectN.Clamped()` (safe against `NaN`/`Infinity`).

### Merged (non-consecutive) groups (`src/Sparkie.Core/Layout/SegmentGroup.cs`)
- `SegmentGroup.Members` (visual indices, sorted) expresses merges like front+back of a bar; `Start`/`Count` then only span first..last member. `NormalizeMembers` stores an unbroken member list as a plain range (old-config compatible). `SegmentGroups.Leaders` leads a member group by its first member; range groups keep their old stretch semantics. `Merge`/`Split` replace/remove any group sharing a segment.

## 5. Where Geometry Shows Up in the UI
- `DeviceShapeView.ShowFirstSegmentMarker` outlines visual index 0 in white with a `1` badge (Lights detail drawing, Layout step 3). Keep visual index 0 = segment 1 after any permutation change.
- `DeviceViewModel.PhysicalLayout` / `VisualToHardware` are cached; call `InvalidateGeometry()` (or `Refresh()`) when the model, segment count or calibration changes.
- The Layout stage (`ScreenPreview.ShowLightsAround`) draws every light around the screen from `LayoutBuilder.ResolveVisualZones`, so it shows exactly what each segment samples (one block per visual segment; lamps/whole-screen lights as squares under the screen).
- Step 3 spreads an area over the selection in the order the segments sit on `DeviceLayout` (`OrderAlong`, ties by index), so bottom-to-top strips get the lowest slice on their lowest segment.
- **Selection light** (`LayoutPageViewModel.Canvas.cs`): on step 3 or in arrange mode, selected visual segments are sent white (via `VisualToHardware`) and the rest black. While syncing it uses `SyncEngine.SetStaticFrame` (raw hardware frame, no processing, wins over test patterns) so sync keeps running; otherwise `MainViewModel.RunStaticFrameAsync`. It is a pure function of page/step/selection state (`DesiredSelectionLight`) applied by a coalescing pump; every exit path (page, step, device, window hidden, sync start via `IsBusy`, walk/wizard) computes "nothing" and gives the light back.
- `ScreenPreview` (step 3): click/Ctrl/Shift select zones or around-blocks, round grip moves and corner squares (drawn **outside** the box so drags from a corner still draw) resize the selection's areas (`ZoneEdit`), double-click (plain, after a click on the same segment) opens **Exact position**, clicking another light's block switches light (`PreviewPick`).
- Layout step 2's **Play walk** (`LayoutPageViewModel.PlayWalkCommand`) walks in **visual** order and re-reads `VisualToHardware` each step, sending the mapped hardware index through `RunStaticFrameAsync`, so Rotate/Flip/Reverse apply live. Step 1 shape presets go through the existing `LayoutBuilder` apply commands (`Perimeter`, both sides, one edge, whole screen).

## 6. Required Tests
Update or add tests in:
- `tests/Sparkie.Core.Tests/GeometryAndCalibrationTests.cs` (all catalog SKUs, odd `N`, unknown SKU, permutation round-trips, region mapping).
- `tests/Sparkie.App.Tests/LayoutVisualizationAndCalibrationTests.cs` (headless Avalonia `DeviceShapeView` hit-testing, calibration wizard flow, screen-preview drag selection, zero binding errors).
- `tests/Sparkie.Core.Tests/ArrangementAndSegmentCountTests.cs` (segment counter over every count/guess, custom arrangement move/line-up/resize/round-trip, member groups, engine static frames).
- `tests/Sparkie.App.Tests/ArrangeAndSegmentToolsTests.cs` (selection lit on the light incl. through sync, arrange mode, stage select/move/resize/double-click/light switching, segment counter lifecycle).
