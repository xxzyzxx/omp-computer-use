---
name: windows-game-driver
description: Let a local model play a game window through the game_* MCP tools (server windows-game); you set the goal, watch and stop. Read before starting a game run.
---

# Game driver (game_* tools)

The driver plays a game by itself: once per captured frame (two a second by default; nothing is
sent while the model waits and the picture does not change) it shows the game's newest frame to a
local model, gets one action line back and applies it as keyboard and mouse input. You are the
supervisor. You do not send input; you start a run with a goal, look at its status, change the
goal and stop it.

Use it for continuous play: moving, steering, reacting. For a few precise steps in a menu, or when
no local engine is running, use the `windows_game_input` and `windows_screenshot` tools of the
`windows` server instead. Do not use both on the same window at the same time.

## Loop

1. `game_status {}` with no run lists the game windows it sees. A window must match a
   `gameProfiles` entry of the configuration; anything else is refused.
2. `game_start {window, goal}`: the goal is one or two plain sentences saying what to do and what
   counts as done ("Walk to the red door and stop in front of it."). It returns at once.
3. `game_status {wait_ms: 20000, image: true}`: returns early when the run pauses, stops or the
   local model reports `done` or `fail`; otherwise after the wait, with the newest frame, the last
   actions, the model's notes, steps per second and step times. Look at the frame; do not trust the
   notes alone. `world.state` is what the driver's world model last saw (`age_s` seconds ago) and
   `orientation` its own summary of the run with `goal_status` (`on_track`, `done`, `blocked`,
   `stalled`): the local model's words, useful hints, not facts. `governor.slowed: true` means
   someone else is using the engine and the run plays at half its rate until they stop; that is
   not a fault. `world.prediction_misses` counts how often the world model was wrong about a
   picture that had not changed: a number that keeps growing means its `state` deserves less trust.
4. `game_goal {goal}` when the next thing should happen; the run continues with the new goal.
   Read `goal` in the status first: the driver may have replaced the goal itself when it judged it
   done or out of reach (the run log's `game_run_goal` event then says `by: orientation`), or the
   character may be doing something else for now (`standing_goal` is then the goal it returns to).
5. `game_say {text}` when the user wants to tell the character something: pass their words on as
   they said them. The character answers in its own voice (`speech`: give that to the user) and may
   act on it (`impulse`, with `applied` saying what the run did: a goal for now or for good,
   something to look at, a note). `queued: true` means the reply is still coming: it shows as
   `persona` in the next `game_status`. Use `game_goal`, not `game_say`, when you decide the goal
   yourself: the character may answer a line without changing anything.
6. `game_stop {}` when finished. A run also ends by itself at `max_seconds`.

## What the states mean

- `paused: user_input`: the person pressed a key or a mouse button. The run resumes by itself a
  few seconds after they stop (or only with `game_start`, depending on the configuration). Do not
  fight it.
- `paused: not_foreground` / `minimized`: the game is not in front. The driver never takes the
  foreground back; wait, or ask the person.
- `paused: engine_unavailable` / `engine_slow`: the local engine does not answer in time; it
  retries by itself and stops after 30 s.
- `stopped: done` / `failed`: the local model's own verdict, with its message. Check the frame.
- `stopped: kill_switch`: the person pressed the stop chord. Stop the whole task and report.

## Limits

- The local model sees small frames (448 pixels wide by default) and answers in a few tokens. It
  can steer and react; it cannot read small text or plan far ahead. Keep goals short and concrete
  and advance them yourself.
- It can only use the keys the profile allows, never the Windows keys, Alt+Tab or Alt+F4, and it
  types text only when the profile allows text.
- One run at a time on the machine; a second start answers `driver_busy`.
- Everything held is released when a step does not arrive in time, when the run pauses or stops,
  and when the driver's process dies.
