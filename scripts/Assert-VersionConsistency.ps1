# Version consistency checker for AirToss.
# Non-tag runs (no -Version / -Tag argument) verify that Directory.Build.props <Version>,
# Engine/Cargo.toml [package] version, Installer AppVersion and any csproj <Version>
# override agree, and that BrowserExtension/manifest.json has a semantic x.y.z version.
# With -Tag <tag> (e.g. v1.0.1 or v1.0.1-rc.1):
#   Strip the leading 'v'. The remaining tag string must match <Version> and Cargo
#   version exactly, OR for prerelease tags ('<core>-<suffix>') its numeric core before '-'
#   must match <Version> and Cargo version. Thus Cargo and props always carry x.y.z,
#   while a tag may append a prerelease suffix like -rc.1.
# Android versionName in Android/app/build.gradle and BrowserExtension manifest version
# are independently versioned and are never required to equal the desktop app version.
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [Alias('Version')]
    [string]$Tag,

    [string]$RepoRoot = ''
)

$ErrorActionPreference = 'Stop'
$scriptDir = if ($PSScriptRoot) { $PSScriptRoot } elseif ($MyInvocation.MyCommand.Path) { Split-Path -Parent $MyInvocation.MyCommand.Path } else { Join-Path (Get-Location).Path 'scripts' }
if ([string]::IsNullOrWhiteSpace($RepoRoot)) { $RepoRoot = (Resolve-Path (Join-Path $scriptDir '..')).Path }
$errors = [System.Collections.Generic.List[string]]::new()

function Get-XmlText {
    param($Node)
    if ($null -eq $Node) { return $null }
    $val = if ($Node -is [string]) { $Node } else { [string]$Node.InnerText }
    if ([string]::IsNullOrWhiteSpace($val)) { return $null }
    return $val.Trim()
}

$propsPath = Join-Path $RepoRoot 'Directory.Build.props'
[xml]$propsXml = Get-Content -Raw -Encoding UTF8 -LiteralPath $propsPath
$propsVersion = $null
foreach ($pg in @($propsXml.Project.PropertyGroup)) {
    $v = Get-XmlText -Node $pg.Version
    if ($v) { $propsVersion = $v; break }
}
if (-not $propsVersion) {
    $errors.Add("Could not read <Version> from Directory.Build.props")
}

$cargoPath = Join-Path $RepoRoot 'Engine\Cargo.toml'
$cargoText = Get-Content -Raw -Encoding UTF8 -LiteralPath $cargoPath
$packageMatch = [regex]::Match($cargoText, '(?ms)^\[package\]\s*(.*?)(?=^\[|\z)')
$cargoVersion = $null
if ($packageMatch.Success) {
    $verMatch = [regex]::Match($packageMatch.Groups[1].Value, '(?m)^version\s*=\s*"([^"]+)"')
    if ($verMatch.Success) { $cargoVersion = $verMatch.Groups[1].Value }
}
if (-not $cargoVersion) {
    $errors.Add("Could not read [package] version from Engine/Cargo.toml")
}

if ($propsVersion -and $cargoVersion -and $propsVersion -ne $cargoVersion) {
    $errors.Add("Version mismatch: Directory.Build.props <Version>=$propsVersion != Engine/Cargo.toml version=$cargoVersion")
}

# Reject explicit <Version> overrides in project files that disagree with Directory.Build.props.
$csprojFiles = Get-ChildItem -Path $RepoRoot -Filter '*.csproj' -Recurse -File |
    Where-Object { $_.FullName -notmatch '[\\/](bin|obj|\.tools|\.git|dist|dist-installer|backups)[\\/]' }
foreach ($csproj in $csprojFiles) {
    try {
        [xml]$projXml = Get-Content -Raw -Encoding UTF8 -LiteralPath $csproj.FullName
        foreach ($pg in @($projXml.Project.PropertyGroup)) {
            $v = Get-XmlText -Node $pg.Version
            if ($v -and $propsVersion -and $v -ne $propsVersion) {
                $errors.Add("$($csproj.FullName) overrides <Version> to $v (expected $propsVersion)")
            }
        }
    } catch {
        $errors.Add("Failed to parse $($csproj.FullName): $($_.Exception.Message)")
    }
}

