using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Microsoft.Win32;

namespace BackupApp;

/// <summary>Small helpers to build the restore tool windows in code, styled like the rest of the app.</summary>
static class Ui
{
    public static Window Window(Window? owner, string title, double w, double h)
    {
        var win = new Window { Title = title, Width = w, Height = h, WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen };
        if (owner is { IsVisible: true }) win.Owner = owner;
        win.SetResourceReference(Control.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        return win;
    }

    public static TextBlock Text(string s, string style = "", double size = 0)
    {
        var t = new TextBlock { Text = s, TextWrapping = TextWrapping.Wrap };
        if (style.Length > 0) t.Style = (Style)Application.Current.FindResource(style);
        if (size > 0) t.FontSize = size;
        return t;
    }

    public static Button Button(string s, RoutedEventHandler click, bool accent = false)
    {
        var b = new Button { Content = s, Margin = new Thickness(0, 0, 8, 0) };
        if (accent) b.Style = (Style)Application.Current.FindResource("Accent");
        b.Click += click;
        return b;
    }

    public static GridViewColumn Col(string header, string path, double width) =>
        new() { Header = header, DisplayMemberBinding = new Binding(path), Width = width };

    /// <summary>One-line text prompt. Returns null when cancelled.</summary>
    public static string? Ask(Window? owner, string title, string prompt, string value)
    {
        var w = Window(owner, title, 460, 200);
        w.ResizeMode = ResizeMode.NoResize;
        var box = new TextBox { Text = value, Margin = new Thickness(0, 10, 0, 16) };
        string? result = null;
        var ok = Button("OK", (_, _) => { result = box.Text.Trim(); w.DialogResult = true; }, accent: true);
        ok.IsDefault = true;
        var cancel = Button("Cancel", (_, _) => w.DialogResult = false);
        cancel.IsCancel = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        var p = new StackPanel { Margin = new Thickness(24) };
        p.Children.Add(Text(prompt)); p.Children.Add(box); p.Children.Add(buttons);
        w.Content = p;
        w.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return w.ShowDialog() == true && !string.IsNullOrEmpty(result) ? result : null;
    }
}

public sealed record Found(string Path, bool IsDir, long Size, string Modified)
{
    public string SizeText => IsDir ? "folder" : Fmt.Size(Size);
    public string Name => System.IO.Path.GetFileName(Path.TrimEnd('/'));
}

public sealed record FileVersion(string From, string To, long Size, string Modified, string ObjId, Snap Snap)
{
    public string SizeText => Fmt.Size(Size);
    public string Span => From == To ? From : $"{From} → {To}";
}

static class KopiaLs
{
    // -rw-rw-rw-  5002 2026-12-18 21:39:21 -03 4dfa76850a2fa12c89fee720a158db17   a/b/new.bin
    public static readonly Regex Line = new(@"^(\S+)\s+(\d+)\s+(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)\s+\S+\s+(\S+)\s+(.+)$", RegexOptions.Compiled);

    public static string Join(params string[] parts) => string.Join("/", parts.Where(p => p.Length > 0).Select(p => p.Trim('/')));

