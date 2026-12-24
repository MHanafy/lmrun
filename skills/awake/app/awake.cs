#:sdk Microsoft.NET.Sdk
#:property UseWindowsForms=true
#:property TargetFramework=net10.0-windows
#:property Nullable=enable
#:property PublishAot=false
#:property PublishTrimmed=false
// awake.cs - single-file keep-awake + zero-light dark overlay (v7: display-on request;
//   v7.1 renewal-race fix: renew-wait lead = max(15 min, window/4) (override --lead), and a
//   start that lands after the worker retired announces 'RENEWAL MISSED - WINDOW HAD
//   EXPIRED' instead of silently re-arming LIT (re-dark stays a deliberate human step);
//   v7.2 release pulse: a one-shot F15 down+up injected at EVERY display-on release resets
//   the session idle clock - after hours of zero human input the OEM OLED screensaver
//   (AsusOLEDShifter class) engaged INSTANTLY the moment protection ended and kept the
//   display lit. This is the only product-path injection; it is NOT a keepalive.)
//   v8 MULTI-CONSUMER LEASES (see ../TASK-multi-consumer.md): each consumer owns a lease
//   (id: --id > $AWAKE_ID > $OPENCODE_SESSION_ID > 'default') in ONE leases.json; CLI
//   writers serialize on a named mutex and publish via WriteAtomic, so there is no
//   lost-update race; the single worker AGGREGATES: effective window = MAX over live leases
//   (a shorter consumer can never shrink a longer one), it exits only when the LAST live
//   lease is gone (consumer B finishing no longer strips consumer A's protection), and
//   abandoned sessions self-heal by TTL: a lease IS the renewal record, the renewal loop IS
//   the heartbeat - a dead consumer simply stops renewing and its lease expires inside its
//   own window (identical backstop to a dead single-consumer agent). Renewal-miss trails and
//   renewal alarms are per-lease: renew-wait ticks print 'STAND DOWN' once its lease is
//   gone/expired, so an operator release silences every consumer's renewal loop by
//   construction. Bare stop releases ONLY the caller's own lease; 'stop --all' is the
//   operator release-everything; tray Stop = release-ALL.)
//   run: awake.exe <verb> [options]   verbs: start stop status renew-wait selftest help
//   ('run' is the internal detached worker)
//
// PROTECTION (Step-0 evidence + full history: ../TUNING-NOTES.md 2026-11-27 section):
// - Modern Standby (S0ix) box: idle -> display blank -> S0ix silently KILLS background
//   processes, and the AMD driver throttles while the display is logically off. The worker
//   HOLDS SetThreadExecutionState(ES_CONTINUOUS|ES_SYSTEM_REQUIRED|ES_DISPLAY_REQUIRED) on
//   its UI thread for its whole lifetime: measured ACCEPTED (0x80000003) and HONOURED on
//   this box (AC timeout 60 s, 10 min no input: no blank, 0 Kernel-Power events). Process
//   death releases the request automatically.
// - The pre-v7 F15 key-injection + LL hooks + tagging machinery is GONE. It existed only
//   because the ps1->C# lineage used wrong ES constants (SYSTEM=0x2, DISPLAY=0x4; 0x4 is
//   the UNSUPPORTED ES_USER_PRESENT whose combinations fail err 87) - the "display
//   requests are rejected here (err 87)" premise was that bug misread as an OS policy.
//   NEVER reintroduce non-canonical ES flag values: SYSTEM=0x1, DISPLAY=0x2 (winbase.h).
// - Battery rule (operator decision 2026-11-27): hold on AC only; release on battery and
//   re-take on AC via SystemEvents.PowerModeChanged, logged loudly + tray balloon. A
//   re-plug NEVER wakes the overlay - only human input does.
// - Human idle clock = GetLastInputInfo ONLY. Without injected input it is a pure human
//   clock (verified: 647 s monotonic, no resets), and touch AND pen advance it (verified)
//   - no raw-input sink, no hooks, no tagging needed.
// - Overlay visibility IS the phase (single source of truth; the old separate isDark flag
//   could desync from reality = the stuck-black bug class). ApplicationContext has NO main
//   form, so nothing is ever shown implicitly (v6 keeper mode parked a visible black
//   window that no code path could hide - proven root cause, 2026-11-27).
// - Dark is the OPERATOR's latched posture, not a lease-merged value: a lease's dark flag
//   counts at (re)arm; --dark against a live worker is an explicit push; tray-Hide
//   authority is absolute; a lease leaving NEVER relights or re-blanks anything.
// - The overlay is black, borderless, TopMost, primary-screen, Cursor = Cursors.No. The
//   panel is a hardware-verified OLED: black pixels emit ZERO light. NEVER
//   add brightness/ambient-sensor/power-plan writes: WmiSetBrightness SYNCs into the plan
//   on this build (stranded-dim-panel risk, 2026-11-17). Permanently out by operator rule.
// - The worker is spawned OUT OF TREE via WMI (Win32_Process.Create -> parent WmiPrvSE):
//   agent-harness process-tree reaping must not take it (forensics 2026-11-18).
// - NOTHING persists outside the worker process after a clean stop or a kill: the ES
//   request dies with the thread, the state files are removed on exit; status.json claim
//   present + pid dead = "protection is GONE" alarm (a fresh start re-arms and ADOPTS any
//   still-live foreign leases). Multi-monitor is out of scope (primary display only,
//   operator decision).
// - The UI thread performs NO file IO (mailbox poll + journal live on background
//   threads): a stalled disk/AV scan may never delay input handling. The 1 s tick body
//   NEVER throws out (try/catch + ALARM log) - a dead tick once meant a stuck overlay.
// - All files: %LOCALAPPDATA%\Awake\ (leases.json consumer-owned lease set - the ONLY
//   CLI-writable state, guarded by a named mutex; status.json worker claim + mirror;
//   awake.log async journal; retired.json per-lease expired-window trail: written only
//   when a worker retires with expired windows, each id consumed by that id's next start).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Windows.Forms;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0) { Cli.Help(); return 0; }
            var o = Opts.Parse(args);
            return o.Verb switch
            {
                "start" => Cli.Start(o),
                "stop" => Cli.Stop(o),
                "status" => Cli.Status(o),
                "renew-wait" => Cli.RenewWait(o),
                "selftest" => SelfTest.Run(o),
                "run" => Worker.Run(o),
                "help" => Cli.Help(),
                _ => Err(o),
            };
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("awake: " + e.Message);
            return 1;
        }
        finally { Keeper.Flush(); }   // async journal: never exit with lines still queued
    }
    static int Err(Opts o) { Console.Error.WriteLine($"unknown verb '{o.Verb}'"); Cli.Help(); return 2; }
}

sealed class Opts
{
    public string Verb = "";
    public int Minutes, Idle = 180;
    public int Lead;   // renew-wait only: 0 = default lead
    public bool Dark, Json, NoTray, All;
    public string Id = "default";
    public string StateDir = DefaultDir();

    public static string DefaultDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Awake");

    // Renewal lead (TASK-renewal-race, 2026-12-01): renew-wait fired at window-5 min and the AGENT's
    // renewal start landed 6+ min after the tick - AFTER the worker logged 'EXIT: retired'. A lead
    // must fit one full agent notice->command turn, so default = max(15 min, window/4); --lead
    // overrides. Reacting anywhere inside the lead still finds a LIVE worker to extend.
    public static int EffectiveLead(int minutes, int leadOverride) =>
        leadOverride > 0 ? leadOverride : Math.Max(15, minutes / 4);

    // Consumer identity (v8): explicit --id > $AWAKE_ID > $OPENCODE_SESSION_ID > "default".
    // Agents need NO command changes for per-session isolation: the harness exports
    // OPENCODE_SESSION_ID into every shell, so each top-level session gets its own lease.
    public static string ResolveId(string? explicitId) => IdUtil.Sanitize(
        explicitId
        ?? Environment.GetEnvironmentVariable("AWAKE_ID")
        ?? Environment.GetEnvironmentVariable("OPENCODE_SESSION_ID")
        ?? "default");

    public static Opts Parse(string[] args)
    {
        var o = new Opts { Verb = args[0].ToLowerInvariant() };
        string? idArg = null;
        for (int i = 1; i < args.Length; i++)
        {
            string a = args[i].ToLowerInvariant();
            switch (a)
            {
                case "--minutes" or "-m": o.Minutes = int.Parse(args[++i]); break;
                case "--idle": o.Idle = int.Parse(args[++i]); break;
                case "--lead": o.Lead = int.Parse(args[++i]); break;
                case "--id": idArg = args[++i]; break;
                case "--all": o.All = true; break;
                case "--heartbeat":
                    throw new ArgumentException("--heartbeat was removed in v7: the keep-awake is a display-on request now, " +
                                                "not an F15 cadence - drop the flag (it used to mean 'F15 every N s').");
                case "--dark": o.Dark = true; break;
                case "--json": o.Json = true; break;
                case "--no-tray": o.NoTray = true; break;
                case "--state-dir": o.StateDir = Path.GetFullPath(args[++i]); break;
                default: throw new ArgumentException($"unknown option '{args[i]}'");
            }
        }
        o.Id = ResolveId(idArg);
        if ((o.Verb == "start" || o.Verb == "run" || o.Verb == "renew-wait") && (o.Minutes < 1 || o.Minutes > 1440))
            throw new ArgumentException("--minutes 1..1440 is required for start/run/renew-wait");
        if (o.Lead != 0 && (o.Lead < 1 || o.Lead > 1440)) throw new ArgumentException("--lead must be 1..1440 (minutes of renewal notice)");
        if (o.Lead != 0 && o.Verb != "renew-wait") throw new ArgumentException("--lead only applies to renew-wait");
        if (o.All && o.Verb != "stop") throw new ArgumentException("--all only applies to stop (operator release-ALL)");
        if (o.Idle < 15 || o.Idle > 3600) throw new ArgumentException("--idle must be 15..3600");
        return o;
    }
}

static class IdUtil
{
    // ids become dictionary keys - keep them boring and filename-safe (defensive: the
    // leases file is one level deeper than any path an id can influence).
    public static string Sanitize(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "default";
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim().ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-');
        var s = sb.ToString().Trim('-', '.', '_');
        if (s.Length == 0) return "default";
        return s.Length > 64 ? s[..64] : s;
    }
}

// ONE lease per consumer inside leases.json. Writers are CLI processes ONLY (the worker
// never writes this file except via TryRetireLeases/Cleanup under the lease mutex), they
// serialize on Keeper.LeaseMutexName and publish with WriteAtomic - so a concurrent
// read-modify-write can never lose an entry (the v6.3 shared-mailbox class, closed by
// construction). The dark flag PERSISTS across renewals (a renewal without --dark keeps a
// previously-requested dark posture) and only matters at (re)arm.
sealed class Lease
{
    [JsonPropertyName("until")] public string Until = "";
    [JsonPropertyName("dark")] public bool Dark;
    [JsonPropertyName("timerPid")] public int TimerPid;               // live renew-wait process (0 = none)
    [JsonPropertyName("timerStartedAt")] public string? TimerStartedAt; // pid+starttime match: pid reuse cannot kill a stranger
    [JsonPropertyName("label")] public string? Label;
    [JsonPropertyName("updatedAt")] public string UpdatedAt = "";
}

sealed class LeasesDoc
{
    [JsonPropertyName("leases")] public Dictionary<string, Lease> Items = new();
}

