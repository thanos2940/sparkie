---
name: govee-ble-hardware-probe
description: Diagnose real Govee BLE/LAN hardware issues using live logs, config inspection, and direct BLE query/send probes (AA 01/04/05/06 and 33 04/05 frames).
---

# Govee BLE & LAN Hardware Probe Workflow

Use this workflow when debugging real-hardware behaviour (dimness, disconnects, lag, wrong colours, or LAN discovery failures) on Windows.

## 1. Check Live Process, Config & Logs First
Always verify which `Sparkie.exe` binary is actually running (users often minimize an older build to the system tray) and inspect live config + logs:
```powershell
Get-Process Sparkie -ErrorAction SilentlyContinue | Select-Object Id, Path, StartTime
Get-Content "$env:APPDATA\Sparkie\config.json"
Get-Content "$env:APPDATA\Sparkie\sparkie.log" -Tail 80
```
Look specifically for:
- `UDP port 4002 is already in use` → Govee Desktop, SignalRGB, Razer Synapse, or OpenRGB is intercepting LAN discovery replies.
- `is not an IP address` → User switched a BLE device to Wi-Fi without updating its MAC address to an IPv4 address.
- `Connection lost after …` on one light → The line says when the light last answered, its messages/s, connection interval, link timeout and whether another light was connecting. Check keep-alive cadence, adapter load (`>= 3` BLE lights should use `Balanced`), or phone Govee Home holding the link.
- With *Capture debug logs* on, `Last 10 s: …` per Bluetooth light → `limit` below `setting` means its connection carries less than the setting. Answers far above `normal` mean a queue; unanswered `AA 01` mean the light leaves answers out. `at most … ms late` is Sparkie itself waking up late (busy PC).
- `Last 10 s: … pictures, … ms old` from `Capture` → Far above 5 ms on average means the GPU is too busy to finish pictures in time.

## 2. Probing Real BLE Hardware Directly
Before connecting to a Govee light directly over BLE, ensure:
1. Sync is stopped (or Sparkie is quit from the tray).
2. Govee Home on any nearby phone is closed (Govee BLE lights accept only 1 central connection at a time).

Use Govee's 20-byte XOR-checksummed query frames on write char `...2b11` while subscribed to notify char `...2b10`:
- `AA 01 ... AB` — Power state (`AA 01 01` = on, `AA 01 00` = off) & keep-alive echo.
- `AA 04 ... AE` — Current hardware brightness byte (e.g. `0x64` = 100 on `0..100` models).
- `AA 05 ... AF` — Current colour mode & payload (e.g. `AA 05 0D R G B <kelvinHi> <kelvinLo>` on H6008, `AA 05 15 01` on RGBIC strips/bars).
- `AA 06 ... AC` — ASCII firmware version string.

## 3. Verified Protocol Rules
- **Hardware brightness (`33 04`):** Send `33 04 64` (`100`) only. Do **not** send `33 04 FE` or `33 04 FF` afterward — real `H6008` and `H6199` firmware accepts `0xFE` and **dims** the light!
- **`H6008` colour (`33 05 0D`):** Cap RGB channels at `254` (`0xFE`); `FF FF FF` is noticeably dimmer than `FE FE FE`.
- **Keep-alive (`AA 01`):** Must be sent periodically (~1.5 s) even during continuous colour streaming.
