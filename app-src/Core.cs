using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace BackupApp;

/// <summary>Every path the app and the scripts share.</summary>
public static class Paths
{
    public const string Root = @"E:\Backup";
    public static string Logs => Path.Combine(Root, "logs");
    public static string LastRun => Path.Combine(Root, "last-run.json");
    public static string LastSsd => Path.Combine(Root, "last-ssd.json");
    public static string LastTest(string target) => Path.Combine(Root, $"last-test-{target}.json");
    public static string LastDryRun => Path.Combine(Root, "last-dryrun.json");
    public static string SettingsFile => Path.Combine(Root, "settings.json");
    public static string SkipFile => Path.Combine(Root, "skip-date.txt");
    public static string SsdConfig => Path.Combine(Root, "ssd.config");
    public static string Policies => Path.Combine(Root, "policies.ps1");
    /// <summary>
    /// The user's own profile, which holds Kopia, rclone and the Drive config. Under Windows' Administrator protection an
    /// elevated run has another profile (C:\Users\ADMIN_...), so this comes from settings.json, where every unelevated
    /// start records it (Account.RecordUserHome).
    /// </summary>
    public static string UserHome => home.Value;
    static readonly Lazy<string> home = new(() =>
        AppSettings.Load().UserHome is { Length: > 0 } h && Directory.Exists(h) ? h : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    public static string DriveConfig => Path.Combine(UserHome, "AppData", "Roaming", "kopia", "repository.config");
    static string ScoopApps => Path.Combine(UserHome, "scoop", "apps");
    /// <summary>
    /// The app's own Kopia build (build-kopia.ps1: stock Kopia plus kopia-patches\, which make maintenance and long
    /// repository listings report progress) when it is there, else the scoop one. Same repository format either way.
    /// </summary>
    public static string Kopia => File.Exists(CustomKopia) ? CustomKopia : Path.Combine(ScoopApps, "kopia", "current", "kopia.exe");
    public static string CustomKopia => Path.Combine(Root, "kopia-custom", "kopia.exe");
    public static string Rclone => Path.Combine(ScoopApps, "rclone", "current", "rclone.exe");
    public static string Pwsh => FindOnPath("pwsh.exe") ?? "powershell.exe";
    public static string Script(string name) => Path.Combine(Root, name);
    public static string SelfExe => Environment.ProcessPath ?? Path.Combine(Root, "app", "Backup.exe");
    public const string SsdMarker = "BACKUP-SSD.id";
    public const string SystemImages = @"E:\SystemImages";
    public const string VeeamManager = @"C:\Program Files\Veeam\Endpoint Backup\Veeam.EndPoint.Manager.exe";
    public const string RcloneRemote = "gdrive-backup";
    public const string WslKopia = "/home/ahmed/.local/bin/kopia";
    public const string WslRclone = "/home/ahmed/.local/bin/rclone";

    static string? FindOnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
        .Select(d => Path.Combine(d.Trim(), exe)).FirstOrDefault(File.Exists);
}

public sealed class AppSettings
{
    public int Hour { get; set; } = 2;
    public int Minute { get; set; } = 0;
    public int CountdownSeconds { get; set; } = 30;
    /// <summary>System, Light or Dark.</summary>
    public string Theme { get; set; } = "System";
    /// <summary>Closing the window hides it in the notification area instead of quitting.</summary>
    public bool CloseToTray { get; set; } = true;
    /// <summary>Test level used by the Health page: Quick, Standard or Thorough.</summary>
    public string TestLevel { get; set; } = "Standard";
    /// <summary>E-mail alerts (Gmail SMTP with an app password kept in Credential Manager).</summary>
    public string EmailTo { get; set; } = "";
    public string SmtpUser { get; set; } = "";
    public string SmtpHost { get; set; } = "smtp.gmail.com";
    public int SmtpPort { get; set; } = 587;
    /// <summary>For the emergency sheet.</summary>
    public string DriveAccount { get; set; } = "";
    public string PasswordWhere { get; set; } = "Windows Credential Manager on this PC (saved by Kopia) and your password manager";
    /// <summary>Upload limits in MB/s (0 = none): DayLimit from DayFrom:00 to DayTo:00, NightLimit otherwise.</summary>
    public double DayLimitMBps { get; set; }
    public double NightLimitMBps { get; set; }
    public int DayFrom { get; set; } = 8;
    public int DayTo { get; set; } = 23;
    /// <summary>The nightly backup waits (up to 4 h) while Windows reports a metered connection.</summary>
    public bool PauseOnMetered { get; set; } = true;
    public bool ShowTray { get; set; } = true;
    /// <summary>The user's profile folder, recorded by unelevated starts (see Paths.UserHome).</summary>
    public string UserHome { get; set; } = "";

