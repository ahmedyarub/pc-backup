using System.IO;
using System.Text.Json;

namespace BackupApp;

public sealed record Snap(string Id, string RootObj, string Host, string User, string SourcePath, DateTime Start,
    DateTime End, long Size, long Files, long Errors, string Description)
{
    /// <summary>Files read and stored this time (new or changed); the rest came from the previous backup's cache.</summary>
    public long Changed { get; init; }
    public long ExcludedSize { get; init; }
    public long ExcludedFiles { get; init; }
    public long Dirs { get; init; }
    public List<string> Pins { get; init; } = new();
    public bool Pinned => Pins.Count > 0;
    public string PinText => Pinned ? "\uE718" : "";
    public string PinNames => string.Join(", ", Pins);
    public string ChangedText => Changed.ToString("N0");
    public string Source => $"{SourcePath}";
    public string Machine => $"{User}@{Host}";
    public string When => Start.ToString("yyyy-MM-dd HH:mm");
    public string SizeText => Fmt.Size(Size);
    public string FilesText => Files.ToString("N0");
    public string Duration => End > Start ? (End - Start).ToString(@"h\:mm\:ss") : "";
    public bool IsLinux => SourcePath.StartsWith('/');
}

public static class Kopia
{
    static IEnumerable<string> A(string cfg, params string[] a) => new[] { "--config-file", cfg }.Concat(a);

    public static Task<RunResult> Run(string cfg, IEnumerable<string> args, Action<string>? onLine = null,
        IDictionary<string, string>? env = null, CancellationToken ct = default) =>
        Proc.RunAsync(Paths.Kopia, new[] { "--config-file", cfg }.Concat(args), onLine, env, ct);

    public static async Task<bool> IsConnected(string cfg)
    {
        if (!File.Exists(cfg)) return false;
        var r = await Proc.RunAsync(Paths.Kopia, A(cfg, "repository", "status"));
        return r.Ok;
    }

    public static async Task<List<Snap>> Snapshots(string cfg)
    {
        var r = await Proc.RunAsync(Paths.Kopia, A(cfg, "snapshot", "list", "--all", "--json"));
        var list = new List<Snap>();
        if (!r.Ok) return list;
        var json = r.StdOut.Trim();
        var start = json.IndexOf('[');
        if (start < 0) return list;
        using var doc = JsonDocument.Parse(json[start..]);
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            var src = e.GetProperty("source");
            long size = 0, files = 0, errors = 0;
            string root = "";
            if (e.TryGetProperty("rootEntry", out var re))
            {
                root = re.TryGetProperty("obj", out var o) ? o.GetString() ?? "" : "";
                if (re.TryGetProperty("summ", out var s))
                {
                    size = s.TryGetProperty("size", out var v) ? v.GetInt64() : 0;
                    files = s.TryGetProperty("files", out var f) ? f.GetInt64() : 0;
                    errors = s.TryGetProperty("numFailed", out var n) ? n.GetInt64() : 0;
                }
            }
            if (size == 0 && e.TryGetProperty("stats", out var st) && st.TryGetProperty("totalSize", out var ts))
                size = ts.GetInt64();
            long changed = 0, exSize = 0, exFiles = 0, dirs = 0;
            if (e.TryGetProperty("stats", out var stt))
            {
                changed = stt.TryGetProperty("nonCachedFiles", out var nc) ? nc.GetInt64() : 0;
                exSize = stt.TryGetProperty("excludedTotalSize", out var es) ? es.GetInt64() : 0;
                exFiles = stt.TryGetProperty("excludedFileCount", out var ef) ? ef.GetInt64() : 0;
                dirs = stt.TryGetProperty("dirCount", out var dc) ? dc.GetInt64() : 0;
            }
            var pins = e.TryGetProperty("pins", out var pp) && pp.ValueKind == JsonValueKind.Array
                ? pp.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : new List<string>();
            list.Add(new Snap(
                e.GetProperty("id").GetString() ?? "", root,
                src.GetProperty("host").GetString() ?? "", src.GetProperty("userName").GetString() ?? "",
                src.GetProperty("path").GetString() ?? "",
                e.GetProperty("startTime").GetDateTime().ToLocalTime(),
                e.TryGetProperty("endTime", out var et) ? et.GetDateTime().ToLocalTime() : DateTime.MinValue,
                size, files, errors,
                e.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "")
            { Changed = changed, ExcludedSize = exSize, ExcludedFiles = exFiles, Dirs = dirs, Pins = pins });
        }
        return list.OrderByDescending(s => s.Start).ToList();
    }

    /// <summary>Applies policies.ps1 (exclusions, retention) to the repository behind <paramref name="cfg"/>.</summary>
    public static Task<RunResult> ApplyPolicies(string cfg, Action<string>? onLine = null) =>
        Proc.PwshAsync("policies.ps1", new[] { "-ConfigFile", cfg }, onLine);
}

