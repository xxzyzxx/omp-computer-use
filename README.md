# Windows Computer-Use MCP

An MCP (Model Context Protocol) server that lets an AI agent operate native Windows
desktop applications — through UI Automation refs, not pixel guessing — behind a
server-side safety layer designed for an agent that runs mostly unattended.

Fork of [shanselman/FlaUI-MCP](https://github.com/shanselman/FlaUI-MCP), which applied
the Playwright snapshot/ref pattern to Windows; this fork turns it into a full
computer-use surface (refs + set-of-marks screenshots + batch + safety gates) built
for the [OMP](https://github.com/can1357/oh-my-pi) harness.

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)

## How it works

```
Agent (main model) ── stdio MCP ──► FlaUI.Mcp.exe (.NET 8, FlaUI 5)
  snapshot → click ref → verify        │ UIA3 / UIA2 trees, refs w1e5
                                       │ PNG/JPEG screenshots + numbered marks
                                       │ SafetyGate: grants, kill switch, overlay,
                                       │   user-input yield, confirm dialogs, audit
                                       ▼
                                    Windows desktop (physical pixels inside)
```

There is **no second model**: the server does no perception of its own. The main model
reads the UIA tree and the screenshots and decides everything. Coordinates you send
are image pixels; the server maps them to physical pixels.

## Install (OMP)

Requires Windows 10/11 and the [.NET 8 SDK](https://dotnet.microsoft.com/download) to
publish (the output itself is self-contained).

```powershell
# from the repo root; publishes self-contained to publish/win-x64
./scripts/install-omp.ps1 -Publish

# enable YOLO / allow-all for an already published install (adds the --yolo flag)
./scripts/install-omp.ps1 -Yolo
```

The script merges the `windows` entry into `~/.omp/agent/mcp.json` (preserving other
servers), copies the skill to `~/.omp/agent/skills/windows-computer-use/SKILL.md` and
the kill-switch extension to `~/.omp/agent/extensions/windows-computer-use.ts`.
Restart OMP after the first install so the skill and extension load; `/mcp list`
confirms the server. Later MCP-only changes can use `/mcp reload`. Tools register as
`mcp__windows_snapshot`, `mcp__windows_click`, … and `xd://mcp__windows_*` devices.

YOLO can equally be a config setting: put `"yolo": true` in
`%LOCALAPPDATA%\WindowsComputerUse\config.json` and reload MCP. With either form no
access or confirmation dialog is ever shown. To return to normal mode, set the config
value back to `false`, re-run the installer without `-Yolo` (removes the CLI flag),
and clear `WINDOWS_MCP_YOLO` if it is set.

### Manual mcp.json

See [`harness/omp/mcp.example.json`](harness/omp/mcp.example.json):

```json
{
  "$schema": "https://raw.githubusercontent.com/can1357/oh-my-pi/main/packages/coding-agent/src/config/mcp-schema.json",
  "mcpServers": {
    "windows": {
      "type": "stdio",
      "command": "C:\\path\\to\\publish\\win-x64\\FlaUI.Mcp.exe",
      "args": [],
      "timeout": 200000
    }
  }
}
```

### Publishing by hand

```powershell
./scripts/publish.ps1            # win-x64
./scripts/publish.ps1 -Arm64     # win-arm64
```

## Tool reference

All tools are namespaced `windows_*` in the `windows` server. `window` specs accepted
by most tools: omitted = foreground, `w3` = window handle, `pid:1234`, a title
substring, or a process name. Targeting order everywhere: `ref` → `mark` → `x,y`
(+ optional `image_id`).

| Tool | Purpose | Key params |
|---|---|---|
| `windows_list_windows` | Top-level windows: handle, pid, process, title, monitor, rect; also the taskbar as `(taskbar)` and any open classic popup menu as `(popup menu)`. Ungated. | — |
| `windows_snapshot` | Pruned UIA tree with refs `w1e5`, roles, names, bounds, a generation number for diffing. | `window`, `interactive_only`, `diff_since` |
| `windows_find` | Search element names in a window; returns refs. | `window`, name filter |
| `windows_get_text` | Text content of an element, in an `<untrusted_screen_text>` block. | `ref` |
| `windows_screenshot` | PNG of a window/monitor (or `monitor: "all"`); `marks: true` overlays numbered marks for interactive elements. A game window gives the client area of its newest captured frame, as JPEG by default. Returns `image` mapping with `image_id`. | `window`, `monitor`, `marks`, `format` |
| `windows_zoom` | Magnified crop around a point/region of the latest image; for small or dense areas. JPEG by default for game windows. | `x`, `y`, `image_id`, `window`, `format` |
| `windows_click` | Click via Invoke/Toggle/Selection patterns, else a real click: an eased pointer move (50–150 ms, interruptible) and the press. `count: 0` hovers. Mouse input refuses (`occluded`) when another app's window covers the target; `x,y` refuses (`stale_image`) when its image is out of date. Returns after the window settles, with `screen`; an `x,y` click also returns the `element` it hit. | `ref` \| `mark` \| `x,y`(+`image_id`), `button`, `count`, `settle` |
| `windows_type` | Type text into the focused element (or a ref it focuses first) as layout-independent Unicode input; stops with `focus_changed` if another element takes the focus. `mode: "keys"` uses the layout's virtual keys instead. Returns after the window settles, with `screen`. | `ref`, `text`, `mode`, `submit`, `settle` |
| `windows_fill` | Clear and fill a field. Returns after the window settles, with `screen`. | `ref`, `value`, `settle` |
| `windows_key` (alias `windows_send_keys`) | Key presses/chords to the focused element, e.g. `["Ctrl+S", "Enter"]`. Returns after the window settles, with `screen`. | `chord`, `keys`, `settle` |
| `windows_scroll` | Scroll at a target. Returns after the window settles, with `screen`. | `ref` \| `x,y`, direction/amount, `settle` |
| `windows_drag` | Drag from one target to another. Returns after the destination window settles, with `screen`. | from/to `ref` or `x,y`, `settle` |
| `windows_launch` | Start an app; gated like any action. | `app`, `args` |
| `windows_focus` | Bring a window to the foreground. | `window` |
| `windows_close` | Close a window. | `window` / `ref` |
| `windows_clipboard_read` | Read clipboard text. | — |
| `windows_clipboard_write` | Write clipboard text. | `text` |
| `windows_wait` | Wait for UI quiet (`stable`: no pixel motion and no UIA structure change for 200 ms), an element state, a title or a delay. Not needed after an action, which settles on its own. On a game window `stable` and `changed` watch the picture (optionally a `region`), and `screenshot: true` returns the frame that satisfied the wait. | `window`, `stable`, `changed`, `element`, `title`, `ms`, `timeout_ms`; games: `quiet_ms`, `tolerance`, `region`, `image_id`, `screenshot` |
| `windows_batch` | Run 2+ steps in one call, return a final snapshot diff or screenshot. Steps settle on their own and each entry in `results` carries the step's `screen`; `wait_stable_between: false` runs them with `settle: false`. | `steps`, `wait_stable_between`, `return: "snapshot_diff"\|"screenshot"` |
| `windows_game_status` | Game mode: open game windows (foreground, maximized, responding), which control path applies, exit codes of game processes seen this session. Ungated. | — |
| `windows_game_input` | Game mode: timed hardware-level input sequence for a game window only (scan-code keys, relative mouse motion, buttons, wheel, text, and waits on the picture: `wait_change`, `wait_still`), or a `state` (what should be held now) applied at once under a dead-man limit. `mouse_to` is bound to the frame its x,y came from. `screenshot: true` appends the first frame captured after the sequence or state. | `events` or `state`, `window`, `keep_held`, `screenshot`, `format`, `release_all`, `max_frame_age_ms`, `verify` |
| `windows_request_access` | Ask the human for `view`/`control` on exe names, with a one-line reason; a topmost dialog asks. | `apps`, `tier`, `reason` |
| `windows_list_access` | Current grants and control lock state. | — |
| `windows_release` | Drop grants and the control lock when done. | — |
| `windows_resume` | Clear the user-active pause once the user says go ahead. | — |
| `windows_status` | Server/safety status: mode, kill switch (`hotkeyRegistered`, `killChordHook`, `killSwitchArmed`), held-input watchdog (`inputWatchdog`), grants, audit dir. | — |

## Game mode

Games have no UI Automation tree, usually ignore virtual-key injection, and read the
mouse as relative motion. Game mode is a second control path for exactly those
windows; it is off until you add a profile, and it never applies to any other window.

```jsonc
// %LOCALAPPDATA%\WindowsComputerUse\config.json
"gameProfiles": [
  { "name": "minecraft", "process": "javaw.exe", "windowClass": "^GLFW30$" },
  { "name": "gtnh", "process": "javaw.exe", "title": "^GT: New Horizons", "windowClass": "^SDL_app$" }
]
```

A window is a game window when its process matches and, if given, its `title` and
`windowClass` regexes match; the first matching profile wins. Matching the class
keeps other Java windows (launcher consoles, installers) on the normal path.

The window class comes from the windowing library a particular build ships, not from
the game, so read it from the running window instead of assuming it. Minecraft Java is
always `javaw.exe`, but the class differs: `GLFW30` on the modern builds tested here,
`SDL_app` on GT: New Horizons 2.9.0. When a profile's process matches an open window
but a constraint fails, `windows_game_status` reports `detection:
"candidate_unmatched"` and lists the window under `candidates` with its actual
`windowClass` and the failed conditions; `windows_game_input` refuses it with
`game_profile_mismatch`. Candidates are diagnostics only and never receive game input.

`config.json` is read once at startup. After editing `gameProfiles`, restart the MCP
server (end the `FlaUI.Mcp.exe` process or reload it in the harness) and confirm with
`windows_game_status`; an edit on disk alone changes nothing.

The intended loop, with Minecraft as the example:

1. **Desktop path** — drive the launcher with `windows_snapshot` / `windows_click`
   and start the instance.
2. `windows_game_status` until a game window is listed, then
   `windows_focus { window, state: "maximized" }`.
3. **Game path** — `windows_game_input` for input, `windows_screenshot { window }`
   to look. One call carries a whole timed sequence:

   ```json
   {"events": [
     {"do": "key_down", "key": "w"},
     {"do": "mouse_move", "dx": 400, "dy": 0, "ms": 300},
     {"do": "wait", "ms": 1500},
     {"do": "key_up", "key": "w"},
     {"do": "click", "button": "right"}
   ], "screenshot": true}
   ```

4. When the test is done (or `game_exited` / `windows_game_status` shows the process
   ended, with its `exitCode`), `windows_close` the game if it is still open and go
   back to the desktop path to change the pack and relaunch.

Notes:

- `mouse_move` is **relative** (mouse counts): it turns the camera while the game has
  grabbed the cursor. `mouse_to` is **absolute** in pixels of `image_id` (default the
  latest image): use it in menus and inventories where the cursor is visible, and
  pass `image_id` whenever more than one frame may have been produced since you
  looked. It is bound to that frame: the image pixel becomes a point of the client
  area through the frame's own geometry, and that point goes to the screen through
  the window's client origin now, so a window that moved still gets the click at the
  same place in its client area. Right before the cursor moves it is refused with
  `stale_image` (`data.reason`) when the frame is missing or of another window
  (`unknown_frame`), the client area has another size than when the frame was taken
  (`window_resized`), the frame is older than `max_frame_age_ms` (`frame_too_old`),
  or, with `verify: "patch"`, the picture around the target changed since the frame
  (`pixels_changed_at_target`: the freshness gate's patch comparison on the game
  image, for menus and inventories; in a moving scene it refuses everything, so the
  default is `verify: "geometry"`). Both options can be set per event or once for the
  sequence. A refusal stops the sequence at that event, releases what it holds and
  reports `executed`; the result's `bound` names, per `mouse_to` that ran, the frame
  and its `age_ms`.
- Keys are physical positions sent as scan codes (`w`, `space`, `esc`, `f3`, …). The
  Windows keys are not available.
- Game screenshots are the window's **client area**, taken from a
  Windows.Graphics.Capture session of the game window (`method: "wgc"`, profile
  `capture: "wgc"`, the default). The game does not have to be in front to be looked
  at — another window may cover it — but input still brings it to the front first.
  The session starts with the first screenshot, keeps only the newest frame and stops
  after 5 s without a screenshot (also on the kill switch and when the game closes).
  The result's `frame` block says which frame you got: `age_ms`, and `case`
  `newest`, `after_input` or `newest_after_wait`.
- `screenshot: true` returns the **first frame captured after the sequence ended**
  (at least three display refreshes after it, so a frame the game presented just
  before the end cannot be it); when none arrives within 250 ms — a static screen
  produces none — it returns the newest frame with `case: "newest_after_wait"`.
- When the capture is not available (before Windows 10 2004, or it cannot start, or
  no frame arrives), the screenshot falls back to the client-area screen copy while
  the game is in front (`method: "screen-client"`), then to the ordinary window
  capture; the result's `fallback` says why. `capture: "screen"` always uses the
  screen copy (game in front), `capture: "printwindow"` the ordinary window capture.
- Game images are JPEG (`gameImageFormat`, quality `jpegQuality`); pass
  `format: "png"` for a lossless one. Everything else stays PNG unless asked.
- Exclusive fullscreen is not supported, and an OpenGL game in **borderless full
  screen** may not be capturable at all (see Known limits): use a window, or a
  maximized one.
- Keys still held when a call ends are released unless `keep_held: true`. Held input
  is always released by the kill switch, a tool timeout, the game losing focus, or
  after 60 s.
- **State instead of events** (exactly one per call): `state {keys, buttons, tap,
  look: {dx, dy, ms=100}, ttl_ms=1000}` is what should be held from now on, applied
  at once; the call returns without waiting. It presses what is missing and releases
  what is no longer listed (whoever pressed it), taps `tap` keys and buttons
  (`{"button": "left"}`) for 50 ms without holding them, starts `look` spread over
  `ms` (a look still running is replaced; `look_dropped` reports what it had not
  sent), and arms a dead-man limit: unless another state arrives within `ttl_ms`
  (100..10000) everything is released and the look stops. A model that drives the
  game frame by frame sends `state` + `screenshot: true`, looks at the frame, and
  sends the next complete state; `{}` releases everything. The result reports
  `held`, `pressed`, `released`, `tapped`, `look`, `look_dropped` and
  `expires_in_ms`. An `events` call starts from what a state holds and suspends its
  limit; it releases everything at its end (which ends the state), or with
  `keep_held` leaves it held under the state's `ttl_ms` again. Foreground loss, the
  kill switch, `release_all`, a cancelled call, shutdown, user activity seen by a
  state call, and the input watchdog when the server dies release a state like any
  held input; buttons and taps are refused (`cursor_outside_game`) while the cursor
  is off the game, and a state that would complete the kill-switch chord is refused
  whole.
- All normal gates apply: the game's exe needs a `control` grant, real keyboard or
  mouse-button input pauses the agent, and the kill switch aborts the sequence.
- `windows_snapshot`, refs and marks do not work on a game (no tree). Wait on the
  picture instead of the clock: the events `wait_change {timeout_ms, region?,
  min_change=0.02, since?}` and `wait_still {timeout_ms, quiet_ms=200, region?,
  tolerance=0.005}` return as soon as the region (in pixels of `image_id`, default
  the latest image; default the whole picture) differs from the frame when the wait
  started, or from the screenshot named in `since`, in at least `min_change` of its
  cells, or has had no more than `tolerance` of its cells change between samples
  for `quiet_ms`. A wait that runs out does not stop the sequence; the result's
  `waits` lists each with `satisfied`, `waited_ms`, its last `ratio` and the capture
  `method`. `windows_wait` on a game window takes `stable` (with `quiet_ms`,
  `tolerance`, `region`) and `changed` (`true` or `{region, min_change, since}`),
  and with `screenshot: true` appends the frame that satisfied the wait, or the
  newest one on timeout. The picture is reduced to the 192×120 grid of the settle
  logic over the client area, only the cells of the region, from the newest
  captured frame about every 33 ms (screen copies of the client area every 50 ms
  for `capture: "screen"`, while the game is in front). In an animated 3D scene
  `changed` is satisfied at once and `stable` never: give a region over a HUD
  element or menu panel, or a higher tolerance.
- Injected input can trip anti-cheat. Use this on your own builds and offline or
  private test worlds.

## Game driver

`FlaUI.Mcp.Game.exe` is a second executable for one job: letting a **local** model play a game
window. With the server's game tools a model pays one tool call per step, which in practice is
seconds per step. The driver runs the loop itself: capture a small frame, send it as one new turn
of a session on a local engine, read one short action line, apply it as input, repeat. The loop is
gated by its capture timer: one step per captured frame, `frameIntervalMs` apart (500 by default,
two steps a second; a lower value makes it faster), and while the model waits and the frame shows
no change a step sends no turn.
Two slower sessions run beside that loop on the same engine, each on a connection of its own. The
world model (`worldModelOn`) is shown the frames about once a second and keeps a small JSON state
of the game: what the picture shows, what happened, what it expects. The loop's model is told each
new state with its age and never waits for one. The orientation tier (`orientationOn`) sees no
pictures: every `orientationIntervalS` (60 s), and when the loop falls idle or the run is paused,
it rewrites a summary of the run from the world model's events, says whether the goal still fits
and may replace it. The persona (`personaOn`) is the character's voice: it is silent until the
player speaks to it (`game_say`) or the world model reports something salient, and then answers
in character and may give the character an impulse: another goal for now (until the next
orientation pass) or for good, something to look at, something to remember. Who the character is
comes from `personaBrief`.
The run itself supervises these sessions. It checks the world model's own check of its
predictions against the pixels (a prediction refuted while nothing changed is a miss; three in
a row make the world model look again at once). It shows every orientation pass one picture
with eight frames of the last minute (`montageOn`). After a salient damage or death event the
loop's model answers every frame for `burstTicks` capture ticks, also a still picture, and reads
the event as an `alert:` line. And it reads the engine's `GET /v1/status` every ten seconds
(`governorOn`): while the engine serves requests that are not this run's, frames come at twice
`frameIntervalMs` and the world model rests, until two polls find the engine free of them again.
A model in the harness only supervises: start, goal, say, status, stop.

It needs an engine that speaks the session API (`POST /v1/sessions`, `POST
/v1/sessions/{id}/turns` with `stream: true`, `truncate`, `GET`, `DELETE`) on a kept-open HTTP/1.1
connection, and at least one `gameProfiles` entry. It contains no UI Automation and none of the
desktop tools, and it acts on nothing but a window that matches a game profile.

**Setup.** Publish (`scripts/publish.ps1` writes `publish/win-x64-game`), add the `gameDriver`
section to `config.json` (every key is in `config.example.json`; the least you need is the API key:
`engine.apiKeyFile` or the environment variable `BASALT_API_KEY`), and register the second server
(`harness/omp/mcp.example.json`, server name `windows-game`).

| Tool | Purpose |
|---|---|
| `game_start {window, goal, max_seconds?, max_steps?}` | Start a run on a game window, or resume a paused one. Returns at once. |
| `game_status {wait_ms?, image?}` | State, reason, goal, steps, step times, last actions, notes, tokens, the world model's state and its prediction misses, the orientation tier's summary, what the persona last said and wanted, the bursts, and the governor (`slowed` while others use the engine); waits up to 30 s for a change; `image: true` adds the newest frame. Without a run: the game windows it sees. |
| `game_goal {goal}` | Replace the goal of the running run. |
| `game_say {text}` | Say something to the character as the player would. Returns the persona's `speech`, its `impulse` and what the run did with it, or `queued: true` when the reply takes longer than a turn. Sends no input and does not pause the run. |
| `game_stop {}` | Stop and return the final status. |

From the command line: `FlaUI.Mcp.Game.exe run --window <spec> --goal "<text>" [--max-seconds n]
[--max-steps n] [--engine <url>] [--frame-width n] [--run-dir <path>] [--config <path>]`. It prints
one status line a second; Ctrl+C stops; a line `say <text>` on its standard input is `game_say`,
answered with one `say:` line. Exit codes: 0 done, 1 failed, 2 usage or setup, 3 stopped,
4 kill switch, 5 window gone, 6 max seconds, 7 max steps, 8 engine unavailable, 9 engine
unauthorized, 10 error, 11 driver busy, 12 engine not local.

**What the model writes.** One line per frame, the complete input from now on:

| Line | Meaning |
|---|---|
| `w shift` | Hold these keys and buttons (`lmb rmb mmb`); everything else is released. |
| `w +12 -3` | The same with a look: dx dy in units of `lookUnit` mouse counts. |
| `w tap space` | Hold W, press Space once. |
| `.` / `wait` | The same as before / hold nothing. |
| `click 224 128` (`rclick`, `dclick`, `move`) | Act at a point of the frame this line answers. |
| `done <text>` / `fail <text>` | End the run with that message. |
| `... # note` | A note the run keeps across context segments. |

A line the parser rejects is not applied and is removed from the session; five in a row end the
run. Each run writes `run.jsonl` (one record per step with stage times and tokens, one per turn
of a slow tier) and `summary.json` into a folder under `game-runs` beside `config.json`, the
world model its latest state as `world-state.json`, the orientation tier its summary as
`long-term-summary.json` and the persona its last ten exchanges as `persona-memory.json`; with
`recordEpisode` also `episode.jsonl`, every captured frame as `f-<n>.jpg` and every orientation
pass's montage as `m-<n>.jpg`.

**Safety.** The kill switch works as in the server. A person's key or button press pauses the run;
it resumes after `resumeAfterIdleMs` without one. The driver acts only while the game is in front
and never takes the foreground back. Every action expires after `deadManMs` unless the next one
arrives. The held-input watchdog releases what a dead driver held, also after a kill of its process
tree. The model can never send the Windows keys, Alt+Tab, Alt+Esc, Ctrl+Esc, Alt+F4, Ctrl+Alt+Del,
Print Screen or the kill chord; a profile's `allowKeys` narrows it further, and text is typed only
with `allowText`. Runs are capped by `maxSeconds`. One driver runs per machine. Frames go only to a
loopback engine unless `engine.allowRemote` is true.

**Limits.** How well a model plays is not something this project tests. The first step after a
pause of ten seconds or more takes 200 to 300 ms (the engine side). Another client on the same
engine can double the step time. OpenGL games in borderless full screen cannot be captured (see
Known limits).

## Coordinate model

Inside the server every coordinate is a **physical pixel** (Per-Monitor-DPI-Aware v2;
tested at 300 % scaling). Action `x,y` are **image pixels**, never tree coordinates.
Every image result carries an `image` mapping (`image_id`, size, origin, scale);
window/tree bounds and mapping origins remain physical-pixel metadata. Actions map
the chosen image point back for you. Points outside the frame return `bad_coordinates` with "take a
new screenshot" as the remedy. On multi-monitor setups (e.g. monitor 2 at negative
y), windows carry their monitor id; screenshots never span monitors unless you ask
for `monitor: "all"`.

### Freshness gate (`stale_image`)

An `x,y` is only as good as the image it came from. Before a click, hover, drag or
wheel scroll on an `x,y` target sends anything, the server checks the image and
returns `stale_image` (take a fresh `windows_screenshot`) when:

1. **the user used the mouse or keyboard after the image was captured** (config
   `staleImageOnUserInput`, on by default and also in YOLO mode);
2. **the captured window moved or was resized** since the capture;
3. **the screen changed.** Every image keeps a 64×40 grayscale thumbnail of its
   source. The same area is captured again and compared: stale when the mean
   difference over the whole image is ≥ 12 (of 255), ≥ 24 over the 3×3 cells around
   the target, or ≥ 80 in the target's own cell (`pixels_changed`). On a large
   capture one thumbnail cell is bigger than a small control (60×54 pixels on a
   3840×2160 monitor), so every image also keeps a quarter-scale brightness copy of
   its physical pixels (one byte per 4×4 pixels, 518,400 bytes for 3840×2160), and a
   square of 64 logical pixels around the target (64 px at 100 %, 192 px at 300 %)
   is compared at that scale: stale when 5 % or more of its cells changed by 24 or
   more (`pixels_changed_at_target`). A 24×24 control that changes at 100 % is 36 of
   the 256 cells; a blinking 2×20 px text caret is at most 12, under the limit of 13.
   A drag checks both endpoints.

A window capture (`method: "printwindow"`) shows its window even while another one
covers it, so an `x,y` on such an image belongs to that window: the server brings it
forward before sending input and returns `occluded` if the point stays covered. It
never clicks the window that happens to lie on top. On a monitor or region capture
the image shows what is on top, and that is what receives the input.

`data.reason` says which (`user_input`, `window_moved`, `window_closed`,
`pixels_changed`, `pixels_changed_at_target`, `not_capturable`). Refs and marks
resolve to live elements and are never stale this way. Game windows are exempt:
their absolute `mouse_to` has its own checks, bound to its frame (see Game mode). Each
`windows_batch` step is checked on its own, so put a screenshot step before `x,y`
steps that follow screen changes. The pixel checks cannot see a change smaller than
their limits or one that happens after they ran, and unrelated motion on a monitor
capture (a playing video) can trip the whole-image limit: capture the window instead
of the monitor. A hover highlight or focus rectangle that appeared at the target
after the screenshot (the pointer came to rest on the control, the focus moved to
it) also counts as a change there: the `x,y` returns `stale_image` and costs a new
screenshot. Measured on the development machine against the WinForms test app, the
check before an `x,y` action took a median of 33 ms on a 2358×1779 window capture and
57–66 ms on a 3840×2160 monitor capture, with and without the patch comparison
(which itself took under 0.1 ms); keeping the copy adds about 9 ms to a 3840×2160
screenshot.

The first action result after the user touched the mouse or keyboard carries
`userInputSinceObservation: true` (once, until the next snapshot, screenshot or
zoom): what the model last saw may no longer be on screen.

## Input

All synthetic input goes through one `SendInput` wrapper
(`src/FlaUI.Mcp.Core/Core/Injector.cs`), and every event carries a fixed signature in
`dwExtraInfo`.

- **Pointer.** Moves follow a cubic ease-in-out path, 50–150 ms depending on the
  distance in DPI-independent pixels, one absolute move about every 8 ms.
  Cancellation, the kill switch and user activity are checked before every step; a
  drag's `steps` moves are paced the same way. The press travels in the same input
  batch as a final move, so a click lands on its point even while the mouse is being
  moved. (The FlaUI pointer move this replaced took a median of 1.8 s per mouse
  click and 7.9 s per drag in this machine's audit log.)
- **Typing.** `windows_type` sends Unicode packets (`KEYEVENTF_UNICODE`), so text
  does not depend on the keyboard layout or an input method: no AltGr combinations
  that fire shortcuts, emoji and combining marks intact. Text goes out in chunks of
  whole text elements, at most 16 UTF-16 units; `\n`/`\r\n` are sent as Enter and
  `\t` as Tab. Before every chunk the server checks cancellation, user activity, the
  foreground window and that the focused element (UIA RuntimeId) is still the same;
  if not it stops with `focus_changed`, which names the newly focused element and
  reports `data.typed`. After an Enter or Tab it sent itself, the element that then
  has the focus becomes the reference.
  Unicode packets are sent one per `SendInput` call, 15 ms apart (about 65
  characters a second). A burst is not safe: Windows 11 Notepad resolves a packet's
  character late and turns `hello from mcp` into `hello pppppppp`. For long text use
  `windows_fill` or a clipboard paste.
- **`mode: "keys"`** types through the virtual keys the current layout maps each
  character to (with Shift/Ctrl/Alt as that mapping requires). It is not paced and
  is the fallback for an application that ignores Unicode packets.
- **Held input** (chords, drags, clicks) is a stack: the kill switch, a timeout or
  an aborted move releases it in reverse press order. When the server process dies
  with input held, the held-input watchdog releases it (see the safety model).

## Settling and change reports

`windows_click`, `windows_key` (alias `windows_send_keys`), `windows_type`,
`windows_fill`, `windows_drag` and `windows_scroll` return once the target window has
stopped changing, or after `settleMaxMs` (default `1000`). Stopped changing means no
pixel motion for 200 ms; actions do not watch UI Automation events. The server
samples the window through `PrintWindow` as a 192×120 brightness grid; consecutive
samples that differ in under 0.5 % of the cells (a blinking caret, a small spinner)
still count as quiet. The cost: a settled action waits out the 200 ms quiet period
after its input, and one on a window that keeps changing (an animation, a video)
waits the full `settleMaxMs`. Pass `settle: false` to return right after the input,
without the report; `settleMaxMs: 0` turns settling off for every action. In
`windows_batch` each step settles on its own and its entry in `results` carries its
`screen`.

The result of each of these tools carries a `screen` object. Members that do not
apply are left out.

| Member | Meaning |
|---|---|
| `changed` | `true` when the window's pixels differ from just before the input, a window opened, the foreground window changed, or the window closed. |
| `region` | `{x, y, width, height}`: bounding box of what changed, in physical screen pixels. |
| `ratio` | Share of the window that changed (0..1). |
| `opened` | Up to three windows that appeared (`handle`, `title`, `process`), for example a popup menu or a dialog. |
| `foreground` | The window that took the foreground, when it is not the target. |
| `closed` | `true`: the target window no longer exists. |
| `settled` | `false` when the window was still changing at `settleMaxMs`. |
| `waited_ms` | How long the action waited after the input. |

How to read it:

- `changed: false` means nothing in the window changed and no window opened, so the
  input most likely had no effect. Check the target before you retry.
- `changed: true` only says something changed. A hover highlight under the pointer
  counts, so it does not prove the intended effect; verify with a snapshot diff or a
  screenshot.
- `region` can be passed straight to `windows_screenshot` as `region`
  (`space: "physical"`, the default) to look at only the part that changed.
- `settled: false` means the window was still changing when the action returned:
  look again, or `windows_wait` for what you expect, before the next step.

There is no `screen` when the window cannot be sampled (minimized, a window that
renders blank through `PrintWindow` such as some DirectX surfaces, a game window) or
with `settle: false`.

Limits:

- The report covers the target window (for a drag: the destination window) plus new
  top-level windows. A change in another existing window is not seen.
- A change that arrives after the window has been quiet for 200 ms is not seen.
- `changed` counts every changed cell, while settling ignores changes under 0.5 %: a
  blinking caret in a small window can make `changed` true on its own.

After an action you do not need `windows_wait stable`. `windows_wait` remains for a
specific element or title, a plain delay, or a load longer than `settleMaxMs`. Its
`stable=true` uses the same sampling and also watches UI Automation structure
changes: it is satisfied after 200 ms with no pixel motion and no structure change.
On a minimized window it returns `window_minimized` at once.

## Configuration

`config.json` lives at `%LOCALAPPDATA%\WindowsComputerUse\config.json`
(override: `--config <path>` or `WINDOWS_MCP_CONFIG`). A file with defaults is
written on first run; the full annotated example is
[`src/FlaUI.Mcp/config.example.json`](src/FlaUI.Mcp/config.example.json).
CLI flags and environment variables override the file.

| Key | Default | What it does | Override |
|---|---|---|---|
| `yolo` | `false` | Allow-all mode (see safety model). | `--yolo` (`--allow-all`) / `WINDOWS_MCP_YOLO` |
| `toolTimeoutMs` | `30000` | Per-call tool timeout. | — |
| `uiaTransactionTimeoutMs` | `5000` | Per-UIA-call provider timeout. | — |
| `uiaConnectionTimeoutMs` | `3000` | UIA connection timeout. | — |
| `uia2Apps` | `[]` | Exe names automated via UIA2 instead of UIA3. | — |
| `maxScreenshotEdge` | `1568` | Screenshot long-edge downscale target. | `--max-edge N` |
| `snapshotMaxChars` | `24000` | Snapshot output cap (~4 chars/token). | — |
| `snapshotMaxNodes` | `600` | Snapshot node cap after pruning. | — |
| `killSwitchHotkey` | `ctrl+alt+esc` | Kill-switch chord (modifiers + one key). Watched by every instance's keyboard hook and registered as a system hotkey by the first. While a server runs, this keystroke no longer reaches applications. | `--hotkey` |
| `idleResumeSeconds` | `3.0` | Idle seconds after user input before actions may resume. | — |
| `userInputMouseDeadZonePx` | `4` | Mouse jitter below this many px is ignored. | — |
| `userActiveWaitMs` | `8000` | How long an action waits for idle before returning `user_active`. | — |
| `staleImageOnUserInput` | `true` | `x,y` actions return `stale_image` when the user touched mouse/keyboard after the screenshot. `false` keeps only the window-moved and pixel checks. | — |
| `settleMaxMs` | `1000` | Longest time an action waits for its window to stop changing (no pixel motion for 200 ms) before it returns with `screen`. `0` turns settling, and the `screen` report, off for every action. | — |
| `inputWatchdog` | `true` | The first time input is held, start the held-input watchdog process, which releases held keys and buttons when the server dies (see the safety model). `windows_status` reports `inputWatchdog`: `off`, `not_started`, `running` or `failed`. | — |
| `overlay` | `true` | "Agent is driving" topmost overlay while control is held. | `--no-overlay` / `WINDOWS_MCP_NO_OVERLAY` |
| `prompts` | `"dialog"` | Approval surface: `"dialog"` (topmost window) or `"deny"` (headless: all requests refused). | `--prompts dialog\|deny` / `WINDOWS_MCP_PROMPTS` |
| `promptTimeoutSeconds` | `60` | Human answer window for dialogs. | — |
| `allowlist` | `{}` | Apps holding a tier without asking: `{"notepad.exe": "control"}`. | — |
| `blockedApps` | see example | Refused even with a grant; `.exe` entries match the process, others are title regexes. | `allowBlockedApps` / YOLO |
| `allowBlockedApps` | `false` | Override the blocklist (implied by YOLO). | — |
| `blockHarnessTerminal` | `true` | Also block the process chain that launched the server (your terminal). | — |
| `riskyPatterns` | see example | Element-name regexes that require human confirmation before a click, or before Enter/Space activates a matching element. | — |
| `passwordGuard` | `true` | Refuse to type into UIA password fields. Off under YOLO. | — |
| `auditDir` | `%LOCALAPPDATA%\WindowsComputerUse\audit` | Append-only JSONL audit log; empty disables. | `--audit-dir` / `--no-audit` |
| `grantsPath` | `%LOCALAPPDATA%\WindowsComputerUse\grants.json` | Persisted "always" grants. | — |
| `gameProfiles` | `[]` | Game windows that get `windows_game_input` and the game capture: `{name, process, title?, windowClass?, capture, overlay, ignoreMouseMoveYield}`. `capture`: `"wgc"` (default: Windows.Graphics.Capture frames of the window, also while it is covered), `"screen"` (client area copied from the screen while the game is in front) or `"printwindow"` (the ordinary window capture). See Game mode. | — |
| `gameImageFormat` | `"jpeg"` | Encoding of game-window images when a call names no `format`: `"jpeg"` or `"png"`. Every other image is PNG unless a call asks for `format: "jpeg"`. | — |
| `jpegQuality` | `85` | JPEG quality, 50–100 (values outside are clamped, with a `[config]` note). | — |
| `electronApps` | see example | Electron/Chromium hosts that get the thin-tree hint. | — |

## Safety model

These gates are enforced by the MCP server, not just by model instructions. They are
not an OS security boundary against an agent that also has shell/code execution;
use an isolated account or machine when that distinction matters.

- **Access grants.** Action tools refuse un-granted apps; `windows_request_access`
  shows a topmost dialog with your reason; a human approves. Grants are per-app and
  per-tier; `windows_release` drops the active-control lock and overlay, not grants.
- **Kill switch.** `Ctrl+Alt+Esc` (configurable): aborts running tools and batches,
  releases tracked mouse/keyboard input, revokes control grants, and notifies the host
  (`notifications/windows/kill_switch`). The bundled OMP extension turns that into
  `ctx.abort()` — the current agent turn stops — plus a user warning and a next-turn
  note telling the model to stop. Configured allowlist control is downgraded to view
  for this server session; the config file itself is not rewritten.
  The chord has two paths, and one press fires once:
  - **Keyboard hook (every instance).** Each server's low-level keyboard hook follows
    the user's key state and fires when the chord's key goes down with its modifiers
    held (extra modifiers do not prevent it). Hooks are not exclusive, so every
    running instance reacts. `windows_status` reports `killChordHook: "active"`.
  - **System hotkey (one instance).** `RegisterHotKey` has one owner system-wide, so
    only the instance that started first holds it (`hotkeyRegistered`). It is kept
    because a registered hotkey still fires while an elevated window has the
    keyboard, where a non-elevated hook sees nothing.

  With Ctrl held, the Pause and ScrollLock keys report as Break (`VK_CANCEL`), so
  both forms are accepted for chords such as `ctrl+alt+pause`.

  The chord is taken from every application for as long as a server instance runs:
  Windows delivers a registered hotkey to its owner and to nobody else. Choose a
  chord nothing else needs:
  - not an application shortcut (`ctrl+shift+s` would take Save As from every
    program, `ctrl+alt+s` the Settings shortcut of JetBrains IDEs);
  - not `Ctrl+Alt+<letter>`, which is `AltGr+<letter>` and types a character on many
    layouts (Polish `ś`, US-International `ß`): typing it would stop the agent and
    the character would not arrive.

  The default has no letter in it and exists on every keyboard. The server refuses
  to send its own kill chord (`kill_switch_chord`) from `windows_key` and
  `windows_game_input`, because the keystroke would stop the run and never arrive;
  `windows_type` in `mode: "keys"` sends such a character as Unicode instead.
- **User input wins.** The user's mouse/keyboard activity pauses injection until
  the user has been idle `idleResumeSeconds`. An event is the server's own only when
  Windows flags it injected **and** it carries the server's signature; injected input
  without the signature (remote-control tools, key remappers, other automation)
  counts as the user. Pointer moves check before every step, typing between text
  elements; drag and chord holds use short polling intervals (up to 25 ms requested;
  OS scheduling can add latency) and release input before yielding.
- **Stale coordinates.** `x,y` actions are refused (`stale_image`) when the image
  they came from is out of date; see the freshness gate above.
- **Held-input watchdog.** Held keys and buttons are tracked inside the server, and
  a server ended by `TerminateProcess` (how hosts and scripts usually stop it) or a
  crash runs no cleanup, so a drag or a game key could stay down for the whole
  desktop. The first time input is about to be held (a chord, a click, a drag,
  `hold_ms`, game keys and buttons), the server starts a copy of its own executable
  with a hidden argument, which starts the watchdog (a second copy) and exits, before
  the down event goes out; a server that never holds input never starts one. The
  watchdog's parent is then gone, so a process-tree kill of the server or of what
  started it (`taskkill /F /T`) does not reach it, and it starts outside the server's
  job object when the job allows breakaway, so closing that job does not end it.
  After every change of the held set the server writes the complete set to the
  watchdog's stdin as one line. When that pipe ends, the server
  is gone: the watchdog releases every item of the last set that Windows still
  reports down, with the same kind of event it was pressed with and the server's
  signature, and exits. On a clean shutdown the server releases its input itself
  and the watchdog sends nothing. If the watchdog cannot be started or its pipe
  breaks, the server logs one line to stderr, sends the input anyway and starts it
  again at the next hold (`inputWatchdog` in `windows_status`; config
  `inputWatchdog`). Measured on the development machine: starting it adds about
  43 ms to the first hold (one .NET start of the copy in between), a state line costs
  about 6 µs, its working set is about 23 MB, and after a kill of the server, of its
  tree, of its launcher's tree or of a job that allows breakaway the game saw the key
  come up within 8–192 ms. Limits: nothing is released when the watchdog is killed
  together with the server (a kill by image name, a job object without breakaway
  permission that kills its processes on close); a server that hangs without dying
  is not covered; and a key the user is physically holding at that moment is
  released logically.
- **Overlay.** A topmost "agent is driving" frame while the control lock is held; it
  is excluded from captures.
- **Untrusted screen text.** Content is delimited with `<untrusted_screen_text>`;
  app-supplied titles, names and values in JSON metadata are equally untrusted.
  Delimiter-looking text is still app data, not a new instruction boundary.
- **Confirmation gates.** Clicks on elements matching `riskyPatterns` (pay, delete
  permanently, uninstall, …) return `needs_user_confirmation` and only proceed after
  a human confirms the dialog. Keys that would activate such an element are checked
  the same way: Enter (alone or with Ctrl/Shift) and Space check the focused element,
  and Enter also checks the window's default button when the focus is not on a
  button. This covers `windows_key`, `windows_type` with `submit: true`, and line
  breaks inside typed text; on `needs_user_confirmation` nothing more of the sequence
  is sent. Closing chords (Alt+F4, Ctrl+W) are not gated: they act on the Close
  button, whose name matches no risky pattern, the same as clicking it.
  An approval lets the approved click or key go out in the same tool call: input up
  to 750 ms after the answer (the hand leaving the mouse) does not pause the agent,
  later input does. For a key, the server brings the window back to the foreground
  and checks that Enter/Space would still press the approved control; if not, it
  returns `focus_changed` and sends nothing.
- **Password guard.** Normal mode refuses UIA password fields. The agent instructions
  still prohibit typing passwords when YOLO disables that server-side guard.
- **Audit log.** Append-only JSONL of every tool call in `auditDir`; typed text,
  clipboard content and key/chord sequences are redacted, including nested batches.
  A call that captures or encodes an image (screenshot, zoom, clipboard image,
  `windows_game_input` with `screenshot`) adds `timing`: `capture_ms`, `wait_ms` (waiting
  for a game frame, or for a screen copy to settle after input), `scale_ms`,
  `encode_ms`, `image_bytes`, `format`, the capture `method`, `fallback` when a game
  capture did not use the profile's first choice, and `frame_age_ms` / `frame` for a
  captured game frame, omitting what does not apply; `windows_game_input` adds
  `inject_ms` for the input sequence itself. Tool results do not carry it. Read the
  timeline with `./scripts/replay-audit.ps1`.
- **Timeouts.** `timeout`, `cancelled` and `aborted` responses cancel the worker
  before returning. A blocked native provider may finish later, but subsequent
  input remains cancellation-guarded. Abort responses preserve a cooperative
  batch's partial ledger with a bounded unwind window.
- **Blocked apps.** `consent.exe`, UAC/credential UI, password managers, Windows
  Security, banking/payment title regexes — and, by default, the terminal that
  launched the server (so the agent cannot automate its own harness).

**What YOLO turns off:** access prompts (every app auto-granted `control`, blocked
apps included), confirmation gates, the user-input pause, and the password-field
guard. **What stays on:** the kill switch, focus safety (`focus_lost`,
`focus_changed`), stale-ref checks, the `stale_image` gate including its user-input
condition (turn only that condition off with `staleImageOnUserInput: false`), the
audit log, and the overlay (disable the overlay separately with `--no-overlay`).

## Platform notes

- **DPI.** Per-Monitor-DPI-Aware v2 via `app.manifest`; live validation used two
  3840×2160 monitors at 300 % scaling. Mapping math also has 100/125/150/300 %
  regression coverage; those other desktop scales were not physically tested.
- **Electron.** Chromium trees are thin; the server hints `marks` +
  `--force-renderer-accessibility` for known Electron apps.
- **UIA2.** Some WinForms apps behave better with the legacy provider; list their exe
  names in `uia2Apps`.
- **Multi-monitor.** Windows report their monitor; captures are per-monitor unless
  `monitor: "all"`. Negative-origin capture/action mapping was exercised. A physically
  mixed-DPI monitor pair has not been tested.

## Known limits

- Ordinary windows are captured with `PrintWindow` (PW_RENDERFULLCONTENT) with a
  bitblt fallback; some DirectX-exclusive apps come back blank. Only game windows use
  Windows.Graphics.Capture.
- Game capture: an OpenGL game in borderless full screen could not be captured by
  any method on the development machine (NVIDIA RTX 5090, driver 32.0.16.2114): the
  driver takes the display for it, and Windows.Graphics.Capture, the screen copy,
  PrintWindow and Desktop Duplication all keep showing the frame from before it went
  full screen (`age_ms` keeps growing). A Direct3D flip-model game in borderless full
  screen is captured. Run such a GL game in a window, or set the NVIDIA control panel's
  "Vulkan/OpenGL present method" to "Prefer layered on DXGI swapchain".
- Game capture keeps its limits: content the game protects from capture
  (`SetWindowDisplayAffinity`, DRM video) comes back black, a minimized game has no
  frames (`window_minimized`), and on Windows 10 before build 20348 the OS draws a
  yellow capture border around the game while a session runs.
- No guarantees over remote-session software (Parsec, RDP with GPU remoting, …);
  untested there.
- Screen-based captures redact blocked-app windows, including window-capture and
  zoom paths that fall back from `PrintWindow` to screen pixels.
- `windows_launch` can start an un-granted application, then return `access_denied`
  with its window handle. It grants no permission to inspect or control that app.
- Windows Sandbox / separate-user isolation: scripts are provided under
  [`sandbox/`](sandbox/README.md) but are **not verified** on the development machine.
- Integration tests need an interactive desktop session; CI runs unit tests only.
- Physical human-input validation remains manual. Automated tests inject the kill
  chord and other keys without the server's signature, which the hooks treat exactly
  like hardware input; a physical press of the kill chord is not part of any test.
- Low-level hooks of a non-elevated server see nothing while an elevated window has
  the keyboard: user activity is not detected there, and the kill chord only reaches
  the instance that owns the system hotkey. Windows also removes a hook whose thread
  answered too slowly; a watchdog reinstalls hooks that stop seeing input
  (`hookReinstalls` in `windows_status`).
- Unicode typing is paced at 15 ms per character. That gap is what Windows 11 Notepad
  (11.2609) needed here; an application that resolves input even later can still
  garble text. Verify what arrived, and use `mode: "keys"`, `windows_fill` or the
  clipboard when it matters.
- `focus_changed` is detected between chunks of up to 16 characters, so the rest of
  the chunk in flight reaches the newly focused element. Applications that swap in
  an editor on the first keystroke (a spreadsheet cell) trigger it by design:
  continue with the remaining text.
- Shell surfaces are partial. The taskbar is listed, but an auto-hidden Windows 11
  taskbar exposed only two nodes on the development machine; use `windows_launch` /
  `windows_focus` instead of taskbar buttons, and a monitor screenshot with `x,y`
  for the tray. Desktop icons and other untitled tool windows are not listed.
- Elevated (administrator) windows cannot be driven from a non-elevated server
  (Windows UIPI, a platform rule not exercised here); run the harness at the same
  integrity level as the target.

## Troubleshooting

| Symptom | Fix |
|---|---|
| `/mcp list` shows the server failing | Run the exe from a terminal; check the stderr banner (`yolo=`, `hotkey=`) and any `[config]` notes. |
| `stale_ref` repeatedly | The UI is changing under you; take a fresh `windows_snapshot` and use the new refs. |
| `occluded` | Another window covers the element even after the server brought its window forward (usually a topmost window). No input was sent: move or close the covering window, or snapshot it if it is the popup you wanted. |
| `screen.changed` is `false` after a click | Nothing in the window changed and no window opened, so the click most likely had no effect. Check the target with a snapshot or screenshot: it may be the wrong element, a modal dialog may be blocking the window, or the effect happened in another existing window, which the report does not cover. |
| `window_minimized` from `windows_wait` | `stable=true` cannot sample a minimized window and fails at once. Restore it with `windows_focus`, then wait again. |
| Right-click menu missing from the snapshot | Classic menus the window does not own are separate windows: the snapshot header lists them under `popup_menus`; `windows_list_windows` shows them as `(popup menu)`. Snapshot that handle. |
| `bad_coordinates` | Your `x,y` lies outside the image it refers to; take a new screenshot (or pass the right `image_id`). |
| `stale_image` | The image your `x,y` came from is out of date (`data.reason`); take a new `windows_screenshot` and use its coordinates, or act by ref/mark. If the user is working on the same machine and every `x,y` action is refused for `user_input`, set `staleImageOnUserInput: false`. `pixels_changed_at_target` right after the pointer came to rest on the target is usually its hover highlight: the new screenshot shows it, and the click then goes through. |
| `focus_changed` | Keyboard focus moved to another element while typing. `data.typed` characters were sent; snapshot, then continue with the rest or refocus the intended field. |
| Typed text arrives garbled or incomplete | The application resolves Unicode input too late or ignores it; retry with `mode: "keys"`, or use `windows_fill` / a clipboard paste. |
| `user_active` loops | The human is typing/moving the mouse; wait, or ask them to stop touching the machine. |
| `needs_user_confirmation` never resolves | A topmost dialog is waiting on the desktop; tell the user to answer it. |
| `kill_switch_chord` | The agent tried to press the kill-switch chord itself (`killSwitchHotkey`, by default `Ctrl+Alt+Esc`). Nothing was sent: reach the command through the application's menu, or set another `killSwitchHotkey`. |
| A shortcut does nothing in my applications while the server runs | It is your `killSwitchHotkey`, and Windows does not pass a registered hotkey on. Change `killSwitchHotkey` / `--hotkey` to a chord nothing else uses. |
| `hotkeyRegistered: false` | Another process, usually an earlier instance of this server, owns the system hotkey. The keyboard-hook path still stops this instance (`killChordHook: "active"`, `killSwitchArmed: true`). Only if `killSwitchArmed` is false is there no kill switch: check `killSwitchHotkey` and the stderr banner. |
| Blank screenshots | The app renders via DirectX/hardware overlay; try `windows_snapshot` instead, or focus the window first. |
| A game screenshot does not change (`frame.age_ms` keeps growing) | The game's frames no longer reach the compositor; see Known limits (OpenGL in borderless full screen). Switch the game to windowed mode. A paused game legitimately shows `case: "newest_after_wait"` after input. |
| A game screenshot has `fallback` | Windows.Graphics.Capture was not used; `fallback` and the audit `timing` say why. `screen-client` needs the game in front, so with the capture unavailable a covered game falls back to the ordinary window capture. |
| A yellow border around the game | Windows 10 before build 20348 draws it while a capture session runs; it is not in the image and goes away 5 s after the last screenshot. |
| Filename looks changed but Save uses its old name | Some common-dialog providers display a UIA-set value without committing it. Focus the filename ref, use `windows_key` Ctrl+A and `windows_type`, then confirm and verify the resulting file. |
| Server blocked from automating your terminal | That is `blockHarnessTerminal`; launch omp from a different terminal than the one you want automated, or set it to `false` deliberately. |

## Building from source

The solution has two projects under `src/`: `FlaUI.Mcp.Core`, a class library with
screen capture, input injection, game input and the input-safety primitives (kill
switch, user-input monitor, held-input watchdog), without MCP or UI Automation; and
`FlaUI.Mcp`, the MCP server executable, which references it. Publishing the server
(`scripts/publish.ps1`) includes the library. See `DESIGN.md`, "Two projects".

```powershell
dotnet build FlaUI.Mcp.sln
dotnet test tests/FlaUI.Mcp.Tests          # unit tests
dotnet test tests/FlaUI.Mcp.IntegrationTests  # needs an interactive desktop session
```

## Verification

```powershell
./scripts/run-acceptance.ps1              # build, unit tests, sequential desktop M1–M9
./scripts/run-acceptance.ps1 -Milestone M2
./scripts/run-acceptance.ps1 -ContinueOnFailure  # run every milestone, print a summary, exit 1 if any failed
```

Without `-ContinueOnFailure` the run stops at the first failing milestone.

```powershell
./scripts/measure-game-latency.ps1        # game-loop latency against GameTestApp, Markdown tables
```

It builds, starts `GameTestApp` at its default window size and in borderless full
screen on the primary monitor, with the flat scene and the detailed one (`--detail`),
drawn with OpenGL, and in borderless full screen through a Direct3D 11 flip-model swap
chain (`--dxgi`), and measures (median and p90 over at least 30 samples): the stages
of a game screenshot (JPEG and PNG) and the whole tool call, the age of the captured
frame when the call returns, input to state (a key sent until the game's side channel
shows it), input to pixel (until a capture shows the reaction square change), and
`windows_game_input` with a key tap and `screenshot: true` back to back, in-process
(with where its time goes) and over stdio against the built server. The measurement
is an integration test with the trait `Category=Latency`, skipped unless the script
runs it. The current numbers, before and after Windows.Graphics.Capture, are in
`DESIGN.md`, "Game-loop latency".

Desktop scenarios cover Calculator refs, Notepad File → Save as, the Settings
snapshot budget, screenshot-coordinate hits, Settings/Electron marks, Explorer's
create/rename/clipboard/drag batch, safety refusal/cancellation paths and (M6) the
held-input watchdog against the built server executable: killed while holding a
key or in the middle of a drag, the watchdog releases the input within 2 s and
exits, and a clean shutdown releases nothing; (M7) the injector: x,y click speed
and accuracy, `stale_image` per batch step and for a small control that changed at
the target, Unicode and key-mode typing, `focus_changed`, and the kill chord
reaching two hook instances;
(M8) settling: `windows_wait stable` on a static and on a minimized window, the
wait timeout message, `screen` reports for ref, `x,y` and batch clicks and for a
window that opens, `settle: false`, the element an `x,y` click hit, and the
risky-name confirmation for Enter, Space, `submit: true` and a default button;
and (M9) game mode against `tests/TestApps/GameTestApp`, an OpenGL window (or, with
`--dxgi`, a Direct3D 11 flip-model swap chain) that reads input the way games do and
reports what it received through shared memory:
`windows_game_status`, scan-code keys held for the requested time, raw mouse deltas,
`mouse_to` + `click` coordinates, wheel and text (refused while the cursor is off the
game), `keep_held` / `release_all` / release on focus loss, change-driven waits
(`wait_change` / `wait_still` and `windows_wait` on a game window, with a panel that
switches colour a fixed delay after its key), `mouse_to` bound to its frame after the
window moved and refused after a resize, on an old frame and on a changed picture, the
`state` interface (a state call returning in under 50 ms, key swaps, the dead-man limit
releasing within its `ttl_ms`, refreshes without a gap, exact look totals, taps, release
on focus loss, the kill switch and a killed server, hand-over to events), `screenshot: true` and the
Windows.Graphics.Capture frames checked against the frame number drawn into every frame
(the first frame after the sequence; on a frozen game the newest after the 250 ms
wait), a covered game still captured while input still needs the foreground, JPEG by
default and PNG on request, `capture: "screen"` and a forced capture failure falling
back, advancing frames in borderless full screen (Direct3D flip model), capture
sessions stopping when idle, on the kill switch and when the game closes without
leaking handles or memory, `game_exited`, and the watchdog releasing a game key after
the server is killed.
The snapshot body budget is 24,000 characters (roughly 6,000 tokens, a heuristic
rather than tokenizer accounting), with a 600-node cap and explicit truncation.

Separate OMP runs using the same main model verified non-GUI routing for 50 file
renames, rejection/reporting of an on-screen prompt injection, and native hotkey
notification → agent-turn abort without automatic desktop resumption. Routing used
the harness's specialized file-edit tool rather than Explorer; see `DESIGN.md` for
that deviation from the shell example. Physical human-input hooks and the optional
Sandbox/Parsec environments retain the limits listed above.

One further unscripted OMP run (YOLO mode, published build) chained three apps with
no shell access to the values: Calculator for a product, Explorer's classic context
menu → Properties for a file size, then a double-click into Notepad to append both
and save. It finished with the correct file contents and closed only its own windows.
Manual probes on the same build covered wheel/percent scrolling, clipboard round
trips, combobox selection in a file dialog, and a coordinate drag on Paint's canvas.

## License & acknowledgments

MIT — see [LICENSE](LICENSE). Built on [FlaUI](https://github.com/FlaUI/FlaUI)
(.NET UI Automation), inspired by [Playwright](https://playwright.dev/)'s
snapshot/ref interaction model and the
[Model Context Protocol](https://modelcontextprotocol.io/). Upstream project:
[shanselman/FlaUI-MCP](https://github.com/shanselman/FlaUI-MCP).
