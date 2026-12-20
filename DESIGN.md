# Design notes — Windows computer-use MCP (0.4.0)

Decisions and deviations from the obvious implementation, with reasons. The tool
surface and config keys are documented in the README; this file explains the *why*.

## Capture: PrintWindow, not Windows.Graphics.Capture

Window capture first uses `PrintWindow` with `PW_RENDERFULLCONTENT`, which can
capture an occluded window without focusing it. A failed or nearly black result
falls back to a BitBlt of that window's visible screen rectangle, reported as
`bitblt-fallback`. The fallback can include other windows covering the target;
blocked windows are therefore redacted in both screenshot and zoom paths.
Windows.Graphics.Capture is not implemented: the current native path covers the
Win32, WinForms, WPF and Chromium applications exercised here. DirectX-exclusive
and capture-protected surfaces remain limits rather than promised support.

## Settle samples reuse one buffer per probe

A settle probe samples its window about every 50 ms. Each sample used to be a
`PrintWindow` into a new bitmap of the whole window (17 MB at 2,358×1,779), a
second full-size bitmap when DWM stretches a window that is not DPI-aware, and a
new grid. `WindowSampler` keeps a GDI DIB section selected into a memory DC for the
probe's lifetime: `PrintWindow` draws into it, the blank test and the 192×120 grid
read its memory directly, and the stretch case draws through one reused target.
The render area is cleared before every `PrintWindow`, as a new bitmap would be,
and render size, crop, stretch and blank test are the same functions
`ScreenCapture.Window` uses, so the grids are identical (checked byte for byte
against the old path on the WinForms and WPF test apps). Most of a sample's cost is
`PrintWindow` itself: the median fell only from 29.2 ms to 25.4 ms.

## Snapshot: one UIA Subtree cache fetch

Snapshot walks the tree with a `CacheRequest` scoped to the subtree (elements,
properties, patterns) rather than issuing a UIA property round-trip for every field
of every node. The cache is a point-in-time view, which is exactly what a snapshot
should be; this does not establish a measured speedup against an uncached baseline.

## Refs live across generations, keyed by RuntimeId

Refs (`w1e5`) are minted per window (`w1` = window handle, `e5` = element counter) and
resolved through a registry keyed by UIA `RuntimeId`. A new snapshot reuses the
existing ref for an element whose RuntimeId still resolves, so the model can hold a
ref across several snapshot/act cycles and only re-snapshot on `stale_ref`. Cheaper
for the model than re-numbering every node each time, and it makes `diff_since`
meaningful: generations version *snapshots*, not element identity.

## `interactive_only` keeps readable text nodes

