# TASK — renewal race strands the DARK phase (lead time too short)

Filed 2026-12-01 by the taimia batch coordinator. Two realized incidents in one session
(plus a third partial), reproducible whenever the agent driving the renewal has multi-minute
notice-to-command latency.

## What happens

`renew-wait --minutes N` fires at `window - 5 min`, then the AGENT must run
`start --minutes N` (no `--dark`). The renewal only EXTENDS if the worker is still alive
when `start` lands. Realized latencies this session:

- tick->command gap of ~6 min (notification scheduling + agent turn ordering): the worker
  logged `EXIT: retired (window ended)` BEFORE the renewal `start` arrived;
- one renewal turn interrupted between `status` and `start` (~30 min stranded as lit keeper).

Consequences when the extend misses by seconds:

1. the window RETIRES and `start` (correctly, per the no-auto-dark rule) spawns a **lit**
   keeper — the dark-room posture the operator asked for is silently gone, and
2. recovery requires a human-visible `stop` + `start --dark` (only the operator may
   re-dark, by design).

Protection itself was NEVER lost (new worker re-held within ~15 s, no Kernel-Power 506,
verified against the journal each time) — this is a DARK-PHASE availability bug, not a
hold bug.

## Evidence (journal, 2026-12-01)

- `11:17:12 [pid 8408] EXIT: retired (window ended)` — renewal `start` arrived 11:17:24, 12 s
  too late; `11:17:25` fresh LIT keeper (pid 8760). Operator had to say "keep it dark".
- `12:55:05 [pid 18468] EXIT: retired (window ended)` — tick fired ~12:50; the renewal turn
  executed 12:56:03 (~6 min notice->command latency). Fresh LIT keeper (pid 19968);
  operator: "keep dark".
- Mitigation that worked all session: arm with a window far larger than any single task
  phase (240 min for a 3-lesson batch) so the renewal race never falls inside live work.

## Proposed fixes (pick any/all; skill-owner call)

1. **Raise the lead**: fire `renew-wait` at `window - max(15 min, window/4)` (or a
   `--lead <min>` option, default 15). 5 min is below realized agent latency.
2. **Miss detection in `start`**: when `start --minutes N` finds no live worker but finds a
   JUST-retired control/status trail (retire < ~2 min ago), print a loud
   `WINDOW HAD EXPIRED (dark phase lost) - re-armed LIT; deliberately re-dark with: stop + start --minutes N --dark`
   line so the agent reports it immediately instead of assuming an extend.
3. Document in the skill's renewal loop text: "renewal is due when `renew-wait` TICKS, not
   when the current agent turn gets to it — size timed windows so one full agent turn fits
   inside the lead; prefer larger windows over frequent renewals."

## Acceptance

- An agent that reacts to the tick up to 15 min late still extends the live worker (lead fix), and
- if the window did expire anyway, the next `start` output states the expiry and the dark-phase
  loss explicitly (never a silent lit downgrade), and
- no change to the never-auto-dark rule (re-dark stays a deliberate, human-visible step).

## Resolution (v7.1, 2026-12-01) — all three fixes implemented

1. **Lead raised**: `renew-wait` now fires with `max(15 min, window/4)` left
   (`Opts.EffectiveLead`), plus a new `--lead <min>` override (renew-wait only,
   hard-errors elsewhere). The tick message itself now says the renewal is
   "DUE NOW, at this TICK" and warns that a late renewal cannot extend.
   `start` advertises the actual tick lead (~clamped for tiny windows).
2. **Miss detection**: a worker that retires because its window ENDED writes
   `retired.json` (pid/mode/until/retiredAt; deliberate `stop` leaves nothing).
   The next `start` with no live worker consumes the trail; if younger than
   ~2 min it prints, BEFORE the STARTED line and into the journal:
   `*** RENEWAL MISSED: WINDOW HAD EXPIRED (dark phase lost) - re-armed LIT...
   Re-dark only as a deliberate, human-visible step: stop + start --minutes N --dark.`
   A retired LIT window gets the same missed-expiry warning without the dark
   claim; a fresh `start --dark` on a fresh trail is announced as a deliberate
   NEW dark cycle, not an extend. Nothing ever auto-darkens.
3. **Doctrine documented** in `SKILL.md` (renewal-loop timing doctrine +
   Arm/stop protocol rule) and `README.md`: renew AT the tick; size windows so
   one full agent turn fits inside the lead; prefer larger windows over
   frequent renewals; report `RENEWAL MISSED` verbatim — re-dark is the
   operator's call.

Verified: selftest sections 8-9 (retire writes the trail only on window-end;
notice fires for fresh trails, stays silent for stale, consumes either; lead
math 90→22, 240→60, 40→15, override wins) — full suite ALL PASS. Live e2e in
an isolated state dir reproduced the incident exactly: dark worker retired,
renewal `start` 1 s later printed the dark-phase-lost notice and armed LIT
without touching dark. Three idle-timing selftest sections flaked in one run
caused by a human at the machine (input clock reset ~every second); green on
a quiet box — unrelated to this change.
