using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace BackupApp;

/// <summary>Chart colours: the validated categorical order (never cycled) with separate light and dark steps.</summary>
public static class Palette
{
    static readonly string[] Light = { "#257de0", "#f47230", "#00b894", "#f2a600", "#ee7fac", "#008a17", "#6a4ce2", "#ec4647" };
    static readonly string[] Dark = { "#338ced", "#e76624", "#00a888", "#d28e05", "#e24d8b", "#0aac23", "#9887ef", "#eb6263" };

    public static bool IsDark
    {
        get
        {
            var b = Application.Current?.TryFindResource("TextFillColorPrimaryBrush") as SolidColorBrush;
            if (b == null) return false;
            var c = b.Color;
            return 0.299 * c.R + 0.587 * c.G + 0.114 * c.B > 128; // light text means a dark theme
        }
    }

    public static Brush Series(int slot)
    {
        var hex = (IsDark ? Dark : Light)[Math.Clamp(slot, 0, 7)];
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    public static Brush Res(string key, string fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush((Color)ColorConverter.ConvertFromString(fallback));

    public static Brush Text => Res("TextFillColorPrimaryBrush", "#191919");
    public static Brush TextDim => Res("TextFillColorSecondaryBrush", "#666666");
    public static Brush Grid => Res("CardStrokeColorDefaultBrush", "#22000000");
    public static Brush Surface => Res("SolidBackgroundFillColorBaseBrush", "#ffffff");
    /// <summary>Tooltip card: WPF's Fluent theme has no flyout/acrylic brush, so use Windows' flyout colours per theme.</summary>
    public static Brush Flyout => Res("SolidBackgroundFillColorQuarternaryBrush", IsDark ? "#2C2C2C" : "#F9F9F9");
}

/// <summary>Shared drawing helpers.</summary>
public abstract class ChartBase : FrameworkElement
{
    protected Point? Mouse;
    protected static readonly Typeface Face = new("Segoe UI Variable Text, Segoe UI");

    protected ChartBase()
    {
        MouseMove += (_, e) => { Mouse = e.GetPosition(this); InvalidateVisual(); };
        MouseLeave += (_, _) => { Mouse = null; InvalidateVisual(); };
        ClipToBounds = false;
    }

    protected FormattedText Txt(string s, double size = 11.5, Brush? b = null, bool bold = false) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            bold ? new Typeface(Face.FontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal) : Face,
            size, b ?? Palette.TextDim, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    /// <summary>A tooltip card near the pointer, kept inside the chart.</summary>
    protected void Tip(DrawingContext dc, Point at, IReadOnlyList<(string text, Brush? swatch)> lines)
    {
        if (lines.Count == 0) return;
        var texts = lines.Select((l, i) => Txt(l.text, 12, Palette.Text, i == 0)).ToList();
        double w = texts.Max(t => t.Width) + 28, h = texts.Sum(t => t.Height + 3) + 14;
        double x = at.X + 14, y = at.Y + 14;
        if (x + w > ActualWidth) x = at.X - w - 14;
        if (y + h > ActualHeight) y = Math.Max(0, ActualHeight - h);
        dc.DrawRoundedRectangle(Palette.Flyout, new Pen(Palette.Grid, 1), new Rect(x, y, w, h), 6, 6);
        double ty = y + 7;
        for (int i = 0; i < texts.Count; i++)
        {
            if (lines[i].swatch is { } s) dc.DrawRoundedRectangle(s, null, new Rect(x + 8, ty + texts[i].Height / 2 - 4, 8, 8), 2, 2);
            dc.DrawText(texts[i], new Point(x + (lines[i].swatch != null ? 22 : 10), ty));
            ty += texts[i].Height + 3;
        }
    }
}

/// <summary>Lines over time (one y-axis), with a crosshair and a tooltip listing every series at that date.</summary>
public sealed class LineChart : ChartBase
{
    public sealed record Series(string Name, int Slot, List<(DateTime x, double y)> Points);
    public List<Series> Data { get; set; } = new();
    public Func<double, string> Format { get; set; } = v => v.ToString("N0");
    public string Empty { get; set; } = "No data yet";

    public void SetData(List<Series> data) { Data = data; InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        double W = ActualWidth, H = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, W, H)); // hit area for the hover layer
        var pts = Data.SelectMany(s => s.Points).ToList();
        if (pts.Count == 0) { var t = Txt(Empty, 13); dc.DrawText(t, new Point((W - t.Width) / 2, (H - t.Height) / 2)); return; }

        double l = 70, r = 16, top = 10, bottom = 26;
        var x0 = pts.Min(p => p.x); var x1 = pts.Max(p => p.x);
        if (x1 <= x0) { x0 = x0.AddDays(-1); x1 = x1.AddDays(1); }
        double ymax = Nice(pts.Max(p => p.y) * 1.08);
        double PX(DateTime d) => l + (W - l - r) * (d - x0).TotalSeconds / (x1 - x0).TotalSeconds;
        double PY(double v) => top + (H - top - bottom) * (1 - v / ymax);

        var grid = new Pen(Palette.Grid, 1);
        for (int i = 0; i <= 4; i++)
        {
            double v = ymax * i / 4, y = PY(v);
            dc.DrawLine(grid, new Point(l, y), new Point(W - r, y));
            var t = Txt(Format(v));
            dc.DrawText(t, new Point(l - t.Width - 8, y - t.Height / 2));
        }
        int ticks = Math.Max(2, Math.Min(7, (int)((W - l - r) / 110)));
        for (int i = 0; i <= ticks; i++)
        {
            var d = x0.AddSeconds((x1 - x0).TotalSeconds * i / ticks);
            var span = (x1 - x0).TotalDays;
            var t = Txt(d.ToString(span > 300 ? "MMM yyyy" : span > 3 ? "d MMM" : span > 1 ? "d MMM HH:mm" : "HH:mm"));
            dc.DrawText(t, new Point(Math.Clamp(PX(d) - t.Width / 2, l - 10, W - t.Width), H - bottom + 6));
        }

        foreach (var s in Data)
        {
            if (s.Points.Count == 0) continue;
            var pen = new Pen(Palette.Series(s.Slot), 2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                var ordered = s.Points.OrderBy(p => p.x).ToList();
                c.BeginFigure(new Point(PX(ordered[0].x), PY(ordered[0].y)), false, false);
                foreach (var p in ordered.Skip(1)) c.LineTo(new Point(PX(p.x), PY(p.y)), true, true);
            }
            dc.DrawGeometry(null, pen, g);
            if (s.Points.Count == 1) dc.DrawEllipse(Palette.Series(s.Slot), new Pen(Palette.Surface, 2), new Point(PX(s.Points[0].x), PY(s.Points[0].y)), 4.5, 4.5);
        }

        if (Mouse is { } m && m.X >= l && m.X <= W - r)
        {
            var at = x0.AddSeconds((x1 - x0).TotalSeconds * (m.X - l) / (W - l - r));
            var near = pts.OrderBy(p => Math.Abs((p.x - at).TotalSeconds)).First().x;
            double cx = PX(near);
            dc.DrawLine(new Pen(Palette.TextDim, 1) { DashStyle = DashStyles.Dash }, new Point(cx, top), new Point(cx, H - bottom));
            var lines = new List<(string, Brush?)> { (near.ToString("ddd d MMM yyyy, HH:mm"), null) };
            foreach (var s in Data)
            {
                var p = s.Points.Where(q => Math.Abs((q.x - near).TotalHours) < 12).OrderBy(q => Math.Abs((q.x - near).TotalSeconds)).Cast<(DateTime x, double y)?>().FirstOrDefault();
                if (p == null) continue;
                dc.DrawEllipse(Palette.Series(s.Slot), new Pen(Palette.Surface, 2), new Point(PX(p.Value.x), PY(p.Value.y)), 4.5, 4.5);
                lines.Add(($"{s.Name}: {Format(p.Value.y)}", Palette.Series(s.Slot)));
            }
            Tip(dc, m, lines);
        }
    }

