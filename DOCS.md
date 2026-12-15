# Development Gamepad Keyboard

**A Windows tray application that turns a gamepad (DualSense / DualShock 4 / Xbox controller) into a full PC input device — a virtual on-screen keyboard operated with the analog sticks, a mouse replacement, and a media/utility remote.**

- Repo: https://github.com/zero3growlithe/Development-Gamepad-Keyboard
- Stack: C# / .NET 8 + WPF, code-only (no XAML files), SendInput P/Invoke
- Runs **without admin rights** (asInvoker); optional admin mode via Task Scheduler
- CI: GitHub Actions build + win-x64 artifact on every push
- Config: `%APPDATA%\DevelopmentGamepadKeyboard\settings.json` (auto-created; delete to re-default). The folder itself is changeable — see **Configuration folder** below.

---

## How it works

The app polls the gamepad on a dedicated high-priority thread (1 ms timer resolution) and translates controller state into keyboard/mouse input via SendInput. All UI is code-built WPF:

- **Keyboard overlay** — a full QWERTY keyboard rendered as a transparent, topmost, click-through window that never steals focus. Two analog sticks shoot **selection rays** from configurable origin points; the key under each ray tip is highlighted and committed by mapped buttons.
- **Legend overlay** — a small, click-through panel showing the current button mappings.
- **Input monitor** — a tiny panel visualizing live gamepad state (draggable, no-activate).
- **Tray icon** — the only always-visible element; full menu access.

Two operating **modes**:

| | Keyboard mode | Mouse mode |
|---|---|---|
| Purpose | Type on the virtual keyboard with stick rays | Control the mouse cursor with the sticks |
| Keyboard overlay | Visible | Hidden |
| Sticks | Aim selection rays | Move cursor (X/Y), right stick scrolls (D-pad also scrolls) |
| Default buttons | A=Space, B=Backspace, X=Tab, LB/RB=Left/Right Mouse Click (hold), LT/RT=Hold Shift/Ctrl | A=Left Mouse Click, B=Right Mouse Click, X=Middle Mouse Click, LB/RB=Left/Right Mouse Click (hold), LT/RT=Middle Mouse Click, Y=Open keyboard |
| Speed boost | — | Hold mapped Cursor Speed Up button for multiplier |

### Session lifecycle

1. **Launch** — starts in **mouse mode with input DISABLED and no GUI** (tray icon only). The gamepad belongs to your games.
2. **Enable** — press the built-in enable combo: **Home(PS) + Menu + Select**, or **L3 + R3 + L1 + R1** when the PS/Xbox button is not detectable. Toast confirms "Input ENABLED".
3. Use Y / Menu to switch between keyboard and mouse mode.
4. **Disable** — press **Select/View** (Sony: Create), or uncheck "Input enabled" in tray. All GUI hides instantly; held modifiers and mouse buttons are force-released, so nothing sticks while you switch to a game.

### Analog stick center (auto-recalibration)

Some pads report their sticks off-center after they reconnect, wake up or are
switched off by holding the Home button: the resting value is not zero but a
small constant. With the deadzone at 0.1 such an offset still counts as input,
so in Mouse mode the cursor keeps drifting on its own.

The app therefore re-measures where the sticks rest every time input is
**reactivated** — the pad appears (plugged in, reconnected, woken up), input is
enabled again, or the input source changes (XInput ↔ Windows.Gaming.Input) — and
subtracts that offset, so the mapping always starts from center. The measurement
only accepts readings taken while the pads are literally at rest (no button or
trigger down, no stick pushed past ~55 %, stable across ~8 consecutive polls), so
a stick held during a reconnect can never be mistaken for the new center. A
capture that cannot find a stable resting window is abandoned instead of latching
something wrong.

`crash.log` shows each measurement:

```
stick center: recalibrated (pad appeared) from 12 frames -> stick center bias[LX=+0.000 LY=-0.004 RX=+0.156 RY=+0.002]
```

The tray **Diagnostics…** window shows the current bias (`stick center bias[…]`).

### Pointer pacing and lag diagnostics

The per-tick cursor delta is scaled by the measured poll interval against its own
running average, and the fractional pixel is carried over:

