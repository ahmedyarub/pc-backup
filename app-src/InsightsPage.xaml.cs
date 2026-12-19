using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace BackupApp;

public partial class InsightsPage : UserControl
{
    static readonly Regex LsLine = new(@"^(\S+)\s+(\d+)\s+(\S+ \S+ \S+)\s+(\S+)\s+(.+)$", RegexOptions.Compiled);
    List<Snap> snaps = new();
    readonly List<string> folderPath = new();
    bool loading;
    double driveOtherFrac, driveBackupFrac, ssdFrac;

    public InsightsPage()
    {
        InitializeComponent();
        SizeChart.Format = v => Fmt.Size((long)v);
        ChangeChart.Format = v => v >= 1e6 ? $"{v / 1e6:0.#}M" : v >= 1000 ? $"{v / 1000:0.#}k" : v.ToString("0");
        ChangeChart.Slot = 2;
        Folders.ItemClicked += it => { folderPath.Add((string)it.Tag!); _ = LoadFolders(); };
        SizeChanged += (_, _) => LayoutBars();
    }

    string Cfg => RepoPick.SelectedIndex == 1 ? Paths.SsdConfig : Paths.DriveConfig;
    bool loadedOnce;

    public async Task EnsureLoaded() { if (!loadedOnce) await Reload(); }

    public async Task Reload()
    {
        if (loading) return;
        loading = true;
        loadedOnce = true;
        try
        {
            Status.Text = "Reading the backup…";
            if (!File.Exists(Cfg) || !await Kopia.IsConnected(Cfg))
            {
                Status.Text = RepoPick.SelectedIndex == 1 ? "The SSD backup is not available (connect and unlock the SSD)." : "Google Drive is not set up yet.";
                snaps = new();
                Draw();
                return;
            }
            snaps = (await Kopia.Snapshots(Cfg)).Where(s => !s.Description.StartsWith("backup test")).ToList();
            Draw();
            Status.Text = $"{snaps.Count} versions in the {(RepoPick.SelectedIndex == 1 ? "SSD" : "Google Drive")} backup · read {DateTime.Now:HH:mm}";
            await Storage();
        }
        finally { loading = false; }
    }

    void Draw()
    {
        var plan = BackupPlan.Load();
        var order = plan.Sets.Where(s => s.Source != null).Select(s => s.Source!.TrimEnd('\\', '/')).ToList();
        int SlotOf(string src)
        {
            int i = order.FindIndex(o => string.Equals(o, src.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
            return i < 0 ? 7 : Math.Min(i, 7);
        }

        var latest = snaps.GroupBy(s => s.SourcePath).Select(g => g.OrderByDescending(s => s.Start).First()).ToList();
        TData.Text = latest.Count == 0 ? "–" : Fmt.Size(latest.Sum(s => s.Size));
        TDataSub.Text = latest.Count == 0 ? "" : $"in {latest.Count} sources (latest versions)";
        TFiles.Text = latest.Count == 0 ? "–" : latest.Sum(s => s.Files).ToString("N0");
        TFilesSub.Text = latest.Count == 0 ? "" : $"in {latest.Sum(s => s.Dirs):N0} folders";
        TVersions.Text = snaps.Count == 0 ? "–" : snaps.Count.ToString("N0");
        TVersionsSub.Text = snaps.Count == 0 ? "" : $"{snaps.Count(s => s.Pinned)} pinned · {Fmt.Size(snaps.Sum(s => s.Size))} as files";
        var oldest = snaps.Count == 0 ? (DateTime?)null : snaps.Min(s => s.Start);
        TOldest.Text = oldest == null ? "–" : oldest.Value.ToString("d MMM yyyy");
        TOldestSub.Text = oldest == null ? "" : Fmt.Ago(oldest);

        // size over time, one line per source, colour fixed by the source's place in the plan
        var series = snaps.GroupBy(s => s.SourcePath).OrderBy(g => SlotOf(g.Key))
            .Select(g => new LineChart.Series(g.Key, SlotOf(g.Key), g.Select(s => (s.Start, (double)s.Size)).ToList())).ToList();
        SizeChart.SetData(series);
        Legend.Children.Clear();
        if (series.Count > 1)
            foreach (var s in series)
            {
                var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 16, 4) };
                sp.Children.Add(new Rectangle { Width = 10, Height = 10, RadiusX = 2, RadiusY = 2, Fill = Palette.Series(s.Slot), VerticalAlignment = VerticalAlignment.Center });
                var tb = new TextBlock { Text = " " + s.Name, FontSize = 12 };
                tb.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
                sp.Children.Add(tb);
                Legend.Children.Add(sp);
            }
        SnapTable.ItemsSource = snaps;

        // files read per backup day
        var byDay = snaps.Where(s => s.Start > DateTime.Today.AddDays(-45)).GroupBy(s => s.Start.Date).OrderBy(g => g.Key)
            .Select(g => (g.Key, (double)g.Sum(s => s.Changed), $"{g.Sum(s => s.Changed):N0} files read, {g.Count()} source(s)")).ToList();
        ChangeChart.SetData(byDay);

        Nights();
        FolderSource.ItemsSource = latest.OrderBy(s => SlotOf(s.SourcePath)).Select(s => s.SourcePath).ToList();
        if (FolderSource.Items.Count > 0 && FolderSource.SelectedIndex < 0) FolderSource.SelectedIndex = 0;
        else if (FolderSource.Items.Count == 0) Folders.SetData(new());
    }