    static double Nice(double v)
    {
        if (v <= 0) return 1;
        double e = Math.Pow(10, Math.Floor(Math.Log10(v)));
        foreach (var f in new[] { 1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10 }) if (f * e >= v) return f * e;
        return 10 * e;
    }
}

/// <summary>Vertical bars over dates (one series), with a tooltip per bar.</summary>
public sealed class BarChart : ChartBase
{
    public List<(DateTime x, double y, string tip)> Data { get; set; } = new();
    public int Slot { get; set; }
    public Func<double, string> Format { get; set; } = v => v.ToString("N0");
    public string Empty { get; set; } = "No data yet";

    public void SetData(List<(DateTime, double, string)> d) { Data = d; InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        double W = ActualWidth, H = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, W, H));
        if (Data.Count == 0) { var t = Txt(Empty, 13); dc.DrawText(t, new Point((W - t.Width) / 2, (H - t.Height) / 2)); return; }
        double l = 60, r = 10, top = 10, bottom = 26;
        double ymax = Math.Max(1, Data.Max(d => d.y)) * 1.1;
        var grid = new Pen(Palette.Grid, 1);
        for (int i = 0; i <= 3; i++)
        {
            double v = ymax * i / 3, y = top + (H - top - bottom) * (1 - v / ymax);
            dc.DrawLine(grid, new Point(l, y), new Point(W - r, y));
            var t = Txt(Format(v));
            dc.DrawText(t, new Point(l - t.Width - 8, y - t.Height / 2));
        }
        int n = Data.Count;
        double slot = (W - l - r) / n, bw = Math.Max(2, Math.Min(28, slot - 2));
        var brush = Palette.Series(Slot);
        int hover = Mouse is { } mm && mm.X >= l ? (int)((mm.X - l) / slot) : -1;
        int every = Math.Max(1, (int)Math.Ceiling(n / ((W - l - r) / 60)));
        for (int i = 0; i < n; i++)
        {
            var (x, y, _) = Data[i];
            double h = (H - top - bottom) * y / ymax, cx = l + slot * i + slot / 2;
            var rect = new Rect(cx - bw / 2, H - bottom - h, bw, Math.Max(0, h));
            var geo = TopRounded(rect, Math.Min(4, bw / 2));
            dc.PushOpacity(hover < 0 || hover == i ? 1 : 0.55);
            dc.DrawGeometry(brush, null, geo);
            dc.Pop();
            if (i % every == 0)
            {
                var t = Txt(x.ToString("d MMM"));
                dc.DrawText(t, new Point(Math.Clamp(cx - t.Width / 2, 0, W - t.Width), H - bottom + 6));
            }
        }
        if (hover >= 0 && hover < n && Mouse is { } m)
            Tip(dc, m, new List<(string, Brush?)> { (Data[hover].x.ToString("ddd d MMM yyyy"), null), (Data[hover].tip, brush) });
    }

    static Geometry TopRounded(Rect r, double rad)
    {
        if (r.Height < rad * 2) return new RectangleGeometry(r);
        var g = new StreamGeometry();
        using var c = g.Open();
        c.BeginFigure(new Point(r.Left, r.Bottom), true, true);
        c.LineTo(new Point(r.Left, r.Top + rad), true, false);
        c.ArcTo(new Point(r.Left + rad, r.Top), new Size(rad, rad), 0, false, SweepDirection.Clockwise, true, false);
        c.LineTo(new Point(r.Right - rad, r.Top), true, false);
        c.ArcTo(new Point(r.Right, r.Top + rad), new Size(rad, rad), 0, false, SweepDirection.Clockwise, true, false);
        c.LineTo(new Point(r.Right, r.Bottom), true, false);
        g.Freeze();
        return g;
    }
}