- a steady 250 Hz loop keeps exactly the configured **Mouse speed**,
- a late tick (GC, busy CPU, another app hogging the core) gets proportionally
  more motion instead of silently dropping it — no more "the cursor suddenly
  crawls for a moment",
- slow deflections still move the cursor instead of rounding to zero.

Because "sometimes laggy" is nearly always the polling cadence, the poll loop
also:

- paces itself on a fixed deadline (sleeping *after* the work drifted the tick
  from 4 ms to 6–9 ms),
- opts the process out of Windows 11 power throttling (`SetProcessInformation` /
  `ProcessPowerThrottling`, both execution-speed and timer-resolution policies).
  Without that, Windows treats this app as background work whenever it has no
  visible window — which is exactly the state in Mouse mode — and starts ignoring
  the 1 ms timer resolution request, turning a 4 ms sleep into 15.6 ms (the poll
  loop drops to ~64 Hz and the pointer visibly stutters),
- runs its thread at AboveNormal priority while input is enabled (Normal while
  disabled, so it never competes with a game for the pad).

Both the tray **Diagnostics…** window and the unfocused probe lines in `crash.log`
carry the measured cadence:

```
pacing[hz=249 maxgap=9.4ms lateTicks=2 targetHz=250]
```

`hz` is the real poll rate since launch, `maxgap` the longest gap between two
ticks, `lateTicks` how many ticks missed their deadline by more than 2×. A healthy
session with input enabled shows ~250 Hz, a few ms max gap and almost no late
ticks; if a report says otherwise, the log line right next to it (`power
throttling: opt-out applied|NOT applied`) says whether the OS accepted the
timer-resolution opt-out.

### Y / B mode switching

- In mouse mode, **Y opens the keyboard** (and switches to keyboard mode).
- In keyboard mode, **B returns to mouse mode** — but *only* if the keyboard was entered via that Y. If you opened the keyboard another way, B keeps its mapping (default Backspace).
- Both buttons remain remappable; combos involving Y/B suppress these fixed transitions.

---

## Button actions (bindable per profile)

Every mappable button accepts any of these actions:

