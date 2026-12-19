using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;

namespace BackupApp;

/// <summary>Nightly results per day, read from the nightly-*.log files (shared by Overview and Insights).</summary>
public static class NightHistory
{
    /// <summary>Day → (state "ok" | "warn" | "fail", tooltip text). A later, better result on the same day wins.</summary>
    public static Dictionary<DateTime, (string state, string tip)> Load()
    {
        var days = new Dictionary<DateTime, (string state, string tip)>();
        string? live = Progress.Load()?.Log; // the run going on now has no result yet
        try
        {
            foreach (var f in new DirectoryInfo(Paths.Logs).GetFiles("nightly-*.log").OrderBy(f => f.Name))
            {
                var m = Regex.Match(f.Name, @"nightly-(\d{8})-(\d{4})");
                if (!m.Success) continue;
                var when = DateTime.ParseExact(m.Groups[1].Value + m.Groups[2].Value, "yyyyMMddHHmm", null);
                string tail;
                using (var s = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (s.Length > 4096) s.Seek(-4096, SeekOrigin.End);
                    tail = new StreamReader(s).ReadToEnd();
                }
                var done = Regex.Match(tail, @"Done: (.+)");
                var result = done.Success ? done.Groups[1].Value.Trim() : "did not finish";
                var lr = new LastRun(result, when, f.FullName);
                string state = !done.Success && string.Equals(live, f.FullName, StringComparison.OrdinalIgnoreCase) ? "run"
                             : lr.Ok ? "ok" : lr.OnlyImagesFailed || result == "cancelled" ? "warn" : "fail";
                if (state == "run") { if (!days.ContainsKey(when.Date)) days[when.Date] = (state, $"{when:HH:mm}: running now"); continue; }
                if (!days.TryGetValue(when.Date, out var prev) || Rank(state) > Rank(prev.state))
                    days[when.Date] = (state, $"{when:HH:mm}: {lr.Plain}");
            }
        }
        catch { }
        return days;
    }

    public static int Rank(string s) => s switch { "ok" => 3, "warn" => 2, "fail" => 1, _ => 0 };

    /// <summary>Complete nights in a row, ending today (or yesterday if today has no run yet).</summary>
    public static int Streak(Dictionary<DateTime, (string state, string tip)> days)
    {
        int streak = 0;
        for (var d = DateTime.Today; streak < 3650; d = d.AddDays(-1))
        {
            if (days.TryGetValue(d, out var v) && v.state == "ok") streak++;
            else if (d == DateTime.Today && (!days.TryGetValue(d, out var t) || t.state == "run")) continue;
            else break;
        }
        return streak;
    }

    public static Brush StateBrush(string? state) => state switch
    {
        "ok" => (Brush)Application.Current.FindResource("Good"),
        "warn" => (Brush)Application.Current.FindResource("Warn"),
        "fail" => (Brush)Application.Current.FindResource("Bad"),
        "run" => (Brush)Application.Current.FindResource("Info"),
        _ => Palette.Grid,
    };
}

/// <summary>The last N nights as a row of squares coloured by result (status colours), with weekday letters under them.</summary>
public sealed class NightStrip : ChartBase
{
    public Dictionary<DateTime, (string state, string tip)> Days { get; set; } = new();
    public int Count { get; set; } = 14;
    public HashSet<DateTime> Skipped { get; set; } = new();

    public void SetData(Dictionary<DateTime, (string, string)> d) { Days = d; InvalidateVisual(); }

    protected override Size MeasureOverride(Size s) => new(0, 34);

