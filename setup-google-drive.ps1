# One-time setup of the Google Drive backup. Run it yourself in a normal PowerShell window:
#   pwsh -File E:\Backup\setup-google-drive.ps1
# 1. rclone opens the browser for the Google sign-in and asks for access to Drive's hidden app-data folder only.
# 2. Kopia asks you to choose the repository password (twice). Store it in your password manager:
#    without it the backup cannot be opened.
# 3. WSL connects to the same repository and asks for the same password once.
$ErrorActionPreference = 'Stop'
$rclone = (Get-Command rclone).Source
$rcloneExe = (Resolve-Path "$env:USERPROFILE\scoop\apps\rclone\current\rclone.exe").Path
$remote = 'gdrive-backup'

Write-Host "`n[1/4] Google Drive sign-in (browser opens)" -ForegroundColor Cyan
if (-not ((& rclone listremotes) -contains "${remote}:")) {
    & rclone config create $remote drive scope=drive.appfolder root_folder_id=appDataFolder
    if ($LASTEXITCODE) { throw 'rclone config failed' }
}
& rclone mkdir "${remote}:kopia"
& rclone about "${remote}:"
Write-Host "rclone remote '$remote' works. It only sees Drive's hidden app-data folder; Drive for Desktop never syncs it." -ForegroundColor Green

Write-Host "`n[2/4] Create the encrypted Kopia repository in Drive (choose the password now)" -ForegroundColor Cyan
& kopia repository status *> $null
if ($LASTEXITCODE) {
    & kopia repository create rclone --remote-path="${remote}:kopia" --rclone-exe="$rcloneExe" --description='Nightly backup (Google Drive)'
    if ($LASTEXITCODE) { throw 'kopia repository create failed' }
} else { Write-Host 'Already connected to a repository; leaving it as is.' }

Write-Host "`n[3/4] Apply exclusions, retention and compression" -ForegroundColor Cyan
& "$PSScriptRoot\policies.ps1"

Write-Host "`n[4/4] Connect WSL (as root) to the same repository (same password)" -ForegroundColor Cyan
$conf = (& rclone config file | Select-Object -Last 1).Trim()
$wslConf = '/mnt/' + $conf.Substring(0,1).ToLower() + ($conf.Substring(2) -replace '\\','/')
& wsl.exe -d Ubuntu -u root -e bash -c "mkdir -p /root/.config/rclone && cp '$wslConf' /root/.config/rclone/rclone.conf && chmod 600 /root/.config/rclone/rclone.conf"
& wsl.exe -d Ubuntu -u root -e /home/ahmed/.local/bin/kopia repository connect rclone --remote-path="${remote}:kopia" --rclone-exe=/home/ahmed/.local/bin/rclone
if ($LASTEXITCODE) { throw 'WSL kopia connect failed' }
& wsl.exe -d Ubuntu -u root -e bash /mnt/e/Backup/policies-wsl.sh

Write-Host "`nDone. Next: register the 02:00 task (register-task.ps1, as administrator)." -ForegroundColor Green