    public double LimitNow()
    {
        int h = DateTime.Now.Hour;
        bool day = DayFrom <= DayTo ? h >= DayFrom && h < DayTo : h >= DayFrom || h < DayTo;
        return day ? DayLimitMBps : NightLimitMBps;
    }

    public static AppSettings Load()
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Paths.SettingsFile)) ?? new(); }
        catch { return new(); }
    }

    public void Save() => File.WriteAllText(Paths.SettingsFile,
        JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
}

public sealed record RunResult(int Code, string StdOut, string All)
{
    public bool Ok => Code == 0;
}

public static class Proc
{
    /// <summary>Runs a console program hidden (no terminal window), streaming each output line.</summary>
    public static async Task<RunResult> RunAsync(string file, IEnumerable<string> args,
        Action<string>? onLine = null, IDictionary<string, string>? env = null, CancellationToken ct = default)
    {
        var argList = args.ToList();
        if (Account.IsOtherThanUser)
        {
            // running as the Administrator-protection admin account (see Account): Kopia gets its repository password
            // from this account's own Credential Manager, and the user's own tools run as the user
            if (SameFile(file, Paths.Kopia) && argList.IndexOf("--config-file") is int ci and >= 0 && ci + 1 < argList.Count &&
                Account.PasswordTarget(argList[ci + 1]) is { } target && Secrets.Load(target) is { Length: > 0 } pw &&
                env?.ContainsKey("KOPIA_PASSWORD") != true)
                env = new Dictionary<string, string>(env ?? new Dictionary<string, string>()) { ["KOPIA_PASSWORD"] = pw };
            if (RunsAsUser(file, argList)) return await RunAsUserAsync(file, argList, onLine, env, ct);
        }

        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Paths.Root,
        };
        foreach (var a in argList) psi.ArgumentList.Add(a);
        if (env != null) foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;

        using var p = new Process { StartInfo = psi };
        p.Start();
        using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { } });
        return await Collect(p.StandardOutput, p.StandardError, async () => { await p.WaitForExitAsync(CancellationToken.None); return p.ExitCode; }, onLine, ct);
    }

    static bool SameFile(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Tools that only exist for the signed-in user: their WSL distro, winget and scoop.</summary>
    static bool RunsAsUser(string file, List<string> args)
    {
        var name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
        return name is "wsl" or "winget" ||
               (name is "pwsh" or "powershell" && args.Any(a => a.StartsWith("scoop ", StringComparison.OrdinalIgnoreCase)));
    }

    static async Task<RunResult> RunAsUserAsync(string file, List<string> args, Action<string>? onLine,
        IDictionary<string, string>? env, CancellationToken ct)
    {
        using var up = UserProcess.Start(file, args, env, Paths.Root);
        using var reg = ct.Register(up.Kill);
        return await Collect(new StreamReader(up.StandardOutput, Encoding.UTF8), new StreamReader(up.StandardError, Encoding.UTF8), up.WaitAsync, onLine, ct);
    }

    static async Task<RunResult> Collect(StreamReader outReader, StreamReader errReader, Func<Task<int>> exit,
        Action<string>? onLine, CancellationToken ct)
    {
        var all = new StringBuilder();
        var stdout = new StringBuilder();
        var gate = new object();
        // Kopia and rclone redraw their progress line with '\r', so lines are split on '\r' as well as '\n'.
        // A '\r'-terminated line is passed on with a leading '\r' so callers can tell a progress redraw from output.
        async Task Pump(StreamReader r, bool isOut)
        {
            var buf = new char[4096];
            var line = new StringBuilder();
            int n;
            while ((n = await r.ReadAsync(buf, 0, buf.Length)) > 0)
            {
                for (int i = 0; i < n; i++)
                {
                    char c = buf[i];
                    if (c is '\n' or '\r')
                    {
                        if (line.Length > 0)
                        {
                            var s = line.ToString(); line.Clear();
                            bool progress = c == '\r' && (i + 1 >= n || buf[i + 1] != '\n');
                            if (!progress)
                                lock (gate) { if (isOut) stdout.AppendLine(s); all.AppendLine(s); }
                            onLine?.Invoke(progress ? "\r" + s : s);
                        }
                    }
                    else line.Append(c);
                }
            }
            if (line.Length > 0)
            {
                var s = line.ToString();
                lock (gate) { if (isOut) stdout.AppendLine(s); all.AppendLine(s); }
                onLine?.Invoke(s);
            }
        }
        var code = exit();
        await Task.WhenAll(Pump(outReader, true), Pump(errReader, false), code);
        return new RunResult(ct.IsCancellationRequested ? -1 : code.Result, stdout.ToString(), all.ToString());
    }

    public static Task<RunResult> PwshAsync(string script, IEnumerable<string> args, Action<string>? onLine = null,
        IDictionary<string, string>? env = null, CancellationToken ct = default) =>
        RunAsync(Paths.Pwsh, new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Paths.Script(script) }.Concat(args),
            onLine, env, ct);

    public static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { }
    }

    /// <summary>Starts this app again elevated (UAC prompt) with the given arguments.</summary>
    public static bool RelaunchElevated(string args)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Paths.SelfExe, args) { UseShellExecute = true, Verb = "runas" });
            return true;
        }
        catch { return false; } // the user declined the UAC prompt
    }

    public static bool IsAdmin =>
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
}

