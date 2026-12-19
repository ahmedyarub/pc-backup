using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BackupApp;

/// <summary>Backup.exe --selftest DIR [--paths p1 p2 …]: renders every page off-screen to DIR\*.png and checks paths against the rules.</summary>
static class SelfTest
{
    public static bool Active;

    public static async Task Run(string dir, List<string> paths)
    {
        Active = true;
        Directory.CreateDirectory(dir);
        var log = new List<string>();
        int code = 0;
        try
        {
            var plan = BackupPlan.Load();
            foreach (var p in paths)
            {
                var loc = plan.Locate(p);
                if (loc == null) { log.Add($"{p}  ->  not in any source"); continue; }
                var m = IgnoreMatcher.For(plan, loc.Value.set).Check(loc.Value.rel, Directory.Exists(p) || p.EndsWith('\\'));
                log.Add($"{p}  ->  {(m.Excluded ? "LEFT OUT" : "backed up")}  rule={m.Rule?.Pattern} set={m.Set?.Title} ancestor={m.Ancestor}");
            }

            var w = new MainWindow { Left = -20000, Top = -20000, Width = 1280, Height = 900, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
            w.Show();
            await Task.Delay(4000);
            var nav = (ListBox)w.FindName("Nav");
            foreach (var mode in new[] { "Light", "Dark" })
            {
                Theme.Apply(mode);
                for (int i = 0; i < nav.Items.Count; i++)
                {
                    nav.SelectedIndex = i;
                    var tag = (string)((ListBoxItem)nav.Items[i]).Tag;
                    if (tag == "HealthPage") ((HealthPage)w.FindName("HealthPage")).ShowReminder();
                    await Task.Delay(tag is "InsightsPage" or "HealthPage" ? 25000 : 2500);
                    if (tag == "ExclusionsPage")
                        foreach (var t in new[] { 0, 1, 2 })
                        {
                            var ex = (ExclusionsPage)w.FindName("ExclusionsPage");
                            ex.Tabs.SelectedIndex = t;
                            if (t == 1) { await Task.Delay(1500); foreach (var o in ex.Tree.Items) if (o is TreeViewItem ti) ti.IsExpanded = true; }
                            if (t == 2) ex.TestPath.Text = paths.FirstOrDefault() ?? @"E:\";
                            await Task.Delay(2500);
                            Save(w, Path.Combine(dir, $"{mode}-{i}-{tag}-tab{t}.png"));
                        }
                    else Save(w, Path.Combine(dir, $"{mode}-{i}-{tag}.png"));
                    if (tag is "InsightsPage" or "HealthPage" or "SettingsPage")
                    {
                        var sv = FindChild<ScrollViewer>((FrameworkElement)w.FindName(tag));
                        if (sv != null) { sv.ScrollToVerticalOffset(820); await Task.Delay(800); Save(w, Path.Combine(dir, $"{mode}-{i}-{tag}-2.png")); sv.ScrollToVerticalOffset(1700); await Task.Delay(800); Save(w, Path.Combine(dir, $"{mode}-{i}-{tag}-3.png")); sv.ScrollToTop(); }
                    }
                }
            }
            w.Close();
        }
        catch (Exception x) { log.Add("EXCEPTION " + x); code = 1; }
        File.WriteAllLines(Path.Combine(dir, "selftest.txt"), log);
        Application.Current.Shutdown(code);
    }

    static T? FindChild<T>(DependencyObject? d) where T : DependencyObject
    {
        if (d == null) return null;
        if (d is T t) return t;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            if (FindChild<T>(VisualTreeHelper.GetChild(d, i)) is { } r) return r;
        return null;
    }

    static void Save(Window w, string file)
    {
        var root = (FrameworkElement)w.Content;
        root.UpdateLayout();
        var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        var bg = new DrawingVisual();
        using (var dc = bg.RenderOpen()) dc.DrawRectangle((Brush?)Application.Current.TryFindResource("SolidBackgroundFillColorBaseBrush") ?? Brushes.White, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        bmp.Render(bg);
        bmp.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(file);
        enc.Save(f);
    }
}
