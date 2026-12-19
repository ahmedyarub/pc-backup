# Full backup to the external SSD. Run it yourself when the SSD is connected (desktop shortcut "Backup to SSD").
# The SSD keeps the 3 most recent complete backups (each new run drops the oldest). It is a separate encrypted Kopia
# repository (X:\kopia-full) and does not need Google Drive or the internet to restore.
# Run as administrator so Volume Shadow Copy can capture open files.
$ErrorActionPreference = 'Stop'
$root = 'E:\Backup'
$cfg  = Join-Path $root 'ssd.config'
$marker = 'BACKUP-SSD.id'
$sources = @('C:\Users\FiFo', 'D:\', 'E:\')

# ---------- find the SSD ----------
$drive = Get-Volume | Where-Object { $_.DriveLetter -and (Test-Path "$($_.DriveLetter):\$marker") } | Select-Object -First 1
if (-not $drive) {
    $ext = Get-Volume | Where-Object { $_.DriveLetter -and $_.DriveLetter -notin 'C','D','E' -and $_.DriveType -in 'Removable','Fixed' }
    if (-not $ext) { Write-Host 'No external drive found. Connect the backup SSD and run again.' -ForegroundColor Yellow; exit 1 }
    $ext | Format-Table DriveLetter, FileSystemLabel, @{n='SizeGB';e={[math]::Round($_.Size/1GB)}}, @{n='FreeGB';e={[math]::Round($_.SizeRemaining/1GB)}}
    $letter = Read-Host 'Which drive letter is the backup SSD? (first time only)'
    $drive = $ext | Where-Object DriveLetter -eq $letter.Trim(':').ToUpper()
    if (-not $drive) { throw "No such external drive: $letter" }
    "Backup SSD registered $(Get-Date -Format s)" | Set-Content "$($drive.DriveLetter):\$marker"
}
$X = "$($drive.DriveLetter):"
$repo = "$X\kopia-full"
Write-Host "Backup SSD: $X ($([math]::Round($drive.SizeRemaining/1GB)) GB free)" -ForegroundColor Cyan

# ---------- connect (password asked on first use, and if the drive letter changed) ----------
$connected = $false
if (Test-Path $cfg) { $connected = ((Get-Content $cfg -Raw) -match [regex]::Escape(($repo -replace '\\','\\'))) }
if (-not $connected) {
    if (Test-Path "$repo\kopia.repository.f") {
        & kopia --config-file $cfg repository connect filesystem --path $repo
    } else {
        New-Item -ItemType Directory -Force $repo | Out-Null
        Write-Host 'Creating the SSD repository. Choose its password and store it in your password manager.' -ForegroundColor Yellow
        & kopia --config-file $cfg repository create filesystem --path $repo --description 'Full backup (external SSD)'
    }
    if ($LASTEXITCODE) { throw 'Could not open the SSD repository.' }
}
& "$root\policies.ps1" -ConfigFile $cfg | Out-Null
# one backup only: keep the latest snapshot of each source, nothing else
& kopia --config-file $cfg policy set --global --keep-latest=3 --keep-hourly=0 --keep-daily=0 --keep-weekly=0 --keep-monthly=0 --keep-annual=0 | Out-Null

# ---------- back up ----------
$failed = @()
foreach ($s in $sources) {
    Write-Host "`n== $s" -ForegroundColor Cyan
    & kopia --config-file $cfg snapshot create $s --description 'ssd full'
    if ($LASTEXITCODE) { $failed += $s }
}
Write-Host "`n== WSL /home/ahmed and /etc" -ForegroundColor Cyan
$wslRepo = '/mnt/' + $X.Substring(0,1).ToLower() + '/kopia-full'
$wk = '/home/ahmed/.local/bin/kopia --config-file /root/.config/kopia/ssd.config'
& wsl.exe -d Ubuntu -u root -e bash -c "$wk repository status >/dev/null 2>&1 || $wk repository connect filesystem --path $wslRepo"
& wsl.exe -d Ubuntu -u root -e bash -c "$wk snapshot create /home/ahmed /etc --description 'ssd full'"
if ($LASTEXITCODE) { $failed += 'WSL' }

# ---------- drop the previous backup and free its space ----------
& kopia --config-file $cfg snapshot expire --all --delete
& kopia --config-file $cfg maintenance run --full --safety=none

# ---------- restore kit (tools and guide, so a restore needs nothing else) ----------
$kit = "$X\restore-kit"; New-Item -ItemType Directory -Force $kit | Out-Null
Copy-Item "$env:USERPROFILE\scoop\apps\kopia\current\kopia.exe", "$env:USERPROFILE\scoop\apps\rclone\current\rclone.exe" -Destination $kit -Force
Copy-Item "$root\*.ps1", "$root\*.sh", "$root\*.md" -Destination $kit -Force

$free = [math]::Round((Get-Volume -DriveLetter $X.Substring(0,1)).SizeRemaining / 1GB)
if ($failed) { Write-Host "`nFinished with errors in: $($failed -join ', '). SSD free: $free GB" -ForegroundColor Red; exit 1 }
Write-Host "`nSSD backup complete. SSD free: $free GB. You can disconnect it." -ForegroundColor Green