    protected override void OnRender(DrawingContext dc)
    {
        double W = ActualWidth;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, W, ActualHeight));
        const double gap = 3;
        double cell = Math.Clamp((W - gap * (Count - 1)) / Count, 8, 22);
        var today = DateTime.Today;
        (DateTime day, string tip)? hit = null;
        for (int i = 0; i < Count; i++)
        {
            var day = today.AddDays(-(Count - 1 - i));
            var r = new Rect(i * (cell + gap), 0, cell, Math.Min(cell, 16));
            Days.TryGetValue(day, out var v);
            dc.DrawRoundedRectangle(NightHistory.StateBrush(v.state), day == today ? new Pen(Palette.TextDim, 1) : null, r, 3, 3);
            var t = Txt(day.ToString("ddd")[..1], 10);
            dc.DrawText(t, new Point(r.Left + (cell - t.Width) / 2, r.Bottom + 3));
            if (Mouse is { } m && m.X >= r.Left - gap / 2 && m.X <= r.Right + gap / 2)
                hit = (day, v.tip ?? (day == today ? "No run yet today" : "No backup"));
        }
        if (hit is { } h && Mouse is { } mp)
            Tip(dc, mp, new List<(string, Brush?)> { (h.day.ToString("dddd d MMMM"), null), (h.tip, null) });
    }
}

/// <summary>A small single-series line (no axes): one value per day, with the latest value marked and a hover tooltip.</summary>
public sealed class Sparkline : ChartBase
{
    public List<(DateTime x, double y)> Points { get; set; } = new();
    public int Slot { get; set; }
    public Func<double, string> Format { get; set; } = v => Fmt.Size((long)v);
    public string Empty { get; set; } = "";

    public void SetData(List<(DateTime, double)> p) { Points = p.OrderBy(q => q.Item1).ToList(); InvalidateVisual(); }

    protected override Size MeasureOverride(Size s) => new(0, 38);

    protected override void OnRender(DrawingContext dc)
    {
        double W = ActualWidth, H = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, W, H));
        if (Points.Count < 2)
        {
            if (Empty.Length > 0) { var e = Txt(Empty, 11.5); dc.DrawText(e, new Point(0, (H - e.Height) / 2)); }
            return;
        }
        double pad = 5, max = Points.Max(p => p.y), min = Points.Min(p => p.y);
        if (max - min < max * 0.02) { min = max * 0.9; } // nearly flat: keep it in the middle instead of a jagged line
        var x0 = Points[0].x; var x1 = Points[^1].x;
        double PX(DateTime d) => pad + (W - 2 * pad) * (d - x0).TotalSeconds / Math.Max(1, (x1 - x0).TotalSeconds);
        double PY(double v) => pad + (H - 2 * pad) * (1 - (v - min) / Math.Max(1e-9, max - min));
        var brush = Palette.Series(Slot);
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new Point(PX(Points[0].x), PY(Points[0].y)), false, false);
            foreach (var p in Points.Skip(1)) c.LineTo(new Point(PX(p.x), PY(p.y)), true, true);
        }
        dc.DrawGeometry(null, new Pen(brush, 2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, g);
        var last = Points[^1];
        dc.DrawEllipse(brush, new Pen(Palette.Surface, 2), new Point(PX(last.x), PY(last.y)), 4, 4);
        if (Mouse is { } m)
        {
            var near = Points.OrderBy(p => Math.Abs(PX(p.x) - m.X)).First();
            dc.DrawLine(new Pen(Palette.TextDim, 1) { DashStyle = DashStyles.Dash }, new Point(PX(near.x), 0), new Point(PX(near.x), H));
            dc.DrawEllipse(brush, new Pen(Palette.Surface, 2), new Point(PX(near.x), PY(near.y)), 4, 4);
            Tip(dc, m, new List<(string, Brush?)> { (near.x.ToString("ddd d MMM"), null), (Format(near.y), brush) });
        }
    }
}

