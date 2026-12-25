using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Mail;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BackupApp;

// ============================================================ Kopia extras

public sealed record DiffItem(string Kind, string Path, long? Size, string Info)
{
    public string Glyph => Kind switch { "added" => "\uE710", "removed" => "\uE738", _ => "\uE70F" };
    public string SizeText => Size is { } s ? Fmt.Size(s) : "";
    public string KindText => Kind switch { "added" => "Added", "removed" => "Deleted", _ => "Changed" };
}

public sealed record DiffStats(long Added, long Removed, long Modified, long DirsAdded, long DirsRemoved);

public sealed record MaintenanceInfo(string Owner, DateTime? LastFull, bool? LastFullOk, DateTime? LastQuick, bool? LastQuickOk, DateTime? NextFull);

public static class KopiaX
{
    static readonly Regex Added = new(@"^added file (.+) \((\d+) bytes\)$", RegexOptions.Compiled);
    static readonly Regex Removed = new(@"^removed file (.+) \((\d+) bytes\)$", RegexOptions.Compiled);
    static readonly Regex Changed = new(@"^changed (.+) at .+ \(size (\d+) -> (\d+)\)$", RegexOptions.Compiled);
    static readonly Regex AddedDir = new(@"^added directory (.+)$", RegexOptions.Compiled);
    static readonly Regex RemovedDir = new(@"^removed directory (.+)$", RegexOptions.Compiled);

    static string Clean(string p) => p.StartsWith("./") ? p[2..] : p;

    /// <summary>What changed between two directory objects (oldest first). <paramref name="onRemoved"/> gets every deleted
    /// file's path, also past the <paramref name="max"/> listed items.</summary>
    public static async Task<(List<DiffItem> items, DiffStats? stats)> Diff(string cfg, string oldObj, string newObj, int max = 20000, CancellationToken ct = default, Action<string>? onRemoved = null)
    {
        var items = new List<DiffItem>();
        DiffStats? stats = null;
        await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", cfg, "diff", oldObj, newObj }, line =>
        {
            line = line.Trim();
            Match m;
            if (line.StartsWith('{')) { stats = ParseStats(line); return; }
            if (onRemoved != null && (m = Removed.Match(line)).Success) onRemoved(Clean(m.Groups[1].Value));
            if (items.Count >= max) return;
            if ((m = Added.Match(line)).Success) items.Add(new("added", Clean(m.Groups[1].Value), long.Parse(m.Groups[2].Value), ""));
            else if ((m = Removed.Match(line)).Success) items.Add(new("removed", Clean(m.Groups[1].Value), long.Parse(m.Groups[2].Value), ""));
            else if ((m = Changed.Match(line)).Success)
                items.Add(new("changed", Clean(m.Groups[1].Value), long.Parse(m.Groups[3].Value), $"{Fmt.Size(long.Parse(m.Groups[2].Value))} → {Fmt.Size(long.Parse(m.Groups[3].Value))}"));
            else if ((m = AddedDir.Match(line)).Success) items.Add(new("added", Clean(m.Groups[1].Value) + "/", null, "folder"));
            else if ((m = RemovedDir.Match(line)).Success) items.Add(new("removed", Clean(m.Groups[1].Value) + "/", null, "folder"));
        }, null, ct);
        return (items, stats);
    }

    public static async Task<DiffStats?> DiffStatsOnly(string cfg, string oldObj, string newObj, CancellationToken ct = default)
    {
        var r = await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", cfg, "diff", "--stats-only", oldObj, newObj }, null, null, ct);
        var line = r.StdOut.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('{'));
        return line == null ? null : ParseStats(line);
    }

    static DiffStats? ParseStats(string json)
    {
        try
        {
            using var j = JsonDocument.Parse(json);
            var f = j.RootElement.GetProperty("fileEntries"); var d = j.RootElement.GetProperty("directoryEntries");
            return new DiffStats(f.GetProperty("added").GetInt64(), f.GetProperty("removed").GetInt64(), f.GetProperty("modified").GetInt64(),
                d.GetProperty("added").GetInt64(), d.GetProperty("removed").GetInt64());
        }
        catch { return null; }
    }

    public static Task<RunResult> Pin(string cfg, string id, string name) =>
        Proc.RunAsync(Paths.Kopia, new[] { "--config-file", cfg, "snapshot", "pin", id, "--add=" + name });

    public static Task<RunResult> Unpin(string cfg, string id, IEnumerable<string> names) =>
        Proc.RunAsync(Paths.Kopia, new[] { "--config-file", cfg, "snapshot", "pin", id }.Concat(names.Select(n => "--remove=" + n)));

    public static async Task<MaintenanceInfo?> Maintenance(string cfg)
    {
        var r = await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", cfg, "maintenance", "info", "--json" });
        try
        {
            var start = r.StdOut.IndexOf('{');
            using var j = JsonDocument.Parse(r.StdOut[start..]);
            var root = j.RootElement;
            var sched = root.GetProperty("schedule");
            DateTime? nextFull = sched.TryGetProperty("nextFullMaintenance", out var nf) && nf.ValueKind == JsonValueKind.String ? nf.GetDateTime() : null;
            (DateTime?, bool?) Last(string task)
            {
                if (!sched.TryGetProperty("runs", out var runs) || !runs.TryGetProperty(task, out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0)
                    return (null, null);
                var e = arr[0];
                return (e.GetProperty("end").GetDateTime(), e.TryGetProperty("success", out var s) && s.GetBoolean());
            }
            var (lf, lfOk) = Last("snapshot-gc");          // only full maintenance collects garbage
            var (lq, lqOk) = Last("compact-single-epoch"); // part of every quick cycle
            return new MaintenanceInfo(root.GetProperty("owner").GetString() ?? "", lf, lfOk, lq, lqOk, nextFull);
        }
        catch { return null; }
    }
}

