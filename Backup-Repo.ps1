param(
    [string]$RepoRoot = $PSScriptRoot,
    [string]$OriginPath = $null,
    [string]$BundlePath = $null
)

$ErrorActionPreference = 'Stop'

$repoFull = (Resolve-Path -LiteralPath $RepoRoot).Path
$localConfig = Join-Path $repoFull 'Backup-Repo.local.ps1'
if (Test-Path -LiteralPath $localConfig) {
    $cfg = & $localConfig
    if ($cfg -is [hashtable] -or $cfg -is [System.Collections.IDictionary]) {
        if (-not $PSBoundParameters.ContainsKey('OriginPath') -and $cfg['OriginPath']) {
            $OriginPath = [string]$cfg['OriginPath']
        }
        if (-not $PSBoundParameters.ContainsKey('BundlePath') -and $cfg['BundlePath']) {
            $BundlePath = [string]$cfg['BundlePath']
        }
    }
}

if ([string]::IsNullOrWhiteSpace($OriginPath)) {
    $parentDir = Split-Path -Parent $repoFull
    $OriginPath = Join-Path $parentDir 'AirToss.git'
}

$git = 'C:\Program Files\Git\cmd\git.exe'
if (!(Test-Path -LiteralPath $git)) {
    $cmd = Get-Command git -ErrorAction SilentlyContinue
    if (!$cmd) {
        throw 'Git is not installed.'
    }
    $git = $cmd.Source
}

Push-Location -LiteralPath $repoFull
try {
    if (Test-Path -LiteralPath $OriginPath) {
        & $git push origin --all
        if ($LASTEXITCODE -ne 0) { throw "git push --all failed ($LASTEXITCODE)" }
        & $git push origin --tags
        if ($LASTEXITCODE -ne 0) { throw "git push --tags failed ($LASTEXITCODE)" }
    } else {
        Write-Warning "Bare remote not found at $OriginPath; skipping remote push."
    }

    if (![string]::IsNullOrWhiteSpace($BundlePath)) {
        $bundleDir = Split-Path -Parent $BundlePath
        if (![string]::IsNullOrWhiteSpace($bundleDir) -and !(Test-Path -LiteralPath $bundleDir)) {
            New-Item -ItemType Directory -Path $bundleDir -Force | Out-Null
        }
        $tmp = "$BundlePath.tmp"
        if (Test-Path -LiteralPath $tmp) {
            Remove-Item -LiteralPath $tmp -Force
        }
        & $git bundle create $tmp --all
        if ($LASTEXITCODE -ne 0) { throw "git bundle create failed ($LASTEXITCODE)" }
        & $git bundle verify $tmp | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "git bundle verify failed ($LASTEXITCODE)" }
        Move-Item -LiteralPath $tmp -Destination $BundlePath -Force
        Write-Output "Synced Git backup -> Origin: $OriginPath | Bundle: $BundlePath"
    } else {
        Write-Output "Synced Git backup -> Origin: $OriginPath (bundle export skipped; pass -BundlePath to enable)."
    }
} finally {
    Pop-Location
}