    void Nights()
    {
        var history = NightHistory.Load();
        var days = history.ToDictionary(kv => kv.Key, kv => (kv.Value.state, kv.Value.tip));
        int streak = NightHistory.Streak(history);
        Calendar.SetData(days);
        var recent = days.Where(d => d.Key > DateTime.Today.AddDays(-30)).ToList();
        int ok = recent.Count(d => d.Value.Item1 == "ok"), partly = recent.Count(d => d.Value.Item1 == "warn"), bad = recent.Count(d => d.Value.Item1 == "fail");
        StreakText.Text = days.Count == 0 ? "No nightly backups yet."
            : $"Last 30 days: {ok} complete, {partly} partly, {bad} failed · current streak: {streak} complete night{(streak == 1 ? "" : "s")}";
    }


    // ================= biggest folders =================

    void FolderSource_SelectionChanged(object sender, SelectionChangedEventArgs e) { folderPath.Clear(); _ = LoadFolders(); }

    void FolderUp_Click(object sender, RoutedEventArgs e)
    {
        if (folderPath.Count == 0) return;
        folderPath.RemoveAt(folderPath.Count - 1);
        _ = LoadFolders();
    }

    async Task LoadFolders()
    {
        var src = FolderSource.SelectedItem as string;
        var snap = snaps.Where(s => s.SourcePath == src).OrderByDescending(s => s.Start).FirstOrDefault();
        FolderUp.IsEnabled = folderPath.Count > 0;
        if (snap == null) { Folders.SetData(new()); FolderCrumb.Text = ""; return; }
        var sep = snap.IsLinux ? "/" : "\\";
        FolderCrumb.Text = snap.SourcePath.TrimEnd('\\', '/') + (folderPath.Count > 0 ? sep + string.Join(sep, folderPath) : "") + $"   ·   {snap.When}";
        var obj = string.Join("/", new[] { snap.RootObj }.Concat(folderPath));
        var r = await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", Cfg, "ls", "-l", obj });
        var items = r.StdOut.Split('\n').Select(l => LsLine.Match(l.TrimEnd('\r'))).Where(m => m.Success)
            .Select(m =>
            {
                var name = m.Groups[5].Value;
                bool dir = m.Groups[1].Value.StartsWith('d') || name.EndsWith('/');
                return (name: name.TrimEnd('/'), dir, size: long.Parse(m.Groups[2].Value));
            }).OrderByDescending(x => x.size).ToList();
        long total = items.Sum(i => i.size);
        var top = items.Take(18).Select(i => new HBarChart.Item((i.dir ? "\U0001F4C1 " : "") + i.name, i.size,
            total > 0 ? $"{100.0 * i.size / total:0.#}%" : "", i.name, i.dir)).ToList();
        if (items.Count > 18)
        {
            var rest = items.Skip(18).ToList();
            top.Add(new HBarChart.Item($"{rest.Count} other items", rest.Sum(i => i.size), "", null, false));
        }
        Folders.SetData(top);
    }