// ============================================================ open a backup as a drive letter

public static class Mounts
{
    sealed record M(Process P, string Letter, string What);
    static readonly List<M> active = new();

    public static IReadOnlyList<string> Active => active.Where(m => !m.P.HasExited).Select(m => $"{m.Letter} {m.What}").ToList();

    /// <summary>Starts "kopia mount obj *" and waits for its "Mounted … on X:" line. Kopia serves it over WebDAV.</summary>
    public static async Task<string> Mount(string cfg, string obj, string what)
    {
        var psi = new ProcessStartInfo(Paths.Kopia) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "--config-file", cfg, "mount", obj, "*" }) psi.ArgumentList.Add(a);
        var p = Process.Start(psi)!;
        var tcs = new TaskCompletionSource<string>();
        void On(string? l)
        {
            if (l == null) return;
            var m = Regex.Match(l, @"Mounted .+ on ([A-Z]:)");
            if (m.Success) tcs.TrySetResult(m.Groups[1].Value);
            else if (l.Contains("ERROR", StringComparison.OrdinalIgnoreCase)) tcs.TrySetException(new Exception(l.Trim()));
        }
        p.OutputDataReceived += (_, e) => On(e.Data);
        p.ErrorDataReceived += (_, e) => On(e.Data);
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        p.EnableRaisingEvents = true;
        p.Exited += (_, _) => tcs.TrySetException(new Exception("kopia mount stopped"));
        var done = await Task.WhenAny(tcs.Task, Task.Delay(60000));
        if (done != tcs.Task) { try { p.Kill(); } catch { } throw new Exception("Timed out mounting the backup"); }
        var letter = await tcs.Task;
        active.Add(new M(p, letter, what));
        return letter;
    }

    /// <summary>Stops kopia and removes the drive mapping it leaves behind.</summary>
    public static void UnmountAll()
    {
        foreach (var m in active.ToList())
        {
            try { if (!m.P.HasExited) m.P.Kill(); } catch { }
            try
            {
                using var n = Process.Start(new ProcessStartInfo("net.exe", $"use {m.Letter} /delete /y") { CreateNoWindow = true, UseShellExecute = false });
                n?.WaitForExit(10000);
            }
            catch { }
            active.Remove(m);
        }
    }
}

