using System.IO;
using System.Windows;

namespace BackupApp;

/// <summary>
/// Backup.exe                         the dashboard
/// Backup.exe --run drive --scheduled the 02:00 task: countdown (skippable), then the Google Drive backup
/// Backup.exe --run drive             a Google Drive backup now, no countdown
/// Backup.exe --run ssd               the full backup to the external SSD
/// Backup.exe --test drive|ssd [--level quick|standard|thorough]   test a backup end to end
/// Backup.exe --dry-run               what a backup would include, without writing anything
/// Backup.exe --watchdog            daily check: e-mails when something needs attention
/// Backup.exe --drill               restore one random git project to a temporary folder and check it with git
/// Backup.exe --monthly-check       monthly task: opens Health with a reminder, unless a test and a dry run ran in the last 25 days
/// add --headless to a test or dry run to run it without a window (result in last-test-*.json / last-dryrun.json)
/// </summary>
public partial class App : Application
{
    public static string RunNowFlag => Path.Combine(Paths.Root, "run-now.flag");
    Mutex? runLock;
    EventWaitHandle? showSignal;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, x) =>
        {
            File.AppendAllText(Path.Combine(Paths.Logs, "app-errors.log"), $"{DateTime.Now:s} {x.Exception}\n");
            MessageBox.Show(x.Exception.Message, "Backup", MessageBoxButton.OK, MessageBoxImage.Error);
            x.Handled = true;
        };
        Directory.CreateDirectory(Paths.Logs);
        Account.RecordUserHome(); // before anything reads Paths (see Paths.UserHome)
        Theme.Apply(AppSettings.Load().Theme);

        var a = e.Args.Select(s => s.ToLowerInvariant()).ToList();
        string? After(string flag) { int i = a.IndexOf(flag); return i >= 0 && i + 1 < a.Count ? a[i + 1] : null; }
        bool headless = a.Contains("--headless");

        if (a.Contains("--setup-elevated"))
        {
            var sw = new ElevatedSetupWindow();
            sw.Closed += (_, _) => Shutdown();
            sw.Show();
            return;
        }
        if (After("--check-elevated") is { } checkFile)
        {
            // what an elevated run can reach, for diagnosis; writes no secrets, only whether each one is there
            var report = Task.Run(async () =>
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"account: {Environment.UserName} · other than the user: {Account.IsOtherThanUser} · admin protection: {Account.AdminProtectionOn}");
                sb.AppendLine($"user home: {Paths.UserHome} · drive config: {File.Exists(Paths.DriveConfig)} · kopia: {File.Exists(Paths.Kopia)} · rclone: {File.Exists(Paths.Rclone)}");
                sb.AppendLine($"saved here: drive {Secrets.Load(Account.DriveTarget) is { Length: > 0 }} · ssd {Secrets.Load(Account.SsdTarget) is { Length: > 0 }} · e-mail {Secrets.Load(Mailer.CredTarget) is { Length: > 0 }}");
                async Task Try(string label, Func<Task<RunResult>> f)
                {
                    try { var r = await f(); sb.AppendLine($"{label}: exit {r.Code} · {r.All.Trim().Split('\n').LastOrDefault()?.Trim()}"); }
                    catch (Exception x) { sb.AppendLine($"{label}: {x.Message}"); }
                }
                await Try("wsl whoami", () => Proc.RunAsync("wsl.exe", new[] { "-d", "Ubuntu", "-u", "root", "-e", "sh", "-c", "echo $(whoami) on $(hostname)" }));
                await Try("winget", () => Proc.RunAsync("winget", new[] { "--version" }));
                await Try("scoop", () => Proc.RunAsync(Paths.Pwsh, new[] { "-NoProfile", "-Command", "scoop --version" }));
                await Try("kopia drive status", () => Proc.RunAsync(Paths.Kopia, new[] { "--config-file", Paths.DriveConfig, "repository", "status" }));
                return sb.ToString();
            }).Result;
            File.WriteAllText(checkFile, report);
            Shutdown();
            return;
        }

        if (After("--run") is { } run)
        {
            _ = Worker(run == "ssd" ? RunKind.Ssd : RunKind.Drive, a.Contains("--scheduled"));
            return;
        }
        if (After("--test") is { } target)
        {
            var level = Enum.TryParse<TestLevel>(After("--level") ?? "standard", true, out var l) ? l : TestLevel.Standard;
            _ = Checker(target == "ssd" ? RunKind.TestSsd : RunKind.TestDrive, level, headless);
            return;
        }
        if (a.Contains("--dry-run"))
        {
            _ = Checker(RunKind.DryRun, TestLevel.Standard, headless);
            return;
        }

        if (a.Contains("--watchdog"))
        {
            _ = Task.Run(Watchdog.Run).ContinueWith(_ => Dispatcher.Invoke(() => Shutdown(0)));
            return;
        }
        if (a.Contains("--drill"))
        {
            _ = DrillRun();
            return;
        }
        if (After("--status") is { } statusFile)
        {
            var diag = Task.Run(async () =>
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"{Veeam.Status()}\n{ImageUpload.Status()}");
                sb.AppendLine($"{await KopiaX.Maintenance(Paths.DriveConfig)}");
                var snaps = (await Kopia.Snapshots(Paths.DriveConfig)).Where(x => x.SourcePath == @"D:\").OrderByDescending(x => x.Start).Take(2).ToList();
                if (snaps.Count == 2)
                {
                    var (items, stats) = await KopiaX.Diff(Paths.DriveConfig, snaps[1].RootObj, snaps[0].RootObj, 200);
                    sb.AppendLine($"D:\\ {snaps[1].When} -> {snaps[0].When}: {stats} ({items.Count} items)");
                    foreach (var i in items.Take(8)) sb.AppendLine($"   {i.KindText} {i.Path} {i.SizeText} {i.Info}");
                }
                sb.AppendLine("sticks: " + string.Join(", ", RecoveryMedia.FindSticks().Select(d => d.Name)) + " · metered: " + Net.IsMetered() + " · build " + RecoveryMedia.WindowsBuild());
                sb.AppendLine("problems: " + string.Join(" | ", await Watchdog.Problems()));
                return sb.ToString();
            }).Result;
            File.WriteAllText(statusFile, diag);
            Shutdown();
            return;
        }
        if (After("--selftest") is { } outDir)
        {
            _ = SelfTest.Run(outDir, e.Args.SkipWhile(x => !x.Equals("--paths", StringComparison.OrdinalIgnoreCase)).Skip(1).ToList());
            return;
        }

        if (a.Contains("--monthly-check"))
        {
            var (test, dry) = HealthPage.CheckAges();
            if (test is < 25 && dry is < 25) { Shutdown(); return; }
        }

        // One window only: a second start (Start menu) brings the running one back from the notification area.
        showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\BackupApp.Show", out bool first);
        if (!first) { showSignal.Set(); Shutdown(0); return; }
        var w = new MainWindow();
        w.Closed += (_, _) => Shutdown();
        new Thread(() => { while (showSignal.WaitOne()) w.Dispatcher.Invoke(w.ShowFromTray); }) { IsBackground = true }.Start();
        w.Show();
        if (a.Contains("--monthly-check")) w.ShowMonthlyCheck();
    }

    /// <summary>Project restore drill: restores one random git project to a temporary folder and checks it with git.</summary>
    async Task DrillRun()
    {
        var lk = new Mutex(true, @"Local\BackupApp.Check.Drill", out bool mine);
        if (!mine) { Shutdown(0); return; }
        var logFile = Path.Combine(Paths.Logs, $"drill-{DateTime.Now:yyyyMMdd-HHmm}.log");
        bool ok = false;
        // no history key: a drill's length depends on the project it picks; its phases and Kopia give the progress
        using (var act = new RunningTask("Project restore drill", key: null))
        using (var w = new StreamWriter(logFile, true) { AutoFlush = true })
        {
            try
            {
                ok = await Drill.Run(l => w.WriteLine($"{DateTime.Now:HH:mm:ss} {l}"),
                    progress: (p, left, text) => act.Update(p, text, left));
            }
            catch (Exception x) { w.WriteLine("ERROR " + x.Message); }
        }
        if (Drill.Load() is { } r) File.WriteAllText(Drill.ResultFile, System.Text.Json.JsonSerializer.Serialize(r with { Log = logFile }));
        lk.ReleaseMutex();
        Shutdown(ok ? 0 : 1);
    }

    /// <summary>A test or dry run: its own lock, so it can run beside a backup.</summary>
    async Task Checker(RunKind kind, TestLevel level, bool headless)
    {
        var lk = new Mutex(true, @"Local\BackupApp.Check." + kind, out bool mine);
        if (!mine)
        {
            if (!headless) MessageBox.Show("This test is already running.", "Backup", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }
        var runner = new Runner(kind, level);
        bool ok;
        if (headless) ok = await Task.Run(() => runner.RunAsync(CancellationToken.None));
        else
        {
            var win = new RunWindow(runner, closeWhenDone: false);
            win.Show();
            ok = await win.Start();
            if (win.IsVisible) { win.Closed += (_, _) => Shutdown(ok ? 0 : 1); return; }
        }
        lk.ReleaseMutex();
        Shutdown(ok ? 0 : 1);
    }

    /// <summary>
    /// Hands over to Windows Upgrader (E:\windows_upgrader) at the end of every nightly run, whatever its result: it reads
    /// last-run.json itself and skips the updates unless tonight's backup is good. Its task runs without administrator rights,
    /// which a process started directly from here would inherit.
    /// </summary>
    static void StartUpdates()
    {
        var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe", @"/Run /TN \WindowsUpgrader\Nightly")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        using var p = System.Diagnostics.Process.Start(psi)!;
        var error = p.StandardError.ReadToEnd().Trim();
        p.WaitForExit();
        if (p.ExitCode != 0) File.AppendAllText(Path.Combine(Paths.Logs, "skipped.log"), $"{DateTime.Now:s} updates not started: {error}\n");
    }

    async Task Worker(RunKind kind, bool scheduled)
    {
        // Backups need administrator rights for Windows shadow copies (consistent copies of open, locked files).
        // The 02:00 task already has them; anything else relaunches itself elevated (UAC prompt) instead of running without.
        if (!Proc.IsAdmin)
        {
            var args = $"--run {(kind == RunKind.Ssd ? "ssd" : "drive")}" + (scheduled ? " --scheduled" : "");
            if (!Proc.RelaunchElevated(args) && !scheduled)
                MessageBox.Show("The backup did not start: it needs administrator rights to copy open files safely (Windows shadow copies).",
                    "Backup", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(0);
            return;
        }
        runLock = new Mutex(true, @"Local\BackupApp.Run", out bool mine);
        if (!mine)
        {
            if (!scheduled) MessageBox.Show("A backup is already running.", "Backup", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        if (scheduled)
        {
            bool runNow = File.Exists(RunNowFlag);
            if (runNow) File.Delete(RunNowFlag);
            else
            {
                if (Schedule.PausedUntil is { } until)
                {
                    File.AppendAllText(Path.Combine(Paths.Logs, "skipped.log"), $"{DateTime.Now:s} skipped (paused until {until:yyyy-MM-dd})\n");
                    StartUpdates();
                    Shutdown(0);
                    return;
                }
                if (File.Exists(Paths.SkipFile) && File.ReadAllText(Paths.SkipFile).Trim() == DateTime.Today.ToString("yyyy-MM-dd"))
                {
                    File.Delete(Paths.SkipFile);
                    File.AppendAllText(Path.Combine(Paths.Logs, "skipped.log"), $"{DateTime.Now:s} skipped (set in the app)\n");
                    StartUpdates();
                    Shutdown(0);
                    return;
                }
                var settings = AppSettings.Load();
                var cd = new CountdownWindow(settings.CountdownSeconds, LastRun.Load(Paths.LastRun));
                if (cd.ShowDialog() != true)
                {
                    File.WriteAllText(Paths.LastRun, System.Text.Json.JsonSerializer.Serialize(
                        new { result = "cancelled", finished = DateTime.Now.ToString("s"), log = "" }));
                    StartUpdates();
                    Shutdown(0);
                    return;
                }
            }
        }

        var runner = new Runner(kind) { Scheduled = scheduled };
        var win = new RunWindow(runner, closeWhenDone: scheduled);
        win.Show();
        bool ok = await win.Start();
        runLock.ReleaseMutex();
        if (scheduled)
        {
            try { await Watchdog.Run(); } catch { }
            StartUpdates();
        }
        if (win.IsVisible) win.Closed += (_, _) => Shutdown(ok ? 0 : 1);
        else Shutdown(ok ? 0 : 1);
    }
}