/// <summary>Horizontal bars with labels (biggest folders); click a bar to drill in.</summary>
public sealed class HBarChart : ChartBase
{
    public sealed record Item(string Label, double Value, string Sub, object? Tag, bool Clickable);
    public List<Item> Data { get; set; } = new();
    public Func<double, string> Format { get; set; } = v => Fmt.Size((long)v);
    public int Slot { get; set; }
    public event Action<Item>? ItemClicked;
    const double RowH = 30;

    public HBarChart()
    {
        MouseLeftButtonUp += (_, e) =>
        {
            int i = (int)(e.GetPosition(this).Y / RowH);
            if (i >= 0 && i < Data.Count && Data[i].Clickable) ItemClicked?.Invoke(Data[i]);
        };
        MouseMove += (_, e) =>
        {
            int i = (int)(e.GetPosition(this).Y / RowH);
            Cursor = i >= 0 && i < Data.Count && Data[i].Clickable ? Cursors.Hand : null;
        };
    }

    public void SetData(List<Item> d) { Data = d; InvalidateMeasure(); InvalidateVisual(); }

    protected override Size MeasureOverride(Size s) => new(0, Math.Max(40, Data.Count * RowH));

    protected override void OnRender(DrawingContext dc)
    {
        double W = ActualWidth;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, W, ActualHeight));
        if (Data.Count == 0) { dc.DrawText(Txt("Nothing to show", 13), new Point(4, 10)); return; }
        double labelW = Math.Min(260, W * 0.36), valueW = 90, max = Math.Max(1, Data.Max(d => d.Value));
        var brush = Palette.Series(Slot);
        int hover = Mouse is { } m ? (int)(m.Y / RowH) : -1;
        for (int i = 0; i < Data.Count; i++)
        {
            var it = Data[i];
            double y = i * RowH;
            if (i == hover) dc.DrawRoundedRectangle(Palette.Grid, null, new Rect(0, y + 1, W, RowH - 2), 4, 4);
            var lt = Txt(it.Label, 12.5, Palette.Text);
            lt.MaxTextWidth = labelW - 10; lt.Trimming = TextTrimming.CharacterEllipsis; lt.MaxLineCount = 1;
            dc.DrawText(lt, new Point(6, y + (RowH - lt.Height) / 2));
            double bw = Math.Max(2, (W - labelW - valueW - 12) * it.Value / max);
            dc.DrawRoundedRectangle(brush, null, new Rect(labelW, y + 8, bw, RowH - 16), 3, 3);
            var vt = Txt(Format(it.Value) + (it.Sub.Length > 0 ? "  " + it.Sub : ""), 11.5);
            dc.DrawText(vt, new Point(labelW + bw + 8, y + (RowH - vt.Height) / 2));
        }
    }
}

