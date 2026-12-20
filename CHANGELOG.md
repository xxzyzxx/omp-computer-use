# Changelog

All notable changes to FlaUI-MCP will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- **A game-like test target, `tests/TestApps/GameTestApp`.** A bare Win32 window whose client area OpenGL draws at a steady frame rate, reading keys by scan code, mouse-look from Raw Input relative motion (`WM_INPUT`), buttons, wheel and typed characters. Every frame carries a strip of black and white cells with the frame number and the frame's QPC time (it still decodes after downscaling and JPEG compression), a reaction square that changes colour while a designated key is down, and a marker at the last click; a shared-memory side channel publishes what the game received (keys with press and release times, raw and injected motion totals, buttons, clicks at client coordinates, wheel, typed text, foreground). Options: window size and position, borderless full screen on a monitor, frame rate, cursor grab. The integration tests carry the strip decoder and the side-channel reader.
- Acceptance milestone M9 drives game mode against that window: `windows_game_status`, scan-code taps and timed holds (within 40 ms), raw mouse deltas that add up exactly, `mouse_to` from a screenshot plus `click` (within 2 physical pixels), wheel and text, `keep_held` / `release_all` / release on losing the foreground, `screenshot: true` showing a frame drawn after the last event, the `screen-client` capture, `game_exited`, and the held-input watchdog after the server is killed holding a game key. `scripts/run-acceptance.ps1` runs M1–M9.
- **Stage timings in the audit log.** Every call that captures or encodes an image adds `timing` to its audit record: `capture_ms`, `scale_ms`, `encode_ms`, `image_bytes` and `method`, omitting what does not apply (a clipboard image has no capture); `windows_game_input` adds `inject_ms` for its input sequence, and with `screenshot: true` also the stages of that screenshot. Tool results are unchanged.
- `scripts/measure-game-latency.ps1`: the game-loop latency harness. Against GameTestApp at its default window size and in borderless full screen it prints one Markdown table: the screenshot stages and tool-call time, frame age at return, frames the capture lags behind the game, input to state, input to pixel, and the loop rate of `windows_game_input` + `screenshot: true` in-process and over stdio. The baseline is in `DESIGN.md`.

### Changed
- **Source layout: the pixel, input and safety core is its own library.** Screen capture, input injection, game input, held-input tracking, the held-input watchdog, the kill switch, the user-input monitor and the audit log moved from `src/FlaUI.Mcp` into the new class library `src/FlaUI.Mcp.Core` (no MCP layer, no UI Automation), which the server references, so a second executable can share them instead of copying them. No tool, result, message, config key or default changed; publishing the server includes the library.
- The freshness gate's pure comparisons and their limits (patch size, patch and thumbnail change limits, the user-input check) moved from the server's `TargetResolver` to `Freshness` in the core library. Same arithmetic, same results.
- **Settle sampling reuses its pixel buffers.** Every sample of an action's settle probe or `windows_wait stable` allocated a bitmap of the whole window (17 MB for a 2,358×1,779 window, a second one when DWM stretches a window that is not DPI-aware) and a new 192×120 grid, about every 50 ms. A probe now allocates its buffers once (a GDI DIB section that `PrintWindow` draws into and the grid is read from directly, a stretch target, three grids) and no sample allocates a bitmap or a grid; the grids are identical. One sample of the WinForms test app (2,358×1,779, stretched) took a median of 29.2 ms and now takes 25.4 ms (60 samples each).
- `System.Text.Json` 10.0.16 (was 10.0.2, which carries the high-severity advisories GHSA-jhxf-6qff-p2jg and GHSA-mr7c-36pq-2g89). The integration tests use xunit 2.9.3, xunit.runner.visualstudio 2.8.2 and Microsoft.NET.Test.Sdk 17.14.2 (was 2.5.3 / 2.5.3 / 17.8.0, which pulled the vulnerable `System.Net.Http` 4.3.0 and `System.Text.RegularExpressions` 4.3.0 in). No project reports a vulnerable package.

