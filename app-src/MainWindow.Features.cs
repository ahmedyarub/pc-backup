using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WF = System.Windows.Forms;

namespace BackupApp;

public partial class MainWindow
{
    // ================= restore: search, versions, compare, drive letter, keep forever =================

    Snap? FirstSelected => Snaps.SelectedItems.Cast<Snap>().FirstOrDefault();

    void SearchBackup_Click(object sender, RoutedEventArgs e)
    {
        var s = FirstSelected ?? (Snaps.ItemsSource as IEnumerable<Snap>)?.FirstOrDefault();
        if (s == null) { RestoreStatus.Text = "Pick a backup in the list first (the newest is at the top)."; return; }
        new SearchWindow(this, RepoCfg, s, allSnaps).Show();
    }

    void Versions_Click(object sender, RoutedEventArgs e)
    {
        if (snap == null || Entries.SelectedItem is not Entry en || en.IsDir) { RestoreStatus.Text = "Pick a file in the folder list first."; return; }
        var rel = string.Join("/", path.Append(en.Name));
        new VersionsWindow(this, RepoCfg, snap.SourcePath, rel, allSnaps).Show();
    }

    void Compare_Click(object sender, RoutedEventArgs e)
    {
        var sel = Snaps.SelectedItems.Cast<Snap>().ToList();
        if (sel.Count == 1)
        {
            // one picked: compare with the backup of the same source just before it
            var prev = allSnaps.Where(x => x.SourcePath == sel[0].SourcePath && x.Start < sel[0].Start).MaxBy(x => x.Start);
            if (prev == null) { RestoreStatus.Text = "This is the oldest backup of that source; pick two with Ctrl+click."; return; }
            sel.Add(prev);
        }
        if (sel.Count != 2) { RestoreStatus.Text = "Pick one backup (compared with the one before it) or two with Ctrl+click."; return; }
        if (sel[0].SourcePath != sel[1].SourcePath) { RestoreStatus.Text = "Pick two backups of the same source."; return; }
        new CompareWindow(this, RepoCfg, sel[0], sel[1]).Show();
    }

    async void Mount_Click(object sender, RoutedEventArgs e)
    {
        var s = FirstSelected;
        if (s == null) { RestoreStatus.Text = "Pick a backup in the list first."; return; }
        RestoreStatus.Text = $"Opening the backup of {s.SourcePath} from {s.When} as a drive…";
        try
        {
            var letter = await Mounts.Mount(RepoCfg, s.RootObj, $"{s.SourcePath} {s.When}");
            RestoreStatus.Text = $"Opened as {letter} (read-only). It stays open until you click Close drives or quit the app.";
            Proc.Open(letter + "\\");
        }
        catch (Exception x) { RestoreStatus.Text = "Could not open it as a drive: " + x.Message; }
        UpdateMountButton();
    }

    void Unmount_Click(object sender, RoutedEventArgs e)
    {
        Mounts.UnmountAll();
        RestoreStatus.Text = "Closed the backup drives.";
        UpdateMountButton();
    }

    void UpdateMountButton()
    {
        var a = Mounts.Active;
        UnmountBtn.Visibility = a.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UnmountText.Text = a.Count == 1 ? $"Close {a[0][..2]}" : $"Close {a.Count} drives";
    }