// ============================================================ secrets in Windows Credential Manager

public static class Secrets
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct CREDENTIAL
    {
        public int Flags; public int Type; public string TargetName; public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int CredentialBlobSize; public IntPtr CredentialBlob; public int Persist;
        public int AttributeCount; public IntPtr Attributes; public string? TargetAlias; public string UserName;
    }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredWrite(ref CREDENTIAL c, int flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredRead(string target, int type, int flags, out IntPtr c);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredDelete(string target, int type, int flags);
    [DllImport("advapi32.dll")] static extern void CredFree(IntPtr p);

    // Under Windows' Administrator protection the backup runs as the admin account, and Credential Manager is not one
    // store there: a UAC-approved start reads the admin account's entries, but the 02:00 scheduled task reads the user's
    // vault instead (measured 2026-12-21: the passwords saved by the setup window were "missing, 1168" in the task, and
    // the e-mail entry it found was the user's own from 12/19). So the admin account keeps its passwords in a file that
    // only it can decrypt (DPAPI, current user), which both kinds of start read the same. Entries found in the vault
    // are copied there the first time they are read.
    static string ElevatedFile => Path.Combine(Paths.Root, "elevated-secrets.json");
    static readonly object fileLock = new();

    static Dictionary<string, string> ReadElevated()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ElevatedFile)) ?? new(); }
        catch { return new(); }
    }

    static byte[] Entropy(string target) => Encoding.UTF8.GetBytes("BackupApp/" + target);

    static string? LoadElevated(string target)
    {
        lock (fileLock)
        {
            if (!ReadElevated().TryGetValue(target, out var b64)) return null;
            try { return Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(b64), Entropy(target), System.Security.Cryptography.DataProtectionScope.CurrentUser)); }
            catch { return null; }
        }
    }

    static void SaveElevated(string target, string? secret)
    {
        lock (fileLock)
        {
            var all = ReadElevated();
            if (secret == null) all.Remove(target);
            else all[target] = Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy(target), System.Security.Cryptography.DataProtectionScope.CurrentUser));
            File.WriteAllText(ElevatedFile, JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    public static void Save(string target, string user, string secret)
    {
        if (Account.IsOtherThanUser) SaveElevated(target, secret);
        var bytes = Encoding.Unicode.GetBytes(secret);
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var c = new CREDENTIAL { Type = 1, TargetName = target, UserName = user, CredentialBlob = blob, CredentialBlobSize = bytes.Length, Persist = 2 };
            if (!CredWrite(ref c, 0)) throw new Exception("Could not save to Windows Credential Manager");
        }
        finally { Marshal.FreeHGlobal(blob); }
    }

    public static string? Load(string target)
    {
        if (!Account.IsOtherThanUser) return LoadVault(target);
        if (LoadElevated(target) is { } kept) return kept;
        var found = LoadVault(target);
        if (found is { Length: > 0 }) SaveElevated(target, found);
        return found;
    }

    static string? LoadVault(string target)
    {
        if (!CredRead(target, 1, 0, out var p)) return null;
        try
        {
            var c = Marshal.PtrToStructure<CREDENTIAL>(p);
            return c.CredentialBlobSize == 0 ? "" : Marshal.PtrToStringUni(c.CredentialBlob, c.CredentialBlobSize / 2);
        }
        finally { CredFree(p); }
    }

    public static void Delete(string target)
    {
        if (Account.IsOtherThanUser) SaveElevated(target, null);
        CredDelete(target, 1, 0);
    }
}

// ============================================================ e-mail alerts

public static class Mailer
{
    public const string CredTarget = "BackupApp/smtp";

    public static bool Configured => AppSettings.Load() is { EmailTo.Length: > 0, SmtpUser.Length: > 0 } && Secrets.Load(CredTarget) is { Length: > 0 };

