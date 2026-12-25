using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BackupApp;

/// <summary>Drive and Ssd are backups. TestDrive/TestSsd check a backup end to end (open, write and read back,
/// verify stored data, restore samples and compare them with the originals). DryRun shows what a backup would
/// include without writing anything.</summary>
public enum RunKind { Drive, Ssd, TestDrive, TestSsd, DryRun }

public enum TestLevel { Quick, Standard, Thorough }

/// <summary>Live state of a running backup, written to progress.json so any open window can show it.</summary>
public sealed class Progress
{
    public string Kind { get; set; } = "";
    public string Step { get; set; } = "";
    public int StepIndex { get; set; }
    public int StepCount { get; set; }
    public double? Percent { get; set; }
    public string Detail { get; set; } = "";
    /// <summary>Names of the steps, as planned (filled in as they start when a run has no plan up front).</summary>
    public List<string> StepNames { get; set; } = new();
    public DateTime Started { get; set; }
    public int Pid { get; set; }
    public string Log { get; set; } = "";

    public static string File => Path.Combine(Paths.Root, "progress.json");

    public static Progress? Load()
    {
        try
        {
            var p = JsonSerializer.Deserialize<Progress>(System.IO.File.ReadAllText(File));
            if (p == null) return null;
            try { System.Diagnostics.Process.GetProcessById(p.Pid); } catch { return null; } // stale file
            return p;
        }
        catch { return null; }
    }

    /// <summary>Expected length of each step in seconds (from earlier runs), used to weight the overall bar.</summary>
    public double[]? Weights { get; set; }
    /// <summary>Steps of this run that no earlier run had, so they have no expected length.</summary>
    public int Untimed { get; set; }
    /// <summary>Of those, how many are still to come.</summary>
    public int UntimedLeft { get; set; }
    public DateTime StepStarted { get; set; }
    /// <summary>Expected end of the whole run, when it can be estimated.</summary>
    public DateTime? Eta { get; set; }
    /// <summary>Expected end of the current step, when only that can be estimated.</summary>
    public DateTime? StepEta { get; set; }

    /// <summary>Overall percentage, set by the runner every second (see Runner.UpdateEta); never goes down during a run.</summary>
    public double Overall { get; set; }

    /// <summary>Finished steps plus the given share of the current one, weighted by expected step length.</summary>
    public double WeightedOverall(double stepFraction)
    {
        if (StepCount == 0) return 0;
        if (Weights == null || Weights.Length != StepCount || Weights.Sum() <= 0) return 100.0 * (StepIndex + stepFraction) / StepCount;
        double done = Weights.Take(StepIndex).Sum() + (StepIndex < Weights.Length ? Weights[StepIndex] * stepFraction : 0);
        return Math.Min(100, 100.0 * done / Weights.Sum());
    }

    /// <summary>"about 1 h 10 min left · done around 23:40", or the current step's time left, or "".</summary>
    public string EtaText
    {
        get
        {
            if (Eta is { } e) return $"{Fmt.Left(e - DateTime.Now)} left · done around {e:HH:mm}" +
                (UntimedLeft > 0 ? $" (plus {UntimedLeft} step{(UntimedLeft > 1 ? "s" : "")} never timed before)" : "");
            if (StepEta is { } s) return $"this step: {Fmt.Left(s - DateTime.Now)} left (no earlier run to estimate the rest)";
            return "";
        }
    }
}

/// <summary>One line of a test or dry-run report.</summary>
public sealed record ReportLine(string State, string Text)
{
    public const string Pass = "pass", Fail = "fail", Warn = "warn", Info = "info";
}

/// <summary>Runs a backup, a backup test or a dry run. Used by the worker process.</summary>
public sealed class Runner
{
    static readonly Regex Pct = new(@"\((\d+(?:\.\d+)?)%\)|, (\d+)%,", RegexOptions.Compiled);
    static readonly Regex ToolLeft = new(@"ETA ((?:\d+(?:\.\d+)?[dhms])+)|((?:\d+(?:\.\d+)?[dhms])+) left|remaining ((?:\d+(?:\.\d+)?[dhms])+)", RegexOptions.Compiled); // rclone, Kopia snapshot, Kopia restore
    static readonly Regex StepLine = new(@"^(\d\d:\d\d:\d\d) (?:== (.+)|Done: (.+))$", RegexOptions.Compiled);
    double?[] estimates = Array.Empty<double?>();
    double? toolLeft;
    static readonly Regex LsLine = new(@"^(\S+)\s+(\d+)\s+(\S+ \S+ \S+)\s+(\S+)\s+(.+)$", RegexOptions.Compiled);

    /// <summary>Name of the image-copy step in the failure list.</summary>
    public const string ImagesPart = "system images";

    /// <summary>The parts that failed in the finished run (empty when it succeeded).</summary>
    public IReadOnlyList<string> Failed { get; private set; } = Array.Empty<string>();

    /// <summary>The report of a test or dry run.</summary>
    public List<ReportLine> Report { get; } = new();

    readonly RunKind kind;
    readonly TestLevel level;
    readonly BackupPlan plan = BackupPlan.Load();
    readonly string[] sources, wslSources;
    readonly Progress prog;
    readonly StreamWriter log;
    DateTime lastWrite;
    public string LogPath { get; }
    public RunKind Kind => kind;
    /// <summary>Started by the 02:00 task (waits on a metered connection).</summary>
    public bool Scheduled { get; init; }
    public bool IsBackup => kind is RunKind.Drive or RunKind.Ssd;
    public event Action<Progress>? Changed;
    public event Action<string>? LogLine;

    public Runner(RunKind kind, TestLevel level = TestLevel.Standard)
    {
        this.kind = kind;
        this.level = level;
        sources = plan.WindowsSources.ToArray();
        wslSources = plan.WslSources.ToArray();
        Directory.CreateDirectory(Paths.Logs);
        var prefix = kind switch
        {
            RunKind.Drive => "nightly", RunKind.Ssd => "ssd", RunKind.TestDrive => "test-drive",
            RunKind.TestSsd => "test-ssd", _ => "dryrun",
        };
        LogPath = Path.Combine(Paths.Logs, $"{prefix}-{DateTime.Now:yyyyMMdd-HHmm}.log");
        log = new StreamWriter(LogPath, append: true) { AutoFlush = true };
        prog = new Progress { Kind = Title(kind), Started = DateTime.Now, Pid = Environment.ProcessId, Log = LogPath };
    }

    public static string Title(RunKind k) => k switch
    {
        RunKind.Drive => "Google Drive",
        RunKind.Ssd => "External SSD",
        RunKind.TestDrive => "Test of the Google Drive backup",
        RunKind.TestSsd => "Test of the SSD backup",
        _ => "Dry run",
    };

    /// <summary>A backup target inside a sentence: "Google Drive", "the external SSD (F:)".</summary>
    public static string Place(string kind) =>
        kind.StartsWith("External SSD") ? "the external SSD" + kind["External SSD".Length..] : kind;

