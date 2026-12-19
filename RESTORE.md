# Restore guide

Keep a copy of this file somewhere you can read without this PC (it is also in `restore-kit` on the backup SSD
and in Google Drive under `Backup restore guide`). You need:

- the **Drive backup password** and the **SSD backup password** (password manager)
- your Google account
- the **Veeam recovery USB** (or any PC to recreate it: Veeam Agent → *Create Recovery Media*)

## What is where

| Copy | Contents | History |
|---|---|---|
| Google Drive, hidden app-data folder, `kopia/` | Nightly Kopia backup (02:00) of `C:\Users\FiFo`, `D:\`, `E:\` and WSL `/home/ahmed` + `/etc`, minus the exclusions in `backup-plan.json` | set in `backup-plan.json` (now 10 latest, 30 daily, 26 weekly, 24 monthly, 5 yearly) |
| External 960 GB SSD, `X:\VeeamImages` | Veeam Agent images of the system drive, written whenever the SSD is plugged in | as kept by Veeam |
| Google Drive, hidden app-data folder, `kopia/` (source `X:\VeeamImages`) | Copy of `X:\VeeamImages` in the same Kopia repository as the nightly backup, uploaded by a nightly run while the SSD is connected; only what Veeam changed goes up each time | last 2 uploads |
| External SSD, `X:\kopia-full` | Full Kopia backups of the same sources, made by hand from the app (External SSD page) | last 3 (set in `backup-plan.json`) |
| External SSD, `X:\restore-kit` | kopia.exe, rclone.exe, the scripts, `backup-plan.json` and this guide | — |

`X:` is whatever letter the SSD gets (it is marked by `BACKUP-SSD.id` in its root; it was `F:`).
`E:\Backup\backup-plan.json` is the single list of sources, exclusion rules and retention. Edit it on the app's
**Exclusions** page; `policies.ps1` and `policies-wsl.sh` read it and apply it to the backups.

The app-data folder is not visible on the Drive website. Only rclone with the `gdrive-backup` remote (scope
`drive.appfolder`) can see it.

## A. Get back a file or folder (PC works)

Easiest: Start menu → **Backup** → **Restore**: pick Google Drive or the SSD, a source and a date, browse, then
*Restore to…* or *Restore to original place…*. By hand:

```powershell
kopia snapshot list E:\                      # or C:\Users\FiFo, D:\
kopia mount <snapshot-id> Z:                 # browse it as drive Z:, copy what you need, then Ctrl+C
kopia snapshot restore <snapshot-id>\path\to\folder E:\restored\folder --parallel=32
```

From Google Drive, add `--parallel=32` to every restore: Kopia looks each file up on Drive afresh (6–8 s per
read), and 32 reads at a time restore about 4× faster than Kopia's default of 8. From the SSD it makes no difference.

KopiaUI (`scoop install extras/kopiaui`) does the same with a browser view. WSL files: same commands inside WSL
as root, e.g. `wsl -u root /home/ahmed/.local/bin/kopia snapshot list`.

## B. A drive died, or a brand-new SSD

1. Put the new SSD in place of the failed one.
2. **If it was the system drive (C:), or Windows does not start**: plug in the external SSD, boot from the Veeam
   recovery USB (boot menu key at power-on) → *Bare Metal Recovery* → *Local storage* → pick `X:\VeeamImages` on
   the external SSD (if the SSD is lost: on another PC connect Kopia to the Drive repository as in step 4, then
   `kopia snapshot list --all` → the newest snapshot of `X:\VeeamImages` →
   `kopia snapshot restore <snapshot-id> <disk>:\VeeamImages --parallel=32` onto any USB disk with ~400 GB free, and point Veeam
   at that) → restore C: onto the new SSD → reboot.
   You now have Windows, apps, drivers and settings as of the image's date.
3. **If it was D: or E:**: restore that volume from the same image set if it is in it (Veeam → *Volume Level
   Restore*), otherwise create the volume, give it the same letter, and continue with step 4.
4. Bring files up to last night (or to the last SSD run, whichever is newer):
   ```powershell
   # from Drive (needs rclone signed in: restore-kit\setup-google-drive.ps1 steps 1–2, using "connect" instead of "create")
   kopia repository connect rclone --remote-path=gdrive-backup:kopia --rclone-exe=<path>\rclone.exe
   # or from the SSD
   kopia repository connect filesystem --path X:\kopia-full
   kopia snapshot list --all
   kopia snapshot restore <snapshot-id> E:\ --parallel=32   # repeat per source; restores over the image's older files
   ```
5. WSL: if the distro is gone, import the newest WSL export if you keep one, or install Ubuntu from the Store, then
   inside it, as root: connect to the repository the same way and `kopia snapshot restore <id> /home/ahmed`.
6. Apps that lived on a drive that was not imaged (e.g. `D:\Programs`): reinstall with JetBrains Toolbox and
   `winget import E:\Backup\winget-apps.json`.

## C. Check that backups are happening, and that they restore

- The app's **Health** page: a list of checks, plus **Test** (opens the backup, writes and restores a test backup
  byte for byte, checks the stored data, restores random real files and compares them) and **Dry run** (what a
  backup would take, without writing). Same from a prompt: `Backup.exe --test drive --level quick --headless`,
  result in `E:\Backup\last-test-drive.json`.
- `E:\Backup\last-run.json` and `E:\Backup\logs\` (one log per night), or the app's **Activity** page.
- The countdown dialog warns you if the previous night did not finish cleanly.
- `kopia snapshot list --all` shows dates of every snapshot.
