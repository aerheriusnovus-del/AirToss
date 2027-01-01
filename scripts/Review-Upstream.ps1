[CmdletBinding()]
param(
    [string]$Baseline = 'v0.2.11',
    [string[]]$Commits = @(),
    [string]$UpstreamUrl = 'https://github.com/Ding-Kyoma/AirFlash.git',
    [switch]$IncludeDiff
)

$ErrorActionPreference = 'Stop'
$tempDir = Join-Path ([IO.Path]::GetTempPath()) ('airtoss-upstream-review-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null
try {
    $gitDir = Join-Path $tempDir 'upstream.git'
    git init --bare --quiet $gitDir
    if ($LASTEXITCODE -ne 0) { throw 'git init --bare failed' }
    git --git-dir=$gitDir fetch --no-tags --quiet $UpstreamUrl "refs/tags/$Baseline:refs/tags/$Baseline"
    if ($LASTEXITCODE -ne 0) { throw "Failed to fetch baseline tag $Baseline" }

    git --git-dir=$gitDir fetch --no-tags --quiet $UpstreamUrl 'refs/heads/main:refs/remotes/upstream/main'
    if ($LASTEXITCODE -eq 0) {
        Write-Output "=== Upstream main commits after $Baseline (first 40) ==="
        git --no-pager --git-dir=$gitDir log --oneline "refs/tags/$Baseline..refs/remotes/upstream/main" | Select-Object -First 40
    }

    foreach ($c in $Commits) {
        git --git-dir=$gitDir fetch --no-tags --quiet $UpstreamUrl $c
        if ($LASTEXITCODE -ne 0) { Write-Warning "Failed to fetch commit $c"; continue }
        $sha = (git --git-dir=$gitDir rev-parse FETCH_HEAD).Trim()
        Write-Output "`n=== Commit $sha ==="
        git --no-pager --git-dir=$gitDir show --stat --format=fuller $sha
        if ($IncludeDiff) { git --no-pager --git-dir=$gitDir show --format= $sha }
    }
} finally {
    if (Test-Path -LiteralPath $tempDir) {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
