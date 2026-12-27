# Changelog

What changed in each version of ScreenAura. The newest version is first. Version numbers follow
[Semantic Versioning](https://semver.org/).

## 2.2.0 - 2026-12-27

Colours you can correct yourself, and a way to switch the strip off from the app.

### Added

- **Colour calibration by eye.** *Calibrate colours* (button in the window, *Strip* menu, tray
  menu) shows each of seven basic colours on the screen and on the whole strip: white, red,
  green, blue, yellow, cyan and magenta. Move the red, green and blue sliders until the strip
  looks like the screen. Each of the seven then comes out as set, and every colour in between is
  mixed from its neighbours, so greys follow white. It applies in every mode and at every
  brightness.
- **Fix colours on a scene.** *Fix a scene* shows the captured screen with the strip's segments
  around it. Hold the picture, click the segment that looks wrong, then click in the picture the
  colour it should have. A magnifier shows the colour a click takes, and dragging makes the
  strip follow the pointer. *Other colour...* opens a colour chooser.
- **The app learns from the fixes.** A fix applies to every segment and every scene: a colour
  like the fixed one gets most of the fix, a colour unlike it is left alone, and the same colour
  at another brightness gets it in proportion. Up to 64 fixes are kept. A fix changes the
  colour, never the brightness: a dark screen stays dark whatever was learned.
- **A sharp picture to pick from.** The scene window reads the screen at 1280x720 or more
  (1920x1080 from a 4K display) next to the small grid that feeds the strip. With DXGI capture
  this costs about 2.5 ms a read, and the strip keeps its frame rate. The window can be resized
  and maximised, and keeps itself out of the captured picture.
- **Turn lights off / Turn lights on** (button in the window, *File* menu, tray menu) switches
  the strip itself off. It stays off when the PC is locked or woken and when the app starts
  again, until you turn it on or press *Start*.
- Config keys `CalWhite`, `CalRed`, `CalGreen`, `CalBlue`, `CalYellow`, `CalCyan`, `CalMagenta`,
  `ColourFixes` and `LightsOff`.

### Changed

- The *Calibrate colours* button now opens the calibration by eye. The phone-camera calibration
  is still there as *Calibrate with phone camera* in the *Strip* menu and the tray menu.
- Saving a calibration by eye clears the phone-camera correction matrix: it was measured on the
  strip's colours as they were. The old matrix is written to the log.
- The diagram in the main window gives every segment on the left and right edges the same
  height at any edge depth. Before, the end segments shrank as the depth grew and disappeared at
  a depth of 0.25. What the segments read from the screen is unchanged.

### Fixed

- Stopping and starting again in quick succession could leave two streams running side by side.

## 2.1.0 - 2026-12-26

### Added

- A *Mode* setting next to screen sync: lights that follow the PC's sound or the microphone
  (spectrum, pulse and ripple styles), one fixed colour, and a rainbow.
- A dark cut-off for Screen mode: parts of the picture darker than the set level are sent as
  off.

## 2.0.0 - 2026-12-26

- First release as ScreenAura: screen sync for the Govee H6168 TV backlight over the local
  network.