    /// <summary>Path of a local file inside a Windows source, with forward slashes; null when outside it.</summary>
    public static string? Rel(string source, string local)
    {
        var s = source.TrimEnd('\\') + "\\";
        if (local.Equals(source.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return "";
        return local.StartsWith(s, StringComparison.OrdinalIgnoreCase) ? local[s.Length..].Replace('\\', '/') : null;
    }

    /// <summary>
    /// How many reads Kopia runs at once against a repository. Kopia 0.23.1's rclone storage tells rclone to forget its
    /// folder cache before every read (repo/blob/rclone/rclone_storage.go, GetBlob → vfs/forget), so each read on Drive
    /// first re-lists the repository's 4,096 shard folders: 6-8 s for a read of a few hundred bytes. Running more reads
    /// at once hides that wait: measured 2026-12-19, 32 at a time restored 363 git objects 3.75x faster than Kopia's
    /// default 8 (2.63 vs 0.70 reads/s), with no errors. The SSD repository is local, so it keeps the default.
    /// </summary>
    public static int Parallel(string cfg) =>
        string.Equals(Path.GetFullPath(cfg), Path.GetFullPath(Paths.DriveConfig), StringComparison.OrdinalIgnoreCase) ? 32 : 8;

    public static string ParallelArg(string cfg) => "--parallel=" + Parallel(cfg);

    /// <summary>Kopia restore options that make it print "Processed 5 (1 KB) of 10 (10.5 KB) 105.1 B/s (9.3%) remaining 1m30s." every second.</summary>
    public static readonly string[] ProgressArgs = { "--progress", "--progress-update-interval=1s" };

    /// <param name="announce">show it in the tray (off when it is one step of a task that already shows itself, e.g. the drill)</param>
    /// <param name="progress">percentage, Kopia's time left and the progress line, as they come</param>
    public static async Task<RunResult> Restore(string cfg, string obj, string dest, CancellationToken ct = default, bool announce = true,
                                                Action<double?, TimeSpan?, string>? progress = null)
    {
        using var act = announce ? new RunningTask("Restoring " + Path.GetFileName(dest.TrimEnd('\\', '/')), key: null) : null;
        var r = await Proc.RunAsync(Paths.Kopia,
            new[] { "--config-file", cfg, "snapshot", "restore", obj, dest, "--overwrite-files", ParallelArg(cfg) }.Concat(ProgressArgs), // not "=true": Kopia 0.23.1 misreads it
            line =>
            {
                var text = line.TrimStart('\r').Trim();
                double? pct = KopiaPercent(text);
                TimeSpan? left = KopiaLeft(text);
                act?.Update(pct, text, left);
                progress?.Invoke(pct, left, text);
            }, null, ct);
        if (r.Ok) act?.Succeeded();
        return r;
    }

    /// <summary>The percentage in a Kopia progress line ("… 34.5%"), if any.</summary>
    public static double? KopiaPercent(string line)
    {
        var m = Regex.Match(line, @"(\d+(?:\.\d+)?)%");
        return m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? Math.Min(100, v) : null;
    }

    /// <summary>Kopia's own time left in a restore progress line ("remaining 1m30s"), if any.</summary>
    public static TimeSpan? KopiaLeft(string line)
    {
        var m = Regex.Match(line, @"remaining ((?:\d+(?:\.\d+)?[dhms])+)");
        return m.Success ? Fmt.ParseDuration(m.Groups[1].Value) : null;
    }
}

// ============================================================ search one backup

public sealed class SearchWindow
{
    readonly string cfg; readonly Snap snap; readonly List<Snap> all; readonly Window win;
    readonly TextBox query = new() { Width = 320 };
    readonly TextBlock status;
    readonly ListView results = new() { SelectionMode = SelectionMode.Single };
    readonly ObservableCollection<Found> found = new();
    CancellationTokenSource? cts;

    public SearchWindow(Window owner, string cfg, Snap snap, List<Snap> all)
    {
        this.cfg = cfg; this.snap = snap; this.all = all;
        win = Ui.Window(owner, "Search the backup", 900, 620);
        status = Ui.Text("", "Dim");
        var head = Ui.Text($"Searching the backup of {snap.SourcePath} from {snap.When}. Use * and ? as wildcards, or type part of a name.", "Dim");
        var go = Ui.Button("Search", (_, _) => _ = Search(), accent: true); go.IsDefault = true;
        var stop = Ui.Button("Stop", (_, _) => cts?.Cancel());
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 12) };
        query.Margin = new Thickness(0, 0, 8, 0);
        bar.Children.Add(query); bar.Children.Add(go); bar.Children.Add(stop);

        var gv = new GridView();
        gv.Columns.Add(Ui.Col("Path", "Path", 520)); gv.Columns.Add(Ui.Col("Size", "SizeText", 100)); gv.Columns.Add(Ui.Col("Modified", "Modified", 170));
        results.View = gv; results.ItemsSource = found;
        results.MouseDoubleClick += (_, _) => Versions();

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        actions.Children.Add(Ui.Button("All versions…", (_, _) => Versions()));
        actions.Children.Add(Ui.Button("Restore to…", async (_, _) => await RestoreTo(), accent: true));

        var g = new Grid { Margin = new Thickness(24) };
        foreach (var h in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
            g.RowDefinitions.Add(new RowDefinition { Height = h });
        Grid.SetRow(bar, 1); Grid.SetRow(results, 2); Grid.SetRow(status, 3); Grid.SetRow(actions, 4);
        status.Margin = new Thickness(0, 8, 0, 0);
        g.Children.Add(head); g.Children.Add(bar); g.Children.Add(results); g.Children.Add(status); g.Children.Add(actions);
        win.Content = g;
        win.Closed += (_, _) => cts?.Cancel();
        win.Loaded += (_, _) => query.Focus();
    }

    public void Show() => win.Show();

    async Task Search()
    {
        var q = query.Text.Trim();
        if (q.Length == 0) return;
        cts?.Cancel();
        cts = new CancellationTokenSource();
        var ct = cts.Token;
        found.Clear();
        var pattern = q.Contains('*') || q.Contains('?')
            ? new Regex("^" + Regex.Escape(q).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase)
            : new Regex(Regex.Escape(q), RegexOptions.IgnoreCase);
        long seen = 0;
        var batch = new List<Found>();
        var last = DateTime.Now;
        status.Text = "Searching…";
        var r = await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", cfg, "ls", "-r", "-l", snap.RootObj }, line =>
        {
            seen++;
            var m = KopiaLs.Line.Match(line.TrimEnd('\r'));
            if (m.Success)
            {
                var path = m.Groups[5].Value;
                bool dir = path.EndsWith('/');
                if (pattern.IsMatch(Path.GetFileName(path.TrimEnd('/'))))
                    lock (batch) batch.Add(new Found(path, dir, long.Parse(m.Groups[2].Value), m.Groups[3].Value));
            }
            if ((DateTime.Now - last).TotalMilliseconds > 400)
            {
                last = DateTime.Now;
                win.Dispatcher.BeginInvoke(() => Flush(batch, seen, false));
            }
        }, null, ct);
        Flush(batch, seen, true);
        status.Text = ct.IsCancellationRequested ? $"Stopped after {seen:N0} items: {found.Count:N0} found."
            : r.Ok ? $"Searched {seen:N0} items: {found.Count:N0} found." + (found.Count >= 5000 ? " Showing the first 5,000; refine the search." : "")
            : "Search failed: " + r.All.Trim().Split('\n').LastOrDefault();
    }