/// <summary>
/// One horizontal bar split into parts (e.g. what fills a disk), 2 px gaps between parts, rounded ends,
/// with a legend under it (swatch, name, size) and a tooltip per part.
/// </summary>
public sealed class StackBar : ChartBase
{
    /// <param name="Track">empty space (e.g. free): drawn in the track colour, with an outlined swatch so it shows in the legend</param>
    public sealed record Part(string Name, double Value, Brush Fill, bool Track = false);
    public List<Part> Parts { get; set; } = new();
    public Func<double, string> Format { get; set; } = v => Fmt.Size((long)v);
    const double BarH = 10, RowH = 18;

    public void SetData(List<Part> p) { Parts = p.Where(x => x.Value > 0).ToList(); InvalidateMeasure(); InvalidateVisual(); }

    int Columns => ActualWidth > 300 ? 2 : 1;

    protected override Size MeasureOverride(Size s)
    {
        int cols = s.Width > 300 ? 2 : 1;
        return new(0, Parts.Count == 0 ? 0 : BarH + 8 + Math.Ceiling(Parts.Count / (double)cols) * RowH);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double W = ActualWidth;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, W, ActualHeight));
        if (Parts.Count == 0) return;
        double total = Parts.Sum(p => p.Value), x = 0, gap = 2;
        double usable = W - gap * (Parts.Count - 1);
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, W, BarH), BarH / 2, BarH / 2));
        int hover = -1;
        for (int i = 0; i < Parts.Count; i++)
        {
            double w = Math.Max(2, usable * Parts[i].Value / total);
            var r = new Rect(x, 0, Math.Min(w, W - x), BarH);
            dc.DrawRectangle(Parts[i].Fill, null, r);
            if (Mouse is { } m && m.Y <= BarH + 4 && m.X >= r.Left && m.X <= r.Right + gap) hover = i;
            x += w + gap;
        }
        dc.Pop();

        int cols = Columns;
        double colW = W / cols;
        for (int i = 0; i < Parts.Count; i++)
        {
            double lx = i % cols * colW, ly = BarH + 8 + i / cols * RowH;
            dc.DrawRoundedRectangle(Parts[i].Fill, Parts[i].Track ? new Pen(Palette.TextDim, 1) : null, new Rect(lx + 0.5, ly + 4.5, 8, 8), 2, 2);
            var val = Txt(Format(Parts[i].Value), 11.5, Palette.Text, true);
            var name = Txt(Parts[i].Name, 11.5, Palette.TextDim);
            name.MaxTextWidth = Math.Max(20, colW - 14 - val.Width - 16); name.MaxLineCount = 1; name.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(name, new Point(lx + 14, ly));
            dc.DrawText(val, new Point(lx + 14 + name.Width + 6, ly));
            if (Mouse is { } m && m.Y >= ly && m.Y < ly + RowH && m.X >= lx && m.X < lx + colW) hover = i;
        }
        if (hover >= 0 && Mouse is { } mp)
            Tip(dc, mp, new List<(string, Brush?)> { (Parts[hover].Name, null),
                ($"{Format(Parts[hover].Value)} ({100 * Parts[hover].Value / total:0.#}%)", Parts[hover].Fill) });
    }
}

/// <summary>Disk and Drive space, read in the background for the Overview's storage bars.</summary>
public static class Storage
{
    /// <summary>Bytes in a folder tree (0 if missing).</summary>
    public static long FolderSize(string dir)
    {
        try
        {
            return new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 })
                .Sum(f => f.Length);
        }
        catch { return 0; }
    }

    /// <summary>Google Drive account space from rclone ("about"): used and total, or null.</summary>
    public static async Task<(long used, long total)?> DriveSpace()
    {
        try
        {
            var r = await Proc.RunAsync(Paths.Rclone, new[] { "about", Paths.RcloneRemote + ":", "--json" });
            if (!r.Ok) return null;
            using var j = System.Text.Json.JsonDocument.Parse(r.StdOut);
            var e = j.RootElement;
            if (!e.TryGetProperty("total", out var t) || !e.TryGetProperty("used", out var u)) return null;
            return (u.GetInt64(), t.GetInt64());
        }
        catch { return null; }
    }
}
