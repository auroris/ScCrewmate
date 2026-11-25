# Plan

This page records where each feature gets its information, how the two programs divide the
work, and the order in which the features are built.

## Feature sources

| Feature | Program | Source | Approach |
|---|---|---|---|
| Fire while the targeting brace is green | Agent | Screen | Sample the brace colour. Hold the left mouse button while it is green and release it otherwise. |
| Follow the target reticle | Agent | Screen | Find the target pip and steer toward it. The turret's aim-assist circle is generous, so the loop only needs to bring the pip inside the circle. The green brace confirms it. See [Turret steering](#turret-steering). |
| Recenter when there is no target | Agent | Screen | Hold C, the game's `Recenter Turret (Hold)` binding, until the view stops moving, detected by comparing frames, with a timeout. |
| Repeat 5, T and Alt+T | Remote to agent | Keyboard | The remote watches for target nearest (5), target under cursor (T) and untarget (Alt+T) while the primary game has focus. The agent presses the same key. |
| Up-arrow autorun | Remote | Keyboard | Up arrow starts holding W in the focused window. A second press releases it. |
| Attention button | Remote to agent | Mouse, later screen | Mouse button 5 on the main PC stops a firing turret, or engages when the turret is idle and the HUD shows a target reticle. The agent assumes a target until screen reading exists. Once auto-fire and tracking are built, engaging starts them and stopping holds fire. |
| Turret gate | Agent | Manual switch, later telemetry | Turret features act only while the alt sits in a turret. |
| Position | Agent or remote | Screen | Read the coordinates from the debug overlay, or send `/showlocation` and read the clipboard. Confirm which works on the current build first. |
| Store terminals | Remote | Screen | Recognise the item and price text on a terminal and store it in SQLite. |

## Turret steering

The agent steers the turret through a vJoy virtual joystick: the X axis is yaw and the Y axis
is pitch. A stick position sets a turn rate, the agent always knows the position it set, and
centring the stick stops the turret. The tracking loop sets each axis in proportion to the
pip's distance from the crosshair. Fire and recenter are joystick buttons. The README lists
the full layout and the one-time binding steps.

### Turret mouse modes

Mouse steering is the fallback if the joystick axes prove unsuitable. The game steers a
turret from the mouse in one of three modes. The 4.10 keybinding list has
a binding that cycles them and one binding that sets each mode directly.

| Mode | Mouse meaning | What the tracking loop does |
|---|---|---|
| VJoy Dragging (default) | The mouse's offset from the screen centre sets the turn rate, up to the turret's maximum. The turret keeps turning until the offset returns to zero. | Commands an offset in proportion to the pip's distance from the crosshair. The agent has to know the current offset, so it keeps a running total of the movement it sent and corrects it from the VJoy indicator on the HUD. |
| Relative Dragging | Mouse movement turns the turret by a matching angle, and the turret stops when the mouse stops. | Sends movement in proportion to the pip's distance from the crosshair each frame. No offset to keep track of. |
| Pointer | To be checked in game. | To be decided. |

Relative Dragging gives the simpler and steadier loop. Binding `Turret Mouse Mode - Relative
Dragging` to a key lets the agent put the turret in a known mode when tracking starts.
In VJoy mode a leftover offset keeps the turret turning after the target is gone, which is
what the recenter feature clears.

Related bindings that affect the loop: `Turret Gyro Stabilization (Toggle)`, the turret speed
limiter, `Turret E.S.P.`, and `VJoy - Show / Hide (Toggle)` for the HUD indicator.

## Architecture

The agent runs on the alt PC, where it captures the game window at full quality and sends
input with the lowest delay. The remote runs on the main PC, where the keyboard is. The
remote sends named targeting commands to the agent as UDP datagrams on port 47815, which sits
below the ports Sunshine uses (47984 to 48010). Moonlight continues to show the alt PC's
screen and carries no ScCrewmate traffic.

Both programs build their feature list on `ScCrewmate.Core`. A feature implementation
subscribes to `FeatureSet.ActiveChanged` and starts or stops its work when the event fires.
The event covers the user's switch and the turret gate together.

`ISeatGate` supplies the turret state. `ManualSeatGate` is the console's `T` switch. A
telemetry-backed gate replaces it when the service is reachable.

## Milestones

1. **Console and feature switches.** Done: both programs list and toggle their features.
2. **Input and link.** Done in code and unit tests: up-arrow autorun on the remote, the UDP
   link from remote to agent, and the targeting-key repeat. Still to do: try them with the
   game running on both PCs, and confirm the Moonlight window passes the up arrow and the
   held W. The agent can also press targeting through vJoy buttons, and Windows reads the
   vJoy device moving. Still to do: bind the vJoy controls in the game with the binding
   helper and try targeting through them.
3. **Auto-fire.** Window capture on the agent and brace colour detection. This needs
   screenshots of the turret HUD with the brace green and not green, at the alt's resolution.
4. **Tracking and recenter.** Pip detection and the mouse control loop.
5. **Screen reading.** Store terminals, then position.
6. **Telemetry.** Replace the manual turret switch and add alerts, once 5.0 is LIVE.

## Telemetry in 5.0

Star Citizen 5.0 adds a local gRPC service, `sc.game.telemetry.v1.GameTelemetryService`.
The details below come from community projects that examined 5.0 PTU builds. Cloud Imperium
Games has published no documentation, so confirm each item on the installed build.

| Item | Reported value |
|---|---|
| Enable | `server.game.telemetry.enabled=1` in `StarCitizen\<channel>\user.cfg` |
| Address | `127.0.0.1:2942`, cleartext HTTP/2, no authentication |
| Stream | `TelemetryStream`, about 17 to 20 frames per second, starting when the character spawns |
| Seat | `actor.state.locomotion`, `crew_role` (pilot, gunner, crew) and `seat_name`, plus seat enter and leave events |
| Vehicle | Name, class, hull, shields, fuel, power switches, flight settings, heading, altitude, speed |
| Weapons | Name, powered, ready to fire, countermeasure counts |
| Actions | `ListTriggerableActions` and `TriggerGameAction` with an allowlist of about 110 actions: power, doors, locks, landing gear, master mode, light amplification, remote turret entry, emotes |

The stream carries no target, lock, turret angle, position vector, shop or inventory data,
and the action list has no weapon fire or targeting entries. Those features stay on screen
reading and keyboard input.

`ScCrewmate.Telemetry` already reads the service's schema from `Bin64\StarCitizen.exe` and
decodes messages to JSON by field name, so new fields appear without a code change. It is
covered by tests against synthetic descriptors. It has yet to be run against a game
executable or a live stream.

Useful additions once the service is reachable: alerts when the alt's hunger, thirst, oxygen
or health runs low, and switching features off on a seat-leave event.

## Account risk

Automated firing and tracking on an account that plays largely unattended may breach the
game's terms of service. Cloud Imperium Games has published no ruling on multiboxing, key
repeating or this kind of automation. ScCrewmate uses plain screen capture and standard
input, and makes no attempt to conceal itself from anti-cheat software.
