## Summary / 变更摘要

<!-- What does this PR change and why? Keep each PR small and focused on one concern. -->

## Type of change / 变更类型

- [ ] Bug fix
- [ ] Feature
- [ ] Refactor / maintenance
- [ ] Documentation / CI / release

## Verification / 验证

<!-- List the tests or checks you ran locally and their results. -->

- [ ] `dotnet test Tests/AirToss.Tests.csproj -c Release -p:Platform=x64`
- [ ] `cargo test --locked --manifest-path Engine/Cargo.toml` (if engine changed)
- [ ] `node Tests/BrowserExtensionTests.mjs` / `node Tests/WebHubFrontendTests.mjs` (if UI/extension changed)
- [ ] `powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Assert-VersionConsistency.ps1`

## Checklist / 提交前检查

- [ ] Version fields (`Directory.Build.props`, `Engine/Cargo.toml`, `Installer/AirToss.iss`) remain consistent if bumped; `scripts/Assert-VersionConsistency.ps1` passes.
- [ ] Rust dependencies changed -> ran `python scripts/Generate-RustNotices.py` to refresh `Licenses/ThirdPartyNotices-Rust.txt`.
- [ ] User-facing strings use `L.Z(...)` (Chinese key) or `L.Get(...)` (English key) and corresponding `Core/Strings.zh.json` / `Core/Strings.en.json` entries are updated without JSON comments.
- [ ] All `StudioMixer` reads/mutations go through the serialized `Audio(...)`/`Mix(...)` helpers (`mixerGate`).
- [ ] `Engine/src/credentials.rs` DPAPI entropy `"AirFlash HAP credentials v1"` and description `AirFlash` are unchanged.
- [ ] No credentials, pairing PINs, tokens, or personal absolute paths are included in code, logs, or test fixtures.