/// <summary>One square per day for the last weeks, coloured by the night's result.</summary>
public sealed class Heatmap : ChartBase
{
    public Dictionary<DateTime, (string state, string tip)> Days { get; set; } = new();
    public int Weeks { get; set; } = 18;

    public void SetData(Dictionary<DateTime, (string, string)> d) { Days = d; InvalidateVisual(); }

    protected override Size MeasureOverride(Size s) => new(0, 7 * 16 + 22);

    protected override void OnRender(DrawingContext dc)
    {
        const double cell = 13, gap = 3, left = 30;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        int weeks = Math.Max(4, Math.Min(Weeks, (int)((ActualWidth - left) / (cell + gap))));
        var today = DateTime.Today;
        var start = today.AddDays(-(int)today.DayOfWeek - 7 * (weeks - 1));
        string[] dn = { "", "Mon", "", "Wed", "", "Fri", "" };
        for (int d = 0; d < 7; d++) if (dn[d].Length > 0) dc.DrawText(Txt(dn[d], 10), new Point(0, d * (cell + gap)));
        (DateTime day, Rect r, string state, string tip)? hit = null;
        for (int w = 0; w < weeks; w++)
        {
            for (int d = 0; d < 7; d++)
            {
                var day = start.AddDays(w * 7 + d);
                if (day > today) continue;
                var r = new Rect(left + w * (cell + gap), d * (cell + gap), cell, cell);
                Days.TryGetValue(day, out var v);
                Brush b = v.state switch
                {
                    "ok" => (Brush)Application.Current.FindResource("Good"),
                    "warn" => (Brush)Application.Current.FindResource("Warn"),
                    "fail" => (Brush)Application.Current.FindResource("Bad"),
                    _ => Palette.Grid,
                };
                dc.DrawRoundedRectangle(b, day == today ? new Pen(Palette.Text, 1) : null, r, 3, 3);
                if (day.Day == 1 || (w == 0 && d == 0)) dc.DrawText(Txt(day.ToString("MMM"), 10), new Point(r.Left, 7 * (cell + gap) + 2));
                if (Mouse is { } m && r.Contains(m)) hit = (day, r, v.state ?? "", v.tip ?? "No backup");
            }
        }
        if (hit is { } h && Mouse is { } mp)
            Tip(dc, mp, new List<(string, Brush?)> { (h.day.ToString("dddd d MMMM yyyy"), null), (h.tip, null) });
    }
}

/// <summary>A ring gauge with a number in the middle.</summary>
public sealed class Ring : FrameworkElement
{
    public double Value { get; set; }
    public Brush Fill { get; set; } = Brushes.Green;
    public string Center { get; set; } = "";
    public string Under { get; set; } = "";

    public void Set(double v, Brush b, string center, string under) { Value = v; Fill = b; Center = center; Under = under; InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        double s = Math.Min(ActualWidth, ActualHeight), r = s / 2 - 6;
        var c = new Point(ActualWidth / 2, ActualHeight / 2);
        dc.DrawEllipse(null, new Pen(Palette.Grid, 10), c, r, r);
        double v = Math.Clamp(Value, 0, 1);
        if (v > 0.999) dc.DrawEllipse(null, new Pen(Fill, 10), c, r, r);
        else if (v > 0)
        {
            double a = v * 2 * Math.PI;
            var end = new Point(c.X + r * Math.Sin(a), c.Y - r * Math.Cos(a));
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new Point(c.X, c.Y - r), false, false);
                ctx.ArcTo(end, new Size(r, r), 0, a > Math.PI, SweepDirection.Clockwise, true, false);
            }
            dc.DrawGeometry(null, new Pen(Fill, 10) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, g);
        }
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var t = new FormattedText(Center, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI Variable Display, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), s / 4.2, Palette.Text, dpi);
        var u = new FormattedText(Under, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), Math.Max(10, s / 12), Palette.TextDim, dpi);
        dc.DrawText(t, new Point(c.X - t.Width / 2, c.Y - t.Height / 2 - u.Height / 2));
        dc.DrawText(u, new Point(c.X - u.Width / 2, c.Y + t.Height / 2 - u.Height / 2));
    }
}