- **Hold modifiers**: HoldShift / HoldCtrl / HoldAlt / HoldWin — key held while the button is held (tint on the affected key)
- **Toggle modifiers**: ToggleShift / ToggleCtrl / ToggleAlt / ToggleWin — persistent until toggled off
- **Mouse**: Left Mouse Click / Right Mouse Click / Middle Mouse Click / XButton1 / XButton2 — all **hold-to-click** (press-and-hold = button held; supports drag & drop)
- **Mouse wheel**: ScrollUp / ScrollDown / ScrollLeft / ScrollRight; **Cursor Speed Up** (cursor speed multiplier while held)
- **Keys**: Space, Backspace, Tab, Enter, Escape, Delete, Insert, arrows, PageUp/PageDown, Home/End, CapsLock, NumLock, F1–F12 — sent as taps (edge-triggered)
- **Media/volume**: VolumeUp / VolumeDown / VolumeMute, MediaPlayPause / MediaNext / MediaPrev
- **Keyboard-overlay actions**: Keyboard Submit Left / Keyboard Submit Right (commit the highlighted key on the left/right ray)
- **App control**: DisableInput (free the gamepad for games), SwitchBetweenKeyboardMouse (switch keyboard/mouse), SwitchToKeyboardMode / SwitchToMouseMode / SwitchToKeyMapsMode (Key Maps mode = gamepad-as-keyboard via 5 switchable maps, see below), SwitchBetweenKeyMapMouseMode, ToggleMoveScale (adjust-position mode for whichever board is active: keyboard overlay or Key Maps board), ToggleOverlay (show-hide keyboard), ToggleLegend, SwitchKeyboardProfile / SwitchMouseProfile (cycle profiles)
- **Any keyboard key**: `Key:<name>` — arbitrary single key press (set via the bindings editor's "Pool for keyboard key…")
- **None** — unbound

### Built-in (non-removable) combos

| Combo | Effect |
|---|---|
| Home + Menu + Select *(or L3+R3+L1+R1)* | Enable input (works while disabled) |
| Select/View | Disable input — GUI hides, gamepad freed |
| L2 + R2 + D-pad ←/→ | Switch keyboard profile (prev/next) |
| L3 (tap) | Move-overlay mode toggle (left stick moves keyboard window) |
| R3 (tap) | Scale-overlay mode toggle (right stick scales 0.5×–2.5×) |
| Y (mouse mode) | Open keyboard (→ keyboard mode) |
| B (keyboard via Y) | Back to mouse mode |

---

## Profiles

Independent profile sets per mode, each with its own bindings:

- **Keyboard profiles**: per-button bindings + per-profile **origin points** (normalized 0–1 X/Y for both sticks), **ray lengths** (normalized), response-curve exponent (finer control near center), custom combos. Switch with L2+R2+D-pad or a mapped action.
- **Mouse profiles**: per-button bindings + custom combos. Switch via mapped action.

Overlay position/scale persists globally (OverlayLeft/Top/Scale) with a 2 s debounce.

---

## GUI (Settings window)

Tray → **Settings…**:

- Key spacing, overlay scale/position, mouse speed + boost, scroll speed, **stick deadzone (0.000–0.5, default 0.005, live-applied)**, legend settings, startup options (run on startup, admin launch), profile toast timing.
- **Interface & startup → Configuration folder**: read-only path + **Browse…**; see **Configuration folder** below.
- Buttons to open the three editors below.

### Gamepad bindings editor (keyboard mode / mouse mode — separate windows)

- **Profile list**: dropdown + Add / Duplicate / Delete; editable profile name; active profile marked "(active)". Changes persist immediately.
- **Two-column binding list**: left = gamepad button (A, B, X, Y, LB, RB, LT, RT, L3, R3, View, Menu, D-pad×4; keyboard mode also Y+D-pad×4), right = action dropdown from the full action catalog.
- **"Pool for keyboard key…"** as the first option: waits for any keyboard keypress (A–Z, 0–9, F1–F12, arrows, etc.; Esc cancels) and binds it as `Key:<VK>`. Pure modifier presses are ignored.
- **Custom combos section**: "+ Add new custom binding" opens a dialog with **five narrow button dropdowns** + one action dropdown + Cancel/Confirm. Fill 2–5 buttons: the first n−1 are **modifiers held simultaneously**, the **last press triggers the action** (e.g. `LB + Y + A → F5`). While modifiers are held, the last button's own binding is suppressed. Combos are listed with delete (✕) per entry. Stored as `"LB+Y+A=F5"` in settings.json.
- **"Reset to defaults"** button (with confirmation): restores all bindings of the current profile to factory defaults and clears its combos.

### Stick center points editor (keyboard mode)

- Same profile management (add/duplicate/delete/rename).
- **Normalized X/Y sliders** for left (orange) and right (blue) ray origin points — every change **refreshes the points in real time on the virtual keyboard**.
- **Ray length sliders** (0.05–1.00) per stick: 1.0 = the LeftCtrl→Backspace key-distance maximum; live preview.
- Note: editors persist instantly — the Settings window's Cancel cannot undo editor changes.

---

## Key Maps mode (DirectInput)

The gamepad as a chord keyboard: five switchable **maps** of key assignments. A new mode alongside keyboard/mouse ('`KeyMapsMode`' action, also reachable by `CycleInputMode`). While a map slot's button/deflection **presses**, the mapped key is tapped once (edge-triggered — a held stick never repeats); typing is discrete by construction.

**Modifiers** (not map slots): **L2 holds Shift, L1 holds Ctrl, R1 holds Alt** — real OS key-down/up pairs, so held modifiers combine with every tapped map key (e.g. L1+R2-select + X = Ctrl+J).

**Map switching**: hold **R2** (the maps key) and pick with the shoulders —
R2 → Symbols 1, R2+R1 → Symbols 2, R2+L1 → Symbols 3, R2+L1+R1 → Function Keys. Release R2 → **Utility**. Windows is a mappable key (Utility: right-stick press), not a modifier input.

### Default maps

| Slot | Utility | Symbols 1 | Symbols 2 | Symbols 3 | Function Keys |
|---|---|---|---|---|---|
| DPad ↑/↓/←/→ | ArrowUp / ArrowDown / ArrowLeft / ArrowRight | W / S / A / D | R / C / F / T | 1 / 2 / 3 / 4 | F1 / F2 / F3 / F4 |
| Y / A / X / B | Delete / Enter / Space / Backspace | I / K / J / L | Y / B / G / H | 5 / 6 / 7 / 8 | F5 / F6 / F7 / F8 |
| LSt ↑/↓/←/→ | PageUp / PageDown / Home / End | E / Z / Q / C | + / - / [ / ] | 0 / , / ' / ; | F9 / F10 / F11 / F12 |
| L3 press | CapsLock (tap) | — | . | / | XButton1 (hold, mouse back) |
| RSt ↑/↓/←/→ | Insert / PrintScreen / Escape / Tab | U / M / O / P | ' / \` / V / N | 9 / . / - / = | VolumeUp / VolumeDown / (stop) / MediaPlayPause |
| R3 press | Windows key (tap LWin) | — | , | \\ | XButton2 (hold, mouse forward) |
| Select | unbound | unbound | unbound | unbound | ScrollLock |
| Start | switch to mouse mode | unbound | unbound | unbound | PauseBreak |

Punctuation slots send the exact character via a Unicode key event (a plain VK tap of `+` would emit `=` on a US layout, and held Ctrl/Alt would rewrite the glyph further). `(stop)` maps to the media **Stop** key (VK_MEDIA_STOP): no browser-stop VK exists in the app's key table, so the closest existing vocabulary is used, per spec.

### Key Maps overlay

- Shown **only while input is enabled AND mode == DirectInput** (and `KeyMaps:ShowOverlay` on, default true). Click-through, never takes focus; driven at 60 Hz.
- **Modifier row at top**: `[Ctrl] [Shift] [Alt] [Windows] CurrentMapName` — Ctrl/Shift/Alt tint green while held; Windows is a reminder chip only.
- Gamepad-like grid below: all five maps share **one fixed position grid**; the active map renders opaque, the others as ~50%-transparent **shadow keys at the same positions** while R2 is held (L1-combo map keys are always readable at their slot's position, so combos never move the muscle-memory target — swapping maps only swaps opacities). Unbound slots show a dim dash; Select/Start appear only on the maps where they are bound.

Settings (`%APPDATA%\DevelopmentGamepadKeyboard\settings.json`):

```json
"KeyMaps": {
  "StickTapThreshold": 0.55,
  "ShowOverlay": true,
  "Maps": [ { "Name": "Utility", "DPadUp": "ArrowUp", … }, … ]
}
```

Per-map slots: Select/Start, DPad ×4, face Y/A/X/B, left stick ↑/↓/←/→ + press, right stick ↑/↓/←/→ + press. Slot values use the input-sender key vocabulary (`ArrowUp`, `F1`, single punctuation characters …, `XButton1`, app actions like `MouseMode`), `""` or `"None"` = unbound. The five maps are always present in settings (blank/drifted files refill with spec defaults). The slot **editing UI is a later task** — defaults ship exactly as above.

---

## Toggled-key tint

Keys held or toggled through Hold*/Toggle* bindings get a **semi-transparent green background (#28BE5A)** on the virtual keyboard:

- Toggle* — green until toggled off; Hold* — green only while held
- cleared when input is disabled (all modifiers released); blue ray-highlight border takes priority; state restores after profile switches/rebuilds

---

## Hardware support

- **Windows.Gaming.Input (WGI)** primary path + **raw RawGameController** fallback (used for DualSense, which WGI wraps unreliably) + **XInput** fallback.
- **Unfocused input (focus gate)**: Windows itself restricts WGI readings to the process whose window is focused — unfocused they arrive rest-valued/frozen (SFML #2428, Chromium #392661398). The poll loop therefore lets WGI win source selection ONLY while one of the app's own windows is focused; while another app is focused, every pad — including the DualSense where hardware allows — is carried by the **XInput** fallback, which is not focus-gated. The input monitor shows the live choice (`input path: XINPUT (unfocused fallback)` / `wgi readings active: yes/no`).
- **DualSense (PS5) via USB**: raw path with auto-calibration (stick neutral 0.5 → ±1.0, triggers 0–1), Sony button-order map (Square/Cross/Circle/Triangle, L1/R1, L2/R2, Create/Options, L3/R3, PS, touchpad), D-pad as hat switch.
- **Legacy joystick fallback (winmm `joyGetPosEx`/`joyGetDevCapsW`)** — the same layer the Windows "Set up USB game controllers" panel (joy.cpl) and DirectInput read. It engages only as the LAST source: when Windows.Gaming.Input enumerates **zero** controllers and XInput has nothing to offer. That is exactly the Windows 11 24H2+/25H2 case with the **GameInput service stopped or disabled** — WGI is GameInput-backed there, so the whole `RawGameControllers` list goes empty (and the shell loses gamepad navigation) while HID/DirectInput keep working. Axis roles follow the Windows HID joystick layout (X/Y = left stick, Z/R = right stick, POV hat = d-pad, U = L2, V = R2). A **DualSense keeps the standard stick order on this layer but swaps the triggers** (U = R2, V = L2 — field-verified: the stick pair is right without any swap, the triggers are not), and Sony pads use HID button order while other pads use the generic one; triggers arriving as buttons are honored too. The resolved roles are logged per device (`sticks=… triggers=… (auto|override from settings.json)`). Readings are throttled to ~125 Hz with a 3 s device rescan, and `legacy joystick: …` in `crash.log` records the detected caps (vid/pid/buttons/axes/ranges) once per device.
- Works alongside DS4Windows-style virtual controllers (detected as "Xbox 360 Controller for Windows").
- One-time diagnostics are logged (button labels, axis calibration) to `crash.log` next to the exe; all state changes and input errors are logged there too.
- Log size policy (steady state, long sessions): the unfocused probe dumps only while **input is disabled** (diagnosis phase); while input is enabled you get only transitions — focus flips (one line per flip, carrying the poll counters), source flips (rate-limited 1/min), `active pad` changes, enable/disable and HidHide reservation lines. No per-tick or per-combo-press logging.
- **Stick deadzone** (default 0.005) applies to all input paths, re-read live every tick.
- **Legacy-layer axis roles** are overridable per machine in `%APPDATA%\DevelopmentGamepadKeyboard\settings.json` — `"LegacySwapSticks"` and `"LegacySwapTriggers"` (`true` / `false`; leaving a key out, or `null`, means auto: sticks keep the generic order for every pad, triggers are swapped on Sony pads and generic elsewhere). The auto defaults already match a DualSense, so the keys only need setting if some other pad reads wrongly. `crash.log` logs the resolved choice once per device (`sticks=swapped triggers=standard (auto|override from settings.json)`), and the input monitor shows the live raw packet (`raw x=… z=… u=…`) so a wrong guess is one JSON edit away from correct.

## UIAccess build (keyboard overlay above the Start menu)

Windows keeps the Start menu in a z-order band that plain always-on-top windows can never
reach, so the overlay hides under it. The fix is the same mechanism the built-in touch
keyboard uses: a **UIAccess** build — an Authenticode-signed executable with
`uiAccess="true"` in its manifest, installed in a secure location (Program Files). Install it
with `Drivers-installer.bat` → option 1; the zip's root exe stays the stock
(uiAccess=false) build.

Holding the flag is only half of it. The band (`ZBID_UIACCESS`, the highest one — above the
Start menu, Task Manager and every immersive shell surface) is granted in response to an
explicit `SetWindowPos(hwnd, HWND_TOPMOST, …)` call, **not** to `WS_EX_TOPMOST` set at window
creation, which is all WPF's `Topmost = true` does. Every overlay therefore goes through
`Native/WindowBand.Promote` at startup and again on every show; without that call a
correctly-installed UIAccess build still draws underneath the Start menu. `crash.log` reports
what the OS actually granted:

```
overlay band: keyboard setwindowpos=ok band=2 (uiaccess) (above the Start menu)
overlay band: keyboard setwindowpos=ok band=1 (desktop) (NOT uiaccess - check the run mode line: …)
```

`band=2` is the goal; `band=1` means the promotion was refused because the process has no
UIAccess, so go back to the `run mode` line above.

`crash.log` logs the run mode on every launch:

```
run mode: uiaccess=yes|no elevated=yes|no secure_location=yes|no exe=<path>
```

Reading it:

- `elevated=yes` → an elevated process can never hold UIAccess. Turn off "Run as
  Administrator", set `"AdminLaunch": false` in settings.json, and start the installed
  copy from the Start menu. Admin rights are the opposite of the fix here.
- `uiaccess=no`, `elevated=no`, `secure_location=yes` → the installed exe was not
  signed/trusted or Windows refused the flag; re-run `Drivers-installer.bat` → option 1.
- `secure_location=no` → that is the zip copy, not the installed one.
- `single instance: another copy is already running - this launch exits` → an older copy
  (zip build, or a startup task) owns the tray; exit it from the tray icon first, then
  start the installed copy.

## Limitations (Windows shell)

- Windows 11 Game Bar / GameDVR can consume gamepad input at shell level (Explorer navigation, guide button) — the app cannot block this without a driver. Turning off the Game Bar / GameDVR / Xbox-mode / Guide toggles is the gentler fix. The heavier hammer is disabling the service itself: on Windows 11 24H2+ `Windows.Gaming.Input` is served by `GameInputSvc`, so disabling it makes every WGI-based app enumerate zero controllers *and* stops shell gamepad navigation — which is exactly what some users want, and this app keeps working through the legacy joystick fallback (see Hardware support). `Tools/GameInputServices.ps1` (plus the `Disable-GameInput.bat` / `Enable-GameInput.bat` / `Show-GameInputStatus.bat` wrappers) does that with a recorded backup and a one-command restore; see `Tools/GameInput-README.md`.
- The gamepad's native HID input to Explorer (gamepad UI navigation) cannot be suppressed without a driver-level solution (e.g. HidHide).

---

## Configuration folder

`settings.json`, `crash.log` and the HidHide recovery journal live in one **configuration folder**. It defaults to `%APPDATA%\DevelopmentGamepadKeyboard` and can be moved (e.g. to a portable/OneDrive folder) in **Settings → Interface & startup → Configuration folder → Browse…**, then **OK**.

- The chosen folder is remembered in `%APPDATA%\DevelopmentGamepadKeyboard\config-location.txt` (one absolute path). It is **not** stored in `settings.json` — that file would live in the folder it names, so the pointer file is the single source of truth.
- On a change the app asks: **Yes** = copy the current `settings.json` and the other files into the new folder, **No** = start there with fresh default settings, **Cancel** = keep everything as it is. If the target already contains a `settings.json`, it asks separately before replacing it (and warns when you pick "No" there — that file would be loaded, not the defaults).
- After a change the app writes the pointer and **restarts itself** (single-instance mutex released, new process started from the same exe). A cancelled or refused change never restarts anything.
- The folder must be creatable and writable — the app proves it by writing a probe file and deleting it, and refuses with the reason otherwise.
- Deleting `config-location.txt` (or the folder it points at) returns the app to the default location on the next launch.
- `crash.log` records the move (`config location: moving from … to …` and `config location: now … (migrated N file(s) …)`) and every launch logs `config folder: …`.

## Settings.json notes (migration)

Newer versions changed defaults; **saved old values are not overwritten**. If the app behaves oddly after an update, check these in `%APPDATA%\DevelopmentGamepadKeyboard\settings.json`:

- `"Y": "ToggleLegend"` → change to `"SwitchToKeyboardMode"` (or delete the file) — mouse-mode Y opens the keyboard
- keys `LegacySwapSticks` / `LegacySwapTriggers` are absent until you add them — add e.g. `"LegacySwapSticks": false` to force the generic stick order on the legacy joystick fallback
- `"StickDeadzone": 0.12` → change to `0.005`
- `"StartInMouseMode": false` → change to `true` — launch in mouse mode with input disabled
- Old ray-scale keys (`LeftRayScale`, `RightRayScale`, per-profile `RayScale`) are ignored; use the new per-profile `LeftRayLength`/`RightRayLength` (0–1) in the stick points editor

## Build

```
dotnet build src/GamepadKeyboard/GamepadKeyboard.csproj -c Release
```

Artifact: framework-dependent win-x64 (`.NET 8 Desktop Runtime` prerequisite), zipped by CI as `DevelopmentGamepadKeyboard-win-x64.zip`.

License: MIT