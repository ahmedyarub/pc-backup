using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace BackupApp;

public sealed class NonEmptyToVisible : IValueConverter
{
    public object Convert(object v, Type t, object p, CultureInfo c) => string.IsNullOrEmpty(v as string) ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>A rule set in the left-hand list.</summary>
public sealed class SetItem : INotifyPropertyChanged
{
    public RuleSet Set { get; }
    public SetItem(RuleSet s) => Set = s;
    public string Glyph => Set.Glyph;
    public string Title => Set.Title + (Set.IsShared || Set.Enabled != false ? "" : " (not backed up)");
    public string Subtitle => Set.Subtitle;
    public string Count => Set.Rules.Count.ToString();
    public void Refresh() { foreach (var p in new[] { nameof(Title), nameof(Count) }) PropertyChanged?.Invoke(this, new(p)); }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>A folder or file found by "What a rule matches".</summary>
public sealed class FoundItem : INotifyPropertyChanged
{
    public string Path { get; init; } = "";
    public bool IsDir { get; init; }
    public string Glyph => IsDir ? "\uE8B7" : "\uE8A5";
    long? size;
    public long? Size { get => size; set { size = value; PropertyChanged?.Invoke(this, new(nameof(SizeText))); } }
    public string SizeText => size == null ? "…" : Fmt.Size(size.Value);
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>A node of the folder browser.</summary>
sealed record Node(string Full, string Rel, bool IsDir, RuleSet Set);

public partial class ExclusionsPage : UserControl
{
    BackupPlan plan = new();
    string savedJson = "";
    RuleSet? cur;
    ICollectionView? view;
    readonly ObservableCollection<SetItem> setItems = new();
    readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(350) };
    readonly DispatcherTimer testDebounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
    CancellationTokenSource? findCts;
    bool applying;

    static string AppliedFile => Path.Combine(Paths.Root, "plan-applied.json");

    public ExclusionsPage()
    {
        InitializeComponent();
        SetList.ItemsSource = setItems;
        debounce.Tick += (_, _) => { debounce.Stop(); AfterChange(); };
        testDebounce.Tick += (_, _) => { testDebounce.Stop(); RunTest(); };
        Load(BackupPlan.Load());
    }

    public bool IsDirty => plan.ToJson() != savedJson;

    // ================= loading and change tracking =================

    void Load(BackupPlan p, bool markSaved = true)
    {
        var keep = cur?.Id;
        plan = p;
        if (markSaved) savedJson = plan.ToJson();
        setItems.Clear();
        foreach (var s in plan.Sets)
        {
            setItems.Add(new SetItem(s));
            s.Rules.CollectionChanged += Rules_CollectionChanged;
            foreach (var r in s.Rules) r.PropertyChanged += Rule_PropertyChanged;
            Validate(s);
        }
        SetList.SelectedItem = setItems.FirstOrDefault(i => i.Set.Id == keep) ?? setItems.FirstOrDefault();
        UpdateDirty();
    }

    void Rules_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null) foreach (Rule r in e.NewItems) r.PropertyChanged += Rule_PropertyChanged;
        if (e.OldItems != null) foreach (Rule r in e.OldItems) r.PropertyChanged -= Rule_PropertyChanged;
        debounce.Stop(); debounce.Start();
    }