    /// <summary>
    /// Sends one plain-text message over SMTP with STARTTLS and AUTH PLAIN. Written by hand instead of SmtpClient,
    /// which hides the server's reply when the login is refused (Gmail then closes the connection and SmtpClient only
    /// reports "Failure sending mail"). Any refusal throws with the server's own words.
    /// </summary>
    public static async Task Send(string subject, string body)
    {
        var s = AppSettings.Load();
        var pw = Secrets.Load(CredTarget) ?? throw new Exception("No app password saved");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = cts.Token;
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(s.SmtpHost, s.SmtpPort, ct);
        Stream stream = tcp.GetStream();
        var utf8 = new UTF8Encoding(false);
        var reader = new StreamReader(stream, utf8);
        var writer = new StreamWriter(stream, utf8) { NewLine = "\r\n", AutoFlush = true };

        async Task<string> Reply(string step, params int[] ok)
        {
            var lines = new List<string>();
            string? l;
            do
            {
                l = await reader.ReadLineAsync(ct) ?? throw new Exception($"{step}: the server closed the connection");
                lines.Add(l);
            } while (l.Length > 3 && l[3] == '-');
            int code = int.TryParse(l[..3], out var c) ? c : 0;
            var text = string.Join(" ", lines.Select(x => x.Length > 4 ? x[4..] : x));
            if (!ok.Contains(code)) throw new Exception($"{step}: the server said {code} {text}");
            return text;
        }
        async Task Cmd(string line, string step, params int[] ok) { await writer.WriteLineAsync(line); await Reply(step, ok); }

        await Reply("Connecting", 220);
        await Cmd("EHLO " + Environment.MachineName, "Greeting", 250);
        await Cmd("STARTTLS", "Starting encryption", 220);
        var ssl = new System.Net.Security.SslStream(stream);
        await ssl.AuthenticateAsClientAsync(s.SmtpHost);
        stream = ssl;
        reader = new StreamReader(stream, utf8);
        writer = new StreamWriter(stream, utf8) { NewLine = "\r\n", AutoFlush = true };
        await Cmd("EHLO " + Environment.MachineName, "Greeting after encryption", 250);
        var token = Convert.ToBase64String(utf8.GetBytes($"\0{s.SmtpUser}\0{pw}"));
        await Cmd("AUTH PLAIN " + token, "Signing in", 235);
        await Cmd($"MAIL FROM:<{s.SmtpUser}>", "Sender", 250);
        await Cmd($"RCPT TO:<{s.EmailTo}>", "Recipient", 250, 251);
        await Cmd("DATA", "Message", 354);

        static string B64(string x) => Convert.ToBase64String(Encoding.UTF8.GetBytes(x));
        var text = body + "\n\n— the Backup app on " + Environment.MachineName;
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n").Replace("\n", "\r\n")));
        var msg = new StringBuilder()
            .Append($"From: Backup <{s.SmtpUser}>\r\n")
            .Append($"To: <{s.EmailTo}>\r\n")
            .Append($"Subject: =?UTF-8?B?{B64("[Backup] " + subject)}?=\r\n")
            .Append("Date: " + MailDate(DateTimeOffset.Now) + "\r\n")
            .Append($"Message-ID: <{Guid.NewGuid():N}@{Environment.MachineName}>\r\n")
            .Append("MIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n");
        for (int i = 0; i < b64.Length; i += 76) msg.Append(b64.AsSpan(i, Math.Min(76, b64.Length - i))).Append("\r\n");
        msg.Append(".");
        await Cmd(msg.ToString(), "Sending the message", 250);
        try { await writer.WriteLineAsync("QUIT"); } catch { }
    }

    /// <summary>RFC 5322 date, e.g. "Sat, 19 Dec 2026 09:15:02 -0300".</summary>
    static string MailDate(DateTimeOffset t) =>
        t.ToString("ddd, dd MMM yyyy HH:mm:ss ", System.Globalization.CultureInfo.InvariantCulture) +
        (t.Offset < TimeSpan.Zero ? "-" : "+") + t.Offset.ToString("hhmm");

    static string SentFile => Path.Combine(Paths.Root, "alerts-sent.json");