### Fixed
- `scripts/run-acceptance.ps1 -ContinueOnFailure` stopped at the first failing milestone under Windows PowerShell 5.1, without printing that milestone's output: with `$ErrorActionPreference = "Stop"`, PowerShell 5.1 turns the first stderr line of `dotnet test` (where it writes failure details) into a terminating error. The script now runs `dotnet` with that preference relaxed, so with the switch every milestone runs, a per-milestone summary is printed and the exit code is 1 when any failed; without it the run still stops at the first failure.
- **`windows_game_input` could click or scroll another application.** Button and wheel events act at the cursor, so with the cursor beside a windowed game (or on another monitor) a `click` or `scroll` went to whatever window was under it; M9 found the wheel notches missing from the game. A button press or wheel notch is now refused with `cursor_outside_game` unless the cursor is over the game window (or a window it owns); nothing more of the sequence is sent and held input is released. Button releases are never refused. Games that hold the cursor themselves are unaffected; for the others, `mouse_to` first.
- Acceptance M4 ran VSCodium / VS Code in the user's own profile: the launch joined an editor the user had open, restored the user's last windows (a maximized one has no Maximize button, so the test failed, and kept failing), and the cleanup killed the whole process tree of whatever process owned the window, which could be the user's editor session. The editor now runs as an instance of its own with a temporary `--user-data-dir` and `--extensions-dir` (deleted afterwards), and the cleanup kills only a process whose command line names that directory.

## [0.4.0] - 2026-12-19

### Added
- **Game mode** — an alternate control path that only applies to windows matching a `gameProfiles` entry in `config.json` (empty by default, so existing behaviour is unchanged):
  - `windows_game_input`: timed sequences of hardware-level input — scan-code key down/up/tap, relative mouse motion (mouse-look), absolute cursor moves in image pixels (menus), buttons, wheel, Unicode text, waits. Refuses non-game windows (`not_game_window`). Held input is tracked by the kill switch and tool timeouts, and a watchdog releases it when the game loses focus or after 60 s.
  - `windows_game_status`: open game windows (foreground, maximized, responding), which control path applies, and the exit code of game processes seen this session.
  - Game windows are captured as a client-area screen copy (`method: "screen-client"`) while in front, instead of `PrintWindow`.
  - Per-profile `overlay` and `ignoreMouseMoveYield` options.
