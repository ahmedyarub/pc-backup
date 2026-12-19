# Applies the backup plan (backup-plan.json: exclusions, retention, compression) to the Kopia repository
# that the given config file is connected to. Safe to run again: it replaces the ignore lists.
# Edit the rules in the Backup app (Exclusions page) or in backup-plan.json; WSL sources are applied by policies-wsl.sh.
param(
  [string]$ConfigFile = "$env:APPDATA\kopia\repository.config",
  [string]$Plan = (Join-Path $PSScriptRoot 'backup-plan.json')
)
$ErrorActionPreference = 'Stop'
function K { & kopia --config-file $ConfigFile @args; if ($LASTEXITCODE) { throw "kopia $args failed ($LASTEXITCODE)" } }
function Patterns($set) { @($set.rules | Where-Object { $_.enabled -ne $false } | ForEach-Object { $_.pattern }) }

$p = Get-Content $Plan -Raw | ConvertFrom-Json
$isSsd = [IO.Path]::GetFullPath($ConfigFile) -ieq [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'ssd.config'))
$r = if ($isSsd) { $p.retention.ssd } else { $p.retention.drive }

# Note: a source's own ignore list REPLACES the global one in Kopia, so every source gets the shared list + its own.
$global = Patterns ($p.sets | Where-Object id -eq 'windows-all')
K policy set --global --clear-ignore
if ($global.Count) { K policy set --global @($global | ForEach-Object { "--add-ignore=$_" }) }
K policy set --global --ignore-cache-dirs=true "--compression=$($p.compression)" `
  "--keep-latest=$($r.keepLatest)" "--keep-hourly=$($r.keepHourly)" "--keep-daily=$($r.keepDaily)" `
  "--keep-weekly=$($r.keepWeekly)" "--keep-monthly=$($r.keepMonthly)" "--keep-annual=$($r.keepAnnual)" `
  --enable-volume-shadow-copy=when-available --max-parallel-file-reads=8 `
  --ignore-dir-errors=true --ignore-file-errors=true   # logged and counted per snapshot, but do not abort the night

foreach ($s in $p.sets | Where-Object { $_.platform -eq 'windows' -and $_.source }) {
  K policy set $s.source --clear-ignore
  $all = @($global) + @(Patterns $s)
  if ($all.Count) { K policy set $s.source @($all | ForEach-Object { "--add-ignore=$_" }) }
}
"Policies applied."