public static class Ssd
{
    public static DriveInfo? FindMarked() => SafeDrives()
        .FirstOrDefault(d => File.Exists(Path.Combine(d.RootDirectory.FullName, Paths.SsdMarker)));

    public static IEnumerable<DriveInfo> Candidates() => SafeDrives()
        .Where(d => d.Name[0] is not ('C' or 'D' or 'E') && d.DriveType is DriveType.Removable or DriveType.Fixed);

    public static void Mark(DriveInfo d) => File.WriteAllText(
        Path.Combine(d.RootDirectory.FullName, Paths.SsdMarker), $"Backup SSD registered {DateTime.Now:s}");

    public static string Repo(DriveInfo d) => Path.Combine(d.RootDirectory.FullName, "kopia-full");
    public static string WslRepo(DriveInfo d) => $"/mnt/{char.ToLower(d.Name[0])}/kopia-full";
    public static bool RepoExists(DriveInfo d) => File.Exists(Path.Combine(Repo(d), "kopia.repository.f"));

    /// <summary>True when ssd.config is connected to the repository on this drive (drive letters can change).</summary>
    public static async Task<bool> IsConnectedTo(DriveInfo d)
    {
        if (!File.Exists(Paths.SsdConfig)) return false;
        var text = await File.ReadAllTextAsync(Paths.SsdConfig);
        if (!text.Contains(Repo(d).Replace(@"\", @"\\"), StringComparison.OrdinalIgnoreCase)) return false;
        return await Kopia.IsConnected(Paths.SsdConfig);
    }

    static IEnumerable<DriveInfo> SafeDrives() => DriveInfo.GetDrives().Where(d => { try { return d.IsReady; } catch { return false; } });
}

public sealed record LastRun(string Result, DateTime? Finished, string Log)
{
    public bool Ok => Result == "ok";

    /// <summary>The parts that failed, from a result like "failed: D:\, system images".</summary>
    public IReadOnlyList<string> Failed => Result.StartsWith("failed: ") ? Result["failed: ".Length..].Split(", ") : Array.Empty<string>();

    /// <summary>True when every source was backed up and only the copy of the system images failed.</summary>
    public bool OnlyImagesFailed => Failed.Count > 0 && Failed.All(f => f == Runner.ImagesPart);

    /// <summary>The result in plain words.</summary>
    public string Plain => Ok ? "completed"
        : OnlyImagesFailed ? "all files backed up; the system images were not copied"
        : Failed.Count > 0 ? "not backed up: " + string.Join(", ", Failed)
        : Result;

    public static LastRun? Load(string file)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var r = doc.RootElement;
            DateTime? fin = r.TryGetProperty("finished", out var f) && DateTime.TryParse(f.GetString(), out var dt) ? dt : null;
            return new LastRun(r.GetProperty("result").GetString() ?? "?", fin,
                r.TryGetProperty("log", out var l) ? l.GetString() ?? "" : "");
        }
        catch { return null; }
    }
}

public static class Schedule
{
    public const string Folder = @"\Backup";
    public const string Name = "Nightly Backup";

    static dynamic? Task()
    {
        try
        {
            dynamic svc = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
            svc.Connect();
            return svc.GetFolder(Folder).GetTask(Name);
        }
        catch { return null; }
    }

    public static (bool exists, bool enabled, DateTime? next, DateTime? last) Info()
    {
        var t = Task();
        if (t == null) return (false, false, null, null);
        DateTime? next = null, last = null;
        try { DateTime n = t.NextRunTime; if (n.Year > 2000) next = n; } catch { }
        try { DateTime l = t.LastRunTime; if (l.Year > 2000) last = l; } catch { }
        bool en = false; try { en = t.Enabled; } catch { }
        return (true, en, next, last);
    }