    /// <summary>What the run is called in sentences: "backup", "test", "dry run".</summary>
    public static string Noun(RunKind k) => k switch
    {
        RunKind.Drive or RunKind.Ssd => "backup",
        RunKind.DryRun => "dry run",
        _ => "test",
    };

    public static string Heading(RunKind k, string kind) => k switch
    {
        RunKind.Drive or RunKind.Ssd => "Backing up to " + Place(kind),
        RunKind.TestDrive => "Testing the Google Drive backup",
        RunKind.TestSsd => "Testing the SSD backup",
        _ => "Dry run: what a backup would take",
    };

    public static string ResultFile(RunKind k) => k switch
    {
        RunKind.Drive => Paths.LastRun,
        RunKind.Ssd => Paths.LastSsd,
        RunKind.TestDrive => Paths.LastTest("drive"),
        RunKind.TestSsd => Paths.LastTest("ssd"),
        _ => Paths.LastDryRun,
    };

    public void Log(string m)
    {
        var line = $"{DateTime.Now:HH:mm:ss} {m}";
        log.WriteLine(line);
        LogLine?.Invoke(line);
    }

    RunningTask? activity;

    readonly object publishLock = new();

    void Publish(bool force = false)
    {
        lock (publishLock) PublishLocked(force);
    }

    void PublishLocked(bool force)
    {
        UpdateEta();
        Changed?.Invoke(prog);
        if (!IsBackup)
        {
            // progress.json means "a backup is running" to the dashboard and the image watcher: tests and dry runs
            // report to the tray through their own activity file instead
            activity ??= new RunningTask(Heading(kind, Title(kind)), key: null); // the runner keeps its own step history
            activity.Update(prog.Overall, prog.StepCount > 0 ? $"Step {prog.StepIndex + 1} of {prog.StepCount}: {prog.Step}" : prog.Step,
                            eta: prog.EtaText, force: force, doneAt: prog.Eta);
            return;
        }
        if (!force && (DateTime.Now - lastWrite).TotalMilliseconds < 1000) return;
        lastWrite = DateTime.Now;
        try { File.WriteAllText(Progress.File, JsonSerializer.Serialize(prog)); } catch { }
    }

    /// <summary>Sets the steps of a backup and their expected lengths from earlier completed runs of the same kind.</summary>
    void PlanSteps(IReadOnlyList<string> names)
    {
        prog.StepCount = names.Count;
        prog.StepNames = names.ToList();
        var history = StepHistory();
        estimates = names.Select(n => history.TryGetValue(n, out var v) ? (double?)v : null).ToArray();
        var known = estimates.Where(e => e != null).Select(e => e!.Value).ToList();
        if (known.Count > 0)
        {
            // a step no earlier run had (e.g. a newly added one) counts as nothing in the estimate and is named as such
            prog.Weights = estimates.Select(e => Math.Max(1, e ?? 0)).ToArray();
            prog.Untimed = estimates.Count(e => e == null);
            var untimed = names.Where((n, k) => estimates[k] == null).ToList();
            Log($"Expected: {Fmt.Left(TimeSpan.FromSeconds(known.Sum()))} (from earlier runs" +
                (untimed.Count > 0 ? $"; not counting {string.Join(", ", untimed)}, which no earlier run had)" : ")"));
        }
        else SizeWeights(names);
    }

    bool sizeMode;

    /// <summary>
    /// First run of its kind: weight each step by the size of that source in the latest Google Drive backup
    /// (other steps count as 1 GB), so the overall bar and time left follow the data instead of the step count.
    /// </summary>
    void SizeWeights(IReadOnlyList<string> names)
    {
        try
        {
            var snaps = Task.Run(() => Kopia.Snapshots(Paths.DriveConfig)).GetAwaiter().GetResult();
            long SizeOf(string src) => snaps.Where(x => x.SourcePath.TrimEnd('\\', '/') == src.TrimEnd('\\', '/')).MaxBy(x => x.Start)?.Size ?? 0;
            var w = names.Select(n =>
            {
                long b = n.StartsWith("Backing up WSL") ? wslSources.Sum(SizeOf)
                       : n.StartsWith("Backing up ") ? SizeOf(n["Backing up ".Length..]) : 0;
                return Math.Max(1.0, b / 1e9);
            }).ToArray();
            if (w.Sum() <= names.Count) return; // no sizes known
            prog.Weights = w;
            sizeMode = true;
            Log($"No earlier run to time this one: progress is weighted by data size ({w.Sum():0} GB in all)");
        }
        catch (Exception x) { Log("   could not read source sizes: " + x.Message); }
    }

    /// <summary>Median length in seconds of each step over the last 3 completed runs of this kind (from their logs).</summary>
    Dictionary<string, double> StepHistory()
    {
        var prefix = Path.GetFileName(LogPath).Split('-')[0] + "-";
        var all = new Dictionary<string, List<double>>();
        try
        {
            int used = 0;
            foreach (var f in new DirectoryInfo(Paths.Logs).GetFiles(prefix + "*.log").OrderByDescending(f => f.Name))
            {
                if (f.FullName == LogPath || used >= 3) continue;
                var lines = File.ReadAllLines(f.FullName);
                var marks = lines.Select(l => StepLine.Match(l)).Where(m => m.Success).ToList();
                var end = marks.LastOrDefault(m => m.Groups[3].Success);
                if (end == null || end.Groups[3].Value.Trim() == "cancelled" || marks.Count < 3) continue;
                used++;
                for (int i = 0; i < marks.Count - 1; i++)
                {
                    if (!marks[i].Groups[2].Success) continue;
                    var a = TimeSpan.Parse(marks[i].Groups[1].Value); var b = TimeSpan.Parse(marks[i + 1].Groups[1].Value);
                    var d = (b - a).TotalSeconds;
                    if (d < 0) d += 86400;
                    var name = marks[i].Groups[2].Value.Trim();
                    (all.TryGetValue(name, out var l) ? l : all[name] = new()).Add(d);
                }
            }
        }
        catch { }
        return all.ToDictionary(kv => kv.Key, kv => kv.Value.OrderBy(x => x).ElementAt(kv.Value.Count / 2));
    }

