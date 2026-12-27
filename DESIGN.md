# Design notes — Windows computer-use MCP (0.4.0)

Decisions and deviations from the obvious implementation, with reasons. The tool
surface and config keys are documented in the README; this file explains the *why*.

## Capture: which path for which window

**Ordinary windows** use `PrintWindow` with `PW_RENDERFULLCONTENT`, which can
capture an occluded window without focusing it. A failed or nearly black result
falls back to a BitBlt of that window's visible screen rectangle, reported as
`bitblt-fallback`. The fallback can include other windows covering the target;
blocked windows are therefore redacted in both screenshot and zoom paths. They do not
use Windows.Graphics.Capture: the native path covers the Win32, WinForms, WPF and
Chromium applications exercised here, and a capture session started for a window
looked at every few seconds would cost more than the one `PrintWindow` call.
DirectX-exclusive and capture-protected surfaces remain limits rather than promised
support.

**Game windows** (a `gameProfiles` match) are looked at many times a second, in a
loop that waits on every picture, and their frames are what the loop acts on. The
profile's `capture` picks the order, which always ends with the ordinary window
capture; a method that cannot apply is skipped and the reason recorded:

| `capture` | Tried in order | `method` |
|---|---|---|
| `"wgc"` (default) | Windows.Graphics.Capture; the client-area screen copy if the game is in front; the ordinary window capture | `wgc`, `screen-client`, `printwindow` / `bitblt-fallback` |
| `"screen"` | the client-area screen copy if the game is in front; the ordinary window capture | `screen-client`, `printwindow` / `bitblt-fallback` |
| `"printwindow"` | the ordinary window capture | `printwindow` / `bitblt-fallback` |

`wgc` is skipped when the OS has no capture (before Windows 10 2004, or
`GraphicsCaptureSession.IsSupported()` false) and on a minimized window, and left when
the session cannot be created or no frame arrives within 250 ms. When the method used
is not the profile's first, the result header and the audit `timing` carry `fallback`
with every reason, so a slow or frozen screenshot can be traced to the path that took
it.

Why Windows.Graphics.Capture for games: it is the compositor's copy of that one window,
so it works while another window covers the game and does not need the game in front
(input still does); every frame carries the time it was composed (`SystemRelativeTime`,
QPC based), so "the first frame after the input" is decidable; and the steady path is a
GPU copy, not a GDI read of the screen.

How it runs (`WgcFrameSource`, core library):

- One session per game window, started by the first request: an item from
  `IGraphicsCaptureItemInterop.CreateForWindow`, a free-threaded frame pool of two
  B8G8R8A8 buffers on a Direct3D 11 device of its own, cursor capture off, the capture
  border off (`IsBorderRequired = false`) on builds 20348 and later when Windows grants
  it. While it runs, each arriving frame replaces the held one (its sequence number,
  time and texture); no frame is copied until a request needs it.
- A request copies only the needed region of the newest frame (client area or zoom
  region) into a staging texture that is kept and grown, maps it and scales straight
  from the mapped memory to the output size (`FrameScaler`: area averaging in 14-bit
  fixed point, vectorised, bands in parallel) into an
  output buffer that is reused until the image is encoded. No full-size bitmap; no
  per-frame allocation on the steady path.
- The crop is the client rectangle within the window's DWM extended frame bounds
  (what the capture item covers), in physical pixels, so image pixels map onto the
  viewport exactly as the screen copy's did (see "Absolute game actions are bound to
  a frame" for how `mouse_to` uses that mapping).
- The session stops, releasing its pool, textures and device, after 5 s without a
  request, when its window is gone (checked every 500 ms; `GraphicsCaptureItem.Closed`
  did not fire for the test target), on the kill switch (`SafetyGate.KillSwitchEngaged`)
  and at shutdown.
- The capture item of a window is kept for the window's lifetime and reused by later
  sessions: on build 26300 every `CreateForWindow` call left one handle behind for good,
  even when the item was disposed, which over a day of idle-stopped sessions is a leak.
- Direct3D 11 is reached through hand-written COM vtable calls (`Direct3D11`: device
  creation, the frame's DXGI surface, texture description, staging texture,
  `CopySubresourceRegion`, `Map` / `Unmap`, about ten calls). The alternative,
  Vortice.Direct3D11, would add five assemblies for the same ten calls.
- The WinRT projection comes from the target framework
  `net8.0-windows10.0.22621.0` on the core, the server and the tests (22621 is the
  first SDK projection with `IsBorderRequired`). The declared minimum OS stays Windows
  7.0 (`SupportedOSPlatformVersion`); the frame source is created only on Windows 10
  2004 and later and used only where `IsSupported()` says so.

"After the input" (`windows_game_input` with `screenshot: true`): the result is the
first frame whose capture time is at least three display refresh periods (DWM's
composition period, 16.7 ms at 60 Hz) after the sequence ended; if none arrives within
250 ms, the newest frame. The header's `frame` reports `age_ms` (capture time to
return) and `case`: `after_input`, `newest_after_wait`, or `newest` for a plain
screenshot. The margin is a deviation from the literal "first frame after the end":
`SystemRelativeTime` is the refresh the frame is composed for, which lies up to a
refresh period ahead of its arrival, so a frame the game presented just before the last
event can carry a time just after it. With a margin of two periods a flip-model
full-screen frame from before the last event still came back in 2 of 5 runs; with
three, in none of the runs since. A frame time can therefore read slightly in the
future; `age_ms` is clamped at 0. A plain screenshot returns the newest frame, except
that the first frame of a new session (in full screen it can be the picture from before
the session started) is only taken after waiting 250 ms for a second one. The screen
copy and the ordinary window capture have no frame times, so after input they keep the
old settle: they capture no earlier than 120 ms after the sequence.

Limits:

- An OpenGL game in borderless full screen could not be captured by any method on the
  development machine (RTX 5090, driver 32.0.16.2114): the window's capture showed only
  its first frame, a capture of the monitor and the screen copy stayed frozen, and
  Desktop Duplication lost access (`DXGI_ERROR_ACCESS_LOST`) after its first frame. The
  driver hands the display to the GL context. The same test app presenting through a
  Direct3D 11 flip-model swap chain is captured in borderless full screen, frame by
  frame; M9 checks that. Workarounds: windowed mode, or the NVIDIA control panel's
  "Vulkan/OpenGL present method: Prefer layered on DXGI swapchain".
- Windows 10 before build 20348 cannot turn the capture border off; the OS draws a
  yellow frame around the game while a session runs (not in the image), and the session
  ends 5 s after the last screenshot.
- Protected content (`SetWindowDisplayAffinity`, DRM video) comes back black.
- A minimized window has no frames: `window_minimized`, as before.
- Exclusive full screen is not supported.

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

Capture is Windows.Graphics.Capture of the game window by default, cropped to the
client area, with the client-area screen copy and the ordinary window capture as
fallbacks (see "Capture: which path for which window"). Game frames are JPEG unless a
call asks for `format: "png"` (`gameImageFormat`, `jpegQuality`): a real game frame is
noise to PNG, and on the detailed test scene JPEG was 5–10 times smaller and 10–20
times faster to encode (see "Game-loop latency"). Game frames carry no freshness
thumbnail: the `stale_image` gate exempts game windows, and `mouse_to` has checks of its
own (see "Absolute game actions are bound to a frame"). A game screenshot keeps the
grid of its image instead, the baseline of a later change-driven wait (see
"Change-driven waits for game windows").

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
and other drivers can still differ; game mode captures with Windows.Graphics.Capture
and M9 checks every captured frame against the side channel.

Three options serve the capture tests and the measurements: `--detail` fills the scene
with fine, high-entropy detail that changes every frame (tiles of noise, redrawn from a
per-frame offset; the strip and the reaction square stay decodable), so image sizes and
encode times are those of a real game frame rather than of flat colours; `--freeze-after
N` stops drawing after frame N (a static screen, which produces no new captured
frames); `--dxgi` presents through a Direct3D 11 flip-discard swap chain with a maximum
frame latency of one, as current Direct3D games do, instead of WGL.

M9 also showed that a screen copy taken in the first few hundred milliseconds after a
window appears can catch DWM's open animation (the window faded and scaled over what
was behind it); the tests wait until the strip reads back from the screen.

Two panels give change-driven waits named parts of the picture: the change panel
switches colour a fixed delay (`--panel-delay`, 300 ms) after the panel key
(`--panel-key`, P) goes down, and the side channel records the frame and QPC time
that first drew the new colour; the static panel never changes. Both are drawn above
the moving bar, the grid, the click marker and the detail, so in the detailed scene
they are the only still parts of the picture.

## Change-driven waits for game windows

What: `wait_change` and `wait_still` events inside a `windows_game_input` sequence,
and `stable` / `changed` of `windows_wait` on a game window, decided on the game's
picture. `screenshot: true` on `windows_wait` returns the frame that satisfied it.

Why: a game has no UI Automation events and redraws every frame, so the settle logic
skips game windows and a model could only wait blind: in the audit log, 27 wait-only
game calls cost 578 s of 69 minutes. Windows.Graphics.Capture already delivers
timestamped frames cheaply, so waiting on the picture costs little.