// Worker-owned claim + status mirror (status.json): the pid+startedAt here ARE the claim -
// a present file naming a dead pid is the "protection is GONE" alarm. v8 absorbed the old
// keeper.json claim role; consumers are mirrored for humans/JSON but authoritative data
// lives in leases.json.
sealed class StatusMirror
{
    [JsonPropertyName("pid")] public int Pid;
    [JsonPropertyName("phase")] public string Phase = "lit";
    [JsonPropertyName("mode")] public string Mode = "keeper";
    [JsonPropertyName("hold")] public string Hold = "active";
    [JsonPropertyName("humanIdle")] public double HumanIdle;
    [JsonPropertyName("idleSeconds")] public int IdleSeconds = 180;
    [JsonPropertyName("startedAt")] public string StartedAt = "";
    [JsonPropertyName("updatedAt")] public string UpdatedAt = "";
    [JsonPropertyName("consumers")] public List<ConsumerOut> Consumers = new();
}

sealed class ConsumerOut
{
    [JsonPropertyName("id")] public string Id = "";
    [JsonPropertyName("until")] public string Until = "";
    [JsonPropertyName("live")] public bool Live;
    [JsonPropertyName("dark")] public bool Dark;
}

// Written ONLY when a worker retires because WINDOW(S) ENDED (never on stop - a deliberate
// stop is not a missed renewal). v8: one entry per expired lease, so a late renewal 'start'
// matches only its OWN id (TASK-renewal-race notice, per-consumer).
sealed class RetiredTrail
{
    [JsonPropertyName("id")] public string Id = "";
    [JsonPropertyName("pid")] public int Pid;
    [JsonPropertyName("mode")] public string Mode = "keeper";   // the mode the dead worker was in
    [JsonPropertyName("until")] public string? Until;
    [JsonPropertyName("retiredAt")] public string RetiredAt = "";
}

internal static class Keeper
{
    public static readonly JsonSerializerOptions J = new(JsonSerializerDefaults.Web) { IncludeFields = true, WriteIndented = false };

    public static string LeasesPath(Opts o) => Path.Combine(o.StateDir, "leases.json");
    public static string LogPath(Opts o) => Path.Combine(o.StateDir, "awake.log");
    public static string StatusPath(Opts o) => Path.Combine(o.StateDir, "status.json");

    // Windows refuses to replace/delete a file held open WITHOUT FILE_SHARE_DELETE, so
    // EVERY mailbox/log open uses ReadWrite|Delete plus a bounded retry: a busy file can
    // neither strand a command nor fake a state change (v6.3 stop-swallowing class).
    const FileShare Share = FileShare.ReadWrite | FileShare.Delete;

    public enum ReadResult { Ok, Missing, Failed }
    public static ReadResult TryReadAllText(string path, out string? text)
    {
        for (int i = 0; i < 12; i++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, Share);
                using var sr = new StreamReader(fs);
                text = sr.ReadToEnd();
                return ReadResult.Ok;
            }
            catch (Exception e)
            {
                if (e is FileNotFoundException or DirectoryNotFoundException) { text = null; return ReadResult.Missing; }
                if (e is not (IOException or UnauthorizedAccessException)) throw;
                Thread.Sleep(40 + 60 * i);
            }
        }
        text = null;
        return ReadResult.Failed;
    }

    public static bool WriteAtomic(string path, string text)
    {
        string tmp = path + "." + Environment.ProcessId + ".tmp";
        for (int i = 0; i < 12; i++)
        {
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, Share))
                using (var sw = new StreamWriter(fs)) sw.Write(text);
                File.Move(tmp, path, overwrite: true);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(40 + 60 * i); }
        }
        try { File.Delete(tmp); } catch { }
        return false;
    }

    public static void TryDelete(string path)
    {
        for (int i = 0; i < 12; i++)
        {
            try { File.Delete(path); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(40 + 60 * i); }
        }
    }

    // ---- leases ----
    public static DateTimeOffset? UntilOf(Lease? l) =>
        l != null && DateTimeOffset.TryParse(l.Until, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : null;

    public static List<KeyValuePair<string, Lease>> Live(LeasesDoc d)
    {
        var now = DateTimeOffset.Now;
        var r = new List<KeyValuePair<string, Lease>>();
        foreach (var kv in d.Items) if (UntilOf(kv.Value) > now) r.Add(kv);
        return r;
    }

    public static ReadResult ReadLeases(Opts o, out LeasesDoc? doc)
    {
        var r = TryReadAllText(LeasesPath(o), out var txt);
        if (r != ReadResult.Ok || txt == null) { doc = null; return r; }
        try { doc = JsonSerializer.Deserialize<LeasesDoc>(txt, J) ?? new LeasesDoc(); return ReadResult.Ok; }
        catch { doc = null; return ReadResult.Failed; }
    }

    sealed class LeaseLock : IDisposable
    {
        readonly Mutex m; readonly bool owned;
        public LeaseLock(Opts o, int timeoutMs)
        {
            m = new Mutex(false, LeaseMutexName(o));
            try { owned = m.WaitOne(timeoutMs); }
            catch (AbandonedMutexException) { owned = true; }   // a writer DIED holding it - the handle is ours now
        }
        public bool Owned => owned;
        public void Dispose() { if (owned) { try { m.ReleaseMutex(); } catch { } } m.Dispose(); }
    }

    // The v8 write protocol: read-modify-write under a named mutex, publish via
    // WriteAtomic. Readers NEVER block (atomic replace = always a complete doc). A killed
    // writer releases the mutex via its handle (AbandonedMutexException -> owned); the
    // bounded timeout keeps a wedged AV lock loud ('busy, retry'), never a silent loss.
    public static bool MutateLeases(Opts o, Func<LeasesDoc, bool> mutate, int timeoutMs = 8000)
    {
        using var lk = new LeaseLock(o, timeoutMs);
        if (!lk.Owned) return false;
        var r = ReadLeases(o, out var d);
        if (r == ReadResult.Failed) return false;   // NEVER overwrite what we cannot read
        d ??= new LeasesDoc();
        if (!mutate(d)) return false;
        Directory.CreateDirectory(o.StateDir);
        return WriteAtomic(LeasesPath(o), JsonSerializer.Serialize(d, J));
    }

    // operator release-ALL: the mutex serializes; on timeout the delete still happens
    // (operator authority beats bookkeeping) and the caller logs it.
    public static void ClearLeases(Opts o)
    {
        using var lk = new LeaseLock(o, 8000);
        TryDelete(LeasesPath(o));
    }

    // worker retire: remove the file ONLY if nothing is live (re-checked under the mutex);
    // false = a live lease appeared mid-exit (retire CANCELLED) or the lock was busy.
    public static bool TryRetireLeases(Opts o, int timeoutMs = 3000)
    {
        using var lk = new LeaseLock(o, timeoutMs);
        if (!lk.Owned) return false;
        var r = ReadLeases(o, out var d);
        if (r == ReadResult.Ok && d != null && Live(d).Count > 0) return false;
        TryDelete(LeasesPath(o));
        return true;
    }

    // ---- status claim + mirror ----
    public static StatusMirror? LoadStatus(Opts o)
    {
        if (TryReadAllText(StatusPath(o), out var txt) != ReadResult.Ok || txt == null) return null;
        try { return JsonSerializer.Deserialize<StatusMirror>(txt, J); } catch { return null; }
    }
    public static void SaveStatus(Opts o, StatusMirror m)
    {
        try
        {
            Directory.CreateDirectory(o.StateDir);
            WriteAtomic(StatusPath(o), JsonSerializer.Serialize(m, J));
        }
        catch { /* mirror is best-effort */ }
    }

    // pid + start-time match (immune to pid reuse): the live worker's claim, null = none.
    public static StatusMirror? StatusClaim(Opts o)
    {
        var m = LoadStatus(o);
        if (m == null || m.Pid <= 4) return null;   // 0/4 would be the System Idle process
        try
        {
            var p = Process.GetProcessById(m.Pid);
            if (!string.IsNullOrEmpty(m.StartedAt))
            {
                try
                {
                    var s = DateTimeOffset.Parse(m.StartedAt, CultureInfo.InvariantCulture);
                    if (Math.Abs((p.StartTime - s.LocalDateTime).TotalSeconds) > 5) return null;
                }
                catch { return null; }
            }
            return m;
        }
        catch { return null; }
    }

    // ---- retired trail (array, one entry per expired lease of the last retire) ----
    public static string RetiredPath(Opts o) => Path.Combine(o.StateDir, "retired.json");

    public static List<RetiredTrail> LoadRetiredList(Opts o)
    {
        if (TryReadAllText(RetiredPath(o), out var txt) != ReadResult.Ok || txt == null) return new();
        try { return JsonSerializer.Deserialize<List<RetiredTrail>>(txt, J) ?? new(); } catch { return new(); }
    }
    public static void SaveRetiredList(Opts o, List<RetiredTrail> l)
    {
        try
        {
            if (l.Count == 0) { TryDelete(RetiredPath(o)); return; }
            Directory.CreateDirectory(o.StateDir);
            WriteAtomic(RetiredPath(o), JsonSerializer.Serialize(l, J));
        }
        catch { /* best-effort: a lost trail costs only the notice, never protection */ }
    }

    // Kill a consumer's boxed renew-wait process. pid+start-time match: a reused pid can
    // never kill a stranger.
    public static bool KillTimer(Opts o, Lease? l)
    {
        if (l == null || l.TimerPid <= 4) return false;
        try
        {
            var p = Process.GetProcessById(l.TimerPid);
            if (!string.IsNullOrEmpty(l.TimerStartedAt))
            {
                try
                {
                    var s = DateTimeOffset.Parse(l.TimerStartedAt, CultureInfo.InvariantCulture);
                    if (Math.Abs((p.StartTime - s.LocalDateTime).TotalSeconds) > 5) return false;   // pid REUSED - not ours
                }
                catch { return false; }
            }
            p.Kill(true);
            Keeper.Log(o, $"[keeper] renewal timer pid {l.TimerPid} terminated");
            return true;
        }
        catch { return false; }
    }

    // Journal is ASYNC: callers only enqueue - the retrying, shared-safe append happens on
    // a background thread so the worker's UI thread NEVER touches a file. Flush() before
    // any process exit; the thread is background, so a forgotten Flush only costs trailing
    // lines, never a hang.
    static readonly ConcurrentQueue<string> LogQ = new();
    static Thread? logThread;
    static Opts? logOpts;

    public static void Log(Opts o, string msg)
    {
        LogQ.Enqueue($"{DateTime.Now.ToString("s", CultureInfo.InvariantCulture)} [pid {Environment.ProcessId}] {msg}\n");
        lock (LogQ)
        {
            logOpts = o;   // one state dir per process (CLI and worker each use exactly one)
            if (logThread == null)
            {
                var th = new Thread(LoggerLoop) { IsBackground = true, Name = "awake-log" };
                logThread = th;
                th.Start();
            }
        }
    }

    static void LoggerLoop()
    {
        while (true) { DrainOnce(); Thread.Sleep(60); }
    }

    static void DrainOnce()
    {
        var o = logOpts;
        if (o == null) return;
        var sb = new StringBuilder();
        while (LogQ.TryDequeue(out var l)) sb.Append(l);
        if (sb.Length == 0) return;
        for (int i = 0; i < 10; i++)
        {
            try
            {
                Directory.CreateDirectory(o.StateDir);
                using var fs = new FileStream(LogPath(o), FileMode.Append, FileAccess.Write, Share);
                using var sw = new StreamWriter(fs);
                sw.Write(sb.ToString());
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(50 + 50 * i); }
        }
        LogQ.Enqueue(sb.ToString());   // best-effort: never lose, order may skew under lock storms
    }

    public static void Flush()
    {
        for (int i = 0; i < 12 && !LogQ.IsEmpty; i++) DrainOnce();
    }

    public static string MutexName(Opts o)
    {
        var h = SHA256.HashData(Encoding.UTF8.GetBytes(o.StateDir.ToLowerInvariant()));
        return "Local\\awake_" + Convert.ToHexString(h, 0, 8);
    }
    public static string LeaseMutexName(Opts o) => MutexName(o) + "_leases";
}
// ==== Cli ====
internal static class Cli
{
    public static int Help()
    {
        Console.WriteLine(
"""
awake - keep-awake (display-on request) + zero-light dark overlay, MULTI-CONSUMER (files: %LOCALAPPDATA%\Awake\)
  start --minutes N [--dark] [--idle S] [--id ID]
        arm/extend protection. Each CONSUMER owns a LEASE (id: --id, else $AWAKE_ID, else
        $OPENCODE_SESSION_ID, else 'default' - agents get a per-session id automatically).
        One worker holds the display-on + system request for its WHOLE life, so Windows
        never idles the display into blank/Modern Standby (the S0ix doze silently kills
        background processes on this box). The effective window is the MAX over all live
        leases - a shorter consumer can NEVER shrink a longer one - and the worker retires
        only when the LAST live lease is gone. A start against a live worker = ATTACH/extend
        (never re-blanks); --dark pushes the overlay onto a live worker explicitly. The dark
        flag persists across renewals; renew WITHOUT --dark. A fresh start that finds ITS
        OWN lease just retired prints '*** RENEWAL MISSED: WINDOW HAD EXPIRED' - a late
        renewal is a FRESH arm, not an extend; a dark-phase loss is re-darked only
        deliberately: stop --id ID + start --minutes N --id ID --dark.
        The request is held on AC only: unplugging RELEASES it (logged loudly), re-plugging
        re-takes it (the overlay never wakes on re-plug - only human input does).
  stop [--id ID] | stop --all
        releases ONLY the caller's OWN lease (+ its renewal timer); the worker exits (one
        F15 release pulse) only when no live lease remains - other consumers keep
        protection. 'stop --all' is the OPERATOR release-everything (all leases + all
        timers; prints foreign ids it releases). The worker shows a tray icon (status
        tooltip + Hide + Open log + Stop=release-ALL) while running; --no-tray hides it.
        'Hide black screen (keep armed)' dismisses the overlay for good this run (the
        worker demotes to keeper, never re-blanks again). In dark phase the overlay covers
        the taskbar - any human input wakes it first, THEN the tray is reachable. CLI stop
        always works.
  status [--json]   RUNNING + hold state + phase + human idle + ALL consumers (id, until).
  renew-wait --minutes N [--lead L] [--id ID]
        renewal alarm for YOUR lease: registers its pid in your lease, sleeps until ~L min
        remain (default lead = max(15, N/4) min - the old fixed 5 min sat BELOW realized
        agent notice->command latency), then AT THE TICK: lease still live => renewal alarm
        ('start --minutes N --id ID', NO --dark, + respawn this timer); lease gone/expired
        => 'STAND DOWN' (an operator release or an expiry already got you - do NOT renew).
        Run AS an agent background job; its completion is the agent's renewal alarm.
  selftest --state-dir <tmp>   isolated end-to-end self-check (synthetic input is used in
        tests ONLY); never arm/stop the real instance from it.
THE TOOL: published FRAMEWORK-DEPENDENT at <source-dir>\\bin\\awake.exe (~200 KB; needs the
.NET 10 Windows Desktop runtime). Rebuild: dotnet publish awake.cs -c Release -o bin
(During development 'dotnet run awake.cs' also works; it spawns the worker from an
installed runtime copy to avoid locking the temp build.)
""");
        return 0;
    }

