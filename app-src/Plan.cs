using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BackupApp;

/// <summary>One exclusion rule (gitignore syntax, as Kopia uses it).</summary>
public sealed class Rule : INotifyPropertyChanged
{
    string pattern = "", note = "", group = "";
    bool enabled = true;

    [JsonPropertyName("group")] public string Group { get => group; set => Set(ref group, value ?? ""); }
    [JsonPropertyName("pattern")] public string Pattern { get => pattern; set => Set(ref pattern, (value ?? "").Trim().Replace('\\', '/')); }
    [JsonIgnore] public string Note { get => note; set => Set(ref note, value ?? ""); }
    [JsonPropertyName("note")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NoteJson { get => note.Length == 0 ? null : note; set => Note = value ?? ""; }
    /// <summary>Written only for switched-off rules ("enabled": false); absent means on.</summary>
    [JsonPropertyName("enabled")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? EnabledJson { get => enabled ? null : false; set => Set(ref enabled, value ?? true, nameof(Enabled)); }

    [JsonIgnore] public bool Enabled { get => enabled; set => Set(ref enabled, value); }
    [JsonIgnore] public bool Negated => Pattern.StartsWith('!');
    [JsonIgnore] public string Kind => Negated ? "Keep" : Pattern.EndsWith('/') ? "Folder" : Pattern.Contains('*') || Pattern.Contains('?') ? "Pattern" : "File";
    [JsonIgnore] public string Glyph => Negated ? "\uE73E" : Pattern.EndsWith('/') ? "\uE8B7" : "\uE8A5";
    [JsonIgnore] public string Warning { get => warning; set => Set(ref warning, value); }
    string warning = "";
    /// <summary>Plain-words description, filled in by the editor.</summary>
    [JsonIgnore] public string Info { get => info; set => Set(ref info, value); }
    string info = "";

    public Rule Clone() => new() { Group = Group, Pattern = Pattern, Note = Note, Enabled = Enabled };

    public event PropertyChangedEventHandler? PropertyChanged;
    void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new(name));
        if (name == nameof(Pattern)) { PropertyChanged?.Invoke(this, new(nameof(Kind))); PropertyChanged?.Invoke(this, new(nameof(Glyph))); PropertyChanged?.Invoke(this, new(nameof(Negated))); }
    }
}

/// <summary>A list of rules: either shared by every source of a platform (Source == null) or one source's own.</summary>
public sealed class RuleSet
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("platform")] public string Platform { get; set; } = "windows";
    [JsonPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("enabled")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Enabled { get; set; }
    [JsonPropertyName("rules")] public ObservableCollection<Rule> Rules { get; set; } = new();

    [JsonIgnore] public bool IsShared => Source == null;
    [JsonIgnore] public bool IsWsl => Platform == "wsl";
    [JsonIgnore] public bool IsBackedUp => Source != null && Enabled != false;
    [JsonIgnore] public string Glyph => IsShared ? "\uE71D" : IsWsl ? "\uE756" : Source!.Length <= 3 ? "\uEDA2" : "\uE77B";
    [JsonIgnore] public string Subtitle => IsShared ? $"applies to every {(IsWsl ? "WSL" : "Windows")} source" : Source!;
}

public sealed class Retention
{
    [JsonPropertyName("keepLatest")] public int KeepLatest { get; set; }
    [JsonPropertyName("keepHourly")] public int KeepHourly { get; set; }
    [JsonPropertyName("keepDaily")] public int KeepDaily { get; set; }
    [JsonPropertyName("keepWeekly")] public int KeepWeekly { get; set; }
    [JsonPropertyName("keepMonthly")] public int KeepMonthly { get; set; }
    [JsonPropertyName("keepAnnual")] public int KeepAnnual { get; set; }

