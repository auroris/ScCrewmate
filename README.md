# SC Crewmate

SC Crewmate operates a Star Citizen turret on a second Windows PC while you fly on your main PC.
It reads the second character’s heads-up display (HUD), steers the turret toward the selected ship,
and fires when the sight ring turns green. It can also select the nearest hostile, cycle past a
target the turret cannot reach, recenter an idle turret, and keep a character walking on foot.

Run your crewmate alongside Star Citizen on the second PC. Use Moonlight on the main PC with Sunshine
on the second PC, or use a KVM switch to share your keyboard, video, and mouse between them.

![Windows](https://raw.githubusercontent.com/auroris/AurorisNet.Build/main/badges/windows.svg)
![.NET 11](https://raw.githubusercontent.com/auroris/ScCrewmate/main/docs/badges/dotnet-11.svg)

## Install on the second PC

1. Install the **.NET 11 Desktop Runtime for Windows x64**. Select **x64** under **.NET Desktop Runtime** on the [Microsoft .NET 11 download page](https://dotnet.microsoft.com/en-us/download/dotnet/11.0).
2. Install the **vJoy** driver. Open **Configure vJoy** and enable device 1 with X, Y, and at least one button for the default bindings. [Download vJoy for Windows](https://github.com/BrunnerInnovation/vJoy/releases/tag/v2.2.2.0).
3. Download `SC-Crewmate-<version>-win-x64.zip` and extract the entire archive into one folder. Both executables use the DLLs and the `models` folder beside them. [SC Crewmate releases](https://github.com/auroris/ScCrewmate/releases).
4. Open PowerShell in the extracted folder and run `.\crewmate.exe --bind`. In the game, open the advanced **Joystick / HOTAS** keybindings. Type a number in the helper, then select the matching game action during the five-second countdown. The helper moves the chosen axis or holds the button for one second. Bind Y separately for turret pitch and on-foot **Move Forward / Backward**. Press **Q** in the helper when finished.
5. Start `crewmate.exe` and focus the game. To check steering before enabling fire, seat the character in the turret, press **T** and then **2** in the crewmate console, and select a target in the game. Press **K** in the console to stop.

## Controls during play

| Where | Default key | What it does |
|---|---|---|
| Game, in the turret | Left Arrow | Toggles tracking, green-ring firing, and unreachable-target cycling together. Enabling the gunner releases walking. |
| Game, on foot | Up Arrow | Holds forward movement until you press Up Arrow again or tap a movement key. |
| Game | W, A, S, D | Cancels walking. Typing these letters in chat leaves vJoy walking active. Enter toggles chat and Escape closes it. |
| Crewmate console | T | Toggles the manual turret seat switch for operating features individually. |
| Crewmate console | 1, 2, 3 | Toggles firing, tracking, or unreachable-target cycling, respectively. |
| Crewmate console | K, Q | K releases all active controls. Q releases them and exits. |

The game receives your hotkeys as usual. vJoy steering and firing continue while the game
window is visible, including when you switch focus. Minimizing or closing the game releases turret
controls. vJoy walking can continue while minimized and stops when the game closes. Actions
mapped to keyboard output require game focus and closed chat.

If vJoy rejects a control update, SC Crewmate attempts one neutral report and releases the device.
If the device disconnects, the crewmate turns off its controls, releases held keys, and shows
**Waiting for vJoy device**. It retries the same device after 1, 2, and 4 seconds, then every
5 seconds. **Connected** means the mapped axes and buttons are available and vJoy accepted a
neutral report. Press and release your walking or gunner hotkey again to resume, or use the
console switches. In the binding helper, select a binding again after reconnection.

The gunner taps the target control after one second with no selected contact, retries at
intervals of at least five seconds, and can cycle when the sight reaches its traverse limit or
stops moving toward its target. After a minute of inactivity it holds recenter for five seconds.
New input ends the hold.

## Remap controls

Copy `controls.example.json` to `controls.json` beside the executables, edit it, and restart your
crewmate. Both builds read the same file. You can also select a profile with
`.\crewmate.exe --controls-file my-controls.json`. Omitted settings keep their defaults.

| Game action | Profile setting under `outputs` | Default |
|---|---|---|
| Turret yaw | `turretYaw` | `vjoy:axis:X` |
| Turret pitch | `turretPitch` | `vjoy:axis:Y` |
| Weapon Preset - Fire | `fire` | `vjoy:button:1` |
| Walk forward | `walkForward` | `vjoy:axis:Y+` |
| Target or cycle nearest hostile | `targetHostile` | `key:5` |
| Recenter turret | `recenterTurret` | `key:C` |

For example, this complete profile puts **every game output through vJoy** and moves the gunner
hotkey to **F8**. Enable buttons 1–3 on the device and run the binding helper again to assign
buttons 2 and 3 to targeting and recentering in the game.

```json
{
  "inputs": { "toggleGunner": "F8" },
  "outputs": {
    "targetHostile": "vjoy:button:2",
    "recenterTurret": "vjoy:button:3"
  }
}
```

Yaw and pitch take separate vJoy axes. Choose `X`, `Y`, `Z`, `RotationX`, `RotationY`,
`RotationZ`, `Slider`, or `Dial`. Append `-` to invert steering. For a tap or hold, use a
vJoy button from 1 to 128, one end of an axis such as `vjoy:axis:Z-`, or a key such as
`key:Space`. Walking can share a turret output because the two operate at different times.

Under `inputs`, change `toggleWalk`, `toggleGunner`, `walkCancel` (a list), `chatToggle`,
`chatClose`, or the Debug-only `dumpClip`. Use key names such as `Up`, `F8`, and `Escape`.
Set a single hotkey to `null` to unassign it, or use `[]` to clear the walking cancellation
keys. The `console` section sets the single-character commands shown in the crewmate console.

## Release and Debug

| Executable | Behavior |
|---|---|
| `crewmate.exe` | Shows feature status and operating errors in the console. Diagnostic logging, screenshots, and recording are disabled. Right Arrow has no default action. |
| `crewmate-debug.exe` | Writes the turret CSV, per-frame diagnostics, and HUD screenshots. Right Arrow records ten seconds of raw frames and detailed logs, even with the gunner off. Pressing it again extends the clip. |

Debug prints the log path at startup. An extracted install uses `%LOCALAPPDATA%\ScCrewmate\logs`.
A source checkout uses `captures/runs/`. Pass `--record-raw` to Debug for continuous raw recording,
or `--debug` to center the stick immediately when the last tracking cue disappears.

Both builds accept `--vjoy-device <1–16>` (default 1), `--target-color red|white|auto`
(default `red`), and `--game-window <title>` (default `Star Citizen`). Window-title patterns
accept a leading or trailing `*`. Separate multiple patterns with a semicolon inside quotes.
The default detector combines pixel rules with the bundled model. Use `--detector rules`,
`--detector hybrid`, or `--detector yolo` to select a detector, and `--model <path>` to
supply a different ONNX model. [Turret tracking and diagnostics](https://github.com/auroris/ScCrewmate/blob/main/docs/turret.md).

## Building and releases

Build the solution on Windows with the .NET 11 SDK. The full test suite reads local HUD images
from `captures/fixtures/`. In a fresh checkout, use the same filter as GitHub Actions.

```powershell
dotnet build ScCrewmate.slnx
dotnet test ScCrewmate.slnx --filter "Category!=Fixtures"
```

To publish, open **Actions → Release → Run workflow** on GitHub and select **main**. Enter the
first version explicitly, for example `0.1.0`. Later runs can bump the latest release tag.
Select **dry-run** to download the ZIP as a workflow artifact before publishing. A publishing
run creates the version tag and attaches the ZIP to the GitHub release.

SC Crewmate is a personal project unaffiliated with Cloud Imperium Games. The repository includes
the MIT license for its code. The bundled HUD model identifies its license as AGPL-3.0 and ships
with the license text in `models/`. The ZIP includes the native libraries’ notices in `licenses/`.