    static string RenewalLoopHelp(Opts o)
    {
        int tickLead = Math.Min(Opts.EffectiveLead(o.Minutes, 0), o.Minutes - 1);   // tiny windows retire before the full lead
        string rt = Environment.ProcessPath ?? "awake.exe";
        return $"Renewal loop: start as a background job NOW: \"{rt}\" renew-wait --minutes {o.Minutes} --id {o.Id} " +
               $"(ticks ~{tickLead} min before expiry - the renewal is DUE AT the TICK, not when your turn gets to it); " +
               "when it fires: still working => re-run 'start --minutes " + o.Minutes + " --id " + o.Id + "' WITHOUT --dark; " +
               "finished => 'stop --id " + o.Id + "' (releases ONLY your lease - other consumers keep protection). " +
               "NEVER re-run 'start --dark' as a renewal (it turns the overlay ON while you may be at the machine).";
    }

    public static int Start(Opts o)
    {
        Directory.CreateDirectory(o.StateDir);
        var now = DateTimeOffset.Now;
        string until = now.AddMinutes(o.Minutes).ToString("o", CultureInfo.InvariantCulture);

        var pr = Keeper.ReadLeases(o, out var doc);
        if (pr == Keeper.ReadResult.Failed)
        {
            Keeper.Log(o, "[cli] start FAILED: leases unreadable (busy/corrupt) - nothing armed");
            Console.Error.WriteLine("awake: leases unreadable (busy/corrupt) - re-run 'start'.");
            return 1;
        }
        doc ??= new LeasesDoc();
        doc.Items.TryGetValue(o.Id, out var ownOld);

        bool ok = Keeper.MutateLeases(o, d =>
        {
            d.Items.TryGetValue(o.Id, out var e);
            d.Items[o.Id] = new Lease
            {
                Until = until,
                Dark = o.Dark || (e?.Dark ?? false),   // renewal WITHOUT --dark PRESERVES a requested dark posture
                TimerPid = e?.TimerPid ?? 0,
                TimerStartedAt = e?.TimerStartedAt,
                Label = e?.Label,
                UpdatedAt = now.ToString("o", CultureInfo.InvariantCulture),
            };
            return true;
        });
        if (!ok)
        {
            Keeper.Log(o, $"[cli] start FAILED: lease '{o.Id}' NOT written (leases busy) - nothing armed");
            Console.Error.WriteLine("awake: could not write the lease (busy) - nothing armed; retry.");
            return 1;
        }

        // effective window = MAX over all live leases (own included) - shrink is impossible.
        var pr2 = Keeper.ReadLeases(o, out var d2);
        var live = pr2 == Keeper.ReadResult.Ok && d2 != null ? Keeper.Live(d2) : new List<KeyValuePair<string, Lease>>();
        var others = live.Where(kv => kv.Key != o.Id).OrderBy(kv => kv.Key).ToList();
        int n = live.Count;
        string eff = n > 0 ? live.Max(kv => Keeper.UntilOf(kv.Value)!.Value).ToString("t", CultureInfo.InvariantCulture) : "(none)";
        var claim = Keeper.StatusClaim(o);

        if (claim != null)
        {
            Keeper.Log(o, $"[cli] lease '{o.Id}' armed until {until} (ATTACH: live worker pid {claim.Pid}, {n} consumer(s), effective retire {eff})");
            Console.WriteLine($"Already RUNNING (pid {claim.Pid}, mode {claim.Mode}) - lease '{o.Id}' pushed until {until}; " +
                              $"effective retire {eff} ({n} consumer(s): {string.Join(", ", live.Select(kv => kv.Key))}). " +
                              "A live worker is never re-blanked; your lease extends only the window.");
            if (o.Dark && !string.Equals(claim.Mode, "dark", StringComparison.OrdinalIgnoreCase))
                Console.WriteLine("(--dark on a live worker: pushing the dark overlay NOW - the only way dark lands on a live keeper.)");
            Console.WriteLine(RenewalLoopHelp(o));
            return 0;
        }

        // ---- fresh arm ----
        var stale = Keeper.LoadStatus(o);
        if (stale != null)
        {
            Keeper.Log(o, $"[cli] stale worker claim: pid {stale.Pid} is GONE - protection WAS gone; the re-arm claims the mirror anew");
            Console.WriteLine($"Stale worker claim (pid {stale.Pid} died - that is the 'protection IS GONE' alarm); re-arming.");
        }
        if (others.Count > 0)
        {
            Keeper.Log(o, $"[cli] fresh arm ADOPTS {others.Count} live foreign lease(s): {string.Join(", ", others.Select(kv => kv.Key))}");
            Console.WriteLine($"Adopting {others.Count} live lease(s) from other consumer(s): " +
                              string.Join(", ", others.Select(kv => $"{kv.Key} (until {Keeper.UntilOf(kv.Value)!.Value:t})")) + ".");
        }
        if (ownOld is { TimerPid: not 0 })
            if (Keeper.KillTimer(o, ownOld))
                Keeper.Log(o, "[cli] own stale renewal timer killed on fresh arm (foreign timers self-silence at their tick)");
        string? missed = ConsumeRenewalMissNotice(o);
        if (missed != null) Console.WriteLine(missed);

        // The worker must NOT run from a 'dotnet run' temp build (a running image locks its
        // files and breaks every later rebuild) - install a stable copy into
        // <state-dir>\runtime\ and spawn it. A PUBLISHED exe spawns itself directly.
        string exe;
        if (AppContext.BaseDirectory.Replace('/', '\\').Contains(@"\dotnet\runfile\"))
        {
            string rtDir = Path.Combine(o.StateDir, "runtime");
            Directory.CreateDirectory(rtDir);
            foreach (var src in Directory.GetFiles(AppContext.BaseDirectory, "awake.*"))
            {
                string dst = Path.Combine(rtDir, Path.GetFileName(src));
                for (int tryN = 0; ; tryN++)
                {
                    try { File.Copy(src, dst, overwrite: true); break; }
                    catch (IOException) when (tryN < 10) { Thread.Sleep(300); }   // previous worker image may linger
                }
            }
            exe = Path.Combine(rtDir, "awake.exe");
        }
        else exe = Environment.ProcessPath ?? "awake.exe";

        var workerArgs = new[] { "run", "--minutes", o.Minutes.ToString(), "--idle", o.Idle.ToString(),
                                 "--state-dir", o.StateDir };
        if (o.Dark) workerArgs = workerArgs.Append("--dark").ToArray();
        if (o.NoTray) workerArgs = workerArgs.Append("--no-tray").ToArray();
        string spawnedVia = SpawnDetached(exe, workerArgs);
        Keeper.Log(o, $"[cli] worker spawned via {spawnedVia} (lease '{o.Id}', {n} consumer(s))");

        for (int i = 0; i < 60; i++)
        {
            Thread.Sleep(250);
            var c = Keeper.StatusClaim(o);
            if (c != null)
            {
                string mode = c.Mode == "dark" ? "dark overlay + keeper" : "lit keeper (no window)";
                Console.WriteLine($"STARTED (pid {c.Pid}, {mode}, spawned via {spawnedVia}): display-on+system request held for the " +
                                  $"WHOLE run; {n} consumer(s), lease '{o.Id}' until {until}, effective retire {eff}.");
                if (c.Mode == "dark")
                    Console.WriteLine($"Overlay: pixel black NOW (OLED: zero light; brightness/sensor untouched), " +
                                      $"human input wakes, re-blanks after {o.Idle} s human idle.");
                Console.WriteLine(RenewalLoopHelp(o));
                return 0;
            }
        }
        Console.Error.WriteLine("worker did not claim status.json within 15 s - check awake.log " +
                                "(a 'RUN refused' there mid-race means two consumers armed at once: retry 'start' - the other spawn won, your lease is live).");
        return 1;
    }

    // Renewal-miss detection (TASK-renewal-race fix #2, v8 per-lease): the worker leaves a
    // trail entry ONLY for leases whose WINDOW ENDED. A fresh start finding an entry younger
    // than ~2 min FOR ITS OWN ID IS the late renewal: it extended nothing, and if the dead
    // worker was DARK the operator's dark-room posture is gone. Announce loudly; foreign
    // entries are left untouched (each id consumes only its own notice). This code NEVER
    // darkens anything itself: re-dark stays the deliberate, human-visible step.
    public static string? ConsumeRenewalMissNotice(Opts o)
    {
        var list = Keeper.LoadRetiredList(o);
        var mine = list.Where(t => string.Equals(t.Id, o.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        if (mine.Count == 0) return null;
        list.RemoveAll(t => string.Equals(t.Id, o.Id, StringComparison.OrdinalIgnoreCase));
        Keeper.SaveRetiredList(o, list);
        var t = mine.OrderByDescending(x => x.RetiredAt).First();
        if (!DateTimeOffset.TryParse(t.RetiredAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) return null;
        double age = Math.Max(0, (DateTimeOffset.Now - at).TotalSeconds);
        if (age > 120) return null;   // an older expiry is history, not a lost race: consumed silently
        Keeper.Log(o, $"[cli] RENEWAL MISSED: lease '{o.Id}' window expired {age:n0} s ago (retired mode={t.Mode}, until={t.Until}); this start = fresh {(o.Dark ? "DARK" : "LIT")} arm, NOT an extend");
        if (o.Dark)
            return $"*** RENEWAL MISSED: WINDOW HAD EXPIRED {age:n0} s ago (lease '{o.Id}' retired in mode {t.Mode}). This start passes --dark, so it " +
                   "DELIBERATELY re-arms a NEW dark cycle - it is NOT an extend. Report the late renewal to the operator.";
        if (t.Mode == "dark")
            return $"*** RENEWAL MISSED: WINDOW HAD EXPIRED (dark phase lost) - re-armed LIT. Lease '{o.Id}' retired {age:n0} s ago, so this " +
                   "start could not extend it and the dark-room posture the operator asked for is GONE. Report this - never assume an extend. " +
                   $"Re-dark only as a deliberate, human-visible step: stop --id {o.Id} + start --minutes {o.Minutes} --id {o.Id} --dark.";
        return $"*** RENEWAL MISSED: WINDOW HAD EXPIRED {age:n0} s ago (lease '{o.Id}' retired LIT). This start is a FRESH arm, not an extend - renewals " +
               "must land while the worker is alive: run 'start' at the renew-wait tick, not later.";
    }

    // Spawn the worker OUTSIDE the caller's process tree (2026-11-18 forensics: agent
    // harnesses reap their shell's whole process tree; an in-tree worker dies with it).
    // WMI Win32_Process.Create parents under WmiPrvSE: different parent, job and console.
    static string SpawnDetached(string exe, string[] args)
    {
        try
        {
            var t = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (t != null)
            {
                dynamic locator = Activator.CreateInstance(t)!;
                dynamic svc = locator.ConnectServer(".", "root\\cimv2");
                dynamic wmiProc = svc.Get("Win32_Process");
                string cmd = "\"" + exe + "\" " + string.Join(" ", args.Select(a => a.Contains(' ') ? "\"" + a + "\"" : a));
                // console-subsystem exe (CLI needs stdout): SW_HIDE keeps the console off-screen
                dynamic startup = svc.Get("Win32_ProcessStartup").SpawnInstance_();
                startup.ShowWindow = 0;
                object? r = wmiProc.Create(cmd, Path.GetDirectoryName(exe), startup, null);
                if (r == null || Convert.ToInt32(r, CultureInfo.InvariantCulture) == 0) return "wmi (out-of-tree, hidden)";
            }
        }
        catch { }
        var psi = new ProcessStartInfo { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden, FileName = exe };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process.Start(psi);
        return "shell (in-tree FALLBACK - WMI unavailable)";
    }

    static string TimerNote(int timers) => timers > 0 ? $" {timers} renewal timer(s) terminated." : "";

    public static int Stop(Opts o)
    {
        var claim = Keeper.StatusClaim(o);
        var pr = Keeper.ReadLeases(o, out var doc);
        if (pr == Keeper.ReadResult.Failed)
        {
            Console.Error.WriteLine("awake: leases unreadable (busy/corrupt) - re-run 'stop'.");
            return 1;
        }
        doc ??= new LeasesDoc();
        int timers = 0;

        if (o.All)
        {
            var foreign = doc.Items.Keys.Where(k => !string.Equals(k, o.Id, StringComparison.OrdinalIgnoreCase)).OrderBy(k => k).ToList();
            foreach (var kv in doc.Items) if (Keeper.KillTimer(o, kv.Value)) timers++;
            bool had = doc.Items.Count > 0;
            Keeper.ClearLeases(o);
            Keeper.Log(o, $"[cli] stop --all: leases removed{(foreign.Count > 0 ? $" INCLUDING FOREIGN: {string.Join(", ", foreign)}" : "")}");
            if (foreign.Count > 0) Console.WriteLine($"stop --all released FOREIGN lease(s) too: {string.Join(", ", foreign)}.");
            if (claim == null) { Console.WriteLine((had ? "All leases released (no worker was armed)." : "Nothing was armed.") + TimerNote(timers)); return 0; }
            return FinishStop(o, claim, "stop --all", timers);
        }

        Lease? own = null;
        var remaining = new List<string>();
        string remMax = "";
        bool ok = Keeper.MutateLeases(o, d =>
        {
            d.Items.TryGetValue(o.Id, out own);
            d.Items.Remove(o.Id);
            var live = Keeper.Live(d);
            remaining = live.Select(kv => kv.Key).OrderBy(k => k).ToList();
            if (live.Count > 0) remMax = live.Max(kv => Keeper.UntilOf(kv.Value)!.Value).ToString("t", CultureInfo.InvariantCulture);
            return true;
        });
        if (!ok)
        {
            Console.Error.WriteLine("awake: could not release the lease (busy) - re-run 'stop'.");
            return 1;
        }
        if (own != null && Keeper.KillTimer(o, own)) timers = 1;
        Keeper.Log(o, $"[cli] stop: lease '{o.Id}' released{(own == null ? " (was absent)" : $" (was until {own.Until})")}; " +
                      (remaining.Count == 0 ? "LAST live lease" : $"still armed for: {string.Join(", ", remaining)}"));
        if (remaining.Count > 0)
        {
            Console.WriteLine($"Released lease '{o.Id}'; the worker STAYS ARMED for: {string.Join(", ", remaining)} (effective retire {remMax}).");
            return 0;
        }
        if (claim == null)
        {
            Console.WriteLine(own != null
                ? $"Released stale lease '{o.Id}' - no live worker was armed." + TimerNote(timers)
                : $"Not armed for '{o.Id}' (no lease, no live worker). 'stop --all' clears anything left behind by other consumers.");
            return 0;
        }
        // last live lease gone: the worker notices within ~1 s and exits itself.
        return FinishStop(o, claim, $"release of lease '{o.Id}'", timers);
    }

    static int FinishStop(Opts o, StatusMirror claim, string how, int timers)
    {
        for (int i = 0; i < 20; i++)
        {
            Thread.Sleep(250);
            if (Keeper.StatusClaim(o) == null)
            {
                Console.WriteLine("Stopped cleanly (worker acknowledged, EXIT logged, release pulse injected)." + TimerNote(timers));
                return 0;
            }
            // a consumer attached mid-release: staying armed is the CORRECT outcome.
            var rr = Keeper.ReadLeases(o, out var d);
            if (rr == Keeper.ReadResult.Ok && d != null && Keeper.Live(d).Count > 0)
            {
                Console.WriteLine("Released - a live lease (re)appeared mid-release: the worker stays armed for it. Check 'status'." + TimerNote(timers));
                return 0;
            }
        }
        try { var p = Process.GetProcessById(claim.Pid); p.Kill(true); p.WaitForExit(3000); } catch { }
        Keeper.TryDelete(Keeper.StatusPath(o));
        // A force-killed worker never reaches its Cleanup release pulse - do it here.
        uint pulseN = Native.ReleasePulse();
        Keeper.Log(o, $"[cli] FORCED stop ({how}) pid={claim.Pid} (worker did not exit within 5 s of its leases going away; RELEASE-pulse {(pulseN == 2 ? "injected" : "FAILED")})");
        Console.WriteLine("Stopped FORCED (worker did not exit within 5 s of its leases going away; release pulse injected)." + TimerNote(timers));
        return 0;
    }

    public static int Status(Opts o)
    {
        var m = Keeper.LoadStatus(o);
        var claim = Keeper.StatusClaim(o);
        var pr = Keeper.ReadLeases(o, out var doc);
        doc ??= new LeasesDoc();
        var now = DateTimeOffset.Now;
        var live = Keeper.Live(doc);
        var cons = doc.Items.Select(kv => new ConsumerOut
        {
            Id = kv.Key,
            Until = kv.Value.Until ?? "",
            Live = Keeper.UntilOf(kv.Value) > now,
            Dark = kv.Value.Dark,
        }).OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
        string eff = live.Count > 0 ? live.Max(kv => Keeper.UntilOf(kv.Value)!.Value).ToString("t", CultureInfo.InvariantCulture) : "(none)";

        if (o.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new StatusOut { Mirror = m, Alive = claim != null, Consumers = cons }, Keeper.J));
            return 0;
        }
        if (pr == Keeper.ReadResult.Failed && claim == null)
        {
            // a busy-but-present file must never print a confident 'OFF'
            Console.WriteLine("Awake: UNKNOWN - leases file present but unreadable after retries; re-run 'status'.");
            return 1;
        }
        if (claim == null)
        {
            if (m == null && doc.Items.Count == 0)
            { Console.WriteLine("Awake: OFF - normal sleep behavior (idle will blank + suspend)"); return 0; }
            if (m != null)
            {
                Console.WriteLine($"Awake: DEAD - status mirror names pid {m.Pid} but it is GONE - PROTECTION IS GONE. " +
                                  "Re-arm with 'start' (it re-arms and ADOPTS still-live leases).");
                if (live.Count > 0)
                    Console.WriteLine("  Live leases a re-arm will adopt: " +
                                      string.Join(", ", live.Select(kv => $"{kv.Key} (until {Keeper.UntilOf(kv.Value)!.Value:t})")) + ".");
                return 0;
            }
            Console.WriteLine($"Awake: OFF (no live worker) but leases remain on file: {string.Join(", ", cons.Select(c => c.Id))} - 'start' re-arms.");
            return 0;
        }
        string hold = string.IsNullOrEmpty(m!.Hold) ? "hold: (no mirror yet)"
            : m.Hold == "active" ? "hold: ACTIVE (display-on + system request held)"
            : "hold: RELEASED - ON BATTERY, protection is NOT active right now";
        string mode = m.Mode == "dark"
            ? $"DARK overlay cycle (overlay {(m.Phase == "dark" ? "VISIBLE" : "hidden")}, re-blank at {m.IdleSeconds} s human idle)"
            : "lit keeper (no window)";
        string consTxt = live.Count == 0 ? "no live leases (worker stopping)"
            : string.Join(", ", live.Select(kv => $"{kv.Key} until {Keeper.UntilOf(kv.Value)!.Value:t}{(kv.Value.Dark ? "*" : "")}"));
        Console.WriteLine($"Awake: RUNNING (pid {claim.Pid}) - {hold}, {mode}, human idle {m.HumanIdle:n0} s, retiring {eff} - {live.Count} consumer(s): {consTxt}.");
        return 0;
    }

    sealed class StatusOut { public StatusMirror? Mirror { get; set; } public bool Alive { get; set; } public List<ConsumerOut> Consumers { get; set; } = new(); }

    public static int RenewWait(Opts o)
    {
        int lead = Opts.EffectiveLead(o.Minutes, o.Lead);
        int span = Math.Max(1, o.Minutes - lead);
        var self = Process.GetCurrentProcess();
        string started = self.StartTime.ToString("o", CultureInfo.InvariantCulture);

        // Register as the owner of THIS lease's renewal alarm (no live lease => nothing to
        // renew: stand down instead of leaving a timer that would fire a false alarm).
        bool has = Keeper.MutateLeases(o, d =>
        {
            if (!d.Items.TryGetValue(o.Id, out var e)) return false;
            if (!(Keeper.UntilOf(e) > DateTimeOffset.Now)) return false;
            e.TimerPid = Environment.ProcessId;
            e.TimerStartedAt = started;
            return true;
        });
        if (!has)
        {
            Console.WriteLine($"renew-wait: no live lease '{o.Id}' - STAND DOWN (nothing to renew; 'start --minutes N --id {o.Id}' arms first).");
            return 0;
        }
        Thread.Sleep(span * 60_000);

        var pr = Keeper.ReadLeases(o, out var d);
        bool liveLease = pr == Keeper.ReadResult.Ok && d != null && d.Items.TryGetValue(o.Id, out var own) && Keeper.UntilOf(own) > DateTimeOffset.Now;
        if (liveLease)
            Keeper.MutateLeases(o, x => { if (x.Items.TryGetValue(o.Id, out var e)) { e.TimerPid = 0; e.TimerStartedAt = null; } return true; });
        if (!liveLease && pr != Keeper.ReadResult.Failed)
        {
            Keeper.Log(o, $"[renew-wait] tick: lease '{o.Id}' gone/expired - STAND DOWN (do NOT renew)");
            Console.WriteLine($"renew-wait: lease '{o.Id}' is GONE/EXPIRED - STAND DOWN: an operator release or an expiry already got you. " +
                              "Do NOT renew and do NOT respawn this timer; report to the operator if the armed task is not finished.");
            return 0;
        }
        Console.WriteLine($"renewal tick (lease '{o.Id}'): the window expires in ~{o.Minutes - span} min - DUE NOW, at this TICK: still working => " +
                          $"'start --minutes {o.Minutes} --id {o.Id}' (NO --dark) + respawn this timer; finished => 'stop --id {o.Id}'. " +
                          "A renewal that lands after the retire CANNOT extend - it re-arms fresh and a dark phase is lost.");
        return 0;
    }
}
// ==== Native ====
internal static class Native
{
    // CANONICAL winbase.h values ONLY (SYSTEM=0x1, DISPLAY=0x2): the lineage bug that
    // caused the whole F15 detour was using 0x2/0x4, where 0x4 = ES_USER_PRESENT is
    // unsupported and poisons the call with err 87. Do not "fix" these back.
    static class EsNative
    {
        [DllImport("kernel32.dll", SetLastError = true)] public static extern uint SetThreadExecutionState(uint f);
    }
    public static class Es
    {
        public const uint Continuous = 0x80000000, System = 0x00000001, Display = 0x00000002;
        // SetThreadExecutionState RETURNS THE PREVIOUS state (0 = failure) - never read it as the new one.
        public static (bool ok, uint prev, int err) Hold()
        {
            uint r = EsNative.SetThreadExecutionState(Continuous | System | Display);
            return (r != 0, r, Marshal.GetLastWin32Error());
        }
        public static void Clear() => EsNative.SetThreadExecutionState(Continuous);
    }

    // THE human idle clock: win32k's session-wide last-input tick. With zero injected
    // input it is pure human (verified monotonic 647 s), and touch AND pen advance it
    // (verified 2026-11-27) - no hooks, no raw-input sink, no tagging.
    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
    public static uint GllRaw()
    {
        var lii = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref lii) ? lii.dwTime : 0;
    }
    public static double GllIdleSeconds() => unchecked((uint)(Environment.TickCount64 - GllRaw())) / 1000.0;

    // Synthetic input. The ONLY product-path injection is ReleasePulse below (one-shot, at
    // request release); selftest additionally moves the mouse. The union must carry both
    // MOUSEINPUT (32 B) and KEYBDINPUT (28 B) - x64 sizeof(INPUT) is 40 or SendInput err 87.
    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public INPUTUNION u; }
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    public static void TestMoveMouse()
    {
        var a = new INPUT[1];
        a[0].type = 0 /*INPUT_MOUSE*/; a[0].u.mi.dx = 6; a[0].u.mi.dy = 4; a[0].u.mi.dwFlags = 0x00000001 /*MOUSEEVENTF_MOVE*/;
        SendInput(1, a, Marshal.SizeOf(typeof(INPUT)));
    }

    // RELEASE pulse (v7.2, operator request 2026-12-15): one F15 down+up at the moment the
    // display-on request goes away. A long armed run leaves the session idle clock huge, so
    // the instant protection ends the OEM OLED screensaver engages and keeps the display lit;
    // one injected keypress resets the idle clock so post-release behaves like normal use
    // (full idle timeout elapses first). F15: on no keyboard, toggles nothing, moves no
    // cursor (Scroll Lock would toggle state; a mouse move would jump the pointer).
    // Returns the number of events injected (2 = ok). NEVER call this periodically - the
    // periodic-keepalive design is dead (see file header); protection is the ES request.
    public static uint ReleasePulse()
    {
        var a = new INPUT[2];
        a[0].type = 1 /*INPUT_KEYBOARD*/; a[0].u.ki.wVk = 0x7E /*VK_F15*/;
        a[1].type = 1; a[1].u.ki.wVk = 0x7E; a[1].u.ki.dwFlags = 0x0002 /*KEYEVENTF_KEYUP*/;
        return SendInput(2, a, Marshal.SizeOf(typeof(INPUT)));
    }
}

// ==== Overlay ====
// The form's OWN events wake it (KeyDown/MouseDown/MouseWheel + MouseMove with a NONZERO
// delta - parked-cursor republishes must not wake); the 1 s tick adds a GetLastInputInfo
// backstop for anything the form never sees. No WM_INPUT sink: touch/pen advance the
// session clock (verified), so it would be redundant.
sealed class Overlay : Form
{
    public Action<string>? OnWake;
    long lastX = long.MinValue, lastY = long.MinValue;
    public Overlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Black;
        TopMost = true;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
        // Cursors.No, not Cursor.Hide(): a single cursor sprite glowing over the zero-light
        // black screen defeats the whole dark-room posture.
        Cursor = Cursors.No;
    }
    // recompute from the primary screen on EVERY show (resolution/DPI can change while dark)
    public void Reposition() =>
        Bounds = (Screen.PrimaryScreen ?? Screen.AllScreens.FirstOrDefault())?.Bounds ?? SystemInformation.VirtualScreen;