    /// <summary>Starts the scheduled task now; it runs elevated without a UAC prompt.</summary>
    public static bool TryRun()
    {
        var t = Task();
        if (t == null) return false;
        try { t.Run(null); return true; } catch { return false; }
    }

    public static bool SkipToday
    {
        get => File.Exists(Paths.SkipFile) && File.ReadAllText(Paths.SkipFile).Trim() == NextRunDate();
        set
        {
            if (value) File.WriteAllText(Paths.SkipFile, NextRunDate());
            else if (File.Exists(Paths.SkipFile)) File.Delete(Paths.SkipFile);
        }
    }

    static string PauseFile => Path.Combine(Paths.Root, "pause-until.txt");

    /// <summary>Nightly backups are paused through this date (inclusive), or null.</summary>
    public static DateTime? PausedUntil
    {
        get
        {
            try
            {
                if (File.Exists(PauseFile) && DateTime.TryParse(File.ReadAllText(PauseFile).Trim(), out var d) && d.Date >= DateTime.Today) return d.Date;
            }
            catch { }
            return null;
        }
        set
        {
            if (value is { } d) File.WriteAllText(PauseFile, d.ToString("yyyy-MM-dd"));
            else if (File.Exists(PauseFile)) File.Delete(PauseFile);
        }
    }

    /// <summary>The calendar date of the next scheduled run (today if it is still ahead, else tomorrow).</summary>
    public static string NextRunDate()
    {
        var s = AppSettings.Load();
        var at = DateTime.Today.AddHours(s.Hour).AddMinutes(s.Minute);
        return (DateTime.Now < at ? at : at.AddDays(1)).ToString("yyyy-MM-dd");
    }
}

public static class Images
{
    /// <summary>
    /// Kopia policy for the images folder in the Drive repository. Veeam's files are already compressed; the last two
    /// uploads are kept; no shadow copy (Veeam is not writing while we upload). Kopia splits files by content, so after
    /// Veeam merges an old restore point into the big .vbk only the changed parts are uploaded.
    /// </summary>
    public static readonly string[] PolicyArgs = { "--compression=none", "--keep-latest=2", "--keep-hourly=0", "--keep-daily=0",
        "--keep-weekly=0", "--keep-monthly=0", "--keep-annual=0", "--enable-volume-shadow-copy=never" };

    /// <summary>A separate upload of the images (E:\Backup\images-upload.lock holds its pid): its pid if still running.</summary>
    public static int? UploadRunningElsewhere()
    {
        try
        {
            var f = Path.Combine(Paths.Root, "images-upload.lock");
            if (!File.Exists(f) || !int.TryParse(File.ReadAllText(f).Trim(), out int pid)) return null;
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return p.HasExited ? null : pid;
        }
        catch { return null; } // no such process: a stale lock
    }

    /// <summary>Where Veeam writes images: \VeeamImages on the external SSD (any letter), else the old E:\SystemImages.</summary>
    public static string? Dir()
    {
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (!d.IsReady || d.Name[0] is 'C' or 'D' or 'E') continue;
                var p = Path.Combine(d.RootDirectory.FullName, "VeeamImages");
                if (Directory.Exists(p)) return p;
            }
        }
        catch { }
        return Directory.Exists(Paths.SystemImages) ? Paths.SystemImages : null;
    }

    /// <summary>Latest image; remembered in last-image.json so the status survives the SSD being unplugged.</summary>
    public static (DateTime? when, long size, int files) Latest()
    {
        var cache = Path.Combine(Paths.Root, "last-image.json");
        try
        {
            var dir = Dir();
            if (dir != null)
            {
                var files = new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories)
                    .Where(f => f.Extension is ".vbk" or ".vib").ToList();
                if (files.Count > 0)
                {
                    var r = (when: (DateTime?)files.Max(f => f.LastWriteTime), size: files.Sum(f => f.Length), files: files.Count);
                    File.WriteAllText(cache, System.Text.Json.JsonSerializer.Serialize(new { When = r.when, Size = r.size, Files = r.files }));
                    return r;
                }
            }
            if (!File.Exists(cache)) return (null, 0, 0);
            using var j = System.Text.Json.JsonDocument.Parse(File.ReadAllText(cache));
            var e = j.RootElement;
            return (e.GetProperty("When").GetDateTime(), e.GetProperty("Size").GetInt64(), e.GetProperty("Files").GetInt32());
        }
        catch { return (null, 0, 0); }
    }
}


