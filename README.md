# Sparkie

Screen-synced lighting for Govee lights on Windows. Sparkie watches your monitor and makes each light show the colours from the part of the screen it sits next to, over **Wi-Fi** (Govee's LAN API and DreamView streaming) or **Bluetooth**.

> **Status: first version.** It builds, and its automated tests pass on Linux and on GitHub's Windows build machines: protocol test vectors, a simulated Wi-Fi light, a simulated Bluetooth light including the encrypted handshake, and off-screen tests of the whole UI. It has **not yet been run against real Govee lights, or on a Windows PC with a screen and Bluetooth**, so expect to adjust a setting or two per light. Please report what works with your models.

## What it does

- Captures a monitor about 30 times a second using DXGI Desktop Duplication. The image is shrunk on the graphics card first, so the cost stays low even at 4K. GDI capture is the fallback. HDR desktops are captured too, with colours that match the screen (see [Screen capture and colour accuracy](#screen-capture-and-colour-accuracy)).
- You place each light's segments around the screen: one edge, bars on both sides, a strip around the screen, or custom areas. Each segment takes the average colour of its area, mixed the way light mixes.
- Neighbouring segments can **act as one**: they show a single colour taken from all of their areas together (see [Combining segments](#combining-segments)).
- Colours reach each light in the fastest way it supports (see [How colours reach your lights](#how-colours-reach-your-lights)):
  - **Wi-Fi lights with LAN Control:** the DreamView ("Razer") streaming protocol, with every segment in every frame over UDP.
  - **Bluetooth-only lights, and Wi-Fi lights without LAN Control:** Bluetooth LE segment colour commands. Each message sets one colour on any number of segments, so Sparkie first sends a colour that suits most of the light, then corrects the segments that are furthest off. Newer lights that encrypt their Bluetooth traffic are detected and handled automatically.
- Lights are listed by model name (*Smart LED Bulb (E14F)*) instead of Bluetooth names like *ihoment_H6008_E14F*, or by the names you gave them in the Govee Home app (see [Light names](#light-names)).
- Keeps every light connected and in step (see [How Sparkie keeps lights in sync](#how-sparkie-keeps-lights-in-sync)).
- Colour calibration and smoothing: adaptive One-Euro smoothing (smooth on slow gradients, near-zero lag on fast motion, with brightness-normalized scene-cut snap), linear-light saturation and white balance, Govee-style **Relative brightness** (lifts dim and mid-tone colours while keeping pure black off), soft-knee black level, optional minimum brightness floor, and letterbox (black bar) detection. Each light has its own brightness, relative brightness, colour temperature (Kelvin), per-light gamma, R/G/B gains, and a 5-step **Guided Calibration** flow on the Lights page.
- A live dashboard: the captured screen with each light's zones on top and the light they cast glowing around it, which lights are connected, and quick brightness, relative brightness, saturation and smoothing controls. Select a light's card to open its settings.
- Built-in tests: solid colours, rainbow, and a **segment walk** to count segments and find where a strip starts.
- Tray icon, start with Windows, and start sync on launch.

## Will it work with my lights?

| Your light | How Sparkie talks to it | What you get |
|---|---|---|
| Wi-Fi light whose settings in the Govee Home app have **LAN Control** | Wi-Fi, DreamView streaming | Every segment, 30 updates per second by default (up to about 60) |
| Wi-Fi light without LAN Control | Bluetooth (Govee's Wi-Fi lights also have Bluetooth) | Every segment, but fewer updates per second (see below) |
| Bluetooth-only strip or lamp | Bluetooth | Same as above |
| DreamView hosts such as Flow Plus / Flow Pro bars | Add each light on its own, over Wi-Fi if it offers LAN Control, otherwise Bluetooth | Sparkie drives every light directly and doesn't use DreamView groups |
| Lights reachable only through the Govee cloud | Not supported | The cloud API allows a few requests a minute, far too slow for live sync |

Limits worth knowing:

- **Bluetooth is slow.** It carries a few dozen small messages per second per light, so on a strip with many segments, fast scenes lag slightly. On Windows 11, Sparkie requests a faster Bluetooth connection (`ThroughputOptimized`) for up to two lights, prioritizing multi-segment strips over single-colour bulbs, and switches all active Bluetooth lights to `Balanced` scheduling when three or more share the adapter so faster strips don't starve other lights.
- **One Bluetooth connection per light.** A Govee light talks to one device at a time. While syncing, close the Govee Home app on your phone, or turn off the phone's Bluetooth.
- **Windows can hold a limited number of Bluetooth LE connections at once**, typically around 7 to 10 depending on the adapter.
- **Protected video** (some streaming apps and browsers) shows as black in every screen capture. In a browser, turning off hardware acceleration often helps. The Sync page tells you when this is happening.
- **HDR:** ordinary content matches the screen. HDR highlights brighter than Windows' *SDR content brightness* all show at the lights' full brightness, keeping their hue. Rotated (portrait) displays are captured with GDI, which doesn't do the HDR conversion.
- **Segment counts and order vary by model** and aren't documented by Govee. Sparkie suggests values for known models (including strips like H6199 and H617C); use the segment walk test to confirm them.

## Getting started

1. Get `Sparkie.exe`. On GitHub, open **Actions → Build**, pick the latest successful run and download the *Sparkie-win-x64* artifact (a zip containing `Sparkie.exe`), or build it yourself (see below). It's a single file and needs no installation.
2. In the **Govee Home** app, for each Wi-Fi light: open the light, tap the settings gear and turn on **LAN Control** if it's there.
3. Run `Sparkie.exe`. The exe isn't signed, so Windows SmartScreen may warn about it: select *More info → Run anyway*. When Windows Firewall asks, **allow Sparkie on the type of network your PC is on**: usually *Private* at home, but check *Settings → Network & internet → (your connection)*, since Windows sometimes marks a home network *Public*. Lights send their replies to UDP port 4002 on this PC. If the firewall blocks them, colours still go out but Sparkie can't find lights or check on them.
4. **Lights → Find lights**, then **Add** each light. Each light is listed by its model's name and number (for example H6199), which the Govee Home app also shows; lights of the same model are told apart by the last four characters of their address. To see the names from the Govee Home app instead, see [Light names](#light-names). If a light is missing, use **Add manually** with its IP address or Bluetooth address.
5. Select a light, then **Test → Segment walk**. One segment lights at a time, and segment 1 shows red. Count the segments, set **Number of segments**, and note where segment 1 is.
6. **Layout:** pick the light, choose a **Quick setup** (e.g. *Left edge*, *Bars on both sides* or *Strip around the screen*), then adjust the runs until the numbers in the preview match where the segments really are. Select **Flip** if the order is backwards. To make segments share one colour, see [Combining segments](#combining-segments).
7. Select **Start sync**. The Sync page shows the captured screen, how many lights are connected, and quick brightness, relative brightness, saturation and smoothing controls.

Settings are saved to `%APPDATA%\Sparkie\config.json` and the log to `%APPDATA%\Sparkie\sparkie.log`.

### Combining segments

On the **Layout** page, segments can act as one: they show a single colour, taken from all of their areas together. Use it for a stretch that should glow evenly, or for a light whose segments are too small to show detail.

- To combine any segments, enter the first and last under **Combined segments** and select **Combine**. Combining over an existing group replaces it.
- To combine a whole run, turn on **Act as one** on that run. It stays combined when you change the run's segments.
- **Separate** gives the segments their own colours again.

The preview draws combined segments as one box, numbered like *4–6*. On Bluetooth lights, combining also speeds things up: segments that share a colour are updated by one message instead of several.

### Light names

Over Bluetooth, Govee lights only give a code such as *ihoment_H6008_E14F*: the model number and the end of the light's address. Sparkie shows the model's name instead, and adds the last four characters (*Smart LED Bulb (E14F)*) when several lights would otherwise look alike.

The names you gave your lights in the Govee Home app are only kept in Govee's cloud. Sparkie can read them once with a Govee API key:

1. In the **Govee Home** app, open **Profile**, then **Settings** (the gear), then **Apply for API Key**. Govee emails you the key.
2. In Sparkie, open **Lights**. Under the **Names from Govee Home** card, select **Get names** (or **Update**), paste the key and select **Read names**.

Lights still called by a Bluetooth name or their model's name take their Govee Home names, and lights you find later are added under them. Names you typed in Sparkie are kept. Sparkie saves the names but not the key, and never sends colours through the cloud. Govee's list is meant for lights that connect to Wi-Fi, so **lights that only have Bluetooth are often missing** and keep their model names: type a name for them under **Name** on the Lights page.

A name is matched to a light by its Wi-Fi device ID; by its Bluetooth address, which some models' device IDs contain; by the model and the last four characters of the address; or, when you have one light of a model and Govee lists one, by the model alone. A light that can't be matched keeps its model name.

## How colours reach your lights

Sparkie sends each light its colours directly, over your network or over Bluetooth. Nothing goes through Govee's cloud, and Govee's DreamView groups aren't used: each light of a group is added and driven on its own.

**Wi-Fi: DreamView streaming.** This is the protocol behind Govee's DreamView, Govee Desktop and Razer Chroma sync. Govee doesn't document it; the OpenRGB and SignalRGB projects worked it out (see [credits](#protocol-notes-and-credits)).

1. Sparkie switches streaming on with a `razer` command to UDP port 4003: `{"msg":{"cmd":"razer","data":{"pt":"uwABsQEK"}}}`. The `pt` value is base64 for the bytes `BB 00 01 B1 01 0A`.
2. Each frame is then one small UDP message with the same command. Its `pt` holds `BB`, a length, `B0`, a gradient flag, the number of colours, three bytes (red, green, blue) for each colour, and a checksum. The light spreads the colours over its segments, blending between them when *Blend smoothly between segments* is on.
3. One message carries every segment, up to 255 colours, so the whole light changes at once, 30 times a second by default (up to 60).
4. The light never confirms anything, so the switch-on is sent three times, and Sparkie checks every 5 seconds that streaming is still on (see [How Sparkie keeps lights in sync](#how-sparkie-keeps-lights-in-sync)).

A light that ignores streaming can use *Single colour: official LAN command*, Govee's documented `colorwc` command, which sets the whole light to one colour.

**Bluetooth: segment colour messages.** A Bluetooth LE message to a Govee light is 20 bytes. The segment command, `33 05 15 01 R G B … mask`, sets one colour on any set of segments: the mask has one bit per segment, up to 32. A light takes a few dozen messages a second (40 by default). On a strip whose segments all differ, a complete update therefore takes several messages, so Sparkie chooses each message to fix as much as it can:

- After a scene cut, the first message paints the whole light a colour close to most of it; the next ones correct the segments that are furthest off, longest-waiting first. In a simulation of a 15-segment strip, every segment was close to its new colour about 0.1 seconds after a cut (0.34 seconds with the previous version), with the details following.
- In the same simulation, during busy video, segments were on average 40% closer to the screen's colours than with the previous version.
- Segments that act as one share a message, so [combining segments](#combining-segments) makes a light keep up better.
- Single-colour bulbs need one message per change: `33 05 0D R G B` on most current models, `33 05 02 R G B` on older ones. If a bulb doesn't change colour, try the other *Single colour* mode.

**DreamView streaming over Bluetooth (experimental).** This Bluetooth mode sends the Wi-Fi streaming frames over Bluetooth instead. It isn't known which lights accept them. A 20-byte message has room for 4 colours, so Sparkie mixes neighbouring segments down to 4, or to more if Windows and the light agree on bigger messages. Use *Segments* unless you want to experiment.

**Smoothing and speed.** Adaptive smoothing (a vector-coupled One-Euro filter) softens slow gradients and flicker while keeping R/G/B phase-aligned and tracking fast motion with minimal lag. A change bigger than *Snap on scene change* (on the Settings page, normalized by effective brightness so it works at any brightness level) skips smoothing, so scene cuts show at once. You can switch back to fixed exponential smoothing in Settings if preferred. If a Bluetooth light still trails the screen, the limit is Bluetooth's message rate: combine segments, or use fewer segments.

## How Sparkie keeps lights in sync

These come from how other Govee and lighting projects solved the same problems (see [credits](#protocol-notes-and-credits)).

**Wi-Fi lights**

- Packets to a light are sent at least 15 ms apart. Govee firmware silently drops a packet that arrives right behind another, so a status check or a "start streaming" command sent next to a frame would cost one of them.
- The "start streaming" and "stop streaming" commands go out three times, 50 ms apart, because the light never confirms them.
- Every 5 seconds Sparkie asks the light whether it is still streaming and switches streaming back on if it isn't (for example after someone picks a scene in the Govee app). Lights that don't answer that question get streaming switched on again every 10 seconds instead.
- A light's status says when it isn't answering (*light hasn't replied* or *light stopped replying*). Sparkie keeps sending meanwhile, asks the light again every 2 seconds, and clears the message as soon as it answers.
- Sparkie remembers each Wi-Fi light's device ID. If a light stops answering, for example because the router gave it a new IP address, Sparkie searches the network for that ID, carries on at the new address and saves it. Lights added by IP address have their ID filled in automatically.
- Searches go out from UDP port 4002 as multicast, as broadcasts on every network adapter, and directly to any addresses under *Settings → Network*, because mesh Wi-Fi and access points often drop multicast and sending from port 4002 helps firmware and Windows Firewall route replies back. Multicast membership refreshes automatically when network interfaces change.
- Sparkie binds UDP port 4002 exclusively first so it can detect port contention immediately (for example if Govee Desktop, SignalRGB, or OpenRGB already holds port 4002) and warn you instead of silently missing replies.

**Bluetooth lights**

- Messages are spaced evenly after each write completes (adding backpressure breathing room when a write slows down, respecting Windows 11's negotiated connection interval, and throttling while another Bluetooth light is connecting), and each one carries the newest colours. Periodic `AA 01` keep-alive echoes measure over-the-air queue latency so Sparkie fences buffered lag and pauses briefly to drain stale packets from Windows' Bluetooth stack before sending the latest screen colours.
- Low-level GATT connections run one at a time via a serialized connection queue (no simultaneous connection stampede when driving many lights), while passive shared advertisement discovery and encryption handshakes run outside the queue so an offline or phone-held light doesn't stall other lights. Multi-segment strips are prioritized for Windows 11's faster connection slots when one or two Bluetooth lights are connected, switching all active links to `Balanced` parameters when three or more share the radio.
- Sparkie reads the light's GATT characteristics in a single Windows cached lookup, falling back to an uncached query only if the write characteristic is missing. A light counts as connected only once Windows reports the link is up and it is still up a moment later.

**On every light**

- When *Turn the light on when sync starts* (`TurnOnWhenSyncStarts`, on by default) is enabled, Sparkie turns the light on and lifts its hardware brightness to 100% on sync start — for both Wi-Fi LAN lights and Bluetooth lights (sending both `0..100` and `0..255` brightness commands over BLE so every model reaches full hardware range) — so lights dimmed earlier in Govee Home don't stay stuck dim.
- After a dropped connection the first retry comes half a second later; further retries back off to one every 15 seconds.
- Changing rates, segment counts or the gradient option while syncing takes effect straight away, without reconnecting. Start options apply the next time the light connects.

**When nothing changes**

- Colours that stop changing (a paused video, a still desktop) are sent a couple more times, then only the lights' own keep-alives go out. This saves Wi-Fi traffic and Bluetooth airtime. A light that reconnects during a still scene is given the current colours straight away. The light's card then says *Up to date: nothing new to send*.

**On Windows**

- While syncing, Sparkie asks Windows for 1 ms timers and opts out of Windows' power throttling for background apps. Otherwise Windows rounds waits up to about 16 ms, and Windows 11 does so on purpose for apps that are minimised or hidden behind other windows, which makes colour updates uneven. Both settings go back to normal when sync stops.

### Screen capture and colour accuracy

- **Averaging the way light mixes.** Screens store colours gamma-encoded, so averaging the stored numbers makes mixed areas too dark: half black and half white averages to 128, a dim grey, though the area gives off half as much light as white, which is 188. Sparkie averages in linear light, both on the graphics card (the downscale uses an sRGB texture) and in its own zone sums.
- **Zones keep their exact size.** Each zone counts the pixels it covers, including partly covered ones by the fraction covered. Narrow zones don't snap to whole pixels, so neighbouring segments stay even and colours move smoothly as things move on screen. A summed-area table built once per frame makes every zone cost the same few lookups, whatever its size.
- **Single-colour lights** mix all of their zones' light together, weighted by area.
- **Linear-light colour calibration and Relative brightness.** White balance (per-light Kelvin colour temperature and R/G/B gains) and saturation are applied in linear light before output gamma encoding (global × per-light gamma) so shifting warmth or boosting saturation preserves hue accuracy without dark-mudding. Optional **Relative brightness** (available in Sync Quick adjustments, Settings, and per-light on the Lights page) boosts dim and mid-tone screen colours so dark scenes still glow richly while keeping pure black off. Black level uses a smooth soft-knee ramp to avoid abrupt dark-scene popping, with an optional *Minimum brightness* ambient floor. On the **Lights** page, **Calibrate colours** walks through 5 reference steps (White Balance, Mid-Grey & Gamma, Dark Scene & Black Level, Primaries & Saturation, and Skin Tones) while driving the selected light live.
- **HDR and automatic capture recovery.** With HDR on, Windows composes the desktop in 16-bit floating point, where SDR content sits at the *SDR content brightness* level (*Settings → System → Display → HDR*). Older capture code asks for 8-bit pixels, so Windows clips everything brighter than 80 nits and the picture turns washed out. Sparkie asks for the 16-bit desktop, divides by the monitor's SDR white level (read from Windows every 2 seconds, so moving the slider applies while syncing), and scales brighter highlights down without changing their hue. The Sync page shows *HDR* and the SDR white level it is using. In *Automatic* mode, transient DXGI interruptions (UAC prompts, lock screen, fullscreen transitions, display mode switches, or sleep/resume) temporarily fall back to GDI and automatically upgrade back to DXGI HDR as soon as it becomes available again.
- **Capture keeps up without wasting time.** Desktop Duplication only delivers a new picture when the screen changes, the mouse pointer is ignored, and frames reuse their memory instead of allocating new buffers. The preview copy is made only while the Sync or Layout page is visible.

## Troubleshooting

| Problem | Things to try |
|---|---|
| A Wi-Fi light isn't found | Check LAN Control is on and the light is on the same network and subnet as the PC. Allow Sparkie in Windows Firewall for the network type your PC uses (see Getting started). Close **Govee Desktop** and **Razer Synapse/Chroma**, which can also use port 4002. Add the light's IP under *Settings → Network*. |
| A Wi-Fi light stops responding after the router restarts | Sparkie follows a light to a new IP address within about half a minute if it can find it on the network. If the light is on another subnet, add its new IP under *Settings → Network*. To avoid the problem entirely, reserve a fixed address for the light in the router's DHCP settings. |
| A Wi-Fi light shows *Sending (light hasn't replied)* or *Sending (light stopped replying)* | Sparkie is still sending, so the light may still change colour; Sparkie just can't hear it. If the message stays, allow Sparkie in Windows Firewall (the light's replies are blocked otherwise), check the light's IP address, and close **Govee Desktop** and **Razer Synapse/Chroma**. |
| A Wi-Fi light is found but doesn't change | Set *Wi-Fi mode* to *Single colour: official LAN command*, which every LAN light supports, or raise *Start delay (ms)* to 700. Check for a firmware update in the Govee app. Otherwise switch the light to Bluetooth. |
| A Bluetooth light won't connect | Close the Govee Home app on every phone, or turn off the phones' Bluetooth. Move the PC closer, or use a USB Bluetooth adapter on an extension cable. Try *Encryption* **On** or **Off** instead of Automatic. *Waiting for another Bluetooth light to finish connecting* is normal for a few seconds: lights connect one at a time. |
| A Bluetooth light stutters or drops | Lower *Bluetooth messages per second* (e.g. to 20) and *Maximum updates per second*. Too many Bluetooth lights on one adapter can also cause this. |
| Colours are wrong on one light | Check *Bluetooth mode*: single-colour lights use either *Single colour, newer bulbs and strips (command 0D)* or *Single colour, older lights (command 02)*, so try the other one. Use the colour balance sliders to match lights. |
| A Bluetooth light trails the screen | Smoothing isn't the cause: scene cuts skip it (see [Smoothing and speed](#how-colours-reach-your-lights)). Bluetooth carries a few dozen messages a second, so [combine segments](#combining-segments) that don't need their own colour, and keep *Bluetooth messages per second* at 40 unless the light stutters. |
| Lights are listed as *ihoment_…* or *Govee_…* | Those are Bluetooth names. Sparkie lists lights by model name; to use the names from the Govee Home app, see [Light names](#light-names). Lights that only have Bluetooth are often missing from Govee's list: type a name under **Name**. |
| Everything is black while watching video | That's protected video (see Limits). Test with the *Test pattern: coloured edges* capture method to check the rest of the setup. |
| Colours look washed out or too dark with HDR on | Check that the Sync page lists *HDR* under the preview. If it lists *GDI* instead, set *Settings → Capture method* to *Desktop Duplication* (rotated displays always use GDI). Lights follow Windows' *SDR content brightness* slider, as SDR content on the screen does. |
| A light's card says *Up to date: nothing new to send* | That's normal while the picture isn't changing: Sparkie only sends colours when they change, plus a keep-alive. |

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
  - Colour pipeline (linear-light zone sampling, HDR conversion), layout model and combined segments, Bluetooth update scheduler, sync engine and settings.
  - Reading light names from Govee's developer API, and matching them to lights.
- `src/Sparkie.Platform.Windows` has the DXGI Desktop Duplication and GDI capture (including the HDR path and Windows' SDR white level), and WinRT Bluetooth LE.
- `src/Sparkie.App` is the Avalonia desktop UI.
- `tests/Sparkie.Core.Tests` holds protocol vectors, colour, sampling, HDR and layout tests, and end-to-end tests:
  - against a simulated UDP light: packet spacing, the repeated streaming commands, and following a light to a new address;
  - against a simulated Bluetooth light: even message spacing, one-at-a-time connections, reconnects and encryption;
  - of settings that change during a sync without reconnecting, and of still screens not being re-sent.
- `tests/Sparkie.App.Tests` holds headless UI tests that render every page with Skia and drive sync, discovery, light names, tests, guided colour calibration, layout tools and combined segments. Set `SPARKIE_SCREENSHOTS=<folder>` to keep the screenshots.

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
- **Single-colour Bluetooth commands:** `33 05 0D` for most current bulbs and strips, `33 05 02` for older ones, as in [LightSync](https://github.com/thecristopher/lightsync/blob/main/crates/lightsync-core/src/govee.rs).
- **Light names:** Govee's [developer API](https://developer.govee.com) device list (`/router/api/v1/user/devices`, falling back to the original `/v1/devices`). That device IDs often contain the Bluetooth address comes from the [govee2mqtt FAQ](https://github.com/wez/govee2mqtt/blob/main/docs/FAQ.md).
- **Bluetooth encryption** on newer models (an AES-128-GCM handshake and session):
  - From [lasswellt/govee-homeassistant](https://github.com/lasswellt/govee-homeassistant) and [homebridge-govee](https://app.unpkg.com/@homebridge-plugins/homebridge-govee@11.24.0/files/lib/utils/ble-protocol.js).
- **Connection handling** (see [How Sparkie keeps lights in sync](#how-sparkie-keeps-lights-in-sync)):
  - Windows timer fix: [OpenRGB merge request 2802](https://gitlab.com/CalcProgrammer1/OpenRGB/-/merge_requests/2802) and Microsoft's [timeBeginPeriod](https://learn.microsoft.com/en-us/windows/win32/api/timeapi/nf-timeapi-timebeginperiod) notes.
  - Wi-Fi packet spacing and re-arming: the [DMXCore Govee plugin](https://www.nuget.org/packages/DMXCore.Plugin.Govee), [LumiSync](https://pypi.org/project/lumisync/) and OpenRGB's Govee controller.
  - Finding moved lights by device ID, and broadcast discovery: [govee2mqtt](https://github.com/wez/govee2mqtt) and [govee-local-api](https://pypi.org/project/govee-local-api/).
  - Bluetooth connection sequence, retries and timeouts: [bleak](https://bleak.readthedocs.io/en/latest/backends/windows.html), [bleak-retry-connector](https://pypi.org/project/bleak-retry-connector/) and homebridge-govee.

Sparkie is not affiliated with or endorsed by Govee or Razer. Govee, DreamView and Razer Chroma are trademarks of their respective owners.
