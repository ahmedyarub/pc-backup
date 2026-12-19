using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace BackupApp;

public partial class CountdownWindow : Window
{
    readonly int total;
    int left;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public CountdownWindow(int seconds, LastRun? previous)
    {
        InitializeComponent();
        total = left = Math.Max(1, seconds);
        if (previous != null && !previous.Ok && previous.Result != "cancelled")
        {
            WarnText.Text = $"The last backup ({Fmt.When(previous.Finished)}) did not finish cleanly: {previous.Plain}.";
            WarnBox.Visibility = Visibility.Visible;
        }
        timer.Tick += (_, _) =>
        {
            left--;
            Draw();
            if (left <= 0) { timer.Stop(); DialogResult = true; }
        };
        Loaded += (_, _) => { Draw(); timer.Start(); Activate(); };
        Closed += (_, _) => timer.Stop();
    }

    void Draw()
    {
        Seconds.Text = left.ToString();
        double frac = (double)left / total, r = 41, c = 44;
        double ang = 360 * frac;
        if (frac >= 0.9999) ang = 359.99;
        var end = new Point(c + r * Math.Sin(ang * Math.PI / 180), c - r * Math.Cos(ang * Math.PI / 180));
        var fig = new PathFigure { StartPoint = new Point(c, c - r) };
        fig.Segments.Add(new ArcSegment(end, new Size(r, r), 0, ang > 180, SweepDirection.Clockwise, true));
        Arc.Data = new PathGeometry(new[] { fig });
    }

    void Go_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    void Skip_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