    void Wake(string why) => OnWake?.Invoke(why);
    protected override void OnKeyDown(KeyEventArgs e) { Wake("key"); base.OnKeyDown(e); }
    protected override void OnMouseDown(MouseEventArgs e) { Wake("mouse click"); base.OnMouseDown(e); }
    protected override void OnMouseWheel(MouseEventArgs e) { Wake("mouse wheel"); base.OnMouseWheel(e); }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        bool nonzero = lastX != long.MinValue && (e.X != lastX || e.Y != lastY);
        lastX = e.X; lastY = e.Y;
        if (nonzero) Wake("mouse move");
        base.OnMouseMove(e);
    }
}
// ==== Worker ====
internal static class Worker
{
    sealed class WState
    {
        public string Mode = "keeper";
        public int IdleSeconds = 180;
        public string Until = "";
        public string StartedAt = "";
    }

    public static int Run(Opts o)
    {
        using var mtx = new Mutex(false, Keeper.MutexName(o));
        if (!mtx.WaitOne(0)) { Keeper.Log(o, "RUN refused: another worker owns this instance"); return 2; }

        // THE worker exists FOR the leases: no live leases -> refuse (the CLI always writes
        // its own lease before spawning; a refusal means nothing is armed anymore).
        var pr0 = Keeper.ReadLeases(o, out var doc0);
        var now = DateTimeOffset.Now;
        if (pr0 == Keeper.ReadResult.Failed) { Keeper.Log(o, "RUN refused: leases unreadable (busy/corrupt)"); Keeper.Flush(); return 1; }
        var live0 = pr0 == Keeper.ReadResult.Ok && doc0 != null ? Keeper.Live(doc0) : new List<KeyValuePair<string, Lease>>();
        if (live0.Count == 0) { Keeper.Log(o, "RUN refused: no live leases (nothing armed)"); Keeper.Flush(); return 1; }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var st = new WState
        {
            // fresh-arm mode: dark if ANY live lease requests it (crash-re-adoption keeps a
            // dead-but-still-armed consumer's dark posture).
            Mode = (o.Dark || live0.Any(kv => kv.Value.Dark)) ? "dark" : "keeper",
            IdleSeconds = o.Idle,
            Until = live0.Max(kv => Keeper.UntilOf(kv.Value)!.Value).ToString("o", CultureInfo.InvariantCulture),
            StartedAt = now.ToString("o", CultureInfo.InvariantCulture),
        };
        int consumers = live0.Count;

        // THE protection: held on this (UI) thread for the process lifetime; process death
        // releases it automatically. Battery rule: AC only (operator decision 2026-11-27).
        bool holding = false;
        string BatteryHoldState() => holding ? "active" : "released-battery";
        void TakeRequest(string why)
        {
            var (ok, prev, err) = Native.Es.Hold();
            holding = ok;
            Keeper.Log(o, $"HOLD {why}: cont|sys|disp -> prev=0x{prev:X8} {(ok ? "HELD" : $"FAILED err={err} - PROTECTION NOT ACTIVE")}");
        }
        void ReleaseRequest(string why)
        {
            Native.Es.Clear();
            ReleasePulseLogged(why);
            holding = false;
            Keeper.Log(o, $"HOLD {why}: request RELEASED - {(IsOnAc() ? "on AC" : "ON BATTERY: idle will blank + suspend, background work at risk")}");
        }
        // v7.2: after ANY release, reset the session idle clock with one F15 so the OEM OLED
        // screensaver cannot engage on the spot from a multi-hour no-input backlog.
        void ReleasePulseLogged(string why)
        {
            uint n = Native.ReleasePulse();
            Keeper.Log(o, n == 2 ? $"RELEASE-pulse ({why}): F15 injected - idle clock reset (OEM OLED screensaver waits a full idle cycle)"
                                 : $"ALARM: RELEASE-pulse ({why}) FAILED - the OEM OLED screensaver may engage immediately");
        }
        static bool IsOnAc() => SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online;   // System.Windows.Forms enum
        if (IsOnAc()) TakeRequest("armed (AC)");
        else Keeper.Log(o, "START on BATTERY: display-on request NOT taken (AC-only hold, operator rule); will re-take on AC");

        var f = new Overlay();
        var ctx = new ApplicationContext();   // NO main form: nothing is ever shown implicitly (v7 root-cause fix)
        var t = new System.Windows.Forms.Timer { Interval = 1000 };
        bool shutting = false, hidden = false;
        long shownRaw = 0;   // latched session-input value at the moment the overlay was shown
        int tick = 0;

        void EnterDark()
        {
            if (shutting || f.Visible) return;
            f.Reposition();                 // primary-screen bounds recomputed EVERY show
            f.Show(); f.TopMost = true; f.Activate();
            Cursor.Hide();
            shownRaw = Native.GllRaw();
            Keeper.Log(o, $"DARK (human idle {Native.GllIdleSeconds():n0}s)");
        }
        void EnterLit(string why)
        {
            if (!f.Visible) return;         // visibility IS the phase - no separate flag to desync
            f.Hide();
            Cursor.Show();
            Keeper.Log(o, $"WAKE ({why})");
        }
        f.OnWake = why => EnterLit(why);    // form's own events dismiss immediately
        string RetireLabel()
        {
            try { return DateTimeOffset.Parse(st.Until, CultureInfo.InvariantCulture).ToString("HH:mm"); } catch { return "?"; }
        }
        void Cleanup(string why, List<RetiredTrail>? retired = null)
        {
            if (shutting) return;
            if (retired != null)
            {
                // Retire = ALL windows ended. Re-check under the lease mutex: a consumer that
                // attached mid-exit CANCELS the retire (we keep serving it; its 'start' saw a
                // live claim, so it will not spawn a refused second worker).
                if (!Keeper.TryRetireLeases(o))
                {
                    var rr = Keeper.ReadLeases(o, out var fd);
                    if (rr == Keeper.ReadResult.Ok && fd != null && Keeper.Live(fd).Count > 0)
                    { Keeper.Log(o, "retire CANCELLED: a live lease appeared mid-exit - staying armed"); return; }
                    Keeper.TryDelete(Keeper.LeasesPath(o));   // mutex busy but nothing live: remove anyway
                }
                Keeper.SaveRetiredList(o, retired);
            }
            else
            {
                // stop path: tidy only a doc an all-removed release left behind; NEVER touch
                // a doc that gained leases (those consumers re-arm through the DEAD alarm).
                var rr = Keeper.ReadLeases(o, out var d);
                if (rr == Keeper.ReadResult.Ok && d != null && d.Items.Count == 0) Keeper.TryDelete(Keeper.LeasesPath(o));
            }
            shutting = true;
            t.Stop();
            MarkShutting();
            try { tray?.Dispose(); } catch { } tray = null;
            EnterLit("shutdown");
            Native.Es.Clear();
            ReleasePulseLogged("worker exit");   // v7.2: fresh idle clock at release (see Native.ReleasePulse)
            Keeper.TryDelete(Keeper.StatusPath(o));
            Keeper.Log(o, $"EXIT: {why} (cursor + display request released, claim removed" +
                          (retired != null ? $", {retired.Count} expired-window trail(s) written)" : ")"));
            Keeper.Flush();
            ctx.ExitThread();
        }

        // ---- mailbox + mirror file IO NEVER on the UI thread (input must never wait on disk) ----
        var mlock = new object();
        Keeper.ReadResult mres = Keeper.ReadResult.Failed;   // Failed == 'no fresh read yet'
        LeasesDoc? mdoc = null;
        int[] stopFlag = new int[1];
        string phaseNow = "lit", holdNow = BatteryHoldState(), modeNow = st.Mode; double idleNow = 0;
        List<ConsumerOut> consNow = BuildCons(doc0);

        static List<ConsumerOut> BuildCons(LeasesDoc? d) =>
            d == null ? new()
                : d.Items.Select(kv => new ConsumerOut { Id = kv.Key, Until = kv.Value.Until ?? "", Live = Keeper.UntilOf(kv.Value) > DateTimeOffset.Now, Dark = kv.Value.Dark })
                       .OrderBy(c => c.Id, StringComparer.Ordinal).ToList();

        void WriteStatus()
        {
            try
            {
                string ph, hl, md; double idl; List<ConsumerOut> cs;
                lock (mlock) { ph = phaseNow; hl = holdNow; md = modeNow; idl = idleNow; cs = consNow; }
                if (ph == "exiting") return;
                Keeper.SaveStatus(o, new StatusMirror
                {
                    Pid = Environment.ProcessId,
                    Phase = ph,
                    Mode = md,
                    Hold = hl,
                    HumanIdle = idl,
                    IdleSeconds = st.IdleSeconds,
                    StartedAt = st.StartedAt,
                    Consumers = cs,
                    UpdatedAt = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture),
                });
            }
            catch { /* mirror is best-effort */ }
        }