    void UpdateEta()
    {
        int i = prog.StepIndex;
        if (prog.StepCount == 0 || i >= estimates.Length)
        {
            // tests and dry runs: no step plan from earlier runs, so the tool's own figure is all there is
            prog.Eta = prog.StepEta = null;
            prog.Overall = Math.Max(prog.Overall, prog.WeightedOverall((prog.Percent ?? 0) / 100));
            return;
        }
        var elapsed = (DateTime.Now - prog.StepStarted).TotalSeconds;
        double? cur = toolLeft;
        if (cur == null && prog.Percent is >= 1 and < 100 && elapsed > 30) cur = elapsed * (100 - prog.Percent.Value) / prog.Percent.Value;
        if (cur == null && estimates[i] is { } est) cur = Math.Max(est - elapsed, 15);
        var rest = estimates.Skip(i + 1).ToList();
        prog.StepEta = cur is { } c ? DateTime.Now.AddSeconds(c) : null;
        bool timed = estimates.Any(e => e != null);
        prog.Eta = cur is { } c2 && timed ? DateTime.Now.AddSeconds(c2 + rest.Sum(r => r ?? 0)) : null;
        prog.UntimedLeft = rest.Count(r => r == null);

        // The share of the current step that is done. Kopia counts files it already has as done at once, so on an
        // incremental run its own figure races to 100% ("0s left") while hashing, uploading and finishing still take
        // most of the step: the bar sat still at the step's end (seen 2026-12-21, 09:24). So the time this step took in
        // earlier runs leads, and the tool's figure only holds it back when the tool is behind. A step running longer
        // than usual keeps creeping (elapsed against elapsed + 5 s), and a step with neither figure creeps slowly.
        double? toolFrac = toolLeft is { } tl ? elapsed / (elapsed + Math.Max(tl, 5)) : prog.Percent is { } pc ? pc / 100 : null;
        double? histFrac = estimates[i] is { } usual ? elapsed / Math.Max(usual, elapsed + 5) : null;
        double stepFrac = (toolFrac, histFrac) switch
        {
            ({ } a, { } b) => Math.Min(a, b),
            ({ } a, null) => a,
            (null, { } b) => b,
            _ => elapsed / (elapsed + 120),
        };
        prog.Overall = Math.Max(prog.Overall, prog.WeightedOverall(Math.Clamp(stepFrac, 0, 0.995)));
        if (prog.Eta == null && sizeMode && prog.Weights is { } w && i < w.Length)
        {
            double frac = (prog.Percent ?? 0) / 100, restGb = w.Skip(i + 1).Sum();
            if (cur is { } now && w[i] * (1 - frac) >= 1)
                // the tool's own time left for this step gives the current speed; the remaining sources go at that speed
                prog.Eta = DateTime.Now.AddSeconds(now + restGb * now / (w[i] * (1 - frac)));
            else
            {
                // no figure from the tool yet: the share of all data done against the time the run has taken
                double o = prog.Overall, run = (DateTime.Now - prog.Started).TotalSeconds;
                if (o >= 2 && run > 90) prog.Eta = DateTime.Now.AddSeconds(run * (100 - o) / o);
            }
        }
    }

    void Step(int i, string name)
    {
        while (prog.StepNames.Count <= i) prog.StepNames.Add("");
        prog.StepNames[i] = name;
        prog.StepIndex = i; prog.Step = name; prog.Percent = null; prog.Detail = ""; prog.StepStarted = DateTime.Now; toolLeft = null;
        Log($"== {name}");
        Publish(true);
    }

    void Say(string state, string text)
    {
        Report.Add(new ReportLine(state, text));
        var mark = state switch { ReportLine.Pass => "PASS", ReportLine.Fail => "FAIL", ReportLine.Warn => "WARN", _ => "INFO" };
        Log($"   [{mark}] {text}");
    }

    /// <summary>Runs one tool; progress redraws update the bar, everything else goes to the log.</summary>
    async Task<bool> Tool(string exe, IEnumerable<string> args, CancellationToken ct, IDictionary<string, string>? env = null)
        => (await ToolResult(exe, args, ct, env)).Ok;

