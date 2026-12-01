# Star Citizen Crewmate

Star Citizen Crewmate operates a Star Citizen turret on a second Windows PC while you fly on your main PC. The gunner reads the turret HUD, aims at the selected ship, and fires when the sight ring turns green.

## Set up the second PC

1. Install the [.NET 11 Desktop Runtime for Windows x64](https://dotnet.microsoft.com/en-us/download/dotnet/11.0), extract the entire [Windows x64 ZIP](https://github.com/auroris/StarCitizen.Crewmate/releases), and run `crewmate.exe`.
2. For mouse and keyboard play, start Star Citizen and keep it focused. Star Citizen Crewmate uses relative mouse movement when either turret axis is unavailable. With default bindings, an unavailable fire button falls back to left mouse and an unavailable walking axis falls back to **W**. Available joystick controls and configured keyboard bindings still work.
3. For joystick play, click **Enable vJoy** before starting Star Citizen. Approve the Windows elevation prompt. On first use this launches the bundled, signed [vJoy 2.2.2.0 installer](https://github.com/BrunnerInnovation/vJoy/releases/tag/v2.2.2.0). If the device is installed and disabled, this enables it. Star Citizen discovers joystick devices at startup.
4. In **Configure vJoy**, enable X, Y and button 1 on an unused joystick number. Star Citizen Crewmate uses your saved number or defaults to 1. **Change device…** selects another. Open Star Citizen’s advanced **Joystick / HOTAS** bindings. In Star Citizen Crewmate, open **3 Bind in game**, set **Input delay** to **3 seconds**, click the control, then select the corresponding game binding during the countdown.

After playing, **Disable vJoy** requests elevation to turn off the Windows device for all applications. The signed package stays installed. Changing devices stops active controls. Use the hotkeys to start them again.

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
dotnet build StarCitizen.Crewmate.slnx
dotnet test StarCitizen.Crewmate.slnx --filter "Category!=Fixtures"
```

Star Citizen Crewmate is unaffiliated with Cloud Imperium Games. The code uses the [MIT license](LICENSE). The bundled HUD model uses [AGPL-3.0](src/StarCitizen.Crewmate.Agent/models/LICENSE-AGPL-3.0.txt).