    void Flush(List<Found> batch, long seen, bool final)
    {
        lock (batch)
        {
            foreach (var f in batch) if (found.Count < 5000) found.Add(f);
            batch.Clear();
        }
        if (!final) status.Text = $"Searching… {seen:N0} items, {found.Count:N0} found";
    }

    void Versions()
    {
        if (results.SelectedItem is not Found f || f.IsDir) { status.Text = "Pick a file to see its versions."; return; }
        new VersionsWindow(win, cfg, snap.SourcePath, f.Path, all).Show();
    }

    async Task RestoreTo()
    {
        if (results.SelectedItem is not Found f) { status.Text = "Pick a file or folder first."; return; }
        var dlg = new OpenFolderDialog { Title = "Restore to this folder" };
        if (dlg.ShowDialog(win) != true) return;
        var dest = Path.Combine(dlg.FolderName, f.Name);
        status.Text = $"Restoring to {dest}…";
        var r = await KopiaLs.Restore(cfg, KopiaLs.Join(snap.RootObj, f.Path), dest);
        status.Text = r.Ok ? $"Restored to {dest}" : "Restore failed: " + r.All.Trim().Split('\n').LastOrDefault();
        if (r.Ok) Proc.Open(dlg.FolderName);
    }
}

// ============================================================ every version of one file

public sealed class VersionsWindow
{
    readonly string cfg; readonly string rel; readonly Window win;
    readonly ListView list = new() { SelectionMode = SelectionMode.Single };
    readonly TextBlock status;
    readonly List<Snap> snaps;

