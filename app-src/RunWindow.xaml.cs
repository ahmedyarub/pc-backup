using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;

namespace BackupApp;

public partial class RunWindow : Window
{
    readonly Runner runner;
    readonly bool closeWhenDone;
    readonly CancellationTokenSource cts = new();
    bool running;

    public RunWindow(Runner runner, bool closeWhenDone)
    {
        InitializeComponent();
        this.runner = runner;
        this.closeWhenDone = closeWhenDone;
        // Tools can print thousands of lines a second (kopia's estimate prints one per folder). Queuing a UI update per
        // line froze the window and piled up memory, so lines and progress are collected here and drawn 4 times a second.
        runner.Changed += p => Volatile.Write(ref pendingProg, p);
        runner.LogLine += l => pending.Enqueue(l);
        uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Flush(), Dispatcher);
        uiTimer.Start();
        Closed += (_, _) => uiTimer.Stop();
        // A scheduled run starts minimised to the taskbar (its progress shows on the taskbar button).
        if (closeWhenDone) WindowState = WindowState.Minimized;
        CancelBtn.Content = $"Cancel {Noun}";
        Head.Text = Runner.Heading(runner.Kind, Runner.Title(runner.Kind));
    }

    readonly System.Collections.Concurrent.ConcurrentQueue<string> pending = new();
    Progress? pendingProg; // written by the run's thread, taken by the UI timer
    readonly DispatcherTimer uiTimer;
    /// <summary>The lines in the log box: at most MaxLines, cut back to KeepLines (whole log: Open log).</summary>
    readonly Queue<string> shown = new();
    const int MaxLines = 3000, KeepLines = 2000;

    /// <summary>Draws what arrived since the last tick: the latest progress, and new log lines in one append.</summary>
    void Flush()
    {
        ShowIfAsked();
        if (Interlocked.Exchange(ref pendingProg, null) is { } p) Show(p);
        if (pending.IsEmpty) return;
        var fresh = new System.Text.StringBuilder();
        while (pending.TryDequeue(out var l)) { shown.Enqueue(l); fresh.Append(l).Append(Environment.NewLine); }
        if (shown.Count > MaxLines)
        {
            while (shown.Count > KeepLines) shown.Dequeue();
            LogBox.Text = string.Join(Environment.NewLine, shown) + Environment.NewLine;
        }
        else LogBox.AppendText(fresh.ToString());
        LogBox.ScrollToEnd();
    }

    string Noun => Runner.Noun(runner.Kind);
    string NounCap => char.ToUpper(Noun[0]) + Noun[1..];
    bool IsTest => runner.Kind is RunKind.TestDrive or RunKind.TestSsd;

    void Show(Progress p)
    {
        Title = $"Backup: {p.Kind}";
        Head.Text = Runner.Heading(runner.Kind, p.Kind);
        StepText.Text = $"Step {p.StepIndex + 1} of {p.StepCount}: {p.Step}";
        StepText.Text += p.EtaText.Length > 0 ? "  ·  " + p.EtaText : "";
        Detail.Text = p.Detail;
        Bar.IsIndeterminate = false;
        Bar.Value = p.Overall;
        Pct.Text = $"{p.Overall:0}%";
        Taskbar.ProgressState = TaskbarItemProgressState.Normal;
        Taskbar.ProgressValue = p.Overall / 100;
        if (!stepStart.ContainsKey(p.StepIndex)) stepStart[p.StepIndex] = DateTime.Now;
        lastProg = p;
        DrawSteps(finishedAt == null ? null : finalOk); // a late update must not undo the final state
    }

    readonly Dictionary<int, DateTime> stepStart = new();
    Progress? lastProg;
    DateTime? finishedAt;
    bool finalOk;

    /// <summary>The step list: a tick for finished steps, a filled dot for the running one, a ring for those to come.</summary>
    /// <param name="finished">null while running; true when the run ended well; false when it failed or was cancelled.</param>
    void DrawSteps(bool? finished)
    {
        if (lastProg is not { } p) return;
        StepList.Children.Clear();
        int n = Math.Max(p.StepCount, p.StepNames.Count);
        for (int i = 0; i < n; i++)
        {
            string name = i < p.StepNames.Count && p.StepNames[i].Length > 0 ? p.StepNames[i] : "…";
            bool done = i < p.StepIndex || (i == p.StepIndex && finished == true);
            bool current = i == p.StepIndex && finished == null;
            bool stopped = i == p.StepIndex && finished == false;

            FrameworkElement icon;
            if (done || stopped)
            {
                var g = new TextBlock { Text = done ? "\uE73E" : "\uE711", FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center };
                g.SetResourceReference(StyleProperty, "Icon");
                g.Foreground = (Brush)FindResource(done ? "Good" : "Bad");
                icon = g;
            }
            else
            {
                var e = new Ellipse { Width = 10, Height = 10, StrokeThickness = 1.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                if (current) e.SetResourceReference(Shape.FillProperty, "AccentFillColorDefaultBrush");
                else e.SetResourceReference(Shape.StrokeProperty, "TextFillColorTertiaryBrush");
                icon = e;
            }

            var text = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal, Margin = new Thickness(6, 0, 6, 0) };
            if (!done && !current && !stopped) text.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");

            string took = "";
            if (stepStart.TryGetValue(i, out var t0) && (done || current || stopped))
            {
                var t1 = stepStart.TryGetValue(i + 1, out var next) ? next : finishedAt ?? DateTime.Now;
                took = Short(t1 - t0);
            }
            var dur = new TextBlock { Text = took, FontSize = 12, VerticalAlignment = VerticalAlignment.Top };
            dur.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");

            var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            icon.VerticalAlignment = VerticalAlignment.Top; icon.Margin = new Thickness(0, 4, 0, 0);
            Grid.SetColumn(text, 1); Grid.SetColumn(dur, 2);
            row.Children.Add(icon); row.Children.Add(text); row.Children.Add(dur);
            StepList.Children.Add(row);
        }
    }

    static string Short(TimeSpan t) =>
        t.TotalSeconds < 60 ? $"{Math.Max(0, (int)t.TotalSeconds)} s" : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min" : $"{(int)t.TotalHours} h {t.Minutes} min";

    public async Task<bool> Start()
    {
        running = true;
        bool ok = await Task.Run(() => runner.RunAsync(cts.Token));
        running = false;
        Flush(); // the last lines and progress, before the final state is drawn
        finishedAt = DateTime.Now;
        finalOk = ok && !cts.IsCancellationRequested;
        DrawSteps(finalOk);

        CancelBtn.Content = "Close";
        HideBtn.Visibility = Visibility.Collapsed;
        Bar.IsIndeterminate = false;
        if (cts.IsCancellationRequested)
        {
            Head.Text = $"{NounCap} cancelled";
            Taskbar.ProgressState = TaskbarItemProgressState.Paused;
        }
        else if (ok)
        {
            Head.Text = runner.IsBackup ? "Backup complete" : IsTest ? "Test passed" : "Dry run complete";
            Bar.Value = 100; Pct.Text = "100%";
            Taskbar.ProgressState = TaskbarItemProgressState.None;
            StepText.Text = runner.IsBackup ? "Everything was backed up."
                : IsTest ? "Every check passed. The log below lists them."
                : "Nothing was written. The log below lists what a backup would take.";
            if (closeWhenDone)
            {
                var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
                t.Tick += (_, _) => { t.Stop(); Close(); };
                t.Start();
            }
        }
        else
        {
            var failed = runner.Failed;
            bool onlyImages = runner.IsBackup && failed.Count > 0 && failed.All(f => f == Runner.ImagesPart);
            Head.Text = onlyImages ? "Files backed up; system images not copied"
                : runner.IsBackup ? "Backup finished with errors" : IsTest ? "Test found problems" : "Dry run finished with errors";
            StepText.Text = onlyImages
                ? "All your files were backed up. Only the copy of the system images failed. The log below says why."
                : failed.Count > 0
                    ? $"{(runner.IsBackup ? "Not backed up" : IsTest ? "Failed checks" : "Could not check")}: {string.Join(", ", failed)}. The log below says why."
                    : $"The {Noun} did not finish. The log below says why.";
            Taskbar.ProgressState = TaskbarItemProgressState.Error;
            Taskbar.ProgressValue = 1;
            WindowState = WindowState.Normal;
            Activate();
        }
        return ok;
    }

    void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (!running) { Close(); return; }
        if (MessageBox.Show(this, runner.IsBackup ? "Stop the backup now? What was already uploaded is kept and the next run continues from it."
                : $"Stop the {Noun} now?",
                "Backup", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            CancelBtn.IsEnabled = false;
            StepText.Text = "Stopping…";
            cts.Cancel();
        }
    }

    void Hide_Click(object sender, RoutedEventArgs e) => HideToTray();
    void OpenLog_Click(object sender, RoutedEventArgs e) => Proc.Open(runner.LogPath);

    /// <summary>Written by the dashboard's tray menu ("Show the backup window") to bring a hidden run window back.</summary>
    public static string ShowFlag => System.IO.Path.Combine(Paths.Root, "show-run.flag");

    /// <summary>
    /// Off the taskbar entirely when the dashboard's tray icon is there to bring it back (its menu writes ShowFlag; the
    /// run window may be another account's process under Administrator protection, so a file is the shared channel).
    /// Without a tray icon to come back from, it minimises instead.
    /// </summary>
    void HideToTray()
    {
        int me = Environment.ProcessId;
        bool trayThere = AppSettings.Load().ShowTray && System.Diagnostics.Process.GetProcessesByName("Backup").Any(p => p.Id != me);
        if (trayThere) Hide(); else WindowState = WindowState.Minimized;
    }

    void ShowIfAsked()
    {
        if (!System.IO.File.Exists(ShowFlag)) return;
        try { System.IO.File.Delete(ShowFlag); } catch { }
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (running) { e.Cancel = true; HideToTray(); }
        base.OnClosing(e);
    }
}
