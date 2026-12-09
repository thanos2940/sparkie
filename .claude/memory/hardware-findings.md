# Sparkie — Verified Real-Hardware Findings

All findings below were verified directly against the owner's physical Govee lights on Windows 11 using live BLE probes (`AA 01`/`AA 04`/`AA 05`/`AA 06`) and `%APPDATA%\Sparkie\sparkie.log`.

## Owner's Hardware Fleet
| Device | SKU | Transport | Segments | Firmware Verified | Notes |
|---|---|---|---|---|---|
| Flow Pro Light Bars | `H6054` | BLE (no LAN toggle) | 12 (two 6-seg bars) | `1.09.13` | `BleStreamMode.Segments` (`33 05 15 01`). `AA 04` = `0x64` (strict 0–100; ignores `0xFE`). |
| DreamView T1 TV Backlight | `H6199` | BLE (Cloud+BLE, no LAN) | 15 (RGBIC perimeter) | `1.10.04` | `BleStreamMode.Segments` (`33 05 15 01`). `AA 04` = `0x64` is 100% max; `0xFE` actively **dims** it! |
| Smart LED Bulbs (×3) | `H6008` | BLE (`SingleColorAlt`) / LAN varies by rev | 1 | `1.00.59` | Uses `33 05 0D R G B`. `AA 04` = `0x64` is 100% max; `0xFE` actively **dims** it! `33 05 0D FF FF FF` is **dimmer** than `FE FE FE`! |
| 10m RGBIC BLE Strip | `H617C` | BLE-only | 15 | — | Added to `ModelCatalog.cs`. |
| Table Lamp 2 | `H6022` | Wi-Fi LAN + BLE | 15 (BLE) / 132 (LAN Razer) | — | Supports LAN Control (`razer` or `colorwc`); best candidate to offload from BLE to Wi-Fi. |

## Confirmed Hardware Quirks & Required Workarounds

### 1. BLE Brightness (`33 04`): ALWAYS send `0x64` (`100`) ONLY
- **Evidence:** Live testing on `H6008` (`1.00.59`), `H6199` (`1.10.04`), and `H6054` (`1.09.13`):
  - Sending `33 04 64` puts all three at **true 100% max brightness**.
  - Sending `33 04 FE` (`254`) or `33 04 FF` (`255`) afterward **actively dimmed** both `H6008` and `H6199` (they accepted `0xFE` into `AA 04`, wrapping/overflowing their 0–100 scale into a dim output).
- **Rule:** In `BleLightOutput.cs`, send `GoveeBle.Brightness(100)` (`33 04 64`) on start (and once after the first colour frame). Never follow it with `0xFE`/`0xFF`.

### 2. H6008 `SingleColorAlt` (`33 05 0D`): Cap RGB at `254` (`0xFE`)
- **Evidence:** On `H6008` FW `1.00.59` at `33 04 64`:
  - `33 05 0D FF FF FF` was visibly **dimmer** than `33 05 0D FE FE FE` (and 99% Brightness `(252,252,252)` was brighter than 100% `(255,255,255)`).
  - Also note: `AA 05` from Govee Home white mode returned `AA 05 0D FF E2 C0 12 5C` (`0x125C` = 4700 K dedicated WW/CW channel bytes at offsets 6–7).
- **Rule:** Keep the `<= 254` channel cap in `BleLightOutput.cs` for `BleStreamMode.SingleColorAlt`.

### 3. Continuous `AA 01` Keep-Alive During Streaming
- **Evidence:** When `AA 01` was only sent during idle gaps, `H6054` in `RazerExperimental` dropped at exact `10.1 s` intervals and `H6008` dropped every `24–70 s` during active streaming.
- **Rule:** Send `AA 01` every `1.5 s` independently of colour writes, even while actively streaming.

### 4. Windows WinRT BLE Queue Lag & Multi-Link Starvation
- **Evidence:** With 3 BLE lights on one Windows adapter (`H6054`, `H6199`, `H6008`):
  - Two `ThroughputOptimized` links starved the 3rd light (`H6008`), causing disconnects every ~40 s.
  - While `H6008` spent 4–9 s reconnecting, `WriteWithoutResponse` kept returning immediately into Windows' `bthport.sys` transit buffer, accumulating multi-second progressive lag on `H6054` and `H6199`.
- **Rule:** Keep all 4 anti-lag layers in `BleLightOutput.cs` and `WinRtBleLink.cs`:
  1. `AA 01` -> `_notify` RTT echo fence & queue drain (`rtt > 120 ms` pauses writes to drain buffer back to 0 ms lag).
  2. Switch to `Balanced` when `>= 3` BLE links are active + read Windows 11 `GetConnectionParameters().ConnectionInterval`.
  3. Throttle sibling BLE lights to `4 pkt/s` while `_connectGate` is held by another connecting light.
  4. Use lightweight `WriteValueAsync` for `WriteWithoutResponse` and post-write backpressure spacing when `writeDuration > 20 ms`.

### 5. Wi-Fi LAN UDP Port 4002 Contention
- **Evidence:** `sparkie.log` caught `SocketException` on UDP 4002 when Govee Desktop / SignalRGB / OpenRGB was running.
- **Rule:** `GoveeLanClient` binds UDP 4002 exclusively first to detect and report port contention, and sends discovery scans from port 4002 to punch a stateful Windows Firewall hole.