    // ================= storage =================

    async Task Storage()
    {
        long packed = 0, logical = 0;
        var cs = await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", Cfg, "content", "stats" });
        var mPacked = Regex.Match(cs.All, @"Total Packed:\s+([\d.]+ \w?B)");
        var mBytes = Regex.Match(cs.All, @"Total Bytes:\s+([\d.]+ \w?B)");
        if (mPacked.Success) packed = ParseSize(mPacked.Groups[1].Value);
        if (mBytes.Success) logical = ParseSize(mBytes.Groups[1].Value);
        long versions = snaps.Sum(s => s.Size);
        TStored.Text = packed > 0 ? Fmt.Size(packed) : "–";
        TStoredSub.Text = packed > 0 && versions > 0
            ? $"holds {Fmt.Size(versions)} of versions: {versions / (double)packed:0.#}× smaller thanks to deduplication and compression"
            : "";

        // Drive quota
        try
        {
            var about = await Proc.RunAsync(Paths.Rclone, new[] { "about", Paths.RcloneRemote + ":", "--json" });
            using var j = JsonDocument.Parse(about.StdOut);
            long total = j.RootElement.GetProperty("total").GetInt64(), used = j.RootElement.GetProperty("used").GetInt64();
            long backup = RepoPick.SelectedIndex == 0 ? packed : 0;
            driveOtherFrac = Math.Max(0, used - backup) / (double)total;
            driveBackupFrac = backup / (double)total;
            DriveBackup.Background = Palette.Series(0);
            DriveText.Text = $"{Fmt.Size(used)} used of {Fmt.Size(total)} ({100.0 * used / total:0.#}%)" +
                             (backup > 0 ? $" · this backup {Fmt.Size(backup)} (blue) · everything else in the account (grey)" : "") +
                             $" · {Fmt.Size(total - used)} free";
        }
        catch { DriveText.Text = "Could not read the Drive quota."; driveOtherFrac = driveBackupFrac = 0; }

        var d = Ssd.FindMarked();
        if (d != null)
        {
            ssdFrac = (d.TotalSize - d.AvailableFreeSpace) / (double)d.TotalSize;
            SsdUsed.Background = Palette.Series(2);
            SsdText.Text = $"{Fmt.Size(d.TotalSize - d.AvailableFreeSpace)} used of {Fmt.Size(d.TotalSize)} ({100 * ssdFrac:0.#}%) · {Fmt.Size(d.AvailableFreeSpace)} free · connected as {d.Name.TrimEnd('\\')}";
        }
        else { ssdFrac = 0; SsdText.Text = "Not connected."; }
        LayoutBars();
    }

    void LayoutBars()
    {
        if (DriveOther.Parent is not FrameworkElement host) return;
        double w = Math.Max(0, host.ActualWidth);
        DriveOther.Width = w * driveOtherFrac;
        DriveBackup.Width = Math.Max(driveBackupFrac > 0 ? 3 : 0, w * driveBackupFrac);
        SsdUsed.Width = w * ssdFrac;
    }

    static long ParseSize(string s)
    {
        var m = Regex.Match(s, @"([\d.]+)\s*(B|KB|MB|GB|TB)");
        if (!m.Success) return 0;
        double v = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        return (long)(v * m.Groups[2].Value switch { "KB" => 1e3, "MB" => 1e6, "GB" => 1e9, "TB" => 1e12, _ => 1 });
    }

    public void InvalidateCharts()
    {
        foreach (var c in new FrameworkElement[] { SizeChart, ChangeChart, Calendar, Folders }) c.InvalidateVisual();
        if (loadedOnce) Draw();
    }

    void RepoPick_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) _ = Reload(); }
    void Refresh_Click(object sender, RoutedEventArgs e) => _ = Reload();

    void TableToggle_Click(object sender, RoutedEventArgs e)
    {
        bool table = TableToggle.IsChecked == true;
        SnapTable.Visibility = table ? Visibility.Visible : Visibility.Collapsed;
        SizeChart.Visibility = Legend.Visibility = table ? Visibility.Collapsed : Visibility.Visible;
    }
}