    public VersionsWindow(Window owner, string cfg, string source, string rel, List<Snap> all)
    {
        this.cfg = cfg; this.rel = rel.TrimStart('/');
        snaps = all.Where(s => s.SourcePath == source).OrderBy(s => s.Start).ToList();
        win = Ui.Window(owner, "Versions of " + Path.GetFileName(rel), 820, 480);
        status = Ui.Text("Reading every backup…", "Dim");
        var head = Ui.Text($"{source.TrimEnd('\\', '/')}{(source.StartsWith('/') ? "/" : "\\")}{this.rel.Replace('/', source.StartsWith('/') ? '/' : '\\')}", "H2");
        var gv = new GridView();
        gv.Columns.Add(Ui.Col("In the backups from", "Span", 330)); gv.Columns.Add(Ui.Col("Size", "SizeText", 100)); gv.Columns.Add(Ui.Col("File modified", "Modified", 170));
        list.View = gv;
        list.MouseDoubleClick += async (_, _) => await Open();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        actions.Children.Add(Ui.Button("Open", async (_, _) => await Open()));
        actions.Children.Add(Ui.Button("Restore to…", async (_, _) => await RestoreTo(), accent: true));
        var g = new Grid { Margin = new Thickness(24) };
        foreach (var h in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
            g.RowDefinitions.Add(new RowDefinition { Height = h });
        list.Margin = new Thickness(0, 12, 0, 8);
        Grid.SetRow(list, 1); Grid.SetRow(status, 2); Grid.SetRow(actions, 3);
        g.Children.Add(head); g.Children.Add(list); g.Children.Add(status); g.Children.Add(actions);
        win.Content = g;
        win.Loaded += async (_, _) => await Load();
    }

    public void Show() => win.Show();

    async Task Load()
    {
        var parent = rel.Contains('/') ? rel[..rel.LastIndexOf('/')] : "";
        var name = rel[(rel.LastIndexOf('/') + 1)..];
        var hits = new (Snap s, long size, string mod, string obj)?[snaps.Count];
        using var gate = new SemaphoreSlim(4);
        int done = 0;
        await Task.WhenAll(snaps.Select(async (s, i) =>
        {
            await gate.WaitAsync();
            try
            {
                var r = await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", cfg, "ls", "-l", KopiaLs.Join(s.RootObj, parent) });
                foreach (var line in r.StdOut.Split('\n'))
                {
                    var m = KopiaLs.Line.Match(line.TrimEnd('\r'));
                    if (m.Success && m.Groups[5].Value == name) { hits[i] = (s, long.Parse(m.Groups[2].Value), m.Groups[3].Value, m.Groups[4].Value); break; }
                }
            }
            finally
            {
                gate.Release();
                var n = Interlocked.Increment(ref done);
                _ = win.Dispatcher.BeginInvoke(() => status.Text = $"Reading every backup… {n} of {snaps.Count}");
            }
        }));
        var versions = new List<FileVersion>();
        foreach (var h in hits)
        {
            if (h is not { } x) continue;
            if (versions.Count > 0 && versions[^1].ObjId == x.obj) versions[^1] = versions[^1] with { To = x.s.When };
            else versions.Add(new FileVersion(x.s.When, x.s.When, x.size, x.mod, x.obj, x.s));
        }
        versions.Reverse();
        list.ItemsSource = versions;
        int missing = hits.Count(h => h == null);
        status.Text = $"{versions.Count} different version(s) in {snaps.Count - missing} of {snaps.Count} backups." +
                      (missing > 0 ? $" The file is not in {missing} backup(s) (it did not exist yet, was deleted, or was left out)." : "");
    }

    async Task Open()
    {
        if (list.SelectedItem is not FileVersion v) return;
        var dir = Path.Combine(Path.GetTempPath(), "BackupRestore", v.Snap.Id[..8]);
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, Path.GetFileName(rel));
        status.Text = "Restoring a copy to open…";
        var r = await KopiaLs.Restore(cfg, KopiaLs.Join(v.Snap.RootObj, rel), target);
        status.Text = r.Ok ? $"Opened a copy from {v.Span}" : "Failed: " + r.All.Trim().Split('\n').LastOrDefault();
        if (r.Ok) Proc.Open(target);
    }

