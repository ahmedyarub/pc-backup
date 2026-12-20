using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace BackupApp;

/// <summary>
/// Backup.exe --setup-elevated (started elevated from Settings). Under Windows' Administrator protection the elevated
/// backup runs as a separate admin account with its own Credential Manager, so the repository and e-mail passwords are
/// typed here once, checked, and saved into that account's Credential Manager. Nothing is saved unless it works.
/// </summary>
public sealed class ElevatedSetupWindow : Window
{
    readonly PasswordBox drivePw = new(), ssdPw = new(), mailPw = new();
    readonly TextBlock result = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
    readonly Button save = new() { Content = "Check and save", Padding = new Thickness(16, 6, 16, 6), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 16, 0, 0) };

    public ElevatedSetupWindow()
    {
        Title = "Set up elevated backups";
        Width = 560; SizeToContent = SizeToContent.Height; WindowStartupLocation = WindowStartupLocation.CenterScreen; ResizeMode = ResizeMode.NoResize;
        var st = AppSettings.Load();
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "Set up elevated backups", FontSize = 20, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8),
            Text = Account.IsOtherThanUser
                ? "Windows' Administrator protection runs the nightly backup as a separate admin account, which cannot read the passwords " +
                  "Kopia and the e-mail alerts keep in your Credential Manager. Type them here once: each is checked, then saved in that " +
                  "admin account's own Credential Manager. Leave a box empty to skip it."
                : "This window is running as your own account, so Administrator protection is not in the way: elevated backups already use your saved passwords.",
        });
        void Field(string label, PasswordBox box, bool show)
        {
            if (!show) return;
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 10, 0, 4) });
            panel.Children.Add(box);
        }
        Field("Google Drive backup password (the Kopia repository password)", drivePw, true);
        Field("External SSD backup password (checked only while the SSD is connected)", ssdPw, File.Exists(Paths.SsdConfig));
        Field($"E-mail app password for {st.SmtpUser} (a test e-mail is sent)", mailPw, st.SmtpUser.Length > 0 && st.EmailTo.Length > 0);
        save.Click += async (_, _) => await CheckAndSave();
        panel.Children.Add(save);
        panel.Children.Add(result);
        Content = panel;
        if (!Account.IsOtherThanUser) save.IsEnabled = false;
    }

    async Task CheckAndSave()
    {
        save.IsEnabled = false;
        result.Text = "Checking…";
        var lines = new List<string>();
        var old = Account.LoadSetup();
        bool drive = old?.Drive == true, ssd = old?.Ssd == true, email = old?.Email == true;

        async Task<bool> Repo(string name, string cfg, string target, string pw)
        {
            var r = await Proc.RunAsync(Paths.Kopia, new[] { "--config-file", cfg, "repository", "status" }, null,
                new Dictionary<string, string> { ["KOPIA_PASSWORD"] = pw });
            if (!r.Ok) { lines.Add($"✕ {name}: not saved. Kopia said: {r.All.Trim().Split('\n').LastOrDefault()?.Trim()}"); return false; }
            Secrets.Save(target, "kopia", pw);
            lines.Add($"✓ {name}: password checked and saved");
            return true;
        }

        if (drivePw.Password.Length > 0) drive = await Repo("Google Drive", Paths.DriveConfig, Account.DriveTarget, drivePw.Password);
        if (ssdPw.Password.Length > 0) ssd = await Repo("External SSD", Paths.SsdConfig, Account.SsdTarget, ssdPw.Password);
        if (mailPw.Password.Length > 0)
        {
            var st = AppSettings.Load();
            var before = Secrets.Load(Mailer.CredTarget);
            Secrets.Save(Mailer.CredTarget, st.SmtpUser, mailPw.Password);
            try
            {
                await Task.Run(() => Mailer.Send("Backup: elevated backups can send alerts", "The elevated backup account can now send e-mail alerts."));
                email = true;
                lines.Add("✓ E-mail: test e-mail sent, password saved");
            }
            catch (Exception x)
            {
                if (before is { Length: > 0 }) Secrets.Save(Mailer.CredTarget, st.SmtpUser, before); else Secrets.Delete(Mailer.CredTarget);
                lines.Add("✕ E-mail: not saved. " + x.Message);
            }
        }

        // WSL, winget and scoop run as you through your Explorer session: check that once here
        try
        {
            var w = await Proc.RunAsync("wsl.exe", new[] { "-d", "Ubuntu", "-u", "root", "-e", "true" });
            lines.Add(w.Ok ? "✓ WSL: runs as you from the elevated backup" : "✕ WSL: " + w.All.Trim());
        }
        catch (Exception x) { lines.Add("✕ WSL: " + x.Message); }

        File.WriteAllText(Account.SetupFile, JsonSerializer.Serialize(new Account.SetupState(DateTime.Now, drive, ssd, email)));
        drivePw.Clear(); ssdPw.Clear(); mailPw.Clear();
        result.Text = string.Join("\n", lines.DefaultIfEmpty("Nothing to check: all boxes were empty."));
        save.IsEnabled = true;
    }
}