    static Dictionary<string, string> LoadSent()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(SentFile)) ?? new(); } catch { return new(); }
    }

    /// <summary>The problems that were not e-mailed yet on <paramref name="today"/>.</summary>
    public static List<Problem> Unsent(IEnumerable<Problem> problems, IReadOnlyDictionary<string, string> sent, string today) =>
        problems.Where(p => !(sent.TryGetValue(p.Key, out var d) && d == today)).ToList();

    /// <summary>E-mails the problems that were not e-mailed yet today, in one message; logs to alerts.log either way.</summary>
    public static async Task Alert(List<Problem> problems)
    {
        var today = DateTime.Today.ToString("yyyy-MM-dd");
        var sent = LoadSent().Where(x => x.Value == today).ToDictionary(x => x.Key, x => x.Value);
        var fresh = Unsent(problems, sent, today);
        if (fresh.Count == 0) return;
        var subject = fresh.Count == 1 ? fresh[0].Text : $"{fresh.Count} things need attention";
        var body = string.Join("\n\n", fresh.Select(p => "• " + p.Text)) + "\n\nOpen the Backup app (Start menu) for details.";
        string outcome;
        if (!Configured) outcome = "not sent (e-mail is not set up)";
        else
        {
            try { await Send(subject, body); outcome = "sent"; foreach (var p in fresh) sent[p.Key] = today; }
            catch (Exception x) { outcome = "FAILED: " + x.Message; }
        }
        File.AppendAllText(Path.Combine(Paths.Logs, "alerts.log"), $"{DateTime.Now:s} {outcome}: {subject}\n");
        File.WriteAllText(SentFile, JsonSerializer.Serialize(sent));
    }
}

/// <summary>Something that needs attention. The key names the same problem in every run of the app, whatever its text says
/// by then ("2 days ago"), so it is e-mailed once a day.</summary>
public sealed record Problem(string Key, string Text)
{
    public override string ToString() => Text;
}

/// <summary>Backup.exe --watchdog: the daily check that e-mails when something needs attention.</summary>
public static class Watchdog
{
    public static async Task<List<Problem>> Problems()
    {
        var list = new List<Problem>();
        var last = LastRun.Load(Paths.LastRun);
        if (last?.Finished is not { } lf) list.Add(new("never-finished", "The nightly Google Drive backup has never finished."));
        else
        {
            if ((DateTime.Now - lf).TotalHours > 50 && Schedule.PausedUntil == null)
                list.Add(new("not-finished-lately", $"The nightly Google Drive backup has not finished since {lf:ddd d MMM HH:mm} ({Fmt.Ago(lf)})."));
            if (!last.Ok && !last.OnlyImagesFailed && last.Result != "cancelled")
                list.Add(new($"failed:{lf:s}", $"The last Google Drive backup ({lf:ddd d MMM HH:mm}) had problems: {last.Plain}."));
        }
        var ssd = LastRun.Load(Paths.LastSsd);
        if (ssd?.Finished is { } sf && (DateTime.Now - sf).TotalDays > 31)
            list.Add(new("ssd-old", $"The last full copy on the external SSD is {Fmt.Ago(sf)} old. Plug in the SSD and run a full backup."));
        var night = NightSummary.Load();
        if (night?.Suspicious is { Count: > 0 } sus && (DateTime.Now - night.Finished).TotalDays < 2)
            list.Add(new($"unusual:{night.Finished:s}", "Unusual changes in last night's backup: " + string.Join("; ", sus) + ". The previous version was pinned so it is kept."));
        if (SsdDevice.Ejected())
            list.Add(new("ssd-ejected", "The backup SSD is still plugged in but was ejected (by Veeam or 'Safely remove'). Unplug it and plug it back in."));
        await Task.CompletedTask;
        return list;
    }

    public static async Task Run()
    {
        var problems = await Problems();
        File.AppendAllText(Path.Combine(Paths.Logs, "alerts.log"), $"{DateTime.Now:s} watchdog: {(problems.Count == 0 ? "all fine" : string.Join(" | ", problems))}\n");
        if (problems.Count > 0)
            await Mailer.Alert(problems);
    }
}

// ============================================================ last night's summary and unusual changes