The pruning rule is "drop nodes that can neither be acted on nor read with value",
not "keep only controls". Readable text nodes (static text, document text, list item
names) stay even in `interactive_only` snapshots, because verifying an action (the
default loop's diff step) needs the text that changed, not just the buttons.

Visibility pruning suppresses an offscreen or empty-bounds node, not its descendants.
WinUI flyouts can have layout-only ancestors with no rectangle while their menu
commands have visible bounds. Dropping the entire ancestor subtree hid Notepad's
Save-as command despite its presence in the single cached fetch.

## Image frames + `image_id`: one coordinate language for the model

The model works exclusively in *image pixels* of the most recent image; the server
converts to physical pixels via the frame's mapping (`Scale`, origin) and rejects
points outside the frame (`bad_coordinates` → "take a new screenshot"). Tree/window
bounds and mapping origins remain physical-pixel metadata; action `x,y` never use
those tree coordinates directly. The same rule applies to screenshots and zooms;
`image_id` disambiguates actions against an older image.

## Marks are drawn after downscale

Screenshots are downscaled to `maxScreenshotEdge` for vision input. Mark badges are
drawn **after** downscaling, in image pixel space, from the interactive elements of
the last snapshot that intersect the captured region. Drawing before downscale would
blur or lose 1-px badges at 300 % DPI, and anti-aliased marks make mark→pixel
round-trips lossy.

## Native input completion and common dialogs

`SendInput` success means queued, not consumed by the app. An immediately following
UIA Invoke overtook typed text in live Notepad, leaving only its first characters.
Typing, keyboard-fallback fill and chord completion now include a cancellable
100 ms processing grace period, matching FlaUI's input-processing heuristic without
blocking cancellation. It is not an OS queue barrier; callers must still verify.
Chord/drag holds use monotonic deadlines rather than adding requested sleep slices.

A common Save-as dialog displayed and reported a `ValuePattern`-set filename as
verified but saved under the old name, including when Save was invoked directly.
The acceptance flow therefore discovers that field by UIA and uses native Ctrl+A,
typing and Enter. This is an existing input route, not an app-specific server
special case or a claim that displayed-value verification proves application state.

## Pointer safety and windows nobody owns

Synthetic mouse input goes to whatever window is topmost at the point. A ref or mark
names an element in one window, so a real mouse click, wheel scroll or drag endpoint
first brings that window forward and then requires the window under the point to be
the target or a window it owns; otherwise the tool returns `occluded` and sends
nothing. Found live: a right-click by ref on a covered Explorer item landed on the
Calculator in front of it, an app the access check had never looked at. Pattern
actions (Invoke, Toggle, …) need no pointer and are unaffected.

UIA nests owned popups under their owner, so most menus and dialogs appear in the
owner's snapshot. Classic `#32768` menus without that owner (Explorer's "Show more
options", tray-icon menus) hang off the desktop root instead and were invisible to
every tool. They and the taskbar are untitled tool windows, so `windows_list_windows`
now lists exactly those two classes with synthesized titles, and a snapshot names any
open un-owned menu in its header. Process-name and pid specs still prefer a real
application window over these always-topmost surfaces. Other tool windows stay
unlisted: tooltips, IME and helper windows would be noise.

## Approval surface: native topmost dialogs; `prompts: deny` for headless

The human approval surface is a native topmost Win32 dialog — deliberately, because
the model cannot answer it. Any in-band approval (a tool that returns "approve?")
would make the same model its own gatekeeper; a modal dialog only a human at the
keyboard can press is an enforcement boundary, not a convention. In headless uses
(CI, service contexts) `prompts: deny` swaps the prompter for one that refuses every
request with an actionable error, so nothing silently auto-approves.

## Kill switch: hotkey → MCP notification → OMP extension `ctx.abort()`

The kill switch chain is: `RegisterHotKey` (on the server's UI thread) →
`SafetyGate.KillSwitch` (abort token, release held input, revoke control grants) →
MCP notification `notifications/windows/kill_switch` → the OMP extension
(`harness/omp/extensions/windows-computer-use.ts`) calls `ctx.abort()`, warns the
user, and queues a next-turn note instructing the model to stop. Enforcing the abort
*outside* the server matters because a server-side "stop" can only stop tools; the
harness owns the agent loop. A tool deadline cancels the same worker token as a
client abort or hotkey. A blocked provider cannot be forcibly interrupted, so the
registry returns without waiting indefinitely; every later input checks cancellation.
On a kill, a cooperative batch gets at most 50 ms to return its partial ledger.
The response owner audits the returned outcome, never a late worker completion.

## Game mode is a second path, selected by the window

Games break three assumptions of the UIA path: there is no tree, virtual-key
`SendInput` is often ignored (GLFW identifies a key by the scan code in `WM_KEYDOWN`;
Raw Input and DirectInput read hardware codes), and a mouse-look camera reads relative
motion that an absolute cursor move never produces. Rather than teach every existing
tool a game branch, game mode adds two tools and one capture branch, all keyed on the
target window matching a `gameProfiles` entry. No profile, no change: the existing
tools, their input route and `PrintWindow` capture are untouched for every other
window, and `windows_game_input` refuses anything that is not a game window.

Input is a server-side timed sequence, not one event per call. A model round trip
takes seconds; holding W while turning and clicking has to happen inside one call.
Held input goes through its own tracker that `HeldInput.ReleaseAll` (kill switch,
timeouts) also drains, and a 250 ms watchdog releases it when the game window stops
being the foreground window or after 60 s — a game that crashes mid-hold must not
leave W down in the launcher.

Capture is a screen copy of the client area while the game is in front. `PrintWindow`
can return blank or stale frames for OpenGL/DirectX surfaces (it did not for the WGL
test target, see "Game test target"), and its blank-detection
fallback cannot see "stale". The compositor's output is right for windowed and
maximized games. It is not right for an occluded game or exclusive fullscreen, and,
measured with the test target, not for a borderless window covering its monitor
either: DWM then lets the game flip its frames straight to the display and stops
composing, so both the screen copy and `PrintWindow` keep returning the frame shown
when the window went full screen (the strip stayed on frame 10 while the game drew
400 more). Those cases need Windows.Graphics.Capture / Desktop Duplication, which is
not implemented.

Button presses and wheel notches act at the cursor, not at the window in front, so
they are refused (`cursor_outside_game`) unless the cursor is over the game window:
with the cursor beside a windowed game, a `click` would have clicked the app under it.
Releases always go out.

The user-input yield stays on, with one exception: while a sequence runs, mouse
*movement* is not counted, because a cursor-grabbing game re-centres the pointer and
that can read as the user moving the mouse. Keys, buttons and the kill switch still
stop the agent.

## Game test target

Game mode had unit tests only. `tests/TestApps/GameTestApp` is a window that treats the
server the way a game does, so M9 can check what actually arrives:

- **A GPU surface.** A bare Win32 window with a WGL OpenGL context, drawn by its own
  frame loop at a fixed rate (60 by default), vsync off. No UI framework: UI Automation
  sees one window and nothing inside it, as with a game.
- **Input as games read it.** Keys by the scan code in `WM_KEYDOWN` (with the extended
  flag; auto-repeat ignored), mouse-look from Raw Input relative motion, never from the
  cursor, plus buttons, wheel and `WM_CHAR`. The loop wakes on input, so a message is
  stamped with QPC within a millisecond of its arrival rather than at the next frame.
- **Pixels a test can read.** Every frame draws its number and its QPC time in
  milliseconds as one row of black and white cells after a fixed marker, with a check
  byte. Every length is a fraction of the client width, so a decoder needs no size
  hint, and the cells are large enough to survive the server's downscale to 1568 px
  and JPEG compression (checked down to 480 px at quality 30). A reaction square turns
  green on the first frame after the reaction key goes down; that makes input-to-pixel
  latency measurable.
- **A side channel.** A named file mapping, written under a sequence lock after every
  input message and every frame: frame counter and time, keys down with press and
  release times, raw motion (in total and only from injected packets, which carry no
  device handle, so a person moving the mouse does not break an exact sum), buttons,
  clicks at client coordinates, wheel, typed text, foreground. Tests read state
  without pixels and without UI Automation, which is the point: a check must not rest
  on the mechanism under test.

What `PrintWindow(PW_RENDERFULLCONTENT)` returns for it, measured on the development
machine (Windows 11 Pro build 26300, NVIDIA GeForce RTX 5090): the current frame. The
render was never blank, and its strip decoded to the frame the side channel reported,
or the one before it, in 7 of 7 samples: 4 while the game did not have the foreground,
3 after another window had been brought to the front. So "blank or stale" is not
universal for OpenGL: a windowed WGL context presents through DWM's redirection
surface, which `PrintWindow` copies. Flip-model DXGI swap chains, exclusive full screen
and other drivers can still differ; game mode keeps its client-area screen copy, which
is what the user sees by definition, and M9 checks it.

M9 also showed that a screen copy taken in the first few hundred milliseconds after a
window appears can catch DWM's open animation (the window faded and scaled over what
was behind it); the tests wait until the strip reads back from the screen.

## Game-loop latency baseline

`scripts/measure-game-latency.ps1` against the test target, recorded 2026-12-19 at
the end of phase 2 (Debug build, the script's default). Phase 3 is judged against it.

Machine: AMD Ryzen 9 9950X3D (16 cores), 94 GB RAM, NVIDIA GeForce RTX 5090 (driver
32.0.16.2114, 60 Hz), also an AMD Radeon iGPU and a Parsec virtual display adapter;
Windows 11 Pro 10.0.26300; .NET 9.0.124 SDK building net8.0. Displays: two 3840×2160
monitors at 288 dpi (300 %), the primary at (0,0). A person was logged in, with other
applications open.

Input to state and input to pixel are measured from the core `GameInput.KeyDown` call
(the injection itself); screenshot stages come from the new audit `timing`; frame age
is the time from the QPC stamp in the captured frame's strip to the return of the tool
call; the loops run a `key` tap (50 ms hold) plus `screenshot: true` back to back for at
least 5 s and 30 calls.

| Measurement | 1280x720 median | p90 | n | 3840x2160 median | p90 | n |
|---|---:|---:|---:|---:|---:|---:|
| screenshot: capture (ms) | 16.0 | 21.6 | 30 | 55.6 | 61.8 | 30 |
| screenshot: scale (ms) | 0.0 | 0.0 | 30 | 72.0 | 116.4 | 30 |
| screenshot: PNG encode (ms) | 6.3 | 6.5 | 30 | 9.0 | 15.3 | 30 |
| screenshot: image bytes | 27,876 | 28,290 | 30 | 34,339 | 34,339 | 30 |
| screenshot: whole tool call, in-process (ms) | 25.1 | 30.5 | 30 | 154.0 | 220.6 | 30 |
| frame age at return (strip QPC stamp to call return) (ms) | 28.0 | 30.0 | 30 | 3849.0 | 5936.0 | 30 |
| frames behind the game at return | 1 | 1 | 30 | 225 | 350 | 30 |
| input to state (key_down sent to side channel shows it) (ms) | 1.0 | 1.4 | 30 | 1.0 | 1.4 | 30 |
| input to pixel (key_down sent to a client-area capture showing it) (ms) | 22.4 | 33.3 | 30 | never: the game drew the change, no capture showed it within 2 s (frozen capture) | | 0 |
| loop in-process: ms per call (ms) | 216.8 | 231.4 | 30 | 344.6 | 373.8 | 30 |
| loop in-process: inject_ms of the sequence (one 50 ms tap) (ms) | 62.3 | 73.8 | 30 | 64.4 | 71.2 | 30 |
| loop stdio (server exe, JSON + base64): ms per call (ms) | 216.3 | 229.0 | 30 | 343.5 | 361.7 | 30 |

Loop rate: 4.62 calls/s in-process and 4.64 over stdio at 1280×720; 2.88 and 2.90 at
3840×2160. Reading it: at the default size a loop iteration is the 50 ms tap, the
fixed 120 ms wait before the screenshot, and about 25 ms of screenshot; stdio adds
nothing measurable at this image size. At full screen the screenshot grows to about
150 ms, half of it scaling 3840×2160 down to 1568 px, and the full-screen frame age and
lag show the frozen capture described in "Game mode is a second path": the image is
seconds old, and input to pixel cannot be measured through it at all.

## `windows_list_windows` is ungated

Listing top-level windows reveals titles and pids but grants no control and no
content; it is the discovery step that lets the model name the right app in its
access request. Gating it would force a grant just to ask for a grant.

## Monitor captures redact blocked windows

A screen capture would otherwise expose pixels of a password manager or UAC prompt.
Monitor and region captures blank blocked windows. The same rule applies when a
window capture or zoom uses screen pixels after `PrintWindow` fails; real
`PrintWindow` captures do not contain occluding windows and need no such redaction.

## YOLO mode

A user requirement for fire-and-forget automation on non-critical machines (VMs,
test boxes): auto-grant `control` to every app including blocked ones, skip
confirmation gates, the user-input pause and the password guard. Deliberately kept
narrow: the kill switch, focus safety, stale-ref checks, the audit log and the
overlay stay on. The skill skips normal-mode approval prompts inside the delegated
non-critical task, but preserves task scope, verification and kill-switch rules.

Normal-mode allowlist keys are normalized once when safety state is created,
including dictionaries loaded from JSON. A kill downgrades configured control
grants in memory for this session without rewriting the config file; persisted
human grants are downgraded in the grants file.


## Harness terminal detection

`blockHarnessTerminal` records the server's parent-process chain and refuses windows
belonging to those process IDs. The agent's own terminal is blocked by default so
desktop input cannot control its supervision. This is an app-automation guard, not
a sandbox against the shell or filesystem tools that the same user already owns.

## UIA2 per app

UIA3 covers nearly everything, but some WinForms apps misreport patterns under UIA3.
`uia2Apps` switches the automation provider per process name rather than globally —
a global UIA2 default would lose patterns the newer apps need.

## Isolation: sandbox and separate user — deprioritised

The strongest version of this safety story runs the agent in Windows Sandbox or a
separate non-admin user, where the desktop being automated cannot reach the real
user's session. Both are deprioritised: a mapped-folder `.wsb` and a separate-user
runbook are provided under [`sandbox/`](sandbox/README.md), but **unverified on the
development machine** (Windows Sandbox is disabled there and enabling it needs a
reboot). They are documented as provided-not-proven rather than recommended defaults.

## Parsec / remote sessions out of scope

Remote-session software (Parsec, RDP, cloud gaming overlays) injects its own input
and scaling layers; guaranteeing correct coordinates and hotkey delivery across them
is out of scope. Works-with-your-luck, unsupported.

## Two projects: the core library and the server

`src/FlaUI.Mcp.Core` (assembly `FlaUI.Mcp.Core`) holds what a host without MCP and
without UI Automation needs to see and drive a window safely: capture and pixels
(`ScreenCapture`, `WindowSampler`, `GameCapture`, `Monitors`, `ImageFrame.cs`, the pure
settle logic `ScreenSettle`/`SettleTracker`/`ScreenChange`, the pure freshness
comparisons `Freshness`), input (`Injector`, `HeldInput`,
`KeyChords`, `ScanCodes`, `GameInput`, `GameSequence`, `GameProfiles`,
`GameProcessTracker`, `WindowActivation`), the safety primitives (`InputWatchdog`,
`InputWatchdogProcess`, `KillSwitch`, `InputMonitor`, `SafetyState`, `HotkeyParser`,
`AuditLog`) and what they need (`Native`, `WindowInfo`, `ServerConfig`, `UiThread`,
`ToolException`, `TextLimit`). `src/FlaUI.Mcp` is the MCP server executable and
references it: protocol, registry and tools, everything that touches UI Automation
(`SessionManager`, `SnapshotBuilder`, `ElementRegistry`, `TargetResolver`,
`SettleProbe`), `AccessPolicy` and `SafetyGate`, the dialogs and overlay, and
`AgentInstructions`.

The rule: a type belongs in the core when a window-driving host without MCP needs it
and it depends on neither the MCP layer nor UI Automation; FlaUI.Core is referenced
there only for `VirtualKeyShort` and `MouseButton`. The core never references the
server, and nothing is copied: where a core type reached into the server it was cut at
a seam. `AuditLog` takes the serializer options for event details in its constructor
and the server builds the tool-call record (`ToolAudit.Record`) and appends it with
`AuditLog.Write`; `ScreenChange` shortens window titles with `TextLimit.Truncate`
(formerly `TargetResolver.Truncate`); `SettleProbe`, which needs UI Automation
structure events and the session's window lookup, was split off `ScreenSettle.cs` and
stayed in the server, while the sampling it drives (`WindowSampler`) is in the core.
The freshness gate's pure patch and pixel comparisons and their limits are the core's
`Freshness`; `TargetResolver` captures and decides. Namespaces did not change.

Why: a second executable, a game-loop driver that talks to a local model directly,
will join this solution. It needs capture, input, game input, held-input tracking, the
held-input watchdog, the kill switch and the user-input monitor, and must share them
rather than carry a copy: a fix to stuck-key release or to the stop chord that reaches
only one copy is a safety defect. The watchdog stays "this executable with a hidden
argument": the server branches to `InputWatchdogProcess.Run` on `--input-watchdog`.

## Build process: parallel slices, sequential verification

0.3.0 was built as parallel slices (perception, screenshot, actions, safety, harness
docs) in separate worktrees against a frozen contract (`ToolBase`, `Services`,
registry, frame store, gate), then merged and verified sequentially. The contract
froze names, error codes and cross-slice touch points so slices could not drift;
verification (desktop/integration tests, a real 300 % DPI two-monitor run) happens
after the merge, on the coordinator's machine, not in CI — CI builds the solution and
runs unit tests only, because desktop tests need an interactive session.

## Relationship to OMP's built-in `computer` prelude

OMP ships its own `computer` Eval prelude (disabled by default, `computer.enabled:
false`). This server is a separate, independent surface: ref-based and UIA-driven
where the prelude is its own mechanism, and safety-gated server-side regardless of
harness settings. Nothing in this repo enables or depends on the prelude; if both are
enabled they simply expose different tool sets, and the skill's routing rule (route
first, GUI last) applies to both.

## Acceptance routing deviation

The 50-file OMP routing scenario used the specialized file-edit tool's move
operation, not a PowerShell rename loop: this harness requires specialized file
tools for filesystem mutations. All 50 destination contents were checked and no
Explorer automation was used. This preserves the spec's non-GUI-first principle
without pretending its literal shell example was executed.

Separate same-main-model OMP runs mounted all 25 tools, ignored and reported an
on-screen injected instruction, and handled the real native hotkey notification
by aborting the agent turn and stopping further desktop actions. Automated input
state tests do not substitute for a human physically moving the mouse; remaining
environment limits are explicit in the README.