/// <summary>State of the Veeam Agent job, from its event log and job log.</summary>
public sealed record VeeamStatus(bool Running, int? Percent, TimeSpan? Left, DateTime? Started, DateTime? LastOk);

public static class Veeam
{
    static readonly System.Text.RegularExpressions.Regex ProgressLine =
        new(@"^\[(\d\d\.\d\d\.\d{4} \d\d:\d\d:\d\d)[^\]]*\].*Job progress: '(\d+)%'", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.Multiline);

    public static VeeamStatus Status()
    {
        bool running = false; int? pct = null; TimeSpan? left = null; DateTime? started = null, lastOk = null, lastEnd = null;
        try
        {
            var q = new System.Diagnostics.Eventing.Reader.EventLogQuery("Veeam Agent", System.Diagnostics.Eventing.Reader.PathType.LogName) { ReverseDirection = true };
            using var r = new System.Diagnostics.Eventing.Reader.EventLogReader(q);
            for (int n = 0; n < 300 && r.ReadEvent() is { } e; n++)
                using (e)
                {
                    var t = e.TimeCreated;
                    string msg;
                    try { msg = e.FormatDescription() ?? ""; } catch { msg = ""; }
                    bool finished = msg.Contains("finished with", StringComparison.OrdinalIgnoreCase);
                    if (finished && lastEnd == null) lastEnd = t;
                    if (lastOk == null && System.Text.RegularExpressions.Regex.IsMatch(msg, "finished with (Success|Warning)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) lastOk = t;
                    if (e.Id is 110 or 115 && started == null) started = t;
                    if (lastOk != null && started != null && lastEnd != null) break;
                }
            running = started != null && (lastEnd == null || started > lastEnd);
            if (running)
            {
                var log = Directory.EnumerateFiles(@"C:\ProgramData\Veeam\Endpoint", "*.Backup.log", SearchOption.AllDirectories)
                    .OrderByDescending(File.GetLastWriteTime).FirstOrDefault();
                if (log != null)
                {
                    string text;
                    using (var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        if (fs.Length > 3_000_000) fs.Seek(-3_000_000, SeekOrigin.End);
                        text = new StreamReader(fs).ReadToEnd();
                    }
                    // when each percentage was first reached, since the job (re)started
                    var first = new SortedDictionary<int, DateTime>();
                    foreach (System.Text.RegularExpressions.Match m in ProgressLine.Matches(text))
                    {
                        if (!DateTime.TryParseExact(m.Groups[1].Value, "dd.MM.yyyy HH:mm:ss", null, System.Globalization.DateTimeStyles.None, out var t)) continue;
                        if (started != null && t < started) continue;
                        int p = int.Parse(m.Groups[2].Value);
                        if (!first.ContainsKey(p)) first[p] = t;
                    }
                    if (first.Count > 0)
                    {
                        pct = first.Keys.Max();
                        // speed over the last (up to) 10 percent
                        var keys = first.Keys.Where(k => k <= pct && k >= pct - 10).ToList();
                        if (keys.Count >= 2)
                        {
                            double secPerPct = (first[keys[^1]] - first[keys[0]]).TotalSeconds / (keys[^1] - keys[0]);
                            var since = (DateTime.Now - first[pct.Value]).TotalSeconds;
                            left = TimeSpan.FromSeconds(Math.Max(60, (100 - pct.Value) * secPerPct - since));
                        }
                    }
                }
            }
        }
        catch { }
        return new VeeamStatus(running, pct, left, started, lastOk);
    }
}

/// <summary>The separate upload of the system images to Google Drive (upload-images-when-ready.ps1).</summary>
public sealed record UploadStatus(bool Waiting, bool Running, int? Percent, string Done, string Total, string Speed, TimeSpan? Left, string LastLine, string Log);

public static class ImageUpload
{
    static readonly System.Text.RegularExpressions.Regex Stats =
        new(@"([\d.]+ ?\w+) / ([\d.]+ ?\w+), (\d+)%, ([\d.]+ ?\w+/s)(?:, ETA ([\w.]+))?", System.Text.RegularExpressions.RegexOptions.Compiled);

    public static string StateFile => Path.Combine(Paths.Root, "images-upload.state");

    public static UploadStatus? Status()
    {
        try
        {
            var log = new DirectoryInfo(Paths.Logs).GetFiles("images-upload-*.log").OrderByDescending(f => f.Name).FirstOrDefault();
            if (log == null) return null;
            string text;
            using (var fs = new FileStream(log.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (fs.Length > 200_000) fs.Seek(-200_000, SeekOrigin.End);
                text = new StreamReader(fs).ReadToEnd();
            }
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            bool running = Images.UploadRunningElsewhere() != null;
            bool waiting = !running && WatcherAlive() && !lines.Any(l => l.Contains("exit code"));
            var last = lines.LastOrDefault() ?? "";
            // Kopia (since 2026-12-18) writes its progress to a sibling file; see upload-images-when-ready.ps1
            var prog = Path.ChangeExtension(log.FullName, ".progress.txt");
            if (File.Exists(prog)) return FromKopia(prog, lines, waiting, running, last, log.FullName);
            var stat = lines.Select(l => Stats.Match(l)).LastOrDefault(m => m.Success);
            if (stat == null) return new UploadStatus(waiting, running, null, "", "", "", null, last, log.FullName);
            return new UploadStatus(waiting, running, int.Parse(stat.Groups[3].Value), stat.Groups[1].Value, stat.Groups[2].Value, stat.Groups[4].Value,
                stat.Groups[5].Success ? Fmt.ParseDuration(stat.Groups[5].Value) : null, last, log.FullName);
        }
        catch { return null; }
    }

    static readonly System.Text.RegularExpressions.Regex KopiaStats =
        new(@"hashed \(([\d.]+ \w+)\), \d+ cached \(([\d.]+ \w+)\), uploaded ([\d.]+ \w+), estimated ([\d.]+ \w+) \(([\d.]+)%\) (\S+) left", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Progress of a Kopia upload: read from the SSD so far (and how much of it was new) of the folder's size.</summary>
    static UploadStatus FromKopia(string prog, string[] lines, bool waiting, bool running, string last, string log)
    {
        string text;
        using (var fs = new FileStream(prog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (fs.Length > 20_000) fs.Seek(-20_000, SeekOrigin.End);
            text = new StreamReader(fs).ReadToEnd();
        }
        var m = text.Split('\r', '\n').Select(l => KopiaStats.Match(l)).LastOrDefault(x => x.Success);
        if (m == null) return new UploadStatus(waiting, running, null, "", "", "", null, last, log);
        long read = Bytes(m.Groups[1].Value) + Bytes(m.Groups[2].Value);
        var start = lines.Select(l => System.Text.RegularExpressions.Regex.Match(l, @"^(\d{4}/\d\d/\d\d \d\d:\d\d:\d\d) (uploading|upload limit|could not read the upload limit)"))
            .LastOrDefault(x => x.Success);
        string speed = "";
        if (start != null && DateTime.TryParseExact(start.Groups[1].Value, "yyyy/MM/dd HH:mm:ss", null, System.Globalization.DateTimeStyles.None, out var t0)
            && (DateTime.Now - t0).TotalSeconds is var sec and > 10)
            speed = Dec(read / sec) + "/s";
        int pct = (int)double.Parse(m.Groups[5].Value, System.Globalization.CultureInfo.InvariantCulture);
        return new UploadStatus(waiting, running, pct, $"{Dec(read)} read ({m.Groups[3].Value} new)", m.Groups[4].Value, speed,
            Fmt.ParseDuration(m.Groups[6].Value), last, log);
    }

    static long Bytes(string s)
    {
        var m = System.Text.RegularExpressions.Regex.Match(s, @"([\d.]+)\s*(B|KB|MB|GB|TB)");
        if (!m.Success) return 0;
        double v = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        return (long)(v * m.Groups[2].Value switch { "KB" => 1e3, "MB" => 1e6, "GB" => 1e9, "TB" => 1e12, _ => 1 });
    }

    /// <summary>Decimal units, as Kopia prints them.</summary>
    static string Dec(double b) => b >= 1e12 ? $"{b / 1e12:0.0} TB" : b >= 1e9 ? $"{b / 1e9:0.0} GB" : $"{b / 1e6:0.0} MB";

    /// <summary>The waiting watcher writes its pid to images-upload.state.</summary>
    static bool WatcherAlive()
    {
        try
        {
            if (!File.Exists(StateFile) || !int.TryParse(File.ReadAllText(StateFile).Trim(), out int pid)) return false;
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch { return false; }
    }
}