        void MarkShutting()
        {
            Volatile.Write(ref stopFlag[0], 1);
            lock (mlock) { phaseNow = "exiting"; }
        }

        Microsoft.Win32.SystemEvents.SessionSwitch += (s, e) => Keeper.Log(o, "WTS: " + e.Reason);
        // Battery rule (operator decision): release off AC, re-take on AC; LOUD (journal +
        // balloon) - a silent release is the old 'status said RUNNING but unprotected' class.
        // A re-take NEVER wakes the overlay: re-plugging is not human input.
        Microsoft.Win32.SystemEvents.PowerModeChanged += (s, e) =>
        {
            if (e.Mode != Microsoft.Win32.PowerModes.StatusChange || shutting) return;
            try
            {
                if (IsOnAc())
                {
                    if (!holding)
                    {
                        TakeRequest("RE-TAKEN (AC restored)");
                        tray?.Balloon("Display-on request re-taken (back on AC).");
                        lock (mlock) { holdNow = BatteryHoldState(); }
                    }
                }
                else if (holding)
                {
                    ReleaseRequest("RELEASED (battery)");
                    tray?.Balloon("ALARM: unplugged - display-on request RELEASED, the box can now blank + suspend.");
                    lock (mlock) { holdNow = BatteryHoldState(); }
                }
            }
            catch (Exception bx) { Keeper.Log(o, $"ALARM: power-mode handling failed: {bx.Message}"); }
        };
        f.FormClosing += (s, e) => { if (!shutting) { Cleanup("window closed"); e.Cancel = true; } };