public sealed class NightSource
{
    public string Source { get; set; } = "";
    public double Seconds { get; set; }
    public long FilesRead { get; set; }
    public long Size { get; set; }
    public long Files { get; set; }
    public long Added { get; set; }
    public long Removed { get; set; }
    /// <summary>The part of Removed that is ordinary clean-up (NightSummary.Routine), not counted as unusual.</summary>
    public long RemovedRoutine { get; set; }
    public long Modified { get; set; }
    public string Uploaded { get; set; } = "";
    public List<DiffItem> Biggest { get; set; } = new();
}

public sealed class NightSummary
{
    public DateTime Finished { get; set; }
    public List<NightSource> Sources { get; set; } = new();
    public List<string> Suspicious { get; set; } = new();
    public List<string> Pinned { get; set; } = new();

    public static string File => Path.Combine(Paths.Root, "last-night.json");
    public static NightSummary? Load() { try { return JsonSerializer.Deserialize<NightSummary>(System.IO.File.ReadAllText(File)); } catch { return null; } }
    public void Save() => System.IO.File.WriteAllText(File, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));

    /// <summary>
    /// Tells which deleted files of a source are ordinary clean-up: files the plan leaves out now (a new exclusion rule
    /// makes them vanish from the backup, not from the disk) and git worktrees of Claude sessions, which are removed whole,
    /// more than 10,000 files each, when a session is cleaned up.
    /// </summary>
    public static Func<string, bool> Routine(BackupPlan plan, string source)
    {
        var set = plan.Sets.FirstOrDefault(x => x.Source == source);
        var matcher = set == null ? null : IgnoreMatcher.For(plan, set);
        var folders = new Dictionary<string, bool>();
        return path =>
        {
            if (("/" + path).Contains("/.claude/worktrees/")) return true;
            var dir = path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
            if (dir.Length == 0 || matcher == null) return false;
            if (!folders.TryGetValue(dir, out var left)) folders[dir] = left = matcher.Check(dir, true).Excluded;
            return left;
        };
    }

    /// <summary>Thresholds for "unusual": far more deletions or changes than a normal night, as a share of the source.</summary>
    public static string? Judge(NightSource s, long prevSize)
    {
        var why = new List<string>();
        var removed = s.Removed - s.RemovedRoutine;
        if (removed > 2000 && removed > s.Files * 0.05) why.Add($"{removed:N0} files deleted");
        if (s.Modified > 5000 && s.Modified > s.Files * 0.10) why.Add($"{s.Modified:N0} files changed");
        if (prevSize > 0 && s.Size - prevSize > Math.Max(20_000_000_000, prevSize / 5)) why.Add($"grew by {Fmt.Size(s.Size - prevSize)}");
        if (prevSize > 0 && prevSize - s.Size > Math.Max(5_000_000_000, prevSize / 10)) why.Add($"shrank by {Fmt.Size(prevSize - s.Size)}");
        return why.Count == 0 ? null : $"{s.Source}: {string.Join(", ", why)}";
    }
}

// ============================================================ SSD that Windows has "prepared for removal"

public static class SsdDevice
{
    static string IdFile => Path.Combine(Paths.Root, "ssd-usb-device.txt");

    /// <summary>Remembers the SSD's USB device id while it is connected (to recognise it after an eject).</summary>
    public static void Remember(char letter)
    {
        try
        {
            var id = Ps($"$d=Get-Disk -Number (Get-Partition -DriveLetter {letter} -EA Stop).DiskNumber; $x=$d.Path.Substring(4).Split('#'); " +
                        "$id=($x[0]+'\\'+$x[1]+'\\'+$x[2]).ToUpper(); (Get-PnpDeviceProperty -InstanceId $id -KeyName DEVPKEY_Device_Parent).Data");
            if (id.StartsWith("USB\\")) File.WriteAllText(IdFile, id);
        }
        catch { }
    }

