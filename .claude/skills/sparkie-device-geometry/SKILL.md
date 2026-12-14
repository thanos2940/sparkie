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
- **Grid** (`ArrangeGrid.cs`, `CustomSegmentLayout.Grid`): square cells; rows = `GridRows` (saved, 0 = auto `clamp(round(√n·3), 12, 40)`), columns = `round(rows · AspectRatio)`. Tools place one-cell tiles filling `TileFill` (80 %) of a cell. `Snap` keeps a tile's size and centres it on a cell (odd span) or grid line (even span). Arrange tools: `Drop` (single tile: swap with the visible tile under the landed centre, else `MoveSnapped`/`Move`), `MoveSnapped` (grabbed anchor lands on the grid), `ArrangeInLine` (number order, from the selection's top-left cell, squeezed when longer than the grid), `FitToGrid` (nearest free cell; other visible tiles' cells count as taken), `PlaceInCell`, `Mirror`, `Rotate90` (aspect-corrected), `RepeatShape` (pattern repeats one selection-span further on, placed beside). `DeviceShapeView.PreviewDrop` mirrors `Drop`/`MoveSnapped` so the drag preview shows exactly where tiles land.
- **Place by lighting** (`LayoutPageViewModel.Arrange.cs`): lights the queued segment through the selection light, a canvas click (`CanvasPoint` → `CanvasClickCommand` → `PlaceAt`) puts it in that cell (swapping out an occupant), `ArrangeGrid.PredictNext` draws the dashed guess (Enter). The whole run merges into one undo step (merge key `placing`).
- **Many segments** (up to 255 over LAN razer): `MinNodeSize` is 0.002 and `MaxGridRows` 200, so 255 tiles fit side by side and each still gets a cell of the finest grid (the canvas thins grid lines to one every few cells when cells are under 5 px). `LayAlongPath`/`SpreadAlongPath` spread segments evenly along a clicked polyline in number order (measured with x stretched by the aspect ratio; one cell thick, `TileFill` of the spacing long); `LayoutPageViewModel.ManySegments.cs` drives it (`StartPath` → clicks via `CanvasClickCommand`, double-click = `CanvasPoint.Clicks ≥ 2` or a repeat point, Enter/Backspace/Esc; `IsPickingPoints` covers placing and drawing and disables undo while active; the drawn line commits as one step). `RowsToFit` (median Chebyshev pitch of consecutive tiles in cell units; tiles piled on one spot keep the grid) makes the grid finer before `TidyToGrid` so dense runs don't spill; `SplitIntoParts` names parts by range (`SegmentGroups.Ranges`). Canvas side (`DeviceShapeView.Zoom.cs`, `.Overlays.cs`): `Zoom`/`ViewCenter` (TwoWay, 1–8×, the canvas always fills the fitted viewport; hit tests and `GetCanvasPoint`/`GetNodeRenderRect` are zoom-aware), sparse number tags for tiles under 14×12 px (stride from 1/2/5/10/…, part ends, ≤3 picked, hovered; `NumberTags` records them for tests), part lines and the path draft preview.
- **Undo** (`LayoutHistory.cs`): observes the layout (runs, groups, calibration, regions, custom layout as JSON) after every `NotifyDeviceChanged` (`OnDeviceModelChanged` → `ObserveLayout`), so new edit paths are undoable without extra calls. Merge keys (`AsOneStep`) fold slider drags and arrow nudges into one step; a selection change breaks the merge; a segment-count change resets the history. After `Undo`/`Redo` the restored lists are new objects: rebuild runs/groups (`RebuildRuns`) and leave arrange mode if `CustomLayout` became null.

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
- Step 3 spreads an area over the selection by `SegmentSpread.Levels` on `DeviceLayout`: one slice per level along the spread axis, in the order the levels sit (bottom-to-top strips get the lowest slice on their lowest segment); segments level with each other (centres within 30 % of the smaller tile, e.g. a bar's front and back) share a slice; if every segment is level they get one slice each in number order. Step 3 also picks by typed numbers (`SegmentGroups.TryParseRanges`), by merged group (`SelectGroupsTogether` + `SegmentGroupIds`) and by missing area (`UnplacedSegments`, drawn dashed).
- **Selection light** (`LayoutPageViewModel.Canvas.cs`): on step 3 or in arrange mode, selected visual segments are sent white (via `VisualToHardware`) and the rest black. While syncing it uses `SyncEngine.SetStaticFrame` (raw hardware frame, no processing, wins over test patterns) so sync keeps running; otherwise `MainViewModel.RunStaticFrameAsync`. It is a pure function of page/step/selection state (`DesiredSelectionLight`) applied by a coalescing pump; every exit path (page, step, device, window hidden, sync start via `IsBusy`, walk/wizard) computes "nothing" and gives the light back.
- `ScreenPreview` (step 3): click/Ctrl/Shift select zones or around-blocks, round grip moves and corner squares (drawn **outside** the box so drags from a corner still draw) resize the selection's areas (`ZoneEdit`), double-click (plain, after a click on the same segment) opens **Exact position**, clicking another light's block switches light (`PreviewPick`).
- Layout step 2's **Play walk** (`LayoutPageViewModel.PlayWalkCommand`) walks in **visual** order and re-reads `VisualToHardware` each step, sending the mapped hardware index through `RunStaticFrameAsync`, so Rotate/Flip/Reverse apply live. Step 1 shape presets go through the existing `LayoutBuilder` apply commands (`Perimeter`, both sides, one edge, whole screen).

## 6. Required Tests
Update or add tests in:
- `tests/Sparkie.Core.Tests/GeometryAndCalibrationTests.cs` (all catalog SKUs, odd `N`, unknown SKU, permutation round-trips, region mapping).
- `tests/Sparkie.App.Tests/LayoutVisualizationAndCalibrationTests.cs` (headless Avalonia `DeviceShapeView` hit-testing, calibration wizard flow, screen-preview drag selection, zero binding errors).
- `tests/Sparkie.Core.Tests/ArrangementAndSegmentCountTests.cs` (segment counter over every count/guess, custom arrangement move/line-up/resize/round-trip, member groups, engine static frames, grid snapping and arrange tools, spread levels, layout history, typed segment ranges, path spreading, 255 tiles side by side, `RowsToFit`, parts of N).
- `tests/Sparkie.App.Tests/ArrangeAndSegmentToolsTests.cs` (selection lit on the light incl. through sync, arrange mode and its tools, drag swap/snap and arrow nudges, place by lighting, undo/redo incl. Ctrl+Z/Ctrl+Y, step 3 picking by number/group/unplaced, stage select/move/resize/double-click/light switching, segment counter lifecycle, and a 100-segment strip: zoom/scroll/pan, number tags, drawing a line, ‹/› block picking, parts of N, tidy refining the grid).
