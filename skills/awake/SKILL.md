---
name: Awake
description: Toggle this PC's keep-awake protection (awake app: display-on execution request + pure-black zero-light pixel overlay) so long AI jobs survive the screen turning off, and its dark mode for dark-room runs without the driver's screen-off throttling. Use when the user says "keep the PC awake/running" or "dark mode", is about to start or is running a long transcription/model job, asks to undo keep-awake or stop the dark screen, or asks whether the machine will sleep.
---

# Awake (display-on keep-awake + zero-light dark overlay)

Modern Standby (S0ix) machine: when the display turns off, Windows freezes
compute and SILENTLY KILLS background processes (no WER event, no exit log),
and the AMD driver drops to a lower power policy. Display-off is never the
answer here.

The protection (since v7): the `awake` worker holds
`SetThreadExecutionState(ES_CONTINUOUS|ES_SYSTEM_REQUIRED|ES_DISPLAY_REQUIRED)`
for its process lifetime - measured here to be accepted AND honoured: no
blank, no standby engagement, no driver throttle. Process death releases the
request. The only input injection left (v7.2) is the **release pulse**: one
F15 down+up at every request release, because after a long no-input armed run
the OEM OLED screensaver otherwise engaged the instant protection ended and
kept the display lit.

**Proof of protection** = `status` RUNNING **and** `hold: ACTIVE`. Battery
rule (operator decision): held on AC only - unplugging RELEASES it loudly (the
laptop must never stay awake in a bag); re-plugging re-takes it (never wakes
the overlay - only human input does).

Dark mode (`start --dark`): pure-black topmost overlay on a verified OLED -
zero emitted light while the display stays logically ON, so no screen-off
policy ever applies. Wakes on real human input (keys, mouse, click, touch,
pen - all verified); re-blanks after `--idle` s of human idle (default 180).
Brightness and the ambient-light sensor are NEVER touched (operator rule: WMI
brightness writes sync into the power plan and can strand a dim panel).

## Tool

Single-file C# app (`app\awake.cs`), published framework-dependent to
`<skill-dir>\app\bin\awake.exe` (gitignored; needs the .NET 10 Windows Desktop
runtime):

```powershell
$dk = "<skill-dir>\app\bin\awake.exe"
& $dk start --minutes 90 --dark   # arm: keep-awake + dark overlay NOW
& $dk status [--json]             # RUNNING + hold + phase + human idle + ALL consumers (id, until)
& $dk stop                        # release ONLY this lease (+ its timer); the worker exits when the
                                  # LAST live lease is gone - other consumers keep protection
& $dk stop --all                  # OPERATOR release-everything - never from an agent task
& $dk renew-wait --minutes 90     # renewal alarm for MY lease - run AS an agent background job;
                                  # ticks with max(15 min, window/4) left; prints STAND DOWN if my
                                  # lease is already gone/expired at the tick
# LEASE IDENTITY (v8): --id <x> > $AWAKE_ID > $OPENCODE_SESSION_ID > 'default'. Every top-level
#          agent session automatically owns its own lease with no command changes; subagents
#          resolve their own ids and must never run start/stop anyway (the parent's lease
#          covers them). Effective window = MAX over all live leases - shrink is impossible.
# options: --idle <s> (re-dark delay, default 180, min 15), --state-dir <path> (isolated instance),
#          --lead <min> (renew-wait notice), --no-tray. --heartbeat is REMOVED (v7): hard error.
# rebuild (NO awake instance may run - the image locks itself):
#   dotnet publish "<skill-dir>\app\awake.cs" -c Release -o "<skill-dir>\app\bin"
# isolated end-to-end test (synthetic input inside; safe; needs a temp dir):
#   & $dk selftest --state-dir <tmp>
```

