# 上游同步说明（Upstream Tracking）

AirToss 不是 GitHub Fork，也不与上游共享 Git 提交祖先。本文件与根目录 `upstream.lock.json` 记录上游基线、回填策略与刻意不回填的功能。

## 上游来源与基线

- 上游仓库：<https://github.com/Ding-Kyoma/AirFlash>
- 基线标签：`v0.2.11`（`reserved/0.2.11` 也指向同一提交）
- 基线提交：`c046a7d43f5be4306ded1e38cd906c9b6438c4a5`（已通过 `git ls-remote` 与本地克隆仓库双重核实；提交摘要：`merge: sync HomePod device volume`，时间 `2026-09-21T01:45:09-04:00`）
- 衍生来源：`AirFlash` `v0.2.11` 的 WindowsMaster 定制分支（见 `README.md` 说明）。上游 `v0.2.11` 对应 Rust 引擎与音频核心的早期基线。
- 本仓库根提交（独立起点）：`29a1c58907b88dfdbddb7ae478b4292b5aa6e77c`（`chore: initialize WinPod baseline with backup script`）。本仓库首个提交即独立历史起点，没有与上游 merge 的共同祖先；历史讨论中提到的短哈希 `322f49f` 在当前仓库中不是有效对象，已核实以 `git rev-list --max-parents=0 HEAD` 输出 `29a1c58907b88dfdbddb7ae478b4292b5aa6e77c` 为准。
- 最近一次检查上游 `main` 头部（快照 `2027-01-01`）：`1070337ea14fdeda52329ab6cadcb1af1825790a`（会随上游推进而变化，不作为锁定基线）。

## 同步与回填策略

由于历史不相关（`unrelated histories`），**禁止直接 merge / rebase 上游分支到本仓库**，统一采用人工审查后的手动回填（或独立补丁移植）：

1. 只读审查上游差异（不改动当前工作区、不切分支、不添加 remote）：

   ```powershell
   .\scripts\Review-Upstream.ps1 -Baseline v0.2.11
   .\scripts\Review-Upstream.ps1 -Baseline v0.2.11 -Commits 059a6b6a1f,e1b2354d80,7c686f2862
   ```

   该脚本在系统临时目录创建临时 bare 仓库，执行 `git fetch --no-tags` 拉取上游指定标签与提交，打印提交列表、`--stat` 摘要和可选 diff，结束后自动清理临时目录。也可在独立临时目录用 `git clone --mirror https://github.com/Ding-Kyoma/AirFlash.git upstream-mirror.git` 做完整离线只读 diff（`git -C upstream-mirror.git log v0.2.11..main --oneline`）。

2. 逐提交判断本仓库 Rust 引擎 / C# 宿主是否已包含等价逻辑，避免盲目照搬不同架构的实现。
3. 每次手动回填在提交信息末尾加入 trailer：

   `Upstream-Ref: https://github.com/Ding-Kyoma/AirFlash/commit/<上游40位完整SHA>`

   同时在 `upstream.lock.json` 的 `backportPolicy.backportedCommits` 中追加 `upstreamCommit`、`subject`、`localCommit`，方便后续审计已回填项。

## 重点待审查回填项（v0.2.11 之后上游修复）

以下提交均来自 `Ding-Kyoma/AirFlash` 真实提交记录（SHA 已通过 GitHub API 验证存在）：

1. `059a6b6a1fb563b55f31a3072966bbafe0637059` — `fix(discovery): discover non-ASCII AirPlay receivers from DNS-SD browse records (#58)`（非 ASCII 字符 mDNS / DNS-SD 发现修复；先对照本仓库 Rust `discovery` 实现确认是否已覆盖或受影响）。
2. `e1b2354d8098b2ee5f63dc73e66fa2d4f2aa547a` — `fix(session): wait for receiver release before automatic restart`（自动重启前等待接收端会话释放；对照本仓库 `session` 生命周期与退避重连逻辑审查）。
3. `7c686f286253fd5e6b8229e8571d063b81d1581d` — `fix(session): allow a slow GET /info retry for single receivers`（单接收端慢 `GET /info` 请求允许重试；对照 `StreamOptions` / 会话握手超时逻辑审查）。

## 刻意不回填的上游变更

- **上游多房间 UI 与多组管理（multi-room grouping）**：上游有 `codex/native-stereo-multi-room` 等分支与多房间 UI 改动。本仓库引擎 `Engine/src/session.rs` 的 `StreamOptions::validate` 明确限制 `peers.len() <= 2`（`"stream supports one device or one stereo pair"`），即**最多 1 个音箱或 1 组立体声对（2 台音箱），不支持 3 个及以上多房间分组**。因此上游依赖多房间分组假设的 UI 与会话改动刻意不回填。
- 与 WindowsMaster 桌面宿主强耦合、而本仓库已在 `Core` / `Host` / `UI` 重构替代的上层 UI 结构改动，按需仅提取底层协议与修复思路。