    void Rule_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Rule.Info) or nameof(Rule.Warning)) return;
        debounce.Stop(); debounce.Start();
    }

    void AfterChange()
    {
        foreach (var s in plan.Sets) Validate(s);
        foreach (var i in setItems) i.Refresh();
        UpdateDirty();
        RefreshTree();
        if (TestPath.Text.Length > 0) RunTest();
    }

    void UpdateDirty()
    {
        var json = plan.ToJson();
        bool dirty = json != savedJson;
        SaveBtn.IsEnabled = RevertBtn.IsEnabled = dirty;
        int total = plan.Sets.Sum(s => s.Rules.Count), warnings = plan.Sets.Sum(s => s.Rules.Count(r => r.Warning.Length > 0));
        string applied = "";
        try
        {
            if (File.Exists(AppliedFile))
            {
                var j = System.Text.Json.JsonDocument.Parse(File.ReadAllText(AppliedFile)).RootElement;
                var when = j.GetProperty("when").GetDateTime();
                bool same = j.GetProperty("json").GetString() == savedJson;
                applied = same ? $"applied to the backups {Fmt.When(when)}" : "saved, but not applied to the backups yet";
            }
            else applied = "not applied from this page yet";
        }
        catch { }
        DirtyText.Text = (dirty ? $"{Changes()} not saved · " : "") + $"{total} rules in {plan.Sets.Count} lists · {applied}"
                         + (warnings > 0 ? $" · {warnings} warning{(warnings == 1 ? "" : "s")}" : "");
        DirtyText.SetResourceReference(TextBlock.ForegroundProperty, dirty ? "Warn" : "TextFillColorSecondaryBrush");
    }

    string Changes()
    {
        var saved = BackupPlanFromJson(savedJson);
        static IEnumerable<string> Keys(BackupPlan p) => p.Sets.SelectMany(s => s.Rules.Select(r => $"{s.Id}\u0001{r.Pattern}\u0001{r.Enabled}\u0001{r.Note}\u0001{r.Group}"))
            .Concat(p.Sets.Select(s => $"set\u0001{s.Id}\u0001{s.Source}\u0001{s.Enabled}"));
        var a = Keys(saved).ToHashSet(); var b = Keys(plan).ToHashSet();
        int n = a.Except(b).Count() + b.Except(a).Count();
        n = Math.Max(1, (n + 1) / 2);
        return n == 1 ? "1 change" : $"{n} changes";
    }

    static BackupPlan BackupPlanFromJson(string json)
    {
        var tmp = Path.GetTempFileName();
        try { File.WriteAllText(tmp, json); return BackupPlan.Load(tmp); }
        finally { File.Delete(tmp); }
    }

    // ================= explanations and warnings =================

    void Validate(RuleSet set)
    {
        var shared = set.IsShared ? null : plan.Shared(set.Platform);
        var seen = new HashSet<string>();
        for (int i = 0; i < set.Rules.Count; i++)
        {
            var r = set.Rules[i];
            r.Info = Explain(r, set);
            string w = "";
            if (!IgnoreMatcher.IsValid(r.Pattern, out var err)) w = "Not a valid rule: " + err;
            else if (!seen.Add(r.Pattern)) w = "Listed twice in this list";
            else if (shared != null && shared.Rules.Any(x => x.Enabled && x.Pattern == r.Pattern)) w = $"Already in “{shared.Title}”";
            else if (r.Negated && r.Enabled)
            {
                // a Keep rule cannot bring back something inside a folder that is left out entirely
                var body = r.Pattern[1..].Trim('/');
                if (body.Contains('/') && body.IndexOfAny(new[] { '*', '?', '[' }) < 0)
                {
                    var parent = body.Contains('/') ? body[..body.LastIndexOf('/')] : "";
                    var before = new List<(Rule, RuleSet)>();
                    if (shared != null) before.AddRange(shared.Rules.Select(x => (x, shared)));
                    before.AddRange(set.Rules.Take(i).Select(x => (x, set)));
                    var m = new IgnoreMatcher(before).Check(parent, true);
                    if (parent.Length > 0 && m.Excluded)
                        w = $"Has no effect: “{(m.Ancestor ?? parent)}” is left out entirely, so nothing inside it can be kept";
                }
            }
            else if (!r.Negated && r.Enabled && !set.IsShared && !set.IsWsl && r.Pattern.StartsWith('/') && r.Pattern.EndsWith('/')
                     && r.Pattern.Trim('/').IndexOfAny(new[] { '*', '?', '[' }) < 0)
            {
                var full = Path.Combine(set.Source!, r.Pattern.Trim('/').Replace('/', '\\'));
                try { if (Directory.Exists(Path.Combine(full, ".git"))) w = "This folder is a git project: its source code would not be backed up"; } catch { }
            }
            r.Warning = w;
        }
    }

    static string Explain(Rule r, RuleSet set)
    {
        var p = r.Pattern;
        if (p.Length == 0) return "";
        bool keep = p.StartsWith('!');
        var body = keep ? p[1..] : p;
        bool dir = body.EndsWith('/');
        var core = body.TrimEnd('/');
        bool anchored = core.Contains('/');
        core = core.TrimStart('/');
        bool wild = core.IndexOfAny(new[] { '*', '?', '[' }) >= 0;
        string Disp(string s) => set.IsWsl ? s : s.Replace('/', '\\');
        string root = set.IsShared ? (set.IsWsl ? "<source>/" : "<source>\\") : set.Source!.TrimEnd('\\', '/') + (set.IsWsl ? "/" : "\\");
        string text;
        if (!anchored)
            text = dir ? (wild ? $"Every folder matching “{core}”, at any depth" : $"Every folder named “{core}”, at any depth")
                       : (wild ? $"Every file or folder matching “{core}”, at any depth" : $"Anything named “{core}”, at any depth");
        else if (core.EndsWith("/*") && !core[..^2].Contains('*'))
            text = $"Everything directly inside {root}{Disp(core[..^2])}";
        else if (core.Contains("**"))
            text = $"Anything matching {root}{Disp(core)} at any depth";
        else if (wild)
            text = dir ? $"Folders matching {root}{Disp(core)}" : $"Anything matching {root}{Disp(core)}";
        else
            text = dir ? $"The folder {root}{Disp(core)}" : $"{root}{Disp(core)}";
        if (set.IsShared) text += set.IsWsl ? " (every WSL source)" : " (every Windows source)";
        return keep ? "Back up again: " + char.ToLower(text[0]) + text[1..] : text;
    }

    // ================= rule sets =================

    void SetList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        cur = (SetList.SelectedItem as SetItem)?.Set;
        if (cur == null) return;
        view = CollectionViewSource.GetDefaultView(cur.Rules);
        view.GroupDescriptions.Clear();
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Rule.Group)));
        ApplyFilter();
        Grid.ItemsSource = view;
        SourceOn.Visibility = RemoveSourceBtn.Visibility = cur.IsShared ? Visibility.Collapsed : Visibility.Visible;
        SourceOn.IsChecked = cur.Enabled != false;
        SetHelp.Text = cur.IsShared
            ? $"These rules apply inside every {(cur.IsWsl ? "WSL" : "Windows")} source. A rule without a leading / matches at any depth; one with a leading / starts at each source's top."
            : $"Rules for {cur.Source} only (on top of “{plan.Shared(cur.Platform)?.Title}”). A leading / means the top of {cur.Source}; a trailing / means folders only; ! brings something back; the last matching rule wins.";
        treeBuiltFor = null;
        if (Tabs.SelectedIndex == 1) BuildTree();
        UpdateFindRule();
    }

    void SourceOn_Click(object sender, RoutedEventArgs e)
    {
        if (cur == null || cur.IsShared) return;
        cur.Enabled = SourceOn.IsChecked == true;
        AfterChange();
    }

    void AddSource_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Back up this folder or drive" };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        var path = dlg.FolderName.TrimEnd('\\');
        if (path.Length == 2) path += "\\";
        var existing = plan.Sets.FirstOrDefault(s => s.Source != null && string.Equals(s.Source.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        if (existing != null) { SetList.SelectedItem = setItems.First(i => i.Set == existing); return; }
        if (plan.Locate(path) is { } inside)
        {
            MessageBox.Show(Window.GetWindow(this), $"{path} is already backed up as part of {inside.set.Source}.\n\nUse the rules of that source to leave parts of it out.",
                "Add source", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var set = new RuleSet
        {
            Id = "src-" + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(path.ToLowerInvariant())))[..8].ToLowerInvariant(),
            Title = path.Length <= 3 ? $"Drive {path[..2]}" : Path.GetFileName(path),
            Platform = "windows", Source = path, Enabled = true,
        };
        var idx = plan.Sets.FindLastIndex(s => s.Platform == "windows") + 1;
        plan.Sets.Insert(idx, set);
        set.Rules.CollectionChanged += Rules_CollectionChanged;
        var item = new SetItem(set);
        setItems.Insert(idx, item);
        SetList.SelectedItem = item;
        AfterChange();
    }

    void RemoveSource_Click(object sender, RoutedEventArgs e)
    {
        if (cur == null || cur.IsShared) return;
        if (MessageBox.Show(Window.GetWindow(this), $"Stop backing up {cur.Source} and delete its {cur.Rules.Count} rules?\n\nIts existing backups stay until retention removes them. Nothing is changed until you save.",
                "Remove source", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        int i = plan.Sets.IndexOf(cur);
        plan.Sets.Remove(cur);
        setItems.RemoveAt(i);
        SetList.SelectedIndex = Math.Min(i, setItems.Count - 1);
        AfterChange();
    }

    // ================= rules grid =================

    void ApplyFilter()
    {
        if (view == null) return;
        var q = Search.Text.Trim();
        view.Filter = q.Length == 0 ? null : o => o is Rule r &&
            (r.Pattern.Contains(q, StringComparison.OrdinalIgnoreCase) || r.Note.Contains(q, StringComparison.OrdinalIgnoreCase)
             || r.Group.Contains(q, StringComparison.OrdinalIgnoreCase) || r.Info.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    void Search_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    IEnumerable<Rule> Selected => Grid.SelectedItems.OfType<Rule>().ToList();

    void AddRule_Click(object sender, RoutedEventArgs e)
    {
        if (cur == null) return;
        var after = Grid.SelectedItem as Rule;
        var r = new Rule { Group = after?.Group ?? "My rules" };
        int idx = after != null ? cur.Rules.IndexOf(after) + 1 : cur.Rules.Count;
        cur.Rules.Insert(idx, r);
        Search.Text = "";
        Grid.SelectedItem = r;
        Grid.ScrollIntoView(r);
        Grid.UpdateLayout();
        Grid.CurrentCell = new DataGridCellInfo(r, Grid.Columns[2]);
        Grid.BeginEdit();
    }

    void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Leave this folder out of the backup", InitialDirectory = cur?.IsWsl == false ? cur.Source : null };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true) AddPath(dlg.FolderName, true);
    }

    void AddFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Leave this file out of the backup", Multiselect = true, InitialDirectory = cur?.IsWsl == false ? cur.Source : null };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true) foreach (var f in dlg.FileNames) AddPath(f, false);
    }

    void AddPath(string path, bool isDir)
    {
        if (plan.Locate(path) is not { } loc || loc.rel.Length == 0)
        {
            MessageBox.Show(Window.GetWindow(this), $"{path} is not inside a backed-up source, so it is already left out.", "Exclusions",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var pattern = BackupPlan.AnchoredPattern(loc.rel, isDir);
        var r = loc.set.Rules.FirstOrDefault(x => x.Pattern == pattern);
        if (r == null) { r = new Rule { Pattern = pattern, Group = "Left out by hand" }; loc.set.Rules.Add(r); }
        r.Enabled = true;
        SetList.SelectedItem = setItems.First(i => i.Set == loc.set);
        Grid.SelectedItem = r;
        Grid.ScrollIntoView(r);
    }

    static readonly (string name, string[] patterns)[] Presets =
    {
        ("JavaScript and web", new[] { "node_modules/", ".next/", ".nuxt/", ".svelte-kit/", ".angular/cache/", ".turbo/", ".parcel-cache/", ".yarn/cache/", ".pnpm-store/", ".vite/" }),
        ("Python", new[] { ".venv/", "venv/", "__pycache__/", "*.pyc", ".mypy_cache/", ".pytest_cache/", ".ruff_cache/", ".tox/", ".ipynb_checkpoints/" }),
        ("Java, Kotlin and Android", new[] { ".gradle/", ".kotlin/", ".cxx/", ".externalNativeBuild/", "target/" }),
        (".NET, C++ and Rust", new[] { "obj/", ".vs/", "target/", "cmake-build-*/", "_deps/" }),
        ("Build output (check first: some projects keep sources in these)", new[] { "bin/", "build/", "dist/", "out/" }),
        ("App caches", new[] { "Cache/", ".cache/", "GPUCache/", "Code Cache/", "CachedData/", "Crashpad/" }),
        ("Virtual machines and disk images", new[] { "*.vhd", "*.vhdx", "*.vmdk", "*.vdi", "*.qcow2", "*.iso" }),
        ("Temporary files", new[] { "*.tmp", "*.temp", "~$*", "Thumbs.db", "*.crdownload", "*.part" }),
    };

    void Presets_Click(object sender, RoutedEventArgs e)
    {
        if (cur == null) return;
        var menu = new ContextMenu { PlacementTarget = PresetBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (name, pats) in Presets)
        {
            var missing = pats.Where(p => !cur.Rules.Any(r => r.Pattern == p) && !(plan.Shared(cur.Platform)?.Rules.Any(r => r.Pattern == p) ?? false)).ToList();
            var item = new MenuItem
            {
                Header = $"{name}  ({(missing.Count == 0 ? "all present" : $"adds {missing.Count}")})",
                IsEnabled = missing.Count > 0, ToolTip = string.Join("  ", pats),
            };
            item.Click += (_, _) =>
            {
                foreach (var p in missing) cur.Rules.Add(new Rule { Pattern = p, Group = name.Split(" (")[0] });
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (cur == null) return;
        var sel = Selected.ToList();
        if (sel.Count == 0) return;
        if (sel.Count > 5 && MessageBox.Show(Window.GetWindow(this), $"Delete {sel.Count} rules? (Nothing changes until you save.)", "Exclusions",
                MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        foreach (var r in sel) cur.Rules.Remove(r);
    }

    void MoveUp_Click(object sender, RoutedEventArgs e) => Move(-1);
    void MoveDown_Click(object sender, RoutedEventArgs e) => Move(1);

    void Move(int dir)
    {
        if (cur == null || Grid.SelectedItem is not Rule r) return;
        int i = cur.Rules.IndexOf(r), j = i + dir;
        if (j < 0 || j >= cur.Rules.Count) return;
        r.Group = cur.Rules[j].Group; // stay next to the neighbour in the grouped view
        cur.Rules.Move(i, j);
        Grid.SelectedItem = r;
    }

    void RuleToggle_Click(object sender, RoutedEventArgs e) { debounce.Stop(); debounce.Start(); }

    void Grid_CellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (cur != null && e.Row.Item is Rule r && r.Pattern.Length == 0 && e.Column == Grid.Columns[2]) cur.Rules.Remove(r);
            view?.Refresh();
        }, DispatcherPriority.Background);
    }

    void Grid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && !IsEditing()) { Delete_Click(sender, e); e.Handled = true; }
    }

    bool IsEditing() => Keyboard.FocusedElement is TextBox;

    void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateFindRule();

    // ================= save, apply, history =================

    void Save_Click(object sender, RoutedEventArgs e) => Save();

    public bool Save()
    {
        Grid.CommitEdit(DataGridEditingUnit.Row, true);
        foreach (var s in plan.Sets) foreach (var r in s.Rules.Where(r => r.Pattern.Length == 0).ToList()) s.Rules.Remove(r);
        var bad = plan.Sets.SelectMany(s => s.Rules.Where(r => !IgnoreMatcher.IsValid(r.Pattern, out _)).Select(r => $"{s.Title}: {r.Pattern}")).ToList();
        if (bad.Count > 0)
        {
            MessageBox.Show(Window.GetWindow(this), "Fix these rules first:\n\n" + string.Join("\n", bad.Take(10)), "Exclusions", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        plan.Retention = BackupPlan.Load().Retention; // retention is edited in Settings: keep what is on disk
        plan.Save();
        savedJson = plan.ToJson();
        UpdateDirty();
        return true;
    }

    void Revert_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(Window.GetWindow(this), $"Throw away {Changes()}?", "Exclusions", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        Load(BackupPlan.Load());
    }

    void History_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = HistoryBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var files = BackupPlan.History().Take(40).ToList();
        if (files.Count == 0) menu.Items.Add(new MenuItem { Header = "No earlier versions yet (one is kept on every save)", IsEnabled = false });
        foreach (var f in files)
        {
            var p = BackupPlan.Load(f.FullName);
            var stamp = DateTime.TryParseExact(f.Name["backup-plan-".Length..^5], "yyyyMMdd-HHmmss", null, DateTimeStyles.None, out var t) ? t : f.LastWriteTime;
            var item = new MenuItem { Header = $"{Fmt.When(stamp)}  ·  {p.Sets.Sum(s => s.Rules.Count)} rules" , ToolTip = "Load this version into the editor (save to keep it)" };
            item.Click += (_, _) => { Load(p, markSaved: false); };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var open = new MenuItem { Header = "Open the history folder" };
        open.Click += (_, _) => { Directory.CreateDirectory(BackupPlan.HistoryDir); Proc.Open(BackupPlan.HistoryDir); };
        menu.Items.Add(open);
        menu.IsOpen = true;
    }

    async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (applying) return;
        if (IsDirty && !Save()) return;
        applying = true;
        ApplyBtn.IsEnabled = false;
        ApplyExpander.Visibility = Visibility.Visible;
        ApplyExpander.IsExpanded = true;
        ApplyLog.Clear();
        void L(string s) => Dispatcher.BeginInvoke(() => { ApplyLog.AppendText(s.TrimStart('\r') + "\n"); ApplyLog.ScrollToEnd(); });
        try
        {
            var done = await PlanApplier.ApplyAll(L);
            if (done.Count > 0)
            {
                File.WriteAllText(AppliedFile, System.Text.Json.JsonSerializer.Serialize(new { when = DateTime.Now, json = savedJson, to = done }));
                L($"Applied to: {string.Join(", ", done)}");
            }
            else L("No backup is connected, so nothing was applied. The rules are saved and are used by the next backup.");
        }
        catch (Exception x) { L("Failed: " + x.Message); }
        finally { applying = false; ApplyBtn.IsEnabled = true; UpdateDirty(); }
    }

    // ================= folder browser =================

    string? treeBuiltFor;
    bool treeShowFiles;

    void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != Tabs) return;
        if (Tabs.SelectedIndex == 1) BuildTree();
        if (Tabs.SelectedIndex == 3) UpdateFindRule();
    }

    void ShowFiles_Click(object sender, RoutedEventArgs e) { treeBuiltFor = null; BuildTree(); }

    void BuildTree()
    {
        if (cur == null) return;
        var key = cur.Id + (ShowFiles.IsChecked == true);
        if (treeBuiltFor == key) return;
        treeBuiltFor = key;
        treeShowFiles = ShowFiles.IsChecked == true;
        Tree.Items.Clear();
        var roots = cur.IsShared ? plan.Sources(cur.Platform).ToList() : new List<RuleSet> { cur };
        foreach (var s in roots)
        {
            var full = s.IsWsl ? @"\\wsl.localhost\Ubuntu" + s.Source!.Replace('/', '\\') : s.Source!;
            var item = MakeItem(new Node(full, "", true, s), s.Source!);
            Tree.Items.Add(item);
            if (roots.Count == 1) item.IsExpanded = true;
        }
    }

    TreeViewItem MakeItem(Node n, string name)
    {
        var item = new TreeViewItem { Tag = n };
        item.Header = Header(n, name);
        if (n.IsDir) { item.Items.Add("…"); item.Expanded += Item_Expanded; }
        return item;
    }

    object Header(Node n, string name)
    {
        var m = IgnoreMatcher.For(plan, n.Set).Check(n.Rel, n.IsDir);
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Opacity = m.Excluded ? 0.45 : 1 };
        sp.Children.Add(new TextBlock { Style = (Style)FindResource("Icon"), Text = n.IsDir ? "\uE8B7" : "\uE8A5", Margin = new Thickness(0, 0, 8, 0) });
        sp.Children.Add(new TextBlock { Text = name, TextDecorations = m.Excluded ? TextDecorations.Strikethrough : null });
        string tag = m.Excluded ? (m.Ancestor != null ? "" : $"left out by {m.Rule?.Pattern}") : m.Rule?.Negated == true ? $"kept by {m.Rule.Pattern}" : "";
        if (tag.Length > 0)
            sp.Children.Add(new TextBlock { Text = "   " + tag, Style = (Style)FindResource("Dim"), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center,
                Foreground = m.Excluded ? (Brush)FindResource("TextFillColorSecondaryBrush") : (Brush)FindResource("Good") });
        return sp;
    }

    static readonly EnumerationOptions Enum1 = new() { IgnoreInaccessible = true, AttributesToSkip = 0, RecurseSubdirectories = false };

    async void Item_Expanded(object sender, RoutedEventArgs e)
    {
        if (sender is not TreeViewItem item || e.OriginalSource != item || item.Tag is not Node n) return;
        if (!(item.Items.Count == 1 && item.Items[0] is string)) return;
        var show = treeShowFiles;
        var entries = await Task.Run(() =>
        {
            try
            {
                var di = new DirectoryInfo(n.Full);
                var dirs = di.EnumerateDirectories("*", Enum1).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).Select(d => (d.Name, true, d.Attributes.HasFlag(FileAttributes.ReparsePoint))).ToList();
                var files = show ? di.EnumerateFiles("*", Enum1).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Take(500).Select(f => (f.Name, false, false)).ToList()
                                 : new List<(string, bool, bool)>();
                return dirs.Concat(files).ToList();
            }
            catch { return new List<(string Name, bool, bool)>(); }
        });
        item.Items.Clear();
        foreach (var (name, isDir, link) in entries)
        {
            var rel = n.Rel.Length == 0 ? name : n.Rel + "/" + name;
            var child = MakeItem(new Node(Path.Combine(n.Full, name), rel, isDir && !link, n.Set), link ? name + "  ↪ (link, not followed)" : name);
            item.Items.Add(child);
        }
        if (entries.Count == 0) item.Items.Add(new TreeViewItem { Header = new TextBlock { Text = "(empty or not readable)", Style = (Style)FindResource("Dim") }, IsEnabled = false });
    }

    void RefreshTree()
    {
        void Walk(ItemCollection items)
        {
            foreach (var o in items)
            {
                if (o is not TreeViewItem t || t.Tag is not Node n) continue;
                var name = ((t.Header as StackPanel)?.Children[1] as TextBlock)?.Text ?? Path.GetFileName(n.Full);
                t.Header = Header(n, name);
                Walk(t.Items);
            }
        }
        Walk(Tree.Items);
        ShowNode();
    }

    void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e) => ShowNode();

    Node? SelectedNode => (Tree.SelectedItem as TreeViewItem)?.Tag as Node;

    void ShowNode()
    {
        var n = SelectedNode;
        LeaveOutBtn.IsEnabled = BackUpAgainBtn.IsEnabled = n != null && n.Rel.Length > 0;
        if (n == null) { NodePath.Text = ""; NodeState.Text = "Pick a folder or file."; return; }
        NodePath.Text = n.Full;
        var m = IgnoreMatcher.For(plan, n.Set).Check(n.Rel, n.IsDir);
        NodeState.Text = n.Rel.Length == 0 ? "The top of a backed-up source." : Describe(m);
        LeaveOutBtn.IsEnabled = n.Rel.Length > 0 && !m.Excluded;
        BackUpAgainBtn.IsEnabled = n.Rel.Length > 0 && m.Excluded;
    }

    static string Describe(MatchResult m) =>
        !m.Excluded ? (m.Rule?.Negated == true ? $"Backed up: brought back by “{m.Rule.Pattern}” ({m.Set?.Title})." : "Backed up.")
        : m.Ancestor != null ? $"Left out, because it is inside “{m.Ancestor}”, which “{m.Rule?.Pattern}” ({m.Set?.Title}) leaves out."
        : $"Left out by “{m.Rule?.Pattern}” ({m.Set?.Title}).";

    void LeaveOut_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedNode is not { } n || n.Rel.Length == 0) return;
        var pattern = BackupPlan.AnchoredPattern(n.Rel, n.IsDir);
        var keep = n.Set.Rules.FirstOrDefault(r => r.Pattern == "!" + pattern);
        if (keep != null) n.Set.Rules.Remove(keep);           // it was brought back by hand: just undo that
        else n.Set.Rules.Add(new Rule { Pattern = pattern, Group = "Left out by hand" });
        AfterChange();
    }

    void BackUpAgain_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedNode is not { } n || n.Rel.Length == 0) return;
        var m = IgnoreMatcher.For(plan, n.Set).Check(n.Rel, n.IsDir);
        if (!m.Excluded) return;
        if (m.Ancestor != null)
        {
            MessageBox.Show(Window.GetWindow(this), $"This is inside “{m.Ancestor}”, which is left out entirely (rule “{m.Rule?.Pattern}”).\n\nSelect that folder and choose Back up again first.",
                "Exclusions", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var pattern = BackupPlan.AnchoredPattern(n.Rel, n.IsDir);
        if (m.Set == n.Set && m.Rule?.Pattern == pattern) n.Set.Rules.Remove(m.Rule);   // a rule just for this item: delete it
        else n.Set.Rules.Add(new Rule { Pattern = "!" + pattern, Group = "Brought back by hand", Note = $"overrides {m.Rule?.Pattern}" });
        AfterChange();
    }

    // ================= test a path =================

    void TestPath_TextChanged(object sender, TextChangedEventArgs e) { testDebounce.Stop(); testDebounce.Start(); }

    void TestPickFolder_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(Window.GetWindow(this)) == true) TestPath.Text = d.FolderName;
    }

    void TestPickFile_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog();
        if (d.ShowDialog(Window.GetWindow(this)) == true) TestPath.Text = d.FileName;
    }

    void RunTest()
    {
        var path = TestPath.Text.Trim().Trim('"');
        TestAll.ItemsSource = null;
        TestAllTitle.Visibility = Visibility.Collapsed;
        if (path.Length == 0) { TestCard.Visibility = Visibility.Collapsed; return; }
        TestCard.Visibility = Visibility.Visible;
        var loc = plan.Locate(path);
        if (loc == null)
        {
            Verdict(false, "Not backed up", "It is not inside any source that is backed up (" +
                string.Join(", ", plan.Sets.Where(s => s.IsBackedUp).Select(s => s.Source)) + ").");
            return;
        }
        var (set, rel) = loc.Value;
        bool isDir = path.EndsWith('\\') || path.EndsWith('/') || Directory.Exists(path);
        var m = IgnoreMatcher.For(plan, set).Check(rel, isDir);
        bool exists = Directory.Exists(path) || File.Exists(path);
        Verdict(!m.Excluded, m.Excluded ? "Left out" : "Backed up",
            $"In {set.Source} ({set.Title}){(exists ? "" : ", although nothing exists at that path now")}. " + Describe(m));

        var all = new List<string>();
        var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var lists = new List<RuleSet>();
        if (plan.Shared(set.Platform) is { } sh) lists.Add(sh);
        lists.Add(set);
        for (int i = 1; i <= parts.Length; i++)
        {
            var sub = string.Join('/', parts.Take(i));
            bool subDir = i < parts.Length || isDir;
            foreach (var l in lists)
                foreach (var r in l.Rules.Where(r => r.Enabled && IgnoreMatcher.RuleMatches(r, sub, subDir)))
                    all.Add($"{r.Pattern,-40} {(r.Negated ? "brings back" : "leaves out")} {(i < parts.Length ? sub + "/" : "it")}   ({l.Title})");
        }
        if (all.Count > 0) { TestAll.ItemsSource = all; TestAllTitle.Visibility = Visibility.Visible; }
    }

    void Verdict(bool backedUp, string title, string why)
    {
        TestVerdict.Text = title;
        TestWhy.Text = why;
        var b = (Brush)FindResource(backedUp ? "Good" : "Idle");
        TestDot.Fill = b; TestIcon.Foreground = b;
        TestIcon.Text = backedUp ? "\uE73E" : "\uE711";
    }

    // ================= what a rule matches =================

    void UpdateFindRule()
    {
        var r = Grid.SelectedItem as Rule;
        FindBtn.IsEnabled = r != null && r.Pattern.Length > 0 && findCts == null;
        FindRule.Text = r == null ? "Select a rule on the Rules tab" : r.Pattern;
        if (findCts == null) FindStatus.Text = r == null ? "" : $"Looks through {(cur?.IsShared == true ? "every source" : cur?.Source)} on disk now and lists what this rule matches (stopping at matched folders).";
    }

    async void Find_Click(object sender, RoutedEventArgs e)
    {
        if (cur == null || Grid.SelectedItem is not Rule rule) return;
        var roots = cur.IsShared ? plan.Sources(cur.Platform).ToList() : new List<RuleSet> { cur };
        var found = new ObservableCollection<FoundItem>();
        FindList.ItemsSource = found;
        findCts = new CancellationTokenSource();
        var ct = findCts.Token;
        FindBtn.IsEnabled = false; StopFindBtn.IsEnabled = true;
        int folders = 0;
        var started = DateTime.Now;
        var ui = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        ui.Tick += (_, _) => FindStatus.Text = $"Looking… {folders:N0} folders read, {found.Count:N0} matches, {Fmt.Size(found.Sum(f => f.Size ?? 0))} so far";
        ui.Start();
        try
        {
            await Task.Run(() =>
            {
                foreach (var s in roots)
                {
                    var matcher = IgnoreMatcher.For(plan, s);
                    var top = s.IsWsl ? @"\\wsl.localhost\Ubuntu" + s.Source!.Replace('/', '\\') : s.Source!;
                    var queue = new Queue<(string full, string rel)>();
                    queue.Enqueue((top, ""));
                    while (queue.Count > 0 && !ct.IsCancellationRequested && found.Count < 5000)
                    {
                        var (full, rel) = queue.Dequeue();
                        folders++;
                        IEnumerable<FileSystemInfo> entries;
                        try { entries = new DirectoryInfo(full).EnumerateFileSystemInfos("*", Enum1).ToList(); } catch { continue; }
                        foreach (var fi in entries)
                        {
                            if (ct.IsCancellationRequested) break;
                            bool dir = fi is DirectoryInfo && !fi.Attributes.HasFlag(FileAttributes.ReparsePoint);
                            var r = rel.Length == 0 ? fi.Name : rel + "/" + fi.Name;
                            if (IgnoreMatcher.RuleMatches(rule, r, dir))
                            {
                                var item = new FoundItem { Path = fi.FullName, IsDir = dir, Size = dir ? null : ((FileInfo)fi).Length };
                                Dispatcher.Invoke(() => found.Add(item));
                                continue;
                            }
                            if (dir && !matcher.Check(r, true).Excluded) queue.Enqueue((fi.FullName, r));
                        }
                    }
                }
            }, ct);
            // sizes of the matched folders
            foreach (var f in found.Where(f => f.IsDir).ToList())
            {
                if (ct.IsCancellationRequested) break;
                f.Size = await Task.Run(() => FolderSize(f.Path, ct), ct);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            ui.Stop();
            long total = found.Sum(f => f.Size ?? 0);
            FindStatus.Text = $"{(ct.IsCancellationRequested ? "Stopped" : "Done")}: {found.Count:N0} matches, {Fmt.Size(total)}" +
                              $" (left out of every backup by this rule) · {folders:N0} folders read in {Fmt.Span(DateTime.Now - started)}" +
                              (found.Count >= 5000 ? " · showing the first 5,000" : "");
            findCts = null;
            StopFindBtn.IsEnabled = false;
            UpdateFindRule();
        }
    }

    static long FolderSize(string dir, CancellationToken ct)
    {
        long sum = 0;
        try
        {
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                if (ct.IsCancellationRequested) break;
                sum += f.Length;
            }
        }
        catch { }
        return sum;
    }

    void StopFind_Click(object sender, RoutedEventArgs e) => findCts?.Cancel();

    void FindList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindList.SelectedItem is FoundItem f)
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{f.Path}\"");
    }
}