        // SECTION 1 in its OWN scope so every 'return' inside it skips ONLY the
        // leases consume. (v8 regression caught in review: the early returns sat
        // directly in the tick lambda and starved SECTION 2 - while the leases
        // file was unreadable the clock-backstop wake and the re-blank froze.)
        void LeasesSection()
        {
            try
            {
                if (Environment.GetEnvironmentVariable("AWAKE_SELFTEST_THROW") == "1")
                    throw new InvalidOperationException("injected tick fault (selftest)");
                Keeper.ReadResult mr; LeasesDoc? ld;
                lock (mlock) { mr = mres; ld = mdoc; }
                if (mr == Keeper.ReadResult.Missing) { Cleanup("leases removed (treated as stop)"); return; }
                if (mr == Keeper.ReadResult.Failed || ld == null) return;   // stay armed, cycle section below still runs

                var now2 = DateTimeOffset.Now;
                var lv = new List<KeyValuePair<string, Lease>>();
                var cons = new List<ConsumerOut>();
                bool anyDark = false;
                foreach (var kv in ld.Items)
                {
                    bool isl = Keeper.UntilOf(kv.Value) > now2;
                    cons.Add(new ConsumerOut { Id = kv.Key, Until = kv.Value.Until ?? "", Live = isl, Dark = kv.Value.Dark });
                    if (isl) { lv.Add(kv); anyDark |= kv.Value.Dark; }
                }
                cons.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
                lock (mlock) { consNow = cons; }

                if (lv.Count == 0)
                {
                    if (ld.Items.Count == 0) { Cleanup("all leases removed (stop)"); return; }
                    var trail = ld.Items.Select(kv => new RetiredTrail
                    {
                        Id = kv.Key,
                        Pid = Environment.ProcessId,
                        Mode = st.Mode,
                        Until = kv.Value.Until,
                        RetiredAt = now2.ToString("o", CultureInfo.InvariantCulture),
                    }).ToList();
                    Cleanup($"retired (all {trail.Count} window(s) ended)", retired: trail);
                    return;
                }
                consumers = lv.Count;
                st.Until = lv.Max(kv => Keeper.UntilOf(kv.Value)!.Value).ToString("o", CultureInfo.InvariantCulture);

                // dark push: a lease arriving with dark=true against a live LIT worker is an
                // explicit push (same authority as today's 'start --dark'); tray-Hide wins;
                // dark NEVER leaves on its own (a lease leaving never relights).
                if (anyDark && st.Mode != "dark")
                {
                    if (hidden)
                        Keeper.Log(o, "ignoring dark lease push: operator hid the black screen this run (stop + start --dark to re-arm)");
                    else
                    {
                        Keeper.Log(o, "mode: dark lease push (a consumer armed --dark against a live worker)");
                        st.Mode = "dark";
                        EnterDark();
                    }
                }
            }
            catch (Exception mx)
            {
                Keeper.Log(o, $"ALARM: leases tick section failed (ignored; wake/re-blank unaffected): {mx.GetType().Name}: {mx.Message}");
            }
        }

        t.Tick += (s, e) =>
        {
            if (shutting) return;
            tick++;
            LeasesSection();
            if (shutting) return;   // Cleanup ran inside (leases removed / retired)

            // SECTION 2: overlay cycle - the ONLY code that shows/hides the form.
            try
            {
                double idle = Native.GllIdleSeconds();
                if (st.Mode == "dark" && !hidden)
                {
                    if (f.Visible)
                    {
                        // latched backstop: ANY advance of the session input clock since the
                        // show is a human (touch included) - never compare 'idle < 1'.
                        if (Native.GllRaw() != shownRaw) EnterLit("human input (session clock backstop)");
                    }
                    else if (idle >= st.IdleSeconds) EnterDark();
                }
                if (f.Visible) f.TopMost = true;

                lock (mlock) { phaseNow = f.Visible ? "dark" : "lit"; holdNow = BatteryHoldState(); modeNow = st.Mode; idleNow = idle; }
                if (tick % 10 == 0) tray?.Update(f.Visible);
            }
            catch (Exception cx)
            {
                Keeper.Log(o, $"ALARM: cycle tick section failed (worker alive): {cx.GetType().Name}: {cx.Message}");
            }
        };

        // bootstrap: touch the handle (keeper NEVER shows the form); claim after wiring.
        var _handle = f.Handle;
        WriteStatus();   // THE CLAIM: status.json names this pid immediately so 'start' sees it in ms
        if (Keeper.LoadStatus(o)?.Pid != Environment.ProcessId)
        { Keeper.Log(o, "RUN aborted: could not write the status claim (busy)"); Keeper.Flush(); return 1; }
        Keeper.Log(o, $"START cs v8: {st.Mode}, {consumers} lease(s) until {st.Until}, display-on request {(holding ? "HELD" : "NOT held (battery)")} " +
                      $"(lease aggregation max-until, visibility-as-phase, bg mailbox, release pulse)");

        var mboxThread = new Thread(() =>
        {
            int mirrorCd = 0, fails = 0;
            while (Volatile.Read(ref stopFlag[0]) == 0)
            {
                try
                {
                    var r = Keeper.ReadLeases(o, out var parsed);
                    lock (mlock) { mres = r; mdoc = parsed; }
                    if (r == Keeper.ReadResult.Failed) { if (++fails % 30 == 1) Keeper.Log(o, $"leases read/parse failed x{fails} - staying armed"); }
                    else fails = 0;

                    if (++mirrorCd >= 5 && Volatile.Read(ref stopFlag[0]) == 0) { mirrorCd = 0; WriteStatus(); }
                }
                catch (Exception ix)
                {
                    // a dead mailbox = frozen mres = stale lease consumption: survive anything.
                    if (++fails % 30 == 1) Keeper.Log(o, $"ALARM: mailbox iteration threw x{fails} (thread kept alive): {ix.GetType().Name}: {ix.Message}");
                }
                Thread.Sleep(1000);
            }
        }) { IsBackground = true, Name = "awake-mailbox" };
        mboxThread.Start();

        if (st.Mode == "dark") EnterDark();   // immediate blackout on arm (dark mode only)
        t.Start();

