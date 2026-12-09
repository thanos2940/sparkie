# CLAUDE.md

Read [`AGENTS.md`](AGENTS.md) first for the full repository layout, build/test commands, and non-negotiable hardware invariants.

## Project Memory
- [`.claude/memory/vision-and-architecture.md`](.claude/memory/vision-and-architecture.md) — Product vision, design goals, and architecture boundaries.
- [`.claude/memory/hardware-findings.md`](.claude/memory/hardware-findings.md) — Verified real-hardware findings from the owner's Govee lights (`H6054`, `H6199`, `H6008`, `H617C`, `H6022`).

## Project Skills
- [`.claude/skills/sparkie-build-test/SKILL.md`](.claude/skills/sparkie-build-test/SKILL.md) — Building, testing (`-p:SparkieTargetWindows=true`), headless UI screenshots, and publishing `Sparkie.exe`.
- [`.claude/skills/govee-ble-hardware-probe/SKILL.md`](.claude/skills/govee-ble-hardware-probe/SKILL.md) — Probing real Govee BLE hardware (`AA 01`/`AA 04`/`AA 05`/`AA 06`) and inspecting `%APPDATA%\Sparkie\sparkie.log`.
- [`.claude/skills/sparkie-device-geometry/SKILL.md`](.claude/skills/sparkie-device-geometry/SKILL.md) — Adding SKUs, natural-shape device geometry, orientation calibration, and screen-region mapping.

## Working Conventions
- Keep `Sparkie.Core` 100% free of Windows/WinRT/DXGI dependencies so core tests run anywhere.
- `Sparkie.App` uses Avalonia 12 **compiled bindings** (`x:DataType`); verify zero binding errors via `Sparkie.App.Tests`.
- Always check `dotnet test Sparkie.sln -p:SparkieTargetWindows=true` (**0 warnings, 0 errors**) before committing.
- Keep `README.md` in sync with user-visible behaviour changes.