The rules (`FrameWatcher`, `GameWatch`, `GameGrid` in the core library; the server
parses arguments and shapes results):

- A frame that arrives is not a change: a game presents every frame whether or not
  its pixels differ. The picture is reduced to the settle grid (`ScreenSettle`,
  192×120 cells of mean luminance) laid over the client area, with the cell
  boundaries `ImageOps.Thumbnail` draws. A region given in image pixels is widened to
  the whole cells it touches. **Change**: at least `min_change` (default 0.02) of the
  region's cells differ by `ScreenSettle.CellDelta` or more from the baseline, which
  is the frame when the wait started or the grid of the screenshot named in `since`.
  **Still**: a `SettleTracker` with the wait's `tolerance` (default 0.005, the settle
  logic's own) sees no motion for `quiet_ms` (default 200). With both conditions
  (`windows_wait` with `stable` and `changed`) both must hold on the same sample.
- Sampling: the newest frame, at most every 33 ms; when no frame arrived since the
  last sample (a static screen produces none), nothing moved. Only the pixels of the
  region's cells are copied out of the frame texture into the session's staging
  texture, scaled with `FrameScaler.ScaleRegion` when the grid's image is not the
  frame's own size, and reduced with `ImageOps.ThumbnailCells`; the result equals
  those cells of a game screenshot of that size (unit-tested: a partial scale and a
  partial thumbnail equal the same pixels of the whole). The first version slept with
  a timed wait, which rounds up to the 15.6 ms system tick, so samples came about
  every 47 ms and the panel test saw up to 73 ms from the switch to the call's
  return; the watcher now sleeps on a high-resolution waitable timer together with
  the cancellation handle (`Native.PreciseSleep`), without raising the timer
  resolution of the process.
- A wait allocates its grids once and a sample allocates nothing: the frame source
  keeps its staging texture, a scaler and a pixel buffer for grid samples, and the
  comparisons work in place (a unit test counts the bytes a wait of 1,000 samples
  allocates against one of 10).
- Profiles whose capture is not `wgc`, and a frame source that fails, fall back to
  screen copies of the client area about every 50 ms, BitBlt into the reused buffer
  of a `WindowSampler`. A screen copy shows the game only while it is in front, so
  that fallback refuses (`focus_lost`) when the game is behind; the ordinary window
  capture is not used for waits. Every screen copy counts as a new picture.
- Baselines: every game screenshot taken through `wgc` or the screen copy keeps the
  grid of its image, 23,040 bytes (`ImageFrame.Grid`); the frame store keeps 24
  images, so at most 553 KB. A wait with `since` reduces its samples at that image's
  size, so its cells are the same cells; a `since` image taken at another client size
  counts as changed at once (ratio 1). Zooms and the ordinary window capture keep no
  grid. Regions and `since` are resolved and checked before the first event of a
  sequence goes out.
- Inside a sequence the wait runs on a thread of its own and checks for user activity
  before every sample, as `wait` does; a wait that times out does not stop the
  sequence, and the result lists each wait with `satisfied`, `waited_ms`, the last
  ratio and the capture `method`. The 30 s budget of a call counts each wait's
  `timeout_ms`.
- `windows_wait screenshot: true`: the frame whose sample satisfied the wait is
  copied while the frame source still holds it, so the image is that frame
  (`frame.case: "wait_satisfied"`); on a timeout it is the newest frame. The tool
  hands it to the nested `windows_screenshot` (`ToolContext.GameShot`), which returns
  it in the same form as any game screenshot.
- On windows that are not games, `windows_wait` is unchanged and refuses the new
  arguments (`changed`, `quiet_ms`, `tolerance`, `region`, `image_id`, `screenshot`,
  `format`) with `bad_request`: extending the PrintWindow settle sampler with regions
  and kept frames would be a second implementation of the same rules for no caller.

Limits: in an animated 3D scene `changed` is satisfied at once and `stable` never,
unless a region covers a HUD element or a menu panel, or the tolerance is raised.
A region's edge cells include a few pixels outside it. A screen-copy screenshot
larger than `max_edge` is scaled by GDI+ while samples are area-averaged, so a
`since` baseline from such an image can differ by a few levels at sharp edges.

Measured on the development machine (M9, the 1280×720 window, Debug): from the frame
that drew the panel's new colour to the return of the `windows_game_input` call whose
`wait_change` watched it, 27–57 ms over three rounds with `wgc`, 19–21 ms through
screen copies.

## Absolute game actions are bound to a frame

What: `mouse_to {x, y, image_id?}` in `windows_game_input` takes its image pixel from
one frame, places it in the game's client area through that frame's geometry, and is
checked against that frame right before the cursor moves.

Why: `image_id` defaults to "latest", and with frames arriving continuously (a
`screenshot: true` after every sequence, waits that keep frames) "latest" is a race;
game frames were exempt from every freshness check, so nothing noticed a window that
changed size or a menu that was gone.

How it mapped before: through the frame's stored screen rectangle. `ImageFrame.ToPhysical`
is `SourcePhysical.Location + image / Scale`, and a game frame's `SourcePhysical` is the
client area on screen at capture time, so a window that moved after the screenshot got
the cursor at the old screen position, in whatever lay there now (the pointer check
could still let it through when the moved window covered that point).

How it maps now (`GameFrameBinder`, core library): image pixel → client coordinate
through the bound frame's geometry (`SourcePhysical` relative to the client origin the
frame recorded, `ImageFrame.ClientOrigin`, divided by the frame's scale) → screen
through the window's current client origin (`ClientToScreen`). A frame of the whole
window (the ordinary window capture fallback) or of a clipped client area maps the
same way, since only its offset from the client origin matters.

The rules, all checked in the core right before the cursor moves, for every absolute
event (`stale_image` with `data.reason`, nothing of the event sent):

- the bound frame exists and is a game frame of this window, else `unknown_frame`
  (this replaces the old `unknown_image` / `no_screenshot` errors of `mouse_to`, and an
  image of another window is no longer mapped onto the game);
- the client area has the size it had when the frame was taken
  (`ImageFrame.ClientSize`), else `window_resized`;
- with `max_frame_age_ms` (per event, or once for the sequence) the frame is not older
  than that, else `frame_too_old`; the age counts from the refresh a captured frame
  was composed for (`FrameInfo.Shown`), or from just before a screen copy;
- with `verify: "patch"` (per event, or once for the sequence; the default
  `"geometry"` is the two checks above) the freshness gate's patch comparison
  (`Freshness.PatchCells` / `PatchChange`) runs on the game image: the square of 64
  logical pixels around the target (the monitor's DPI scale times the frame's scale,
  in image pixels) of the bound frame against the same cells of a new capture at the
  same image size; a change is `pixels_changed_at_target`. It is opt-in because a
  moving scene changes under every target.

A refusal stops the sequence at that event, releases what the sequence holds (the same
path as every other mid-sequence failure) and reports `executed` and `total` with
`image_id` and `reason`. The result's `bound` names, per absolute event that ran, the
frame it was bound to and that frame's age.

What frames retain for this: the client origin and size and the picture's timestamp
(a few bytes) on every game frame, and for the patch comparison the quarter-scale
luminance of the returned image (`ImageFrame.ImageLuma`, one byte per 4×4 image
pixels: 57,600 bytes at 1280×720, 86,632 at 1568×882) on the newest four game
screenshots only (`FrameStore.GamePatchFrames`; older ones drop it when a newer one
arrives), so at most about 350 KB at the default edge. `verify: "patch"` on an older
frame or a zoom is refused as `frame_too_old`: its pixels are no longer kept.
`ImageLuma` is computed only for images of exactly the client area (Windows.Graphics.
Capture or the screen copy), like the grid.

M9 moves and resizes the game window it started and reads the clicks from the side
channel. The development machine's cursor also moved by itself during these runs (14
one-pixel moves in 5 s with no test running: a hand resting on the mouse or a remote
desktop client), which can displace a click between `mouse_to` and `click`; a click
whose position check fails is run once more and logged, as the tests do for other
interference from outside.

## State-style game input with a dead-man limit

What: `windows_game_input` takes, instead of `events`, a `state {keys, buttons, tap,
look: {dx, dy, ms=100}, ttl_ms=1000}`: the complete input the game should have from now
on. The call applies it and returns at once; a dead-man limit releases everything when
no new state arrives within `ttl_ms` (100..10000).

Why: a model that drives a game frame by frame (look, decide, act) cannot hold W
through a sequence, because a sequence blocks until it is done and the model sees no
frame meanwhile; `keep_held` holds across calls but nothing ends the hold when the
model stops sending, except the 60 s cap. A state is the opposite contract: it holds
only as long as the model keeps renewing it.

How (`GameInputState`, core library, behind `GameInput.State`):

- Every state replaces the previous one completely. It is diffed against everything
  the game path holds (not only what the last state held, so it also replaces what a
  `keep_held` sequence left down), minus keys still down from a tap: releases first,
  then presses. A key or button the state lists that is still down from a tap is not
  pressed again and stays down.
- `tap` presses each key or button now and releases it 50 ms later on its own timer,
  without adding it to the held set. A held key cannot also be tapped (bad_request).
