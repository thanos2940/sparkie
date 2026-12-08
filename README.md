# Sparkie

Screen-synced lighting for Govee lights on Windows. Sparkie watches your monitor and makes each light show the colours from the part of the screen it sits next to, over **Wi-Fi** (Govee's LAN API and DreamView streaming) or **Bluetooth**.

> **Status: first version.** It builds, and its automated tests pass on Linux and on GitHub's Windows build machines: protocol test vectors, a simulated Wi-Fi light, a simulated Bluetooth light including the encrypted handshake, and off-screen tests of the whole UI. It has **not yet been run against real Govee lights, or on a Windows PC with a screen and Bluetooth**, so expect to adjust a setting or two per light. Please report what works with your models.

## What it does

- Captures a monitor about 30 times a second using DXGI Desktop Duplication. The image is shrunk on the graphics card first, so the cost stays low even at 4K. GDI capture is the fallback.
- You place each light's segments around the screen: one edge, bars on both sides, a strip around the screen, or custom areas. Each segment takes the average colour of its area.
- Colours reach each light in the fastest way it supports:
  - **Wi-Fi lights with LAN Control:** the DreamView ("Razer") streaming protocol, with every segment in every frame over UDP.
  - **Bluetooth-only lights, and Wi-Fi lights without LAN Control:** Bluetooth LE segment colour commands. The most out-of-date segments go first. Newer lights that encrypt their Bluetooth traffic are detected and handled automatically.
- Colour tuning: smoothing with instant scene cuts, saturation, gamma, black level and letterbox (black bar) detection. Each light also has its own brightness and colour balance.
- Built-in tests: solid colours, rainbow, and a **segment walk** to count segments and find where a strip starts.
- Tray icon, start with Windows, and start sync on launch.

## Will it work with my lights?

| Your light | How Sparkie talks to it | What you get |
|---|---|---|
| Wi-Fi light whose settings in the Govee Home app have **LAN Control** | Wi-Fi, DreamView streaming | Every segment, up to ~30 updates per second |
| Wi-Fi light without LAN Control | Bluetooth (Govee's Wi-Fi lights also have Bluetooth) | Every segment, but fewer updates per second (see below) |
| Bluetooth-only strip or lamp | Bluetooth | Same as above |
| DreamView hosts such as Flow Plus / Flow Pro bars | Add each light on its own, over Wi-Fi if it offers LAN Control, otherwise Bluetooth | Sparkie drives every light directly and doesn't use DreamView groups |
| Lights reachable only through the Govee cloud | Not supported | The cloud API allows a few requests a minute, far too slow for live sync |

Limits worth knowing:

- **Bluetooth is slow.** It carries a few dozen small messages per second per light, so on a strip with many segments, fast scenes lag slightly. On Windows 11, Sparkie asks for a faster Bluetooth connection.
- **One Bluetooth connection per light.** A Govee light talks to one device at a time. While syncing, close the Govee Home app on your phone, or turn off the phone's Bluetooth.
- **Windows can hold a limited number of Bluetooth LE connections at once**, typically around 7 to 10 depending on the adapter.
- **Protected video** (some streaming apps and browsers) shows as black in every screen capture. In a browser, turning off hardware acceleration often helps.
- **HDR** desktops are converted to standard range before sampling, which can look washed out. Raise Saturation if so.
- **Segment counts and order vary by model** and aren't documented by Govee. Sparkie suggests values for some models; use the segment walk test to confirm them.

## Getting started

1. Get `Sparkie.exe`. On GitHub, open **Actions → Build**, pick the latest successful run and download the *Sparkie-win-x64* artifact (a zip containing `Sparkie.exe`), or build it yourself (see below). It's a single file and needs no installation.
2. In the **Govee Home** app, for each Wi-Fi light: open the light, tap the settings gear and turn on **LAN Control** if it's there.
3. Run `Sparkie.exe`. The exe isn't signed, so Windows SmartScreen may warn about it: select *More info → Run anyway*. When Windows Firewall asks, **allow it on private networks**: lights send their replies to UDP port 4002 on this PC.
4. **Lights → Find lights**, then **Add** each light. Each light is listed with its model number (for example H6199), which the Govee Home app also shows. If a light is missing, use **Add manually** with its IP address or Bluetooth address.
5. Select a light, then **Test → Segment walk**. One segment lights at a time, and segment 1 shows red. Count the segments, set **Number of segments**, and note where segment 1 is.
6. **Layout:** pick the light, choose a **Quick setup** (e.g. *Left edge*, *Bars on both sides* or *Strip around the screen*), then adjust the runs until the numbers in the preview match where the segments really are. Select **Flip** if the order is backwards.
7. Select **Start sync**.

Settings are saved to `%APPDATA%\Sparkie\config.json` and the log to `%APPDATA%\Sparkie\sparkie.log`.

## Troubleshooting

| Problem | Things to try |
|---|---|
| A Wi-Fi light isn't found | Check LAN Control is on and the light is on the same network and subnet as the PC. Allow Sparkie in Windows Firewall (Private). Close **Govee Desktop** and **Razer Synapse/Chroma**, which can also use port 4002. Add the light's IP under *Settings → Network*. |
| A Wi-Fi light is found but doesn't change | Set *Wi-Fi mode* to *Single colour: official LAN command*, which every LAN light supports, or raise *Start delay (ms)* to 700. Check for a firmware update in the Govee app. Otherwise switch the light to Bluetooth. |
| A Bluetooth light won't connect | Close the Govee Home app on every phone, or turn off the phones' Bluetooth. Move the PC closer, or use a USB Bluetooth adapter on an extension cable. Try *Encryption* **On** or **Off** instead of Automatic. |
| A Bluetooth light stutters or drops | Lower *Bluetooth messages per second* (e.g. to 20) and *Maximum updates per second*. Too many Bluetooth lights on one adapter can also cause this. |
| Colours are wrong on one light | Check *Bluetooth mode*: some single-colour models need *Single colour, alternate command*. Use the colour balance sliders to match lights. |
| Everything is black while watching video | That's protected video (see Limits). Test with the *Test pattern: coloured edges* capture method to check the rest of the setup. |

The **Log** page (select *Show details* for more) shows connection attempts and errors. Please include it when reporting a problem.

## Building from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
dotnet test Sparkie.sln
```

```bash
dotnet run --project src/Sparkie.App
```

```bash
dotnet publish src/Sparkie.App -c Release -r win-x64 -o publish
```

The last command produces a self-contained `publish/Sparkie.exe` (about 57 MB) that runs on Windows 10 (version 2004) or later.

On Linux and macOS the app builds without screen capture and Bluetooth: it runs with test patterns only, which is useful for UI work. To compile the Windows version there, add `-p:SparkieTargetWindows=true`.

## Project layout

- `src/Sparkie.Core` has no Windows dependencies:
  - Protocols: Govee LAN JSON, DreamView/Razer packets, Bluetooth frames and the Bluetooth AES-GCM session.
  - Colour pipeline, layout model, Bluetooth update scheduler, sync engine and settings.
- `src/Sparkie.Platform.Windows` has the DXGI Desktop Duplication and GDI capture, and WinRT Bluetooth LE.
- `src/Sparkie.App` is the Avalonia desktop UI.
- `tests/Sparkie.Core.Tests` holds protocol vectors, colour and layout tests, and end-to-end tests against a simulated UDP light and a simulated Bluetooth light.
- `tests/Sparkie.App.Tests` holds headless UI tests that render every page with Skia and drive sync, discovery, tests and layout tools. Set `SPARKIE_SCREENSHOTS=<folder>` to keep the screenshots.

## Protocol notes and credits

Sparkie builds on public work by people who documented these protocols:

- **LAN API:** Govee's [WLAN guide](https://app-h5.govee.com/user-manual/wlan-guide).
  - Discovery is a multicast scan to 239.255.255.250:4001; lights reply to port 4002, and commands go to port 4003.
  - Also used by [govee2mqtt](https://github.com/wez/govee2mqtt) and the [openHAB Govee binding](https://www.openhab.org/addons/bindings/govee/).
- **DreamView streaming** (the `razer` command carrying `BB … B0` colour frames):
  - Taken from [OpenRGB's Govee support](https://gitlab.com/CalcProgrammer1/OpenRGB/-/merge_requests/2172) and the [SignalRGB Govee plugin](https://gitlab.com/signalrgb/Govee/-/merge_requests/11).
  - It's the same feature that [Govee's Razer Chroma integration](https://us.govee.com/pages/razer-govee) and [Govee Desktop](https://desktop.govee.com/user-manual/user-guide) use.
- **Bluetooth commands:**
  - 20-byte frames with an XOR checksum, and segment colour masks.
  - Sources: [govee_ble_lights](https://github.com/Beshelmek/govee_ble_lights), [govee_btled](https://github.com/chvolkmann/govee_btled), [GeneralZero's notes](https://notes.generalzero.org/Reverse%20Engineering/Signals/Bluetooth/Govee_lights.html) and the [Home Assistant community thread](https://community.home-assistant.io/t/govee-h617a-ble-led-strip-lights-reverse-engineering/901353).
- **Bluetooth encryption** on newer models (an AES-128-GCM handshake and session):
  - From [lasswellt/govee-homeassistant](https://github.com/lasswellt/govee-homeassistant) and [homebridge-govee](https://app.unpkg.com/@homebridge-plugins/homebridge-govee@11.24.0/files/lib/utils/ble-protocol.js).

Sparkie is not affiliated with or endorsed by Govee or Razer. Govee, DreamView and Razer Chroma are trademarks of their respective owners.