public static class Theme
{
    /// <summary>Applies System, Light or Dark (WPF Fluent theme).</summary>
    public static void Apply(string? mode)
    {
#pragma warning disable WPF0001
        if (System.Windows.Application.Current is { } app)
            app.ThemeMode = mode switch
            {
                "Light" => System.Windows.ThemeMode.Light,
                "Dark" => System.Windows.ThemeMode.Dark,
                _ => System.Windows.ThemeMode.System,
            };
#pragma warning restore WPF0001
    }
}

public static class Fmt
{
    public static string Ago(DateTime? t)
    {
        if (t == null || t == DateTime.MinValue) return "never";
        var s = DateTime.Now - t.Value;
        if (s.TotalSeconds < 0) return "in " + Span(-s);
        return Span(s) + " ago";
    }

    public static string Span(TimeSpan s) =>
        s.TotalMinutes < 1 ? "moments" : s.TotalHours < 1 ? $"{(int)s.TotalMinutes} min" : s.TotalDays < 1 ? $"{(int)s.TotalHours} h {s.Minutes} min"
        : s.TotalDays < 60 ? $"{(int)s.TotalDays} day{((int)s.TotalDays == 1 ? "" : "s")}" : $"{(int)(s.TotalDays / 30)} months";

    /// <summary>"about 1 h 10 min", "about 25 min", "under a minute".</summary>
    public static string Left(TimeSpan t)
    {
        if (t.TotalMinutes < 1) return "under a minute";
        if (t.TotalHours < 1) return $"about {Math.Ceiling(t.TotalMinutes):0} min";
        var m = (int)Math.Round(t.TotalMinutes) % 60;
        return $"about {(int)(Math.Round(t.TotalMinutes) / 60)} h" + (m > 0 ? $" {m} min" : "");
    }

    /// <summary>Parses "1h20m5s", "4h59m", "2d3h" (Kopia and rclone style).</summary>
    public static TimeSpan? ParseDuration(string s)
    {
        var ms = System.Text.RegularExpressions.Regex.Matches(s, @"(\d+(?:\.\d+)?)([dhms])");
        if (ms.Count == 0) return null;
        double sec = 0;
        foreach (System.Text.RegularExpressions.Match m in ms)
            sec += double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) * m.Groups[2].Value switch { "d" => 86400, "h" => 3600, "m" => 60, _ => 1 };
        return TimeSpan.FromSeconds(sec);
    }

    public static string Size(long bytes)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.#} {u[i]}";
    }

    public static string When(DateTime? t)
    {
        if (t == null || t == DateTime.MinValue) return "never";
        var d = t.Value;
        var days = (DateTime.Today - d.Date).Days;
        var day = days switch { 0 => "today", 1 => "yesterday", -1 => "tomorrow", _ => d.ToString("ddd d MMM") };
        return $"{day}, {d:HH:mm}";
    }
}
