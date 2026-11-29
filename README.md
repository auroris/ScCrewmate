# ScCrewmate

ScCrewmate is a Star Citizen assistant for a two-PC multibox setup. An alt account sits in a
ship's turret on the alt PC. Agent reads that client's HUD and uses vJoy to steer and fire.
Its walking and gunner hotkeys run locally on the alt.

ScCrewmate is a personal project and is unaffiliated with Cloud Imperium Games.

## Status

Two console programs list their features and switch them on and off. A feature marked
`(planned)` toggles in the console and has no behaviour yet; the [plan](docs/plan.md) gives
the order.

| Program | Runs on | Working | Planned |
|---|---|---|---|
| `sc-remote` | Main PC, beside the keyboard | Up-arrow autorun | Recording store terminals |
| `sc-agent` | Alt PC, beside the turret client | Local walking toggle, hostile acquisition, tracking, green-ring firing and idle recentering | Reading position |

Agent's UDP receiver is disabled. Select or clear targets directly in the game with your keyboard and mouse.

## Run

Build and test with the .NET 11 SDK:

```bash
dotnet test ScCrewmate.slnx
```

The Windows .NET 11 SDK includes the Windows Desktop Runtime that the agent uses to
encode PNG screenshots. Start the agent on the alt PC.

```bash
dotnet run --project src/ScCrewmate.Agent
```

For the separate keyboard autorun on the main PC, start the optional remote:

```bash
dotnet run --project src/ScCrewmate.Remote
```

| Program | Option | Default | Purpose |
|---|---|---|---|
| `sc-remote` | `--autorun-windows <patterns>` | `Star Citizen;*Moonlight*` | Windows in which up arrow starts autorun. |
| `sc-remote` | `--game-window <patterns>` | `Star Citizen` | The primary game window for chat tracking. |
| `sc-agent` | `--controls vjoy` | `vjoy` | Agent uses the virtual joystick for both walking and turret controls. |
| `sc-agent` | `--vjoy-device <number>` | `1` | The vJoy device to feed. |
| `sc-agent` | `--bind` | off | Runs the binding helper in place of the console. |
| `sc-agent` | `--debug` | off | Centers the stick on the first frame with no position cue. |
| `sc-agent` | `--target-color red`, `white` or `auto` | `red` | Tracks the specified marker color. Use `auto` to accept either color. |
| `sc-agent` | `--game-window <patterns>` | `Star Citizen` | The game window where Agent accepts the local arrow hotkeys and reads the HUD. |

A pattern list separates window titles with semicolons. A pattern matches the whole title,
and a leading or trailing `*` matches any text. If the Moonlight window's title lacks the
word "Moonlight", pass its title in `--autorun-windows`.

## Agent controls

With Star Citizen focused on the alt, press **Up Arrow** on foot to hold vJoy Y at full positive. Press Up Arrow again or press **W**, **A**, **S**, or **D** during gameplay to center Y and stop autorun. While chat is open, typing those letters leaves Y held. After **Enter** sends the message or **Escape** dismisses it, the first movement key centers Y. Bind the on-foot Joystick / HOTAS action **Move Forward / Backward** to Y. The binding helper can pulse the Y axis while assigning it.

Autorun continues while Star Citizen is open, including when you switch windows or minimize the game. Closing the game releases the walking axis. The movement hotkeys require game focus.

Press **Left Arrow** in the turret to enable tracking and green-ring firing together. A second press disables both and releases the stick and trigger. Switching to the gunner releases any walking hold. Up Arrow is ignored while the turret is active. Holding either arrow counts as one press. Both arrow keys pass through to the game.

While the gunner is on, Agent taps the keyboard **5** key (target nearest hostile) after one second with no contact on the turret HUD. Automatic taps are at least five seconds apart, including after a brief reacquisition. A visible contact panel, target marker or green ring preserves the selection. An unreadable HUD or a sustained capture gap restarts the one-second observation.

After one minute without keyboard input, mouse input, turret steering or firing, Agent holds **C** for five seconds to recenter. It repeats once per minute while idle. New control input ends the hold immediately. Agent's own `5` taps and `C` holds are excluded from the idle timer. Opening chat, switching away from the game or turning the gunner off releases the keys and resets both timers.

The console retains the individual switches for testing.

| Console key | Action |
|---|---|
| `T` | Set the turret seat manually. Left Arrow handles this switch during normal play. |
| `1` | Toggle green-ring firing. |
| `2` | Toggle tracking. |
| `K` | Release walking and switch every feature off. |
| `Q` | Release controls and exit. |

## Autorun

On the main PC, with the remote's `Up arrow toggles holding W` enabled, pressing up arrow in a game or Moonlight window holds
W, and the console shows `holding W`. The hold ends when you:

- press up arrow again,
- tap W or press S,
- move focus to another window, or
- switch the feature off.

The up arrow press also reaches the game as usual.

