# AirToss 发布约定

桌面的「AirToss」是固定入口，目标为 `A:\airtossdevelop\dist\AirToss.exe`。每次交付通过验证的本地新版时，将完整构建发布到该固定目录并校验桌面快捷方式。临时构建在暂存目录验证。通过暂存目录验证后手动部署时，在部署完成后运行 `Sync-DesktopShortcut.ps1` 校验入口。普通 `build.ps1` 正式发布会自动执行这一步。

## 开发目录

AirToss 的默认源码与开发构建目录为 `A:\airtossdevelop`。从旧目录进入时，切换到该目录再进行源码修改、构建与测试。开发构建使用该目录下的独立暂存目录，通过 `build.ps1 -Output` 指定。桌面快捷方式与已启用的开机启动统一使用 `A:\airtossdevelop\dist\AirToss.exe`，每次交付通过验证的本地新版后更新该发布目录。

## 项目不变量与工程规则

- **混音器并发**：所有 `StudioMixer` 状态读取与修改都必须经过串行化包装 `Audio(...)` / `Mix(...)`（内部由 `mixerGate` 信号量保护，位于 `Host/TrayHost.cs`）。唯一例外是 `NeedsTracking`，它通过 `Volatile` 读取缓存值，不要绕开 `mixerGate` 访问其他状态字段。
- **DPAPI 凭据参数不可变**：`Engine/src/credentials.rs` 中 entropy 为 `b"AirFlash HAP credentials v1"`、描述为 `w!("AirFlash")`。这两个值用于已有用户的加解密配对，擅自修改会导致历史保存凭据无法解密，禁止改动。
- **第三方许可证声明**：修改 Rust 依赖（`Engine/Cargo.toml` / `Cargo.lock`）后，必须运行 `python scripts/Generate-RustNotices.py` 更新 `Licenses/ThirdPartyNotices-Rust.txt`，CI 会通过 `--check` 校验。
- **本地化**：面向用户的新增文案使用 `L.Z("中文键", ...)`（中文）或 `L.Get("English key")` / `L.Format("English key {0}", ...)`，并同步更新 `Core/Strings.zh.json` 与 `Core/Strings.en.json`（禁止写 JSON 注释），修改后运行 `dotnet test` 相关测试。
- **版本一致性**：`Directory.Build.props` `<Version>`、`Engine/Cargo.toml` `[package].version` 与 `Installer/AirToss.iss` 版本需保持一致；发布 tag（`vX.Y.Z` 或 `vX.Y.Z-预发布后缀`）发布前必须通过 `scripts/Assert-VersionConsistency.ps1`（tag 时加 `-Tag`）。浏览器扩展 `manifest.json` 与 Android `versionName` 独立版本管理，不要求与桌面端相等。
- **本机进程与部署**：不要从代理 shell 长期启动 AirToss GUI 进程，也不要遗留测试实例运行。本地发布前先用 `build.ps1 -Output` 指定独立暂存目录构建并验证，再替换 `dist`，部署后运行 `Sync-DesktopShortcut.ps1` 校验桌面入口。
