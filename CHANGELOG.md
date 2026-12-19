# Changelog

All notable changes to FlaUI-MCP will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- **Game mode** — an alternate control path that only applies to windows matching a `gameProfiles` entry in `config.json` (empty by default, so existing behaviour is unchanged):
  - `windows_game_input`: timed sequences of hardware-level input — scan-code key down/up/tap, relative mouse motion (mouse-look), absolute cursor moves in image pixels (menus), buttons, wheel, Unicode text, waits. Refuses non-game windows (`not_game_window`). Held input is tracked by the kill switch and tool timeouts, and a watchdog releases it when the game loses focus or after 60 s.
  - `windows_game_status`: open game windows (foreground, maximized, responding), which control path applies, and the exit code of game processes seen this session.
  - Game windows are captured as a client-area screen copy (`method: "screen-client"`) while in front, instead of `PrintWindow`.
  - Per-profile `overlay` and `ignoreMouseMoveYield` options.
- `windows_focus` accepts `state: "maximized"`.
- **Freshness gate for `x,y` targets.** A click, hover, drag or wheel scroll on image coordinates returns `stale_image` and sends nothing when the image is out of date: the user used the mouse or keyboard after the capture (`staleImageOnUserInput`, default `true`, also in YOLO mode), the captured window moved or was resized, or a 64×40 grayscale thumbnail of the same area differs (mean difference ≥ 12 over the image, ≥ 24 over the 3×3 cells around the target, ≥ 80 in the target's cell). Drags check both endpoints; every `windows_batch` step is checked on its own. `data.reason` names the cause.
- `userInputSinceObservation: true` on the first action result after the user touched the mouse or keyboard, until the next snapshot, screenshot or zoom.
- `windows_type`: `mode: "keys"` (virtual keys of the current layout), `focus_changed` when the focused element changes between chunks (names the new element, reports `data.typed`), and `typed`/`mode` in the result.
- `windows_status` and the `server_start` audit event report the kill switch per path: `hotkeyRegistered`, `killChordHook`, plus `killSwitchArmed` and `hookReinstalls` in `windows_status`.
- Acceptance milestone M7 (injector, freshness gate, typing, kill chord across two instances).

### Changed
- **The default kill-switch chord is `Ctrl+Alt+Esc`** (was `Ctrl+Alt+Pause`, a key many keyboards do not have). An existing `config.json` keeps the chord written in it: edit `killSwitchHotkey` or pass `--hotkey`. While a server instance runs, Windows gives that keystroke to the kill switch and not to the focused application, so pick a chord nothing else needs. `windows_key` and `windows_game_input` refuse to press the kill chord themselves (`kill_switch_chord`), and `windows_type` in `mode: "keys"` sends such a character as Unicode.
- **All synthetic input goes through one signed `SendInput` wrapper** (`Core/Injector.cs`); every event carries a signature in `dwExtraInfo`. The input hooks treat an event as the server's own only when it is flagged injected and carries that signature. Injected input without it (remote-control tools, key remappers, other automation) now counts as user input: it pauses the agent and can fire the kill chord. It was ignored before.
- **Pointer moves** follow an eased path of 50–150 ms with a step about every 8 ms, checked for cancellation and user activity before each step, instead of FlaUI's `Mouse.MoveTo` (median 1.8 s per mouse click and 7.9 s per drag in the audit log of the development machine). The press is sent in the same input batch as a final move. `windows_drag` keeps `steps`; its moves use the same pacing.
- **`windows_type` sends Unicode input** (`KEYEVENTF_UNICODE`) by default, in chunks of whole text elements of at most 16 UTF-16 units, with `\n`/`\r\n` as Enter and `\t` as Tab. Packets go out one per `SendInput` call, 15 ms apart (about 65 characters a second): Windows 11 Notepad turns a burst of packets into repeats of the last character. `windows_type` and `windows_fill` have a 120 s timeout. The previous behaviour is `mode: "keys"`.
- Held keys and buttons are released in reverse press order.
- Game input is stamped with the same signature; game mode is otherwise unchanged.

### Fixed
- **Kill switch with more than one server instance.** `RegisterHotKey` has a single owner system-wide, so only the instance that started first reacted to the kill chord; later instances logged `hotkeyRegistered: false` and could not be stopped by it. Every instance now detects the chord in its low-level keyboard hook. The system hotkey remains as a second path (it still fires while an elevated window has the keyboard); one press fires once per instance.
- A Ctrl+Pause chord such as `ctrl+alt+pause` also matches Break: with Ctrl held, the Pause key reports `VK_CANCEL`, which a hotkey registered for `VK_PAUSE` does not receive.
- Low-level hooks that Windows silently removed are reinstalled by a watchdog.
- **Audit log with more than one server instance.** Each instance wrote at a file position of its own, so records of instances running at the same time overwrote each other: lines were lost or came out as invalid JSON. Every record is now appended whole, in one write, through a handle that can only append.
- An `x,y` taken from a window capture clicked whatever window was on top at that screen point when the captured window was covered (a window capture also works while covered). The action now belongs to the captured window: it is brought forward first, and the result is `occluded` when the point stays covered.
- `windows_game_status` no longer says no game is open when a window of a profiled process is running but fails a profile's title/class constraint (GT: New Horizons 2.9.0 is `javaw.exe` with class `SDL_app`, not `GLFW30`). It reports `detection: "candidate_unmatched"` and lists such windows under `candidates` with their actual Win32 class and the failed conditions; `windows_game_input` refuses them with `game_profile_mismatch`. Candidates are diagnostics only. Docs no longer present `GLFW30` as the class of every Minecraft window.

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
