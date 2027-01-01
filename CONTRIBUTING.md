# Contributing to AirToss

Thanks for contributing. Keep pull requests small, focused on one concern, and covered by tests.

## Prerequisites

- **Visual Studio 2022 Build Tools / IDE**: "Desktop development with C++" workload (MSVC v143 toolset + Windows 10/11 SDK) — needed for `Native/build.cmd`.
- **.NET 10 SDK**: `10.0.101` (see `global.json`, `rollForward: "latestFeature"`). If system `dotnet` is 8.x, use the repo-local `.tools/dotnet10/dotnet.exe` or prepend its directory to `PATH`.
- **Rust (MSVC)**: `stable` (`stable-x86_64-pc-windows-msvc`; see `Engine/rust-toolchain.toml`, currently `stable` / 1.100.0 locally). Minimum Supported Rust Version (**MSRV**) is **1.85** (`rust-version = "1.85"` in `Engine/Cargo.toml`), checked in CI.
- **Inno Setup 6**: `choco install innosetup --version=6.5.4` or `winget install JRSoftware.InnoSetup` — needed to build the installer.
- **Node.js** (LTS) for `.mjs` tests, and **Python 3** for scripts such as `scripts/Generate-RustNotices.py`.

## Building

Always build to a **temporary staging directory** rather than overwriting `dist/` directly:

```powershell
.\build.ps1 -Output "$env:TEMP\airtoss-staging" -Portable
# Full installer + portable ZIP into dist-installer/:
.\Build-Installer.ps1 -BuildPortableZip
```

## Tests

Run from the repository root unless noted otherwise:

```powershell
# .NET unit tests
dotnet test Tests/AirToss.Tests.csproj -c Release -p:Platform=x64

# Rust unit, integration and short soak tests (run inside Engine/)
Push-Location Engine; cargo test --locked; Pop-Location
$env:AIRTOSS_SOAK_SECONDS='3'; cargo test --locked --manifest-path Engine/Cargo.toml --test soak -- --ignored --nocapture

# JS / frontend and build-safety tests
node Tests/BrowserExtensionTests.mjs
node Tests/WebHubFrontendTests.mjs
powershell -NoProfile -ExecutionPolicy Bypass -File Tests/BuildScriptTests.ps1

# Version consistency (no repo mutation)
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Assert-VersionConsistency.ps1
```

When installer artifacts are built (`Build-Installer.ps1 -BuildPortableZip -KeepStaging`), also run:

```powershell
.\Tests\InstallerTests.ps1 -StagingDir Installer\staging -RequirePortableZip -RunSandboxInstall
```

## Pull request discipline

- One logical change per PR; avoid mixing large formatting changes with behavior fixes.
- Include regression tests for bug fixes and keep `dotnet test` and `cargo test` green.
- Keep `main` CI green. Use a fork or topic branch and open a PR into `main` (`aerheriusnovus-del/AirToss`).
- GitHub Actions `uses:` references must be pinned to a verified 40-character commit SHA with a version comment (Dependabot `github-actions` ecosystem helps update them).

## Localization rules

- User-facing Chinese strings: wrap with `L.Z("中文", args)` in C# (`Core/L.cs`).
- English-source strings: use `L.Get("English text")` or `L.Format("English text {0}", arg)` (`Core/L.cs`).
- Keep `Core/Strings.zh.json` and `Core/Strings.en.json` synchronized with the corresponding keys/translations.
- Do **not** put comments inside `Strings.*.json` (they are parsed as strict JSON resources). Run the .NET tests after editing strings.

## Commit email and Verified signatures

- The local repo's git author email is a local placeholder (`athean886@local`), which GitHub cannot link to an account. Before committing for GitHub, configure your **GitHub noreply email** (shown at <https://github.com/settings/emails>):

  ```bash
  git config user.email "<id>+<username>@users.noreply.github.com"
  ```

  Never push credentials, tokens, or private keys in commits.

- For a **Verified** badge on GitHub, sign commits with GPG or SSH (`git config commit.gpgsign true`, plus `gpg.format` and `user.signingkey`), and upload the public GPG/SSH signing key under your GitHub account's SSH and GPG keys settings.

## Versions, tags, and releases

- Desktop app version (`<Version>` in `Directory.Build.props`) is shared by .NET assemblies and `Engine/Cargo.toml` `[package].version`, and `Installer/AirToss.iss` `AppVersion`. Keep them equal and verify with `scripts/Assert-VersionConsistency.ps1`.
- **Independently versioned**: `BrowserExtension/manifest.json` (`version`, e.g. `1.5.0`, must be `x.y.z`) and `Android/app/build.gradle.kts` (`versionName`, e.g. `2.1.0`). They do not have to equal the desktop version.
- **Tag policy**: release tags are `vX.Y.Z` (for example `v2.0.0`) or prerelease tags `vX.Y.Z-<prerelease>` (for example `v2.0.0-rc.1`).
  - Without `-Tag`, `scripts/Assert-VersionConsistency.ps1` checks `props == Cargo` and validates semver for extension and `AppVersion`.
  - With `-Tag vX.Y.Z[-suffix]`, the script strips the leading `v` and accepts an exact match to `<Version>`/Cargo version, or for a prerelease suffix (`-...`) accepts matching numeric core `X.Y.Z` (props/Cargo remain numeric `X.Y.Z`).
  - Pushing a matching tag or running the `Release` workflow via `workflow_dispatch` with a tag runs `release.yml`, which runs `-Tag` consistency before building, builds installer + portable ZIP, writes `SHA256SUMS.txt` and a CycloneDX SBOM, runs `actions/attest-build-provenance` for SLSA provenance, and uploads assets via `gh`. Verify with `gh attestation verify <file> -R aerheriusnovus-del/AirToss`.

### Maintainer branch protection checklist (GitHub repository settings)

Before pushing to `main` is restricted, configure **Settings -> Rules -> Rulesets / Branches** for `main`:

- Require a pull request before merging (at least 1 approving review for external contributors; dismiss stale approvals on new pushes).
- Require status checks to pass and require branches to be up to date. Required check names (as produced by `.github/workflows/windows.yml`):
  - `build-and-test`
  - `Rust MSRV 1.85 check`
  - `Rust pure library tests (Linux)`
- Block force pushes and branch deletion on `main`; optionally restrict direct pushes to maintainers only.
- Add a tag protection ruleset for `v*` tags so only maintainers can create or delete release tags, and keep **Actions** workflow permissions at default read-only with `Allow GitHub Actions to create and approve pull requests` as desired (release workflow requests `contents: write` explicitly).
