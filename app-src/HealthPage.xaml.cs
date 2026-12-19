using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace BackupApp;

public sealed record ReportView(string State, string Text)
{
    public string Glyph => State switch { ReportLine.Pass => "\uE73E", ReportLine.Fail => "\uEA39", ReportLine.Warn => "\uE7BA", _ => "\uE946" };
    public Brush Brush => (Brush)Application.Current.FindResource(State switch
    {
        ReportLine.Pass => "Good", ReportLine.Fail => "Bad", ReportLine.Warn => "Warn", _ => "Info",
    });
}

/// <param name="Action2Text">an optional second button, left of the first (e.g. "Open log" beside "Run again")</param>
public sealed record HealthCheck(string State, string Title, string Detail, string ActionText = "", Action? Act = null,
                                 string Action2Text = "", Action? Act2 = null)
{
    public string Glyph => State switch { "ok" => "\uE73E", "bad" => "\uEA39", "warn" => "\uE7BA", _ => "\uE946" };
    public Brush Brush => (Brush)Application.Current.FindResource(State switch { "ok" => "Good", "bad" => "Bad", "warn" => "Warn", _ => "Info" });
}

public partial class HealthPage : UserControl
{
    readonly DispatcherTimer watch = new() { Interval = TimeSpan.FromSeconds(3) };
    readonly Dictionary<string, DateTime> stamps = new();
    bool checking;

