# Sparkie — Verified Real-Hardware Findings

All findings below were verified directly against the owner's physical Govee lights on Windows 11 using live BLE probes (`AA 01`/`AA 04`/`AA 05`/`AA 06`) and `%APPDATA%\Sparkie\sparkie.log`.

## Owner's Hardware Fleet
| Device | SKU | Transport | Segments | Firmware Verified | Notes |
|---|---|---|---|---|---|
| Flow Pro Light Bars | `H6054` | BLE (no LAN toggle) | 12 (two 6-seg bars) | `1.09.13` | `BleStreamMode.Segments` (`33 05 15 01`). `AA 04` = `0x64` (strict 0–100; ignores `0xFE`). |
| DreamView T1 TV Backlight | `H6199` | BLE (Cloud+BLE, no LAN) | 15 (RGBIC perimeter) | `1.10.04` | `BleStreamMode.Segments` (`33 05 15 01`). `AA 04` = `0x64` is 100% max; `0xFE` actively **dims** it! |
| Smart LED Bulbs (×3) | `H6008` | BLE (`SingleColorAlt`) / LAN varies by rev | 1 | `1.00.59` | Uses `33 05 0D R G B`. `AA 04` = `0x64` is 100% max; `0xFE` actively **dims** it! `33 05 0D FF FF FF` is **dimmer** than `FE FE FE`! Drops at `+12–14 s` (~82 writes) above `~5–8 msg/s`; rock-solid at `~3.5 msg/s`. |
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
- **Verified on real lights (2026-12-22 / 2026-12-23, `sparkie.log` with debug logging on Windows 11 HDR):**
  - **All three tested lights (`H6054`, `H6199`, `H6008`) answer `AA 01` 100% reliably** when healthy — including at ~3/s on `H6054` (`31/31`, `32/32`), ~2/s on `H6199` (`23/23`, `21/21`), and `100/100` on `H6008` at 3 fps. Every `33 05` colour write also echoes a `33 05` notification back (`H6008` also emits occasional `EE 20` notifications).
  - **Real Windows 11 connection parameters (ATT MTU 247, `WriteWithoutResponse` on all three):**
    - `H6054` & `H6199`: connect at `15 ms` / `3000 ms` timeout; under `Balanced` (3 lights), move to `60 ms` / `4000 ms` timeout; healthy `AA 01` RTT `56–77 ms` fastest (`normal`), `93–135 ms` median; `H6054` carries `~50–70 msg/s` at `60 ms` interval with 0 drops across all runs; `H6199` had 0 drops across all runs.
    - `H6008` (`E14F`): connects at `60 ms` / `9600 ms` timeout (briefly `15 ms` / `9600 ms` during GATT setup); under `Balanced`, moves to `60 ms` / `4000 ms` timeout; healthy `AA 01` RTT `65–78 ms` fastest, `72–127 ms` median.
  - **`H6008` (`E14F`, FW `1.00.59`) sustained rate limit:** At `8–9 msg/s` (`maxFps = 10`), `E14F` stalled at `+8–10 s` (~67 colour writes) and permanently stopped answering at `+12–14 s` (81–83 colour writes) until supervision timeout disconnected it (`+17–21 s` at `4 s` timeout, `+23–24 s` at `9.6 s` timeout) — **even completely alone with zero other lights and its native `9.6 s` timeout** (19/19 sessions dropped). Lowering `maxFps` to `3` (`3.1–3.8 msg/s` total) ran **2 min 38 s with 0 drops, 428 colour writes, `100/100` `AA 01` answered, and 0 pauses**. `BleTopSpeed.Lowest` was therefore lowered from `10` to `3` (starting from `EffectiveSetting`, capped by `MaxFps + 1` in full-frame modes) and `BleFlowController` now slows past `0.35 * setting` on timeouts so overloaded bulbs stabilize automatically.
  - **Cross-light freeze from dead-link writes:** Whenever `E14F` went silent before disconnect, continuing to send `4–6` colour writes/s into its dead link filled Windows' shared HCI ACL TX buffer and stalled both `H6054` and `H6199` for `1–3 s` (`No answer to AA 01 for 1201 ms`, `slowest write` up to `169 ms`) until `E14F` disconnected. `BleFlowController` now holds colours after 2 consecutive unanswered `AA 01` timeouts (sending only `1.5 s` keep-alives until an answer returns) without falsely marking a dying link as `Poor`.
  - **Capture & precision timing:** Verified `1 ms timer: True, power throttling off: True, higher priority: True`; `DxgiReadback` held steady `1.5–2.1 ms` average frame age (`2–5 ms` max) with `0` GPU wait timeouts in steady state and `≤ 2 ms` thread wakeup jitter.
  - **Still open:** `H617C` `AA 01` answer reliability was not tested in these runs (not connected).

### 5. Wi-Fi LAN UDP Port 4002 Contention
- **Evidence:** `sparkie.log` caught `SocketException` on UDP 4002 when Govee Desktop / SignalRGB / OpenRGB was running.
- **Rule:** `GoveeLanClient` binds UDP 4002 exclusively first to detect and report port contention, and sends discovery scans from port 4002 to punch a stateful Windows Firewall hole.

## 2026-12-10 probe results (scratchpad probe tool, real hardware)
- **`H6022` Table Lamp 2 (F1:66:03:86:58:70) ignores all Govee BLE commands from the PC.** GATT has the standard `1910` service (`2b10` notify, `2b11` write+notify, `2b12` version = `01 01`, i.e. plaintext per `RequiresEncryption`), but it answered nothing: plaintext `AA 01/04/05/06/23/A5` (acked or not, replies watched on both `2b10` and `2b11`) and the AES-GCM handshake (tag 16 and 12) all got no reply, and it drops the link about 9 s after connecting. It also has a vendor OTA-style service `02f00000-…fe00` (`ff02` reads `"ntf_enable"`). **Do not write to `ff01`.** Use the lamp over Wi-Fi (LAN, DreamView Razer) instead.
- **`AA A5 <page>` reads segment state back, 4 slots per page (`brightness R G B`).** The real segments end at the first slot whose brightness byte is > `0x64`, which was `92 64 64 64` on both devices tested. `H6199` reports 15 (known count) and **`H6054` reports 12**, which confirms 12 Bluetooth segments even though the user counted 46 LEDs or zones. The slots after the marker are leftover memory and some of them look valid, so stop at the marker. Implemented: `BleLightOutput.ReadSegmentCountAsync` (pages served between frames by the streaming loop; `GoveeBle.TryCountSegments`), used by the Lights page segment counter as its first guess; verified through the real output on H6054 (12, 1.7 s) and H6199 (15, 2.1 s). `AA 23` returns `00 01 11 37` (H6199) or `00 01 10 00` (H6054); meaning unknown.
- `BleLightOutput` now tracks whether a light ever replies: after 3 unanswered keep-alives it warns, and if the link then drops it fails with `NoReplyMessage` (points the user to Wi-Fi). The owner has since moved the H6022 to Wi-Fi (Razer, 128 segments, 192.168.2.180).
- `GoveeLanClient` used to give up on UDP 4002 for good if another app held it at startup (then "No reply from <ip>" forever). It now retries every `ListenRetryInterval` (5 s) and takes the port once it is free.
