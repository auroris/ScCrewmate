# ScCrewmate

ScCrewmate is a Star Citizen assistant for a two-PC multibox setup. An alt account sits in a
ship's turret on the alt PC, and ScCrewmate works that turret and repeats selected keys from
the main PC. It reads the game screen and sends ordinary keyboard and mouse input.

ScCrewmate is a personal project and is unaffiliated with Cloud Imperium Games.

## Status

Two console programs list their features and switch them on and off. A feature marked
`(planned)` toggles in the console and has no behaviour yet; the [plan](docs/plan.md) gives
the order.

| Program | Runs on | Working | Planned |
|---|---|---|---|
| `sc-remote` | Main PC, beside the keyboard | Up-arrow autorun, sending 5, T and Alt+T to the alt PC, the attention button | Recording store terminals |
| `sc-agent` | Alt PC, beside the turret client | Pressing 5, T and Alt+T when the main PC does, starting and stopping fire on the attention button | Firing on a green targeting brace, following the target reticle, recentering with C, reading position |

The working features pass their unit tests, and both programs start, install the keyboard
listener and exchange datagrams on one PC. They have yet to be tried with the game running.

## Run

Build and test with the .NET 11 SDK:

```bash
dotnet test ScCrewmate.slnx
```

Start the agent on the alt PC. Windows asks once whether `sc-agent` may receive network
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
| `sc-agent` | `--port <number>` | `47815` | UDP port that receives targeting keys. |
| `sc-agent` | `--game-window <patterns>` | `Star Citizen` | The window that must have focus before the agent presses a key. |

A pattern list separates window titles with semicolons. A pattern matches the whole title,
and a leading or trailing `*` matches any text. If the Moonlight window's title lacks the
word "Moonlight", pass its title in `--autorun-windows`.

## Console keys

```text
ScCrewmate agent (alt PC)

  [T] In turret (manual switch)                   YES

  [1] Fire while the targeting brace is green     off  (planned)
  [2] Follow the target reticle                   off  (planned)
  [3] Hold C to recenter when there is no target  off  (planned)
  [4] Repeat 5, T and Alt+T from the main PC      ON  - pressed 3, skipped 0, last untarget
  [5] Read position from the screen               off  (planned)
  [6] Attention button engages or stops fire      ON  - holding fire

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

## Attention button

Mouse button 5 on the main PC tells the alt's turret to start or stop firing. What a press
does depends on what the turret is doing:

| Turret state | A press does |
|---|---|
| Firing | Stops firing. |
| Idle, with a target reticle | Engages: holds the fire button until the next press. |
| Idle, with no target reticle | Nothing. The agent console shows `pressed, no target`. |

Switch the feature on in both consoles. The remote sends a press made in the primary game
window or the Moonlight window, and the press also reaches the game as usual. The agent acts
on it while the turret switch reads `YES`, and shows `FIRING` or `holding fire`. Leaving the
turret, switching the feature off, `K` and `Q` all stop firing.

Engaging holds joystick button 4, so the agent needs `--controls vjoy` and `Fire turret
weapons` bound to that button. Stopping works whichever window has focus on the alt PC;
engaging needs the game window in focus.

The agent cannot see the target reticle yet. Until screen reading is built it treats a
target as always present, so a press on an idle turret always engages.

Validation on 25 November 2026, on the alt PC with the game closed: attention commands sent
over UDP switched vJoy button 4 on and off in turn, commands sent while the turret switch
read `no` left the button released, and `K` released a held button. The mouse listener on
the main PC and firing in the game remain to be tried.

## Virtual joystick

With `--controls vjoy` the agent operates the game through a vJoy virtual joystick, which
the game reads like a physical stick. Joystick buttons stay out of the chat box and leave
the alt's keyboard and mouse free, and the axes will steer the turret when tracking is built.

The agent uses this layout on the vJoy device:

| Control | Game function | Used by |
|---|---|---|
| Button 1 | Target nearest | Targeting keys |
| Button 2 | Target under cursor | Targeting keys |
| Button 3 | Untarget | Targeting keys |
| Button 4 | Fire turret weapons | Attention button, auto-fire (planned) |
| Button 5 | Recenter turret (hold) | Recenter (planned) |
| X axis | Turret yaw | Tracking (planned) |
| Y axis | Turret pitch | Tracking (planned) |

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