    /// <param name="echo">false: keep the tool's ordinary output out of the log (e.g. "repository status", whose result
    /// is summed up by a PASS/FAIL line); its last line still shows in a failure message.</param>
    async Task<RunResult> ToolResult(string exe, IEnumerable<string> args, CancellationToken ct, IDictionary<string, string>? env = null,
        bool echo = true)
    {
        string? lastProgress = null;
        bool maintenance = false;
        string? maintTask = null;
        (DateTime at, long read)? listStart = null;
        (DateTime at, long bytes)? rewriteStart = null;
        var r = await Proc.RunAsync(exe, args, line =>
        {
            var text = line.TrimStart('\r').Trim().TrimStart('|', '/', '-', '\\', '*').Trim();
            if (text.Length == 0) return;
            // the app's Kopia build (kopia-patches\) reports long repository listings: a progress redraw, not a log line
            if (ListLine.Match(text) is { Success: true } lm)
            {
                long read = ParseCount(lm.Groups[1].Value), found = ParseCount(lm.Groups[2].Value);
                if (listStart == null || read < listStart.Value.read) listStart = (DateTime.Now, read);
                var secs = (DateTime.Now - listStart.Value.at).TotalSeconds;
                double rate = secs > 5 ? (read - listStart.Value.read) / secs : 0;
                if (maintenance) toolLeft = rate > 0 ? (found - read) / rate : null;
                var listLeft = rate > 0 && found > read ? $" · {Fmt.Left(TimeSpan.FromSeconds((found - read) / rate))} left" : "";
                prog.Detail = lastProgress = (maintenance ? MaintenanceText(maintTask) : "Listing the backup repository") +
                    $" · {read:N0} of {found:N0} folders ({100.0 * read / Math.Max(1, found):0}%) · {lm.Groups[3].Value} files{listLeft}";
                Publish();
                return;
            }
            // the same build counts what the clean-up's repacking step has to read, then reports how far it is
            if (RewriteLine.Match(text) is { Success: true } rm)
            {
                long done = ParseCount(rm.Groups[1].Value), total = ParseCount(rm.Groups[2].Value);
                long doneB = ParseCount(rm.Groups[3].Value), totalB = ParseCount(rm.Groups[4].Value);
                if (rewriteStart == null || doneB < rewriteStart.Value.bytes) rewriteStart = (DateTime.Now, doneB);
                var secs = (DateTime.Now - rewriteStart.Value.at).TotalSeconds;
                double rate = secs > 5 ? (doneB - rewriteStart.Value.bytes) / secs : 0;
                toolLeft = rate > 0 ? (totalB - doneB) / rate : null;
                var rwLeft = toolLeft is { } tl && totalB > doneB ? $" · {Fmt.Left(TimeSpan.FromSeconds(tl))} left" : "";
                prog.Detail = lastProgress = MaintenanceText(maintTask) +
                    $" · {done:N0} of {total:N0} pieces · {Fmt.Size(doneB)} of {Fmt.Size(totalB)} ({100.0 * doneB / Math.Max(1, totalB):0}%){rwLeft}";
                Publish();
                return;
            }
            if (MaintTaskLine.Match(text) is { Success: true } tm)
            {
                maintenance = true;
                maintTask = tm.Groups[1].Value;
                listStart = null;
                rewriteStart = null;
                // the snapshot's last "0s left" is not the clean-up's: drop it, so the ETA falls back on how long this
                // step usually takes (seen 2026-12-21: "done around 09:25" while the clean-up ran until 10:1x)
                toolLeft = null;
            }
            var m = Pct.Match(text);
            if (m.Success)
            {
                prog.Percent = Math.Min(100, double.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value,
                    System.Globalization.CultureInfo.InvariantCulture));
            }
            var left = ToolLeft.Match(text);
            if (left.Success) toolLeft = Fmt.ParseDuration(left.Groups[1].Success ? left.Groups[1].Value : left.Groups[2].Success ? left.Groups[2].Value : left.Groups[3].Value)?.TotalSeconds;
            if (line.StartsWith('\r') || text.Contains(" hashing, ") || text.StartsWith("Transferred:") || (m.Success && text.Contains("ETA "))
                || VerifyLine.IsMatch(text) || text.StartsWith("Analyzing ")) // "Analyzing <folder>..." per folder from snapshot estimate
            {
                // a progress redraw: shown above the log, not added to it (the last one is logged when the tool ends)
                // only progress lines: paths elsewhere may contain numbers (and "Analyzing" lines are a path)
                prog.Detail = lastProgress = text.StartsWith("Analyzing ") ? text : Tidy(text);
                Publish();
            }
            else if (echo)
            {
                if (lastProgress != null) { Log("   " + lastProgress); lastProgress = null; } // keep the log in order
                Log("   " + text);
                // Kopia runs its daily repository clean-up after the day's first snapshot, for 10 minutes or more with no
                // progress figures (seen 2026-12-21: snapshot done 09:16, clean-up still going at 09:26); say so instead
                // of leaving the snapshot's "100% · 0s left" line up
                if (text.StartsWith("Running full maintenance") || text.StartsWith("Running quick maintenance")) maintenance = true;
                if (maintenance)
                {
                    prog.Detail = MaintenanceText(maintTask) + (maintTask == null ? ": " + text.TrimEnd('.') : "");
                    Publish();
                }
            }
        }, env, ct);
        if (lastProgress != null) Log("   " + lastProgress);
        if (!ct.IsCancellationRequested && !r.Ok) Log($"   exit code {r.Code}");
        return r;
    }

    /// <summary>From the app's Kopia build: "Listing repository folders: 1,234 of 4,103 read, 56,789 files found".</summary>
    static readonly Regex ListLine = new(@"^Listing repository folders: ([\d,]+) of ([\d,]+) read, ([\d,]+) files found", RegexOptions.Compiled);
    /// <summary>From the app's Kopia build: "Maintenance task full-delete-blobs started".</summary>
    static readonly Regex MaintTaskLine = new(@"^Maintenance task (\S+) started", RegexOptions.Compiled);
    /// <summary>From the app's Kopia build: "Rewriting contents: 1,234 of 5,678 done (12,345 of 98,765 bytes)".</summary>
    static readonly Regex RewriteLine = new(@"^Rewriting contents: ([\d,]+) of ([\d,]+) done \(([\d,]+) of ([\d,]+) bytes\)", RegexOptions.Compiled);

    static long ParseCount(string s) => long.Parse(s.Replace(",", ""), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>What Kopia's daily clean-up is doing, in plain words (task names from repo/maintenance).</summary>
    static string MaintenanceText(string? task)
    {
        const string head = "Kopia's daily clean-up of the backup repository";
        if (task == null) return head + " (no progress figures)";
        var what = task switch
        {
            "snapshot-gc" => "finding data that no backup uses any more",
            "full-delete-blobs" or "quick-delete-blobs" => "looking for leftover files to delete",
            "full-rewrite-contents" or "quick-rewrite-contents" => "repacking partly used files",
            "full-drop-deleted-content" => "dropping deleted data from the index",
            "extend-blob-retention-time" => "extending file locks",
            "cleanup-logs" => "removing old Kopia logs",
            _ => "tidying the index",
        };
        return $"{head}: {what}";
    }

    /// <summary>Kopia's "snapshot verify" progress, printed as a new line every second.</summary>
    static readonly Regex VerifyLine = new(@"^(Processed|Finished processing) \d[\d,]* objects", RegexOptions.Compiled);
    static readonly Regex WholeSize = new(@"(?<![\d.])(\d+) (KB|MB|GB|TB)\b", RegexOptions.Compiled);
    static readonly Regex BigCount = new(@"(?<![\d.,:])\d{4,}(?![\d.,:])", RegexOptions.Compiled);

    /// <summary>
    /// Evens out Kopia's numbers so a redrawn line does not change shape: "168 GB" → "168.0 GB" (Kopia drops ".0"),
    /// "1295547 objects" → "1,295,547 objects".
    /// </summary>
    static string Tidy(string s)
    {
        s = WholeSize.Replace(s, "$1.0 $2");
        return BigCount.Replace(s, x => long.Parse(x.Value).ToString("N0", System.Globalization.CultureInfo.InvariantCulture));
    }

    public async Task<bool> RunAsync(CancellationToken ct)
    {
        var failed = new List<string>();
        // progress moves with time even while a tool prints nothing (Kopia finishing a snapshot, winget, uploads)
        var tick = new Timer(_ => { if (prog.StepCount > 0) Publish(); }, null, 1000, 1000);
        try
        {
            switch (kind)
            {
                case RunKind.Drive: await Drive(failed, ct); break;
                case RunKind.Ssd: await SsdRun(failed, ct); break;
                case RunKind.TestDrive: case RunKind.TestSsd: await Test(failed, ct); break;
                default: await DryRun(failed, ct); break;
            }
        }
        catch (Exception e)
        {
            failed.Add(e.Message);
            Log("ERROR " + e.Message);
            if (!IsBackup) Report.Add(new ReportLine(ReportLine.Fail, e.Message));
        }

        tick.Dispose();
        lock (publishLock) { } // let a tick that is mid-publish finish before progress.json is removed below
        Failed = failed.ToArray();
        string result = ct.IsCancellationRequested ? "cancelled" : failed.Count == 0 ? "ok" : "failed: " + string.Join(", ", failed);
        Log($"Done: {result}");
        var status = JsonSerializer.Serialize(new
        {
            result, finished = DateTime.Now.ToString("s"), log = LogPath,
            level = IsBackup || kind == RunKind.DryRun ? null : level.ToString(),
            report = IsBackup ? null : Report.Select(r => new { state = r.State, text = r.Text }),
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
        File.WriteAllText(ResultFile(kind), status);
        if (IsBackup) try { File.Delete(Progress.File); } catch { }
        activity?.Dispose();
        foreach (var f in new DirectoryInfo(Paths.Logs).GetFiles("*.log").Where(f => f.LastWriteTime < DateTime.Now.AddDays(-90)))
            try { f.Delete(); } catch { }
        log.Dispose();
        return result == "ok";
    }

    // ================= backups =================

    async Task Drive(List<string> failed, CancellationToken ct)
    {
        PlanSteps(new[] { "Saving the list of installed apps" }.Concat(sources.Select(x => $"Backing up {x}"))
            .Append($"Backing up WSL ({string.Join(", ", wslSources)})").Append("Checking what changed").Append("Uploading system images").ToList());
        if (Account.ElevatedProblem(Paths.DriveConfig) is { } why) throw new Exception(why);
        if (!await Kopia.IsConnected(Paths.DriveConfig))
            throw new Exception("Google Drive is not set up yet (open Backup > Settings > Google Drive)");

        var st = AppSettings.Load();
        if (Scheduled && st.PauseOnMetered && Net.IsMetered())
        {
            Log("Windows says this connection is metered (hotspot?): waiting up to 4 hours for another one");
            var until = DateTime.Now.AddHours(4);
            while (Net.IsMetered() && DateTime.Now < until && !ct.IsCancellationRequested)
                await Task.Delay(TimeSpan.FromMinutes(5), ct).ContinueWith(_ => { });
            if (ct.IsCancellationRequested) return;
            if (Net.IsMetered()) throw new Exception("skipped: the connection stayed metered");
            Log("   the connection is no longer metered; starting");
        }
        var limit = st.LimitNow();
        var th = await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", Paths.DriveConfig, "repository", "throttle", "set", Throttle.KopiaArg(limit) }, null, null, ct);
        Log($"Upload limit for this run: {(limit <= 0 ? "none" : $"{limit} MB/s")}{(th.Ok ? "" : " (could not set it: " + th.All.Trim().Split('\n').Last() + ")")}");

        Step(0, "Saving the list of installed apps");
        await Tool("winget", new[] { "export", "-o", Paths.Script("winget-apps.json"), "--accept-source-agreements" }, ct);
        var scoop = await Proc.RunAsync(Paths.Pwsh, new[] { "-NoProfile", "-Command", "scoop export" }, null, null, ct);
        if (scoop.Ok) await File.WriteAllTextAsync(Paths.Script("scoop-apps.json"), scoop.StdOut, ct);

        for (int i = 0; i < sources.Length && !ct.IsCancellationRequested; i++)
        {
            Step(i + 1, $"Backing up {sources[i]}");
            if (!await Tool(Paths.Kopia, new[] { "--config-file", Paths.DriveConfig, "snapshot", "create", "--progress", sources[i],
                    "--description", "nightly" }, ct))
                failed.Add(sources[i]);
        }
        if (ct.IsCancellationRequested) return;

        if (wslSources.Length > 0)
        {
            Step(sources.Length + 1, $"Backing up WSL ({string.Join(", ", wslSources)})");
            if (!await Tool("wsl.exe", new[] { "-d", "Ubuntu", "-u", "root", "-e", Paths.WslKopia, "snapshot", "create", "--progress" }
                    .Concat(wslSources).Concat(new[] { "--description", "nightly" }), ct))
                failed.Add("WSL");
            if (ct.IsCancellationRequested) return;
        }

        Step(sources.Length + 2, "Checking what changed");
        try { await CheckChanges(ct); }
        catch (Exception x) when (x is not OperationCanceledException) { Log("   could not compare with the previous backup: " + x.Message); }
        if (ct.IsCancellationRequested) return;

        Step(sources.Length + 3, "Uploading system images");
        var imgDir = Images.Dir();
        if (Images.UploadRunningElsewhere() is int pid)
            Log($"   skipped: another upload of the system images is running (pid {pid})");
        else if (imgDir != null)
        {
            Log($"   from {imgDir} (only what Veeam changed is uploaded)");
            var pol = await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", Paths.DriveConfig, "policy", "set", imgDir }
                .Concat(Images.PolicyArgs).ToArray(), null, null, ct);
            if (!pol.Ok) Log("   could not set its policy: " + pol.All.Trim().Split('\n').Last());
            if (!await Tool(Paths.Kopia, new[] { "--config-file", Paths.DriveConfig, "snapshot", "create", "--progress", imgDir,
                    "--description", "system image" }, ct))
                failed.Add(ImagesPart);
        }
        else Log("   skipped: the SSD with VeeamImages is not connected");
    }

    async Task SsdRun(List<string> failed, CancellationToken ct)
    {
        PlanSteps(new[] { "Applying exclusions and retention" }.Concat(sources.Select(x => $"Backing up {x}"))
            .Append($"Backing up WSL ({string.Join(", ", wslSources)})").Append($"Removing backups beyond the last {plan.Retention.Ssd.KeepLatest}")
            .Append("Writing the restore kit").ToList());
        var d = Ssd.FindMarked() ?? throw new Exception("The backup SSD is not connected");
        SsdDevice.Remember(d.Name[0]);
        if (!await Ssd.IsConnectedTo(d))
            throw new Exception($"The SSD ({d.Name}) is not connected to its repository yet (open Backup > External SSD)");
        string cfg = Paths.SsdConfig;
        prog.Kind = $"External SSD ({d.Name.TrimEnd('\\')})";
        Log($"SSD {d.Name}: {Fmt.Size(d.AvailableFreeSpace)} free of {Fmt.Size(d.TotalSize)}");

        Step(0, "Applying exclusions and retention");
        await Kopia.ApplyPolicies(cfg, s => Log("   " + s)); // policies.ps1 uses the SSD retention for ssd.config
        await WslMount(d, ct);
        await Tool("wsl.exe", new[] { "-d", "Ubuntu", "-u", "root", "-e", "env", "KOPIA_CONFIG_PATH=/root/.config/kopia/ssd.config",
            "bash", "/mnt/e/Backup/policies-wsl.sh" }, ct);

        for (int i = 0; i < sources.Length && !ct.IsCancellationRequested; i++)
        {
            Step(i + 1, $"Backing up {sources[i]}");
            if (!await Tool(Paths.Kopia, new[] { "--config-file", cfg, "snapshot", "create", "--progress", sources[i], "--description", "ssd full" }, ct))
                failed.Add(sources[i]);
        }
        if (ct.IsCancellationRequested) return;

        if (wslSources.Length > 0)
        {
            Step(sources.Length + 1, $"Backing up WSL ({string.Join(", ", wslSources)})");
            await WslMount(d, ct);
            if (!await Tool("wsl.exe", new[] { "-d", "Ubuntu", "-u", "root", "-e", Paths.WslKopia, "--config-file",
                    "/root/.config/kopia/ssd.config", "snapshot", "create", "--progress" }.Concat(wslSources).Concat(new[] { "--description", "ssd full" }), ct))
                failed.Add("WSL");
            if (ct.IsCancellationRequested) return;
        }

        Step(sources.Length + 2, $"Removing backups beyond the last {plan.Retention.Ssd.KeepLatest}");
        if (failed.Count == 0)
        {
            await Tool(Paths.Kopia, new[] { "--config-file", cfg, "snapshot", "expire", "--all", "--delete" }, ct);
            await Tool(Paths.Kopia, new[] { "--config-file", cfg, "maintenance", "run", "--full", "--safety=none" }, ct);
        }
        else Log("   kept the previous backup because this one had errors");

        Step(sources.Length + 3, "Writing the restore kit");
        var kit = Path.Combine(d.RootDirectory.FullName, "restore-kit");
        Directory.CreateDirectory(kit);
        foreach (var f in new[] { Paths.Kopia, Paths.Rclone, BackupPlan.File }
                     .Concat(Directory.GetFiles(Paths.Root, "*.ps1"))
                     .Concat(Directory.GetFiles(Paths.Root, "*.sh"))
                     .Concat(Directory.GetFiles(Paths.Root, "*.md")))
            File.Copy(f, Path.Combine(kit, Path.GetFileName(f)), true);
        var appDir = Path.GetDirectoryName(Paths.SelfExe)!;
        var kitApp = Path.Combine(kit, "app");
        Directory.CreateDirectory(kitApp);
        foreach (var f in Directory.GetFiles(appDir)) File.Copy(f, Path.Combine(kitApp, Path.GetFileName(f)), true);
        try { File.Copy(await EmergencySheet.Write(), Path.Combine(kit, "emergency-sheet.html"), true); Log("   emergency sheet updated"); }
        catch (Exception x) { Log("   could not write the emergency sheet: " + x.Message); }
        d = new DriveInfo(d.Name);
        Log($"SSD free after the run: {Fmt.Size(d.AvailableFreeSpace)}");
    }

    /// <summary>
    /// Compares each source's new backup with the previous one: counts, biggest new files, and a check for
    /// unusual changes (mass deletes or rewrites, sudden growth). When one looks unusual the previous backup is
    /// pinned, so the retention clean-up can never remove the last version from before the change.
    /// </summary>
    async Task CheckChanges(CancellationToken ct)
    {
        var cfg = Paths.DriveConfig;
        var snaps = await Kopia.Snapshots(cfg);
        var night = new NightSummary { Finished = DateTime.Now };
        var plan = BackupPlan.Load();
        foreach (var src in sources)
        {
            var list = snaps.Where(x => x.SourcePath.TrimEnd('\\') == src.TrimEnd('\\')).OrderByDescending(x => x.Start).ToList();
            if (list.Count == 0 || (DateTime.Now - list[0].Start).TotalHours > 20) continue; // not backed up in this run
            var cur = list[0];
            var ns = new NightSource { Source = src, Seconds = (cur.End - cur.Start).TotalSeconds, FilesRead = cur.Changed, Size = cur.Size, Files = cur.Files };
            if (list.Count > 1)
            {
                var prev = list[1];
                var routine = NightSummary.Routine(plan, src);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromMinutes(15));
                var (items, stats) = await KopiaX.Diff(cfg, prev.RootObj, cur.RootObj, 20000, limit.Token,
                    path => { if (routine(path)) ns.RemovedRoutine++; });
                if (stats != null) { ns.Added = stats.Added; ns.Removed = stats.Removed; ns.Modified = stats.Modified; }
                else Log($"   {src}: the comparison did not finish");
                ns.Biggest = items.Where(i => i.Kind != "removed" && i.Size is > 0).OrderByDescending(i => i.Size).Take(8).ToList();
                Log($"   {src}: {ns.Added:N0} added, {ns.Modified:N0} changed, {ns.Removed:N0} deleted{(ns.RemovedRoutine > 0 ? $" ({ns.RemovedRoutine:N0} of them routine clean-up)" : "")} since {prev.When}");
                if (stats != null && NightSummary.Judge(ns, prev.Size) is { } why)
                {
                    night.Suspicious.Add(why);
                    var pin = "before-unusual-" + DateTime.Now.ToString("yyyy-MM-dd");
                    var r = await KopiaX.Pin(cfg, prev.Id, pin);
                    if (r.Ok) night.Pinned.Add($"{src} {prev.When}");
                    Log($"   UNUSUAL: {why}. Kept the previous backup ({prev.When}) forever as '{pin}'{(r.Ok ? "" : " — pinning FAILED")}");
                }
            }
            night.Sources.Add(ns);
        }
        night.Save();
    }

    /// <summary>WSL mounts drives at distro start; an SSD plugged in later has to be mounted by hand.</summary>
    public static Task<RunResult> WslMount(DriveInfo d, CancellationToken ct = default)
    {
        char l = char.ToLower(d.Name[0]);
        return Proc.RunAsync("wsl.exe", new[] { "-d", "Ubuntu", "-u", "root", "-e", "sh", "-c",
            $"mkdir -p /mnt/{l} && (mountpoint -q /mnt/{l} || mount -t drvfs {char.ToUpper(l)}: /mnt/{l})" }, null, null, ct);
    }

    // ================= test =================

    async Task Test(List<string> failed, CancellationToken ct)
    {
        bool ssd = kind == RunKind.TestSsd;
        string cfg = ssd ? Paths.SsdConfig : Paths.DriveConfig;
        string wslCfg = ssd ? "/root/.config/kopia/ssd.config" : "/root/.config/kopia/repository.config";
        prog.StepCount = 6;
        Log($"Test level: {level}");

        // 1. open
        Step(0, "Opening the backup");
        DriveInfo? disk = null;
        if (ssd)
        {
            disk = Ssd.FindMarked() ?? throw new Exception("The backup SSD is not connected");
            if (Account.ElevatedProblem(Paths.SsdConfig) is { } why) throw new Exception(why);
            if (!await Ssd.IsConnectedTo(disk)) throw new Exception($"The SSD ({disk.Name}) is not unlocked yet (External SSD page)");
        }
        else if (Account.ElevatedProblem(cfg) is { } why) throw new Exception(why);
        else if (!await Kopia.IsConnected(cfg)) throw new Exception("Google Drive is not set up yet");
        var st = await ToolResult(Paths.Kopia, new[] { "--config-file", cfg, "repository", "status" }, ct, echo: false);
        if (!st.Ok) throw new Exception("The backup could not be opened: " + LastLine(st));
        Say(ReportLine.Pass, "The encrypted backup opens: the saved password and the connection work");

        // 2. WSL
        Step(1, "Checking that WSL can open it too");
        if (wslSources.Length > 0)
        {
            if (disk != null) await WslMount(disk, ct);
            var w = await ToolResult("wsl.exe", new[] { "-d", "Ubuntu", "-u", "root", "-e", Paths.WslKopia, "--config-file", wslCfg,
                "repository", "status" }, ct, echo: false);
            if (w.Ok) Say(ReportLine.Pass, "WSL opens the same backup");
            else { Say(ReportLine.Fail, "WSL cannot open the backup: " + LastLine(w)); failed.Add("WSL access"); }
        }
        else Say(ReportLine.Info, "No WSL sources in the plan");
        if (ct.IsCancellationRequested) return;

        // 3. latest snapshots
        Step(2, "Checking the latest backup of every source");
        var snaps = await Kopia.Snapshots(cfg);
        var latest = new List<Snap>();
        foreach (var src in sources.Concat(wslSources))
        {
            var s = snaps.Where(x => string.Equals(x.SourcePath.TrimEnd('\\', '/'), src.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(x => x.Start).FirstOrDefault();
            if (s == null) { Say(ReportLine.Fail, $"{src}: never backed up here"); failed.Add(src); continue; }
            latest.Add(s);
            double hours = (DateTime.Now - s.Start).TotalHours;
            var text = $"{src}: {Fmt.When(s.Start)}, {Fmt.Size(s.Size)} in {s.Files:N0} files" + (s.Errors > 0 ? $", {s.Errors} unreadable file(s) skipped" : "");
            Say(!ssd && hours > 48 ? ReportLine.Warn : s.Errors > 0 ? ReportLine.Warn : ReportLine.Pass,
                text + (!ssd && hours > 48 ? $" (older than 2 days)" : ""));
        }
        Say(ReportLine.Info, $"{snaps.Count} backups stored in total");
        if (ct.IsCancellationRequested) return;

        // 4. write and read back
        Step(3, "Backing up a test folder and restoring it");
        await Canary(cfg, failed, ct);
        if (ct.IsCancellationRequested) return;

        // 5. verify
        double pct = (level, ssd) switch
        {
            (TestLevel.Quick, _) => 0,
            (TestLevel.Standard, false) => 0.5, (TestLevel.Standard, true) => 3,
            (TestLevel.Thorough, false) => 5, _ => 25,
        };
        Step(4, pct == 0 ? "Checking that every stored piece exists" : $"Checking stored data (reading {pct}% of the files back)");
        if (latest.Count > 0)
        {
            var v = await ToolResult(Paths.Kopia, new[] { "--config-file", cfg, "snapshot", "verify",
                $"--verify-files-percent={pct.ToString(System.Globalization.CultureInfo.InvariantCulture)}", $"--file-parallelism={KopiaLs.Parallel(cfg)}", "--parallel=8" } // file reads: see KopiaLs.Parallel
                .Concat(latest.Select(s => s.Id)), ct);
            if (v.Ok) Say(ReportLine.Pass, pct == 0 ? "Every piece of the latest backups is present" : $"Stored data checks out ({pct}% of the files read back and decrypted)");
            else { Say(ReportLine.Fail, "Problems in the stored data: " + LastLine(v)); failed.Add("stored data"); }
        }
        if (ct.IsCancellationRequested) return;

        // 6. samples
        int samples = level switch { TestLevel.Quick => 4, TestLevel.Standard => 12, _ => 40 };
        Step(5, $"Restoring {samples} random files and comparing them with the originals");
        await Samples(cfg, latest, samples, failed, ct);
    }

    async Task Canary(string cfg, List<string> failed, CancellationToken ct)
    {
        var dir = Path.Combine(Paths.Root, "test-canary-" + Guid.NewGuid().ToString("N")[..8]);
        var back = Path.Combine(Path.GetTempPath(), "BackupTest", Path.GetFileName(dir));
        string? id = null;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "folder"));
            var files = new Dictionary<string, string>();
            void Make(string rel, byte[] data) { File.WriteAllBytes(Path.Combine(dir, rel), data); files[rel] = Hash(Path.Combine(dir, rel)); }
            Make("random.bin", RandomNumberGenerator.GetBytes(2 * 1024 * 1024));
            Make("text.txt", System.Text.Encoding.UTF8.GetBytes($"Backup test {DateTime.Now:s} ✓ çãé 日本\n"));
            Make(Path.Combine("folder", "nested.bin"), RandomNumberGenerator.GetBytes(64 * 1024));

            var c = await ToolResult(Paths.Kopia, new[] { "--config-file", cfg, "snapshot", "create", dir, "--description", "backup test (deleted right after)", "--json" }, ct, echo: false);
            var m = Regex.Match(c.StdOut, "\"id\"\\s*:\\s*\"([0-9a-f]+)\"");
            if (!c.Ok || !m.Success) { Say(ReportLine.Fail, "Could not write a test backup: " + LastLine(c)); failed.Add("writing"); return; }
            id = m.Groups[1].Value;
            Say(ReportLine.Pass, "Wrote a test backup (3 files, 2.1 MB)");

            Directory.CreateDirectory(Path.GetDirectoryName(back)!);
            var r = await ToolResult(Paths.Kopia, new[] { "--config-file", cfg, "snapshot", "restore", id, back, KopiaLs.ParallelArg(cfg) }, ct);
            if (!r.Ok) { Say(ReportLine.Fail, "Could not restore the test backup: " + LastLine(r)); failed.Add("restoring"); return; }
            int ok = files.Count(kv => File.Exists(Path.Combine(back, kv.Key)) && Hash(Path.Combine(back, kv.Key)) == kv.Value);
            if (ok == files.Count) Say(ReportLine.Pass, "Restored it, and every file is byte-for-byte identical");
            else { Say(ReportLine.Fail, $"Restored it, but only {ok} of {files.Count} files match"); failed.Add("restoring"); }
        }
        finally
        {
            if (id != null) await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", cfg, "snapshot", "delete", id, "--delete" });
            try { Directory.Delete(dir, true); } catch { }
            try { Directory.Delete(back, true); } catch { }
        }
    }

    async Task Samples(string cfg, List<Snap> latest, int count, List<string> failed, CancellationToken ct)
    {
        var rnd = new Random();
        var pool = latest.Where(s => !string.IsNullOrEmpty(s.RootObj)).ToList();
        if (pool.Count == 0) { Say(ReportLine.Warn, "No backups to sample"); return; }
        int identical = 0, changed = 0, gone = 0, bad = 0;
        var tmp = Path.Combine(Path.GetTempPath(), "BackupTest", "samples-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            for (int n = 0; n < count && !ct.IsCancellationRequested; n++)
            {
                var snap = pool[n % pool.Count];
                prog.Percent = 100.0 * n / count; Publish();
                var pick = await RandomFile(cfg, snap, rnd, ct);
                if (pick == null) { Log($"   no file found in {snap.SourcePath}"); continue; }
                var (rel, size) = pick.Value;
                var target = Path.Combine(tmp, $"{n}-{Path.GetFileName(rel)}");
                var r = await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", cfg, "snapshot", "restore", snap.RootObj + "/" + rel, target, KopiaLs.ParallelArg(cfg) }, null, null, ct);
                string shown = $"{snap.SourcePath.TrimEnd('\\', '/')}{(snap.IsLinux ? "/" : "\\")}{(snap.IsLinux ? rel : rel.Replace('/', '\\'))}";
                if (!r.Ok || !File.Exists(target)) { bad++; Say(ReportLine.Fail, $"Could not restore {shown}: {LastLine(r)}"); continue; }
                if (new FileInfo(target).Length != size) { bad++; Say(ReportLine.Fail, $"{shown}: restored size differs from the backup's record"); continue; }

                var live = snap.IsLinux ? @"\\wsl.localhost\Ubuntu" + (snap.SourcePath.TrimEnd('/') + "/" + rel).Replace('/', '\\')
                                        : Path.Combine(snap.SourcePath, rel.Replace('/', '\\'));
                string verdict;
                if (!File.Exists(live)) { gone++; verdict = "restored; the original has since been deleted or moved"; }
                else if (await LiveHash(snap, rel, live, ct) == Hash(target)) { identical++; verdict = "identical to the original"; }
                else if (File.GetLastWriteTime(live) >= snap.Start.AddMinutes(-1)) { changed++; verdict = "restored; the original has changed since the backup"; }
                else { bad++; Say(ReportLine.Fail, $"{shown}: differs from the original although the original has not changed"); continue; }
                Log($"   {shown} ({Fmt.Size(size)}): {verdict}");
                try { File.Delete(target); } catch { }
            }
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }

        int total = identical + changed + gone + bad;
        if (total == 0) { Say(ReportLine.Warn, "Could not pick any files to restore"); return; }
        var summary = $"{total} random files restored: {identical} identical to the original" +
                      (changed > 0 ? $", {changed} changed since the backup" : "") + (gone > 0 ? $", {gone} since deleted" : "") +
                      (bad > 0 ? $", {bad} FAILED" : "");
        if (bad > 0) { Say(ReportLine.Fail, summary); failed.Add("sample restores"); }
        else Say(ReportLine.Pass, summary);
    }

    /// <summary>
    /// SHA-256 of the live original. WSL files only root can read (e.g. /etc/landscape/client.conf) are denied through
    /// \\wsl.localhost to the Windows user, so those are hashed inside WSL as root, as the backup read them.
    /// </summary>
    static async Task<string> LiveHash(Snap snap, string rel, string live, CancellationToken ct)
    {
        try { return Hash(live); }
        catch (UnauthorizedAccessException) when (snap.IsLinux)
        {
            var r = await Proc.RunAsync("wsl.exe", new[] { "-d", "Ubuntu", "-u", "root", "-e", "sha256sum", "--",
                snap.SourcePath.TrimEnd('/') + "/" + rel }, null, null, ct);
            var m = Regex.Match(r.StdOut, "^([0-9a-f]{64})");
            if (!r.Ok || !m.Success) throw;
            return m.Groups[1].Value.ToUpperInvariant();
        }
    }

    /// <summary>Walks down from the snapshot root picking random entries until it finds a file (at most 256 MB).</summary>
    async Task<(string rel, long size)?> RandomFile(string cfg, Snap snap, Random rnd, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            var path = new List<string>();
            for (int depth = 0; depth < 14 && !ct.IsCancellationRequested; depth++)
            {
                var obj = string.Join("/", new[] { snap.RootObj }.Concat(path));
                var r = await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", cfg, "ls", "-l", obj }, null, null, ct);
                var entries = r.StdOut.Split('\n').Select(l => LsLine.Match(l.TrimEnd('\r'))).Where(m => m.Success)
                    .Select(m => (name: m.Groups[5].Value.TrimEnd('/'), dir: m.Groups[1].Value.StartsWith('d') || m.Groups[5].Value.EndsWith('/'),
                                  file: m.Groups[1].Value.StartsWith('-'), size: long.Parse(m.Groups[2].Value))).ToList();
                if (entries.Count == 0) break;
                // ordinary files only: Kopia lists a symbolic link as "L…" with the length of its target as its size
                var files = entries.Where(e => e.file && e.size > 0 && e.size < 256L * 1024 * 1024).ToList();
                var dirs = entries.Where(e => e.dir).ToList();
                // stop here with a file now and then, deeper with a folder otherwise
                if (files.Count > 0 && (dirs.Count == 0 || rnd.NextDouble() < 0.35))
                {
                    var f = files[rnd.Next(files.Count)];
                    return (string.Join("/", path.Append(f.name)), f.size);
                }
                if (dirs.Count == 0) break;
                path.Add(dirs[rnd.Next(dirs.Count)].name);
            }
        }
        return null;
    }

    // ================= dry run =================

    async Task DryRun(List<string> failed, CancellationToken ct)
    {
        string cfg = await Kopia.IsConnected(Paths.DriveConfig) ? Paths.DriveConfig
            : File.Exists(Paths.SsdConfig) && await Kopia.IsConnected(Paths.SsdConfig) ? Paths.SsdConfig
            : throw new Exception("No backup is set up yet: the dry run uses its rules");
        prog.StepCount = sources.Length + (wslSources.Length > 0 ? 1 : 0);
        Say(ReportLine.Info, "Nothing is written: this only reads your files and applies the rules");
        long total = 0, files = 0;
        for (int i = 0; i < sources.Length && !ct.IsCancellationRequested; i++)
        {
            Step(i, $"Reading {sources[i]}");
            if (!Directory.Exists(sources[i])) { Say(ReportLine.Fail, $"{sources[i]} does not exist"); failed.Add(sources[i]); continue; }
            var r = await ToolResult(Paths.Kopia, new[] { "--config-file", cfg, "snapshot", "estimate", sources[i], "--max-examples-per-bucket=0" }, ct);
            if (!Estimate(sources[i], r, ref total, ref files)) failed.Add(sources[i]);
        }
        if (wslSources.Length > 0 && !ct.IsCancellationRequested)
        {
            Step(sources.Length, "Reading WSL");
            foreach (var src in wslSources)
            {
                var r = await ToolResult("wsl.exe", new[] { "-d", "Ubuntu", "-u", "root", "-e", Paths.WslKopia, "snapshot", "estimate", src,
                    "--max-examples-per-bucket=0" }, ct);
                if (!Estimate(src, r, ref total, ref files)) failed.Add(src);
            }
        }
        Say(ReportLine.Info, $"In total a full backup would hold {files:N0} files, {Fmt.Size(total)} before compression and deduplication");
    }

    static readonly Regex Inc = new(@"Snapshot includes (\d+) file\(s\), total size (.+)");
    static readonly Regex Exc = new(@"Snapshot excludes (\d+) file\(s\), total size (.+)");
    static readonly Regex ExcDirs = new(@"Snapshot excludes (\d+) director");
    static readonly Regex Errs = new(@"(\d+) error", RegexOptions.IgnoreCase);

    bool Estimate(string src, RunResult r, ref long total, ref long files)
    {
        var inc = Inc.Match(r.All);
        if (!r.Ok || !inc.Success) { Say(ReportLine.Fail, $"{src}: could not be read ({LastLine(r)})"); return false; }
        long n = long.Parse(inc.Groups[1].Value);
        files += n;
        total += ParseSize(inc.Groups[2].Value);
        var exc = Exc.Match(r.All); var dirs = ExcDirs.Match(r.All);
        var text = $"{src}: would back up {n:N0} files, {inc.Groups[2].Value.Trim()}";
        if (exc.Success) text += $"; leaves out {long.Parse(exc.Groups[1].Value):N0} files ({exc.Groups[2].Value.Trim()})";
        if (dirs.Success) text += $" and {long.Parse(dirs.Groups[1].Value):N0} folders";
        var err = Errs.Match(r.All);
        Say(err.Success && err.Groups[1].Value != "0" ? ReportLine.Warn : ReportLine.Pass, text + (err.Success && err.Groups[1].Value != "0" ? $"; {err.Value}" : ""));
        return true;
    }

    static long ParseSize(string s)
    {
        var m = Regex.Match(s, @"([\d.]+)\s*(B|KB|MB|GB|TB)");
        if (!m.Success) return 0;
        double v = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        return (long)(v * m.Groups[2].Value switch { "KB" => 1e3, "MB" => 1e6, "GB" => 1e9, "TB" => 1e12, _ => 1 });
    }

    static string Hash(string file)
    {
        using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(s));
    }

    static string LastLine(RunResult r) =>
        r.All.Trim().Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0 && !l.Contains("not actively tested")) ?? $"exit {r.Code}";
}