    async Task RestoreTo()
    {
        if (list.SelectedItem is not FileVersion v) { status.Text = "Pick a version first."; return; }
        var dlg = new SaveFileDialog { Title = "Restore this version as", FileName = Path.GetFileName(rel) };
        if (dlg.ShowDialog(win) != true) return;
        status.Text = "Restoring…";
        var r = await KopiaLs.Restore(cfg, KopiaLs.Join(v.Snap.RootObj, rel), dlg.FileName);
        status.Text = r.Ok ? $"Restored to {dlg.FileName}" : "Failed: " + r.All.Trim().Split('\n').LastOrDefault();
    }
}

// ============================================================ compare two backups

public sealed class CompareWindow
{
    readonly string cfg; readonly Snap older, newer; readonly Window win;
    readonly ListView list = new() { SelectionMode = SelectionMode.Single };
    readonly TextBlock status, summary;
    readonly ComboBox kind = new() { Width = 150, Margin = new Thickness(0, 0, 8, 0) };
    readonly TextBox filter = new() { Width = 260 };
    List<DiffItem> items = new();
    readonly CancellationTokenSource cts = new();

    public CompareWindow(Window owner, string cfg, Snap a, Snap b)
    {
        this.cfg = cfg;
        (older, newer) = a.Start <= b.Start ? (a, b) : (b, a);
        win = Ui.Window(owner, "Compare backups", 980, 640);
        summary = Ui.Text($"{older.SourcePath}: {older.When} → {newer.When}", "H2");
        status = Ui.Text("Comparing…", "Dim");
        foreach (var k in new[] { "Everything", "Added", "Deleted", "Changed" }) kind.Items.Add(k);
        kind.SelectedIndex = 0;
        kind.SelectionChanged += (_, _) => Apply();
        filter.TextChanged += (_, _) => Apply();
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 12) };
        bar.Children.Add(kind); bar.Children.Add(filter);
        bar.Children.Add(new TextBlock { Text = "  filter by path", VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 });
        var gv = new GridView();
        var glyph = new GridViewColumn { Header = "", Width = 36 };
        var f = new FrameworkElementFactory(typeof(TextBlock));
        f.SetBinding(TextBlock.TextProperty, new Binding("Glyph"));
        f.SetValue(TextBlock.StyleProperty, Application.Current.FindResource("Icon"));
        glyph.CellTemplate = new DataTemplate { VisualTree = f };
        gv.Columns.Add(glyph);
        gv.Columns.Add(Ui.Col("What", "KindText", 90)); gv.Columns.Add(Ui.Col("Path", "Path", 560));
        gv.Columns.Add(Ui.Col("Size", "SizeText", 100)); gv.Columns.Add(Ui.Col("", "Info", 140));
        list.View = gv;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        actions.Children.Add(Ui.Button("Restore the older version to…", async (_, _) => await RestoreTo(older)));
        actions.Children.Add(Ui.Button("Restore the newer version to…", async (_, _) => await RestoreTo(newer), accent: true));
        var g = new Grid { Margin = new Thickness(24) };
        foreach (var h in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
            g.RowDefinitions.Add(new RowDefinition { Height = h });
        status.Margin = new Thickness(0, 8, 0, 0);
        Grid.SetRow(bar, 1); Grid.SetRow(list, 2); Grid.SetRow(status, 3); Grid.SetRow(actions, 4);
        g.Children.Add(summary); g.Children.Add(bar); g.Children.Add(list); g.Children.Add(status); g.Children.Add(actions);
        win.Content = g;
        win.Closed += (_, _) => cts.Cancel();
        win.Loaded += async (_, _) => await Load();
    }

    public void Show() => win.Show();

    async Task Load()
    {
        var (all, stats) = await KopiaX.Diff(cfg, older.RootObj, newer.RootObj, 50000, cts.Token);
        items = all;
        Apply();
        if (cts.IsCancellationRequested) return;
        status.Text = stats is { } s
            ? $"Files: {s.Added:N0} added, {s.Removed:N0} deleted, {s.Modified:N0} changed · folders: {s.DirsAdded:N0} added, {s.DirsRemoved:N0} deleted." +
              (all.Count >= 50000 ? " Showing the first 50,000 changes." : "")
            : $"{all.Count:N0} changes.";
    }

