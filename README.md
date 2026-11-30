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
2. Install **vJoy**. In **Configure vJoy**, choose a device number you can dedicate to SC Crewmate. If another tool uses #1, add an unused number such as #2. Enable X, Y, and at least one button for the default mapping. For the full binding panel, enable all eight axes and buttons 1–8. [Download vJoy for Windows](https://github.com/BrunnerInnovation/vJoy/releases/tag/v2.2.2.0).
3. Download `SC-Crewmate-<version>-win-x64.zip` and extract the entire archive into one folder. Both executables use the DLLs and the `models` folder beside them. [SC Crewmate releases](https://github.com/auroris/ScCrewmate/releases).
4. Open `crewmate.exe` and select your dedicated vJoy number. The crewmate remembers the number for both builds. Its window shows **SC Crewmate · vJoy #N**. Windows and the game use vJoy’s driver-provided name.
5. In Star Citizen, open the advanced **Joystick / HOTAS** keybindings. On **3 Bind in game**, **Input delay** defaults to **0 seconds** and clicking a control sends it immediately. To give yourself time to switch windows, choose **3 seconds** or **5 seconds**, click **X +**, and select turret yaw in the game during the countdown. The crewmate moves the axis for one second and releases it. Repeat for pitch, fire, and walking. With the defaults, bind Y separately under turret pitch and on-foot **Move Forward / Backward**.

## Use the crewmate window

Click a page or press its number while the crewmate window has focus.

| Page | What you can do |
|---|---|
| **1 Hotkeys** | See your shortcuts and whether walking or the gunner is active. **Stop all controls** releases both. |
| **2 Map controls** | Assign each game action to an output on the selected device. **Save mapping** stops active controls, saves the profile, and applies it immediately. |
| **3 Bind in game** | Send either end of each available axis or any numbered button to the game. The panel labels controls already assigned to actions. Opening this page stops gameplay controls. Choose **Cancel pulse** or leave the page to release a pending or held pulse. |

**Change device** opens the number picker. SC Crewmate only acquires the chosen number when it is free. It reads that device’s capabilities and leaves other numbers available to their owners. Use a dedicated number because opening and closing a connection centers its axes and releases its buttons.

## Controls during play

| Default key | What it does |
|---|---|
| **Up Arrow** | With the game focused and the gunner off, starts or stops walking forward. |
| **W, A, S, D** | Any press stops auto-walk, including while typing in chat or using another window on the second PC. |
| **Left Arrow** | With the game focused, turns the whole gunner on or off. Enabling it releases walking and starts tracking, green-ring firing, and target cycling. |
| **Right Arrow** (Debug) | Records a ten-second diagnostic clip. |

The game receives your hotkeys as usual. vJoy steering and firing continue while the game
window is visible. Minimizing or closing the game releases turret controls. vJoy walking can
continue while minimized and stops when the game closes. Keyboard outputs require game focus.

If the device disconnects, the crewmate releases its controls and shows **Waiting for vJoy device**.
It retries the same number after 1, 2, and 4 seconds, then every 5 seconds. Once **Connected**
returns, make a fresh hotkey press to resume, or select a new pulse on the binding page.

The gunner taps the target control after one second with no selected contact, retries at
intervals of at least five seconds, and can cycle when the sight reaches its traverse limit or
stops moving toward its target. After a minute of inactivity it holds recenter for five seconds.
New input ends the hold.

## Remap controls

Use **2 Map controls** to change the outputs. For custom hotkeys, edit `controls.json` beside
the executables and restart. If you have yet to save a mapping, copy `controls.example.json` to
`controls.json` first. Both builds read the same file. To use a different profile, run
`.\\crewmate.exe --controls-file my-controls.json`. Omitted settings keep their defaults.

| Game action | Profile setting under `outputs` | Default |
|---|---|---|
| Turret yaw | `turretYaw` | `vjoy:axis:X` |
| Turret pitch | `turretPitch` | `vjoy:axis:Y` |
| Weapon Preset - Fire | `fire` | `vjoy:button:1` |
| Walk forward | `walkForward` | `vjoy:axis:Y+` |
| Target or cycle nearest hostile | `targetHostile` | `key:5` |
| Recenter turret | `recenterTurret` | `key:C` |

For example, this complete profile puts **every game output through vJoy** and moves the gunner
hotkey to **F8**. Enable buttons 1–3 on the device and open **3 Bind in game** to assign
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

Under `inputs`, set `toggleWalk`, `toggleGunner`, or the Debug-only `dumpClip` to a key
name such as `Up`, `F8`, or `Escape`. Use `null` to unassign a shortcut. Add other
walking cancellation keys to the `walkCancel` list. W, A, S, and D always cancel walking.

## Release and Debug

| Executable | Behavior |
|---|---|
| `crewmate.exe` | Shows activity and connection status in the window. Diagnostic logging, screenshots, and recording are disabled. Right Arrow has no default action. |
| `crewmate-debug.exe` | Writes the turret CSV, per-frame diagnostics, and HUD screenshots. Right Arrow records ten seconds of raw frames and detailed logs, even with the gunner off. Pressing it again extends the clip. |

Debug shows the log path on the Hotkeys page. An extracted install uses `%LOCALAPPDATA%\ScCrewmate\logs`.
A source checkout uses `captures/runs/`. Pass `--record-raw` to Debug for continuous raw recording,
or `--debug` to center the stick immediately when the last tracking cue disappears.

Both builds accept `--bind` to open the binding page directly, `--vjoy-device <1–16>` to override the saved number for this run, `--target-color red|white|auto`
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
