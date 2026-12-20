using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;

namespace BackupApp;

public sealed record Entry(string Name, bool IsDir, long Size, string Modified)
{
    public string Glyph => IsDir ? "\uE8B7" : "\uE8A5";
    public string SizeText => IsDir ? "" : Fmt.Size(Size);
}

public sealed record LogItem(string Path, string Title, string Sub, Brush Dot, string Kind = "", bool Problem = false);

public partial class MainWindow : Window
{
    readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(1.5) };
    readonly DispatcherTimer imagePoll = new() { Interval = TimeSpan.FromSeconds(15) };
    bool imagePolling;
    bool wasRunning;
    bool driveConnected;
    List<Snap> allSnaps = new();
    Snap? snap;
    readonly List<string> path = new();
    static readonly Regex LsLine = new(@"^(\S+)\s+(\d+)\s+(\S+ \S+ \S+)\s+(\S+)\s+(.+)$", RegexOptions.Compiled);

    Brush B(string key) => (Brush)FindResource(key);

    public MainWindow()
    {
        InitializeComponent();
        // the largest frame of the icon (256 px), scaled down: sharp at any display scaling
        Logo.Source = System.Windows.Media.Imaging.BitmapDecoder.Create(new Uri("pack://application:,,,/backup.ico"),
            System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad)
            .Frames.MaxBy(f => f.PixelWidth);
        for (int h = 0; h < 24; h++) HourPick.Items.Add(h.ToString("00"));
        foreach (var m in new[] { 0, 15, 30, 45 }) MinPick.Items.Add(m.ToString("00"));
        foreach (var s in new[] { 10, 30, 60, 120 }) CountPick.Items.Add($"{s} seconds");
        AdminNote.Text = $"Version {typeof(App).Assembly.GetName().Version?.ToString(3)} · {Paths.Root}";
        Nav.SelectedIndex = 0;
        poll.Tick += (_, _) => Poll();
        imagePoll.Tick += async (_, _) => await PollImages();
        Loaded += async (_, _) => { Poll(); await RefreshAll(); poll.Start(); await PollImages(); imagePoll.Start(); };
        Activated += async (_, _) => { if (IsLoaded) await RefreshOverview(); };
        PreviewKeyDown += Window_PreviewKeyDown;
        SetupTray();
        StateChanged += (_, _) => MinimizeToTray();
        Closed += (_, _) => CleanUpOnExit();
        Closing += (_, e) =>
        {
            if (HideInsteadOfClosing()) { e.Cancel = true; Hide(); return; }
            if (!ExclusionsPage.IsDirty) return;
            var r = MessageBox.Show(this, "The exclusion rules have changes that are not saved. Save them?", "Backup",
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel || (r == MessageBoxResult.Yes && !ExclusionsPage.Save())) e.Cancel = true;
        };
    }

    void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var mods = System.Windows.Input.Keyboard.Modifiers;
        if (mods == System.Windows.Input.ModifierKeys.Control && e.Key is >= System.Windows.Input.Key.D1 and <= System.Windows.Input.Key.D8)
        {
            int i = e.Key - System.Windows.Input.Key.D1;
            if (i < Nav.Items.Count) Nav.SelectedIndex = i;
            e.Handled = true;
        }
        else if (mods == System.Windows.Input.ModifierKeys.Control && e.Key == System.Windows.Input.Key.S && ExclusionsPage.IsVisible)
        {
            ExclusionsPage.Save();
            e.Handled = true;
        }
        else if (e.Key == System.Windows.Input.Key.F5 && Nav.SelectedItem is ListBoxItem it)
        {
            _ = (string)it.Tag switch
            {
                "Overview" => RefreshOverview(),
                "HealthPage" => HealthPage.Check(),
                "Restore" => LoadSnaps(),
                "InsightsPage" => InsightsPage.Reload(),
                "SsdPage" => RefreshSsd(),
                "Activity" => Task.Run(() => Dispatcher.Invoke(LoadLogs)),
                "SettingsPage" => RefreshSettings(),
                _ => Task.CompletedTask,
            };
            e.Handled = true;
        }
    }

    // ================= navigation =================
    void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedItem is not ListBoxItem item) return;
        foreach (var name in new[] { "Overview", "HealthPage", "Restore", "InsightsPage", "SsdPage", "ExclusionsPage", "Activity", "SettingsPage" })
            ((FrameworkElement)FindName(name)).Visibility = (string)item.Tag == name ? Visibility.Visible : Visibility.Collapsed;
        _ = (string)item.Tag switch
        {
            "Restore" when allSnaps.Count == 0 => LoadSnaps(),
            "SsdPage" => RefreshSsd(),
            "HealthPage" => HealthPage.Check(),
            "InsightsPage" => InsightsPage.EnsureLoaded(),
            "Activity" => Task.Run(() => Dispatcher.Invoke(LoadLogs)),
            "SettingsPage" => RefreshSettings(),
            _ => Task.CompletedTask,
        };
    }

    public void ShowMonthlyCheck()
    {
        Go("HealthPage");
        HealthPage.ShowReminder();
        Activate();
    }

    void Go(string tag) => Nav.SelectedItem = Nav.Items.Cast<ListBoxItem>().First(i => (string)i.Tag == tag);

    async Task RefreshAll()
    {
        await RefreshOverview();
        await RefreshSettings();
    }

    // ================= live progress =================
    void Poll()
    {
        var p = Progress.Load();
        bool running = p != null;
        BackupNow.IsEnabled = SsdGo.IsEnabled = SsdRun.IsEnabled = !running;
        if (p != null)
        {
            RunBanner.Visibility = Visibility.Visible;
            RunHead.Text = $"Backing up to {Runner.Place(p.Kind)}: step {p.StepIndex + 1} of {p.StepCount}, {p.Step}";
            double pct = Math.Clamp(p.Overall, 0, 100);
            RunBarDone.Width = new GridLength(pct, GridUnitType.Star);
            RunBarLeft.Width = new GridLength(100 - pct, GridUnitType.Star);
            RunPct.Text = $"{p.Overall:0}%";
            RunEta.Text = p.EtaText;
            RunEta.Visibility = p.EtaText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            RunDetail.Text = p.Detail;
            Taskbar.ProgressState = TaskbarItemProgressState.Normal;
            Taskbar.ProgressValue = p.Overall / 100;
            SetTrayProgress(p.Overall);
            SetTrayText($"Backup to {p.Kind}: {p.Overall:0}%" + (p.Eta is { } eta ? $", done around {eta:HH:mm}" : ""));
        }
        else
        {
            Taskbar.ProgressState = TaskbarItemProgressState.None;
            if (wasRunning) _ = RefreshAll();
            // no backup run: the tray and banner show the other long tasks (tests, dry runs, the drill, clean-up,
            // restores) and the separate upload of the system images to Drive
            var acts = RunningTask.All();
            ShowActivityBanner(acts);
            var lines = acts.Select(x => x.Title + (x.Percent is { } xp ? $": {xp:0}%" : "") +
                                         (x.DoneAt is { } xd ? $", done around {xd:HH:mm}" : "")).ToList();
            bool uploading = lastUpload is { Running: true };
            if (lastUpload is { Running: true } u)
                lines.Add("Copying the system image to Drive" + (u.Percent is { } up ? $": {up}%" : "") +
                          (u.Left is { } ul ? $", done around {DateTime.Now + ul:HH:mm}" : ""));
            if (lines.Count > 0)
            {
                // the ring follows the first task that knows its percentage; with none, it spins
                double? ring = acts.FirstOrDefault(x => x.Percent != null)?.Percent ?? (uploading ? lastUpload!.Percent ?? 0 : null);
                if (ring is { } rp) SetTrayProgress(rp); else SetTrayBusy();
                SetTrayText(string.Join("\n", lines));
            }
            else
            {
                if (wasRunning || wasBusy) { SetTrayText(""); if (!wasRunning) _ = RefreshOverview(); }
                SetTrayProgress(null);
            }
            if (wasUploading && !uploading) _ = RefreshOverview();
            wasUploading = uploading;
            wasBusy = lines.Count > 0;
        }
        wasRunning = running;
    }

    UploadStatus? lastUpload;
    bool wasUploading, wasBusy;

    /// <summary>The banner for a task other than a backup: the oldest one, with how many others run beside it.</summary>
    void ShowActivityBanner(List<RunningTask.State> acts)
    {
        if (acts.FirstOrDefault() is not { } a) { RunBanner.Visibility = Visibility.Collapsed; return; }
        RunBanner.Visibility = Visibility.Visible;
        RunHead.Text = a.Title + (acts.Count > 1 ? $" (and {acts.Count - 1} more task{(acts.Count > 2 ? "s" : "")})" : "");
        double pct = Math.Clamp(a.Percent ?? 0, 0, 100);
        RunBarDone.Width = new GridLength(pct, GridUnitType.Star);
        RunBarLeft.Width = new GridLength(100 - pct, GridUnitType.Star);
        RunPct.Text = a.Percent is { } ap ? $"{ap:0}%" : "";
        RunEta.Text = a.Eta;
        RunEta.Visibility = a.Eta.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RunDetail.Text = a.Detail;
    }

    /// <summary>Veeam's image and its upload to Drive: progress and time left on the System image card.</summary>
    async Task PollImages()
    {
        if (imagePolling) return;
        imagePolling = true;
        try
        {
            var (v, u) = await Task.Run(() => (Veeam.Status(), ImageUpload.Status()));
            lastUpload = u;
            VeeamLive.Visibility = v.Running ? Visibility.Visible : Visibility.Collapsed;
            if (v.Running)
            {
                VeeamBar.Value = v.Percent ?? 0;
                VeeamBar.IsIndeterminate = v.Percent == null;
                VeeamPct.Text = v.Percent is { } p ? $"{p}%" : "";
                VeeamText.Text = (v.Left is { } l ? $"{Fmt.Left(l)} left · done around {DateTime.Now + l:HH:mm}" : "estimating…") +
                                 (v.Started is { } st ? $" · running since {st:HH:mm}" : "");
            }
            if (v.LastOk is { } ok) ImgLast.Text = $"{Fmt.When(ok)} ({Fmt.Ago(ok)})";
            else if (v.Running) ImgLast.Text = "none finished yet (the first one is being written)";

            bool showUp = u != null && (u.Running || u.Waiting);
            UploadLive.Visibility = showUp ? Visibility.Visible : Visibility.Collapsed;
            if (showUp)
            {
                if (u!.Running && u.Percent is { } up)
                {
                    UploadHead.Text = "Copying to Google Drive";
                    UploadBar.IsIndeterminate = false; UploadBar.Value = up; UploadPct.Text = $"{up}%";
                    UploadText.Text = $"{u.Done} of {u.Total} at {u.Speed}" +
                                      (u.Left is { } ul ? $" · {Fmt.Left(ul)} left · done around {DateTime.Now + ul:HH:mm}" : "");
                }
                else if (u.Running)
                {
                    UploadHead.Text = "Copying to Google Drive";
                    UploadBar.IsIndeterminate = true; UploadPct.Text = ""; UploadText.Text = "starting…";
                }
                else
                {
                    UploadHead.Text = "Copy to Google Drive: waiting";
                    UploadBar.IsIndeterminate = false; UploadBar.Value = 0; UploadPct.Text = "";
                    var m = Regex.Match(u.LastLine, @"waiting for (\d{4}-\d\d-\d\d \d\d:\d\d)");
                    UploadText.Text = m.Success && DateTime.TryParse(m.Groups[1].Value, out var nb) && nb > DateTime.Now
                        ? $"starts after {nb:ddd HH:mm}, once Veeam has finished and no backup is running"
                        : "starts once Veeam has finished and no backup is running";
                }
            }
        }
        finally { imagePolling = false; }
    }

    // ================= overview =================
    async Task RefreshOverview()
    {
        driveConnected = await Kopia.IsConnected(Paths.DriveConfig);
        var last = LastRun.Load(Paths.LastRun);
        var sched = Schedule.Info();
        RefreshNight();
        if (Progress.Load() == null)
            SetTrayText(last?.Finished is { } lf ? $"Backup: last {lf:ddd HH:mm}, {last.Plain}" : "Backup");
        var lastSsd = LastRun.Load(Paths.LastSsd);
        var ssd = Ssd.FindMarked();
        var img = Images.Latest();

        // Google Drive card
        DriveLast.Text = last == null ? "never" : $"{Fmt.When(last.Finished)} · {Describe(last)}";
        DriveDot.Fill = last == null ? B("Idle") : last.Ok ? B("Good") : last.Result == "cancelled" || last.OnlyImagesFailed ? B("Warn") : B("Bad");
        SkipTonight.IsChecked = Schedule.SkipToday;
        DriveNext.Text = !sched.exists ? "not scheduled (see Settings)"
            : !sched.enabled ? "schedule is turned off"
            : Schedule.SkipToday ? $"skipped; then {Fmt.When(sched.next?.AddDays(1))}"
            : Fmt.When(sched.next);

        // SSD card
        SsdLast.Text = lastSsd == null ? "never" : $"{Fmt.When(lastSsd.Finished)} · {Describe(lastSsd)}";
        SsdState.Text = ssd == null ? "not connected" : $"connected as {ssd.Name.TrimEnd('\\')} · {Fmt.Size(ssd.AvailableFreeSpace)} free";
        SsdDot.Fill = lastSsd == null ? B("Idle") : !lastSsd.Ok ? B("Bad")
            : (DateTime.Now - (lastSsd.Finished ?? DateTime.MinValue)).TotalDays > 60 ? B("Warn") : B("Good");

        // image card
        ImgLast.Text = img.when == null ? "none yet" : Fmt.When(img.when);
        ImgSize.Text = img.when == null ? "run the Veeam job (to the SSD's VeeamImages)" : $"{Fmt.Size(img.size)} in {img.files} file(s)";
        ImgDot.Fill = img.when == null ? B("Warn") : (DateTime.Now - img.when.Value).TotalDays > 14 ? B("Warn") : B("Good");

        // hero
        string title, sub, glyph; Brush tone;
        double age = last?.Finished == null ? double.MaxValue : (DateTime.Now - last.Finished.Value).TotalHours;
        if (!driveConnected)
        { title = "Finish setting up"; sub = "Connect Google Drive under Settings to start nightly backups."; glyph = "\uE7BA"; tone = B("Warn"); }
        else if (last == null)
        { title = "No backup yet"; sub = sched.exists ? $"The first one runs {Fmt.When(sched.next)}, or start it now." : "Start the first one now."; glyph = "\uE7BA"; tone = B("Warn"); }
        else if (!last.Ok && last.Result != "cancelled")
        {
            title = last.OnlyImagesFailed ? "Files backed up; system images not copied" : "The last backup had problems";
            sub = $"{Fmt.When(last.Finished)}: {last.Plain}. See Activity.";
            glyph = "\uEA39"; tone = last.OnlyImagesFailed ? B("Warn") : B("Bad");
        }
        else if (age > 48)
        { title = $"Last backup was {Math.Floor(age / 24)} days ago"; sub = "Start one now, or check that the PC is on (or asleep) at backup time."; glyph = "\uE7BA"; tone = B("Warn"); }
        else
        { title = "Your PC is protected"; sub = $"Last backup {Fmt.When(last.Finished)}. Next {(sched.exists ? Fmt.When(sched.next) : "not scheduled")}."; glyph = "\uE73E"; tone = B("Good"); }
        HeroTitle.Text = title; HeroSub.Text = sub; HeroIcon.Text = glyph; HeroIcon.Foreground = tone; HeroDot.Fill = tone;
        _ = RefreshVisuals(ssd);
    }

    DateTime visualsRead;
    bool visualsBusy;

    /// <summary>
    /// Overview visuals: the last 14 nights, backed-up size per night, Drive space and what fills the SSD.
    /// The network and disk reads run at most every 10 minutes and only read (snapshot list, rclone "about", folder sizes).
    /// </summary>
    async Task RefreshVisuals(DriveInfo? ssd)
    {
        var nights = await Task.Run(NightHistory.Load);
        DriveNights.SetData(nights.ToDictionary(kv => kv.Key, kv => (kv.Value.state, kv.Value.tip)));
        var recent = nights.Where(d => d.Key > DateTime.Today.AddDays(-14)).ToList();
        int streak = NightHistory.Streak(nights);
        DriveNightsText.Text = recent.Count == 0 ? "No nightly backups yet."
            : $"{recent.Count(d => d.Value.state == "ok")} complete · {recent.Count(d => d.Value.state == "warn")} partly · " +
              $"{recent.Count(d => d.Value.state == "fail")} failed · {streak} complete in a row";

        if (visualsBusy || (DateTime.Now - visualsRead).TotalMinutes < 10) return;
        visualsBusy = true;
        try
        {
            if (ssd != null)
            {
                var root = ssd.RootDirectory.FullName;
                var (kopia, veeam) = await Task.Run(() => (Storage.FolderSize(Path.Combine(root, "kopia-full")), Storage.FolderSize(Path.Combine(root, "VeeamImages"))));
                long used = ssd.TotalSize - ssd.AvailableFreeSpace;
                SsdFill.SetData(new()
                {
                    new("Full backups", kopia, Palette.Series(0)),
                    new("System images", veeam, Palette.Series(1)),
                    new("Other", Math.Max(0, used - kopia - veeam), Palette.Series(2)),
                    new("Free", ssd.AvailableFreeSpace, Palette.Grid, Track: true),
                });
                SsdFillHead.Visibility = Visibility.Visible;
            }
            else { SsdFill.SetData(new()); SsdFillHead.Visibility = Visibility.Collapsed; }

            if (driveConnected)
            {
                var space = await Storage.DriveSpace();
                DriveSpace.SetData(space is { } s
                    ? new() { new("Used", s.used, Palette.Series(0)), new("Free", Math.Max(0, s.total - s.used), Palette.Grid, Track: true) }
                    : new());

                // total of the planned sources per night: each source's latest version up to that day
                var plan = BackupPlan.Load();
                var sources = plan.WindowsSources.Concat(plan.WslSources).Select(x => x.TrimEnd('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var snaps = (await Kopia.Snapshots(Paths.DriveConfig)).Where(x => sources.Contains(x.SourcePath.TrimEnd('\\', '/'))).ToList();
                var points = snaps.Select(x => x.Start.Date).Distinct().OrderBy(d => d)
                    .Select(d => (d, (double)snaps.Where(x => x.Start.Date <= d).GroupBy(x => x.SourcePath)
                        .Sum(g => g.MaxBy(x => x.Start)!.Size))).ToList();
                DriveSpark.SetData(points);
            }
            visualsRead = DateTime.Now;
        }
        catch (Exception x) { File.AppendAllText(Path.Combine(Paths.Logs, "app-errors.log"), $"{DateTime.Now:s} overview visuals: {x.Message}\n"); }
        finally { visualsBusy = false; }
    }

    static string Describe(LastRun r) => r.Plain;

    void BackupNow_Click(object sender, RoutedEventArgs e)
    {
        if (!driveConnected) { Go("SettingsPage"); return; }
        // Prefer the scheduled task: it already runs elevated, so no UAC prompt. The flag skips its countdown.
        File.WriteAllText(App.RunNowFlag, DateTime.Now.ToString("s"));
        if (Schedule.TryRun()) return;
        File.Delete(App.RunNowFlag);
        Proc.RelaunchElevated("--run drive");
    }

    void SkipTonight_Click(object sender, RoutedEventArgs e)
    {
        Schedule.SkipToday = SkipTonight.IsChecked == true;
        _ = RefreshOverview();
    }

    async void SsdGo_Click(object sender, RoutedEventArgs e)
    {
        var d = Ssd.FindMarked();
        if (d == null || !await Ssd.IsConnectedTo(d)) { Go("SsdPage"); return; }
        Proc.RelaunchElevated("--run ssd");
    }

    void GoRestore_Click(object sender, RoutedEventArgs e) => Go("Restore");
    void Guide_Click(object sender, RoutedEventArgs e) => Proc.Open(Paths.Script("RESTORE.md"));
    void Folder_Click(object sender, RoutedEventArgs e) => Proc.Open(Paths.Root);
    void Veeam_Click(object sender, RoutedEventArgs e)
    {
        if (File.Exists(Paths.VeeamManager)) Proc.Open(Paths.VeeamManager);
        else MessageBox.Show(this, "Veeam Agent for Windows is not installed where expected.", "Backup");
    }

    // ================= restore =================
    string RepoCfg => RepoPick.SelectedIndex == 1 ? Paths.SsdConfig : Paths.DriveConfig;

    async Task LoadSnaps()
    {
        RestoreStatus.Text = "Reading the backup…";
        Snaps.ItemsSource = null; Entries.ItemsSource = null; Crumb.Text = "";
        if (!await Kopia.IsConnected(RepoCfg))
        {
            RestoreStatus.Text = RepoPick.SelectedIndex == 1
                ? "The SSD backup is not available: connect the SSD (and unlock it on the External SSD page)."
                : "Google Drive is not set up yet (Settings).";
            allSnaps = new();
            return;
        }
        allSnaps = await Kopia.Snapshots(RepoCfg);
        var current = SourcePick.SelectedItem as string;
        SourcePick.Items.Clear();
        SourcePick.Items.Add("All sources");
        foreach (var s in allSnaps.Select(s => s.SourcePath).Distinct().OrderBy(s => s)) SourcePick.Items.Add(s);
        SourcePick.SelectedItem = current != null && SourcePick.Items.Contains(current) ? current : "All sources";
        FilterSnaps();
        RestoreStatus.Text = $"{allSnaps.Count} backups. Pick one, then browse and restore files or folders.";
    }

    void FilterSnaps()
    {
        var src = SourcePick.SelectedItem as string;
        Snaps.ItemsSource = src == null || src == "All sources" ? allSnaps : allSnaps.Where(s => s.SourcePath == src).ToList();
    }

    void RepoPick_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) _ = LoadSnaps(); }
    void SourcePick_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) FilterSnaps(); }
    void RefreshSnaps_Click(object sender, RoutedEventArgs e) => _ = LoadSnaps();

    async void Snaps_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        snap = Snaps.SelectedItem as Snap;
        UpdatePinButton();
        path.Clear();
        RestoreOrig.IsEnabled = snap is { IsLinux: false };
        await ListDir();
    }

    string KopiaPath(string? name = null)
    {
        var parts = new List<string> { snap!.RootObj };
        parts.AddRange(path);
        if (name != null) parts.Add(name);
        return string.Join("/", parts);
    }

    async Task ListDir()
    {
        Entries.ItemsSource = null;
        if (snap == null) { Crumb.Text = ""; return; }
        Crumb.Text = snap.SourcePath.TrimEnd('\\', '/') + (path.Count > 0 ? (snap.IsLinux ? "/" : "\\") + string.Join(snap.IsLinux ? "/" : "\\", path) : "");
        UpBtn.IsEnabled = path.Count > 0;
        var r = await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", RepoCfg, "ls", "-l", KopiaPath() });
        var list = new List<Entry>();
        foreach (var line in r.StdOut.Split('\n'))
        {
            var m = LsLine.Match(line.TrimEnd('\r'));
            if (!m.Success) continue;
            var name = m.Groups[5].Value;
            bool dir = m.Groups[1].Value.StartsWith('d') || name.EndsWith('/');
            list.Add(new Entry(name.TrimEnd('/'), dir, long.Parse(m.Groups[2].Value), m.Groups[3].Value));
        }
        Entries.ItemsSource = list.OrderByDescending(x => x.IsDir).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (!r.Ok) RestoreStatus.Text = "Could not list this folder: " + r.All.Trim().Split('\n').LastOrDefault();
    }

    async void Entries_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (Entries.SelectedItem is not Entry en) return;
        if (en.IsDir) { path.Add(en.Name); await ListDir(); }
        else await OpenFile(en);
    }

    async void Up_Click(object sender, RoutedEventArgs e)
    {
        if (path.Count == 0) return;
        path.RemoveAt(path.Count - 1);
        await ListDir();
    }

    async void OpenEntry_Click(object sender, RoutedEventArgs e)
    {
        if (Entries.SelectedItem is not Entry en) return;
        if (en.IsDir) { path.Add(en.Name); await ListDir(); }
        else await OpenFile(en);
    }

    async Task OpenFile(Entry en)
    {
        var dir = Path.Combine(Path.GetTempPath(), "BackupRestore", snap!.Id[..8]);
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, en.Name);
        if (await RestoreItems(new[] { en }, dir, overwrite: true)) Proc.Open(target);
    }

    async void RestoreTo_Click(object sender, RoutedEventArgs e)
    {
        if (snap == null) return;
        var dlg = new OpenFolderDialog { Title = "Restore to this folder" };
        if (dlg.ShowDialog(this) != true) return;
        var items = Entries.SelectedItems.Cast<Entry>().ToList();
        if (items.Count == 0 && MessageBox.Show(this, $"Nothing selected. Restore the whole folder {Crumb.Text}?", "Restore",
                MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await RestoreItems(items, dlg.FolderName, overwrite: false);
        Proc.Open(dlg.FolderName);
    }

    async void RestoreOrig_Click(object sender, RoutedEventArgs e)
    {
        if (snap == null || snap.IsLinux) return;
        var items = Entries.SelectedItems.Cast<Entry>().ToList();
        if (items.Count == 0) { RestoreStatus.Text = "Select the files or folders to put back first."; return; }
        var dest = Path.Combine(new[] { snap.SourcePath }.Concat(path).ToArray());
        var answer = MessageBox.Show(this,
            $"Put {items.Count} item(s) back into\n{dest}\n\nReplace files that exist there with the backed-up version?\n" +
            "Yes: replace them.  No: keep existing files and restore only the missing ones.",
            "Restore to original place", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) return;
        await RestoreItems(items, dest, overwrite: answer == MessageBoxResult.Yes);
    }

    async Task<bool> RestoreItems(IReadOnlyList<Entry> items, string destDir, bool overwrite)
    {
        RestoreTo.IsEnabled = RestoreOrig.IsEnabled = OpenEntry.IsEnabled = false;
        bool ok = true;
        try
        {
            var work = items.Count == 0
                ? new[] { (src: KopiaPath(), dst: destDir) }
                : items.Select(i => (src: KopiaPath(i.Name), dst: Path.Combine(destDir, i.Name))).ToArray();
            foreach (var (src, dst) in work)
            {
                RestoreStatus.Text = $"Restoring to {dst}…";
                using var act = new RunningTask("Restoring " + Path.GetFileName(dst.TrimEnd('\\')), key: null);
                var r = await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", RepoCfg, "snapshot", "restore", src, dst,
                        // on/off options as --x / --no-x: Kopia 0.23.1 misreads "--x=true" in restore and fails with
                        // "restore requires a source and targetpath or placeholders"
                        overwrite ? "--overwrite-files" : "--no-overwrite-files", overwrite ? "--no-skip-existing" : "--skip-existing",
                        KopiaLs.ParallelArg(RepoCfg) }
                        .Concat(KopiaLs.ProgressArgs),
                    line =>
                    {
                        var text = line.TrimStart('\r').Trim();
                        act.Update(KopiaLs.KopiaPercent(text), text, KopiaLs.KopiaLeft(text));
                        Dispatcher.BeginInvoke(() => RestoreStatus.Text = text);
                    });
                if (!r.Ok) { ok = false; RestoreStatus.Text = "Restore failed: " + r.All.Trim().Split('\n').LastOrDefault(); break; }
            }
            if (ok) RestoreStatus.Text = $"Restored to {destDir}";
        }
        finally { RestoreTo.IsEnabled = OpenEntry.IsEnabled = true; RestoreOrig.IsEnabled = snap is { IsLinux: false }; }
        return ok;
    }

    // ================= external SSD =================
    async Task RefreshSsd()
    {
        var d = Ssd.FindMarked();
        if (d != null) { var letter = d.Name[0]; _ = Task.Run(() => SsdDevice.Remember(letter)); }
        var last = LastRun.Load(Paths.LastSsd);
        SsdLastRun.Text = last == null ? "No full backup yet." : $"Last full backup: {Fmt.When(last.Finished)} ({Describe(last)})";
        if (d == null)
        {
            SsdInfo.Text = "The backup SSD is not connected";
            SsdSpace.Visibility = Visibility.Collapsed; SsdSpaceText.Text = "";
            SsdRun.IsEnabled = false;
            SsdConnectCard.Visibility = Visibility.Collapsed;
            SsdPickCard.Visibility = Visibility.Visible;
            FillCandidates();
            return;
        }
        SsdPickCard.Visibility = Visibility.Collapsed;
        SsdInfo.Text = $"Backup SSD connected as {d.Name.TrimEnd('\\')} {(string.IsNullOrEmpty(d.VolumeLabel) ? "" : $"({d.VolumeLabel})")}";
        SsdSpace.Visibility = Visibility.Visible;
        SsdSpace.Value = 100.0 * (d.TotalSize - d.AvailableFreeSpace) / d.TotalSize;
        SsdSpaceText.Text = $"{Fmt.Size(d.TotalSize - d.AvailableFreeSpace)} used, {Fmt.Size(d.AvailableFreeSpace)} free of {Fmt.Size(d.TotalSize)}";
        bool connected = await Ssd.IsConnectedTo(d);
        SsdRun.IsEnabled = connected && Progress.Load() == null;
        SsdConnectCard.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        if (!connected)
        {
            bool exists = Ssd.RepoExists(d);
            SsdConnectTitle.Text = exists ? "Unlock the SSD backup" : "Set the SSD backup password";
            SsdConnectText.Text = exists
                ? "Type the SSD backup password once. Windows keeps it in Credential Manager for later runs."
                : "Choose a password for the SSD backup (type it twice) and keep it in your password manager. Without it the SSD cannot be read.";
            SsdPw2.Visibility = exists ? Visibility.Collapsed : Visibility.Visible;
            SsdConnectBtn.Content = exists ? "Unlock" : "Create";
        }
    }

    void FillCandidates()
    {
        SsdCandidates.Items.Clear();
        foreach (var c in Ssd.Candidates())
            SsdCandidates.Items.Add(new ComboBoxItem
            {
                Tag = c,
                Content = $"{c.Name.TrimEnd('\\')} {c.VolumeLabel}  ·  {Fmt.Size(c.TotalSize)} ({Fmt.Size(c.AvailableFreeSpace)} free)",
            });
        if (SsdCandidates.Items.Count > 0) SsdCandidates.SelectedIndex = 0;
        else SsdCandidates.Items.Add(new ComboBoxItem { Content = "No external drive found", IsEnabled = false });
    }

    void SsdRescan_Click(object sender, RoutedEventArgs e) => _ = RefreshSsd();

    void SsdMark_Click(object sender, RoutedEventArgs e)
    {
        if ((SsdCandidates.SelectedItem as ComboBoxItem)?.Tag is not DriveInfo d) return;
        if (MessageBox.Show(this, $"Use {d.Name} ({d.VolumeLabel}, {Fmt.Size(d.TotalSize)}) as the backup SSD?\n\nNothing on it is erased; the backup goes into a folder named kopia-full.",
                "External SSD", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        Ssd.Mark(d);
        _ = RefreshSsd();
    }

    async void SsdConnect_Click(object sender, RoutedEventArgs e)
    {
        var d = Ssd.FindMarked();
        if (d == null) return;
        bool exists = Ssd.RepoExists(d);
        var pw = SsdPw1.Password;
        if (pw.Length < 8) { SsdConnectStatus.Text = "Use at least 8 characters."; return; }
        if (!exists && pw != SsdPw2.Password) { SsdConnectStatus.Text = "The two passwords differ."; return; }
        SsdConnectBtn.IsEnabled = false;
        try
        {
            var env = new Dictionary<string, string> { ["KOPIA_PASSWORD"] = pw };
            var repo = Ssd.Repo(d);
            Directory.CreateDirectory(repo);
            SsdConnectStatus.Text = exists ? "Unlocking…" : "Creating the encrypted repository on the SSD…";
            var r = exists
                ? await Kopia.Run(Paths.SsdConfig, new[] { "repository", "connect", "filesystem", "--path", repo }, null, env)
                : await Kopia.Run(Paths.SsdConfig, new[] { "repository", "create", "filesystem", "--path", repo,
                    "--description", "Full backup (external SSD)" }, null, env);
            if (!r.Ok) { SsdConnectStatus.Text = "Failed: " + LastLine(r); return; }

            SsdConnectStatus.Text = "Connecting WSL to the SSD…";
            await Runner.WslMount(d);
            var w = await Wsl(env, Paths.WslKopia, "--config-file", "/root/.config/kopia/ssd.config",
                "repository", "connect", "filesystem", "--path", Ssd.WslRepo(d));
            if (!w.Ok) { SsdConnectStatus.Text = "Windows side is ready, but WSL could not connect: " + LastLine(w); return; }
            await Proc.RunAsync("wsl.exe", new[] { "-d", "Ubuntu", "-u", "root", "-e", "env",
                "KOPIA_CONFIG_PATH=/root/.config/kopia/ssd.config", "bash", "/mnt/e/Backup/policies-wsl.sh" });
            SsdPw1.Clear(); SsdPw2.Clear();
            SsdConnectStatus.Text = "";
            await RefreshSsd();
        }
        finally { SsdConnectBtn.IsEnabled = true; }
    }

    static string LastLine(RunResult r) => r.All.Trim().Split('\n').LastOrDefault()?.Trim() ?? $"exit {r.Code}";

    /// <summary>Runs a command in WSL as root; the password travels in the environment (WSLENV), never on a command line.</summary>
    static Task<RunResult> Wsl(Dictionary<string, string> env, params string[] cmd)
    {
        var e = new Dictionary<string, string>(env);
        var keys = string.Join(":", env.Keys);
        var cur = Environment.GetEnvironmentVariable("WSLENV");
        e["WSLENV"] = string.IsNullOrEmpty(cur) ? keys : cur + ":" + keys;
        return Proc.RunAsync("wsl.exe", new[] { "-d", "Ubuntu", "-u", "root", "-e" }.Concat(cmd), null, e);
    }

    // ================= activity =================
    List<LogItem> allLogs = new();

    void LoadLogs()
    {
        var items = new List<LogItem>();
        foreach (var f in new DirectoryInfo(Paths.Logs).GetFiles("*.log").OrderByDescending(f => f.LastWriteTime).Take(300))
        {
            var (kind, title) = f.Name switch
            {
                var n when n.StartsWith("nightly-") => ("drive", "Google Drive backup"),
                var n when n.StartsWith("ssd-") => ("ssd", "Full backup to SSD"),
                var n when n.StartsWith("test-drive-") => ("test", "Test of the Drive backup"),
                var n when n.StartsWith("test-ssd-") => ("test", "Test of the SSD backup"),
                var n when n.StartsWith("dryrun-") => ("test", "Dry run"),
                _ => ("", ""),
            };
            if (kind.Length == 0) continue;
            string tail = "";
            try
            {
                using var s = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (s.Length > 4096) s.Seek(-4096, SeekOrigin.End);
                tail = new StreamReader(s).ReadToEnd();
            }
            catch { }
            var done = Regex.Match(tail, @"Done: (.+)");
            string result = done.Success ? done.Groups[1].Value.Trim() : "running or interrupted";
            var lr = new LastRun(result, null, f.FullName);
            Brush dot = result == "ok" ? B("Good") : lr.OnlyImagesFailed || result == "cancelled" || !done.Success ? B("Warn") : B("Bad");
            string text = kind == "test" ? (result == "ok" ? "passed" : result) : lr.Plain;
            items.Add(new LogItem(f.FullName, title, $"{f.LastWriteTime:ddd d MMM yyyy, HH:mm} · {text}", dot, kind, result != "ok"));
        }
        allLogs = items;
        FilterLogs();
    }

    void FilterLogs()
    {
        var k = LogKind.SelectedIndex;
        var shown = allLogs.Where(l => k switch { 1 => l.Kind == "drive", 2 => l.Kind == "ssd", 3 => l.Kind == "test", 4 => l.Problem, _ => true }).ToList();
        LogList.ItemsSource = shown;
        if (shown.Count > 0) LogList.SelectedIndex = 0;
        else LogView.Text = allLogs.Count == 0 ? "No backups have run yet." : "Nothing matches.";
    }

    void LogFilter_Changed(object sender, SelectionChangedEventArgs e) { if (IsLoaded) FilterLogs(); }

    string logText = "";

    void LogFind_Changed(object sender, RoutedEventArgs e) => ShowLog();

    // A TextBox holding tens of MB freezes the window (a dry run once wrote a 40 MB log), so the viewer shows the
    // end of a big log, and reading, searching and step timing run off the UI thread.
    const int LogShowChars = 1_000_000, LogMaxMatches = 5000;
    int logSeq, findSeq;

    async void ShowLog()
    {
        var q = LogFind.Text.Trim();
        bool errs = LogErrorsOnly.IsChecked == true;
        var text = logText;
        int seq = ++findSeq;
        if (q.Length == 0 && !errs)
        {
            if (text.Length > LogShowChars)
            {
                int cut = text.IndexOf('\n', text.Length - LogShowChars) + 1;
                text = $"… showing the last {Fmt.Size(System.Text.Encoding.UTF8.GetByteCount(text.AsSpan(cut)))} of {Fmt.Size(System.Text.Encoding.UTF8.GetByteCount(logText))}. " +
                       "Search finds lines in the whole log; the logs folder has the full file.\n\n" + text[cut..];
            }
            LogView.Text = text; LogView.ScrollToEnd(); return;
        }
        var shown = await Task.Run(() =>
        {
            var hits = text.Split('\n').Where(l =>
                (q.Length == 0 || l.Contains(q, StringComparison.OrdinalIgnoreCase)) &&
                (!errs || Regex.IsMatch(l, @"ERROR|FAIL|\[WARN\]|failed|error", RegexOptions.IgnoreCase))).Take(LogMaxMatches + 1).ToList();
            return string.Join("\n", hits.Take(LogMaxMatches)) + (hits.Count > LogMaxMatches ? $"\n… only the first {LogMaxMatches} matching lines are shown." : "");
        });
        if (seq == findSeq) LogView.Text = shown; // a newer search or another log replaced this one
    }

    async void LogList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LogList.SelectedItem is not LogItem li) return;
        int seq = ++logSeq;
        LogView.Text = "Loading…";
        try
        {
            var (text, steps) = await Task.Run(() =>
            {
                using var s = new FileStream(li.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var t = new StreamReader(s).ReadToEnd();
                return (t, StepTimesOf(t));
            });
            if (seq != logSeq) return; // another log was picked meanwhile
            logText = text;
            ShowLog();
            ShowStepTimes(steps);
        }
        catch (Exception x) { if (seq == logSeq) LogView.Text = x.Message; }
    }

    /// <summary>How long each step of a run took ("== step" lines up to the next one or "Done:"). No UI: runs off the UI thread.</summary>
    static List<(string name, double secs)> StepTimesOf(string text)
    {
        var marks = new List<(TimeSpan at, string name)>();
        TimeSpan dayAdd = TimeSpan.Zero, prev = TimeSpan.Zero;
        foreach (Match m in Regex.Matches(text, @"^(\d\d:\d\d:\d\d) (?:== (.+)|(Done): .+)$", RegexOptions.Multiline))
        {
            var t = TimeSpan.Parse(m.Groups[1].Value) + dayAdd;
            if (t < prev) { dayAdd += TimeSpan.FromDays(1); t += TimeSpan.FromDays(1); } // past midnight
            prev = t;
            marks.Add((t, m.Groups[2].Success ? m.Groups[2].Value.Trim() : ""));
        }
        return marks.Zip(marks.Skip(1), (a, b) => (a.name, secs: (b.at - a.at).TotalSeconds)).Where(x => x.name.Length > 0).ToList();
    }

    /// <summary>The selected run's step times as one bar.</summary>
    void ShowStepTimes(List<(string name, double secs)> steps)
    {
        if (steps.Count < 2 || steps.Sum(x => x.secs) < 1) { StepTimesPanel.Visibility = Visibility.Collapsed; return; }
        // at most 8 colours, in fixed order: the 7 longest steps keep theirs, the rest are folded into "Other steps"
        var keep = steps.OrderByDescending(x => x.secs).Take(steps.Count > 8 ? 7 : 8).ToHashSet();
        var parts = new List<StackBar.Part>();
        int slot = 0;
        foreach (var x in steps.Where(keep.Contains)) parts.Add(new(x.name, x.secs, Palette.Series(slot++)));
        double other = steps.Where(x => !keep.Contains(x)).Sum(x => x.secs);
        if (other > 0) parts.Add(new("Other steps", other, Palette.TextDim));
        StepTimes.Format = v => v < 60 ? $"{v:0} s" : v < 3600 ? $"{v / 60:0} min" : $"{(int)(v / 3600)} h {(int)(v % 3600 / 60)} min";
        StepTimes.SetData(parts);
        double total = steps.Sum(x => x.secs);
        StepTimesHead.Text = $"Time per step · {StepTimes.Format(total)} in all";
        StepTimesPanel.Visibility = Visibility.Visible;
    }

    void LogsFolder_Click(object sender, RoutedEventArgs e) => Proc.Open(Paths.Logs);

    // ================= settings =================
    void RefreshElevated()
    {
        ElevatedCard.Visibility = Account.AdminProtectionOn ? Visibility.Visible : Visibility.Collapsed;
        if (!Account.AdminProtectionOn) return;
        var s = Account.LoadSetup();
        bool ssdUsed = File.Exists(Paths.SsdConfig), mailUsed = Mailer.Configured;
        bool ready = s is { Drive: true } && (!ssdUsed || s.Ssd) && (!mailUsed || s.Email);
        ElevatedDot.Fill = B(s == null || !s.Drive ? "Bad" : ready ? "Good" : "Warn");
        string Yes(bool b) => b ? "set up" : "not set up";
        ElevatedState.Text = s == null
            ? "Not set up yet: the nightly backup cannot run until this is done."
            : $"Google Drive {Yes(s.Drive)}" + (ssdUsed ? $" · SSD {Yes(s.Ssd)}" : "") + (mailUsed ? $" · e-mail alerts {Yes(s.Email)}" : "") +
              $" · last set up {s.Made:d MMM HH:mm}";
    }

    void ElevatedSetup_Click(object sender, RoutedEventArgs e)
    {
        if (!Proc.RelaunchElevated("--setup-elevated")) return; // the UAC prompt was declined
        // the setup window writes elevated-setup.json; show the new state once it has
        var before = File.Exists(Account.SetupFile) ? File.GetLastWriteTime(Account.SetupFile) : DateTime.MinValue;
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        var until = DateTime.Now.AddMinutes(15);
        t.Tick += (_, _) =>
        {
            if (File.Exists(Account.SetupFile) && File.GetLastWriteTime(Account.SetupFile) > before) RefreshElevated();
            if (DateTime.Now > until) t.Stop();
        };
        t.Start();
    }

    async Task RefreshSettings()
    {
        var s = AppSettings.Load();
        HourPick.SelectedItem = s.Hour.ToString("00");
        MinPick.SelectedItem = s.Minute.ToString("00");
        if (MinPick.SelectedItem == null) { MinPick.Items.Add(s.Minute.ToString("00")); MinPick.SelectedItem = s.Minute.ToString("00"); }
        CountPick.SelectedItem = $"{s.CountdownSeconds} seconds";
        var t = Schedule.Info();
        TaskState.Text = !t.exists ? "Not scheduled yet: press Save schedule (Windows asks for administrator approval once)."
            : $"Scheduled task: {(t.enabled ? "on" : "off")} · next run {Fmt.When(t.next)} · last run {Fmt.When(t.last)}";

        RefreshElevated();
        RefreshExtras();
        driveConnected = await Kopia.IsConnected(Paths.DriveConfig);
        _ = RefreshSpeed();
        GdDot.Fill = driveConnected ? B("Good") : B("Warn");
        GdText.Text = driveConnected
            ? "Connected. The encrypted backup lives in your Drive's hidden app-data folder: it does not appear in My Drive and Drive for Desktop never downloads it."
            : "Not set up yet. Two steps:";
        GdSetup.Visibility = driveConnected ? Visibility.Collapsed : Visibility.Visible;
        if (!driveConnected)
        {
            var remotes = await Proc.RunAsync(Paths.Rclone, new[] { "listremotes" });
            bool signedIn = remotes.StdOut.Contains(Paths.RcloneRemote + ":");
            GdSignInState.Text = signedIn ? "\u2713 Signed in" : "";
            GdSignIn.Content = signedIn ? "Sign in again…" : "Sign in to Google…";
            // Show the saved client (rclone.conf keeps it); the secret itself is never read back into the UI.
            var (savedId, hasSecret) = SavedClient(await RcloneConf());
            if (savedId != null && GdClientId.Text.Trim().Length == 0) GdClientId.Text = savedId;
            GdClientState.Text = savedId != null && hasSecret ? "✓ Saved" : "";
        }
    }

    static async Task<string> RcloneConf() =>
        (await Proc.RunAsync(Paths.Rclone, new[] { "config", "file" })).StdOut.Trim().Split('\n').Last().Trim();

    /// <summary>Client ID and whether a secret is stored in the gdrive-backup section of rclone.conf.</summary>
    static (string? id, bool hasSecret) SavedClient(string confPath)
    {
        if (!File.Exists(confPath)) return (null, false);
        string? id = null; bool secret = false, inSection = false;
        foreach (var raw in File.ReadAllLines(confPath))
        {
            var l = raw.Trim();
            if (l.StartsWith('[')) { inSection = l == $"[{Paths.RcloneRemote}]"; continue; }
            if (!inSection) continue;
            var kv = l.Split('=', 2);
            if (kv.Length != 2) continue;
            var (k, v) = (kv[0].Trim(), kv[1].Trim());
            if (k == "client_id" && v.Length > 0) id = v;
            if (k == "client_secret" && v.Length > 0) secret = true;
        }
        return (id, secret);
    }

    async void SaveSchedule_Click(object sender, RoutedEventArgs e)
    {
        var s = new AppSettings
        {
            Hour = int.Parse((string)HourPick.SelectedItem),
            Minute = int.Parse((string)MinPick.SelectedItem),
            CountdownSeconds = int.Parse(((string)CountPick.SelectedItem).Split(' ')[0]),
        };
        s.Save();
        var psi = new ProcessStartInfo(Paths.Pwsh,
            $"-NoProfile -ExecutionPolicy Bypass -File \"{Paths.Script("register-task.ps1")}\" -Time {s.Hour:00}:{s.Minute:00} -Exe \"{Paths.SelfExe}\"")
        { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        try
        {
            using var p = Process.Start(psi)!;
            await p.WaitForExitAsync();
            TaskState.Text = p.ExitCode == 0 ? "Saved." : $"Could not register the task (exit {p.ExitCode}).";
        }
        catch { TaskState.Text = "Not saved: administrator approval was declined."; return; }
        await RefreshSettings();
        await RefreshOverview();
    }

    async void GdSignIn_Click(object sender, RoutedEventArgs e)
    {
        GdSignIn.IsEnabled = false;
        GdStatus.Text = "Finish the sign-in in your browser…";
        try
        {
            var id = GdClientId.Text.Trim();
            var conf = await RcloneConf();
            var (savedId, hasSecret) = SavedClient(conf);
            bool keepSaved = id == savedId && hasSecret && GdClientSecret.Password.Length == 0;
            if (id.Length > 0 && !keepSaved)
            {
                if (GdClientSecret.Password.Length == 0) { GdStatus.Text = "Enter the client secret too."; return; }
                // Written straight into rclone.conf (where rclone keeps it anyway), never passed on a command line.
                WriteRemote(conf, id, GdClientSecret.Password);
                GdClientSecret.Clear();
            }
            var remotes = await Proc.RunAsync(Paths.Rclone, new[] { "listremotes" });
            var r = remotes.StdOut.Contains(Paths.RcloneRemote + ":")
                ? await Proc.RunAsync(Paths.Rclone, new[] { "config", "reconnect", Paths.RcloneRemote + ":", "--auto-confirm" })
                : await Proc.RunAsync(Paths.Rclone, new[] { "config", "create", Paths.RcloneRemote, "drive",
                    "scope=drive.appfolder", "root_folder_id=appDataFolder" });
            if (!r.Ok) { GdStatus.Text = "Sign-in failed: " + LastLine(r); return; }
            var mk = await Proc.RunAsync(Paths.Rclone, new[] { "mkdir", Paths.RcloneRemote + ":kopia" });
            GdStatus.Text = mk.Ok ? "Signed in. Now choose the backup password (step 2)." : "Signed in, but Drive did not answer: " + LastLine(mk);
        }
        finally { GdSignIn.IsEnabled = true; await RefreshSettings(); }
    }

    /// <summary>Replaces the gdrive-backup section of rclone.conf with one that uses the given OAuth client.</summary>
    static void WriteRemote(string confPath, string clientId, string clientSecret)
    {
        var lines = File.Exists(confPath) ? File.ReadAllLines(confPath).ToList() : new List<string>();
        var kept = new List<string>();
        bool skip = false;
        foreach (var l in lines)
        {
            var t = l.Trim();
            if (t.StartsWith('[')) skip = t == $"[{Paths.RcloneRemote}]";
            if (!skip) kept.Add(l);
        }
        while (kept.Count > 0 && kept[^1].Trim().Length == 0) kept.RemoveAt(kept.Count - 1);
        if (kept.Count > 0) kept.Add("");
        kept.AddRange(new[]
        {
            $"[{Paths.RcloneRemote}]", "type = drive", $"client_id = {clientId}", $"client_secret = {clientSecret}",
            "scope = drive.appfolder", "root_folder_id = appDataFolder", "",
        });
        Directory.CreateDirectory(Path.GetDirectoryName(confPath)!);
        File.WriteAllLines(confPath, kept);
    }

    async void GdCreate_Click(object sender, RoutedEventArgs e)
    {
        var pw = GdPw1.Password;
        if (pw.Length < 8) { GdStatus.Text = "Use at least 8 characters."; return; }
        if (pw != GdPw2.Password) { GdStatus.Text = "The two passwords differ."; return; }
        GdCreate.IsEnabled = false;
        try
        {
            var env = new Dictionary<string, string> { ["KOPIA_PASSWORD"] = pw };
            var common = new[] { "--remote-path=" + Paths.RcloneRemote + ":kopia", "--rclone-exe=" + Paths.Rclone };
            GdStatus.Text = "Creating the encrypted repository in Drive…";
            var r = await Kopia.Run(Paths.DriveConfig, new[] { "repository", "create", "rclone" }.Concat(common)
                .Append("--description=Nightly backup (Google Drive)"), null, env);
            if (!r.Ok && r.All.Contains("existing data", StringComparison.OrdinalIgnoreCase))
            {
                GdStatus.Text = "A backup already exists in Drive; opening it with this password…";
                r = await Kopia.Run(Paths.DriveConfig, new[] { "repository", "connect", "rclone" }.Concat(common), null, env);
            }
            if (!r.Ok) { GdStatus.Text = "Failed: " + LastLine(r); return; }

            GdStatus.Text = "Applying exclusions, retention and compression…";
            await Kopia.ApplyPolicies(Paths.DriveConfig);

            GdStatus.Text = "Connecting WSL to the same backup…";
            var conf = (await Proc.RunAsync(Paths.Rclone, new[] { "config", "file" })).StdOut.Trim().Split('\n').Last().Trim();
            var wslConf = "/mnt/" + char.ToLower(conf[0]) + conf[2..].Replace('\\', '/');
            await Proc.RunAsync("wsl.exe", new[] { "-d", "Ubuntu", "-u", "root", "-e", "sh", "-c",
                $"mkdir -p /root/.config/rclone && cp '{wslConf}' /root/.config/rclone/rclone.conf && chmod 600 /root/.config/rclone/rclone.conf" });
            var w = await Wsl(env, Paths.WslKopia, "repository", "connect", "rclone",
                "--remote-path=" + Paths.RcloneRemote + ":kopia", "--rclone-exe=" + Paths.WslRclone);
            if (!w.Ok) { GdStatus.Text = "Windows is connected, but WSL could not connect: " + LastLine(w); return; }
            await Proc.RunAsync("wsl.exe", new[] { "-d", "Ubuntu", "-u", "root", "-e", "bash", "/mnt/e/Backup/policies-wsl.sh" });
            GdPw1.Clear(); GdPw2.Clear();
            GdStatus.Text = "Done. Google Drive is ready.";
        }
        finally { GdCreate.IsEnabled = true; await RefreshSettings(); await RefreshOverview(); }
    }

    // ================= settings: exclusions, pause, retention, speed, theme =================

    void GoExclusions_Click(object sender, RoutedEventArgs e) => Go("ExclusionsPage");
    void DryRun_Click(object sender, RoutedEventArgs e) => HealthPage.Launch("--dry-run");

    void RefreshExtras()
    {
        var p = Schedule.PausedUntil;
        PauseText.Text = p == null ? "Not paused." : $"Paused: no nightly backup through {p:dddd d MMMM}.";
        ResumeBtn.IsEnabled = p != null;
        PauseDate.SelectedDate ??= DateTime.Today.AddDays(7);
        PauseDate.DisplayDateStart = DateTime.Today;

        var plan = BackupPlan.Load();
        var d = plan.Retention.Drive;
        KeepLatest.Text = d.KeepLatest.ToString(); KeepDaily.Text = d.KeepDaily.ToString(); KeepWeekly.Text = d.KeepWeekly.ToString();
        KeepMonthly.Text = d.KeepMonthly.ToString(); KeepAnnual.Text = d.KeepAnnual.ToString();
        SsdKeep.Text = plan.Retention.Ssd.KeepLatest.ToString();
        KeepText.Text = $"Drive keeps {d.Describe()}.";

        var theme = AppSettings.Load().Theme;
        ThemeLight.IsChecked = theme == "Light"; ThemeDark.IsChecked = theme == "Dark"; ThemeSystem.IsChecked = theme is not ("Light" or "Dark");
    }

    void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (PauseDate.SelectedDate is not { } d || d.Date < DateTime.Today) return;
        Schedule.PausedUntil = d.Date;
        RefreshExtras();
        _ = RefreshOverview();
    }

    void Resume_Click(object sender, RoutedEventArgs e)
    {
        Schedule.PausedUntil = null;
        RefreshExtras();
        _ = RefreshOverview();
    }

    async void SaveKeep_Click(object sender, RoutedEventArgs e)
    {
        int[] v = new int[6];
        var boxes = new[] { KeepLatest, KeepDaily, KeepWeekly, KeepMonthly, KeepAnnual, SsdKeep };
        for (int i = 0; i < 6; i++)
            if (!int.TryParse(boxes[i].Text.Trim(), out v[i]) || v[i] < 0 || v[i] > 1000) { KeepText.Text = "Use whole numbers from 0 to 1000."; boxes[i].Focus(); return; }
        if (v[5] < 1) { KeepText.Text = "The SSD must keep at least 1 full copy."; return; }
        if (v.Take(5).Sum() == 0) { KeepText.Text = "Drive must keep at least one version."; return; }
        SaveKeep.IsEnabled = false;
        try
        {
            var plan = BackupPlan.Load();
            plan.Retention.Drive = new Retention { KeepLatest = v[0], KeepDaily = v[1], KeepWeekly = v[2], KeepMonthly = v[3], KeepAnnual = v[4] };
            plan.Retention.Ssd = new Retention { KeepLatest = v[5] };
            plan.Save();
            var done = new List<string>();
            KeepText.Text = "Applying…";
            if (driveConnected && (await Kopia.ApplyPolicies(Paths.DriveConfig)).Ok) done.Add("Google Drive");
            var ssd = Ssd.FindMarked();
            if (ssd != null && await Ssd.IsConnectedTo(ssd) && (await Kopia.ApplyPolicies(Paths.SsdConfig)).Ok) done.Add("SSD");
            RefreshExtras();
            KeepText.Text = $"Saved. Drive keeps {plan.Retention.Drive.Describe()}." + (done.Count > 0 ? $" Applied to {string.Join(" and ", done)}." : " Applied at the next backup.");
        }
        catch (Exception x) { KeepText.Text = "Failed: " + x.Message; }
        finally { SaveKeep.IsEnabled = true; }
    }

    void Theme_Click(object sender, RoutedEventArgs e)
    {
        var mode = ThemeLight.IsChecked == true ? "Light" : ThemeDark.IsChecked == true ? "Dark" : "System";
        var s = AppSettings.Load();
        s.Theme = mode;
        s.Save();
        Theme.Apply(mode);
        InsightsPage.InvalidateCharts();
    }
}