    public string Describe()
    {
        var parts = new List<string>();
        if (KeepLatest > 0) parts.Add($"{KeepLatest} latest");
        if (KeepHourly > 0) parts.Add($"{KeepHourly} hourly");
        if (KeepDaily > 0) parts.Add($"{KeepDaily} daily");
        if (KeepWeekly > 0) parts.Add($"{KeepWeekly} weekly");
        if (KeepMonthly > 0) parts.Add($"{KeepMonthly} monthly");
        if (KeepAnnual > 0) parts.Add($"{KeepAnnual} yearly");
        return parts.Count == 0 ? "nothing kept" : string.Join(", ", parts);
    }
}

public sealed class RetentionSet
{
    [JsonPropertyName("drive")] public Retention Drive { get; set; } = new() { KeepLatest = 10, KeepDaily = 30, KeepWeekly = 26, KeepMonthly = 24, KeepAnnual = 5 };
    [JsonPropertyName("ssd")] public Retention Ssd { get; set; } = new() { KeepLatest = 3 };
}

/// <summary>backup-plan.json: what is backed up, what is left out, and how long versions are kept.</summary>
public sealed class BackupPlan
{
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("compression")] public string Compression { get; set; } = "zstd-fastest";
    [JsonPropertyName("retention")] public RetentionSet Retention { get; set; } = new();
    [JsonPropertyName("sets")] public List<RuleSet> Sets { get; set; } = new();

    public static string File => Path.Combine(Paths.Root, "backup-plan.json");
    public static string HistoryDir => Path.Combine(Paths.Root, "plan-history");

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static BackupPlan Load(string? file = null)
    {
        try { return JsonSerializer.Deserialize<BackupPlan>(System.IO.File.ReadAllText(file ?? File), Json) ?? Fallback(); }
        catch { return Fallback(); }
    }

    static BackupPlan Fallback() => new()
    {
        Sets =
        {
            new() { Id = "windows-all", Title = "Everywhere on Windows" },
            new() { Id = "profile", Title = "Your profile", Source = @"C:\Users\FiFo", Enabled = true },
            new() { Id = "d", Title = "Drive D:", Source = @"D:\", Enabled = true },
            new() { Id = "e", Title = "Drive E:", Source = @"E:\", Enabled = true },
            new() { Id = "wsl-all", Title = "Everywhere in WSL", Platform = "wsl" },
            new() { Id = "wsl-home", Title = "WSL home", Platform = "wsl", Source = "/home/ahmed", Enabled = true },
            new() { Id = "wsl-etc", Title = "WSL system settings", Platform = "wsl", Source = "/etc", Enabled = true },
        },
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Saves, keeping the previous version in plan-history (the last 100).</summary>
    public void Save()
    {
        Directory.CreateDirectory(HistoryDir);
        if (System.IO.File.Exists(File))
            System.IO.File.Copy(File, Path.Combine(HistoryDir, $"backup-plan-{DateTime.Now:yyyyMMdd-HHmmss}.json"), true);
        var tmp = File + ".tmp";
        System.IO.File.WriteAllText(tmp, ToJson());
        System.IO.File.Move(tmp, File, true);
        foreach (var old in new DirectoryInfo(HistoryDir).GetFiles("backup-plan-*.json").OrderByDescending(f => f.Name).Skip(100))
            try { old.Delete(); } catch { }
    }

    public static IEnumerable<FileInfo> History() =>
        Directory.Exists(HistoryDir) ? new DirectoryInfo(HistoryDir).GetFiles("backup-plan-*.json").OrderByDescending(f => f.Name) : Enumerable.Empty<FileInfo>();

    public RuleSet? Shared(string platform) => Sets.FirstOrDefault(s => s.IsShared && s.Platform == platform);
    public IEnumerable<RuleSet> Sources(string platform) => Sets.Where(s => s.IsBackedUp && s.Platform == platform);
    public IEnumerable<string> WindowsSources => Sources("windows").Select(s => s.Source!);
    public IEnumerable<string> WslSources => Sources("wsl").Select(s => s.Source!);

    /// <summary>The set a local path belongs to, and the path relative to that source ("/"-separated, no leading slash).</summary>
    public (RuleSet set, string rel)? Locate(string path)
    {
        path = path.Trim().Trim('"');
        var wsl = Regex.Match(path, @"^\\\\wsl(?:\$|\.localhost)\\[^\\]+(\\.*)?$", RegexOptions.IgnoreCase);
        if (wsl.Success) path = (wsl.Groups[1].Value.Length == 0 ? "/" : wsl.Groups[1].Value).Replace('\\', '/');
        bool linux = path.StartsWith('/');
        var cmp = linux ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var norm = linux ? path : path.Replace('/', '\\');
        foreach (var s in Sets.Where(s => s.Source != null && s.IsWsl == linux).OrderByDescending(s => s.Source!.Length))
        {
            var root = s.Source!.TrimEnd('\\', '/');
            var sep = linux ? "/" : "\\";
            if (norm.Equals(root, cmp) || norm.Equals(root + sep, cmp)) return (s, "");
            if (norm.StartsWith(root + sep, cmp)) return (s, norm[(root.Length + 1)..].Replace('\\', '/').TrimEnd('/'));
        }
        return null;
    }

    /// <summary>A rule for a folder or file inside a source: anchored, "/"-separated, folders end in "/".</summary>
    public static string AnchoredPattern(string rel, bool isDir) => "/" + EscapeGlob(rel.Trim('/')) + (isDir ? "/" : "");

    static string EscapeGlob(string s) => Regex.Replace(s, @"[\*\?\[\]\\!#]", m => "\\" + m.Value);
}

/// <summary>Sets the saved plan on every connected backup: Drive and the SSD, Windows and WSL sources.</summary>
public static class PlanApplier
{
    public static async Task<List<string>> ApplyAll(Action<string> log)
    {
        void L(string s) { if (!s.Contains("not actively tested")) log(s); }
        var done = new List<string>();
        if (await Kopia.IsConnected(Paths.DriveConfig))
        {
            L("== Google Drive: Windows sources");
            if ((await Kopia.ApplyPolicies(Paths.DriveConfig, L)).Ok) done.Add("Google Drive"); else L("   failed");
            L("== Google Drive: WSL sources");
            if ((await Proc.RunAsync("wsl.exe", new[] { "-d", "Ubuntu", "-u", "root", "-e", "bash", "/mnt/e/Backup/policies-wsl.sh" }, L)).Ok)
                done.Add("Google Drive (WSL)");
            else L("   failed");
        }
        var d = Ssd.FindMarked();
        if (d != null && await Ssd.IsConnectedTo(d))
        {
            L("== External SSD: Windows sources");
            if ((await Kopia.ApplyPolicies(Paths.SsdConfig, L)).Ok) done.Add("External SSD"); else L("   failed");
            await Runner.WslMount(d);
            L("== External SSD: WSL sources");
            if ((await Proc.RunAsync("wsl.exe", new[] { "-d", "Ubuntu", "-u", "root", "-e", "env", "KOPIA_CONFIG_PATH=/root/.config/kopia/ssd.config",
                    "bash", "/mnt/e/Backup/policies-wsl.sh" }, L)).Ok) done.Add("External SSD (WSL)");
            else L("   failed");
        }
        else L("(the SSD is not connected: it gets the rules at the start of its next full backup)");
        return done;
    }
}

/// <summary>Result of checking one path against the rules.</summary>
public sealed record MatchResult(bool Excluded, Rule? Rule, RuleSet? Set, string? Ancestor);

/// <summary>Evaluates gitignore-style rules the way Kopia does: last matching rule wins, and a path inside an
/// excluded folder is excluded with it (a "!" rule cannot bring it back).</summary>
public sealed class IgnoreMatcher
{
    sealed record Compiled(Rule Rule, RuleSet Set, Regex Re, bool Negate, bool DirOnly, bool Anchored);

    readonly List<Compiled> rules = new();

    public IgnoreMatcher(IEnumerable<(Rule rule, RuleSet set)> rules)
    {
        foreach (var (r, s) in rules)
        {
            if (!r.Enabled || string.IsNullOrWhiteSpace(r.Pattern) || r.Pattern.StartsWith('#')) continue;
            var c = Compile(r, s);
            if (c != null) this.rules.Add(c);
        }
    }

    public static IgnoreMatcher For(BackupPlan plan, RuleSet set)
    {
        var list = new List<(Rule, RuleSet)>();
        if (!set.IsShared && plan.Shared(set.Platform) is { } shared) list.AddRange(shared.Rules.Select(r => (r, shared)));
        list.AddRange(set.Rules.Select(r => (r, set)));
        return new IgnoreMatcher(list);
    }

    static Compiled? Compile(Rule r, RuleSet s)
    {
        var p = r.Pattern;
        bool negate = p.StartsWith('!');
        if (negate) p = p[1..];
        bool dirOnly = p.EndsWith('/');
        p = p.TrimEnd('/');
        if (p.Length == 0) return null;
        bool anchored = p.Contains('/');
        p = p.TrimStart('/');
        try { return new Compiled(r, s, new Regex("^" + GlobToRegex(p) + "$", RegexOptions.CultureInvariant), negate, dirOnly, anchored); }
        catch { return null; }
    }

    public static bool IsValid(string pattern, out string error)
    {
        error = "";
        var p = pattern.TrimStart('!').TrimEnd('/');
        if (p.Trim().Length == 0) { error = "empty"; return false; }
        if (Regex.IsMatch(pattern, @"^[A-Za-z]:")) { error = "write it relative to the source, e.g. /folder/"; return false; }
        try { _ = new Regex(GlobToRegex(p.TrimStart('/'))); return true; }
        catch { error = "not a valid pattern"; return false; }
    }

    static string GlobToRegex(string g)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < g.Length; i++)
        {
            char c = g[i];
            if (c == '\\' && i + 1 < g.Length) { sb.Append(Regex.Escape(g[++i].ToString())); continue; }
            if (c == '*')
            {
                bool dbl = i + 1 < g.Length && g[i + 1] == '*';
                if (dbl)
                {
                    i++;
                    bool slashAfter = i + 1 < g.Length && g[i + 1] == '/';
                    if (slashAfter) { i++; sb.Append("(?:.*/)?"); }
                    else sb.Append(".*");
                }
                else sb.Append("[^/]*");
                continue;
            }
            if (c == '?') { sb.Append("[^/]"); continue; }
            if (c == '[')
            {
                int end = g.IndexOf(']', i + 1);
                if (end > i) { var cls = g[(i + 1)..end]; sb.Append('[').Append(cls.StartsWith('!') ? "^" + cls[1..] : cls).Append(']'); i = end; continue; }
            }
            sb.Append(Regex.Escape(c.ToString()));
        }
        return sb.ToString();
    }

    (bool matched, Compiled? by) Last(string rel, bool isDir)
    {
        Compiled? hit = null;
        var name = rel.Contains('/') ? rel[(rel.LastIndexOf('/') + 1)..] : rel;
        foreach (var c in rules)
        {
            if (c.DirOnly && !isDir) continue;
            if (c.Re.IsMatch(c.Anchored ? rel : name)) hit = c;
        }
        return (hit != null && !hit.Negate, hit);
    }

    /// <summary>Checks a path relative to its source ("a/b/c", no leading slash).</summary>
    public MatchResult Check(string rel, bool isDir)
    {
        rel = rel.Trim('/');
        if (rel.Length == 0) return new(false, null, null, null);
        var parts = rel.Split('/');
        for (int i = 1; i < parts.Length; i++)
        {
            var anc = string.Join('/', parts.Take(i));
            var (ex, by) = Last(anc, true);
            if (ex) return new(true, by!.Rule, by.Set, anc);
        }
        var (excluded, rule) = Last(rel, isDir);
        return new(excluded, rule?.Rule, rule?.Set, null);
    }

    /// <summary>True when this one rule (ignoring the others) matches the path.</summary>
    public static bool RuleMatches(Rule r, string rel, bool isDir)
    {
        var c = Compile(r, new RuleSet());
        if (c == null || (c.DirOnly && !isDir)) return false;
        rel = rel.Trim('/');
        var name = rel.Contains('/') ? rel[(rel.LastIndexOf('/') + 1)..] : rel;
        return c.Re.IsMatch(c.Anchored ? rel : name);
    }
}
