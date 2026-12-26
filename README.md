# PC Backup

A personal Windows backup setup and its desktop app (WPF, .NET): nightly versioned, encrypted backups to Google
Drive's hidden app-data folder with [Kopia](https://kopia.io) over [rclone](https://rclone.org), system images with
Veeam Agent for Windows, and an occasional full copy on an external SSD. Restore steps: [RESTORE.md](RESTORE.md).

It is built for one PC, so paths such as `C:\Users\FiFo` and `E:\Backup` are this machine's; the sources, exclusions
and retention live in a `backup-plan.json` next to the app (not published here) that the app's Exclusions page edits.
`index.html` and `privacy.html` are the app's home page and privacy policy (GitHub Pages), required by Google for the
app's own OAuth client.

| File | What it does | Who runs it |
|---|---|---|
| `setup-google-drive.ps1` | One-time: Google sign-in for rclone (Drive app-data folder only), creates the encrypted Kopia repository in Drive, applies policies, connects WSL | you, once |
| `register-task.ps1` | Registers the scheduled task `\Backup\Nightly Backup` (02:00 daily, wakes the PC, catches up after a missed start) | you, once, as administrator |
| `nightly.ps1` | The original script version of the nightly run (the app's `--run drive` replaced it): 30 s countdown dialog → app lists → Kopia snapshots of `C:\Users\FiFo`, `D:\`, `E:\` → WSL `/home/ahmed` + `/etc`. `-DryRun` shows only the dialog. | — |
| `upload-images-when-ready.ps1` | Waits for Veeam to finish an image, then backs the SSD's `VeeamImages` up into the Drive repository with Kopia (only the changed parts after Veeam merges a restore point) | you, after a Veeam run |
| `ssd-full-backup.ps1` | A full backup to the external SSD (keeps the last 3) + restore kit | you, when the SSD is connected, as administrator |
| `policies.ps1` / `policies-wsl.sh` | Exclusions, retention, compression for each source | the setup scripts |
| `logs/`, `last-run.json` | One log per night, last result | — |
| `winget-apps.json`, `scoop-apps.json` | Installed apps, refreshed nightly | — |

Not in the file backup, on purpose: Windows and installed apps (in the system image or reinstallable), SDKs,
package caches, build output (`node_modules`, `.venv`, `cmake-build-*` …), Android emulators, `D:\claude-tmp`,
the WSL disk file (its files are backed up from inside WSL), and `E:\GDrive` (already in Google Drive).

Tools: Kopia and rclone via scoop on Windows; the same versions in WSL under `/home/ahmed/.local/bin`.
Veeam Agent for Windows (free edition: one job).

## The Backup app (Start menu: "Backup")

`app\Backup.exe` (source in `app-src`, build with `dotnet publish -c Release -o E:\Backup\app`) is the front end for all of the above:

- **Overview**: status of the nightly Google Drive backup, the external SSD and the system image, with the last 14
  nights, backed-up size over time, Drive space and what fills the SSD; live progress and time left; Back up now; skip tonight.
- **Health**: a score and a list of checks; **Test** (opens the backup, writes and restores a test backup byte for byte,
  reads back part of the stored data, restores random real files and compares them) and **Dry run**; monthly reminder
  and a project restore drill (restores a git repository and runs `git fsck`).
- **Restore**: browse any backup (Drive or SSD), search, every version of a file, compare two backups, open a backup
  as a drive letter, keep a backup forever, restore to a folder or to its original place.
- **Insights**: size per source over time, files read per day, nightly results calendar, biggest folders.
- **External SSD**: register the SSD, set/unlock its password, run the full backup (asks for administrator approval).
- **Exclusions**: rule sets per source, with presets, history and what each rule leaves out.
- **Activity**: every run's log, with the time each step took.
- **Settings**: schedule and countdown, upload speed limits (day/night, pause on metered connections), e-mail alerts,
  emergency sheet, tray icon, Google Drive sign-in and password.

The run window lists the steps with how long each took; the tray icon shows a progress ring during backups and
the system-image upload. After each nightly run the app compares it with the night before and keeps the previous
version if many files vanished or the size jumped.

The scheduled task runs `Backup.exe --run drive --scheduled` (countdown, then the backup); `--run ssd` is the SSD backup.
When a scheduled run ends (also when it was paused, skipped, cancelled or failed) it starts the task `\WindowsUpgrader\Nightly`
([windows-upgrader](https://github.com/ahmedyarub/windows-upgrader)), which updates the PC only if tonight's `last-run.json` says `ok`.
The `.ps1` scripts still work on their own and go into the SSD's restore kit together with the app.

Google sign-in: use your own OAuth client (Google Cloud project, Drive API enabled, OAuth client of type
"Desktop app", publishing status "In production" so the token does not expire after 7 days). rclone's shared
client is often rate-limited ("Error 403: rate_limit_exceeded").

## Licence

[MIT](LICENSE).
