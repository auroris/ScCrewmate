# Plan

This page records where each feature gets its information, how the two programs divide the
work, and the order in which the features are built.

## Feature sources

| Feature | Program | Source | Approach |
|---|---|---|---|
| Fire on a green auto-aim ring | Agent | Screen | Hold vJoy button 1 while the thin ring is bright green. |
| Follow the selected target | Agent | Screen | Turn along the direction arrow, then steer toward the center of the target brackets. |
| Recenter the idle turret | Agent | Keyboard, mouse and gunner output | Hold C for five seconds after each minute without operator input, steering or firing. |
| Acquire nearest hostile | Agent | Screen | Tap 5 after one second without a selected contact, then retry at most once every five seconds. |
| Walk forward | Agent | Local keyboard | Up Arrow toggles positive vJoy Y while on foot. |
| Toggle gunner | Agent | Local keyboard | Left Arrow enables or disables tracking, green-ring firing and unreachable-target cycling together. The operator selects the target in the game. |
| Cycle unreachable targets | Agent | Screen and gunner output | Tap 5 for the next hostile after sustained traverse-limit bars or a stuck slew. |
| Diagnostic clip | SC Crewmate (Debug build) | Local keyboard | By default, Right Arrow records 10 seconds of raw frames and per-frame detail. |
| Turret gate | Agent | Manual switch, later telemetry | Turret features act only while the alt sits in a turret. |
| Position | Agent | Screen | Read the coordinates from the debug overlay, or send `/showlocation` and read the clipboard. Confirm which works on the current build first. |
| Store terminals | Not yet assigned | Screen | Recognise the item and price text on a terminal and store it in SQLite. |

## Turret steering

The agent steers the turret through a vJoy virtual joystick: the X axis is yaw and the Y axis
is pitch. A stick position sets a turn rate, the agent always knows the position it set, and
centring the stick stops the turret. The arrow provides a bearing. Once brackets are visible,
the distance from their center to the moving sight sets the strength of the correction.
The agent checks red and white marker geometry separately at both observed HUD sizes.
It excludes the white sight and its ammunition readouts from white-arrow recognition.
The last two measured positions give a one-frame forecast. With the nameplate hidden,
the selected-contact panel and four matching corners on consecutive captures can
establish the ship's position. The same four corners can continue an acquired track.
A matching nameplate supports up to 150 ms of prediction when the box is obscured. The agent holds its applied turn
when aligned. With no position cue, production holds through a green solution and
150 ms afterward, then eases to neutral over 200 ms. Debug centers immediately.
Capture timestamps and paired loss screenshots record the HUD evidence in both modes.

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

The agent runs on the alt PC, where it listens for the local arrow keys, captures the
game window and feeds vJoy. It needs nothing from the main PC. The earlier main-PC remote,
its keyboard autorun and its UDP link to the agent were removed.

The agent builds its feature list on `ScCrewmate.Core`. A feature implementation
subscribes to `FeatureSet.ActiveChanged` and starts or stops its work when the event fires.
The event covers the user's switch and the turret gate together.

`ISeatGate` supplies the turret state. `ManualSeatGate` is set by Left Arrow and by the
console's `T` switch. A telemetry-backed gate replaces it when the service is reachable.

## Milestones

1. **Console and feature switches.** Done: both programs list and toggle their features.
2. **Local input.** Agent uses Up Arrow for walking, Left Arrow for the gunner and Right
   Arrow for diagnostic clips. The on-foot Y binding was confirmed in game.
3. **Auto-fire.** Implemented with window capture and a bright-green circumference check.
   The supplied HUD screenshots exercise the firing decision.
4. **Tracking and recenter.** A live steering-only trial followed a moving ship's direction
   arrow until its target brackets appeared. The turret sight shifts under stick input,
   while the direction marker stays around screen center. The idle timer now operates the C recenter binding.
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

`ScCrewmate.Telemetry` is written to read the service's schema from `Bin64\StarCitizen.exe`
and decode messages to JSON by field name, so new fields would appear without a code change.
It is covered by tests against synthetic descriptors only. It has never been run against a
game executable or a live stream, nothing outside the tests references it, and it has no
gRPC client yet.

Useful additions once the service is reachable: alerts when the alt's hunger, thirst, oxygen
or health runs low, and switching features off on a seat-leave event.

## Account risk

Automated firing and tracking on an account that plays largely unattended may breach the
game's terms of service. Cloud Imperium Games has published no ruling on multiboxing, key
repeating or this kind of automation. SC Crewmate uses plain screen capture and standard
input, and makes no attempt to conceal itself from anti-cheat software.