- `look` sends the relative movement on an 8 ms timer, each step everything due by
  now, so the steps add up to exactly dx, dy by `ms` however late a timer call comes.
  A new state stops a running look; what it had not sent is reported as
  `look_dropped`, never sent later.
- The limit runs on a timer: when it fires (or late; an early call re-arms for the
  rest), everything held is released and a look stops. An empty state releases
  everything and arms no limit. Each state with something held renews the 60 s cap
  of held game input.
- The timers come from a `TimeProvider` (the system's in the server), so the unit tests
  run the limit, taps and look on a manual clock at exact milliseconds. They are never
  the tool call's: the call has returned.
- A button press or tap is refused whole (`cursor_outside_game`, now checked in the
  core `GameInput.EnsureCursorOnGame`, which the event path uses too) while the cursor
  is not over the game; a state that would complete the kill-switch chord with its own
  modifiers is refused whole. A refused state changes nothing: the previous one stays
  in force with its limit.
- With events: a sequence starts from the held set and suspends the state's limit and
  look while it runs. Without `keep_held` it releases everything at its end, which ends
  the state; with `keep_held` what it leaves held is under the state's `ttl_ms` again,
  counted from its end. `state` and `events` are exactly one of per call (bad_request
  for both or neither); `release_all` is separate; `keep_held`, `max_frame_age_ms` and
  `verify` are refused with a state.
- Release paths: everything that releases all game input (the kill switch, the
  foreground watchdog when the game loses the foreground, `release_all`, a tool timeout
  or cancellation, server shutdown) goes through `GameInput.ReleaseAll`, which first
  ends the state (limit, look and pending taps). User activity seen by a state call
  releases what the previous state held. Held keys stay reported to the input watchdog
  process as before, so a killed server releases them within its 2 s.

Measured on the development machine (M9, Debug, in-process): a state call with one key
returned in 0.6 ms; under `ttl_ms` 1000 the game saw the key held 1005–1014 ms; after a
`keep_held` sequence under `ttl_ms` 400 the key came up 419–429 ms after the call
returned.

## Game-loop latency

`scripts/measure-game-latency.ps1` against the test target, 2026-12-19, run back to
back on the same machine state: "before" is the phase-2 code (commit 597cf3a, from a
clean export), "after" is Windows.Graphics.Capture with JPEG game frames. Both Debug
(the script's default) unless marked Release.

Machine: AMD Ryzen 9 9950X3D (16 cores), 94 GB RAM, NVIDIA GeForce RTX 5090 (driver
32.0.16.2114, 60 Hz), also an AMD Radeon iGPU and a Parsec virtual display adapter;
Windows 11 Pro 10.0.26300; .NET 9.0.124 SDK building net8.0. Displays: two 3840×2160
monitors at 288 dpi (300 %), the primary at (0,0). A person was logged in, with other
applications open.

Input to state and input to pixel are measured from the core `GameInput.KeyDown` call
(the injection itself); screenshot stages come from the audit `timing`; frame age is
the time from the QPC stamp in the captured frame's strip to the return of the tool
call; the loops run a `key` tap (50 ms hold) plus `screenshot: true` back to back for at
least 5 s and 30 calls. Cells are median (p90), 30 or more samples each.

Flat scene, OpenGL (the only target the phase-2 script measured):

| Measurement | 1280×720 before | 1280×720 after | 3840×2160 before | 3840×2160 after |
|---|---:|---:|---:|---:|
| method | screen-client | wgc | screen-client | wgc |
| screenshot: capture (ms) | 13.4 (20.7) | 0.4 (0.6) | 49.5 (57.5) | 1.0 (1.2) |
| screenshot: frame wait (ms) | — | 0.0 (0.0) | — | 0.0 (0.0) |
| screenshot: scale (ms) | 0.0 (0.0) | 0.5 (0.7) | 66.5 (78.9) | 17.1 (17.3) |
| screenshot: encode, default format (ms) | PNG 5.6 (7.1) | JPEG 1.3 (1.7) | PNG 8.9 (10.7) | JPEG 2.0 (2.3) |
| screenshot: bytes, default format | 27,932 | 46,902 | 32,728 | 57,421 |
| screenshot: PNG encode, `format: "png"` (ms) | 5.6 (7.1) | 5.5 (6.3) | 8.9 (10.7) | 8.7 (10.1) |
| screenshot: whole tool call, in-process (ms) | 21.9 (30.2) | 3.2 (3.9) | 142.8 (155.2) | 20.8 (21.5) |
| frame age at return (ms) | 21.5 (23.0) | 26.5 (34.0) | 3,241.5 (5,185.0) | 1,313.5 (1,847.0) |
| frames behind the game at return | 1 (1) | 1 (1) | 194 (311) | 74 (105) |
| input to state (ms) | 1.1 (1.4) | 1.0 (1.2) | 1.0 (1.2) | 1.0 (1.2) |
| input to pixel (ms) | 24.0 (29.2) | 25.9 (36.7) | never (frozen) | never (frozen) |
| loop in-process: ms per call | 215.8 (221.0) | 116.2 (118.8) | 331.6 (352.4) | 356.8 (359.8) |
| loop in-process: rate (calls/s) | 4.72 | 8.97 | 2.99 | 2.84 |
| loop stdio: ms per call | 213.9 (217.2) | 115.8 (119.2) | 337.3 (350.1) | 346.3 (360.8) |
| loop stdio: rate (calls/s) | 4.77 | 8.91 | 2.96 | 2.87 |

Release build, same targets, also back to back: the 4K scale stage 67.0 → 2.6 ms (the
Debug figure above is the unoptimised JIT; `FrameScaler` alone scales 3840×2160 to
1568×882 in 1.6 ms in Release), the 4K screenshot call 142.9 → 5.9 ms, the 1280×720
call 23.8 → 3.1 ms, frame age at 1280×720 24.0 → 17.5 ms, input to pixel 26.1 → 15.2 ms,
the 1280×720 loop 214.4 → 116.1 ms (4.76 → 8.94 calls/s; stdio 4.66 → 8.93) and the 4K
GL loop 335.7 → 340.3 ms (2.99 → 2.97 calls/s).

Borderless full screen through a Direct3D 11 flip-model swap chain (`--dxgi`), after;
the screen copy column comes from one throwaway run of the same calls with
`capture: "screen"` on this code (the old path, not part of the script):

| Measurement | screen copy | wgc, Debug | wgc, Release |
|---|---:|---:|---:|
| screenshot: whole tool call (ms) | 120.4 (147.2) | 21.1 (21.8) | 5.6 (6.1) |
| frame age at return (ms) | 124.0 (154.0) | 65.0 (71.0) | 49.0 (55.0) |
| frames behind the game at return | 7 (8) | 2 (3) | 1 (2) |
| input to pixel (ms) | — | 43.7 (50.5) | 43.8 (50.4) |
| loop in-process: ms per call | 311.6 (323.3) | 132.5 (133.9) | 116.3 (117.6) |
| loop rate in-process / stdio (calls/s) | — | 7.85 / 7.90 | 8.92 / 8.60 |
| `screenshot: true` newer than the last event | 30 of 30 | M9: 5 of 5 per run | — |

Detailed scene (`--detail`), after, JPEG against `format: "png"`:

| | 1280×720 window | 3840×2160 GL full screen → 1568×882 | 3840×2160 flip model → 1568×882 |
|---|---:|---:|---:|
| JPEG bytes | 489,362 | 423,123 | 422,291 |
| JPEG encode (ms) | 3.6 (4.8) | 3.6 (4.1) | 3.5 (4.0) |
| PNG bytes | 2,332,292 | 4,185,264 | 4,185,872 |
| PNG encode (ms) | 40.3 (42.8) | 73.9 (78.6) | 72.2 (78.4) |
| loop rate in-process / stdio (calls/s) | 8.80 / 8.32 | 2.85 / 2.82 | 7.58 / 7.58 |

Where a loop call's time goes (1280×720 flat window, Debug). Before, 215.8 ms: the
injection 62.7 ms; a fixed `Task.Delay(120)` after the sequence ("let the last input
reach a frame before looking"); the screenshot, about 22 ms; about 11 ms more by
subtraction (the delay's timer rounding, dispatch, audit). After, 116.2 ms: injection
64.1 ms, waiting for the first frame after the sequence 43.1 ms, capture + scale +
encode 2.6 ms, the rest of the audited call 0.5 ms, and about 6 ms outside the audited
duration. The waits in the game path and what happened to them:

- The fixed 120 ms after the sequence: removed for `wgc`; the first-frame-after rule
  replaces it and waits as long as the game takes (43 ms median at 60 fps, set by the
  three-refresh margin). The screen copy and the window capture keep it as "no earlier
  than 120 ms after the sequence", since they cannot tell an old frame from a new one.
- The hold of a `key` tap (25 ms slices, checking for user activity): the 50 ms the
  call asked for, measured 62–64 ms because `Task.Delay` rounds up to the system timer
  (15.6 ms). It is the input itself; unchanged.
- 30 ms after `mouse_to` (a frame for the game to see the cursor before a click) and the
  pacing of wheel notches and typed characters: between events, not after the sequence,
  so the rule does not replace them; unchanged and not in this loop.

Where the new path is not faster: OpenGL in borderless full screen stays frozen (see
"Capture: which path for which window"), and its loop got slower (331.6 → 356.8 ms in
Debug, 335.7 → 340.3 in Release), because no frame ever arrives after the input, so
every call waits the full 250 ms where the old path waited a fixed 120 ms. Frame age
and input to pixel at the default window size are the same within noise (the game's
frame rate and composition set them, not the capture). On the flat scene JPEG is larger
than PNG (46,902 against 27,610 bytes at 1280×720); `format: "png"` remains for that.

### Waits, frame binding and the state loop

`scripts/measure-game-latency.ps1`, 2026-12-19, same machine, Debug: "before" is commit
4af7a4d (before change-driven waits), "after" is the state interface on top of the
waits and the frame binding. The script now also runs a state loop: `state {keys: ["x"],
ttl_ms: 500}` + `screenshot: true` per call, back to back, the way a model drives a game
frame by frame. Cells are median (p90) ms per call, then calls per second.

| Loop | before, in-process | after, in-process | before, stdio | after, stdio |
|---|---:|---:|---:|---:|
| events, 1280×720 flat | 115.7 (131.1), 8.58/s | 119.4 (131.0), 8.35/s | 117.4 (129.0), 8.47/s | 119.2 (138.4), 8.13/s |
| events, 3840×2160 GL flat | 350.6 (358.4), 2.86/s | 352.5 (360.7), 2.83/s | 354.4 (360.3), 2.83/s | 355.4 (358.8), 2.84/s |
| events, 1280×720 detailed | 118.0 (131.3), 8.44/s | 118.8 (131.7), 8.37/s | 125.0 (135.9), 7.95/s | 130.8 (145.3), 7.68/s |
| events, 3840×2160 GL detailed | 351.6 (361.2), 2.85/s | 354.8 (368.8), 2.82/s | 357.8 (364.6), 2.80/s | 357.1 (365.0), 2.79/s |
| events, flip model flat | 132.7 (147.9), 7.57/s | 136.4 (163.3), 7.12/s | 133.8 (148.8), 7.46/s | 139.7 (163.9), 7.01/s |
| events, flip model detailed | 133.3 (148.0), 7.51/s | 132.9 (150.9), 7.37/s | 142.0 (155.2), 6.97/s | 141.3 (155.7), 6.93/s |
| state, 1280×720 flat | — | 53.8 (65.3), 18.09/s | — | 56.7 (72.3), 16.97/s |
| state, 3840×2160 GL flat | — | 282.0 (293.2), 3.52/s | — | 285.6 (292.1), 3.50/s |
| state, 1280×720 detailed | — | 56.9 (70.1), 17.26/s | — | 50.2 (52.9), 19.22/s |
| state, 3840×2160 GL detailed | — | 285.9 (292.1), 3.49/s | — | 291.3 (298.2), 3.51/s |
| state, flip model flat | — | 68.6 (84.6), 13.63/s | — | 69.8 (86.4), 13.55/s |
| state, flip model detailed | — | 74.6 (84.4), 13.37/s | — | 80.8 (92.8), 12.23/s |

Where a call goes, 1280×720 flat window, in-process: the events call before 63.4 ms
injection (the 50 ms tap), 45.0 ms waiting for the first frame after it, 5.9 ms capture +
scale + encode, 0.4 ms rest; after 63.2 / 45.3 / 6.9 / 3.7 ms. The state call 0.0 ms
applying the state, 43.4 ms waiting for the first frame after it, 6.1 ms capture + scale +
encode, 3.3 ms rest. A state loop is about twice the events loop's rate because nothing in
it waits for the input: the key stays down between calls, and only the frame wait (three
display refreshes after the call) remains. In borderless full screen with OpenGL the
capture stays frozen, so both loops wait the full 250 ms for a frame that never comes.

What got slower: the rest of the audited call, 0.2–0.8 ms before and 3.3–5.6 ms after
(the screenshot call alone 7.7 → 10.6 ms at 1280×720, 23.7 → 28.0 ms at 3840×2160). Every
game screenshot now reduces its image to the 192×120 grid (the `since` baseline of a
change-driven wait) and to quarter-scale luminance (the patch check of `verify:
"patch"`), between the scale and encode stages and outside both timings: two passes over
the image, unoptimised in Debug. In a Release run of the same script (after only) the
rest is 1.1–2.4 ms; the 1280×720 flat loops run at 116.8 (135.6) ms, 8.32 calls/s for
events and 49.9 (52.4) ms, 19.65 calls/s for the state loop (19.61 over stdio), and the
3840×2160 GL state loop at 268.0 (280.5) ms, 3.71 calls/s.

Publish size: the self-contained win-x64 publish (`scripts/publish.ps1`'s command) grew
from 152,722,039 bytes in 254 files to 179,391,781 bytes in 256 files (+26.7 MB,
+17.5 %): `Microsoft.Windows.SDK.NET.dll` (the Windows SDK projection, 26 MB) and
`WinRT.Runtime.dll`. The hand-written Direct3D interop added no file.

## The held-input watchdog outlives a tree kill

What: the held-input watchdog (`InputWatchdog`, `InputWatchdogProcess`, `InputWatchdogLaunch`, core library) was a
child of its host. A kill of the process tree (`taskkill /F /T` of the host or of the program that started it, a
job object that ends its processes when it is closed) ended it in the same sweep, and a held W stayed down in the
game. Now the host starts a copy of its executable with `--input-watchdog`, the starter, which starts the
watchdog, a second copy with the same standard input, and exits. The first hold waits for that hand-over.

Why: the game driver is a second host that holds input at five to ten steps a second and is started and stopped
by a harness; for it a stuck key after a tree kill is the expected failure, not a rare one.

How:

- A tree walk follows parent process ids. The watchdog's parent is the starter, which has exited before the
  host's first down event goes out, so a walk from the host or from anything above it does not reach the
  watchdog. The host waits for the starter's exit (normally one .NET start, about 40 ms; at most 2 s, after which
  the starter is ended and the start counts as failed: one stderr line, the input goes out, the next hold tries
  again). Nothing has been written to the pipe before the hand-over, so an abandoned watchdog reads end of input
  with no line and sends nothing.
- Both copies get the same command line, the quoted executable and `--input-watchdog`, so a host's entry point
  keeps its one branch `args is [InputWatchdog.Argument]` → `InputWatchdogProcess.Run()`, and the server's
  `Program.cs` did not change. Which copy is which comes from the environment: the starter sets
  `INPUT_WATCHDOG_STARTER` to its own process id for the copy it starts, and a copy is the watchdog only when that
  variable names its parent; a variable a host inherited names some other process, so that host's copy still
  starts as a starter.
- The starter's exit code is the watchdog's process id (the negated Win32 error when it could not start it); the
  host opens that process for `inputWatchdog` in `windows_status` and to notice a dead watchdog before the next
  line, as before. The watchdog's exit code is still the number of items it released.
- The channel did not change: one held-set line per change on the watchdog's standard input, an anonymous pipe
  whose only write end lives in the host and is not inheritable, so end of input means the host is gone however
  it ended. Each copy is started by `CreateProcessW` with `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` holding only the
  read end (no other handle of the host is inherited, which replaces clearing the inherit flag of the host's
  standard handles before `Process.Start`) and with `DETACHED_PROCESS` (no console: no window, no conhost).
- The host starts the starter with `CREATE_BREAKAWAY_FROM_JOB`. Where its job allows breakaway
  (`JOB_OBJECT_LIMIT_BREAKAWAY_OK`; with `SILENT_BREAKAWAY_OK` every child is outside anyway), the starter and the
  watchdog it starts are outside that job, and closing the job ends the host alone. Where the job does not,
  Windows answers `ERROR_ACCESS_DENIED` and the starter is started again without the flag, inside the job.

Limit: a job with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` and no breakaway permission ends the watchdog together with
the host, and what was held stays down (M6 asserts this outcome). Tried, in a process put in such a job: the
breakaway flag is refused with `ERROR_ACCESS_DENIED` (5); a plain start lands in the job; a start with
`PROC_THREAD_ATTRIBUTE_PARENT_PROCESS` naming a process outside the job is created outside it. That last one is a
spoofed parent: it overrides the job owner's explicit choice that nothing leaves the job, it looks like process
hiding to security software, and the only process outside the job a host can name is the program that started it
(whose tree kill then takes the watchdog) or an unrelated one. It is not used.

Weighed and not taken: giving the watchdog a placeholder parent of its own with `PROC_THREAD_ATTRIBUTE_PARENT_PROCESS`
(a few milliseconds instead of one .NET start, but a spoofed parent, and the pipe would have to be duplicated into
the placeholder); a named pipe (only needed with another parent; the inherited pipe reaches the watchdog through
the starter); the watchdog also waiting on a handle of the host (the pipe's only write end is in the host already);
`CREATE_BREAKAWAY_FROM_JOB` alone (covers the job, not a tree walk). Nothing hides a process: both copies are
created by their real parent with plain `CreateProcessW`, and the watchdog's recorded parent is a process that has
exited, as for any program whose launcher exited.

Measured on the development machine (Debug build; a harness outside the repository drives `InputWatchdog`'s first
hold; 20 starts each, medians): first hold to watchdog ready, that is until the call returns and the down event
may go out, 1.6 ms before (the watchdog created, not yet running, and inside the host's tree) and 42.7 and 43.3 ms
after in two runs (p90 46.8 ms; 56.4 ms, p90 66.6, in an earlier run while other builds ran); an empty .NET 8
console app starts and exits in 39–50 ms here, so the difference is the starter's runtime start. First hold to the
watchdog having read the line and exited at end of input: 50–52 ms before, 78–80 ms after. Reporting a held set:
4.5–6.2 µs before, 5.6–5.8 µs after. Working set of the watchdog: 23.4 MB before, 23.8 MB after (and no conhost
child any more). M6 in three runs, from the kill to the key-up the game saw: TerminateProcess of the server
8.0–10.7 ms; `taskkill /F /T` of the server 128.2–147.1 ms and of its launcher 123.6–191.8 ms (both include the
taskkill run); a job with `BREAKAWAY_OK` or `SILENT_BREAKAWAY_OK` closed 7.9–13.5 ms. 50 clean start-and-stop
cycles of a server that held and released a key: the watchdog exited 11.2 ms before the server (median), at most
8.5 ms after it, and none was left.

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
(`ScreenCapture`, `WindowSampler`, `GameCapture`, the game frame source
`WgcFrameSource` with `Direct3D11` and `FrameScaler`, `Monitors`, `ImageFrame.cs`, the pure
settle logic `ScreenSettle`/`SettleTracker`/`ScreenChange`, the pure freshness
comparisons `Freshness`, the change-driven waits `FrameWatcher`/`GameWatch`/`GameGrid`, the frame binding of
absolute game actions `GameFrameBinder`), input (`Injector`, `HeldInput`, the state applier `GameInputState`,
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

## The game driver

**Shape.** A third project, `src/FlaUI.Mcp.Game` (executable `FlaUI.Mcp.Game`), references the core
and `src/FlaUI.Mcp.Protocol` and nothing that carries UI Automation; a unit test checks its
references and its output folder. What it shares with the server moved rather than being copied:
the MCP stdio transport, protocol types and result shapes went to the small library
`FlaUI.Mcp.Protocol` (the core is defined as having no MCP layer; `McpServer` takes an
`IMcpToolHost`, which the server's `ToolRegistry` and the driver's `DriverTools` implement), and
the window lookup (`WindowDirectory`), game-window resolution (`GameWindows`) and game-frame
building (`GameImages`) went to the core. The tool registry stays in the server because its
context needs `SafetyGate`. One executable, three ways to run: no arguments is the MCP server
`windows-game`, `run ...` is the same loop from the command line, `--input-watchdog` is the
watchdog branch, first in the entry point as in the server.

**Why a driver at all.** In the audit log of five real game sessions (311 calls) the median time
between calls outside the server was 16.6 s: the model round trip through the harness is the
cost, not the server. The driver keeps the harness out of the loop; MCP is only start, goal,
say, status and stop.

**The loop** (`GameRun`, with engine, window, frames, input, user activity and recorder behind
interfaces, so the unit tests run it on plain objects and a scripted engine): check the window,
take the step's frame from the frame ring, send it as one turn, parse the one line, apply it,
record the step. The loop has no sleep of its own; its rate is the capture timer's
(`frameIntervalMs`, 500: two steps a second), because a step answers a frame taken after the line
before it was applied: the model sees what its line did. Frames taken while a turn is in flight
stay in the ring and the step takes the newest one taken after its action, so a step's period is
a whole number of intervals. After a pointer action a frame that shows no change is passed over
unless it was taken at least `pointerSettleMs` after the action; after a line that held nothing,
an unchanged picture is not looked at again for `idleRecheckMs`, so a static menu does not fill
the context. A 25 ms monitor checks the pause conditions while a turn is in flight; a pause or
stop releases input at once and a reply that arrives afterwards is not applied.

**The frame ring** (`FrameRing`, `FrameProducer`, `ChangeDetector`). A timer takes one frame every
`frameIntervalMs` (the first at once) and only while the run is running: a paused run takes none,
because without Windows.Graphics.Capture a game that is not in front shows whatever covers it.
500 ms is the rate the loop was measured to hold on the live engine while it serves other
requests too (a 448-wide frame turn took 0.14 to 0.35 s wall under that load); the 9.4 steps a
second of "Latency" below are not that loaded engine's number. The grabber scales to the frame
size and encodes into its one reused buffer as before; the ring copies the bytes into an entry of
its own, so a reader may keep an entry for as long as it likes. `ringFrames` is 120: the last
60 s, about 4 MB of JPEG at 448×256. The ring is a store, not a model session: the engine caches
a picture's encoding by its content, so a tier that sends a kept frame again pays almost nothing,
where a session as frame memory would cost a slot and a generation per frame. Every entry carries
the change detector's verdict: the frame's 64×36 grayscale thumbnail (mean luminance per cell,
the core's `ImageOps.Thumbnail`) against the thumbnail of the ring's last keyframe, as a mean
absolute difference from 0 to 255. From `changeThreshold` (2.0: frames of an idle Minecraft scene
differ by under 1, of a moving one by over 5; to be tuned) the frame is `changed` and is the
keyframe from there on; comparing with the keyframe instead of the frame before also catches a
picture that drifts slowly. A frame with nothing to compare with (the first, another size, a source
without a thumbnail) counts as changed. A capture that fails is tried again after 50 ms, and ten
failures in a row stop the run, as before. In `run.jsonl` a step's `frame` object gains the ring
frame it answered: `n`, `tick` (the capture tick, UTC), `age_ms` (when the step used it),
`changed` and `diff`; the stages `capture` and `encode` are now that frame's cost on the timer,
inside `frame_wait` and outside `total`. The status gains `idle_steps` and `frames_captured`.

**The default loop idles.** When the model's last line was `.` or `wait`, that line holds
nothing, the picture has shown no change for `idleRecheckMs` (counted from the frame last
answered or skipped) and there is nothing new to tell (no new goal, no note about the last line),
the step sends no turn: the same picture in the same context would get the same line. It is
written to `run.jsonl` as a step with outcome `idle` (no line, no tokens, the number of the last
answered step), and while the run idles a `GET` of the session keeps the connection, as in a
pause. A changed frame, a new goal, a note or a world state with a salient event (below) ends
the idling with the next frame. Two cases are
sent on purpose. A `.` that renews held keys: skipping it would either let the dead-man limit
release the keys or renew input on a picture the model has not seen, and a held key on a still
picture (walking into a wall) is where the model must be asked again. A line that holds nothing
but is neither (`tap e`, `type ...`): the unchanged picture is sent once more after
`idleRecheckMs`, as before. The dead-man limit has to outlast a step: with `deadManMs` 1000 and
`frameIntervalMs` 500 a held key survives a turn of up to one interval; a turn that takes longer
makes the step's period two intervals and the limit lets the key go until the next line.

**The slow tiers** (`TierSession`, `WorldModelTier`, `OrientationTier`, `PersonaTier`). Beside the policy
session a run keeps up to three more, each on a `SessionEngine` of its own (one kept-open
connection per session, as for the policy) and on a task of its own; the engine admits them next
to a policy turn. The run is their supervisor: it starts them with the capture timer, stops them
and deletes their sessions before its own at the end, and is the only place they meet the
policy. A policy step reads what a tier last published under a lock and never waits for a turn
in flight; a tier's engine failure is the tier's (the world tier tries again 1 s to 8 s apart,
the orientation tier at its next pass) and neither pauses nor stops the run, except that a key
the engine refuses ends the tier, as it ends the run through the policy. Their sessions are
created with `reasoning_effort: "none"`, temperature 0.2 (the persona's 0.7),
no `stop`, and a `response_format` of type `json_schema` with `strict: true`, so the reply is
one JSON object of the tier's format (the format's `maxLength` and `maxItems` are enforced by
the engine's grammar: a text over its limit ends there). What they share is `TierSession`: the
session is created at the tier's first turn; a reply that is no JSON object (cut off at the
token cap, `rejected:length`, or anything else, `rejected:invalid_json`) is taken out of the
session again with `truncate` and not published; a session the engine lost (404) is created
again with an opening the tier gives; and at the tier's share of `contextBudgetTokens` the
session is cut back to its opening and the next turn carries the last exchanges again ahead of
its own message, pictures included (the engine truncates to a prefix only, so "the system
message and the last n turns" is that prefix plus a resend, and a picture the engine has seen
costs almost nothing a second time). Every turn of a tier is one line in `run.jsonl` (`tier`,
its number, `at_ms`, `outcome`, `ms`, `tokens`, `messages`; never an audit line) and, with
`recordEpisode`, a record of the episode log.

*The world model* (`worldModelOn`, default true) is shown the ring's frames and keeps a small
state of the game. Format `world_state`: `state` (what the newest picture shows, up to 160
characters), `events` (up to 3 of `kind` damage, death, discovery, mob, chat, block_change,
prediction_miss or other, `text` up to 60 characters, `salient`), `predict` (up to 2 of 50
characters) and `check` (`verdict` confirmed, refuted or unclear and up to 40 characters why:
its predictions of the turn before against these pictures). The token cap is 280: the largest
reply those limits admit is about 245 tokens on one line, a usual one 90 to 180; a cap of 220
cut off one of five replies of the live model in a functional sample, and a reply that is cut
off is thrown away. A turn starts every `worldModelCadenceTicks` capture ticks (2: once a
second) when the frames since the last turn are not all the very same picture, and at once on a
frame the change gate marks as changed, but then not within `worldModelMinIntervalMs` (500) of
the start of the turn before. A turn shows the frames the session has not been shown yet, at
most 4 (the newest ones), and one line of text with their ages (`2 pictures, taken 0.6, 0.1 s
ago.`); the history is the session's. Its share of the budget is a quarter, and it keeps
`worldModelKeepTurns` (8) turns across a rollover. Every reply is published: it replaces the
state a policy step reads, its events go into a list the orientation tier reads from (the last
200), and it replaces `world-state.json` in the run folder. A session created again after a 404
opens with the system message and the last state as an exchange (`The world state so far?` and
that JSON) and its first turn shows the newest frame alone. The policy is told a state once: the
first policy turn after its publication carries the line `world-state (age 0.4 s): {…}` (the
age is the time since it was published; a segment's first turn always carries the current
state, because the context forgot it), and the policy's system prompt says what the line is
when the tier is on. A new state with a salient event counts as news for an idling policy; one
without does not.

*The orientation tier* (`orientationOn`, default true) keeps the long view and sees no
pictures. Format `orientation`: `summary_update` (the whole summary written again, up to 600
characters), `goal_status` (on_track, done, blocked, stalled) and, optional, `new_long_goal` and
`plan_note`; token cap 320. A pass comes every `orientationIntervalS` (60), and when the run
falls still: at the first idle step of an idle stretch and when the run leaves Running for a
pause that is not the engine's. A pass that stillness asks for is skipped when the world tier
reported no event since the last pass or the last pass is less than 10 s ago (a policy that
waits on a moving picture falls idle again and again); the interval's pass is skipped only
while the run is paused and nothing was reported. There is no pass at the run's end. A pass
reads the standing goal, the summary so far (`(none yet)` at first), the run's time, the world
tier's events since the last answered pass (the newest 40, each with its time and `(salient)`),
the latest state and the persona's memory candidates since the last answered pass (`persona
candidates: ...`: what its note impulses asked the character to remember; `(none)` without
any, and always without a persona). Its
summary replaces `long-term-summary.json` in the run folder (`summary`, `goal_status`, `goal`,
`plan_note`, `pass`, `trigger`, `at_s`). A `new_long_goal` that differs from the standing goal goes through the run's own goal
path, the one `game_goal` uses, so the policy reads `new goal: …` in its next turn, and the
run event `game_run_goal` says `by: orientation` with the goal it replaced; a goal that was set
while the pass was in flight is not replaced by that pass. Its share of the budget is an eighth, it keeps 4
passes across a rollover, and a session created again opens with its last reply as an exchange.

*The persona tier* (`personaOn`, default true) is the character's voice and its impulses, and
the one tier a person speaks to. It takes a turn only when it is stimulated: by a line of the
player (`game_say`, or `say <text>` on the command line's standard input) or by an event the
world model marked `salient`. Without a stimulus there is no turn and, before the first one, no
session and no connection: the default loop costs nothing (the unit test counts the engine's
connections). No two turns start closer than `personaMinIntervalMs` (2000), counted from when a
turn's request goes out: the first stimulus after a quiet spell is answered at once, and what
arrives within the interval of a turn is answered together by the next one, which starts when
the interval is over. Format `persona`:
`speech` (up to 200 characters, `""` to stay silent) and `impulse` with `kind` (none,
goal_change, goal_adjust, attention, note), `durability` (momentary, persistent) and, optional,
`new_goal` (up to 160 characters) and `target` (up to 120). Temperature 0.7, the voice's; token
cap 200 (the largest reply the limits admit is about 150 tokens on one line; the live model's
replies in a functional sample took 38 to 55). The system message is the character
(`personaBrief`; by default a Minecraft companion called Moss) and what the format's parts are
for; a turn's text is the standing goal, a momentary goal in flight, the player's lines (each
one line, cut at 400 characters), the salient events since the last turn (the newest 20) and
the world model's latest state. The conversation is the session's own history: its share of
the budget is an eighth, it keeps 10 exchanges across a rollover, and the same 10 are
`persona-memory.json` in the run folder (`exchanges`: `at_s`, `input`, `reply`), with which a
session the engine lost is created again.

The tier applies nothing itself: the run, as supervisor, is given the impulse and the goal the
turn read, and what it did is the turn's `applied`. `goal_change` and `goal_adjust` go through
the goal path of `game_goal` and are applied only while the goal still is the one the turn read
(a goal set meanwhile stands, `goal kept: ...`); the run event `game_run_goal` says
`by: persona` with `kind` and `durability`. `attention` becomes a line `focus: <target>` in the
next policy turn's text, once, and ends the policy's idling as a new goal does (the policy's
system prompt is unchanged). `note` joins the run's notes, where the policy's own `# note`
goes: it shows in the status and travels in the carry-over of the next context segment; it is
also a memory candidate of the next orientation pass, whose summary outlasts the notes' 300
characters. `none` changes nothing. An impulse that names nothing it needs does nothing (`nothing: ...`), except
that a goal impulse whose goal is in `target` is taken as that goal: the format has both fields
for every kind, and the live model put the goal there until the prompt said which field
belongs to which kind.

*The goal has two levels.* The standing goal comes from `game_start` and `game_goal`, a new
long goal of the orientation tier, and a persistent goal impulse of the persona. The goal the
policy pursues is the standing goal unless a momentary goal of the persona is in flight; the
status then shows it as `goal` and the standing one as `standing_goal`. The next orientation
pass ends a momentary goal: the pass is told of it (`momentary goal by the persona: ...`, and
its system prompt says what that line is when the run has a persona), and after it the
standing goal counts again and the policy is told so (`game_run_goal` with
`reason: momentary_over`), unless the pass names a new long goal, which may be the momentary
goal itself, made the standing one. A run without an orientation tier never ends a momentary
goal by itself. A goal that changes before the policy's first turn is simply the goal that
turn starts with. The run counts the goal's settings and remembers which one the policy was
told, so a goal that a tier sets while the turn telling the goal before it is in flight is told
by the next turn (a flag cleared by that turn's answer would lose it).

`game_say` waits for the persona's reply for `personaMinIntervalMs` plus `turnTimeoutMs` (the
longest a held stimulus and one whole turn take) and answers `speech`, `impulse`, `applied` and
the goal as it then is; a reply that takes longer is answered `queued: true` and shows in the
status when it is there. Text is not input: `game_say` touches neither the game nor the pause
states (M10: no `user_input` pause, the held key stays held). Refusals: `no_run`,
`persona_off`, `bad_request`, `persona_failed` (the turn that carried the line failed, with
the failure's name).

*The prediction self-check.* Every world reply says whether the predictions of the turn before
held (`check.verdict`: confirmed, refuted, unclear). The verdict is written with the turn, in
`run.jsonl` (`check`, `miss`, `misses_in_row`, `at_once`) and in the episode (`check`, `miss`),
and the run cross-checks it against the pixels (`PredictionCheck`). The rule:

- A refuted verdict is a *prediction miss* when the turn before predicted something and the
  picture did not change between the prediction and the pictures that refuted it: no frame
  after the predicting turn's newest one passed the change gate (it has the same keyframe). The
  game did nothing that could have surprised the model, so its picture of the game was wrong.
  A refuted verdict after a change is the game moving on, and no miss.
- Misses are counted in the status (`world.prediction_misses`) and in a row. A confirmed verdict
  ends the row; so does the second unclear verdict in a row. One unclear verdict, and a refuted
  one after a change, leave the row as it is.
- From the third miss in a row the world tier's cadence is raised: that miss and every further
  one asks for one turn at once, which goes out with the next captured frame whatever
  `worldModelCadenceTicks` says and however still the picture is (the rate limit
  `worldModelMinIntervalMs` still holds). When the row ends, the cadence is the usual one again.

*What can be salient.* A salient event ends the policy's idling, stimulates the persona and, for
damage and death, begins the combat burst, so it has to be rare. Only events of the kinds
damage, death, discovery, mob and chat can be salient; a `salient: true` on a block_change, a
prediction_miss or an other does not count (the reply itself is kept and told as it was
written). The world prompt says the same: salient is for what the player must react to at once
or will want to remember, the three kinds are never salient, nothing is salient twice, most
events are not. This is the outcome of a tuning pass on the game test target (there are no
Minecraft frames to tune on): with the prompt before it, the live model reported the bar that
moves by itself in that scene as a salient block_change in 113 of 114 world turns of a 60 s
run, which made the persona take 29 turns (its rate limit) and kept the policy from idling;
with this prompt, the same model marked 0 of 32 events salient on the same frames, and a 90 s
run had 0 salient events in 173 world turns and one persona turn, the one the player's line
asked for. `changeThreshold` stays 2.0: the test target's still scene differs by exactly 0
between frames, its scene with the moving bar by 1.5 to 5.4 (median 4.1; 5 of 181 frames under
2), its `--detail` scene by 17 to 46, so the gate separates still from moving there, and a
frame it misses costs one cadence period, not an event.

*The montage* (`montageOn`, default true). When an orientation pass begins, the run composes
one picture from the frame ring and the pass carries it as its one image (`Montage`): eight
frames sampled evenly from the oldest the ring holds to the newest (all of them when it holds no
more), four across and two down, oldest first in reading order, in a picture of the newest
frame's size, so it costs the pass what one frame costs a policy turn. A cell is a quarter of
the width and half of the height: the frame is drawn into its upper half at its own proportions
and the lower half says when it was taken, in whole seconds of the run, the clock the pass's
events are told in. The pass's text ends with the same times (`pictures: 8, taken at 11, 20, …
s`), and the system prompt says what the picture is (the last minutes at a glance; without the
montage the prompt is the text it was). One composition and one JPEG encode per pass (6 to 16
ms on the development machine for a 448x256 picture of 16 to 26 KB); a pass that is sent again
to a new session shows the same picture, and the pictures of the kept passes cost no new
encoding on the engine after a rollover. A ring whose frames cannot be drawn gives no montage
and the pass is text only. With the episode log the picture is `m-<n>.jpg` beside the frames.

*The combat burst* (`burstTicks`, default 10; 0 switches it off). When the world model
publishes a salient damage or death event, the next `burstTicks` capture ticks belong to the
fight: the policy answers every frame of them, also an unchanged picture after `.` or `wait`
(no idle step, no wait for the recheck time), and the event's text goes into its next turn as a
line of its own, once: `alert: damage: <text>` (the policy's system prompt is unchanged). A
further such event while a burst runs starts the count again. The burst takes hold with the
next captured frame; its begin is a `burst` line in `run.jsonl` (`after_frame`, `until_frame`,
`events`), and the status shows `bursts` and `burst_ticks_left`.

*The load governor* (`governorOn`, default true). The run shares its engine with whoever else
uses it and backs off while they do. Every 10 s it reads the engine's `GET /v1/status` on a
client of its own, with the run's engine URL and key (so the loopback rule S10 holds for it as
for the sessions); the route answers and closes, so each poll is a connection of its own. It
takes `concurrency.running` plus `concurrency.queued` (from an engine without them,
`activity.in_flight`) and subtracts the run's own turns: the engine counts every request it
serves, the run's four sessions among them (in the live run the status showed up to two
requests running and one queued that were all the run's), and a governor that counted those
would slow the run down for its own work. The run's turns are counted generously (every turn in
flight at any moment of the poll, or ended up to 50 ms before it), so what is left is certainly
others' load; a single request of another client can hide behind a turn of the run for one
poll, never the other way round. On two polls in a row with such load the run is *slowed*: the
capture timer's period is twice `frameIntervalMs`, which halves the policy's rate with it, and
the world model takes no turns (its frames stay unseen; the newest are its first turn
afterwards). The orientation and the persona tier go on as they are. On two polls in a row
without it the run is back at its own rate. A poll that fails says nothing and breaks both
rows; after three failed polls in a row a slowed run is let go; an engine whose status cannot
be read at all (no such route, no permission, another format) ends the governor for the run.
Every poll is a `governor` line in `run.jsonl` (`running`, `queued`, `own`, `others`,
`slowed`), every change a run event `game_run_governor`. The governor reads; it never posts and
never changes a setting of the engine.

The status gains `world` (`turns`, `published`, `failures`, `sessions`, `rollovers`,
`skipped_for_load`, `prediction_misses`, `misses_in_row`, `cadence_raised`, `checks`, `state` and
its `age_s`), `orientation` (`passes`, `failures`, `sessions`, `goal_status`, `plan_note`,
`summary`, `age_s`), `persona` (`turns`, `failures`, `sessions`, `pending`, and of the last
answered turn `speech`, `impulse`, `applied`, `stimulus`, `age_s`), `governor` (`slowed`,
`polls`, `failures`, `slowdowns`, `off`, and what the last poll read), `frame_interval_ms` (the
capture timer's period as it is now), `bursts` and `burst_ticks_left`; `game_run_start` says
which tiers and parts run and `game_run_stop` how many turns they took, with the prediction
misses, the bursts and the governor's polls and slow-downs.

**The episode log** (`EpisodeLog`, `gameDriver.recordEpisode`; off by default because it puts every
frame on disk). In the run folder: `episode.jsonl`, one JSON object per line, and every ring
frame as `f-<n>.jpg` (n in six digits; `.png` with that frame format). It holds what a replay
needs to send a tier's requests to an engine again without the game. Every record has `kind`,
`ts` (UTC) and `t_ms` (since the episode began):

| kind | fields |
|---|---|
| `episode` | first line: `version` (1), driver version, goal, window, profile, frame width and format, `frame_interval_ms`, `ring_frames`, `change_threshold`, `idle_recheck_ms`, `pointer_settle_ms` |
| `frame` | `n`, `file`, `changed`, `diff` (null: nothing to compare with), `keyframe`, `width`, `height`, `bytes`, `capture_ms`, `encode_ms`, `method` |
| `policy` | `tier` (`policy`), `op` (`create`, `turn`, `truncate`, `delete`, `idle`), `session`, `step`, `segment`, `frame` (n), `request`, `reply` (`line`, `finish`, `messages`, `usage`, `engine`; for the other ops the session's id and message count), `action` (the parsed line: `kind`, `keys`, `buttons`, `tap_keys`, `tap_buttons`, `look`, `pointer`, `x`, `y`, `text`, `note`), `result` (`applied`, `rejected:<error>`, `refused:<code>`, `not_applied`, `done`, `fail`, `opening`), `reason`, `why` (of a truncate), `error` (a turn without a reply), `ms` (the step's stage times) |
| `world` | `tier` (`world`), `op` (`create`, `turn`, `truncate`, `delete`), `session`, `frames` (the n of the frames the turn showed for the first time), `request`, `reply` (the reply's JSON object; for the other ops the session's id and message count), `reply_text` (instead of `reply`: the text of a reply that was no JSON object), `finish`, `usage` (`prompt`, `cached`, `completion`), `messages` (the session's count after the turn), `result` (`published`, `rejected:length`, `rejected:invalid_json`), `check` (the verdict of the reply's check of its last predictions) and `miss` (the run's cross-check of it), `why` (of a truncate: `budget`, `rejected`), `ms` (`total`, `first_token`, `decode`), `error` (a turn without a reply) |
| `orientation` | as `world` with `tier` `orientation` and no frames, `trigger` (`interval`, `idle`, `pause`), `montage` (the file of the pass's picture, when it had one) and `applied` (`goal: <text>` when the pass replaced the goal) |
| `montage` | the picture of an orientation pass, written before the pass's record: `n`, `file` (`m-<n>.jpg`), `frames` (the n of the ring frames it shows, oldest first), `times_s` (when each was taken), `width`, `height`, `bytes`, `compose_ms` |
| `impulse` | the persona tier's records: as `world` with `tier` `persona` and no frames, `reply` (`speech`, `impulse`), `stimulus` (`say`, `salient_event`, `say+salient_event`) and `applied` (what the run did with the impulse; absent for `none`) |
| `say` | a line of the player, written when `game_say` answers: `text`, `source` (`mcp`, `cli`), `speech` and `impulse` of the reply, or `queued` when the reply had not come (it is the `impulse` record that follows) |

Every kind is written by the tier it belongs to. A request is kept
exactly as sent without storing a frame twice: `request` has `method`, `path`, `parts`, `bytes`
and `sha256`, where `parts` is the body in pieces, a string for text as it was and
`{"frame": "f-000012.jpg"}` for the base64 of that file's bytes; a body with several pictures
(a world turn, or the turn after a tier cut its session back) names each in its place, and an
orientation pass names its montage the same way (`{"frame": "m-000003.jpg"}`). A reader
joins the parts and proves with the length and the hash that it has the body that was sent; M10
holds the rebuilt bodies against what the scripted engine received, request by request and
session by session. The client hands the log its last request (`IEngine.LastSent`: the body in
its reused buffer and where each image's base64 lies), so no body is built twice, and the API
key, a header, is never part of one. A rejected reply's `truncate` follows its turn in the log,
as on the wire. The replay harness is not part of this repository (a Python script beside the
engine's test tools): with `--canned` it rebuilds every body of a tier, answers each request
from the log only if it is the logged one at its place, keeps the session's message count as
the server does (per answered turn the messages its body carries and one for the reply), and
must get the logged timeline back exactly; with an engine URL it sends the same requests to a
session of its own and reports how the replies differ (for the policy tier: the action, the
line without its note; for the other tiers: whether each reply is the JSON its format asks for,
and which fields differ; for the world tier also the live events by kind with how many were
marked salient, and with `--system-file` a changed prompt is tried on the recorded frames, which
is how the salience pass above was measured).

**The engine client** (`SessionEngine`): one `SocketsHttpHandler` connection, HTTP/1.1, Nagle
off, the turn body built in a reused buffer with the frame's base64 written straight into it.
The session is created with `reasoning_effort: "none"` (fixed at creation on this engine; with
it the reply is the action line alone), `stop: ["\n"]`, `max_tokens` and `temperature` as
defaults, so a turn carries only its message. A tier's session is created with a
`response_format` instead of the `stop`, and may open with more than the system message; a
tier's turn may carry several pictures in its message and earlier exchanges ahead of it, and
its reply is read whole, not up to the first line's end. Usage, timings and the session's message count
arrive in the finish event. While paused or idling, a `GET` of the session every 15 s keeps the
connection (the server closes an idle one after 30 s; new loopback connections stall on the
development machine). Failures: unreachable pauses and retries, then stops after 30 s; 401
stops; a session that is gone is created again with the carry-over; a turn without a first token
in time is abandoned, three in a row pause as `engine_slow`, and no answered turn for 30 s stops
the run.

**The action grammar** (`ActionGrammar`, `ActionParser`; the system prompt is written from the
same definition): space-separated lower-case words. Keys and buttons to hold; a look as two
numbers at the end, dx with a sign (`+12 -3`; the sign is what tells a look from the digit keys,
dy may come without one), in units of `lookUnit` counts; `tap <key>`; `.` for "the same";
`wait`; `click|rclick|dclick|move x y`; `done|fail <text>`; `type <text>` with `allowText`;
`# note`. Measured on the engine's tokenizer: numbers cost one token per digit, a sign after a
space is one token, key names are one token each, so `w +5 0` is 5 tokens and JSON would be
about twice a plain line. Constrained output is not used for the policy: a JSON
`response_format` costs about 10 tokens more per reply (the slow tiers, whose replies are JSON
anyway, ask for theirs with `strict: true`). A state line maps onto the core's
`GameInputState` and is applied through it with `ttl_ms = deadManMs`; pointer actions go through
`GameFrameBinder`. A rejected line is not applied, is removed from the session with `truncate`,
and its reason is the next turn's text; five in a row end the run.

**Frames.** The client area through the core's game capture, cropped to the frame's aspect and
scaled in one pass to `frameWidth` by a height on the model's grid, taken by the frame ring's
timer. For Qwen4-35B-A3B the grid is 32 pixels and a picture costs (w/32)·(h/32) tokens: 448×256
is 112 tokens, and a step adds 126 prompt tokens plus the reply. JPEG quality changes bytes only,
not tokens or time.

**Context segments.** The conversation only grows, because the engine's cache is exact by
prefix. At `contextBudgetTokens` (32,000; a step is about 135 tokens, so at nine steps a second a
segment lasts about 25 s) the session is truncated
and the next turn carries goal, notes, the last actions and the elapsed time. Truncating to the
system prompt alone loses its cache: the engine resumes only where an earlier prompt or reply
ended. So each session opens with one text-only exchange and a segment keeps those three
messages; measured on the engine, the rollover turn then reads with 292 tokens cached in
140–170 ms instead of 160–200 ms uncached.

**Safety rules and what checks them.** S1 only game windows, S2 only in front and never taking
the foreground back, S4 a person's key or button pauses and the run resumes after the idle time,
S5 the dead-man limit, S8 the caps, the engine failures: `RunTests` (unit) and M10. S3 the kill
switch: wired as in the server (`KillSwitch`, `InputMonitor`, the same notification); not driven
by a test, because a chord press on the development machine reaches the harness's own server.
S6 the watchdog: M10 kills the driver's tree and its launcher's and reads the key-up from the
game. S7 the never-keys, `allowKeys`, `allowText`: `GrammarTests`. S9 one driver per machine (a
named mutex): M10. S10 loopback only: `GrammarTests` and M10. S11 frames on disk only with
`saveFrames` or `recordEpisode` (M10: a run folder without them holds `run.jsonl` and
`summary.json` and nothing else; the slow tiers add `world-state.json` and
`long-term-summary.json`, text only), S12 run events but no steps and no tier turns in the audit
log: M10. The frame ring, the change detector, the idle steps and the episode log:
`FrameRingTests` and `VisionLoopTests` (unit), and M10 at the default capture rate. The slow
tiers: `TierTests` (unit: the session's budget, loss and unusable replies with their episode
records; the world tier's cadence, rate limit and frames; what the policy is told; the
orientation tier's passes, triggers and goal), `PersonaTests` (unit: no turn without a
stimulus, stimuli close together as one turn, each kind of impulse, a momentary goal against
the next orientation pass, `game_say` answered and queued, a lost session opened again with
the conversation), `SupervisorTests` (unit: the prediction check's rule and the world tier's
turns at once; the kinds that can be salient; the montage's sampling, its cells and its place
in a pass and in the episode; the burst's frames, its end and its `alert:` line; the governor's
rows of polls, the run's own turns, the status client, and a run slowed and let go over HTTP)
and M10 with the three sessions of one run, `say` on the command line, `game_say` over MCP,
and all four sessions on the shipped configuration in one run. What M10 starts belongs to the
test host: the game test targets and the drivers are in one job object with
KILL_ON_JOB_CLOSE and BREAKAWAY_OK (the driver's held-input watchdog starts outside it and
outlives the driver to release what it held), so a test host that is aborted or killed takes
them along; a test that fails ends them itself, also the game that fails its first check.

**Latency** (2026-12-26, the development machine of "Game-loop latency", Debug build, game test
target `--detail` at 1280×720, frame 448×256 JPEG, Qwen4-35B-A3B NVFP4 on Basalt v0.11.0 with the
session API, one 20 s run, 115 steps): the step 105.8 ms median, 109.3 p90; capture and scale
2.2 ms, encode 0.3, request start to first token 90.4, first token to the end of the line 12.4
(the model wrote a 16-token line with a note every step), apply under 0.1, the rest 0.2. That is
about 9.4 steps a second against the 200 ms target. A run where the model answered `wait` showed
43 ms more per step: the wait for a changed picture after a line that holds nothing. Not
measured: other frame widths, a Release build, the flip-model full-screen target, a rollover on
the live engine. This paragraph describes the model-bound loop before P0 of the vision loop
(105.8 ms median, 9.4 steps a second, measured on the live engine that day), where a step took a
frame the moment the last one ended. P0 gates the loop by the capture timer (`frameIntervalMs`):
a step answers one frame of the timer. M10 at the default 500 ms (scripted engine, test target
`--detail`) shows the capture ticks of consecutive steps 492 to 514 ms apart (four runs, 24
gaps) and those of consecutive idle steps on a frozen picture 493 to 511 ms apart (three runs,
18 gaps); a frame of that scene is about 33 KB, 120 of them 4.0 MB. Not measured with the ring:
steps a second on the live engine. With both slow tiers beside the policy (M10, scripted engine,
`worldModelMinIntervalMs` above the run's length so that the cadence alone starts world turns,
`orientationIntervalS` 2; seven runs): the newest frames of consecutive world turns 990 to
1013 ms apart (28 gaps), orientation passes 1985 to 2000 ms apart (7), the policy's steps 492 to
515 ms apart (63 gaps), and the world state a policy turn was told 0.1 to 0.4 s old. On the
live model the two formats were only sampled for function, never for time: every reply of 5
world turns and 2 orientation passes was the JSON asked for, 89 to 123 completion tokens for a
world turn (its prompt grew by about 380 tokens a turn of two frames) and 86 to 91 for a pass. Not
measured: how long a world turn or a pass takes on an engine, and what they cost the policy's
step when they share it. The persona was sampled the same way (5 turns of the fixture
`persona-talk`, twice, the engine's four slots idle before and after): every reply the JSON
asked for, 38 to 55 completion tokens, the prompt 416 to 460 tokens at the first turn and about
105 more a turn. The engine's own timings in the finish events of those turns, indicative, live
engine under its normal load, not a benchmark: 41 to 58 ms prompt and 45 to 106 ms generation
for a turn into the cached session, 294 and 754 ms prompt for the two first turns. With the
scripted engine (unit test, `personaMinIntervalMs` 600, five runs): two lines and a salient
event sent 3 to 16 ms after a turn's request were answered by one turn whose request went out
605 to 609 ms after that request. The supervisor's parts on the scripted engine (unit tests,
frames every 50 ms): a burst of 10 ticks had 10 policy turns on its 10 frames and one of 4
ticks 4, each after `wait` on a still picture, and idle steps from the frame after; with the
world cadence at 4 ticks, turns of the cadence came 200 ms apart and the two turns the third
and the fourth miss in a row asked for 46 and 48 ms after the turn before; the capture period's
median was 47 ms alone, 94 ms while five requests of others were in the engine's status, and 47
ms again two clear polls later, with 6 world turns skipped (three runs alike). All four
sessions on the shipped configuration (M10, scripted engine, `orientationIntervalS` 3, two
runs): the policy's steps 495 to 514 ms apart (40 gaps) beside 20 world turns, 3 passes with
their montages, 2 persona turns and the governor's poll. A live run of the driver executable on
the game test target (2026-12-26, the engine's four slots idle before and after, 90 s, every
tier on, `orientationIntervalS` 20) was read for what flowed, not for time: 177 policy steps
and 4 idle steps, 173 world turns (171 checks confirmed, 2 unclear, no miss), 4 orientation
passes each with a montage of 8 frames, 1 persona turn, 8 governor polls (7 read, none with
load of others; 1 failed as unavailable and changed nothing), every reply of the three slow tiers the JSON asked
for, and the four sessions gone from the engine afterwards (GET 404). Not seen live: a burst
(the scene has no damage), a refuted check, and a slow-down by the governor.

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

