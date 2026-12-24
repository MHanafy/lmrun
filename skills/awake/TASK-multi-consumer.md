# TASK: multi-consumer support (lease model) — v8 IMPLEMENTED

Date: 2026-12-24. Status: IMPLEMENTED and shipped as v8 (all selftests pass).
One deliberate deviation from this brief: a bare `stop` releases the CALLER's
own lease (id resolution `--id > $AWAKE_ID > $OPENCODE_SESSION_ID`), not
everything — release-everything became explicit `stop --all`, so an agent can
never globally release even by accident.
v2 dropped the per-consumer directories from v1 — one `leases.json` with a
named-mutex-serialized update, timers/claims piggy-backed onto existing files. Total state
files 4 -> 3 (fewer than today). Abandoned-session handling is TTL-native: no GC daemon,
no sweeper, nothing to clean by hand (see "Aborted sessions").

## Problem (realized)

Multiple top-level agent sessions each follow the AGENTS.md arm/release protocol against
the SINGLE awake instance. Today:

- Session A arms (`start --minutes N --dark`), session B arms, B finishes first and runs
  `stop` — the worker exits, the ES request is released, **A silently loses protection**.
- The design is single-intent by construction. Coupling points in `app/awake.cs` (v7.2):
  1. `Cli.Stop` flips `intent:"stop"` in the ONE mailbox -> the worker exits for everyone.
  2. `Cli.Start` live-extend writes `st.Until = now + minutes` UNCONDITIONALLY (line ~450):
     a consumer with a SHORTER window silently SHRINKS the live window (same shared-state
     bug as #1, opposite direction).
  3. ONE `renewtimer.json` box: a second `renew-wait` overwrites it, orphaning the first
     consumer's tick process (unkillable by its `stop` -> spurious renewal alarms), or the
     other consumer's `stop` kills it.
  4. ONE `retired.json` trail: renewal-miss detection cannot say WHOSE window expired —
     late renewals are attributed across consumers.
  5. Multi-writer read-modify-write on `keeper.json` + shared `seq` is a lost-update race
     by construction.

## Design: single worker + one leases file

Keep every protection invariant: exactly one worker holds
`SetThreadExecutionState(CONTINUOUS|SYSTEM|DISPLAY)`; out-of-tree WMI spawn; named-mutex
worker singleton; UI thread does no file IO; AC-only battery rule; release pulse on real
release; nothing persists after a clean stop. The consumer dimension lives in ONE file:

```
%LOCALAPPDATA%\Awake\
  leases.json   {"leases":{"<id>":{"until":"...","dark":false,"timerPid":0,"label":"...","updatedAt":"..."}}}
  status.json   worker's mirror (unchanged) + now also the worker's CLAIM (pid+startedAt,
                what AlivePid checks) + consumers list for humans/JSON
  retired.json  [{"id":..,"mode":..,"until":..,"retiredAt":..}]  per-lease trail of the last retire
  awake.log     unchanged
```

Today's four state files (keeper/status/renewtimer/retired) collapse to three:
the timer BOX is gone (the boxed pid rides inside the lease entry), the CLAIM file is gone
(status.json already carries pid+startedAt and `Keeper.AlivePid` already validates both —
pid-reuse immunity free), the operator STOP intent is gone (file ABSENT = stop-all, the
battle-tested "control file removed (treated as stop)" path, reused verbatim).

### Write protocol: named mutex + the existing primitives (this is the whole answer to
### "isn't one file a race?")

- WRITERS (CLI `start`/`stop`/`renew-wait` only; the worker never writes it) serialize on a
  named mutex `Local\awake_<hash>_leases` (same hash trick as `Keeper.MutexName`), doing
  read -> mutate own entry -> `WriteAtomic` while holding it (`WaitOne` with a few seconds'
  timeout; timeout = loud "leases busy, retry" — the exact UX of today's "mailbox busy"
  extend failure, no new failure class).
- READERS never block: `WriteAtomic` means a reader only ever sees a complete old or a
  complete new document; unreadable/corrupt read = the ALREADY-TESTED "corrupt mailbox:
  worker stays armed, wake still works" path (selftest #2/#3 cover exactly this).
- The v6.3 stop-swallowing lesson was about file-busy losing commands; a named-mutex
  critical section cannot interleave, cannot be starved by AV locks beyond the bounded
  timeout, and leaves nothing behind (process death releases the mutex handle — including
  for ABORTED sessions, see below).

### Commands

- `start --minutes N [--dark] --id X` — id defaults to `%AWAKE_ID%` -> `%OPENCODE_SESSION_ID%`
  -> `"default"` (no-id usage == today's single-consumer flow verbatim). Under the mutex:
  set `leases[X].until = now+N`, `dark` flag, label. Live worker? attach (done). None?
  consume per-id renewal-miss trail, spawn worker (existing WMI path; worker mutex dedups
  spawn races). Print effective retire = `max(until)` over live leases + the exact
  `renew-wait --id X` / `stop --id X` commands.
  - **Window = max over live leases** — shrinking becomes structurally impossible.
  - Dark stays the operator's LATCHED posture: the lease's `dark` flag counts at (re)arm
    only; a live `--dark` push behaves as today; tray-Hide authority absolute; a lease
    leaving never relights/re-blanks.
- `stop --id X` — under the mutex: remove entry X; kill `leases[X].timerPid`. Worker exits
  on its next tick only when the last live lease is gone; otherwise prints "released X;
  still armed for: A, B".
- bare `stop` (no `--id`) — operator authority / AGENTS.md final action: kill all boxed
  timerPids, DELETE `leases.json` (=> every worker sees Missing = stop, no trail), clean as
  today. Lists any foreign leases it is releasing.
- `status [--json]` — RUNNING/hold/phase as today + `consumers:[{id,until,dark,timerAlive}]`;
  "retiring" = max-until.
- `renew-wait --minutes N [--lead L] --id X` — write own `timerPid` into the lease entry,
  sleep, and AT TICK re-check own entry: present => print the renewal alarm as today;
  gone/expired => print "lease gone — stand down" and exit silently-ish. A bare-stop or an
  expired lease therefore SILENCES every consumer's renewal loop automatically — the
  operator-stop rule enforced by the tool instead of by agent discipline.

### Worker changes (all inside the existing bg mailbox thread + tick SECTION 1)

- Read `leases.json` where it read `keeper.json`; compute live-entry count + max-until;
  drop expired entries (rewriting via its ONLY permitted write: none — it just ignores
  them; CLI writers clean on next touch, and retire removes the file).
  Simpler: expired entries are inert by definition (max-until ignores past dates); the
  worker physically removes the file only at retire.
- Stop when: file Missing (operator stop, no trail) OR all entries expired (retire, trail
  = one entry per lease whose `until` passed) OR all entries REMOVED (deliberate last
  consumer leaving -> stop, no trail for removed ids).
- Retire/renewal-miss: per-id entries in `retired.json`, same 120 s window, same loud
  dark-phase-lost wording — now attributed to the right consumer.
- Tray tooltip: "2 consumers, retires HH:mm"; tray Stop = stop-all (same path as bare CLI
  stop). Battery rule, ES hold, single release pulse on REAL release, overlay cycle, WMI
  spawn: untouched.

## Aborted sessions (the question v2 is built around)

Principle: **a lease IS the renewal record; the renewal loop IS the heartbeat; TTL handles
abandonment natively.** An aborted consumer (harness reap, crash, kill -9, closed laptop)
is indistinguishable from a slow live one — and needs no distinguishing:

| left behind by the abort | who removes it | bound |
|---|---|---|
| live lease entry | worker treats it as expired at `until`; inert from max-until the moment it passes; file removed at the all-expired retire | remaining window (<=1440 min) |
| `renew-wait` process (the agent's bg job; harness may or may not reap it) | it self-exits at its tick; the tick check prints "stand down" instead of a renew alarm because its entry is expired/gone | its own sleep span |
| `timerPid` pointing at a dead/aborted process | harmless boxed int — kill attempts swallow (`try/catch` as today); a *reused* pid false-kill cannot happen while the owner is alive, and a dead owner needs no kill | n/a |
| torn `leases.json` from a crash mid-write | IMPOSSIBLE: writers use `WriteAtomic` (temp + move); worst case a stale-complete doc, which the worker re-reads next tick | 1 s |
| the named mutex held by a killed writer | the OS releases handles on process death — the next writer acquires normally | 0 |
| worker itself also died (stale `status.json` claim) | `AlivePid` (pid+start-time) reports DEAD = the existing "PROTECTION IS GONE" alarm; the next `start` re-arms a worker that ADOPTS still-valid foreign lease entries | one `start` |
| `retired.json` nobody consumed | age > 120 s = silent history, consumed+deleted by the next start (today's exact semantics) | one `start` |

Worst-case exposure of an abandoned session = it stays "armed for" the remainder of its
own window — **identical to today's documented backstop** ("a dead or idle agent degrades
to the plain timed backstop: the un-renewed window expires and the box sleeps"), now
per-consumer instead of global. No heartbeats, no GC daemon, no sweeper, no cleanup verb.
(The known renew-wait orphan-sweep pitfall in SKILL.md is neither used nor worsened.)

## Alternatives considered and rejected

- **Per-consumer lease FILES (v1 of this proposal)**: doctrine-pure single-writer, but 2
  directories, filename-identity sanitizing, and cross-file GC; the named-mutex+WriteAtomic
  pattern gets the same guarantees with one file and one lock. v1 kept only the idea that
  per-id expiry/trails must exist.
- **Unlocked RMW on one file**: a real lost-update race (read-modify-write across processes
  interleaves in milliseconds); losing a registration = silent under-protection. Rejected;
  losing a removal is only over-protection, but you cannot choose which half you lose.
- **One worker per consumer**: ES requests ARE additive, so protection would work — but the
  overlay, tray, idle cycle, release pulse and retire trail all assume a singleton; two
  overlays fight; N WMI spawns.
- **RPC/socket server**: breaks fire-and-forget CLI doctrine and "UI thread never blocks";
  much harder to selftest than flat files.

## Docs to update alongside

- `SKILL.md`: per-consumer commands (`--id %OPENCODE_SESSION_ID%`), bare `stop` documented
  as release-ALL, "lease gone — stand down" as the per-consumer operator-stop signal.
- Global `AGENTS.md`: arm/renew/release carry `--id <own session>`; a session releases ONLY
  its own lease; the "only top-level sessions arm/release" hard limit stays (each top-level
  session owns exactly one lease).

## Selftest additions (isolated --state-dir)

1. attach: leases A(90)+B(30) -> effective until = A's; B's start never shrinks it.
2. `stop --id B` -> worker SURVIVES, status lists A only (the reported bug, as a test).
3. push B's until to +2 s -> entry inert; worker stays armed for A; file untouched.
4. all leases expire -> worker retires; trail contains BOTH ids; late `start --id A` within
   120 s prints RENEWAL MISSED attributed to A.
5. bare stop with foreign leases -> leases.json gone; every consumer's renew-wait tick
   prints "stand down"; NO trail.
6. concurrent writers hammering `start --id i` under the mutex -> final doc has all entries
   (lost-update check: N=20 distinct ids, all present).
7. worker killed mid-run, consumer B re-arms alone -> A's live entry adopted; continuous
   protection from A's view.
8. corrupt leases.json mid-run (selftest writes garbage): worker stays armed, wake works
   (extends today's corrupt-mailbox case); a later writer repairs via mutex RMW.
9. regression: no-id commands exercise the legacy `"default"` lease end-to-end.

## Effort

Moderate and SMALLER than v1: Keeper gains `Leases` doc + mutex-guarded `MutateLeases` +
`ReadLeases`; `Cli.Start/Stop/Status/RenewWait` rewrite around it; worker tick swaps
keeper.json aggregation for leases aggregation. No new directories, no GC, no schema
migration (next arm writes the new layout). ~200-300 line diff in the single file.