    async void Pin_Click(object sender, RoutedEventArgs e)
    {
        var s = FirstSelected;
        if (s == null) { RestoreStatus.Text = "Pick a backup in the list first."; return; }
        RunResult r;
        if (s.Pinned)
        {
            if (MessageBox.Show(this, $"Stop keeping the backup of {s.SourcePath} from {s.When} forever?\nThe normal clean-up can then remove it when it is no longer one of the versions kept.",
                    "Keep forever", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            r = await KopiaX.Unpin(RepoCfg, s.Id, s.Pins);
        }
        else
        {
            var name = Ui.Ask(this, "Keep forever", $"Keep the backup of {s.SourcePath} from {s.When} forever. Give it a name:", "keep-" + s.Start.ToString("yyyy-MM-dd"));
            if (name == null) return;
            r = await KopiaX.Pin(RepoCfg, s.Id, name.Replace(' ', '-'));
        }
        RestoreStatus.Text = r.Ok ? "Saved." : "Failed: " + r.All.Trim().Split('\n').LastOrDefault();
        var id = s.Id;
        await LoadSnaps();
        foreach (var x in Snaps.Items.Cast<Snap>()) if (x.Id == id) { Snaps.SelectedItem = x; break; }
    }

    void UpdatePinButton() => PinBtnText.Text = FirstSelected is { Pinned: true } ? "Stop keeping" : "Keep forever";

    // ================= overview: last night =================

    void RefreshNight()
    {
        var n = NightSummary.Load();
        if (n == null || n.Sources.Count == 0) { NightCard.Visibility = Visibility.Collapsed; return; }
        NightCard.Visibility = Visibility.Visible;
        NightTitle.Text = (DateTime.Now - n.Finished).TotalHours < 20 ? "Last night's backup" : "Last backup";
        NightWhen.Text = $"{Fmt.When(n.Finished)} ({Fmt.Ago(n.Finished)})";
        NightWarn.Visibility = n.Suspicious.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NightWarnText.Text = "Unusual changes: " + string.Join("; ", n.Suspicious) + "." +
            (n.Pinned.Count > 0 ? $" The version before them is kept forever ({string.Join(", ", n.Pinned)}) so it cannot be cleaned up. Check on the Restore page with Compare." : "");
        NightRows.Children.Clear();
        foreach (var s in n.Sources)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var right = new TextBlock { Text = $"{Fmt.Size(s.Size)} · {TimeSpan.FromSeconds(s.Seconds):h\\:mm\\:ss}", Opacity = 0.7 };
            DockPanel.SetDock(right, Dock.Right);
            row.Children.Add(right);
            row.Children.Add(new TextBlock { Text = s.Source, FontWeight = FontWeights.SemiBold, Width = 170 });
            row.Children.Add(new TextBlock
            {
                Text = s.Added + s.Removed + s.Modified == 0 && s.FilesRead == 0 ? "no changes"
                    : $"{s.Added:N0} added · {s.Modified:N0} changed · {s.Removed:N0} deleted",
                Opacity = 0.85,
            });
            NightRows.Children.Add(row);
        }
        var big = n.Sources.SelectMany(s => s.Biggest.Select(b => (s.Source, b))).OrderByDescending(x => x.b.Size).Take(6).ToList();
        NightBigHead.Visibility = big.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NightBig.Children.Clear();
        foreach (var (src, b) in big)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
            var size = new TextBlock { Text = Fmt.Size(b.Size ?? 0), Width = 90, TextAlignment = TextAlignment.Right, Opacity = 0.7 };
            DockPanel.SetDock(size, Dock.Right);
            row.Children.Add(size);
            row.Children.Add(new TextBlock
            {
                Text = $"{b.KindText.ToLowerInvariant(),-7}  {src.TrimEnd('\\')}\\{b.Path.Replace('/', '\\')}",
                FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
            });
            NightBig.Children.Add(row);
        }
    }

    // ================= settings: speed timetable, alerts, emergency sheet, tray =================

    void LoadFeatureSettings()
    {
        var s = AppSettings.Load();
        if (DayFrom.Items.Count == 0)
            for (int h = 0; h < 24; h++) { DayFrom.Items.Add($"{h:00}:00"); DayTo.Items.Add($"{h:00}:00"); }
        DayFrom.SelectedIndex = s.DayFrom; DayTo.SelectedIndex = s.DayTo;
        Pick(SpeedPick, s.DayLimitMBps); Pick(NightPick, s.NightLimitMBps);
        MeteredPause.IsChecked = s.PauseOnMetered;
        MailTo.Text = s.EmailTo; MailFrom.Text = s.SmtpUser;
        MailPassState.Text = Secrets.Load(Mailer.CredTarget) is { Length: > 0 } ? "saved" : "not set";
        SheetAccount.Text = s.DriveAccount; SheetWhere.Text = s.PasswordWhere;
        TrayShow.IsChecked = s.ShowTray; TrayClose.IsChecked = s.CloseToTray; TrayClose.IsEnabled = s.ShowTray;
    }

