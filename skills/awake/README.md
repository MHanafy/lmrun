# awake — keep a Windows laptop running while AI jobs work

Modern Standby (S0ix) laptops freeze compute the moment the display turns off, and
during those idle-standby episodes Windows **silently kills background processes** —
no crash event, no log line. Long AI jobs (model transcriptions, big builds) are
exactly what gets taken out, usually unattended. This skill arms protection that
measurably prevents it — on the Windows 11 Modern Standby laptop it was tuned for
(OLED panel, integrated AMD graphics).

## How it works

`awake` is a single-file C# app (`app/awake.cs`, .NET 10). `start` spawns a detached
worker that holds **`SetThreadExecutionState(ES_CONTINUOUS|ES_SYSTEM_REQUIRED|
ES_DISPLAY_REQUIRED)`** on its UI thread for its whole lifetime: on this box the
request is measured accepted *and honoured* — the display never blanks, Modern
Standby never engages, and the AMD screen-off throttle never applies. Process death
releases the request; nothing persists after a clean stop. The request is held on AC
only (releases on battery, re-takes on AC — a laptop must never stay awake in a bag).

The old F15 *keepalive* (born from a wrong ES flag constant misread as "display
requests are rejected here") is gone - periodic injection, hooks and event
tagging all removed; `GetLastInputInfo` is a pure human clock. Its one
survivor (v7.2) is the **release pulse**: a single F15 down+up exactly at
request release, so the OEM OLED screensaver doesn't engage instantly after a
hours-long no-input run (and then keep the display lit).

Optionally (`--dark`) the worker also shows a pure-black topmost overlay: on the
verified OLED panel, black pixels emit zero light, so the screen is physically dark
while the display stays logically ON. It wakes on real human input (keys, mouse,
touch, pen — verified) and re-blanks after N seconds of human idle. Brightness and
the ambient-light sensor are never touched. `status` alarms (DEAD) when the
worker claim (`status.json`) outlives its pid — worker dead means protection
gone.

## Use

```powershell
$dk = "<skill-dir>\app\bin\awake.exe"
& $dk start --minutes 90 --dark    # arm: keep-awake + dark overlay
& $dk status                       # RUNNING + hold: ACTIVE = protected
& $dk start --minutes 90           # renewal = extend MY lease (never re-blanks; attaches to a live worker)
& $dk stop                         # releases ONLY my lease; worker exits when the LAST live lease goes
& $dk stop --all                   # OPERATOR release-everything (all leases + timers) - never from an agent task
& $dk renew-wait --minutes 90      # renewal alarm for MY lease: fires with max(15 min, window/4) left
                                   # (override: --lead <min>) - run as an agent background job
# options: --id <id> (lease identity: --id > $AWAKE_ID > $OPENCODE_SESSION_ID > 'default')
#          --idle <s> (re-dark delay, default 180) --state-dir <path> (isolated instance)
#          --lead <min> (renew-wait notice lead; 5 min proved below realized agent latency)
# --heartbeat is removed (v7) and hard-errors if passed.
```

CLI and worker talk through a small state set in `%LOCALAPPDATA%\Awake\`
(`leases.json` — one entry per consumer id, the single shared truth;
`status.json` worker claim + mirror, `awake.log` journal, `retired.json`
per-lease expired-window trail). Every lease write goes through a named mutex;
reads never block. Each consumer (agent session) owns ONE lease — identity
resolves `--id` > `$AWAKE_ID` > `$OPENCODE_SESSION_ID` — so `stop` releases
ONLY the caller's lease and the worker exits when the LAST live lease goes;
`stop --all` is the operator's release-everything. The effective window is the
MAX over live leases, so a consumer can never shrink another's protection. A
worker whose windows all expire leaves `retired.json` trails;
a `start` finding ITS OWN trail younger than ~2 minutes announces
`RENEWAL MISSED - WINDOW HAD EXPIRED` (the renewal lost the race with the
retire — for a dark window the dark phase is gone) instead of silently
re-arming lit.

## Build & test

```powershell
dotnet publish "<skill-dir>\app\awake.cs" -c Release -o "<skill-dir>\app\bin"
& "<skill-dir>\app\bin\awake.exe" selftest --state-dir <tmp>   # isolated end-to-end
```

Framework-dependent publish (~200 KB, needs the .NET 10 Windows Desktop runtime;
`app\bin\` is gitignored). Native AOT deliberately not used — WinForms is unsupported
by AOT/trimming. During development `dotnet run awake.cs -- <verb>` works from `app\`.

## Files

| file | role |
| --- | --- |
| `app/awake.cs` | the app (source-only; the current implementation) |
| `SKILL.md` | the opencode skill: doctrine, command surface, renewal loop, rules |
| `TASK-*.md` | design briefs, one per major revision |
| `TUNING-NOTES.md` | maintainer history: measurements, bug post-mortems, decisions |

The tuning is Windows 11 + AMD APU (Modern Standby) specific — treat it as a worked
example of diagnosing your own machine. Install by placing this folder under
`~\.config\opencode\skills\awake`.