State in `%LOCALAPPDATA%\Awake\`: `leases.json` (THE shared truth - per
consumer `{until, dark, timerPid, ...}`; writers serialize on a named mutex,
readers never block; corrupt read = worker stays armed), `status.json` (worker
claim + mirror), `awake.log`, `retired.json` (per-lease expired-window trail).
`start` writes your lease then ATTACHES to the live worker ("Already RUNNING
... lease pushed" - never re-blanks) or spawns one **out-of-tree via WMI**
(immune to agent-shell process reaping). `status.json` with a dead pid =
**"protection is GONE"**; the next `start` re-arms and ADOPTS still-live
foreign leases. When every lease EXPIRES the worker retires with per-lease
trails; a `start` finding its OWN trail younger than ~2 min prints
`*** RENEWAL MISSED: WINDOW HAD EXPIRED` - that was a renewal that lost the
race, not an extend; if the window was dark the DARK PHASE IS LOST: report the
line verbatim, re-darking is the operator's deliberate `stop` + `start --dark`
alone. Tray: "Hide black screen (keep armed)" dismisses the overlay for this
run (request stays armed); "Stop" = operator release-ALL.
**Sweep pitfall** (realized 2026-12-16): sweeping stale `renew-wait` processes
by `CommandLine -match` also matches the sweeper and its wrapper shell - the
pattern literally lives in the sweep script text; always exclude `$PID` and
prefer Name-matching `awake.exe`.

## Renewal loop - the AGENT controls renewals

The standard timed arm is TWO actions: `start --minutes N --dark` plus
`renew-wait --minutes N` as the agent's own background job (NOT
Start-Process - a detached process cannot notify the agent). **Renewal is due
AT the tick**, not later in the turn: realized notice->command latency hit
~6 min and a 5-min lead lost the race twice (`EXIT: retired` logged seconds
before the renewal `start` arrived) - hence the default lead
max(15 min, window/4). Prefer larger windows over frequent renewals. At each
tick the agent decides:

- **still working** => re-run `start --minutes <same N>` WITHOUT `--dark`
  (against a live worker this is a seamless EXTEND; `--dark` in a renewal can
  black the screen out from under a working operator), respawn the timer, keep
  working;
- **task finished** => `stop` (own lease + own timer; other consumers stay
  protected);
- **`STAND DOWN`** or **`status` OFF** - an operator release (or a lost
  window) already got you => report and stand down; never renew, never respawn
  the timer.

Only the agent renews, so a dead or idle agent degrades to the plain timed
backstop: the un-renewed window expires and the box sleeps. A release always
takes ITS renewal timer with it.

## Rules

- Arm the standard setup at the START of every task needing it (dark is the
  default; skipped only if the user opted out). Release (`stop`) is the FINAL
  action of the task - build/validate/test steps are part of it. Work resumed
  after a release re-arms fully, timer included.
- Subagents and child sessions NEVER run `start`/`stop`; agents NEVER run
  `stop --all` - releasing other sessions' protection is the operator's
  authority (the tray Stop does the same).
- Never touch `powercfg` plans or sleep timeouts, ASUS/Fn+Q modes, brightness
  or the ambient-light sensor.
- awake writes ONLY under `%LOCALAPPDATA%\Awake\` (or `--state-dir`).
- Verify with `status` only; elevated `powercfg /requests` is the ground truth
  (UAC prompt) - only when the user explicitly wants proof.
- If a job still suspends while armed: check Kernel-Power event 506 AND the
  journal (`HOLD ... HELD`, `DARK`/`WAKE`, `ALARM:` lines). 506 with
  `hold: ACTIVE` = the mechanism stopped working (e.g. silent worker death -
  `status.json` claim + dead pid): report it. `HOLD RELEASED (battery)` + 506
  = the battery rule working as designed.
- `TUNING-NOTES.md` beside this file is maintainer-only history - do not read
  or follow it during task execution.
- The unattended dark-room posture is DON'T LOCK (operator decision): the lock
  screen renders lit pixels; do not warn about or attempt to prevent locks -
  just size the window so the hold outlives the job. Lid close / power button
  / forced sleep still kill the worker.
- On unattended finishes prefer letting the timed window EXPIRE over an
  explicit `stop` while nobody is at the machine: release suspends within
  ~5 min, killing anything still running.
- Remind the user: protection is AC-only - unplugging releases it (loudly);
  run `stop` before packing the laptop.