    static void Pick(ComboBox c, double mbs) =>
        c.SelectedItem = c.Items.OfType<ComboBoxItem>().OrderBy(i => Math.Abs(double.Parse((string)i.Tag, CultureInfo.InvariantCulture) - mbs)).First();

    static double Picked(ComboBox c) => c.SelectedItem is ComboBoxItem i ? double.Parse((string)i.Tag, CultureInfo.InvariantCulture) : 0;

    async Task RefreshSpeed()
    {
        LoadFeatureSettings();
        if (!driveConnected) { SpeedText.Text = "Google Drive is not set up."; SpeedSave.IsEnabled = false; return; }
        SpeedSave.IsEnabled = true;
        var r = await Kopia.Run(Paths.DriveConfig, new[] { "repository", "throttle", "get" });
        var m = System.Text.RegularExpressions.Regex.Match(r.All, @"Max Upload Speed:\s+(.+)");
        var v = m.Success ? m.Groups[1].Value.Trim() : "?";
        SpeedText.Text = "Backup upload limit right now: " + (v.Contains("unlimited") ? "none" : v);
    }

    async void SpeedSave_Click(object sender, RoutedEventArgs e)
    {
        var s = AppSettings.Load();
        s.DayFrom = DayFrom.SelectedIndex; s.DayTo = DayTo.SelectedIndex;
        s.DayLimitMBps = Picked(SpeedPick); s.NightLimitMBps = Picked(NightPick);
        s.PauseOnMetered = MeteredPause.IsChecked == true;
        s.Save();
        SpeedSave.IsEnabled = false;
        try
        {
            var r = await Kopia.Run(Paths.DriveConfig, new[] { "repository", "throttle", "set", Throttle.KopiaArg(s.LimitNow()) });
            if (!r.Ok) { SpeedText.Text = "Saved, but setting the limit failed: " + r.All.Trim().Split('\n').Last(); return; }
            await RefreshSpeed();
            SpeedText.Text = "Saved. " + SpeedText.Text;
        }
        finally { SpeedSave.IsEnabled = true; }
    }

    void SaveMail()
    {
        var s = AppSettings.Load();
        s.EmailTo = MailTo.Text.Trim(); s.SmtpUser = MailFrom.Text.Trim();
        s.Save();
        if (MailPass.Password.Length > 0)
        {
            Secrets.Save(Mailer.CredTarget, s.SmtpUser, MailPass.Password.Replace(" ", ""));
            MailPass.Clear();
        }
        MailPassState.Text = Secrets.Load(Mailer.CredTarget) is { Length: > 0 } ? "saved" : "not set";
    }

    void MailSave_Click(object sender, RoutedEventArgs e)
    {
        SaveMail();
        MailText.Text = Mailer.Configured ? "Saved." : "Saved. Fill in all three fields to turn alerts on.";
    }

    async void MailTest_Click(object sender, RoutedEventArgs e)
    {
        SaveMail();
        if (!Mailer.Configured) { MailText.Text = "Fill in all three fields first."; return; }
        MailText.Text = "Sending…";
        try
        {
            await Mailer.Send("Test e-mail", "This is a test from the Backup app. Alerts will arrive like this one.");
            MailText.Text = $"Sent to {AppSettings.Load().EmailTo}. Check the inbox (and spam).";
        }
        catch (Exception x)
        {
            // SmtpException's own message is only "Failure sending mail."; the cause is in the inner exceptions
            var chain = new List<string>();
            for (Exception? e2 = x; e2 != null; e2 = e2.InnerException) chain.Add(e2.Message.Trim());
            MailText.Text = "Failed: " + string.Join(" → ", chain.Distinct());
            try { File.AppendAllText(Path.Combine(Paths.Logs, "app-errors.log"), $"{DateTime.Now:s} test e-mail: {x}\n"); } catch { }
        }
    }