    void Apply()
    {
        var k = kind.SelectedIndex switch { 1 => "added", 2 => "removed", 3 => "changed", _ => null };
        var t = filter.Text.Trim();
        list.ItemsSource = items.Where(i => (k == null || i.Kind == k) && (t.Length == 0 || i.Path.Contains(t, StringComparison.OrdinalIgnoreCase))).Take(20000).ToList();
    }

    async Task RestoreTo(Snap from)
    {
        if (list.SelectedItem is not DiffItem d) { status.Text = "Pick a file or folder first."; return; }
        var dlg = new OpenFolderDialog { Title = $"Restore the version from {from.When} into this folder" };
        if (dlg.ShowDialog(win) != true) return;
        var dest = Path.Combine(dlg.FolderName, Path.GetFileName(d.Path.TrimEnd('/')));
        status.Text = "Restoring…";
        var r = await KopiaLs.Restore(cfg, KopiaLs.Join(from.RootObj, d.Path), dest);
        status.Text = r.Ok ? $"Restored to {dest}" : "Failed (it may not exist in that backup): " + r.All.Trim().Split('\n').LastOrDefault();
        if (r.Ok) Proc.Open(dlg.FolderName);
    }
}

// ============================================================ project restore drill

public static class Drill
{
    public static string ResultFile => Path.Combine(Paths.Root, "last-drill.json");
    public sealed record Result(DateTime Finished, bool Ok, string Project, string Summary, string Log);

    public static Result? Load() { try { return JsonSerializer.Deserialize<Result>(File.ReadAllText(ResultFile)); } catch { return null; } }

    static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
        { "node_modules", "AppData", "bin", "obj", "build", "dist", "target", "$RECYCLE.BIN", "System Volume Information", "GDrive", ".venv", "venv" };

