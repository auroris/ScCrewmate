# ScCrewmate

ScCrewmate is a Star Citizen assistant for a two-PC multibox setup. An alt account sits in a
ship's turret on the alt PC, and ScCrewmate works that turret and repeats selected keys from
the main PC. It reads the game screen and uses vJoy for turret steering and firing.

ScCrewmate is a personal project and is unaffiliated with Cloud Imperium Games.

## Status

Two console programs list their features and switch them on and off. A feature marked
`(planned)` toggles in the console and has no behaviour yet; the [plan](docs/plan.md) gives
the order.

| Program | Runs on | Working | Planned |
|---|---|---|---|
| `sc-remote` | Main PC, beside the keyboard | Up-arrow autorun, sending 5, T and Alt+T to the alt PC, the attention button | Recording store terminals |
| `sc-agent` | Alt PC, beside the turret client | Following a selected target, firing on a bright green auto-aim ring, attention button, key repeating | Recentering with C, reading position |

The working features pass their unit tests, and both programs start, install the keyboard
listener and exchange datagrams on one PC. HUD recognition is tested against turret screenshots.

## Run

Build and test with the .NET 11 SDK:

```bash
dotnet test ScCrewmate.slnx
```

The Windows .NET 11 SDK includes the Windows Desktop Runtime that the agent uses to
encode PNG screenshots. Start the agent on the alt PC. Windows asks once whether `sc-agent` may receive network
traffic; allow it on the private network.

```bash
dotnet run --project src/ScCrewmate.Agent
```

Start the remote on the main PC, naming the alt PC:

```bash
dotnet run --project src/ScCrewmate.Remote -- --agent ALTPC
```