- `windows_focus` accepts `state: "maximized"`.
- **Freshness gate for `x,y` targets.** A click, hover, drag or wheel scroll on image coordinates returns `stale_image` and sends nothing when the image is out of date: the user used the mouse or keyboard after the capture (`staleImageOnUserInput`, default `true`, also in YOLO mode), the captured window moved or was resized, or a 64×40 grayscale thumbnail of the same area differs (mean difference ≥ 12 over the image, ≥ 24 over the 3×3 cells around the target, ≥ 80 in the target's cell). Drags check both endpoints; every `windows_batch` step is checked on its own. `data.reason` names the cause.
- `userInputSinceObservation: true` on the first action result after the user touched the mouse or keyboard, until the next snapshot, screenshot or zoom.
- **Change report in action results.** `windows_click`, `windows_key` (alias `windows_send_keys`), `windows_type`, `windows_fill`, `windows_drag` and `windows_scroll` return a `screen` object: `changed`, `region` (bounding box of the change in physical screen pixels, usable as `windows_screenshot` `region`), `ratio` (share of the window that changed), `opened` (up to three windows that appeared), `foreground` (the window that took the foreground, when it is not the target), `closed`, `settled` and `waited_ms`. `changed: false` means nothing in the window changed and no window opened, so the input most likely had no effect; `changed: true` does not prove the intended effect (a hover highlight counts). The report covers the target window (for a drag the destination window) and new top-level windows, and is absent when the window cannot be sampled (minimized, blank through `PrintWindow`, a game window). New optional argument `settle` on these tools (default `true`); `settle: false` returns right after the input, without the report.
- `settleMaxMs` config (default `1000`): the longest time an action waits for its window to settle; `0` turns settling off for every action.
- `windows_click` with `x,y` returns `element: { role, name }` for the element under the point, as ref clicks already did.
- `windows_type`: `mode: "keys"` (virtual keys of the current layout), `focus_changed` when the focused element changes between chunks (names the new element, reports `data.typed`), and `typed`/`mode` in the result.
- `windows_status` and the `server_start` audit event report the kill switch per path: `hotkeyRegistered`, `killChordHook`, plus `killSwitchArmed` and `hookReinstalls` in `windows_status`.
- Acceptance milestone M7 (injector, freshness gate, typing, kill chord across two instances).
- Acceptance milestone M8 (settling and `screen` reports, `windows_wait` fixes, the element an `x,y` click hit, the risky-name confirmation for keyboard activation); `scripts/run-acceptance.ps1` runs M1–M8.
- **Held-input watchdog.** Keys and buttons that are down were tracked only inside the server, so a server ended by `TerminateProcess` or a crash in the middle of a drag, a chord hold or with game keys held left them down for the whole desktop. The first time input is about to be held (chords, clicks, drags, `hold_ms`, game keys and buttons), the server now starts a copy of its own executable with a hidden argument, before the down event is sent, and writes it the complete held set as one line after every change. When that pipe ends because the server is gone, the watchdog releases every item of the last set that Windows still reports down, with the same kind of event and the server's signature, and exits; on a clean shutdown the server releases its input itself and the watchdog sends nothing. A server that never holds input starts none. If it cannot be started or its pipe breaks, one line goes to stderr and the input is sent anyway. Config `inputWatchdog` (default `true`); `windows_status` reports `inputWatchdog` (`off`, `not_started`, `running`, `failed`). Measured on the development machine: about 2 ms on the first hold, about 4 µs per state line, a working set of about 23 MB. Not covered: a watchdog killed together with the server (kill by image name, process-tree kill, a job object that kills its children), a server that hangs without dying; a key the user is physically holding at that moment is released logically.
- Acceptance: M6 runs the built server executable out of process and kills it while it holds a key and in the middle of a drag (the watchdog releases the input within 2 s and exits), and closes its stdin with nothing held (the watchdog exits without sending anything); M7 checks `stale_image` for a small control that changed at the target.

### Changed
- **The default kill-switch chord is `Ctrl+Alt+Esc`** (was `Ctrl+Alt+Pause`, a key many keyboards do not have). An existing `config.json` keeps the chord written in it: edit `killSwitchHotkey` or pass `--hotkey`. While a server instance runs, Windows gives that keystroke to the kill switch and not to the focused application, so pick a chord nothing else needs. `windows_key` and `windows_game_input` refuse to press the kill chord themselves (`kill_switch_chord`), and `windows_type` in `mode: "keys"` sends such a character as Unicode.
- **All synthetic input goes through one signed `SendInput` wrapper** (`Core/Injector.cs`); every event carries a signature in `dwExtraInfo`. The input hooks treat an event as the server's own only when it is flagged injected and carries that signature. Injected input without it (remote-control tools, key remappers, other automation) now counts as user input: it pauses the agent and can fire the kill chord. It was ignored before.
- **Pointer moves** follow an eased path of 50–150 ms with a step about every 8 ms, checked for cancellation and user activity before each step, instead of FlaUI's `Mouse.MoveTo` (median 1.8 s per mouse click and 7.9 s per drag in the audit log of the development machine). The press is sent in the same input batch as a final move. `windows_drag` keeps `steps`; its moves use the same pacing.
- **`windows_type` sends Unicode input** (`KEYEVENTF_UNICODE`) by default, in chunks of whole text elements of at most 16 UTF-16 units, with `\n`/`\r\n` as Enter and `\t` as Tab. Packets go out one per `SendInput` call, 15 ms apart (about 65 characters a second): Windows 11 Notepad turns a burst of packets into repeats of the last character. `windows_type` and `windows_fill` have a 120 s timeout. The previous behaviour is `mode: "keys"`.
- **Actions settle before returning.** `windows_click`, `windows_key`, `windows_type`, `windows_fill`, `windows_drag` and `windows_scroll` return once the target window has stopped changing (no pixel motion for 200 ms; actions do not watch UI Automation events), or after `settleMaxMs`. The window is sampled as a 192×120 brightness grid; consecutive samples that differ in under 0.5 % of the cells (a blinking caret, a small spinner) still count as quiet. Measured on the development machine against the WinForms test app: including the settle, a ref click takes 250–297 ms and an `x,y` click 395–468 ms (an `x,y` click took 176–251 ms before, which `settle: false` still gives).
- **`windows_wait stable=true`** uses the same sampling, and also watches UI Automation structure changes: it is satisfied after 200 ms with no pixel motion and no structure change (was: no structure change for 300 ms and under 0.5 % pixel difference between two captures 250 ms apart). The old loop took 841–883 ms on a completely static window and a median of 1,635 ms over 72 audited calls; the new one takes 219–281 ms on that window. After an action it is no longer needed; it remains for waiting on a specific element or title, a plain delay, or a load longer than `settleMaxMs`.
- **`windows_batch`** with `wait_stable_between: true` (default) no longer runs a separate stable wait after each step: the steps settle on their own, and the wait runs only after a step that could not settle. With `wait_stable_between: false` the steps run with `settle: false`. Each entry in `results` carries the step's `screen`. A batch of three clicks took 845 ms (250–297 ms a step; the median step was 1,414 ms over 48 audited batches).
- Held keys and buttons are released in reverse press order.
- Game input is stamped with the same signature; game mode is otherwise unchanged.
- The server releases any input still held when it shuts down cleanly (stdin closed while a hold was running), before it closes the watchdog's pipe.

### Fixed
- **The server instructions did not fit the host's limit.** OMP appends the instructions from the `initialize` result to the system prompt and cuts them at 4,000 characters. With game profiles configured and YOLO on they were 5,445 characters (4,967 with game profiles alone, 4,162 with YOLO alone), so the model got only the first 316 characters of the game-mode paragraph and never saw the YOLO notice. The instructions are now composed by mode: YOLO mode sends its own rules in place of the access request and the normal-mode safety rules, normal mode sends no YOLO text, and the game paragraph comes only with game profiles; every rule is stated once, in fewer words. Details the model does not need up front (typing speed, the `(taskbar)` entry, the `popup_menus` header, what `candidate_unmatched` lists, that config is read only at startup, monitor ids and per-monitor screenshots) are left to the skill and the tool descriptions. Lengths now: 2,865 characters in normal mode, 2,869 with YOLO, 3,894 with game profiles, 3,898 with game profiles and YOLO. A unit test keeps every configuration within `AgentInstructions.MaxLength` (4,000).
- **Keyboard activation bypassed the risky-name confirmation in normal mode.** `windows_key enter` on a focused "Delete permanently" button went through unchecked: the confirmation for controls matching `riskyPatterns` applied only to clicks. Now Enter (alone or with Ctrl/Shift) and Space check the focused element, and Enter also checks the window's default button when the focus is not on a button. This covers `windows_key`, `windows_type` with `submit: true`, and line breaks inside typed text. The result is `needs_user_confirmation`, and nothing more of the sequence is sent. YOLO skips the gate as before. Closing chords (Alt+F4, Ctrl+W) are not gated: they act on the Close button, whose name matches no risky pattern, the same as clicking it.
- **An approved risky-control confirmation did not let the click through.** After a human answered "Allow once", a click that needed real mouse input (`x,y`, `force_mouse`, an element without a UI Automation pattern) returned `user_active`, because answering the dialog counted as the user taking over; a retry asked again. Clicks through a UI Automation pattern were not affected. An approval now lets the approved click or key go out in the same tool call: input up to 750 ms after the answer (the hand leaving the mouse) does not pause the agent; later input does, as before. For a key, the server brings the window back to the foreground after the dialog and checks that the approved control is still the one Enter/Space would press; if not it returns `focus_changed` and sends nothing.
- **Kill switch with more than one server instance.** `RegisterHotKey` has a single owner system-wide, so only the instance that started first reacted to the kill chord; later instances logged `hotkeyRegistered: false` and could not be stopped by it. Every instance now detects the chord in its low-level keyboard hook. The system hotkey remains as a second path (it still fires while an elevated window has the keyboard); one press fires once per instance.
- A Ctrl+Pause chord such as `ctrl+alt+pause` also matches Break: with Ctrl held, the Pause key reports `VK_CANCEL`, which a hotkey registered for `VK_PAUSE` does not receive.
- Low-level hooks that Windows silently removed are reinstalled by a watchdog.
- **Audit log with more than one server instance.** Each instance wrote at a file position of its own, so records of instances running at the same time overwrote each other: lines were lost or came out as invalid JSON. Every record is now appended whole, in one write, through a handle that can only append.
- An `x,y` taken from a window capture clicked whatever window was on top at that screen point when the captured window was covered (a window capture also works while covered). The action now belongs to the captured window: it is brought forward first, and the result is `occluded` when the point stays covered.
- `windows_screenshot` of a window that is not DPI-aware for its monitor (a DPI-unaware app on a scaled display) showed the window at its own DPI in the top-left corner of the image, with the rest blank; on a 300 % display the content filled one third of the width and height. The window's own render is now scaled to the size the screen shows, so image pixels line up with physical pixels as for any other window. DPI-aware windows are unchanged. Found because the settle sampling uses the same render.
- `windows_game_status` no longer says no game is open when a window of a profiled process is running but fails a profile's title/class constraint (GT: New Horizons 2.9.0 is `javaw.exe` with class `SDL_app`, not `GLFW30`). It reports `detection: "candidate_unmatched"` and lists such windows under `candidates` with their actual Win32 class and the failed conditions; `windows_game_input` refuses them with `game_profile_mismatch`. Candidates are diagnostics only. Docs no longer present `GLFW30` as the class of every Minecraft window.
- `windows_wait stable=true` on a minimized window ran out its whole timeout; it now returns `window_minimized` at once.
- The `windows_wait` timeout message printed a .NET type name in place of the unmet conditions; it now lists them as JSON.
- **The freshness gate missed small changes at the target.** On a 3840×2160 capture one cell of the 64×40 thumbnail covers 60×54 pixels, so a 24×24 control that flipped from light to dark moved its cell by about 40, under the limit of 80, and an `x,y` click went through onto a control that no longer looked like the image. Every image now also keeps a quarter-scale brightness copy of its physical pixels (one byte per 4×4 pixels, 518,400 bytes for 3840×2160), and a square of 64 logical pixels around each target (192 px at 300 %) is compared at that scale: stale when 5 % or more of its cells changed by 24 or more, `data.reason: "pixels_changed_at_target"`. The thumbnail checks stay as they were, so nothing refused before passes now. A hover highlight or focus rectangle that appeared at the target after the screenshot now also counts, and costs a new screenshot. Measured on the development machine: the comparison takes under 0.1 ms (the check before an `x,y` action stayed at a median of 33 ms on a window capture and about 60 ms on a 3840×2160 monitor capture), and keeping the copy adds about 9 ms to a 3840×2160 screenshot.

## [0.3.0] - 2026-11-13

### Added
- Full computer-use surface built for the OMP harness (fork of shanselman/FlaUI-MCP):
  - **Perception:** `windows_list_windows`, `windows_snapshot` (UIA subtree cache, refs `w1e5`, `interactive_only`, `diff_since` generations), `windows_find`, `windows_get_text`, `windows_screenshot` (downscaled PNG, optional numbered marks, `image` mapping), `windows_zoom`, `windows_clipboard_read`.
  - **Actions:** `windows_click`, `windows_type`, `windows_fill`, `windows_key` (alias `windows_send_keys`), `windows_scroll`, `windows_drag`, `windows_launch`, `windows_focus`, `windows_close`, `windows_clipboard_write`, `windows_wait`, `windows_batch` (steps, wait-stable-between, snapshot-diff return).
  - **Control:** `windows_request_access` (human approves in a native topmost dialog), `windows_list_access`, `windows_release`, `windows_resume`, `windows_status`.
- Server-side safety layer: per-app `view`/`control` grants with allowlist, blocked apps (credential UI, password managers, banking titles, the harness terminal), kill switch (`Ctrl+Alt+Pause` by default: aborts tools, releases held input, revokes grants, notifies the host), user-input yield, "agent is driving" overlay excluded from captures, risky-pattern confirmation gates, password-field guard, append-only JSONL audit log.
- Optional YOLO/allow-all mode (`yolo` config, `--yolo`, `WINDOWS_MCP_YOLO`) for non-critical machines; kill switch, focus safety, stale-ref checks, audit log and overlay stay on.
- `scripts/publish.ps1` (self-contained publish, x64/ARM64) and `scripts/install-omp.ps1` (merges the `windows` entry into `~/.omp/agent/mcp.json`, installs the skill and kill-switch extension, supports `-Yolo`, `-Publish`, `-ExePath`, `-AgentDir`).
- OMP integration: operating instructions in `initialize` (appended to the system prompt), `skills/windows-computer-use/SKILL.md` with the eight operating rules, and `harness/omp/extensions/windows-computer-use.ts` which aborts the agent turn on the real kill-switch notification and queues a stop note.
- `sandbox/WindowsComputerUse.wsb` + runbook for Windows Sandbox / separate-user isolation (provided, not verified on the dev machine).
- Design notes in `DESIGN.md`; README rewritten around the new tool set, coordinate model, config reference, safety model and troubleshooting.

### Changed
- Window capture switched to `PrintWindow` (PW_RENDERFULLCONTENT) with bitblt fallback; monitor captures redact blocked-app windows.
- All coordinates inside the server are physical pixels (Per-Monitor-DPI-Aware v2); the model works in image pixels via the `image_id` mapping.
- Explorer acceptance now creates a folder, renames it, pastes its initial name through the clipboard and drags a file into it in one batch with a final snapshot diff. The drag uses a separate source window so a rename cannot silently reuse a stale destination ref.
- Safety acceptance now exercises a real held drag and main-key hold in 20-step cancellation flows with a 200 ms bound, default risky-name refusal, both drag endpoints, password refusal and explicit YOLO bypass.
- Deadlines cancel background workers; abort responses retain cooperative batch progress without waiting indefinitely on a provider. Audit entries describe the response returned to the client, and key/chord sequences are redacted.
- All held keys/buttons participate in kill-switch cleanup. Typing, chord holds and drag movement yield to user activity; JSON-loaded mixed-case allowlists work and their control grants are revoked for the session.
- Blocked-window redaction also covers screenshot/zoom BitBlt fallbacks; verified with a capture-protected target and an overlapping test window.
- The acceptance runner honors `-Milestone`, stops before running later milestones on failure, and points at the actual unit-test project.
- Same-main-model OMP acceptance covers 50 non-GUI file renames, untrusted screen-text rejection/reporting, and native hotkey notification through agent-turn abort without automatic resumption.
- Native key/text completion includes a cancellable processing grace period; key/drag holds use monotonic deadlines and tracked input releases are race-safe.
- Snapshot pruning preserves visible commands beneath empty-bounds layout ancestors, including WinUI flyouts. Notepad acceptance opens an owned document and saves through the File menu using native filename input where UIA value-setting is not committed by the common dialog.
- Audit replay formats real argument properties and retains millisecond timestamps. The optional sandbox template now maps the actual publish directory to its documented sandbox path; runtime isolation remains unverified.
- Mouse clicks, wheel scrolls and drags on a ref/mark target bring the element's window forward and return `occluded` instead of sending input to a different window covering it. Batches report `ok: false` when a step ends in `user_active` or `needs_user_confirmation`.
- `windows_list_windows` lists the taskbar and open classic popup menus that no application window owns; snapshots name such menus under `popup_menus`. `windows_click` accepts `count: 0` to hover.
- The approval dialog is laid out at the DPI of the monitor it opens on: at 300 % scaling it was 354 px wide with clipped text and two of its three buttons cut off. It now leads with the question ("Let the AI agent control …?") and centres after sizing. Derived config properties are no longer written into `config.json`.

## [0.2.0] - 2026-07-08

### Fixed
- Screenshots are now correct on scaled displays (DPI > 100%). Added `SetProcessDpiAwarenessContext(PER_MONITOR_AWARE_V2)` as the first call in the process entry point so UIA coordinates match physical pixels.
- Tool execution now times out after 30 seconds instead of hanging indefinitely when UI Automation blocks.

### Added
- Solution file (`FlaUI.Mcp.sln`; the `.slnx` format needs a newer SDK than the 9.0.1xx line)
- xUnit test project (`tests/FlaUI.Mcp.Tests`) with DPI regression test
- `windows_send_keys` MCP tool for sending key presses and key chords.
- Opt-in `background` mode for `windows_screenshot` handle captures, with blank-frame fallback to the normal capture path.
- `savePath` and `overwrite` options for `windows_screenshot`, with local PNG path validation and atomic writes.
- Desktop integration test project with WinForms and WPF test applications.

## [0.1.0] - 2024-02-02

### Added
- Initial release
- **Core MCP Tools:**
  - `windows_launch` - Launch Windows applications
  - `windows_snapshot` - Capture accessibility tree with element refs
  - `windows_click` - Click elements by ref (uses Invoke pattern when available)
  - `windows_type` - Type text into elements
  - `windows_fill` - Clear and fill text fields
  - `windows_get_text` - Get element text content
  - `windows_screenshot` - Capture window/element screenshots
  - `windows_list_windows` - List all open windows
  - `windows_focus` - Bring window to foreground
  - `windows_close` - Close windows
  - `windows_batch` - Execute multiple actions in a single call

- **Architecture:**
  - MCP protocol handler (JSON-RPC over stdio)
  - Element registry for ref ↔ AutomationElement mapping
  - Snapshot builder for agent-friendly accessibility tree format
  - Session manager for tracking launched applications

- **Documentation:**
  - README with installation and usage instructions
  - GitHub Actions for CI/CD
  - MIT License

### Technical Details
- Built on [FlaUI](https://github.com/FlaUI/FlaUI) for Windows UI Automation
- Uses UIA3 for modern app support (WPF, UWP, Win32)
- Targets .NET 8.0-windows
- Prefers control patterns (Invoke, Value, Toggle) over mouse simulation