    /// <summary>True when the remembered USB device is present but in problem state 47 (prepared for safe removal).</summary>
    public static bool Ejected()
    {
        try
        {
            if (!File.Exists(IdFile)) return false;
            var id = File.ReadAllText(IdFile).Trim();
            var code = Ps($"$d=Get-PnpDevice -InstanceId '{id}' -PresentOnly -EA SilentlyContinue; if ($d) {{ (Get-PnpDeviceProperty -InstanceId '{id}' -KeyName DEVPKEY_Device_ProblemCode).Data }}");
            return code.Trim() == "47";
        }
        catch { return false; }
    }

    internal static string Ps(string script)
    {
        var psi = new ProcessStartInfo("powershell.exe") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-NoProfile", "-Command", script }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit(20000);
        return o.Trim();
    }
}

// ============================================================ network: metered connection

public static class Net
{
    /// <summary>Windows' own "metered connection" flag for the current internet connection.</summary>
    public static bool IsMetered()
    {
        try
        {
            var r = SsdDevice.Ps("[void][Windows.Networking.Connectivity.NetworkInformation,Windows.Networking.Connectivity,ContentType=WindowsRuntime]; " +
                                 "$p=[Windows.Networking.Connectivity.NetworkInformation]::GetInternetConnectionProfile(); if ($p) { $p.GetConnectionCost().NetworkCostType }");
            return r is "Fixed" or "Variable";
        }
        catch { return false; }
    }
}

// ============================================================ recovery USB stick

public static class RecoveryMedia
{
    static string StateFile => Path.Combine(Paths.Root, "recovery-media.json");

    public sealed record Info(DateTime Made, string Label, string WindowsBuild);

    public static Info? Load() { try { return JsonSerializer.Deserialize<Info>(File.ReadAllText(StateFile)); } catch { return null; } }

    public static string WindowsBuild()
    {
        using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        return $"{k?.GetValue("CurrentBuild")}.{k?.GetValue("UBR")}";
    }

    /// <summary>Removable drives that hold a bootable Windows PE (what Veeam's Create Recovery Media writes).</summary>
    public static List<DriveInfo> FindSticks() => DriveInfo.GetDrives().Where(d =>
    {
        try
        {
            var src = Path.Combine(d.RootDirectory.FullName, "sources");
            return d.IsReady && d.DriveType == DriveType.Removable && File.Exists(Path.Combine(src, "boot.wim"))
                   && !File.Exists(Path.Combine(src, "install.wim")) && !File.Exists(Path.Combine(src, "install.esd")); // not a Windows installer
        }
        catch { return false; }
    }).ToList();

    /// <summary>Veeam's Create Recovery Media puts its bare-metal-restore answer file in the stick's root.</summary>
    public static bool IsVeeam(DriveInfo d)
    {
        try { return File.Exists(Path.Combine(d.RootDirectory.FullName, "BMRAnswerFile.xml")); } catch { return false; }
    }

    public static void Record(DriveInfo d) =>
        File.WriteAllText(StateFile, JsonSerializer.Serialize(new Info(DateTime.Now, $"{d.VolumeLabel} ({d.Name.TrimEnd('\\')})", WindowsBuild())));

    /// <summary>The major build (before the dot) changed since the stick was made: worth making a new one.</summary>
    public static bool Outdated(Info i) => i.WindowsBuild.Split('.')[0] != WindowsBuild().Split('.')[0];
}

// ============================================================ emergency sheet

public static class EmergencySheet
{
    public static string File => Path.Combine(Paths.Root, "emergency-sheet.html");