        if (!o.NoTray)
            try
            {
                tray = new TrayUi(Keeper.LogPath(o),
                    () => $"awake - {(st.Mode == "dark" ? "dark+keeper" : "keeper")} - {(f.Visible ? "DARK" : "lit")} - {(holding ? "hold ACTIVE" : "hold RELEASED (battery)")} - {consumers} consumer(s) - retires {RetireLabel()}",
                    () =>
                    {
                        if (hidden) return;
                        bool believedDark = f.Visible;
                        hidden = true; st.Mode = "keeper";
                        if (believedDark)
                            EnterLit("HIDE from tray - black screen dismissed by hand; display-on request STAYS ARMED, no more darkening this run");
                        else
                        {
                            // The operator saw black while WE believe the overlay is hidden: attribute
                            // blame between our form and a foreign layer (OS blank / AMD / AsusOLEDShifter).
                            EnterLit("HIDE from tray WHILE WE BELIEVED LIT - operator saw a black screen our phase does not explain");
                            Keeper.Log(o, $"HIDE-forensics: overlay Visible=false at click; human idle={Native.GllIdleSeconds():n0}s phase=lit since start; sinceDarkEnd n/a (v7 has no phase flag)");
                            try
                            {
                                var shifter = Process.GetProcessesByName("AsusOLEDShifter");
                                Keeper.Log(o, $"HIDE-forensics: AsusOLEDShifter pids={(shifter.Length > 0 ? string.Join(",", shifter.Select(p => p.Id)) : "NONE")} - if present, the black layer may be the OEM OLED screen-saver, not our overlay");
                                foreach (var p in shifter) p.Dispose();
                            }
                            catch (Exception fx) { Keeper.Log(o, $"HIDE-forensics: OEM-layer probe failed: {fx.Message}"); }
                        }
                        tray?.Update(false);
                    },
                    () =>
                    {
                        // tray Stop = OPERATOR release-ALL: every lease + every renewal timer,
                        // then exit (the single worker's icon is the operator's authority).
                        Keeper.Log(o, "tray stop: OPERATOR release-ALL requested");
                        var rr = Keeper.ReadLeases(o, out var td);
                        int k = 0;
                        if (rr == Keeper.ReadResult.Ok && td != null) foreach (var kv in td.Items) if (Keeper.KillTimer(o, kv.Value)) k++;
                        Keeper.ClearLeases(o);
                        if (k > 0) Keeper.Log(o, $"tray stop: {k} renewal timer(s) terminated");
                        Cleanup("stop requested from tray (release-ALL)");
                    });
                tray.Balloon($"Armed ({st.Mode}, {consumers} consumer(s)): display-on request live, retires {RetireLabel()}. Hide/Stop from this menu.");
            }
            catch (Exception tx) { Keeper.Log(o, $"tray unavailable: {tx.Message}"); tray = null; }

        Application.Run(ctx);
        Cleanup("message loop ended");
        return 0;
    }
    static TrayUi? tray;
}
// ==== TrayUi ====
// At-a-glance status + 'Hide black screen (keep armed)' (operator authority: dismisses the
// overlay for good this run, demote to keeper, protection stays armed) + Open log + one-click
// Stop = OPERATOR release-ALL (every consumer's lease + every renewal timer). CAVEAT (by
// design): during the dark phase the overlay covers the taskbar, so the tray is reachable
// only after human input wakes - the CLI stop always works. A hard-killed worker's icon
// ghosts in the tray until hovered (standard Windows).
sealed class TrayUi : IDisposable
{
    readonly NotifyIcon icon;
    readonly ToolStripMenuItem header;
    readonly ContextMenuStrip menu;
    readonly Icon iconDark, iconLit;
    readonly Func<string> statusText;

    public TrayUi(string logPath, Func<string> statusText, Action hide, Action stop)
    {
        this.statusText = statusText;
        iconDark = MakeIcon(filled: true);
        iconLit = MakeIcon(filled: false);
        header = new ToolStripMenuItem(statusText()) { Enabled = false };
        var openLog = new ToolStripMenuItem("Open log", null, (s, e) =>
        {
            try { Process.Start(new ProcessStartInfo(logPath) { UseShellExecute = true }); } catch { }
        });
        var hideItem = new ToolStripMenuItem("Hide black screen (keep armed)", null, (s, e) => hide());
        var stopItem = new ToolStripMenuItem("Stop awake (release ALL consumers)", null, (s, e) => stop());
        menu = new ContextMenuStrip();
        menu.Items.AddRange(new ToolStripItem[] { header, new ToolStripSeparator(), openLog, new ToolStripSeparator(), hideItem, stopItem });
        icon = new NotifyIcon { Icon = iconLit, Text = "awake", ContextMenuStrip = menu, Visible = true };
        icon.DoubleClick += (s, e) => Balloon(statusText());
    }

    public void Update(bool isDark)
    {
        try
        {
            string s = statusText();
            icon.Text = s.Length > 127 ? s[..127] : s;  // NotifyIcon hard limit
            header.Text = s;
            icon.Icon = isDark ? iconDark : iconLit;
        }
        catch { }
    }

    public void Balloon(string text)
    {
        try { icon.ShowBalloonTip(4000, "awake", text, ToolTipIcon.Info); } catch { }
    }

    // drawn at runtime (no .ico asset; single-file doctrine)
    static Icon MakeIcon(bool filled)
    {
        using var bmp = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            if (filled)
            {
                using var sh = new SolidBrush(Color.FromArgb(120, 0, 0, 0));
                g.FillEllipse(sh, 3, 3, 12, 12);
                g.FillEllipse(Brushes.White, 2, 2, 11, 11);
            }
            else
            {
                using var dark = new Pen(Color.FromArgb(120, 0, 0, 0), 4f);
                using var white = new Pen(Color.White, 2f);
                g.DrawEllipse(dark, 3.5f, 3.5f, 9, 9);
                g.DrawEllipse(white, 3.5f, 3.5f, 9, 9);
            }
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        try { icon.Visible = false; } catch { }
        icon.Dispose(); menu.Dispose(); iconDark.Dispose(); iconLit.Dispose();
    }
}

