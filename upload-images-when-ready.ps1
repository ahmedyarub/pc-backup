# Waits until -NotBefore, until Veeam has finished the system image on the SSD and no backup run is in progress,
# then uploads <SSD>:\VeeamImages to Google Drive (same command as the app's "Uploading system images" step).
# The Backup app shows its progress: images-upload.state holds the waiting script's pid, images-upload.lock the
# uploading one's (the nightly run skips its own image upload while it exists), and rclone's progress goes to
# E:\Backup\logs\images-upload-<time>.log every 15 seconds.
param([datetime]$NotBefore = (Get-Date), [int]$MaxHours = 18, [switch]$EvenDuringBackup)

$kopia  = 'C:\Users\FiFo\scoop\apps\kopia\current\kopia.exe'
$lock   = 'E:\Backup\images-upload.lock'
$state  = 'E:\Backup\images-upload.state'
$log    = "E:\Backup\logs\images-upload-$(Get-Date -Format 'yyyyMMdd-HHmm').log"
$until  = (Get-Date).AddHours($MaxHours)
function Say($m) { $l = "$(Get-Date -Format 'yyyy/MM/dd HH:mm:ss') $m"; $l; Add-Content -Path $log -Value $l }

Set-Content $state $PID
try {
    Say "waiting for $($NotBefore.ToString('yyyy-MM-dd HH:mm')), for Veeam to finish the image and for no backup run to be in progress"
    while ($true) {
        if ((Get-Date) -gt $until) { Say "gave up after $MaxHours h"; exit 2 }
        # the latest job event (started / resumed / finished); other events such as "USB device ejected" come after it
        $ev = Get-WinEvent -LogName 'Veeam Agent' -MaxEvents 50 -ErrorAction SilentlyContinue |
              Where-Object { $_.Message -match 'finished with|has been started|has been resumed' } | Select-Object -First 1
        $veeamOk = $ev -and $ev.Message -match 'finished with (Success|Warning)'
        $runActive = (Test-Path 'E:\Backup\progress.json') -and -not $EvenDuringBackup   # removed when a backup run ends
        $src = Get-PSDrive -PSProvider FileSystem | ? { $_.Name -notin 'C','D','E' } | % { Join-Path $_.Root 'VeeamImages' } | ? { Test-Path $_ } | Select -First 1
        if ((Get-Date) -ge $NotBefore -and $veeamOk -and -not $runActive -and $src) { break }
        Start-Sleep 60
    }
    Say "Veeam: $($ev.TimeCreated) $($ev.Message.Split("`n")[0])"
    Say "uploading $src to the Kopia repository in Google Drive"
    Set-Content $lock $PID
    # policy for the images folder: keep in step with Images.PolicyArgs in the app (Services.cs)
    $pol = & $kopia policy set $src --compression=none --keep-latest=2 --keep-hourly=0 --keep-daily=0 --keep-weekly=0 `
        --keep-monthly=0 --keep-annual=0 --enable-volume-shadow-copy=never 2>&1 | ? { $_ -notmatch 'not actively tested' }
    if ($LASTEXITCODE) { Say "could not set the policy: $($pol | Select -Last 1)" }
    # upload limit from the Backup app's settings, for the time it starts (MB/s; 0 = none), as the app's runs do
    try {
        $st = Get-Content 'E:\Backup\settings.json' -Raw | ConvertFrom-Json
        $h = (Get-Date).Hour
        $day = if ($st.DayFrom -le $st.DayTo) { $h -ge $st.DayFrom -and $h -lt $st.DayTo } else { $h -ge $st.DayFrom -or $h -lt $st.DayTo }
        $mbs = if ($day) { $st.DayLimitMBps } else { $st.NightLimitMBps }
        $arg = if ($mbs -gt 0) { "--upload-bytes-per-second=$([long]($mbs * 1000000))" } else { '--upload-bytes-per-second=unlimited' }
        & $kopia repository throttle set $arg 2>&1 | Out-Null
        Say "upload limit: $(if ($mbs -gt 0) { "$mbs MB/s" } else { 'none' })"
    } catch { Say "could not read the upload limit: $_" }
    $progress = [IO.Path]::ChangeExtension($log, '.progress.txt')
    try {
        # stderr (the live progress) goes straight to a file, so the app can read it while Kopia runs
        $p = Start-Process -FilePath $kopia -ArgumentList @('snapshot', 'create', '--progress', "`"$src`"", '--description', '"system image"') `
             -NoNewWindow -PassThru -RedirectStandardError $progress -RedirectStandardOutput ([IO.Path]::ChangeExtension($log, '.out.txt'))
        $p.WaitForExit()
        $code = $p.ExitCode
    } finally { Remove-Item $lock -ErrorAction SilentlyContinue }
    Get-Content ([IO.Path]::ChangeExtension($log, '.out.txt')) -ErrorAction SilentlyContinue | ? { $_.Trim() } | % { Say "kopia: $_" }
    Say "kopia exit code $code"
    exit $code
} finally { Remove-Item $state -ErrorAction SilentlyContinue }
