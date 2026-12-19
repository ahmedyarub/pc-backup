using System.IO;
using System.Text.Json;

namespace BackupApp;

/// <summary>
/// Long-running work other than a backup (tests, dry runs, the project drill, the backup clean-up, restores) announces
/// itself here, so the main window can show it in the tray icon, its tooltip and the banner. Backups keep using
/// progress.json, which also means "a backup is running" to the image-upload script, so that file stays theirs.
/// One small file per task in E:\Backup\activity, written by whichever process does the work and removed when it ends;
/// a file whose process is gone is stale and is deleted by the reader.
/// </summary>
public sealed class RunningTask : IDisposable
{
    /// <param name="Percent">null when the task cannot tell how far it is (the tray shows a spinning ring).</param>
    public sealed record State(string Title, double? Percent, string Detail, string Eta, int Pid, DateTime Started);

    static string Dir => Path.Combine(Paths.Root, "activity");
    static int seq;

    readonly string file;
    State state;
    DateTime lastWrite;

    public RunningTask(string title)
    {
        file = Path.Combine(Dir, $"{Environment.ProcessId}-{Interlocked.Increment(ref seq)}.json");
        state = new State(title, null, "", "", Environment.ProcessId, DateTime.Now);
        Write();
    }

    /// <summary>Updates the shown state; written at most once a second unless forced.</summary>
    public void Update(double? percent, string detail, string eta = "", bool force = false)
    {
        state = state with { Percent = percent, Detail = detail, Eta = eta };
        if (force || (DateTime.Now - lastWrite).TotalMilliseconds >= 1000) Write();
    }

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

    public void Dispose() { try { File.Delete(file); } catch { } }

    /// <summary>Every task running now, oldest first.</summary>
    public static List<State> All()
    {
        var list = new List<State>();
        try
        {
            if (!Directory.Exists(Dir)) return list;
            foreach (var f in Directory.GetFiles(Dir, "*.json"))
            {
                State? s = null;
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