// ==== SelfTest ====
// Isolated end-to-end check: awake selftest --state-dir <tmp>. Synthetic input (SendInput)
// here drives the overlay directly; the only product-path injection is the one-shot release
// pulse (v7.2), which the stop/retire checks below assert is journaled. Runs its OWN worker
// children in the given state dir; never touches the real %LOCALAPPDATA%\Awake instance.
// All lease identity here is 'selftest' (forced, immune to the runner's env).
internal static class SelfTest
{
    static int failures;
    static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name + (detail.Length > 0 ? "  [" + detail + "]" : ""));
        if (!ok) failures++;
    }
    static bool Poll(Func<bool> cond, int timeoutMs)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < end) { if (cond()) return true; Thread.Sleep(50); }
        return cond();
    }
    static bool OverlayVisible(int pid) => VisibleWindows(pid).Count > 0;
    static List<IntPtr> VisibleWindows(int pid)
    {
        var r = new List<IntPtr>();
        Win32.EnumWindows((h, l) =>
        {
            Win32.GetWindowThreadProcessId(h, out uint wpid);
            if (wpid == (uint)pid && Win32.IsWindowVisible(h)) r.Add(h);
            return true;
        }, IntPtr.Zero);
        return r;
    }
    static int RunWorker(Opts o, bool dark, int idle)
    {
        // in-tree child on purpose: selftest owns the process tree and stops it at the end
        var now = DateTimeOffset.Now;
        var un = now.AddMinutes(10).ToString("o", CultureInfo.InvariantCulture);
        if (!Keeper.MutateLeases(o, d => { d.Items[o.Id] = new Lease { Until = un, Dark = dark, UpdatedAt = now.ToString("o", CultureInfo.InvariantCulture) }; return true; }))
            throw new Exception("could not write the selftest lease (busy)");
        var psi = new ProcessStartInfo(Environment.ProcessPath ?? "awake.exe") { UseShellExecute = false };
        psi.ArgumentList.Add("run"); psi.ArgumentList.Add("--minutes"); psi.ArgumentList.Add("10");
        psi.ArgumentList.Add("--idle"); psi.ArgumentList.Add(idle.ToString());
        psi.ArgumentList.Add("--state-dir"); psi.ArgumentList.Add(o.StateDir);
        psi.ArgumentList.Add("--no-tray");
        if (dark) psi.ArgumentList.Add("--dark");
        var p = Process.Start(psi)!;
        if (!Poll(() => Keeper.StatusClaim(o) != null, 10000))
            throw new Exception("worker did not claim status.json in 10 s");
        return p.Id;
    }
    static void AddLease(Opts o, string id, DateTimeOffset until, bool dark = false)
    {
        var iso = until.ToString("o", CultureInfo.InvariantCulture);
        if (!Keeper.MutateLeases(o, d => { d.Items[id] = new Lease { Until = iso, Dark = dark, UpdatedAt = iso }; return true; }))
            throw new Exception($"could not add lease '{id}' (busy)");
    }
    static void StopWorker(Opts o)
    {
        Cli.Stop(o);
        Keeper.Flush();
    }

    public static int Run(Opts o)
    {
        if (string.Equals(o.StateDir, Opts.DefaultDir(), StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("selftest MUST run with --state-dir <tmp>: refusing to arm/kill the real instance.");
            return 2;
        }
        o.Id = "selftest";   // fixed identity: immune to $AWAKE_ID / $OPENCODE_SESSION_ID
        Console.WriteLine($"awake selftest in {o.StateDir}");
        Directory.CreateDirectory(o.StateDir);

        // --- 1) DARK lifecycle: immediate black, input hides <=1 s, re-blanks after --idle ---
        int idleSec = 15;
        int pid = RunWorker(o, dark: true, idle: idleSec);
        try
        {
            Check("dark: overlay visible right after arm", Poll(() => OverlayVisible(pid), 3000));
            Native.TestMoveMouse();
            Check("dark: injected input hides overlay <=1 s", Poll(() => !OverlayVisible(pid), 1000));
            bool reblank = Poll(() => OverlayVisible(pid), (idleSec + 3) * 1000);
            Check($"dark: re-blanks after --idle {idleSec} s", reblank);

            // --- 2) corrupt leases.json mid-run: wake must still work ---
            string good = File.ReadAllText(Keeper.LeasesPath(o));
            File.WriteAllText(Keeper.LeasesPath(o), "{not json!!");
            Thread.Sleep(1500);
            Check("corrupt leases: overlay still VISIBLE (worker stayed armed)", OverlayVisible(pid));
            Native.TestMoveMouse();
            Check("corrupt leases: wake still works", Poll(() => !OverlayVisible(pid), 2000));
            Keeper.WriteAtomic(Keeper.LeasesPath(o), good);

            // --- 3) locked leases.json: wake must still work ---
            // diagnostics: sample the SESSION input clock from outside while waiting -
            // if this check ever fails again the detail line proves which side froze
            // (peaked >= idle: worker-side; peaked < idle: someone/something touched the clock).
            double maxIdleSeen = 0;
            Poll(() => { maxIdleSeen = Math.Max(maxIdleSeen, Native.GllIdleSeconds()); return OverlayVisible(pid); }, (idleSec + 3) * 1000);
            Check("locked leases: re-blanked first", OverlayVisible(pid), $"external idle peaked {maxIdleSeen:F1}s");
            using (var blocker = new FileStream(Keeper.LeasesPath(o), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Native.TestMoveMouse();
                Check("locked leases: wake still works <=2 s", Poll(() => !OverlayVisible(pid), 2000));
            }

            // --- 4) injected tick fault: worker survives, wake still works ---
            // the fault hits the LEASES section; the cycle section must run regardless.
            // (AWAKE_SELFTEST_THROW can't be set on the already-running worker, so restart with it.)
            StopWorker(o);
            var env = Environment.GetEnvironmentVariable("AWAKE_SELFTEST_THROW");
            Environment.SetEnvironmentVariable("AWAKE_SELFTEST_THROW", "1");
            int pid2 = RunWorker(o, dark: true, idle: idleSec);
            try
            {
                Thread.Sleep(2500);   // let a few throwing ticks pass
                bool alive = Keeper.StatusClaim(o) != null;
                Check("tick fault: worker survived", alive);
                Native.TestMoveMouse();
                Check("tick fault: wake still works", Poll(() => !OverlayVisible(pid2), 2000));
                // a throwing tick can never acknowledge a release -> the CLI's forced path
                // (kill + release pulse) is the safety net:
                StopWorker(o);
                Check("tick fault: forced stop released protection", Keeper.StatusClaim(o) == null);
                string log4 = Keeper.TryReadAllText(Keeper.LogPath(o), out var l4) == Keeper.ReadResult.Ok ? l4! : "";
                Check("tick fault: CLI forced release logged + pulsed", log4.Contains("FORCED stop") && log4.Contains("RELEASE-pulse"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("AWAKE_SELFTEST_THROW", env);
                try { Process.GetProcessById(pid2).WaitForExit(5000); } catch { }
            }
        }
        finally { try { Process.GetProcessById(pid).Kill(true); } catch { } }

        // --- 5) clean stop: EXIT logged, state files gone ---
        int pid3 = RunWorker(o, dark: true, idle: idleSec);
        StopWorker(o);
        bool exited = Poll(() => Keeper.StatusClaim(o) == null, 5000);
        Check("stop: worker claim removed", exited);
        Check("stop: status mirror removed", !File.Exists(Keeper.StatusPath(o)));
        Check("stop: leases file removed with the last lease", !File.Exists(Keeper.LeasesPath(o)));
        string logTxt = Keeper.TryReadAllText(Keeper.LogPath(o), out var lt) == Keeper.ReadResult.Ok ? lt! : "";
        Check($"stop: EXIT logged by pid {pid3}", logTxt.Contains($"[pid {pid3}] EXIT"));
        Check($"stop: RELEASE-pulse logged by pid {pid3}", logTxt.Contains($"[pid {pid3}] RELEASE-pulse (worker exit)"));
        Check("stop: keeper process gone", !Running(pid3));
        Check("stop: NO expired-window trail (a deliberate stop is not a missed renewal)", !File.Exists(Keeper.RetiredPath(o)));

        // --- 6) ES state cleared: the request lives on the worker's thread, so process death
        // releases it (Win32 contract, asserted above). Ground truth via elevated
        // powercfg /requests when available; a non-elevated run reports SKIP, never a lie.
        bool esVerified = false, esAbsent = false; string esDetail = "powercfg unavailable";
        try
        {
            var psi = new ProcessStartInfo("powercfg") { RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("/requests");
            using var pc = Process.Start(psi)!;
            string po = pc.StandardOutput.ReadToEnd() + pc.StandardError.ReadToEnd();
            pc.WaitForExit(5000);
            if (po.Contains("administrator")) esDetail = "not elevated - ground truth skipped; process-death guarantee stands";
            else { esVerified = true; esAbsent = !po.Contains("awake.exe"); esDetail = po.Length > 120 ? po[..120].Replace('\n', ' ') : po; }
        }
        catch (Exception e) { esDetail = e.Message; }
        Check("stop: no awake.exe in powercfg /requests", esVerified ? esAbsent : true, esDetail + (esVerified ? "" : " (SKIP)"));

        // --- 7) KEEPER mode: overlay NEVER visible (the v6 stuck-black root cause) ---
        int pid4 = RunWorker(o, dark: false, idle: idleSec);
        bool everVisible = false;
        for (int i = 0; i < 25; i++) { if (OverlayVisible(pid4)) { everVisible = true; break; } Thread.Sleep(1000); }
        Check("keeper: overlay NEVER visible over 25 s", !everVisible);
        StopWorker(o);

        // --- 8) window RETIRE writes the expired-window trail (renewal-miss detection input) ---
        int pid5 = RunWorker(o, dark: false, idle: idleSec);
        AddLeaseWait(o, o.Id, DateTimeOffset.Now.AddSeconds(2));
        Check("retire: worker exits when its window ends (claim removed)", Poll(() => Keeper.StatusClaim(o) == null, 15000));
        try { Process.GetProcessById(pid5).WaitForExit(5000); } catch { }
        Check("retire: expired-window trail written with id + pid + mode",
              Poll(() => Keeper.LoadRetiredList(o).Any(t => t.Id == o.Id && t.Pid == pid5 && t.Mode == "keeper"), 3000));
        string log8 = Keeper.TryReadAllText(Keeper.LogPath(o), out var l8) == Keeper.ReadResult.Ok ? l8! : "";
        Check("retire: 'EXIT: retired' logged", log8.Contains($"[pid {pid5}] EXIT: retired"));
        Check("retire: RELEASE-pulse logged (a retired window releases too)", log8.Contains($"[pid {pid5}] RELEASE-pulse (worker exit)"));
        Keeper.TryDelete(Keeper.RetiredPath(o));

        // --- 9) renewal-miss notices are PER-LEASE + lead math (TASK-renewal-race acceptance) ---
        o.Minutes = 90;   // the notice embeds the fresh start's window into the re-dark command
        void WriteTrail(string id, string mode, double ageSeconds) => Keeper.SaveRetiredList(o, new List<RetiredTrail>
        {
            new() { Id = id, Pid = 1, Mode = mode, Until = "", RetiredAt = DateTimeOffset.Now.AddSeconds(-ageSeconds).ToString("o", CultureInfo.InvariantCulture) },
        });
        WriteTrail(o.Id, "dark", 40);
        string? notice = Cli.ConsumeRenewalMissNotice(o);
        Check("missed renewal: fresh DARK trail => loud WINDOW HAD EXPIRED + dark-phase-lost notice",
              notice != null && notice.Contains("WINDOW HAD EXPIRED") && notice.Contains("dark phase lost") && notice.Contains("start --minutes 90 --id selftest --dark"),
              notice == null ? "NO notice at all" : notice[..Math.Min(80, notice.Length)]);
        Check("missed renewal: notice consumed the trail", !File.Exists(Keeper.RetiredPath(o)));
        WriteTrail(o.Id, "dark", 5 * 60);
        Check("missed renewal: old trail is history, not a lost race => no notice (still consumed)",
              Cli.ConsumeRenewalMissNotice(o) == null && !File.Exists(Keeper.RetiredPath(o)));
        Check("missed renewal: no trail => no notice", Cli.ConsumeRenewalMissNotice(o) == null);
        Keeper.SaveRetiredList(o, new List<RetiredTrail>
        {
            new() { Id = "someone-else", Pid = 1, Mode = "dark", Until = "", RetiredAt = DateTimeOffset.Now.AddSeconds(-30).ToString("o", CultureInfo.InvariantCulture) },
        });
        Check("missed renewal: a FOREIGN id's trail is neither attributed nor consumed",
              Cli.ConsumeRenewalMissNotice(o) == null && Keeper.LoadRetiredList(o).Any(t => t.Id == "someone-else"));
        Keeper.TryDelete(Keeper.RetiredPath(o));
        Check("renew lead: 90 min -> 22 (window/4)", Opts.EffectiveLead(90, 0) == 22);
        Check("renew lead: 240 min -> 60 (window/4)", Opts.EffectiveLead(240, 0) == 60);
        Check("renew lead: 40 min -> 15 (floor fits an agent turn)", Opts.EffectiveLead(40, 0) == 15);
        Check("renew lead: --lead overrides the default", Opts.EffectiveLead(240, 8) == 8);

        // --- 10) MULTI-CONSUMER: attach never shrinks; a partial stop keeps the worker ---
        int pidA = RunWorker(o, dark: false, idle: idleSec);
        var t20 = DateTimeOffset.Now.AddMinutes(20).ToString("o", CultureInfo.InvariantCulture);
        AddLease(o, "other", DateTimeOffset.Parse(t20, CultureInfo.InvariantCulture));
        int rcS = Cli.Start(new Opts { Verb = "start", Minutes = 1, Idle = 180, StateDir = o.StateDir, Id = o.Id });
        Check("multi: start against a live worker ATTACHES (rc 0)", rcS == 0);
        var rr10 = Keeper.ReadLeases(o, out var d10);
        Check("multi: attach kept the foreign lease byte-identical (max-over-leases: no shrink is possible)",
              rr10 == Keeper.ReadResult.Ok && d10 != null && d10.Items.TryGetValue("other", out var ot) && ot.Until == t20 &&
              Keeper.UntilOf(ot) > Keeper.UntilOf(d10.Items[o.Id]));
        int rc10 = Cli.Stop(o);   // OWN lease only - 'other' must survive
        var rr10b = Keeper.ReadLeases(o, out var d10b);
        Check("multi: own stop with a foreign lease keeps the worker ARMED (the reported bug)",
              rc10 == 0 && Keeper.StatusClaim(o) != null);
        Check("multi: own lease gone, foreign untouched",
              rr10b == Keeper.ReadResult.Ok && d10b != null && !d10b.Items.ContainsKey(o.Id) && d10b.Items.ContainsKey("other"));
        // releasing the last lease by hand = a deliberate all-removed stop: exit, NO trail.
        Keeper.MutateLeases(o, d => { d.Items.Remove("other"); return true; });
        Check("multi: last lease released -> worker exits cleanly", Poll(() => Keeper.StatusClaim(o) == null, 15000));
        Check("multi: all-removed stop writes NO expired-window trail", !File.Exists(Keeper.RetiredPath(o)));
        Check("multi: emptied leases file tidied on exit", !File.Exists(Keeper.LeasesPath(o)));

        // --- 11) LEASE MUTEX: concurrent writers must not lose entries (lost-update guard) ---
        int errs = 0;
        var ths = new List<Thread>();
        for (int i = 0; i < 12; i++)
        {
            int n = i;
            var th = new Thread(() =>
            {
                var uni = DateTimeOffset.Now.AddMinutes(30).ToString("o", CultureInfo.InvariantCulture);
                if (!Keeper.MutateLeases(o, d => { d.Items["w" + n] = new Lease { Until = uni, UpdatedAt = uni }; return true; }))
                    Interlocked.Increment(ref errs);
            });
            ths.Add(th);
        }
        foreach (var th in ths) th.Start();
        foreach (var th in ths) th.Join(60000);
        var rr11 = Keeper.ReadLeases(o, out var d11);
        int got = d11?.Items.Keys.Count(k => k.StartsWith("w", StringComparison.Ordinal)) ?? 0;
        Check("leases: 12 concurrent mutex-writers all land (no lost update)", errs == 0 && rr11 == Keeper.ReadResult.Ok && got == 12, $"errs={errs} landed={got}");
        Keeper.ClearLeases(o);

        // --- 12) WORKER DEATH: DEAD claim + fresh arm ADOPTS live foreign leases ---
        int pidD = RunWorker(o, dark: false, idle: idleSec);
        var t15 = DateTimeOffset.Now.AddMinutes(15).ToString("o", CultureInfo.InvariantCulture);
        AddLease(o, "other2", DateTimeOffset.Parse(t15, CultureInfo.InvariantCulture));
        try { var pd = Process.GetProcessById(pidD); pd.Kill(true); pd.WaitForExit(5000); } catch { }
        Check("death: status mirror + dead pid => claim DEAD (the PROTECTION-GONE alarm basis)", Keeper.StatusClaim(o) == null);
        int rcD = Cli.Start(new Opts { Verb = "start", Minutes = 45, Idle = 180, StateDir = o.StateDir, Id = o.Id, NoTray = true });
        Check("death: re-arm respawns the worker (rc 0)", rcD == 0);
        var rrD = Keeper.ReadLeases(o, out var dD);
        Check("death: re-arm ADOPTED the foreign live lease untouched",
              rrD == Keeper.ReadResult.Ok && dD != null && dD.Items.TryGetValue("other2", out var o2) && o2.Until == t15);
        int rcA = Cli.Stop(new Opts { Verb = "stop", StateDir = o.StateDir, Id = o.Id, All = true });
        Check("release-ALL: worker gone + every lease cleared",
              rcA == 0 && Keeper.StatusClaim(o) == null && !File.Exists(Keeper.LeasesPath(o)));

        Console.WriteLine(failures == 0 ? "SELFTEST: ALL PASS" : $"SELFTEST: {failures} FAILURE(S)");
        Keeper.Flush();
        return failures == 0 ? 0 : 1;
    }

    static void AddLeaseWait(Opts o, string id, DateTimeOffset until)
    {
        var iso = until.ToString("o", CultureInfo.InvariantCulture);
        if (!Keeper.MutateLeases(o, d => { if (d.Items.TryGetValue(id, out var e)) e.Until = iso; return true; }))
            throw new Exception("could not shorten the lease (busy)");
    }

    static bool Running(int pid)
    {
        try { var p = Process.GetProcessById(pid); return !p.HasExited; } catch { return false; }
    }

    static class Win32
    {
        public delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint f);
    }
}
