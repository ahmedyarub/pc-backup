using System.IO;
using System.Text.Json;

namespace BackupApp;

/// <summary>
/// Long-running work other than a backup (tests, dry runs, the project drill, the backup clean-up, restores) announces
/// itself here, so the main window can show it in the tray icon, its tooltip and the banner. Backups keep using
/// progress.json, which also means "a backup is running" to the image-upload script, so that file stays theirs.
/// One small file per task in E:\Backup\activity, written by whichever process does the work and removed when it ends;
/// a file whose process is gone is stale and is deleted by the reader.
///
/// Time left, best source first: the task's own figure (e.g. Kopia's "remaining"), then the speed of its percentage
/// over the last minute, then how long the same task took before (activity-history.json; also gives a percentage to
/// tasks that cannot measure themselves).
/// </summary>
public sealed class RunningTask : IDisposable
{
    /// <param name="Percent">null when nothing is known (the tray shows a spinning ring).</param>
    /// <param name="Eta">"about 3 min left · done around 09:33", or "".</param>
    /// <param name="DoneAt">the expected end, when known.</param>
    public sealed record State(string Title, double? Percent, string Detail, string Eta, int Pid, DateTime Started, DateTime? DoneAt = null);

    static string Dir => Path.Combine(Paths.Root, "activity");
    static string HistoryFile => Path.Combine(Paths.Root, "activity-history.json");
    static int seq;

    readonly string file, key;
    readonly double? usual; // median seconds of the last runs of this task, if any
    readonly Queue<(DateTime t, double p)> samples = new();
    readonly object gate = new(); // Kopia's stdout and stderr are read on two threads
    State state;
    DateTime lastWrite;
    bool succeeded;

    /// <param name="key">what counts as "the same task" for the history (default: the title); null = keep no history,
    /// e.g. for restores, whose length depends on what is restored</param>
    public RunningTask(string title, string? key = "")
    {
        file = Path.Combine(Dir, $"{Environment.ProcessId}-{Interlocked.Increment(ref seq)}.json");
        this.key = key == "" ? title : key ?? "";
        usual = this.key.Length > 0 ? Usual(this.key) : null;
        state = new State(title, null, "", "", Environment.ProcessId, DateTime.Now);
        Update(null, "", force: true);
    }

    /// <summary>Updates the shown state; written at most once a second unless forced.</summary>
    /// <param name="left">the task's own time-left figure, if it has one</param>
    /// <param name="eta">a finished time-left text from a task that works it out itself (the backup runner)</param>
    public void Update(double? percent, string detail, TimeSpan? left = null, string eta = "", bool force = false, DateTime? doneAt = null)
    {
        lock (gate)
        {
            var now = DateTime.Now;
            var elapsed = (now - state.Started).TotalSeconds;
            string note = "";
            if (percent is { } p)
            {
                samples.Enqueue((now, p));
                while (samples.Count > 2 && (now - samples.Peek().t).TotalSeconds > 60) samples.Dequeue();
                if (left == null && eta.Length == 0 && p >= 1 && p < 100 && elapsed > 15)
                {
                    // speed over the last minute (whole run if shorter): steadier than the overall average after a slow start
                    var (t0, p0) = samples.Peek();
                    double dt = (now - t0).TotalSeconds, dp = p - p0;
                    left = TimeSpan.FromSeconds(dt >= 10 && dp > 0 ? (100 - p) * dt / dp : elapsed * (100 - p) / p);
                }
            }
            else if (usual is { } u && u > 0)
            {
                // nothing measured: how far along a usual run would be by now (never shown as finished)
                percent = Math.Min(95, 100 * elapsed / u);
                if (elapsed < u) { left = TimeSpan.FromSeconds(u - elapsed); note = " (from earlier runs)"; }
                else eta = "taking longer than usual";
            }
            if (eta.Length == 0 && left is { } l)
            {
                doneAt = now + l;
                eta = $"{Fmt.Left(l)} left · done around {doneAt:HH:mm}{note}";
            }
            state = state with { Percent = percent, Detail = detail, Eta = eta, DoneAt = doneAt };
            if (force || (now - lastWrite).TotalMilliseconds >= 1000) Write();
        }
    }

    /// <summary>Marks the task as finished well, so its length is kept for the next estimate.</summary>
    public void Succeeded() => succeeded = true;

    void Write()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(file, JsonSerializer.Serialize(state));
            lastWrite = DateTime.Now;
        }
        catch { }
    }

    public void Dispose()
    {
        try { File.Delete(file); } catch { }
        if (succeeded && key.Length > 0) Remember(key, (DateTime.Now - state.Started).TotalSeconds);
    }

    // ---------- history: the last 5 lengths of each task ----------

    static Dictionary<string, List<double>> LoadHistory()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, List<double>>>(File.ReadAllText(HistoryFile)) ?? new(); }
        catch { return new(); }
    }

    static double? Usual(string key) =>
        LoadHistory().TryGetValue(key, out var l) && l.Count > 0 ? l.OrderBy(x => x).ElementAt(l.Count / 2) : null;

    static void Remember(string key, double seconds)
    {
        try
        {
            var h = LoadHistory();
            var l = h.TryGetValue(key, out var x) ? x : h[key] = new();
            l.Add(Math.Round(seconds));
            while (l.Count > 5) l.RemoveAt(0);
            File.WriteAllText(HistoryFile, JsonSerializer.Serialize(h));
        }
        catch { }
    }

    /// <summary>Every task running now, oldest first.</summary>
    public static List<State> All()
    {
        var list = new List<State>();
        try
        {
            if (!Directory.Exists(Dir)) return list;
            foreach (var f in Directory.GetFiles(Dir, "*.json"))
            {
                State? s;
                try { s = JsonSerializer.Deserialize<State>(File.ReadAllText(f)); } catch { continue; } // being written
                if (s == null) continue;
                bool alive;
                try { using var p = System.Diagnostics.Process.GetProcessById(s.Pid); alive = !p.HasExited; } catch { alive = false; }
                if (!alive) { try { File.Delete(f); } catch { } continue; }
                list.Add(s);
            }
        }
        catch { }
        return list.OrderBy(s => s.Started).ToList();
    }
}