    public static async Task<string> Write()
    {
        var s = AppSettings.Load();
        var plan = BackupPlan.Load();
        async Task<string> RepoId(string cfg)
        {
            if (!System.IO.File.Exists(cfg)) return "—";
            var r = await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", cfg, "repository", "status" });
            var m = Regex.Match(r.All, @"Unique ID:\s+(\w+)");
            return m.Success ? m.Groups[1].Value[..16] + "…" : "(not reachable now)";
        }
        string E(string x) => WebUtility.HtmlEncode(x);
        var driveId = await RepoId(Paths.DriveConfig);
        var ssdId = await RepoId(Paths.SsdConfig);
        var rec = RecoveryMedia.Load();
        var recText = rec == null ? "<b>Not made yet.</b> Veeam Agent → Create Recovery Media."
            : E($"Made {rec.Made:d MMM yyyy} ({rec.Label}), Windows build {rec.WindowsBuild}");
        var made = DateTime.Now.ToString("d MMMM yyyy, HH:mm");
        var sources = string.Join("", plan.Sets.Where(x => x.IsBackedUp).Select(x => $"<li><code>{E(x.Source!)}</code></li>"));
        var html = $$$"""
<!DOCTYPE html><html><head><meta charset="utf-8"><title>Backup emergency sheet</title>
<style>body{font:14px/1.5 "Segoe UI",sans-serif;max-width:760px;margin:32px auto;color:#111}h1{font-size:24px;margin:0 0 4px}
h2{font-size:16px;margin:22px 0 6px;border-bottom:1px solid #ccc}code{font:13px Consolas,monospace;background:#f3f3f3;padding:1px 4px}
table{border-collapse:collapse;width:100%}td{border:1px solid #ccc;padding:6px 8px;vertical-align:top}td:first-child{width:30%;font-weight:600}
.small{color:#555;font-size:12px}ol li{margin:4px 0}@media print{body{margin:0}}</style></head><body>
<h1>Backup emergency sheet</h1>
<div class="small">{{{E(Environment.MachineName)}}} · made {{{made}}} · print it or save it as PDF (Ctrl+P), and keep it away from this PC.</div>
<h2>Where the backups are</h2>
<table>
<tr><td>Nightly backup (versions)</td><td>Google Drive account <b>{{{E(s.DriveAccount)}}}</b>, hidden app-data folder, Kopia repository <code>gdrive-backup:kopia</code> (rclone remote, scope drive.appfolder). Repository ID {{{E(driveId)}}}.</td></tr>
<tr><td>Full copies</td><td>External 960 GB SSD (label “Backup SSD”), folder <code>kopia-full</code>, last {{{plan.Retention.Ssd.KeepLatest}}} copies. Repository ID {{{E(ssdId)}}}.</td></tr>
<tr><td>System image</td><td>Same SSD, folder <code>VeeamImages</code> (Veeam Agent for Windows); copy in the Google Drive Kopia repository above (source <code>X:\VeeamImages</code>, last 2 uploads).</td></tr>
<tr><td>Restore kit</td><td>SSD folder <code>restore-kit</code>: kopia.exe, rclone.exe, the Backup app, scripts, backup-plan.json, RESTORE.md.</td></tr>
<tr><td>Recovery USB stick</td><td>{{{recText}}}</td></tr>
</table>
<h2>What you need to unlock them</h2>
<table>
<tr><td>Kopia passwords</td><td>{{{E(s.PasswordWhere)}}} (Drive backup password and SSD backup password). Without them nothing can be restored.</td></tr>
<tr><td>Google sign-in</td><td>{{{E(s.DriveAccount)}}}, plus your own OAuth client (Google Cloud project, Desktop app) if rclone has to sign in again.</td></tr>
</table>
<h2>Backed-up sources</h2><ul>{{{sources}}}</ul>
<h2>First steps</h2>
<ol>
<li><b>Windows starts:</b> Start menu → Backup → Restore. Pick Google Drive or the SSD, a date, and restore.</li>
<li><b>Windows does not start / new SSD:</b> plug in the backup SSD, boot from the Veeam recovery USB → Bare Metal Recovery → Local storage → <code>VeeamImages</code> on the SSD → restore C:. Without the SSD: on another PC restore the newest <code>VeeamImages</code> snapshot from the Drive repository (as below) to a USB disk with ~400 GB free and point Veeam at it. Then restore newer files with the Backup app.</li>
<li><b>No SSD and no PC:</b> on any Windows PC install Kopia and rclone (or use the restore kit), sign rclone in to Google Drive, then <code>kopia repository connect rclone --remote-path=gdrive-backup:kopia</code> with the Drive password, and <code>kopia snapshot restore</code>. Full guide: RESTORE.md in the restore kit.</li>
</ol>
</body></html>
""";
        await System.IO.File.WriteAllTextAsync(File, html);
        return File;
    }
}