    async void Watchdog_Click(object sender, RoutedEventArgs e)
    {
        MailText.Text = "Checking…";
        var p = await Watchdog.Problems();
        MailText.Text = p.Count == 0 ? "All fine: nothing would be sent." : $"{p.Count} problem(s) — would send: " + string.Join(" ", p);
    }

    async void Sheet_Click(object sender, RoutedEventArgs e)
    {
        var s = AppSettings.Load();
        s.DriveAccount = SheetAccount.Text.Trim(); s.PasswordWhere = SheetWhere.Text.Trim();
        s.Save();
        SheetText.Text = "Making it…";
        try
        {
            var f = await EmergencySheet.Write();
            SheetText.Text = $"Saved as {f}. Print it or save it as PDF with Ctrl+P.";
            Proc.Open(f);
        }
        catch (Exception x) { SheetText.Text = "Failed: " + x.Message; }
    }

    void Tray_Click(object sender, RoutedEventArgs e)
    {
        var s = AppSettings.Load();
        s.ShowTray = TrayShow.IsChecked == true;
        s.CloseToTray = s.ShowTray && TrayClose.IsChecked == true;
        s.Save();
        TrayClose.IsEnabled = s.ShowTray;
        if (!s.ShowTray) TrayClose.IsChecked = false;
        SetupTray();
    }

    // ================= tray icon =================