While the chat box is open in that window, up arrow, W and S belong to chat and the hold
continues. Typing a "w" lifts the key, so the remote presses W again 150 ms after chat
closes. See [Chat](#chat) for how the remote follows the chat box.

## Turret gunner

The gunner uses the installed LIVE build's default Joystick / HOTAS bindings on the alt PC.
X controls turret yaw, Y controls pitch, and button 1 is **Vehicles - Weapons → Weapon Preset - Fire**.
Start the agent from the repository root with the [virtual joystick](#virtual-joystick).

```powershell
dotnet run --project src/ScCrewmate.Agent -- --controls vjoy
```

For a steering-only run, press `T` in the agent console to mark the alt as seated, then
press `2` for tracking. Leave auto-fire (`1`) off.
Return focus to the game and select a target there. These controls work with the agent alone.

The agent follows the selected target's red or white direction arrow for a distant bearing.
It recognizes the standard and enlarged turret sights automatically, including the larger
white Starfarer sight. Logged pixel offsets refer to the full game screenshot at either size.
The direction marker is a 3D pyramid over a box. It shows the selected ship's
bearing relative to the turret. The two shapes can touch in projection as that
bearing changes. Once it confirms a bearing, the gunner compares the appearance of both
parts in a narrow arc on the next capture. A new bearing still needs two agreeing
captures. With the selected-contact panel visible, it also recognizes the compact
red silhouette when the pyramid overlaps the box. Steering uses the marker's
position around the ring. On the Starfarer,
it can read the red pointer where it crosses the white ammunition count. A change of
marker color in automatic mode needs either a named four-corner box or two
consecutive position cues of the new color in the same area. The visible ship box and matching nameplate take
priority over an arrow. When the selected target
is on screen, the brackets or rotating four-corner box give its position. The gunner
uses the last two measured positions to look one capture ahead, up to 50 ms. It eases
the stick as the ship approaches the sight and holds the applied turn when aligned.
The nameplate is optional for every ship. To acquire a ship with its nameplate hidden, the
gunner checks the FACTION and VELOCITY labels on the selected-contact panel and
looks for four matching corner glyphs in two consecutive captures. It then follows
the corners by their center and diagonal. When a previously observed nameplate
remains visible and the corners are covered, the gunner can use the label's color,
position and width to guide steering for up to 150 ms after the last measured box.

When the normal reader loses a confirmed ship box, the gunner searches its projected
position for corners in the selected marker color. Two visible corners can locate the
ship if they fit the previous frame's box size and rotation and the two frames together
account for all four corners. This fallback runs for up to 150 ms after the last
regular box measurement. A recovered position appears as `temporal_box=True` in the CSV.

For compact red boxes the reader also checks the visible strokes of the rotating
corner markers. An opposing pair and a third outward-facing corner can locate the
ship above its name and range. The reader checks for letter strokes in both lines.
When searching from the previous position alone, this check requires all four tips.

When every position cue disappears, production holds the last applied turn as long as
the ring stays green and for 150 ms after the first frame where it fades. It then eases
the axes to neutral over 200 ms. A loss without recent green starts the 200 ms decay
immediately. A fresh position cue resumes steering immediately. For visual testing,
start the agent with `--controls vjoy --debug` to center the stick as soon as the last
cue disappears. Minimizing or closing the game, pausing, or switching tracking off centers the axes
immediately in both modes.

The agent reads the thin auto-aim ring on the four-bar sight, the sight with two
curved sides, and the Starfarer's rotated red bars. It checks the ring at the
capture's resolution so the enlarged sight's one-pixel stroke stays visible as
its radius changes from about 91 to 99 pixels. It checks the stroke against the
background on both sides of the ring.
Bright green on the ring indicates a firing solution, including when the
brackets are obscured. With auto-fire enabled (`1`), a green ring presses and holds
joystick button 1. The button stays down through one missed capture after green.
An idle or unreadable ring, or a second consecutive missed capture, releases it
immediately. If a HUD read throws an error, Agent releases the trigger and centers the
stick immediately. A fresh reading can resume steering and firing.
`K` switches everything off.

The HUD regression images cover three arrow directions, close and distant targets,
cleared targets, rolled ship boxes, and nameplates obscured by the sight or gun-count display.
The agent reads the game window through Windows Graphics Capture, the method OBS
labels “Windows 10 (1903 and up).” It crops the window to its client area, uses the newest
available frame, and timestamps it with the compositor's capture time. Steering and firing
continue when another window has focus as long as the game window is visible and unminimized.
A 1080p client is read at native resolution. Other client heights are scaled to 1080p for the HUD reader.
The separate [offline HUD detector experiment](tools/hud_detector/README.md) measures arrow
and bracket recognition on the saved runs.

In the tested LIVE bindings,
positive vJoy X turns right and positive vJoy Y raises the sight. Start with tracking alone
to check steering on your setup.

The vJoy agent displays its CSV path at startup. Running it from a checkout writes
CSVs and screenshots to `captures/runs/` in that checkout. A standalone install
writes to `%LOCALAPPDATA%\ScCrewmate\logs`. Git ignores the local `captures/`
archive. Raw recordings live in `captures/recordings/`, and the HUD tests read
their BMPs directly from `captures/fixtures/`. Copy that folder from the local
archive when setting up a fresh checkout for image regression tests.

Each CSV row
identifies the captured frame with UTC, milliseconds since the log started, and the gap
since the previous capture. Filter `solution_event` for `gained` and `lost` to find
the first captured frame showing each change in the green ring. The change can occur
anywhere between that frame and the previous capture. `initial_on`, `initial_off` and
`gap` mark the boundaries of observation. `bracket_event` tracks box visibility
independently. The log also records the sight position, the measured and predicted aim
offsets in 1080p-scale pixels (positive right and down), the applied vJoy axes (positive
right and up), and the fire-button state. A button release during a capture gap
gets its own row with an empty frame number. `continued_box` identifies four-corner
measurements made without a confirmed nameplate. `panel_confirmed_box` marks positions
corroborated by the selected-contact panel. `marker_color` identifies red and white
position readings. `steering` records tracking, holding
the last turn, decaying, or neutral. The filename identifies the run as debug or
production. Logging works during steering-only runs.

When the HUD goes from a position cue (brackets, nameplate prediction, or direction arrow)
to no cue, the agent saves two full-game PNGs in a folder beside the CSV with the same
base name. `frame-000468-tracked.png` and `frame-000469-lost.png`, for example, show
the last capture with a cue and the first captured image without one. A poll that
receives no image preserves the last tracked capture. Turning off the gunner or
stopping capture clears it. Look up those frame numbers in
the CSV for their timestamps and stick positions. A continuous loss produces one pair,
including when production is still holding its last turn.

Normal runs, continuous raw recording (`--record-raw`), and Right Arrow clips use
the same screenshot rules. If the PNG or continuous raw queue fills, Agent drops
the incoming image and keeps polling. The per-frame diagnostic JSONL reports
cumulative queue rejections in `dropped_pngs` and `dropped_raw_frames`.
The `shot` field names a PNG only when its queue accepted it.

## Virtual joystick

With `--controls vjoy` the agent operates the game through a vJoy virtual joystick, which
the game reads like a physical stick. Joystick buttons stay out of the chat box and leave
the alt's keyboard and mouse free. The axes steer the turret.

The agent uses this layout on the vJoy device:

| Control | Game function | Used by |
|---|---|---|
| Button 1 | Vehicles - Weapons → Weapon Preset - Fire | Auto-fire |
| X axis | Turret yaw | Tracking |
| Y axis | Turret pitch, on-foot Move Forward / Backward | Tracking, walking toggle |

Set it up once on the alt PC:

1. Install the vJoy driver from the
   [BrunnerInnovation vJoy releases](https://github.com/BrunnerInnovation/vJoy/releases/tag/v2.2.2.0),
   the build signed for Windows 10 and 11. Device 1 needs the X and Y axes and at least 5
   buttons, which the default configuration provides. Change a device in the
   `Configure vJoy` program.
2. Start the binding helper:

   ```bash
   dotnet run --project src/ScCrewmate.Agent -- --bind
   ```

3. Type a control's number. The helper counts down 5 seconds, then holds that button, or
   pushes that axis to its end, for 1 second.
4. During the countdown, switch to the game's keybinding screen and select the matching
   function so the game is waiting for input when the control moves.
5. Repeat for each control, then press `Q`.

Then start the agent with the joystick:

```bash
dotnet run --project src/ScCrewmate.Agent -- --controls vjoy
```

The agent reports a missing driver, a device in use by another program, or a device with
too few axes or buttons, and exits.

Validation on 25 November 2026, on the alt PC with the BrunnerInnovation vJoy build (driver
12.55.38.966, listed by Windows as "vJoy Device Driver 2.1.9.1") and Windows 11 build 26300:
the binding helper held button 4 and pushed the X axis, and the Windows joystick API read
both changes back from the vJoy device. The game was closed, so binding in the game and
targeting through the buttons remain to be tried.

## Chat

Enter opens and closes the game's chat box, so the remote follows Enter presses to know when
you are typing. Escape counts as closing chat. Alt+Enter is left out, because it switches
between windowed and full screen.

The remote keeps a separate chat state for each window title. Chat in the primary game
window and chat on the alt, typed through the Moonlight window, are tracked apart.

If the remote's idea of chat ever differs from the game's, switch either remote feature off
and on again. That marks chat closed in every window.

## Layout

| Path | Contents |
|---|---|
| `src/ScCrewmate.Core` | Features, the turret gate, the text console, and the autorun and targeting-key logic. |
| `src/ScCrewmate.Windows` | The keyboard listener, key sender, vJoy feeder and focused-window reader. |
| `src/ScCrewmate.Agent` | `sc-agent`, the alt PC program. |
| `src/ScCrewmate.Remote` | `sc-remote`, the main PC program. |
| `src/ScCrewmate.Telemetry` | Schema reader and message decoder for the 5.0 telemetry service. Parked until 5.0 is LIVE. |
| `tests/ScCrewmate.Tests` | xUnit tests for the projects above. |
| `docs/plan.md` | Feature sources, architecture and milestones. |