# Installer/AirToss.iss default AppVersion must match props (InstallerTests.ps1 enforces this too).
$issPath = Join-Path $RepoRoot 'Installer\AirToss.iss'
if (Test-Path -LiteralPath $issPath) {
    $issText = Get-Content -Raw -Encoding UTF8 -LiteralPath $issPath
    $issMatch = [regex]::Match($issText, '#define\s+AppVersion\s+"([^"]+)"')
    if (-not $issMatch.Success) {
        $errors.Add("Could not parse AppVersion in Installer/AirToss.iss")
    } elseif ($propsVersion -and $issMatch.Groups[1].Value -ne $propsVersion) {
        $errors.Add("Installer/AirToss.iss AppVersion ($($issMatch.Groups[1].Value)) != Directory.Build.props ($propsVersion)")
    }
}

# BrowserExtension manifest version is independent but must be semver x.y.z.
$manifestPath = Join-Path $RepoRoot 'BrowserExtension\manifest.json'
$extVersion = $null
try {
    $manifest = Get-Content -Raw -Encoding UTF8 -LiteralPath $manifestPath | ConvertFrom-Json
    $extVersion = [string]$manifest.version
    if ($extVersion -notmatch '^\d+\.\d+\.\d+$') {
        $errors.Add("BrowserExtension/manifest.json version '$extVersion' is not valid x.y.z semver")
    }
} catch {
    $errors.Add("Failed to read BrowserExtension/manifest.json: $($_.Exception.Message)")
}

# Android versionName is independent; report only (and sanity-check format if present).
$gradlePath = @('Android\app\build.gradle.kts', 'Android\app\build.gradle') |
    ForEach-Object { Join-Path $RepoRoot $_ } |
    Where-Object { Test-Path -LiteralPath $_ } |
    Select-Object -First 1
$androidVersion = $null
if ($gradlePath) {
    $gradleText = Get-Content -Raw -Encoding UTF8 $gradlePath
    $gm = [regex]::Match($gradleText, 'versionName\s*=\s*"([^"]+)"|versionName\s+"([^"]+)"')
    if ($gm.Success) {
        $androidVersion = if ($gm.Groups[1].Success) { $gm.Groups[1].Value } else { $gm.Groups[2].Value }
    }
}
if (-not $androidVersion) {
    $errors.Add("Could not read versionName from Android/app/build.gradle.kts")
}

$tagVersion = $null
if (-not [string]::IsNullOrWhiteSpace($Tag)) {
    $tagVersion = $Tag.Trim() -replace '^v', ''
    if ($tagVersion -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
        $errors.Add("Tag '$Tag' is not a valid release tag (expected vX.Y.Z or vX.Y.Z-<prerelease>)")
    } else {
        $coreVersion = ($tagVersion -split '-', 2)[0]
        foreach ($pair in @(@('Directory.Build.props', $propsVersion), @('Engine/Cargo.toml', $cargoVersion))) {
            $sourceName = $pair[0]
            $ver = $pair[1]
            if (-not $ver) { continue }
            if ($tagVersion -ne $ver -and $coreVersion -ne $ver) {
                $errors.Add("Tag $Tag (version '$tagVersion') does not match $sourceName version '$ver' (expected $ver or $ver-<prerelease>)")
            }
        }
    }
}

if ($errors.Count -gt 0) {
    $msg = "Version consistency check FAILED:`n - " + ($errors -join "`n - ")
    [Console]::Error.WriteLine($msg)
    exit 1
}

Write-Output "Version consistency OK: props=$propsVersion, cargo=$cargoVersion, extension=$extVersion (independent), android=$androidVersion (independent)$(if ($tagVersion) { ", tag=$tagVersion" } else { '' })"
exit 0