    public HealthPage()
    {
        InitializeComponent();
        var lvl = AppSettings.Load().TestLevel;
        LevelPick.SelectedItem = LevelPick.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == lvl) ?? LevelPick.Items[1];
        watch.Tick += (_, _) => ReloadResultsIfChanged();
        watch.Start();
        LoadResults();
    }

    // ================= test and dry-run results =================

    void ReloadResultsIfChanged()
    {
        bool changed = false;
        foreach (var f in new[] { Paths.LastTest("drive"), Paths.LastTest("ssd"), Paths.LastDryRun })
        {
            var t = File.Exists(f) ? File.GetLastWriteTime(f) : DateTime.MinValue;
            if (!stamps.TryGetValue(f, out var old) || old != t) { stamps[f] = t; changed = true; }
        }
        if (changed) { LoadResults(); if (IsVisible) _ = Check(); }
        bool running = Running("drive") || Running("ssd") || Running("dry");
        TestDriveBtn.IsEnabled = !Running("drive");
        TestSsdBtn.IsEnabled = !Running("ssd");
        DryRunBtn.IsEnabled = !Running("dry");
        if (running) Status.Text = "A test is running in its own window.";
    }

    static bool Running(string which)
    {
        var name = which switch { "drive" => "TestDrive", "ssd" => "TestSsd", "drill" => "Drill", _ => "DryRun" };
        try
        {
            using var m = Mutex.OpenExisting($@"Local\BackupApp.Check.{name}");
            return true;
        }
        catch { return false; }
    }

    sealed record Result(string Result_, DateTime? Finished, string Level, string Log, List<ReportView> Lines);

    static Result? Read(string file)
    {
        try
        {
            if (!File.Exists(file)) return null;
            using var j = JsonDocument.Parse(File.ReadAllText(file));
            var e = j.RootElement;
            var lines = e.TryGetProperty("report", out var r) && r.ValueKind == JsonValueKind.Array
                ? r.EnumerateArray().Select(x => new ReportView(x.GetProperty("state").GetString() ?? "info", x.GetProperty("text").GetString() ?? "")).ToList()
                : new List<ReportView>();
            return new Result(e.GetProperty("result").GetString() ?? "",
                e.TryGetProperty("finished", out var f) && DateTime.TryParse(f.GetString(), out var ft) ? ft : null,
                e.TryGetProperty("level", out var l) ? l.GetString() ?? "" : "",
                e.TryGetProperty("log", out var lg) ? lg.GetString() ?? "" : "", lines);
        }
        catch { return null; }
    }

    static string Summary(Result? r, string never) => r == null ? never
        : (r.Result_ == "ok" ? "Passed" : r.Result_ == "cancelled" ? "Cancelled" : "Problems found") +
          $" · {Fmt.When(r.Finished)}" + (r.Level.Length > 0 ? $" · {r.Level.ToLowerInvariant()} test" : "");

    void LoadResults()
    {
        var d = Read(Paths.LastTest("drive"));
        DriveTestWhen.Text = Summary(d, "Never tested");
        DriveReport.ItemsSource = d?.Lines;
        var s = Read(Paths.LastTest("ssd"));
        SsdTestWhen.Text = Summary(s, "Never tested");
        SsdReport.ItemsSource = s?.Lines;
        var dr = Read(Paths.LastDryRun);
        DryWhen.Text = dr == null ? "No dry run yet." : $"Last dry run {Fmt.When(dr.Finished)}" + (dr.Result_ == "ok" ? "" : $" ({dr.Result_})");
        DryReport.ItemsSource = dr?.Lines;
    }

    void LevelPick_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || LevelPick.SelectedItem is not ComboBoxItem i) return;
        var s = AppSettings.Load();
        s.TestLevel = (string)i.Tag;
        s.Save();
    }

    string Level => ((LevelPick.SelectedItem as ComboBoxItem)?.Tag as string ?? "Standard").ToLowerInvariant();

    public static void Launch(params string[] args)
    {
        // a plain (not elevated) window of its own; the app's mutex stops a second copy of the same test
        Process.Start(new ProcessStartInfo(Paths.SelfExe) { UseShellExecute = false, ArgumentList = { } }.With(args));
    }

    void TestDrive_Click(object sender, RoutedEventArgs e) { Launch("--test", "drive", "--level", Level); TestDriveBtn.IsEnabled = false; }

    void TestSsd_Click(object sender, RoutedEventArgs e)
    {
        if (Ssd.FindMarked() == null)
        {
            MessageBox.Show(Window.GetWindow(this), "Connect the backup SSD first.", "Test", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Launch("--test", "ssd", "--level", Level);
        TestSsdBtn.IsEnabled = false;
    }

    void DryRun_Click(object sender, RoutedEventArgs e) { Launch("--dry-run"); DryRunBtn.IsEnabled = false; }

    // ================= monthly reminder =================

    /// <summary>Days since the last Drive test and the last dry run (null = never).</summary>
    public static (double? test, double? dry) CheckAges()
    {
        static double? Age(string f) => Read(f)?.Finished is { } t ? (DateTime.Now - t).TotalDays : null;
        return (Age(Paths.LastTest("drive")), Age(Paths.LastDryRun));
    }

    public void ShowReminder()
    {
        var (test, dry) = CheckAges();
        string T(double? d, string what) => d == null ? $"{what} has never run" : d < 1 ? $"the last {what} was today" : $"the last {what} was {d:0} day{(d < 1.5 ? "" : "s")} ago";
        ReminderText.Text = $"Once a month, prove the backups can bring files back: {T(test, "test")}, and {T(dry, "dry run")}. " +
                            "This runs a Standard test of Google Drive (20–40 minutes) and a dry run, each in its own window." +
                            (Ssd.FindMarked() != null ? " The SSD is connected: test it too with its Test button." : "");
        Reminder.Visibility = Visibility.Visible;
    }

    void RunMonthly_Click(object sender, RoutedEventArgs e)
    {
        if (!Running("drive")) Launch("--test", "drive", "--level", "standard");
        if (!Running("dry")) Launch("--dry-run");
        if (!Running("drill")) Launch("--drill");
        Reminder.Visibility = Visibility.Collapsed;
    }

    void DismissReminder_Click(object sender, RoutedEventArgs e) => Reminder.Visibility = Visibility.Collapsed;

    // ================= checks =================

    void Check_Click(object sender, RoutedEventArgs e) => _ = Check();

    async Task RecheckLater()
    {
        await Task.Delay(2000);
        await Check();
        while (Running("drill")) await Task.Delay(5000);
        await Check();
    }

    bool maintaining;
    async void RunMaintenance()
    {
        if (maintaining) return;
        maintaining = true;
        try
        {
            using var act = new RunningTask("Cleaning up the Google Drive backup");
            var r = await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", Paths.DriveConfig, "maintenance", "run", "--full" },
                line => act.Update(null, line.Trim())); // no figures from Kopia: the estimate comes from earlier clean-ups
            if (r.Ok) act.Succeeded();
            else MessageBox.Show(r.All.Trim().Split('\n').LastOrDefault() ?? "failed", "Backup clean-up");
        }
        finally { maintaining = false; await Check(); }
    }

    public async Task Check()
    {
        if (checking) return;
        checking = true;
        CheckBtn.IsEnabled = false;
        Status.Text = "Checking…";
        try
        {
            var list = new List<HealthCheck>();
            var settings = AppSettings.Load();

            // nightly backup
            var last = LastRun.Load(Paths.LastRun);
            if (last?.Finished is not { } lf) list.Add(new("bad", "Nightly backup to Google Drive", "Has never finished."));
            else
            {
                var age = DateTime.Now - lf;
                string state = !last.Ok && !last.OnlyImagesFailed ? "bad" : age > TimeSpan.FromHours(50) ? "bad" : age > TimeSpan.FromHours(28) || last.OnlyImagesFailed ? "warn" : "ok";
                list.Add(new(state, "Nightly backup to Google Drive", $"Last finished {Fmt.When(lf)} ({Fmt.Ago(lf)}): {last.Plain}.",
                    "Open log", () => Proc.Open(last.Log)));
            }

            // schedule
            var (exists, enabled, next, _) = Schedule.Info();
            var paused = Schedule.PausedUntil;
            if (!exists) list.Add(new("bad", "Schedule", "The nightly task is missing. Repair it in Settings."));
            else if (!enabled) list.Add(new("bad", "Schedule", "The nightly task is turned off."));
            else if (paused != null) list.Add(new("warn", "Schedule", $"Backups are paused through {paused:ddd d MMM}.", "Resume now", () => { Schedule.PausedUntil = null; _ = Check(); }));
            else if (Schedule.SkipToday) list.Add(new("warn", "Schedule", $"Tonight is skipped. Next: {next:ddd d MMM, HH:mm}."));
            else list.Add(new("ok", "Schedule", $"Every night at {settings.Hour:00}:{settings.Minute:00}, with a {settings.CountdownSeconds}-second countdown. Next: {next:ddd d MMM, HH:mm}."));

            // Drive connection and space
            bool driveOk = await Kopia.IsConnected(Paths.DriveConfig);
            if (!driveOk) list.Add(new("bad", "Google Drive backup", "Cannot be opened (signed out, offline, or the password is not saved)."));
            else
            {
                try
                {
                    var about = await Proc.RunAsync(Paths.Rclone, new[] { "about", Paths.RcloneRemote + ":", "--json" });
                    using var j = JsonDocument.Parse(about.StdOut);
                    long total = j.RootElement.GetProperty("total").GetInt64(), used = j.RootElement.GetProperty("used").GetInt64();
                    double pct = 100.0 * used / total;
                    list.Add(new(pct > 95 ? "bad" : pct > 85 ? "warn" : "ok", "Google Drive space",
                        $"{Fmt.Size(total - used)} free of {Fmt.Size(total)} ({pct:0.#}% used)."));
                }
                catch { list.Add(new("warn", "Google Drive space", "Could not read the quota.")); }
            }

            // WSL
            bool hasUbuntu = HasDistro("Ubuntu");
            list.Add(hasUbuntu ? new("ok", "WSL", "Ubuntu is installed; its home and settings are backed up through WSL.")
                               : new("bad", "WSL", "Ubuntu was not found, so the WSL part cannot be backed up."));

            // the SSD
            var ssdRun = LastRun.Load(Paths.LastSsd);
            var drive = Ssd.FindMarked();
            string ssdWhere = drive == null ? "not connected" : $"connected as {drive.Name.TrimEnd('\\')}, {Fmt.Size(drive.AvailableFreeSpace)} free";
            if (ssdRun?.Finished is not { } sf)
                list.Add(new("warn", "Full copy on the external SSD", $"No full copy yet ({ssdWhere})."));
            else
            {
                var days = (DateTime.Now - sf).TotalDays;
                list.Add(new(!ssdRun.Ok ? "bad" : days > 45 ? "bad" : days > 21 ? "warn" : "ok", "Full copy on the external SSD",
                    $"Last {Fmt.When(sf)} ({Fmt.Ago(sf)}): {ssdRun.Plain}. Now {ssdWhere}."));
            }
            if (drive != null)
            {
                var letter = drive.Name[0];
                var speed = await Task.Run(() => UsbSpeed(letter));
                if (speed != null) list.Add(new(speed.Value.ok ? "ok" : "warn", "SSD connection", speed.Value.text));
            }

            // system image
            var veeam = await Task.Run(VeeamState);
            var (iw, isize, _) = Images.Latest();
            Action? openVeeam = File.Exists(Paths.VeeamManager) ? () => Proc.Open(Paths.VeeamManager) : null;
            if (veeam.running)
                list.Add(new("info", "System image (Veeam)", $"Veeam is writing an image now{(veeam.progress is { } pr ? $" ({pr}% done)" : "")}." +
                    (veeam.lastOk is { } lo ? $" The last finished image is from {Fmt.When(lo)}." : " It is the first image, so there is no finished one yet."), "Open Veeam", openVeeam));
            else if (veeam.lastOk is { } ok2)
            {
                var days = (DateTime.Now - ok2).TotalDays;
                list.Add(new(days > 45 ? "bad" : days > 21 ? "warn" : "ok", "System image (Veeam)",
                    $"Last finished {Fmt.When(ok2)} ({Fmt.Ago(ok2)}){(iw != null ? $", {Fmt.Size(isize)} on the SSD" : "")}.", "Open Veeam", openVeeam));
            }
            else list.Add(new("warn", "System image (Veeam)", "No finished image yet.", "Open Veeam", openVeeam));
            var up = await Task.Run(ImageUpload.Status);
            if (up is { Running: true })
                list.Add(new("info", "Copying the system image to Google Drive",
                    up.Percent is { } upct ? $"{upct}% ({up.Done} of {up.Total}) at {up.Speed}" + (up.Left is { } ul ? $", {Fmt.Left(ul)} left." : ".") : "Starting.",
                    "Open log", () => Proc.Open(up.Log)));
            else if (up is { Waiting: true })
                list.Add(new("info", "Copying the system image to Google Drive", "Waiting to start (after Veeam finishes).", "Open log", () => Proc.Open(up.Log)));

            // recovery media
            var rm = RecoveryMedia.Load();
            var sticks = await Task.Run(RecoveryMedia.FindSticks);
            // a stick with Veeam's own answer file is certainly Veeam's recovery media: record it without asking
            // (only when none is on record: an outdated record may be this same old stick, which must still be remade)
            if (rm == null && sticks.FirstOrDefault(RecoveryMedia.IsVeeam) is { } veeamStick)
            {
                RecoveryMedia.Record(veeamStick);
                rm = RecoveryMedia.Load();
            }
            var legacy = Path.Combine(Paths.Root, "recovery-media.txt");
            Action makeMedia = () =>
            {
                var exe = @"C:\Program Files\Veeam\Endpoint Backup\Veeam.Endpoint.RecoveryMedia.exe";
                try { Process.Start(new ProcessStartInfo(File.Exists(exe) ? exe : @"C:\Program Files\Veeam\Endpoint Backup\Veeam.EndPoint.Manager.exe") { UseShellExecute = true }); }
                catch (Exception x) { MessageBox.Show(x.Message, "Backup"); }
            };
            if (rm != null && RecoveryMedia.Outdated(rm))
                list.Add(new("warn", "Recovery USB stick", $"Made {rm.Made:d MMM yyyy} on Windows build {rm.WindowsBuild}; this PC is now on {RecoveryMedia.WindowsBuild()}. " +
                    "After a big Windows update, make a new one so its drivers match.", "Create recovery media", makeMedia));
            else if (rm != null)
                list.Add(new("ok", "Recovery USB stick", $"Made {rm.Made:d MMM yyyy} ({rm.Label}), Windows build {rm.WindowsBuild}. Keep it with the SSD."));
            else if (sticks.Count > 0)
                list.Add(new("warn", "Recovery USB stick", $"A bootable recovery stick is plugged in: {sticks[0].VolumeLabel} ({sticks[0].Name.TrimEnd('\\')}). If it is the one Veeam made, confirm it.",
                    "This is it", () => { RecoveryMedia.Record(sticks[0]); _ = Check(); }));
            else if (File.Exists(legacy))
                list.Add(new("info", "Recovery USB stick", $"You marked it as made on {File.ReadAllText(legacy).Trim()}. Plug it in once so the app can check it and remember its Windows build.",
                    "Check again", () => _ = Check()));
            else
                list.Add(new("warn", "Recovery USB stick", "Not made yet. Without it you cannot restore the system image when Windows does not start. " +
                    "In Veeam: Create Recovery Media › USB stick (8 GB or more). Then plug it in and press Check again.", "Create recovery media", makeMedia));

            // Kopia maintenance (clean-up of the backup itself)
            var mi = await KopiaX.Maintenance(Paths.DriveConfig);
            if (mi == null)
                list.Add(new("warn", "Backup clean-up", "Could not read Kopia's maintenance status for Google Drive."));
            else if (mi.LastFull is not { } mf)
                list.Add(new("info", "Backup clean-up", $"No full clean-up yet. Kopia runs it by itself after a backup once it is due ({Fmt.When(mi.NextFull)})."));
            else if (mi.LastFullOk == false)
                list.Add(new("bad", "Backup clean-up", $"The last full clean-up ({Fmt.When(mf)}) failed. Old data is not being removed, so the backup keeps growing.",
                    "Run it now", () => RunMaintenance()));
            else if ((DateTime.Now - mf).TotalDays > 3)
                list.Add(new("warn", "Backup clean-up", $"The last full clean-up was {Fmt.Ago(mf)}. It normally runs daily after the backup.",
                    "Run it now", () => RunMaintenance()));
            else
                list.Add(new("ok", "Backup clean-up", $"Last full clean-up {Fmt.When(mf)}; the next is due {Fmt.When(mi.NextFull)}. It removes data no version needs any more."));

            // project restore drill
            var drill = Drill.Load();
            if (Running("drill"))
                list.Add(new("info", "Project restore drill", "Running now: restoring a git project to a temporary folder."));
            else if (drill == null)
                list.Add(new("warn", "Project restore drill", "Never run. It restores one random git project from the Drive backup to a temporary folder, checks it with git fsck, and removes it again.",
                    "Run the drill", () => { Launch("--drill"); _ = RecheckLater(); }));
            else
                list.Add(new(!drill.Ok ? "bad" : (DateTime.Now - drill.Finished).TotalDays > 35 ? "warn" : "ok", "Project restore drill",
                    $"{Fmt.When(drill.Finished)}: {drill.Summary}.",
                    "Run again", () => { Launch("--drill"); _ = RecheckLater(); },
                    !string.IsNullOrEmpty(drill.Log) ? "Open log" : "", !string.IsNullOrEmpty(drill.Log) ? () => Proc.Open(drill.Log) : null));

            // tests
            var t = Read(Paths.LastTest("drive"));
            if (t?.Finished is not { } tf) list.Add(new("warn", "Backup test", "The Drive backup was never tested. Run a test above."));
            else list.Add(new(t.Result_ != "ok" ? "bad" : (DateTime.Now - tf).TotalDays > 35 ? "warn" : "ok", "Backup test",
                $"Last Drive test {Fmt.When(tf)}: {(t.Result_ == "ok" ? "passed" : t.Result_)}."));

            // dry run
            var dr = Read(Paths.LastDryRun);
            if (dr?.Finished is not { } df) list.Add(new("warn", "Dry run", "No dry run yet. Run one above to see what a backup would take."));
            else list.Add(new(dr.Result_ != "ok" ? "warn" : (DateTime.Now - df).TotalDays > 35 ? "warn" : "ok", "Dry run",
                $"Last dry run {Fmt.When(df)}: {(dr.Result_ == "ok" ? "fine" : dr.Result_)}."));

            // local disks
            foreach (var letter in new[] { 'C', 'D', 'E' })
            {
                try
                {
                    var di = new DriveInfo(letter + ":\\");
                    if (!di.IsReady) continue;
                    double free = 100.0 * di.AvailableFreeSpace / di.TotalSize;
                    if (free < 10) list.Add(new(free < 5 ? "bad" : "warn", $"Disk {letter}:", $"Only {Fmt.Size(di.AvailableFreeSpace)} free ({free:0}%). Kopia needs room for its cache and shadow copies."));
                }
                catch { }
            }

            // restore kit
            var kit = Path.Combine(Paths.Root, "RESTORE.md");
            list.Add(File.Exists(kit) ? new("ok", "Restore instructions", "RESTORE.md is in E:\\Backup and copied to the SSD with every full copy.", "Open", () => Proc.Open(kit))
                                      : new("warn", "Restore instructions", "RESTORE.md is missing."));

            Checks.ItemsSource = list.OrderBy(c => c.State switch { "bad" => 0, "warn" => 1, "info" => 2, _ => 3 }).ToList();
            int ok = list.Count(c => c.State == "ok"), bad = list.Count(c => c.State == "bad"), warn = list.Count(c => c.State == "warn");
            double score = (ok + 0.5 * warn + list.Count(c => c.State == "info")) / Math.Max(1, list.Count);
            Score.Set(score, (Brush)FindResource(bad > 0 ? "Bad" : warn > 0 ? "Warn" : "Good"), $"{score * 100:0}", "score");
            ScoreTitle.Text = bad > 0 ? $"{bad} problem{(bad == 1 ? "" : "s")} to fix" : warn > 0 ? $"Protected, {warn} thing{(warn == 1 ? "" : "s")} to look at" : "Everything is protected";
            ScoreSub.Text = $"{ok} of {list.Count} checks fine";
            Status.Text = $"Checked {DateTime.Now:HH:mm}";
        }
        finally { checking = false; CheckBtn.IsEnabled = true; }
    }

    void CheckAction2_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is HealthCheck c) c.Act2?.Invoke();
    }

    void CheckAction_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is HealthCheck c) c.Act?.Invoke();
    }

    static bool HasDistro(string name)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
            return k != null && k.GetSubKeyNames().Any(n =>
            {
                using var d = k.OpenSubKey(n);
                return string.Equals(d?.GetValue("DistributionName") as string, name, StringComparison.OrdinalIgnoreCase);
            });
        }
        catch { return false; }
    }

    static (bool running, int? progress, DateTime? lastOk) VeeamState()
    {
        var v = Veeam.Status();
        return (v.Running, v.Percent, v.LastOk);
    }

    /// <summary>The USB link speed of the disk that holds this drive letter.</summary>
    static (bool ok, string text)? UsbSpeed(char letter)
    {
        try
        {
            var psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -Command \"$d=Get-Disk -Number (Get-Partition -DriveLetter " + letter + " -EA Stop).DiskNumber; $x=$d.Path.Substring(4).Split('#'); " +
                "$id=($x[0]+'\\'+$x[1]+'\\'+$x[2]).ToUpper(); $par=(Get-PnpDeviceProperty -InstanceId $id -KeyName DEVPKEY_Device_Parent).Data; " +
                "(Get-PnpDeviceProperty -InstanceId $par -KeyName DEVPKEY_Device_LocationPaths).Data -join '|'\"")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            var path = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(15000);
            if (path.Length == 0) return null;
            if (path.Contains("#ACPI(SS"))
                return (true, "Fast USB 3 link (SuperSpeed).");
            if (path.Contains("#ACPI(HS"))
                return (false, "Running over a slow USB 2 link (about 35 MB/s): a full copy takes many hours. Use the USB 3 cable.");
            return null;
        }
        catch { return null; }
    }
}

static class PsiExt
{
    public static ProcessStartInfo With(this ProcessStartInfo p, IEnumerable<string> args) { foreach (var a in args) p.ArgumentList.Add(a); return p; }
}
