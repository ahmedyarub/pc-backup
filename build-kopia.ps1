# Builds the Backup app's own Kopia: stock Kopia at the installed version plus the patches in kopia-patches\
# (maintenance names each task; long repository listings report progress). The repository format is untouched:
# stock Kopia reads and restores everything this build writes, so RESTORE.md's plain-Kopia steps still apply.
# Needs git and Go (scoop install go). Output: E:\Backup\kopia-custom\kopia.exe, which the app uses when present.
param(
    [string]$Commit = '72ec08fd8edb86c67ed27099bf1b955e1f308ffa', # Kopia 0.23.1, the version scoop installed
    [string]$Version = '0.23.1-backupapp',
    [string]$Src = 'E:\kopia-src',
    [string]$Out = (Join-Path $PSScriptRoot 'kopia-custom\kopia.exe')
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path $Src)) { git clone -q --filter=blob:none https://github.com/kopia/kopia.git $Src }
Push-Location $Src
try {
    git checkout -q --detach $Commit
    git reset -q --hard $Commit
    foreach ($p in Get-ChildItem (Join-Path $PSScriptRoot 'kopia-patches') -Filter *.patch | Sort-Object Name) {
        git apply --whitespace=nowarn $p.FullName
        if ($LASTEXITCODE) { throw "could not apply $($p.Name)" }
    }
    New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
    $ld = "-s -w -X github.com/kopia/kopia/repo.BuildVersion=$Version -X github.com/kopia/kopia/repo.BuildInfo=$($Commit.Substring(0,7))+patches -X github.com/kopia/kopia/repo.BuildGitHubRepo=kopia/kopia"
    go build -trimpath -ldflags $ld -o $Out .
    if ($LASTEXITCODE) { throw 'go build failed' }
    & $Out --version
}
finally { Pop-Location }
