# SC Crewmate

SC Crewmate operates a Star Citizen turret on a second Windows PC while you fly on your main PC. The gunner reads the turret HUD, aims at the selected ship, and fires when the sight ring turns green.

## Set up the second PC

1. Install the [.NET 11 Desktop Runtime for Windows x64](https://dotnet.microsoft.com/en-us/download/dotnet/11.0) and [vJoy](https://github.com/BrunnerInnovation/vJoy/releases/tag/v2.2.2.0).
2. In **Configure vJoy**, choose an unused device number and enable the X and Y axes and button 1.
3. Download the Windows x64 ZIP from [SC Crewmate releases](https://github.com/auroris/ScCrewmate/releases). Extract the entire ZIP into one folder, run `crewmate.exe`, and select the same vJoy device number.
4. Open Star Citizen’s advanced **Joystick / HOTAS** bindings. In SC Crewmate, open **3 Bind in game** and set **Input delay** to **3 seconds** so you have time to switch to the game. Click each control, then select the corresponding game binding during the countdown.

| Default vJoy control | Star Citizen binding |
|---|---|
| X axis | Turret yaw |
| Y axis | Turret pitch and on-foot **Move Forward / Backward** (bind each separately) |
| Button 1 | **Weapon Preset - Fire** |

The gunner uses **5** to target or cycle the nearest hostile and **C** to recenter the turret. If your game bindings differ, change the outputs under **2 Map controls** and select **Save mapping**.

## During play

- **Left Arrow** toggles the gunner while the game has focus. Keep the game window visible so the gunner can read the HUD.
- **Up Arrow** toggles auto-walk while the game has focus and the gunner is off. Press **W**, **A**, **S**, or **D** to stop walking.
- **Stop all controls** on the **1 Hotkeys** page turns off both the gunner and auto-walk.

## Known issues

- **Very large ships at close range.** The gunner uses the four corners of the targeting box to locate the ship. At very close range, those corners can fall outside the HUD, and the gunner loses track of the ship and fails to fire.
- **Target choice needs supervision.** The gunner can select a capital ship when you want it to engage a fighter. Monitor its target and switch targets manually when needed.

## Development

Build on Windows with the .NET 11 SDK. The test filter skips tests that require local HUD captures.

```powershell
dotnet build ScCrewmate.slnx
dotnet test ScCrewmate.slnx --filter "Category!=Fixtures"
```

For diagnostic recordings, use `crewmate-debug.exe`. [Turret tracking and diagnostics](docs/turret.md)

SC Crewmate is unaffiliated with Cloud Imperium Games. The code uses the [MIT license](LICENSE). The bundled HUD model uses [AGPL-3.0](src/ScCrewmate.Agent/models/LICENSE-AGPL-3.0.txt).
