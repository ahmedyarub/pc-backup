# Nightly backup to Google Drive (Kopia repository behind rclone, in Drive's hidden app-data folder).
# Started by the "Nightly Backup" scheduled task at 02:00. Shows a 30-second countdown that can be cancelled.
param([int]$Countdown = 30, [switch]$NoPrompt, [switch]$DryRun)
$ErrorActionPreference = 'Continue'
$root    = 'E:\Backup'
$logDir  = Join-Path $root 'logs'
$status  = Join-Path $root 'last-run.json'
$sources = @('C:\Users\FiFo', 'D:\', 'E:\')
$wslHome = '/home/ahmed'
New-Item -ItemType Directory -Force $logDir | Out-Null
$log = Join-Path $logDir ("nightly-{0:yyyyMMdd-HHmm}.log" -f (Get-Date))
function Log($m) { $line = "{0:HH:mm:ss} {1}" -f (Get-Date), $m; Add-Content $log $line; $line }

# ---------- countdown dialog ----------
function Show-Countdown([int]$seconds, [string]$warning) {
    Add-Type -AssemblyName System.Windows.Forms, System.Drawing
    $f = New-Object Windows.Forms.Form -Property @{ Text = 'Nightly backup'; Width = 440; Height = 190; TopMost = $true;
        StartPosition = 'CenterScreen'; FormBorderStyle = 'FixedDialog'; MaximizeBox = $false; MinimizeBox = $false }
    $l = New-Object Windows.Forms.Label -Property @{ Left = 20; Top = 15; Width = 390; Height = 70; Font = New-Object Drawing.Font('Segoe UI', 10) }
    $go = New-Object Windows.Forms.Button -Property @{ Text = 'Start now'; Left = 200; Top = 100; Width = 100; DialogResult = 'OK' }
    $no = New-Object Windows.Forms.Button -Property @{ Text = 'Cancel'; Left = 310; Top = 100; Width = 100; DialogResult = 'Cancel' }
    $f.Controls.AddRange(@($l, $go, $no)); $f.AcceptButton = $go; $f.CancelButton = $no
    $text = { "Backup to Google Drive starts in $($script:left) s.`n$warning" }
    $script:left = $seconds
    $l.Text = & $text
    $t = New-Object Windows.Forms.Timer -Property @{ Interval = 1000 }
    $t.Add_Tick({ $script:left--; $l.Text = & $text; if ($script:left -le 0) { $t.Stop(); $f.DialogResult = 'OK'; $f.Close() } })
    $t.Start()
    $r = $f.ShowDialog(); $t.Stop(); $f.Dispose()
    return $r -eq 'OK'
}

$warning = ''
if (Test-Path $status) {
    $prev = Get-Content $status -Raw | ConvertFrom-Json
    if ($prev.result -ne 'ok') { $warning = "Last run ($($prev.finished)) did not finish cleanly: $($prev.result). Log: $($prev.log)" }
}
if (-not $NoPrompt -and -not (Show-Countdown $Countdown $warning)) {
    Log 'Cancelled from the countdown dialog.'
    @{ result = 'cancelled'; finished = (Get-Date -Format s); log = $log } | ConvertTo-Json | Set-Content $status
    exit 0
}

if ($DryRun) { Log 'Dry run: the countdown finished; no backup started.'; exit 0 }

# ---------- app list (for reinstalling apps that are not in an image) ----------
& winget export -o (Join-Path $root 'winget-apps.json') --accept-source-agreements *>> $log
& scoop export *> (Join-Path $root 'scoop-apps.json')

# ---------- Windows sources ----------
$failed = @()
Log "Starting. Sources: $($sources -join ', ')"
foreach ($s in $sources) {
    Log "snapshot $s"
    & kopia snapshot create $s --description "nightly" --no-progress *>> $log
    if ($LASTEXITCODE) { $failed += $s; Log "FAILED $s (exit $LASTEXITCODE)" }
}

# ---------- WSL (Kopia for Linux, run as root so owners and permissions are kept; same Drive repository) ----------
Log "snapshot WSL $wslHome and /etc"
& wsl.exe -d Ubuntu -u root -e /home/ahmed/.local/bin/kopia snapshot create $wslHome /etc --description nightly --no-progress *>> $log
if ($LASTEXITCODE) { $failed += 'WSL'; Log "FAILED WSL (exit $LASTEXITCODE)" }

# ---------- system images (Veeam writes them weekly; upload whatever is new) ----------
if (Test-Path 'E:\SystemImages') {
    Log 'sync E:\SystemImages to Drive'
    & rclone sync 'E:\SystemImages' 'gdrive-backup:system-images' --transfers 4 --log-level NOTICE *>> $log
    if ($LASTEXITCODE) { $failed += 'system images'; Log "FAILED system image upload (exit $LASTEXITCODE)" }
}

$result = if ($failed) { 'failed: ' + ($failed -join ', ') } else { 'ok' }
Log "Done: $result"
@{ result = $result; finished = (Get-Date -Format s); log = $log } | ConvertTo-Json | Set-Content $status
# keep 90 days of logs
Get-ChildItem $logDir -Filter 'nightly-*.log' | Where-Object LastWriteTime -lt (Get-Date).AddDays(-90) | Remove-Item
exit ([int][bool]$failed)
