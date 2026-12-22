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
- **Rule:** Send `AA 01` at the latest `1.5 s` after the previous one, independently of colour writes, even while actively streaming.

### 4. Windows WinRT BLE Queue Lag & Multi-Link Starvation
- **Evidence:** With 3 BLE lights on one Windows adapter (`H6054`, `H6199`, `H6008`):
  - Two `ThroughputOptimized` links starved the 3rd light (`H6008`), causing disconnects every ~40 s.
  - While `H6008` spent 4–9 s reconnecting, `WriteWithoutResponse` kept returning immediately into Windows' `bthport.sys` transit buffer, accumulating multi-second progressive lag on `H6054` and `H6199`.
- **Rule:** Keep all 4 anti-lag layers in `BleFlowController.cs`, `BleLightOutput.cs` and `WinRtBleLink.cs`:
  1. The light's answers to `AA 01` show the queue. A busy light gets one about 4 times a second; when an answer is late, colours pause, a closing `AA 01` measures what the link carries, and the rate goes just below that. A light with little to send keeps the fixed limits (`rtt > 120 ms` pauses).
  2. `Balanced` for every link when there are `>= 3` BLE lights + read Windows 11 `GetConnectionParameters().ConnectionInterval`. `BleLinkSpeedPolicy` counts a light from `PrepareAsync` until 2 min after a loss, so the others don't go back to the fast mode while a dropped light reconnects.
  3. Sibling BLE lights start at `4 pkt/s` while `_connectGate` is held by another connecting light. The owner agreed (2026-12-22) that they may speed up, to half their rate, while their answers stay quick; after a failed attempt they stay at 4.
  4. Use lightweight `WriteValueAsync` for `WriteWithoutResponse` and post-write backpressure spacing when `writeDuration > 20 ms`.
- **Not verified on the real lights yet (2026-12-22):** the limits in `BleFlowController` come from simulated radios (`SimulatedBleRadio.cs`). Still open: whether every light answers `AA 01` reliably 4 times a second, whether `H617C` answers at all, and the real answer times and link timeouts. The 10-second debug lines in `sparkie.log` show all of that.

### 5. Wi-Fi LAN UDP Port 4002 Contention
- **Evidence:** `sparkie.log` caught `SocketException` on UDP 4002 when Govee Desktop / SignalRGB / OpenRGB was running.
- **Rule:** `GoveeLanClient` binds UDP 4002 exclusively first to detect and report port contention, and sends discovery scans from port 4002 to punch a stateful Windows Firewall hole.

## 2026-12-10 probe results (scratchpad probe tool, real hardware)
- **`H6022` Table Lamp 2 (F1:66:03:86:58:70) ignores all Govee BLE commands from the PC.** GATT has the standard `1910` service (`2b10` notify, `2b11` write+notify, `2b12` version = `01 01`, i.e. plaintext per `RequiresEncryption`), but it answered nothing: plaintext `AA 01/04/05/06/23/A5` (acked or not, replies watched on both `2b10` and `2b11`) and the AES-GCM handshake (tag 16 and 12) all got no reply, and it drops the link about 9 s after connecting. It also has a vendor OTA-style service `02f00000-…fe00` (`ff02` reads `"ntf_enable"`). **Do not write to `ff01`.** Use the lamp over Wi-Fi (LAN, DreamView Razer) instead.
- **`AA A5 <page>` reads segment state back, 4 slots per page (`brightness R G B`).** The real segments end at the first slot whose brightness byte is > `0x64`, which was `92 64 64 64` on both devices tested. `H6199` reports 15 (known count) and **`H6054` reports 12**, which confirms 12 Bluetooth segments even though the user counted 46 LEDs or zones. The slots after the marker are leftover memory and some of them look valid, so stop at the marker. Implemented: `BleLightOutput.ReadSegmentCountAsync` (pages served between frames by the streaming loop; `GoveeBle.TryCountSegments`), used by the Lights page segment counter as its first guess; verified through the real output on H6054 (12, 1.7 s) and H6199 (15, 2.1 s). `AA 23` returns `00 01 11 37` (H6199) or `00 01 10 00` (H6054); meaning unknown.
- `BleLightOutput` now tracks whether a light ever replies: after 3 unanswered keep-alives it warns, and if the link then drops it fails with `NoReplyMessage` (points the user to Wi-Fi). The owner has since moved the H6022 to Wi-Fi (Razer, 128 segments, 192.168.2.180).
- `GoveeLanClient` used to give up on UDP 4002 for good if another app held it at startup (then "No reply from <ip>" forever). It now retries every `ListenRetryInterval` (5 s) and takes the port once it is free.