    WF.NotifyIcon? tray;
    ContextMenu? trayMenu;
    MenuItem? traySkip, trayShowRun;
    bool exiting;

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);

    void SetupTray()
    {
        var show = AppSettings.Load().ShowTray && !SelfTest.Active;
        if (!show) { tray?.Dispose(); tray = null; return; }
        if (tray != null) return;
        var ico = Application.GetResourceStream(new Uri("pack://application:,,,/backup.ico")).Stream;
        tray = new WF.NotifyIcon { Icon = new System.Drawing.Icon(ico), Text = "Backup", Visible = true };
        // A WPF menu rather than WinForms' ContextMenuStrip: it gets the app's Fluent styles (light or dark with the
        // system theme) and scales properly, where the WinForms one is always light and draws its check over the text.
        tray.MouseUp += (_, a) => { if (a.Button == WF.MouseButtons.Right) Dispatcher.Invoke(OpenTrayMenu); };
        tray.MouseClick += (_, a) => { if (a.Button == WF.MouseButtons.Left) ShowFromTray(); };
    }

    void OpenTrayMenu()
    {
        if (trayMenu == null)
        {
            MenuItem Item(string header, Action act) { var m = new MenuItem { Header = header }; m.Click += (_, _) => act(); return m; }
            trayMenu = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint, StaysOpen = false };
            trayMenu.Items.Add(Item("Open Backup", ShowFromTray));
            trayShowRun = Item("Show the backup window", () =>
            {
                AllowSetForegroundWindow(-1); // the run window is another process (and account): let it come to the front
                File.WriteAllText(RunWindow.ShowFlag, DateTime.Now.ToString("s"));
            });
            trayMenu.Items.Add(trayShowRun);
            trayMenu.Items.Add(Item("Back up now", () => BackupNow_Click(this, new RoutedEventArgs())));
            traySkip = new MenuItem { Header = "Skip the next nightly backup", IsCheckable = true };
            traySkip.Click += (_, _) => { Schedule.SkipToday = traySkip.IsChecked; _ = RefreshOverview(); };
            trayMenu.Items.Add(traySkip);
            trayMenu.Items.Add(new Separator());
            trayMenu.Items.Add(Item("Quit", () => { exiting = true; Close(); }));
        }
        traySkip!.IsChecked = Schedule.SkipToday;
        trayShowRun!.Visibility = File.Exists(Progress.File) ? Visibility.Visible : Visibility.Collapsed;
        // Windows closes a notification-area menu on an outside click only if the app owns the foreground window
        SetForegroundWindow(new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle());
        trayMenu.IsOpen = true;
    }

    public void ShowFromTray() => Dispatcher.Invoke(() =>
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    });

    // ---- progress ring drawn on the tray icon while a backup runs
    System.Drawing.Icon? trayBase;
    IntPtr trayHicon;
    int trayPct = -2;

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

    bool trayDrawFailed;
    void SetTrayProgress(double? pct)
    {
        if (tray == null || trayDrawFailed) return;
        try { DrawTrayProgress(pct); }
        catch (Exception x)
        {
            trayDrawFailed = true; // keep the plain icon; the tooltip still shows the percentage
            File.AppendAllText(Path.Combine(Paths.Logs, "app-errors.log"), $"{DateTime.Now:s} tray progress icon: {x}\n");
        }
    }

    /// <summary>A task that cannot say how far it is: a quarter arc that moves on at each poll.</summary>
    void SetTrayBusy()
    {
        if (tray == null || trayDrawFailed) return;
        try { DrawTrayProgress(null, (int)(DateTime.Now.TimeOfDay.TotalSeconds / 1.5) % 8 * 45); }
        catch (Exception x)
        {
            trayDrawFailed = true;
            File.AppendAllText(Path.Combine(Paths.Logs, "app-errors.log"), $"{DateTime.Now:s} tray busy icon: {x}\n");
        }
    }

    /// <param name="spin">start angle of a moving quarter arc instead of a percentage (null pct only)</param>
    void DrawTrayProgress(double? pct, int spin = -1)
    {
        int p = pct is { } v ? (int)Math.Clamp(Math.Round(v), 0, 100) : spin >= 0 ? 1000 + spin : -1;
        if (p == trayPct) return;
        trayPct = p;
        trayBase ??= tray.Icon;
        if (p < 0) { tray.Icon = trayBase; if (trayHicon != IntPtr.Zero) DestroyIcon(trayHicon); trayHicon = IntPtr.Zero; return; }
        int size = WF.SystemInformation.SmallIconSize.Width;
        using var bmp = new System.Drawing.Bitmap(size, size);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float w = Math.Max(2f, size / 7f), inset = w / 2 + 0.5f;
            var r = new System.Drawing.RectangleF(inset, inset, size - 2 * inset, size - 2 * inset);
            int pad = (int)Math.Ceiling(w * 1.6f);
            using (var small = new System.Drawing.Icon(trayBase!, size, size)) g.DrawIcon(small, new System.Drawing.Rectangle(pad, pad, size - 2 * pad, size - 2 * pad));
            using var track = new System.Drawing.Pen(System.Drawing.Color.FromArgb(110, 128, 128, 128), w);
            using var arc = new System.Drawing.Pen(System.Drawing.Color.FromArgb(255, 0x25, 0x7d, 0xe0), w) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round };
            g.DrawEllipse(track, r);
            if (p >= 1000) g.DrawArc(arc, r, spin - 90, 90);
            else if (p > 0) g.DrawArc(arc, r, -90, 360f * p / 100);
        }
        var h = bmp.GetHicon();
        tray.Icon = System.Drawing.Icon.FromHandle(h);
        if (trayHicon != IntPtr.Zero) DestroyIcon(trayHicon);
        trayHicon = h;
    }

    string trayText = "";
    void SetTrayText(string text)
    {
        if (tray == null || text == trayText) return;
        trayText = text;
        tray.Text = text.Length > 127 ? text[..126] + "…" : text;
    }

    /// <summary>Hide instead of closing when the tray option is on; clean up drives and the icon on a real exit.</summary>
    bool HideInsteadOfClosing() => !exiting && tray != null && AppSettings.Load().CloseToTray;

    /// <summary>Minimizing goes to the notification area as well, when that option is on.</summary>
    void MinimizeToTray()
    {
        if (WindowState == WindowState.Minimized && tray != null && !SelfTest.Active && AppSettings.Load().CloseToTray) Hide();
    }

    void CleanUpOnExit()
    {
        Mounts.UnmountAll();
        if (trayHicon != IntPtr.Zero) DestroyIcon(trayHicon);
        tray?.Dispose();
        tray = null;
    }
}

public static class Throttle
{
    public static string KopiaArg(double mbs) =>
        mbs <= 0 ? "--upload-bytes-per-second=unlimited" : $"--upload-bytes-per-second={(long)(mbs * 1_000_000)}";
}
