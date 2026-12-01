# GameInput service toggle

Windows 11 24H2+ serves **Windows.Gaming.Input** through the `GameInputSvc` service, and the Windows
shell uses that same stack to move the focus around and navigate Explorer with a gamepad. That is the
"stop moving my selection while a pad is connected" annoyance.

These scripts turn that stack off, and record how to turn it back on.

| File | What it does |
| --- | --- |
| `Disable-GameInput.bat` | Asks for admin, records the current state, stops and disables `GameInputSvc`. |
| `Enable-GameInput.bat` | Asks for admin, restores the recorded start type and starts the service. |
| `Status` (no bat needed) | `GameInputServices.ps1 -Action Status` - read-only, no admin rights. |
| `GameInputServices.ps1` | The workhorse; the bats only elevate it. Usable standalone with `-Action Disable/Enable/Status`. |

## What keeps working with the service disabled

* **XInput** - Xbox pads, plus any PlayStation pad that DS4Windows or Steam Input re-exports as XInput.
* **DirectInput / joy.cpl** (winmm `joyGetPosEx`) - a bare DualSense or DS4, no wrapper needed.

That is enough for GamepadKeyboard and CommandCenter: both read pads with XInput and winmm, exactly so
they survive this toggle. Anything that needs `Windows.Gaming.Input` (some UWP games, the shell gamepad
navigation) stops seeing pads - which is the point.

## Usage

1. Double-click `Status`-style check first: `powershell -ExecutionPolicy Bypass -File .\GameInputServices.ps1 -Action Status`
2. Double-click `Disable-GameInput.bat`, accept the UAC prompt, read the result.
3. **Sign out and back in** (or restart) - the running shell keeps its hooks until it restarts.
4. If Explorer still reacts to the pad, the aggressive variant also takes the Xbox driver service down:
   `Disable-GameInput.bat -IncludeXboxGip` (this one *can* break Xbox pads in games).
5. Undo with `Enable-GameInput.bat` (same `-IncludeXboxGip` flag if you used it).

## What it stores

* `%ProgramData%\GameInputToggle\backup.json` - original start type per service, written once.
* `%ProgramData%\GameInputToggle\actions.log` - one line per change, for later "what did I do?" questions.

`-Action Enable` restores *the recorded* start type, so a service that was `Manual` goes back to `Manual`,
not to `Automatic`. Without a backup it falls back to `Manual` (override with `-FallbackStartType`).

## Notes

* Both bats only elevate; every decision lives in the `.ps1`, so the script can be run directly from an
  elevated PowerShell and supports `-WhatIf`.
* Nothing is uninstalled, no registry keys are deleted: `sc config <name> start= disabled` is the whole
  mechanism, reverted by the same call.