    /// <summary>Git repositories in the backed-up Windows folders, up to 4 levels deep.</summary>
    static List<string> FindRepos(IEnumerable<string> roots)
    {
        var repos = new List<string>();
        foreach (var root in roots)
        {
            var queue = new Queue<(string dir, int depth)>();
            queue.Enqueue((root, 0));
            while (queue.Count > 0 && repos.Count < 500)
            {
                var (dir, depth) = queue.Dequeue();
                try
                {
                    if (depth > 0 && Directory.Exists(Path.Combine(dir, ".git"))) { repos.Add(dir); continue; }
                    if (depth >= 4) continue;
                    foreach (var sub in new DirectoryInfo(dir).EnumerateDirectories())
                        if (!sub.Name.StartsWith('.') && !Skip.Contains(sub.Name) && !sub.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            queue.Enqueue((sub.FullName, depth + 1));
                }
                catch { }
            }
        }
        return repos;
    }

    static Task<RunResult> Git(string dir, params string[] args) =>
        Proc.RunAsync("git.exe", new[] { "-c", "safe.directory=*", "-C", dir }.Concat(args));

    /// <summary>Restores one random git project from the latest Drive backup to a temporary folder and checks it with git.</summary>
    /// <param name="progress">overall percentage, time left (when known) and what is happening</param>
    public static async Task<bool> Run(Action<string> log, CancellationToken ct = default, Action<double?, TimeSpan?, string>? progress = null)
    {
        progress?.Invoke(1, null, "Looking for git projects");
        var cfg = Paths.DriveConfig;
        var plan = BackupPlan.Load();
        var sources = plan.WindowsSources.ToList();
        log("Looking for git projects in " + string.Join(", ", sources));
        var repos = FindRepos(sources).OrderBy(_ => Random.Shared.Next()).ToList();
        log($"   {repos.Count} found");
        var snaps = await Kopia.Snapshots(cfg);
        string? project = null, obj = null; Snap? snap = null; long size = 0;
        foreach (var repo in repos.Take(12))
        {
            var src = sources.Where(s => KopiaLs.Rel(s, repo) != null).OrderByDescending(s => s.Length).FirstOrDefault();
            if (src == null) continue;
            var latest = snaps.Where(s => s.SourcePath.TrimEnd('\\') == src.TrimEnd('\\')).MaxBy(s => s.Start);
            if (latest == null) continue;
            var rel = KopiaLs.Rel(src, repo)!;
            var parent = rel.Contains('/') ? rel[..rel.LastIndexOf('/')] : "";
            var name = rel[(rel.LastIndexOf('/') + 1)..];
            var r = await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", cfg, "ls", "-l", KopiaLs.Join(latest.RootObj, parent) }, null, null, ct);
            var hit = r.StdOut.Split('\n').Select(l => KopiaLs.Line.Match(l.TrimEnd('\r'))).FirstOrDefault(m => m.Success && m.Groups[5].Value.TrimEnd('/') == name);
            if (hit == null) { log($"   {repo}: not in the backup (left out?), trying another"); continue; }
            size = long.Parse(hit.Groups[2].Value);
            if (size > 1_500_000_000) { log($"   {repo}: {Fmt.Size(size)}, too big for a drill, trying another"); continue; }
            (project, obj, snap) = (repo, KopiaLs.Join(latest.RootObj, rel), latest);
            break;
        }
        if (project == null) { log("No suitable project found."); return Save(false, "", "no suitable git project found", log); }

        var dest = Path.Combine(Path.GetTempPath(), "BackupDrill", Path.GetFileName(project) + "-" + DateTime.Now.ToString("HHmmss"));
        try
        {
            log($"Restoring {project} ({Fmt.Size(size)}) from the backup of {snap!.When} to {dest}");
            var sw = Stopwatch.StartNew();
            // the restore is most of the drill: 5-90 %, with Kopia's own time left
            var rr = await KopiaLs.Restore(cfg, obj!, dest, ct, announce: false,
                progress: (p, left, text) => progress?.Invoke(5 + 0.85 * (p ?? 0), left, $"Restoring {Path.GetFileName(project)}: {text}"));
            // with --progress the output holds every progress line: keep the last few, where the error is
            if (!rr.Ok) { log("Restore failed: " + string.Join(" | ", rr.All.Trim().Split('\n').TakeLast(3).Select(x => x.Trim()))); return Save(false, project, "restore failed", log); }
            progress?.Invoke(90, null, "Checking the restored copy with git fsck");
            log($"   restored in {sw.Elapsed:m\\:ss}");
            var fsck = await Git(dest, "fsck", "--full", "--no-progress");
            log("git fsck: " + (fsck.Ok ? "no problems" : fsck.All.Trim()));
            var head = await Git(dest, "log", "-1", "--format=%h %cd %s", "--date=format:%Y-%m-%d %H:%M");
            log("Latest commit in the restored copy: " + head.StdOut.Trim());
            var local = await Git(project, "log", "-1", "--format=%h %cd %s", "--date=format:%Y-%m-%d %H:%M");
            log("Latest commit on this PC now:       " + local.StdOut.Trim());
            var st = await Git(dest, "status", "--porcelain");
            var lines = st.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            int deleted = lines.Count(l => l.StartsWith(" D"));
            int modified = lines.Count(l => l.StartsWith(" M"));
            log($"git status in the restored copy: {lines.Length} entries ({deleted} tracked files missing, {modified} differing from the last commit)");
            if (deleted > 0)
                foreach (var l in lines.Where(l => l.StartsWith(" D")).Take(15)) log("   missing: " + l[3..]);
            bool ok = fsck.Ok && head.Ok && head.StdOut.Trim().Length > 0;
            var summary = ok
                ? $"{Path.GetFileName(project)}: restored ({Fmt.Size(size)}), git history intact" + (deleted > 0 ? $", {deleted} tracked file(s) left out by the exclusion rules" : "")
                : $"{Path.GetFileName(project)}: git found problems in the restored copy";
            return Save(ok, project, summary, log);
        }
        finally
        {
            try { DeleteTree(dest); log("Removed the temporary copy."); } catch (Exception x) { log("Could not remove the temporary copy: " + x.Message); }
        }
    }

    static void DeleteTree(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(dir, true);
    }

    static bool Save(bool ok, string project, string summary, Action<string> log)
    {
        File.WriteAllText(ResultFile, JsonSerializer.Serialize(new Result(DateTime.Now, ok, project, summary, "")));
        log((ok ? "PASS " : "FAIL ") + summary);
        return ok;
    }
}
