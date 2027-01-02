# Sparkie

Screen-synced lighting for Govee lights on Windows. Sparkie watches your monitor and makes each light show the colours from the part of the screen it sits next to, over **Wi-Fi** (Govee's LAN API and DreamView streaming) or **Bluetooth**.

> **Status: first version.** It builds, and its automated tests pass on Linux and on GitHub's Windows build machines: protocol test vectors, a simulated Wi-Fi light, a simulated Bluetooth light including the encrypted handshake, and off-screen tests of the whole UI. It has **not yet been run against real Govee lights, or on a Windows PC with a screen and Bluetooth**, so expect to adjust a setting or two per light. Please report what works with your models.

## What it does

- Captures a monitor about 30 times a second using DXGI Desktop Duplication. The image is shrunk on the graphics card first, so the cost stays low even at 4K. Rotated monitors use Windows Graphics Capture, and GDI capture is the last fallback. Instead of a whole display, Sparkie can follow **one window** (*Settings → Screen capture → Window*), for example a video on an ultrawide monitor; the chosen window's title is saved with your settings. HDR desktops are captured too, with colours that match the screen (see [Screen capture and colour accuracy](#screen-capture-and-colour-accuracy)).
- You place each light's segments around the screen: one edge, bars on both sides, a strip around the screen, or custom areas. Each segment takes the average colour of its area, mixed the way light mixes.
- Neighbouring segments can **act as one**: they show a single colour taken from all of their areas together (see [Combining segments](#combining-segments)).
- Colours reach each light in the fastest way it supports (see [How colours reach your lights](#how-colours-reach-your-lights)):
  - **Wi-Fi lights with LAN Control:** the DreamView ("Razer") streaming protocol, with every segment in every frame over UDP.
  - **Bluetooth-only lights, and Wi-Fi lights without LAN Control:** Bluetooth LE segment colour commands. Each message sets one colour on any number of segments, so Sparkie first sends a colour that suits most of the light, then corrects the segments that are furthest off. Newer lights that encrypt their Bluetooth traffic are detected and handled automatically.
- Lights are listed by model name (*Smart LED Bulb (E14F)*) instead of Bluetooth names like *ihoment_H6008_E14F*, or by the names you gave them in the Govee Home app (see [Light names](#light-names)).
- Keeps every light connected and in step (see [How Sparkie keeps lights in sync](#how-sparkie-keeps-lights-in-sync)).
- Colour calibration and smoothing: adaptive One-Euro smoothing (smooth on slow gradients, near-zero lag on fast motion, with brightness-normalized scene-cut snap), linear-light saturation and white balance, Govee-style **Relative brightness** (lifts dim and mid-tone colours while keeping pure black off), soft-knee black level, optional minimum brightness floor, and letterbox (black bar) detection. Each light has its own brightness, relative brightness, colour temperature (Kelvin), per-light gamma, R/G/B gains, and a 5-step **Guided Calibration** flow on the Lights page.
- **Live sync** page in plain language: a big **Sync on / Sync off** power button, a status line such as *4 lights following your screen* (or *Off — your lights are back to normal*), a compact **Capture source** bar to switch between Display and Window in place, unified capture state notices (paused/minimised windows, inline **Retry capture** on errors, and DRM blackout notices), and a live preview of the screen with the light glowing around it. Technical facts (capture method, screen fps, light updates per second, colour work time, black-bar state) stay hidden until you select **Details**.
- **Ambient lighting:** the Ambient page shows a solid colour, a white from 2000 K to 9000 K, a **multi-stop static gradient** (2–8 editable colour stops with presets, flow direction, and spatial or per-device mode), an animated scene, or **Hardware telemetry** (live CPU/GPU temperature or CPU/GPU/RAM load shown as a whole-light colour or a segment level gauge, with custom colour ramps, low/high thresholds, and critical-threshold pulse; sensors are only read while something shows them, and **Try again** reopens one that has stopped) on all lights, one room or one light. The scene stage previews the motion on your own lights, dimming non-targeted lights while showing their actual state, and supports keyboard rotation (`Left`/`Right` ±5°, `Shift+Arrow` ±15°, `Home` = 0°). A Wi-Fi light set to *Single colour: official LAN command* shows whites with its real white LEDs. Lights that follow the shared scene stay in step with each other, including ones added or reconnected later.
- **Device scenes:** the Ambient page can also start the scenes built into your Govee Wi-Fi lights and the DIY effects you saved in Govee Home. They run on the light itself and keep going when Sparkie is closed (see [Device scenes](#device-scenes)).
- **Screen and ambient together:** some lights can follow the screen while others stay on an ambient colour, gradient, scene or hardware metric. The power button then reads **Mixed on** and turns everything off; **Sync all** (Live sync page) and **Ambient all** (Ambient page) move every light to one mode, asking first when that would clear a light's own setting, with a non-blocking inline **Undo** bar after clearing overrides. Routine edits on the Ambient page keep existing per-light overrides intact.
- **Rooms:** each room has one switch, one brightness slider, and a **Power off** action for all its lights. The switch looks different when only some of them are on. With a search on the Lights page (`Ctrl+F`), both only affect the lights you can see.
- **Unified hardware power-off:** separate from stopping sync (which returns lights to their previous state), you can explicitly send a hardware power-off command to one light, one room (on Lights), or all lights via the **navigation rail** power-off button or **Power off all lights** in the tray flyout—with inline progress and a retryable error banner if any light fails to respond. While a power-off button is unavailable, its tooltip says why.
- **Part or All:** in *Part* mode each segment follows the screen area beside it; in *All* mode every segment of every light shows the screen's average colour (see [Part and All](#part-and-all)).
- **Sync settings** right on the Live sync page: built-in **Movie / Game / Relax / Accurate** profiles (with a subtle **Custom** indicator when tweaked away from a profile), **Reaction speed** (*Smooth* to *Instant*) with **Smooth blend** for Govee-style fades, **Brightness**, **Relative brightness** and **Saturation** (double-click a colour or calibration slider, or press Delete on it, to reset it to its default), with **More colour settings →** leading to Settings.
- **Light cards:** select a light's card on the Live sync page to use or skip it while syncing; its gear button opens the light on the Lights page. A card only shows a note when something is wrong (such as *Reconnecting…*), or its model, connection and updates per second when **Details** is on.
- Built-in tests: solid colours, rainbow, **Identify** (blinks the light white for a few seconds), and a **segment walk** to count segments and find where a strip starts.
- **Tray icon:** left-click it for quick controls (Sync on/off, Part/All, Brightness, a switch per light, Solid colour / **Gradient** / Scenes with non-blocking override undo, the name of a device scene that is playing, brightness per room, **Power off all lights**, **Restart & update** when an update is ready, **Open Sparkie** and **Quit**); right-click it for the menu. Its tooltip reflects whether screen sync, ambient, or mixed lighting is running, and says when screen capture is paused or has a problem.
- Start with Windows, and start sync on launch.
- **Updates itself:** a new version downloads in the background and installs in place in a few seconds, then Sparkie opens again where you left off (see [Updates](#updates)).

## Will it work with my lights?

| Your light | How Sparkie talks to it | What you get |
|---|---|---|
| Wi-Fi light whose settings in the Govee Home app have **LAN Control** | Wi-Fi, DreamView streaming | Every segment, 30 updates per second by default (up to about 60) |
| Wi-Fi light without LAN Control | Bluetooth (Govee's Wi-Fi lights also have Bluetooth) | Every segment, but fewer updates per second (see below) |
| Bluetooth-only strip or lamp | Bluetooth | Same as above |
| DreamView hosts such as Flow Plus / Flow Pro bars | Add each light on its own, over Wi-Fi if it offers LAN Control, otherwise Bluetooth | Sparkie drives every light directly and doesn't use DreamView groups |
| Lights reachable only through the Govee cloud | Not supported | The cloud API allows a few requests a minute, far too slow for live sync. Sparkie only uses it for light names and to start [device scenes](#device-scenes) |

Limits worth knowing:

- **Bluetooth is slow.** It carries a few dozen small messages per second per light, so on a strip with many segments, a fast scene takes a few messages to show completely. How many get through depends on the adapter, the distance and how many lights share it; Sparkie measures it for each light while it runs and adapts (see [How Sparkie keeps lights in sync](#how-sparkie-keeps-lights-in-sync)).
- **One Bluetooth connection per light.** A Govee light talks to one device at a time. While syncing, close the Govee Home app on your phone, or turn off the phone's Bluetooth.
- **Windows can hold a limited number of Bluetooth LE connections at once**, typically around 7 to 10 depending on the adapter.
- **Protected video** (some streaming apps and browsers) shows as black in every screen capture. In a browser, turning off hardware acceleration often helps. The Live sync page tells you when this is happening.
- **Windows that run as administrator** (or are otherwise protected) can't be captured on their own by a normal app. Sparkie says so instead of waiting for the window: run Sparkie as administrator too, or choose another capture target.
- **HDR:** ordinary content matches the screen. HDR highlights brighter than Windows' *SDR content brightness* all show at the lights' full brightness, keeping their hue. Rotated (portrait) displays are captured with GDI, which doesn't do the HDR conversion.
- **Some lights don't accept Bluetooth control from a PC.** A Table Lamp 2 (H6022) tested here connects but ignores every command, even keep-alives, and drops the link after about 9 seconds. Sparkie now says so on the light's status instead of retrying silently; use such a light over Wi-Fi (LAN Control) instead.
- **Another app on UDP port 4002** (Govee Desktop, SignalRGB, OpenRGB) catches Wi-Fi lights' replies. Sparkie warns about it and keeps trying for the port, so once that app closes, replies reach Sparkie without a restart.
- **Segment counts and order vary by model** and aren't documented by Govee. Sparkie suggests values for known models (including strips like H6199 and H617C); **Find out for me** on the Lights page confirms or finds the count in a few yes/no questions, and the segment walk shows the order.

## Getting started

1. Get `Sparkie.exe` from the latest release on GitHub (**Releases**), or build it yourself (see below). It's a single file and needs no installation. Keep it in a folder of your own (Documents, for example) and it [updates itself](#updates) without asking; in *Program Files*, Windows asks for permission at each update. The latest development build is under **Actions → Build** (the *Sparkie-win-x64* artifact).
2. In the **Govee Home** app, for each Wi-Fi light: open the light, tap the settings gear and turn on **LAN Control** if it's there.
3. Run `Sparkie.exe`. The exe isn't signed, so Windows SmartScreen may warn about it: select *More info → Run anyway*. When Windows Firewall asks, **allow Sparkie on the type of network your PC is on**: usually *Private* at home, but check *Settings → Network & internet → (your connection)*, since Windows sometimes marks a home network *Public*. Lights send their replies to UDP port 4002 on this PC. If the firewall blocks them, colours still go out but Sparkie can't find lights or check on them.
4. **Lights → Find lights**. While Sparkie is *Looking for nearby lights…* the button reads **Stop searching**; select **Add** next to each light you want (it changes to *Added ✓*). Each light is listed by its model's name and number (for example H6199), which the Govee Home app also shows; lights of the same model are told apart by the last four characters of their address. To see the names from the Govee Home app instead, see [Light names](#light-names). If a light is missing, use **Add by address** with its IP address or Bluetooth address.
5. Select a light in the list (press `Ctrl+F` on the Lights page to jump straight to the filter box). **Identify** blinks it white for a few seconds so you can tell which one it is. Chips under its name show its status, its updates per second while syncing, how Sparkie sends it colours and, for a Bluetooth light seen by **Find lights**, its last measured signal (Sparkie can't measure the signal over a connection). Its settings are on three tabs (a light added with **Add by address** opens on **Connection**, where its address goes):
   - **Overview:** **Test this light** (Red, Green, Blue, White, Rainbow and **Segment walk**), the light's **Segments** (number of segments, **Map to screen**, which opens the light on Layout's **Screen areas** step, or on **Shape** if it isn't placed yet, and **Identify & calibrate**) and **About this light** (name and model number). Run **Segment walk**: one segment lights at a time, and segment 1 shows red. Count the segments, set **Number of segments**, and note where segment 1 is. Not sure of the count? **Not sure how many? Find out for me** works it out. A Bluetooth light is first asked how many segments it has (it reports them back; verified on H6199 and H6054), and two yes/no questions confirm the answer. Otherwise it asks yes/no questions: it lights one segment white (segment 1 glows dim red as a reference) and asks whether you see it. It checks the model's known count first, which usually settles it in two questions; otherwise it halves the range with each answer (about five questions over Bluetooth, eight over Wi-Fi). **Back** takes back a misclick. At the end segment 1 is red and the last segment green so you can check the ends, and **Use *N* segments** sets the count (a single run covering every segment grows or shrinks with it). Counting pauses sync. A Wi-Fi DreamView light may spread whatever it is sent across itself; if every segment up to the limit lights, Sparkie says so instead of guessing.
   - **Connection:** **Connect with** Wi-Fi or Bluetooth, **Address**, the Wi-Fi mode (*DreamView streaming* or *Single colour*, with every option under **More Wi-Fi options**) or the Bluetooth mode (with encryption and messages per second under **More Bluetooth options**), **Max updates per second**, **Turn the light on when sync starts**, **Sync delay** (0–500 ms, normally off: makes a fast light wait, so it changes together with slower ones), and **Remove this light** (with inline confirmation and undo).
   - **Colour:** guided colour calibration (**Start calibration**), warmth, brightness, relative brightness, gamma and red/green/blue gain sliders, and **Reset to defaults**. Only **Done** keeps what you changed during a guided calibration; leaving it any other way puts the old values back.
6. **Layout:** pick the light from the chips at the top, then follow the three steps. The stage on the left draws every light around the screen (the chosen one bright, the others dimmed) with segment 1 outlined and marked *1*.
   1. **Shape:** choose *Strip around screen* (set the Left/Top/Right/Bottom segment counts, the corner where segment 1 starts and the direction, and a **Bottom stand gap** for segments hidden behind the stand), *Bars on both sides*, *One edge* (pick which edge) or *Whole screen*, then **Apply & check orientation →**.
   2. **Orientation:** select **Play walk**. Your light lights one segment at a time, segment 1 in red, and the stage should light the same way. If it doesn't, use **Rotate 90°**, **Flip L↔R**, **Flip T↕B** or **Reverse order** and **Replay walk** (the walk stops when you leave the step or the page, or hide the window); if it still doesn't match, **Doesn't match? Identify each segment** lets you click where each segment really is. Then select **Yes, it matches →**.

      **Segments in odd places? Arrange them yourself** is for lights no shape matches, such as gaming light bars with segments on the front, the back and underneath. The stage becomes a large grid with a tile per segment, starting from the model's shape with room around it; the tools are in the panel on the right. Click a tile and that segment lights up white on your light while the rest of the light goes dark, so you can see where it is; then drag it to where it really sits. Dragged tiles snap onto whole grid cells (turn **Snap to grid** off to place them freely, and use **−**/**+** for bigger or smaller cells), and a tile dropped on another swaps places with it. Ctrl+click, a box, a double-click (the tile's whole part) or segment numbers typed in the box (*1-6, 9*, then **Select** or Enter) pick several, and they move together; arrow keys nudge the picked tiles a cell (Shift+arrow a quarter of one), Ctrl+A picks all and Esc none. **‹** and **›** beside the box pick as many segments again just before or just after the picked ones, so a long light can be worked through a block at a time.

      Lights with many segments (a long strip can have a hundred or more) stay readable: tiles too small for their own number get one every few segments and at the ends of each part, the tile under the pointer always shows its number, and a faint line runs through each part in number order. Ctrl+wheel (or Ctrl with + / − / 0, or **−** and **+** under the grid) zooms in about the pointer, up to 800%; zoomed in, the wheel scrolls (Shift+wheel sideways) and the middle button drags the view. **Picked** zooms in on the picked tiles and **Whole light** shows all of it again.

      - **Place by lighting…** is the quickest start for a light nothing is known about: each segment lights up in turn (the picked ones, or all from the picked one on) and you click where you see it. After two, a dashed square guesses the next one along the same line and Enter puts it there; **Skip** (S), **Back** (Backspace) and **Stop placing** (Esc) do what they say, and the whole run is one Undo step.
      - **Draw where they run…** lays out a long run in one go, however many segments it has: the first picked segment (segment 1, with none picked) lights up, so click where it is; then the last one lights up: click each corner where the light turns on the way to it and double-click where it is (or press Enter, or **Lay them along the line**). The segments are spread evenly along the line in number order, one cell thick, and dashed tiles show where they will go while you draw. Backspace (**Take back a corner**) removes the last corner, Esc (**Cancel**) stops without changing anything, and the line is one Undo step.
      - **Row →**, **Row ←**, **Column ↓** and **Column ↑** put the picked segments in number order, one cell each, running that way: a bar's front in one click.
      - **Mirror ↔**/**Mirror ↕** flip the picked tiles within the space they take (their numbers then run the other way), **Turn 90°** turns them a quarter turn, and **Line up in a row**/**in a column** space them evenly where they are.
      - **Repeat for next segments** lays out the segments after the picked ones the same way, beside them, and picks them, so pressing it again does the next ones: set up one bar of a pair and repeat it for the other.
      - **Tidy onto the grid** gives each picked tile (or every tile, with none picked) a cell of its own, nearest where it is. When the tiles sit closer together than the cells (a long strip drawn small), the grid gets finer first, so they stay in line.
      - **Merge** makes the picked segments act as one (merged segments carry a dot of the same colour), and naming them (**Name part**, e.g. *Back of left bar*) adds a button to pick them in one click. **Parts of** *10* **Make parts** splits the picked segments (or all of them) into parts of that many in number order, named by their numbers (*1–10*, *11–20*, …), each with its own button.

      The wiring stays as it was: moving tiles never changes which segment is which. **Back to the model's shape** drops the arrangement.
   3. **Screen areas:** select segments (click them on the light's drawing or on the screen, type their numbers in the box and use **‹** and **›** for the block before or after, or use **All**, **Clear**, **Invert**, the part buttons and **Unplaced**, which picks the segments that have no screen area yet and are drawn dashed), pick an area from the grid (corners, edges, centre or **Full screen**), choose **Spread along area** (the segments split it in the order they sit on the light; segments level with each other, such as a bar's front and back at the same height, share a slice) or **Same area** (all follow the whole area), set **Depth** (how far edge areas reach into the screen) and select **Save layout**. On the light's drawing a click on a merged segment picks its whole group (Ctrl+click picks just that one); merged groups are listed under the buttons with **Pick** and **Separate**. With **Light the selection on my light** on (the default), the selected segments glow white on the real light and the rest of it goes dark, so you can see what you are placing; while syncing this goes through sync, so the other lights keep following the screen.

      On the screen itself: drag to draw a custom area for the selection; click a segment's area (Ctrl+click adds or removes, Shift+click selects a range) to select it; drag the round grip in the middle of the selection to move its areas, or a corner square to resize them; double-click a segment to open its **Exact position**; and click another light's blocks around the screen to switch to that light. **Merge** and **Split** combine or separate the selected segments, and **Reset area** puts them back on their run's area. **Turn off selected** keeps segments dark in screen sync and ambient lighting alike (**Turn on selected** brings them back).

      **Room placement**, above the stage, shows all your lights together around the monitor. Drag a light to where it stands, a corner to scale it and the round handle to rotate it (Shift snaps to 15°), or type **Scale** and **Rotation**; **+**/**−** and **[**/**]** do the same from the keyboard. **Flip H** and **Flip V** mirror it. Ambient scenes move across these positions straight away. The screen areas only change when you ask: **Sync this light** or **Sync all lights** works them out from the positions, and **Live-link zones** does it after every move. Outside room placement, placed lights are drawn behind the monitor so they never cover the screen areas.

   Every change to a light's layout (shape, orientation, arrangement, merged segments and screen areas) can be undone: **Undo** and **Redo**, or Ctrl+Z and Ctrl+Y (Ctrl+Shift+Z) anywhere on the Layout page outside a text box. A slider dragged through many values, or a run of arrow-key nudges, is one step. Changing a light's number of segments starts its history afresh.

   **Advanced** under the steps keeps the run editor, **Combined segments** (see [Combining segments](#combining-segments)), exact custom-area sliders, **Clear custom regions** and **Reset calibration**.
7. Go to **Sync** and select the power button so it reads **Sync on** (it reads **Sync off** while sync is off). The Live sync page shows how many lights are following your screen, a live preview, and the sync settings.

Settings are saved to `%APPDATA%\Sparkie\config.json` and the log to `%APPDATA%\Sparkie\sparkie.log`. For portable use, place an empty `sparkie.portable` file beside `Sparkie.exe` or pass `--config-dir <path>` on launch. Under **Settings → About**, you can **Export** your configuration JSON and **Import** a saved file with an inline preview and confirmation step—Sparkie backs up your existing settings to `config.json.bak` before replacing them and offers **Restore previous settings**, which shows the same preview and asks first. The settings it replaces become the new backup, so a restore can itself be undone.

### Part and All

The **Sync settings** card on the Live sync page (and the tray flyout) has two modes:

- **Part:** each segment follows the screen area beside it, as set on the Layout page.
- **All:** every segment of every enabled light shows the screen's average colour (leaving out black bars when *Ignore black bars* is on in Settings), including segments that *Part* leaves dark because no screen area is assigned to them.

Colour settings (brightness, saturation, warmth and so on) apply the same way in both modes.

### Combining segments

On the **Layout** page, under **Advanced**, segments can act as one: they show a single colour, taken from all of their areas together. Use it for a stretch that should glow evenly, or for a light whose segments are too small to show detail.

- To combine any segments, even ones that aren't next to each other (say the front and back of a bar), select them and select **Merge** on step 3 or while arranging. **Split** separates them again. Merged segments carry a dot of the same colour on the light's drawing, joined by a dashed line.
- Under **Advanced**, enter the first and last segment under **Combined segments** and select **Combine**. Combining over an existing group replaces it.
- To combine a whole run, turn on **Act as one** on that run. It stays combined when you change the run's segments.
- **Separate** gives the segments their own colours again.

The Layout preview draws combined consecutive segments as one box, numbered like *4–6* (merged segments elsewhere keep their own boxes, in one colour). On Bluetooth lights, combining also speeds things up: segments that share a colour are updated by one message instead of several.

### Light names

Over Bluetooth, Govee lights only give a code such as *ihoment_H6008_E14F*: the model number and the end of the light's address. Sparkie shows the model's name instead, and adds the last four characters (*Smart LED Bulb (E14F)*) when several lights would otherwise look alike.

The names you gave your lights in the Govee Home app are only kept in Govee's cloud. Sparkie can read them with a Govee API key:

1. In the **Govee Home** app, open **Profile**, then **Settings** (the gear), then **Apply for API Key**. Govee emails you the key.
2. In Sparkie, open **Lights**. Select **Govee names**, paste the key and select **Read names**. Select **Save & test key** instead to keep the key for [device scenes](#device-scenes) too.

Lights still called by a Bluetooth name or their model's name take their Govee Home names, and lights you find later are added under them. Names you typed in Sparkie are kept. **Read names** uses the key once and doesn't save it. Sparkie never sends colours through the cloud. Govee's list is meant for lights that connect to Wi-Fi, so **lights that only have Bluetooth are often missing** and keep their model names: type a name for them under **Name** on the Lights page (**Overview** tab, **About this light**).

A name is matched to a light by its Wi-Fi device ID; by its Bluetooth address, which some models' device IDs contain; by the model and the last four characters of the address; or, when you have one light of a model and Govee lists one, by the model alone. A light that can't be matched keeps its model name.

### Device scenes

Under **Ambient → Device scenes** you can start the scenes that Govee built into your lights and the DIY effects you saved in the Govee Home app.

- It needs a **Govee API key** (see [Light names](#light-names) for how to get one). Paste it on the page and save it. Sparkie encrypts the key for your Windows account and keeps it in its own file, never in `config.json`, so exported settings don't contain it. You can clear it at any time.
- It works for lights connected **over Wi-Fi**. Lights on Bluetooth keep what they were showing, and the page names them.
- With several lights selected, the list shows the scenes that all of them have. Select **Refresh** after adding a DIY effect in Govee Home.
- The scene is started once through Govee's cloud and then runs on the light. Sparkie stops sending that light colours, so its brightness and effects settings in Sparkie don't apply until you pick another mode. Starting sync, **Undo** and turning a light back on start its scene again.

### Updates

Sparkie looks for a new version on GitHub Releases when it opens and twice a day while it runs. A new version downloads in the background and is checked (it must be a Windows program, and match the release's SHA-256 checksum). Nothing is shown until it's ready; then a banner says *Sparkie x.y.z is ready to install*:

- **Restart & update** closes Sparkie, puts the new version in place of the old `Sparkie.exe` and opens it again as it was: syncing if it was syncing, in the tray if it was hidden there. It takes a few seconds, and a note then says *Sparkie is updated to x.y.z*. The tray flyout and the tray menu offer it too.
- **Later** hides the banner. The update installs as you quit Sparkie, and the next start is the new version.
- **What's new** opens the release notes. Installing never needs the web page.

*Settings → About* has **Check for updates** (it downloads a new version straight away) and **Check for updates automatically**, which turns the checks off.

The downloaded `Sparkie.exe` installs itself: the closing Sparkie starts it, it waits for Sparkie to exit, copies itself next to the old exe and renames the copy over it in one step, so there's always a whole `Sparkie.exe`. If the new version closes with an error as it starts, the previous one is put back and opened. When Sparkie's folder needs permission to change (such as *Program Files*), Windows asks when you choose **Restart & update**; an update never asks as Sparkie quits, it waits for **Restart & update**. If Windows says no, the old version opens again and says so. Downloads wait in `%LOCALAPPDATA%\Sparkie\Updates` until they're installed. A copy that can't replace itself (`dotnet run`, or a build folder with `Sparkie.dll` beside the exe) only shows the release page.

Sparkie 0.1 installs its first update the old way: it needs a folder it can change, and otherwise opens the release page.

## How colours reach your lights

Sparkie sends each light its colours directly, over your network or over Bluetooth. No colours go through Govee's cloud (only [device scenes](#device-scenes) are started there), and Govee's DreamView groups aren't used: each light of a group is added and driven on its own.

**Wi-Fi: DreamView streaming.** This is the protocol behind Govee's DreamView, Govee Desktop and Razer Chroma sync. Govee doesn't document it; the OpenRGB and SignalRGB projects worked it out (see [credits](#protocol-notes-and-credits)).

1. Sparkie switches streaming on with a `razer` command to UDP port 4003: `{"msg":{"cmd":"razer","data":{"pt":"uwABsQEK"}}}`. The `pt` value is base64 for the bytes `BB 00 01 B1 01 0A`.
2. Each frame is then one small UDP message with the same command. Its `pt` holds `BB`, a length, `B0`, a gradient flag, the number of colours, three bytes (red, green, blue) for each colour, and a checksum. The light spreads the colours over its segments, blending between them when *Blend smoothly between segments* is on.
3. One message carries every segment, up to 255 colours, so the whole light changes at once, 30 times a second by default (up to 60).
4. The light never confirms anything, so the switch-on is sent three times, and Sparkie checks every 5 seconds that streaming is still on (see [How Sparkie keeps lights in sync](#how-sparkie-keeps-lights-in-sync)).

A light that ignores streaming can use *Single colour: official LAN command*, Govee's documented `colorwc` command, which sets the whole light to one colour.

**Bluetooth: segment colour messages.** A Bluetooth LE message to a Govee light is 20 bytes. The segment command, `33 05 15 01 R G B … mask`, sets one colour on any set of segments: the mask has one bit per segment, up to 32. A light takes a few dozen messages a second (at most 40 by default, fewer if its connection carries less). On a strip whose segments all differ, a complete update therefore takes several messages, so Sparkie chooses each message to fix as much as it can:

- After a scene cut, the first message paints the whole light a colour close to most of it; the next ones correct the segments that are furthest off, longest-waiting first. In a simulation of a 15-segment strip, every segment was close to its new colour about 0.1 seconds after a cut (0.34 seconds with the previous version), with the details following.
- In the same simulation, during busy video, segments were on average 40% closer to the screen's colours than with the previous version.
- Segments that act as one share a message, so [combining segments](#combining-segments) makes a light keep up better.
- Single-colour bulbs need one message per change: `33 05 0D R G B` on most current models, `33 05 02 R G B` on older ones. If a bulb doesn't change colour, try the other *Single colour* mode.

**DreamView streaming over Bluetooth (experimental).** This Bluetooth mode sends the Wi-Fi streaming frames over Bluetooth instead. It isn't known which lights accept them. A 20-byte message has room for 4 colours, so Sparkie mixes neighbouring segments down to 4, or to more if Windows and the light agree on bigger messages. Use *Segments* unless you want to experiment.

**Smoothing and speed.** **Reaction speed** on the Live sync page sets how quickly the lights follow the screen, from *Smooth* to *Instant*; its value reads *Calm*, *Balanced*, *Fast* or *Instant*. It sets the smoothing time (0 to 500 ms; the further towards *Instant*, the shorter), which Settings shows in milliseconds as **Smoothing**. Adaptive smoothing (a vector-coupled One-Euro filter) softens slow gradients and flicker while keeping R/G/B phase-aligned and tracking fast motion with minimal lag. A change bigger than *Snap on scene change* (on the Settings page, normalized by effective brightness so it works at any brightness level) skips smoothing, so scene cuts show at once. Adaptive smoothing, *Snap on scene change*, **Smoothing** and black-bar detection stay on the Settings page; you can switch back to fixed exponential smoothing there if preferred. If a Bluetooth light still trails the screen, the limit is Bluetooth's message rate: combine segments, or use fewer segments.

**Smooth blend (like Govee).** Turn on **Smooth blend** under Reaction speed (or on Settings) for softer, Govee-style transitions: every change, scene cuts included, fades into the next colour over the smoothing time, starting gently and settling without overshoot (a critically damped filter instead of an exponential one, which moves fastest the instant a change starts). Colours blend in OKLab, a perceptual colour space, so a fade between two vivid colours keeps an even brightness instead of dipping through a dull, darker in-between (red to green in plain RGB passes through olive), and a fade up from black keeps its hue while brightening evenly. **Ignore small changes** (shown with Smooth blend; *Every change* to *Big changes*) only starts a new fade when the screen colour changes noticeably, so video noise, compression shimmer and small motion don't keep the lights moving; the default (*Low*) ignores differences around the limit of what the eye notices. Reaction speed still sets the length: at *Smooth* a change takes about 1.5 s, at *Balanced* about a quarter of a second. Snap on scene change and adaptive smoothing don't apply in this mode. On Bluetooth lights, also keep *Bluetooth messages per second* near the default (40): at 15–20 a fade has fewer steps per segment.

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

- **Each light gets only what its connection carries.** Windows accepts messages faster than the radio delivers them, and a colour that waits in that queue is old when it arrives. So Sparkie asks a busy light a few times a second to answer (`AA 01`, which also keeps the connection alive); the answer comes once everything sent before has arrived. While answers take their usual time, the light gets up to its *Bluetooth messages per second*. When one is late, Sparkie stops sending until the queue is empty, sees from that how fast the connection really is, and goes on just below that speed with the newest colours. A few seconds later it tries a little more again. If a light stops answering consecutive checks, Sparkie holds colour updates until it answers again so a dying link doesn't stall other lights on the same adapter. In a simulation of a connection that carries only 20 messages a second, colours were never more than 0.5 seconds old (3.1 seconds with the previous version), and lights that answer slowly but keep up got 36 messages a second (13 with the previous version).
- **One light connects at a time,** and connected lights make room for it: they start at 4 messages a second and speed up only while their answers stay quick, to at most half their rate. If an attempt fails, they stay at 4 during the next one. Looking for a light and the encryption handshake don't hold up other lights, so one that is off or connected to a phone doesn't stop the rest.
- **A light that keeps dropping gets fewer messages.** After a second drop within 5 minutes it gets 30% fewer (down to 3 a second), because that leaves a weak connection or slower bulb more room, and 10% more again after every minute without a drop.
- **Connection speed.** On Windows 11, strips get a faster Bluetooth connection (`ThroughputOptimized`) while there are one or two Bluetooth lights. With three or more, every light uses the `Balanced` mode, so fast strips don't starve another light. A light counts from the moment Sparkie finds it until two minutes after its connection was lost; that way the others don't switch to the fast mode just when it needs room to come back.
- Sparkie reads the light's GATT characteristics in a single Windows cached lookup, falling back to an uncached query if the write characteristic is missing or if a cached connect times out during handshake or receives no replies. A light counts as connected only once Windows reports the link is up and it is still up a moment later.

**On every light**

- When *Turn the light on when sync starts* (`TurnOnWhenSyncStarts`, on by default) is enabled, Sparkie turns the light on and lifts its hardware brightness to 100% on sync start, over Wi-Fi and over Bluetooth, so lights dimmed earlier in Govee Home don't stay stuck dim.
- After a dropped connection the first retry comes half a second later; further retries back off to one every 15 seconds.
- Changing rates, segment counts or the gradient option while syncing takes effect straight away, without reconnecting. Start options apply the next time the light connects.

**When nothing changes**

- Colours that stop changing (a paused video, a still desktop) are sent a couple more times, then only the lights' own keep-alives go out. This saves Wi-Fi traffic and Bluetooth airtime. A light that reconnects during a still scene is given the current colours straight away. The light's updates chip on the Lights page then says *Up to date* instead of a number of updates per second (so does its line on the Live sync card with **Details** on).

**On Windows**

- While syncing, Sparkie asks Windows for 1 ms timers and opts out of Windows' power throttling for background apps. Otherwise Windows rounds waits up to about 16 ms, and Windows 11 does so on purpose for apps that are minimised or hidden behind other windows, which makes colour updates uneven. Sparkie also raises its own priority one step, so a game that uses every processor core doesn't make colours wait for their turn; a priority you chose yourself in Task Manager stays. All of this goes back to normal when sync stops.

### Screen capture and colour accuracy

- **Averaging the way light mixes.** Screens store colours gamma-encoded, so averaging the stored numbers makes mixed areas too dark: half black and half white averages to 128, a dim grey, though the area gives off half as much light as white, which is 188. Sparkie averages in linear light, both on the graphics card (the downscale uses an sRGB texture) and in its own zone sums.
- **Zones keep their exact size.** Each zone counts the pixels it covers, including partly covered ones by the fraction covered. Narrow zones don't snap to whole pixels, so neighbouring segments stay even and colours move smoothly as things move on screen. A summed-area table built once per frame makes every zone cost the same few lookups, whatever its size.
- **Single-colour lights** mix all of their zones' light together, weighted by area.
- **Linear-light colour calibration and Relative brightness.** White balance (per-light Kelvin colour temperature and R/G/B gains) and saturation are applied in linear light before output gamma encoding (global × per-light gamma) so shifting warmth or boosting saturation preserves hue accuracy without dark-mudding. Optional **Relative brightness** (in the Live sync page's **Sync settings**, on the Settings page, and per light on the **Lights → Colour** tab) boosts dim and mid-tone screen colours so dark scenes still glow richly while keeping pure black off. Black level uses a smooth soft-knee ramp to avoid abrupt dark-scene popping, with an optional *Minimum brightness* ambient floor. On the **Lights → Colour** tab, **Start calibration** walks through 5 reference steps (White Balance, Mid-Grey & Gamma, Dark Scene & Black Level, Primaries & Saturation, and Skin Tones) while driving the selected light live.
- **HDR and automatic capture recovery.** With HDR on, Windows composes the desktop in 16-bit floating point, where SDR content sits at the *SDR content brightness* level (*Settings → System → Display → HDR*). Older capture code asks for 8-bit pixels, so Windows clips everything brighter than 80 nits and the picture turns washed out. Sparkie asks for the 16-bit desktop, divides by the monitor's SDR white level (read from Windows every 2 seconds, so moving the slider applies while syncing), and scales brighter highlights down without changing their hue. With **Details** on, the Live sync page shows *HDR* and the SDR white level it is using. In *Automatic* mode, transient DXGI interruptions (UAC prompts, lock screen, fullscreen transitions, display mode switches, or sleep/resume) temporarily fall back to another capture method and automatically upgrade back to DXGI HDR as soon as it becomes available again. Waking or unlocking the PC, or connecting or changing a display, triggers that recovery right away (half a second after things settle) instead of after the current waiting time, and the display list in Settings updates by itself.
- **Lights show the current picture.** The graphics card needs a moment to shrink each picture. Sparkie waits for it, up to a third of the time between two updates and never more than 12 ms. Otherwise every light would show the previous picture, which is 33 ms old at 30 updates a second. If a game keeps the graphics card too busy for that, Sparkie uses the previous picture and tries again about once a second.
- **Capture keeps up without wasting time.** Desktop Duplication only delivers a new picture when the screen changes, cursor-only updates stop spinning once lights have settled, still screens reuse cached summed-area averages and use a longer idle capture wait (waking immediately on the next GPU present with zero added motion latency), and frames reuse their memory instead of allocating new buffers. The preview copy is made only while the Live sync or Layout page is visible, and both Part and All preview glows reuse a cached low-resolution glow bitmap.

## Troubleshooting

| Problem | Things to try |
|---|---|
| A Wi-Fi light isn't found | Check LAN Control is on and the light is on the same network and subnet as the PC. Allow Sparkie in Windows Firewall for the network type your PC uses (see Getting started). Close **Govee Desktop** and **Razer Synapse/Chroma**, which can also use port 4002. Add the light's IP under *Settings → Network*. |
| A Wi-Fi light stops responding after the router restarts | Sparkie follows a light to a new IP address within about half a minute if it can find it on the network. If the light is on another subnet, add its new IP under *Settings → Network*. To avoid the problem entirely, reserve a fixed address for the light in the router's DHCP settings. |
| A Wi-Fi light shows *Sending (light hasn't replied)* or *Sending (light stopped replying)* | Sparkie is still sending, so the light may still change colour; Sparkie just can't hear it. If the message stays, allow Sparkie in Windows Firewall (the light's replies are blocked otherwise), check the light's IP address, and close **Govee Desktop** and **Razer Synapse/Chroma**. |
| A Wi-Fi light is found but doesn't change | Set *Wi-Fi mode* to *Single colour: official LAN command*, which every LAN light supports, or raise *Start delay (ms)* to 700. Check for a firmware update in the Govee app. Otherwise switch the light to Bluetooth. |
| A Bluetooth light won't connect | Close the Govee Home app on every phone, or turn off the phones' Bluetooth. Move the PC closer, or use a USB Bluetooth adapter on an extension cable. Try *Encryption* **On** or **Off** instead of Automatic. *Waiting for another Bluetooth light to finish connecting* is normal for a few seconds: lights connect one at a time. |
| A Bluetooth light stutters or drops | Sparkie slows such a light down by itself, so the connection is what to improve: move the PC closer or use a USB Bluetooth adapter on an extension cable, and connect lights that have LAN Control over Wi-Fi, because all Bluetooth lights share one adapter. The **Log** page shows how long each connection lasted and what may have ended it. If a light still drops, lower its *Bluetooth messages per second* (e.g. to 20) on its **Connection** tab. |
| Colours are wrong on one light | Check *Bluetooth mode*: single-colour lights use either *Single colour (newer bulbs and strips)* or *Single colour (older lights)*, so try the other one. Use the sliders on the light's **Colour** tab (or **Start calibration**) to match lights. |
| A light gets the wrong number of segments when added | The built-in list covers about 50 models, and not every entry has been checked on real hardware. Count with **Segment walk** and set **Number of segments**. To correct or add a model for good, put a `models.json` in `%APPDATA%\Sparkie` in the format of [the built-in one](src/Sparkie.Core/Devices/models.json); your entries win. |
| Wi-Fi lights change before Bluetooth lights | Raise **Sync delay** on the Wi-Fi lights (*Lights → Connection*) until they change together. Double-click the slider to turn it off again |
| A device scene doesn't start | The message on the page says why. Check that the light is online in Govee Home and that the API key is still valid. Govee limits how many requests a key can make, so wait a little if it says so |
| A Bluetooth light trails the screen | Smoothing isn't the cause: scene cuts skip it (see [Smoothing and speed](#how-colours-reach-your-lights)); a higher **Reaction speed** only removes the remaining smoothing. Bluetooth carries a few dozen messages a second, so [combine segments](#combining-segments) that don't need their own colour, and keep *Bluetooth messages per second* at 40: Sparkie sends fewer by itself when the connection carries less. With *Capture debug logs* on, the **Log** page shows how many messages the light really gets. |
| Lights are listed as *ihoment_…* or *Govee_…* | Those are Bluetooth names. Sparkie lists lights by model name; to use the names from the Govee Home app, see [Light names](#light-names). Lights that only have Bluetooth are often missing from Govee's list: type a name under **Name** on the light's **Overview** tab. |
| Everything is black while watching video | That's protected video (see Limits). Test with the *Test pattern: coloured edges* capture method to check the rest of the setup. |
| Colours look washed out or too dark with HDR on | Select **Details** on the Live sync page and check that it lists *HDR*. If it lists *GDI* instead, set *Settings → Capture method* to *Desktop Duplication* (rotated displays need *Windows Graphics Capture*). Lights follow Windows' *SDR content brightness* slider, as SDR content on the screen does. |
| A light says *Up to date* instead of *updates/s* (Lights page, or its Live sync card with **Details** on) | That's normal while the picture isn't changing: Sparkie only sends colours when they change, plus a keep-alive. |
| An update doesn't install | *Settings → About* and the note after the restart say why. If Windows didn't let Sparkie replace itself (*Controlled folder access* or another antivirus can block it), move `Sparkie.exe` to another folder. If downloads are blocked, download `Sparkie.exe` from the release page and replace the old one. |

The **Log** page shows connection attempts, dropped connections and errors. With *Capture debug logs* on, it also gets a line every 10 seconds for each Bluetooth light (messages per second, how quickly it answers, pauses) and for the screen capture (how old the pictures are). Please include the log when reporting a problem.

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
  - The model list (`Devices/models.json`), and room placement: where lights stand, for ambient scenes and screen areas.
  - Reading light names from Govee's developer API and matching them to lights, and listing and starting device scenes.
  - Checking GitHub Releases for updates, and the installer the downloaded `Sparkie.exe` runs (`--install-update`) to put itself in place of the old one.
- `src/Sparkie.Platform.Windows` has the DXGI Desktop Duplication, Windows Graphics Capture and GDI capture (including the HDR path and Windows' SDR white level), and WinRT Bluetooth LE.
- `src/Sparkie.App` is the Avalonia desktop UI.
- `tests/Sparkie.Core.Tests` holds protocol vectors, colour, sampling, HDR and layout tests, and end-to-end tests:
  - against a simulated UDP light: packet spacing, the repeated streaming commands, and following a light to a new address;
  - against a simulated Bluetooth light: even message spacing, one-at-a-time connections, reconnects and encryption;
  - of settings that change during a sync without reconnecting, and of still screens not being re-sent;
  - of the update installer: replacing the exe, asking Windows for permission, a locked exe, and putting the old version back.
- `tests/Sparkie.App.Tests` holds headless UI tests that render every page with Skia and drive sync (including Part and All), discovery, light names, tests, Identify, guided colour calibration, the three Layout steps and the segment walk, combined and merged segments, arranging segments (lights with a hundred segments included: zooming, numbers, drawing a line, parts and tidying), the selection lit on the light, editing areas on the stage, the segment counter, the tray flyout, and updates (downloading in the background, **Restart & update**, installing on quit). Set `SPARKIE_SCREENSHOTS=<folder>` to keep the screenshots.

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
