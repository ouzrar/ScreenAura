# ScreenAura

**Screen sync for the Govee H6168 TV backlight.** ScreenAura watches the edges of your screen and
sends their colours to the strips behind the TV, over your local network: no Govee account, no
cloud, nothing to install. It can also follow music, the microphone, or show a colour or a
rainbow. It is one small Windows exe with a main window and a tray icon.

By **A. Ouzrar**.

![main window](docs/settings.png)

## Supported strips

| Model | What it is | Segments | Status |
|-------|------------|----------|--------|
| **Govee H6168** | TV backlight, four strips around the TV | 20 (6 top, 4 right, 6 bottom, 4 left) | **Supported.** Built for and tested on this model |
| Govee H6609 | Monitor light strip | 10 (4 top, 1 right, 4 bottom, 1 left) | Not tested. A layout preset is included |
| Other Govee strips | Any with LAN Control and DreamView colour streaming | Set by hand | Not tested |

For a strip that is not tested, pick it under **Strip layout → Strip model** (or **Other** and
enter the segment counts), then run **Test segments** to see whether the strip follows.

The strip needs **LAN Control** switched on, see [Set up the strip](#set-up-the-strip-once).

## Modes

Pick one under **Lights follow** in the window, in the **Mode** menu, or from the tray icon.

| Mode | The lights follow |
|------|-------------------|
| **Screen** | The edges of the screen. This is the main mode; everything under [What it does](#what-it-does) is about it |
| **Music (PC sound)** | Whatever the PC is playing, in any player or browser. Nothing has to be set up |
| **Microphone** | The sound in the room, through the default microphone |
| **One colour** | A fixed colour you choose |
| **Rainbow** | Colours travelling around the screen |

Music and Microphone have three styles:

- **Spectrum**: bass at the bottom of the screen, treble at the top, each pitch in its own
  colour, the same on the left and the right.
- **Pulse**: the whole strip beats with the bass and changes colour on every beat.
- **Ripple**: every beat starts at the bottom and runs up both sides.

The app follows the volume by itself, so quiet and loud music both fill the strip;
**Sensitivity** shifts that if the lights stay low or are always full. Sound is only analysed
in memory to drive the lights. It is never recorded, saved or sent anywhere.

In every mode but Screen the colours go to the strip as they are: of the tuning settings only
**Brightness**, the [colour calibration](#colour-calibration) and the red, green and blue gains
still apply.

When you stop ScreenAura, the strip goes back to whatever light it showed before. For a static
light of your choice, use **One colour**. To switch the strip off, use **Turn lights off**.

## Lights off and on

**Turn lights off** (button in the window, **File** menu, tray menu) stops streaming and switches
the strip itself off. It stays off when you lock or wake the PC and when the app starts again,
until you press **Turn lights on** or **Start**. **Stop** is different: it only stops streaming and
hands the strip back to its own last light.

## Colour calibration

A strip mixes every colour from red, green and blue LEDs, and its mix is rarely the screen's:
white comes out bluish, yellow comes out orange. **Calibrate colours** (button in the window,
**Strip** menu, tray menu) corrects that by eye:

![colour calibration window](docs/calibrate.png)

1. Pick one of the seven basic colours: white, red, green, blue, yellow, cyan, magenta. The
   screen fills with that colour and the whole strip lights up in it.
2. Move the red, green and blue sliders until the light of the strip looks like the screen. For a
   bluish white, lower Blue. For an orange yellow, lower Red.
3. Go on to the next colour. Colours that already look right can be skipped.
4. **Save**. **Cancel** keeps things as they were.

Each of the seven colours then comes out exactly as you set it, and every colour in between is
mixed from its neighbours: greys follow white, orange sits between red and yellow. The
correction applies in every mode and at every brightness. **Reset all**, then **Save**, removes
it.

## Fix colours on a scene

The calibration above sets the seven basic colours. **Fix a scene** (button in the window;
**Fix colours on a scene** in the **Strip** menu and the tray menu) goes further: you correct the
lights on a real picture, and the app learns from it.

![fix colours on a scene window](docs/fix-scene.png)

1. Pick the screen to watch, and play a scene where the lights look wrong. The window shows that
   screen, sharp enough to pick colours from (1280x720 or more), with the strip's segments around
   it, each in the colour the picture has there. The window can be made larger or maximised.
2. Press **Hold the picture**. The strip stays on that frame, even if the film runs on.
3. Click the segment that looks wrong, in the ring around the picture. A frame in the picture
   shows the part of it that segment reads.
4. Click in the picture the colour that part of the strip should have. A magnifier follows the
   pointer and shows the colour a click takes; keep the button down and drag, and the strip
   follows the pointer. **Other colour...** opens a colour chooser, for a colour that is nowhere
   in the picture. Only the colour is taken from the spot you click, not how bright it is.
5. Go on to the next segment that looks wrong, on this scene or, after **Back to live**, on
   another one. **Save** keeps what you did, **Cancel** drops it.

Every fix is one lesson: "where the picture has this colour, show that colour". The app applies
it to every segment and every scene:

- a colour you fixed comes out in the colour you picked for it, as bright as it was;
- a colour like it gets most of the fix, less the more it differs, and a colour between several
  fixes gets a blend of them, the nearest counting most;
- a colour unlike any you fixed is left alone;
- a fix made on a bright colour also moves the same colour when it is dim, in proportion, a
  little less the bigger the difference in brightness.

So fixing one orange segment moves all the orange ones with it, and the blue ones stay. A dot
marks the segments a fix was made for. **Undo this fix** takes one back, **Forget all fixes**
starts over. A new fix for a colour replaces the earlier one for that colour; up to 64 are kept.

A fix changes the colour, never the brightness. How bright a segment is always follows the
picture: picking a bright spot for a segment that reads dark gives that segment the spot's
colour and leaves it dark, and no fix can make the strip brighter than it would be without it.
A dark screen stays dark whatever was learned, and a black picture is not touched by any fix.
For the same reason a spot that is nearly black cannot be picked, and a segment where the
picture is nearly black cannot be fixed: there is no colour to go by.

The picked colour goes through the gamma and the colour calibration, not through the
saturation boost: at any saturation setting a fixed segment shows the colour you picked, as
truly as the calibration allows. The fixes apply in Screen mode. The window keeps itself out
of the captured picture, so it can sit on top of the film.

Do the seven-colour calibration first and the scene fixes after it: fewer fixes are needed then.

There is also **Calibrate with phone camera** (**Strip** menu, tray menu): it points your phone
camera at the wall behind the strip and works out a correction matrix for Screen mode. It runs
between your PC and your phone and never leaves your network. The two do not add up well: saving
a manual calibration clears the phone one, because that was measured on the strip's colours as
they were. Run the phone calibration after the manual one if you want both.

## What it does

- Splits the screen edge into one zone per strip segment and sends each zone's colour, 30 times
  a second by default.
- Any layout: segments per side, start corner, direction, or a custom segment order.
- **Test segments** lights one segment at a time and marks on screen where the app thinks it
  is, so a wrong layout is easy to see and fix.
- Finds letterbox and pillarbox bars and samples the picture inside them.
- Adaptive smoothing: small flicker is damped, a scene cut goes through at once.
- Two capture methods: GDI, and DXGI Desktop Duplication for 4K displays, fullscreen games and
  HDR (HDR is tone-mapped).
- Brightness, saturation, gamma, a dark cut-off, a minimum glow, per-channel gain, a colour
  calibration by eye for the seven basic colours, and a phone-camera colour calibration.
- **Fix a scene**: hold a picture, pick the right colour from it for the segments that look
  wrong, and the app learns the corrections for every colour like them.
- **Turn lights off** switches the strip off from the app, and on again.
- Turns the strip off when you lock Windows, the display turns off or the PC sleeps, and back on
  afterwards.

## Set up the strip (once)

The Govee Home phone app is needed for this part only.

1. In Govee Home, add the strip and connect it to your Wi-Fi. It must be on the same network as
   the PC.
2. Open the strip in the app, go to its settings (the gear icon) and switch on **LAN Control**.
   If there is no such switch, update the strip's firmware in the app first.
3. Start ScreenAura. It finds the strip by itself.

After that, ScreenAura talks to the strip directly over your network. It does not use the phone
app, a Govee account or Govee's servers, so you can close Govee Home, and you do not need it
on the phone for ScreenAura to keep working. You will want it again to:

- connect the strip to a different Wi-Fi network or a new router,
- set the strip up again after resetting it (switch LAN Control back on),
- update the strip's firmware,
- use Govee's own scenes, music modes or timers.

Govee's desktop app is not needed either. If it is installed, close it while ScreenAura runs,
because two apps streaming to the strip make it blink.

## Install

Windows 10 or 11, with the built-in .NET Framework 4.8. No admin rights needed. Get
`ScreenAura.exe` from the [latest release](../../releases/latest), or build it with `build.cmd`.
Start it: it finds the strip on first launch, remembers it, and begins streaming.

If the strip is not found, allow the app through the firewall (**Allow in Windows Firewall** in
the **Settings** menu): the strip answers on UDP port 4002, and a cancelled first-run firewall
prompt blocks those answers.

## Main window

Starting the app opens a window with every setting on sliders, tick boxes and lists, and a menu
bar:

- **Mode**: screen, music, microphone, one colour, rainbow.
- **File**: start or stop streaming, turn the lights off or on, reload or open `config.ini`,
  open the log, close to tray, exit.
- **Strip**: pick the model, test segments, calibrate colours (by eye, or with the phone camera),
  fix colours on a scene, find the strip again, close Govee Desktop.
- **Settings**: start with Windows, turn the strip off with the display, the Govee Desktop
  switches, allow in Windows Firewall.
- **Help**: licence and About.

Changes apply to the running stream at once, including the strip layout and the capture method,
and are saved to `config.ini` next to the exe. The preview at the bottom shows the screen's edge
zones with their segment numbers, filled with the colours being sent.

Closing the window leaves the app running in the tray. Double-click the tray icon, or start the
app again, to bring the window back. To keep it on the taskbar, right-click its taskbar button
while the window is open and pick **Pin to taskbar**; the pinned icon opens the window of the
copy that is already running. When Windows starts the app at sign-in (**Start with Windows**) it
runs with `--tray` and stays in the tray without opening the window.

## Tray icon

A screen inside a frame of light. While streaming, the screen takes the picture's dominant
colour; when stopped, the icon is grey. Its menu has the same actions as the window's menu bar,
plus quick presets for brightness, gamma and saturation.

Govee's own desktop app streams to the strip in the same way, and two senders make it blink. By
default ScreenAura steps aside while GoveeDesktop.exe is running; **Kill Govee Desktop** closes
it and takes the strip.

## Layout

Set in the window, or in `config.ini` (then **File → Reload config.ini**). Every key in
`config.ini` is commented. Directions are as you face the screen.

| Key | Meaning |
|-----|---------|
| `Segments` | Segments on the strip (H6168: 20) |
| `SegmentsTop` / `Right` / `Bottom` / `Left` | Segments along each edge; they add up to `Segments` |
| `StartCorner` | Corner where segment 1 starts: `TopLeft`, `TopRight`, `BottomRight`, `BottomLeft` |
| `Clockwise` | `true` if the segments run clockwise from there |
| `SegmentOrder` | For strips wired in another order: the position of each segment, e.g. `7-10,1-6,17-20,11-16`. Positions count clockwise from the top-left corner; ranges may run backwards |
| `PacketSegments` | Colours per packet; `0` = one per segment |

The H6168 defaults are `Segments=20` with `6/4/6/4`. Where segment 1 starts depends on how the
strips are stuck to the TV, so run **Test segments** once and set the start corner to match: it
lights one segment a second in white and shows a numbered block on screen where the layout puts
that segment. At the end it asks whether the strip stepped through every segment; answer No and
the app falls back to 10-colour packets (`PacketSegments=10`) for strips that ignore longer
ones.

## Picture and capture

| Key | Meaning |
|-----|---------|
| `EdgeDepth` | Depth of the sampled band along each edge, share of the picture height (default 0.15) |
| `BlackBars`, `BlackBarThreshold` | Detect letterbox/pillarbox bars and sample inside the picture |
| `Smoothing`, `AdaptiveSmoothing`, `SceneCutDelta` | Damp small changes, let big ones through at once |
| `Saturation`, `Gamma` | Colour strength, and the contrast between dark and bright scenes. A low gamma lifts dim scenes; below about 1.4 the strip hardly dims |
| `DarkCutoff` | Parts of the picture darker than this share of full brightness are sent as off; brighter parts stay as bright. Raise it when dark parts of the screen still light the strip (`0` = off, try 0.10 to 0.25) |
| `MinGlow` | Dark parts of the picture never go below this level: they glow dim white instead of going off. `0` = off, so a dark screen gives a dark strip |
| `GainR`, `GainG`, `GainB` | Per-channel output gain, for strips without a white LED whose white looks tinted |
| `CalWhite`, `CalRed`, `CalGreen`, `CalBlue`, `CalYellow`, `CalCyan`, `CalMagenta` | The manual [colour calibration](#colour-calibration): the `red,green,blue` the strip is sent for each basic colour |
| `ColourFixes` | What [Fix colours on a scene](#fix-colours-on-a-scene) has learned: `picture r,g,b>wanted r,g,b` entries separated by `;` |
| `LightsOff` | `true` after **Turn lights off**: the strip stays off until it is turned on again |
| `Mode` | `screen`, `music`, `mic`, `colour` or `rainbow`, see [Modes](#modes) |
| `MusicStyle`, `MusicSensitivity` | `spectrum`, `pulse` or `ripple`, and how easily sound lights the strip (0.2 to 5) |
| `Colour`, `EffectSpeed` | The colour for `Mode=colour` as `red,green,blue`, and the rainbow's speed |
| `CaptureMode` | `gdi` (default) or `dxgi` |
| `HdrPaperWhiteNits` | `dxgi` on an HDR display: the brightness that counts as full white (0 = ask Windows) |

`CaptureMode=dxgi` uses DXGI Desktop Duplication. Pick it for a 4K display (a GDI read of 4K
takes about 50 ms, so GDI cannot reach 30 fps there; DXGI takes under 1 ms), for fullscreen
games, and for HDR: HDR output is read as 16-bit float and tone-mapped, where GDI gets it
clipped. DXGI averages each zone in linear light, so mixed bright and dark content reads a
little brighter than under GDI. DRM-protected video shows as black in both modes.

## How it works

Govee strips with LAN Control listen for UDP on the local network. ScreenAura finds the strip
with a multicast scan, turns it on, puts it into colour-streaming mode (the mode Govee's
DreamView feature uses), and then sends one small packet per frame to port 4003 with a colour
for every segment:

```
BB 00 <len> B0 <mode> <N> <R G B> x N <checksum>
```

`<len>` is the payload length, `2 + 3*N`; `<mode>` is `0` for one colour per segment; the
checksum is the XOR of all bytes before it. The frame is base64-encoded inside a JSON command.
The strip does not acknowledge packets and silently drops any frame whose length byte is wrong.

Each frame, the app reads the screen as a small grid, averages a band along each edge into one
colour per segment, applies the dark cut-off, saturation, gamma and colour correction, and
sends the result through the learned fixes, the colour calibration and the gains. The strip is
remembered by its MAC address and looked up again on every start, so a new IP address from the
router does not lose it.

## Files

| File | What's in it |
|------|--------------|
| `Program.cs` | Tray app: menu, streaming loop, icon, lock/sleep/display handling |
| `SettingsForm.cs` | The main window: menu bar, settings, live preview, About |
| `AppInfo.cs` | Name, version, author and the list of strips |
| `app.ico` | The exe and taskbar icon (the tray icon's drawing, saved at 16 to 256 px) |
| `GoveeClient.cs` | The Govee LAN protocol: discover, power, stream |
| `DisplayState.cs` | Display on/off notifications from Windows |
| `Net.cs` | MAC-to-IP lookup |
| `Layout.cs` | Segment-to-zone mapping from the layout keys |
| `ScreenCapture.cs` | Capture grid, per-zone averaging, GDI capture |
| `DxgiCapture.cs` | DXGI Desktop Duplication capture and HDR tone mapping |
| `BlackBars.cs` | Letterbox and pillarbox detection |
| `LightShow.cs` | The music, one-colour and rainbow modes |
| `AudioCapture.cs` | PC sound and microphone input (WASAPI) |
| `Config.cs` | The flat `key=value` config |
| `ColourMap.cs`, `ColourCalibrationForm.cs` | The colour calibration by eye: the correction and its window |
| `ColourFix.cs`, `ColourFixForm.cs` | Fix colours on a scene: the learning and its window |
| `Calibration.cs`, `CameraServer.cs` | The phone-camera colour calibration |

## Releases

Push a `v*` tag and GitHub Actions builds the exe, stamps it with the tag's version and attaches
it to a release:

```bash
git tag v2.2.0 && git push origin v2.2.0
```

What changed in each version is in [CHANGELOG.md](CHANGELOG.md).

## Licence

MIT licence, see [LICENSE](LICENSE). The exe carries the same text under **Help → Licence**.

Protocol references: [LedFx](https://github.com/LedFx/LedFx),
[egold555/Govee-Reverse-Engineering](https://github.com/egold555/Govee-Reverse-Engineering) and
[wez/govee2mqtt](https://github.com/wez/govee2mqtt).

ScreenAura is not affiliated with or endorsed by Govee. Govee and DreamView are trademarks of
their owner.