| Program | Option | Default | Purpose |
|---|---|---|---|
| `sc-remote` | `--agent <name or address>[:port]` | none | The alt PC that receives targeting keys. |
| `sc-remote` | `--autorun-windows <patterns>` | `Star Citizen;*Moonlight*` | Windows in which up arrow starts autorun. |
| `sc-remote` | `--game-window <patterns>` | `Star Citizen` | The primary game window whose targeting keys are sent. |
| `sc-remote` | `--attention-button <number>` | `5` | The mouse button that calls the alt's attention. 4 and 5 are the side buttons. |
| `sc-agent` | `--controls keyboard` or `vjoy` | `keyboard` | How the agent operates the game. See [Virtual joystick](#virtual-joystick). |
| `sc-agent` | `--vjoy-device <number>` | `1` | The vJoy device to feed. |
| `sc-agent` | `--bind` | off | Runs the binding helper in place of the console. |
| `sc-agent` | `--debug` | off | Centers the stick on the first frame with no position cue. |
| `sc-agent` | `--target-color auto`, `red` or `white` | `auto` | Restricts tracking to the specified color when you know the selected contact's marker. |
| `sc-agent` | `--port <number>` | `47815` | UDP port that receives targeting keys. |
| `sc-agent` | `--game-window <patterns>` | `Star Citizen` | The window that must have focus before the agent presses a key. |

A pattern list separates window titles with semicolons. A pattern matches the whole title,
and a leading or trailing `*` matches any text. If the Moonlight window's title lacks the
word "Moonlight", pass its title in `--autorun-windows`.

## Console keys

```text
ScCrewmate agent (alt PC)

  [T] In turret (manual switch)                   YES

  [1] Fire while the auto-aim ring is green       ON  - holding fire
  [2] Follow the selected target                   ON  - following arrow
  [3] Hold C to recenter when there is no target  off  (planned)
  [4] Repeat 5, T and Alt+T from the main PC      off
  [5] Read position from the screen               off  (planned)
  [6] Attention button engages or stops the turret off

  [K] Turn everything off    [Q] Quit
```

| Key | Action |
|---|---|
| A feature's number | Switches that feature on or off. |
| `T` | Sets whether the alt sits in a turret. Turret features act only while this reads `YES`. |
| `K` | Switches every feature off. |
| `Q` | Switches every feature off and exits. |

Every feature starts off. A turret feature that is switched on while `T` reads `no` shows
`on, waiting for turret` and starts acting when `T` changes to `YES`.

The `T` switch stands in for the game's telemetry service. Star Citizen 5.0 reports the
current seat through that service, and the agent will read it there once 5.0 reaches the
LIVE channel.

## Autorun

With `Up arrow toggles holding W` on, pressing up arrow in a game or Moonlight window holds
W, and the console shows `holding W`. The hold ends when you:

- press up arrow again,
- tap W or press S,
- move focus to another window, or
- switch the feature off.

The up arrow press also reaches the game as usual.

While the chat box is open in that window, up arrow, W and S belong to chat and the hold
continues. Typing a "w" lifts the key, so the remote presses W again 150 ms after chat
closes. See [Chat](#chat) for how the remote follows the chat box.

## Targeting keys

With the feature on in both consoles, the remote watches the primary game window for three
keys and the agent taps the same key on the alt PC, or the matching joystick button with
`--controls vjoy`:

| Key on the main PC | Game action |
|---|---|
| `5` | Target nearest |
| `T` | Target under cursor |
| `Alt+T` | Untarget |

The remote sends a key once per press and skips combinations with Shift or Ctrl. The agent
presses a key only while its feature is active, which requires the turret switch, and the
alt's game window has focus. Other requests count as `skipped` in the agent console.

The remote holds the targeting keys back while the chat box is open in the primary game
window, and its console shows `chat open, keys held back`. See [Chat](#chat).

The agent accepts four named commands over UDP and nothing else: the three targeting keys
and the attention button. Traffic on that port can do only what those commands do, and only
while the matching feature is switched on in the agent console.

## Turret gunner

The gunner uses the installed LIVE build's default Joystick / HOTAS bindings on the alt PC.
X controls turret yaw, Y controls pitch, and button 1 is **Vehicles - Weapons → Weapon Preset - Fire**.
Start the agent from the repository root with the [virtual joystick](#virtual-joystick).

```powershell
dotnet run --project src/ScCrewmate.Agent -- --controls vjoy
```

For a steering-only run, press `T` in the agent console to mark the alt as seated, then
press `2` for tracking. Leave auto-fire (`1`), key repeating (`4`) and attention (`6`) off.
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
cue disappears. Losing game focus, pausing, or switching tracking off centers the axes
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
immediately. Switching away from the game releases the button and centers the stick.
`K` switches everything off.

The HUD regression images cover three arrow directions, close and distant targets,
cleared targets, rolled ship boxes, and nameplates obscured by the sight or gun-count display.
The agent reads the focused game window through Windows Graphics Capture, the method OBS
labels “Windows 10 (1903 and up).” It crops the window to its client area, uses the newest
available frame, and timestamps it with the compositor's capture time. A 1080p client is
read at native resolution. Other client heights are scaled to 1080p for the HUD reader.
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
the last tracked capture and the first missed capture. Look up those frame numbers in
the CSV for their timestamps and stick positions. A continuous loss produces one pair,
including when production is still holding its last turn.

## Attention button

If enabled on both PCs, mouse button 5 on the main PC can engage a manually selected target
or pause the gunner. An engagement uses the same tracking and green-ring checks as the
automatic switches. Pressing the button during an engagement or while auto-fire has a
target releases fire and centers the stick. A further press with a selected target resumes.
Losing the target ends a button-initiated engagement. The automatic switches continue
waiting for the next manual selection.

## Virtual joystick

With `--controls vjoy` the agent operates the game through a vJoy virtual joystick, which
the game reads like a physical stick. Joystick buttons stay out of the chat box and leave
the alt's keyboard and mouse free. The axes steer the turret.

The agent uses this layout on the vJoy device:

| Control | Game function | Used by |
|---|---|---|
| Button 1 | Vehicles - Weapons → Weapon Preset - Fire | Attention button, auto-fire |
| Button 2 | Target under cursor | Targeting keys |
| Button 3 | Untarget | Targeting keys |
| Button 4 | Target nearest | Optional targeting-key repeat |
| Button 5 | Recenter turret (hold) | Recenter (planned) |
| X axis | Turret yaw | Tracking |
| Y axis | Turret pitch | Tracking |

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
