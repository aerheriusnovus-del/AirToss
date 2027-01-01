param(
    [switch]$SkipRust,
    [switch]$SkipTests,
    [string]$OutputDir = (Join-Path $PSScriptRoot 'dist-android')
)

$ErrorActionPreference = 'Stop'

$toolsBase = Join-Path $env:LOCALAPPDATA 'WinPod.BuildTools'
$androidBase = Join-Path $toolsBase 'android'
$jdkDir = if ($env:JAVA_HOME -and (Test-Path -LiteralPath (Join-Path $env:JAVA_HOME 'bin\javac.exe'))) { $env:JAVA_HOME } else { Join-Path $androidBase 'jdk-17' }
$sdkDir = if ($env:ANDROID_HOME -and (Test-Path -LiteralPath $env:ANDROID_HOME)) { $env:ANDROID_HOME } else { Join-Path $androidBase 'sdk' }
$ndkDir = Get-ChildItem -LiteralPath (Join-Path $sdkDir 'ndk') -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending | Select-Object -First 1 -ExpandProperty FullName
$gradleExe = Join-Path $androidBase 'gradle\bin\gradle.bat'

if (-not (Test-Path -LiteralPath (Join-Path $jdkDir 'bin\javac.exe'))) { throw "JDK 17 not found at $jdkDir" }
if (-not (Test-Path -LiteralPath $sdkDir)) { throw "Android SDK not found at $sdkDir" }
if (-not $ndkDir) { throw "Android NDK not found under $sdkDir\ndk" }

$env:JAVA_HOME = $jdkDir
$env:ANDROID_HOME = $sdkDir
$env:ANDROID_SDK_ROOT = $sdkDir
$env:PATH = "$jdkDir\bin;$sdkDir\platform-tools;$env:PATH"

$cargoHome = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $toolsBase 'cargo' }
$rustupHome = if ($env:RUSTUP_HOME) { $env:RUSTUP_HOME } else { Join-Path $toolsBase 'rustup' }
$env:CARGO_HOME = $cargoHome
$env:RUSTUP_HOME = $rustupHome
$cargo = Join-Path $cargoHome 'bin\cargo.exe'
if (-not (Test-Path -LiteralPath $cargo)) { $cargo = 'cargo' }

$jniLibDst = Join-Path $PSScriptRoot 'Android\app\src\main\jniLibs\arm64-v8a'
New-Item -ItemType Directory -Path $jniLibDst -Force | Out-Null

if (-not $SkipRust) {
    Write-Output '=== 1. Cross-compiling Rust airtoss-android-jni (aarch64-linux-android) ==='
    $llvmBin = Join-Path $ndkDir 'toolchains\llvm\prebuilt\windows-x86_64\bin'
    $env:CC_aarch64_linux_android = Join-Path $llvmBin 'aarch64-linux-android29-clang.cmd'
    $env:CXX_aarch64_linux_android = Join-Path $llvmBin 'aarch64-linux-android29-clang++.cmd'
    $env:AR_aarch64_linux_android = Join-Path $llvmBin 'llvm-ar.exe'
    $env:CARGO_TARGET_AARCH64_LINUX_ANDROID_LINKER = Join-Path $llvmBin 'aarch64-linux-android29-clang.cmd'

    & $cargo rustc --locked --release --target aarch64-linux-android --manifest-path (Join-Path $PSScriptRoot 'Engine\android-jni\Cargo.toml') -- -C link-arg=-Wl,-z,max-page-size=16384
    if ($LASTEXITCODE -ne 0) { throw "Rust Android build failed ($LASTEXITCODE)" }

    $soSrc = Join-Path $PSScriptRoot "Engine\android-jni\target\aarch64-linux-android\release\libairtoss_engine.so"
    if (-not (Test-Path -LiteralPath $soSrc)) { throw "Expected native library not found: $soSrc" }
    Copy-Item -LiteralPath $soSrc -Destination (Join-Path $jniLibDst 'libairtoss_engine.so') -Force
    Write-Output ("Copied libairtoss_engine.so ({0:N1} MB)" -f ((Get-Item -LiteralPath $soSrc).Length / 1MB))
}

$localProps = Join-Path $PSScriptRoot 'Android\local.properties'
$escapedSdk = $sdkDir.Replace('\', '\\').Replace(':', '\:')
[System.IO.File]::WriteAllText($localProps, "sdk.dir=$escapedSdk`r`n", [System.Text.Encoding]::ASCII)

$gradleCmd = if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'Android\gradlew.bat')) {
    Join-Path $PSScriptRoot 'Android\gradlew.bat'
} elseif (Test-Path -LiteralPath $gradleExe) {
    $gradleExe
} else {
    throw "Gradle not found at $gradleExe or Android\gradlew.bat"
}

Push-Location (Join-Path $PSScriptRoot 'Android')
try {
    $tasks = @('assembleRelease')
    if (!$SkipTests) { $tasks += 'testDebugUnitTest' }
    & $gradleCmd @tasks --no-daemon
    if ($LASTEXITCODE -ne 0) { throw "Android build or tests failed ($LASTEXITCODE)" }
} finally {
    Pop-Location
}

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
$apkSrc = Join-Path $PSScriptRoot 'Android/app/build/outputs/apk/release/app-release.apk'
$metadataPath = Join-Path (Split-Path -Parent $apkSrc) 'output-metadata.json'
$version = (Get-Content -LiteralPath $metadataPath -Raw | ConvertFrom-Json).elements[0].versionName
$versionCode = (Get-Content -LiteralPath $metadataPath -Raw | ConvertFrom-Json).elements[0].versionCode
if ([int]$versionCode -le 201) { throw "versionCode must exceed installed 201 for clean upgrade (got $versionCode)" }
$name = "AirToss-Android-$version-arm64.apk"
$apkDst = Join-Path $OutputDir $name
Copy-Item -LiteralPath $apkSrc -Destination $apkDst -Force
$zip = [IO.Compression.ZipFile]::OpenRead($apkDst)
try {
    if ($zip.Entries.FullName -notcontains 'lib/arm64-v8a/libairtoss_engine.so') {
        throw "Missing arm64 engine: $name"
    }
} finally { $zip.Dispose() }

$apksigner = Join-Path $sdkDir 'build-tools\35.0.0\apksigner.bat'
if (-not (Test-Path -LiteralPath $apksigner)) {
    $apksigner = Get-ChildItem (Join-Path $sdkDir 'build-tools') -Filter apksigner.bat -Recurse | Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
}
& $apksigner verify --print-certs $apkDst | Out-Host
if ($LASTEXITCODE -ne 0) { throw "APK signature verification failed" }

$hash = (Get-FileHash -LiteralPath $apkDst -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath "$apkDst.sha256" -Value "$hash  $name" -Encoding ascii
Write-Output "APK created: $apkDst"
Write-Output "SHA256: $hash"
