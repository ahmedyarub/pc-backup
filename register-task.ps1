#Requires -RunAsAdministrator
# Registers the "Nightly Backup" scheduled task. The Backup app calls this (Settings > Save schedule); you can also
# run it yourself as administrator. Daily at -Time, wakes the PC, runs a missed start as soon as possible, elevated
# (needed for Volume Shadow Copy), only while you are signed in (the countdown needs your desktop).
param([string]$Time = '02:00', [string]$Exe = 'E:\Backup\app\Backup.exe')
$user = "$env:USERDOMAIN\$env:USERNAME"
$action = New-ScheduledTaskAction -Execute $Exe -Argument '--run drive --scheduled' -WorkingDirectory 'E:\Backup'
$trigger = New-ScheduledTaskTrigger -Daily -At $Time
$settings = New-ScheduledTaskSettingsSet -WakeToRun -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
  -ExecutionTimeLimit (New-TimeSpan -Hours 20) -MultipleInstances IgnoreNew
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
Register-ScheduledTask -TaskName 'Nightly Backup' -TaskPath '\Backup\' -Action $action -Trigger $trigger `
  -Settings $settings -Principal $principal -Description "Kopia backup to Google Drive with a cancellable countdown ($Exe)" -Force | Out-Null
Get-ScheduledTask -TaskName 'Nightly Backup' -TaskPath '\Backup\' | Select-Object TaskName, State
