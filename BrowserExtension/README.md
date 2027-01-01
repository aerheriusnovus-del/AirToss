# AirToss 音画同步伴侣（Chrome / Edge 扩展 v1.5.0）

这个轻量 MV3 扩展会在 AirToss（原 WinPod）连接 HomePod 时，读取本机 `http://127.0.0.1:47891/status` 提供的连接状态与延迟时间轴（优先采用 `latency` 中的 `estimateQuality` / `effectiveDelayMs` 估算有效延迟，兼容旧版顶层 `effective_delay_ms`），将普通网页 HTML5 `<video>`（如 YouTube、Twitch、Bilibili）画面缓冲滞后 `0–2000 ms` 以配合无线音频。`estimateQuality` 为 `stale` / `unknown` 时依次回退到最近 Stable 有效延迟（`lastStableEffectiveMs`）与上次有效估算，避免画面猛跳回 0；画面延迟本身也按最高约 200 ms/s 的速率平滑逼近目标值。断开连接或停止输出后自动恢复 `0 ms` 无延迟。Host 处于过渡状态时后台以 500 ms 间隔轮询，稳定/待机后恢复 1500 ms。

## 3 步加载安装（Chrome / Edge 通用）

1. 在浏览器地址栏打开：
   - **Edge**：`edge://extensions`
   - **Chrome**：`chrome://extensions`
2. 打开右上角的 **「开发人员模式」**。
3. 点击 **「加载解压缩的扩展」**，选中本文件夹即可（在 AirToss「设置 → 音画同步校准与浏览器伴侣 → 扩展目录」可以直接一键打开）。

> 更新 AirToss（或从旧名称 WinPod 升级）及修改扩展文件后，请在扩展管理页重新加载新目录的扩展，并刷新已打开的视频标签页。

`manifest.json` 固定了扩展公钥 `key`，扩展 ID 固定为 `dfhohheepehnemlemlpkilmjmihdndem`。本机桥接（`http://127.0.0.1:47891`）仅允许该 `chrome-extension://` 来源跨域访问（不接受 `extension://` 或 `moz-extension://`）。调试解压缩副本时如需临时放行其它扩展来源，可设置环境变量 `AIRTOSS_EXTRA_EXTENSION_ORIGIN` 为精确的 origin 字符串（大小写不敏感），测试/调试完成后应清除。

## 使用说明与主要能力

- **角标显示**：建议固定到工具栏；连接 HomePod 播放视频时，角标显示当前画面延迟毫秒数。
- **延迟范围**：`0–2000 ms`（与桌面端目标延迟及校准器上限一致）；网页内可用 `Alt + [`（`-10 ms`）和 `Alt + ]`（`+10 ms`）微调。
- **WebGL Hook 按需启停（Bilibili）**：针对 Bilibili `<bwp-video>` Shadow DOM / WebGL 播放器，`bilibili-webgl-hook.js` 默认保持未 hook 状态，不读取 localStorage 预激活，并会清理旧版本遗留的 `__airtoss_sync_webgl_active` 键（不再写入该键）。仅在扩展开启、站点未禁用、目标延迟大于 0 且存在有效同步状态时，由 `airtoss-webgl-hook-state` 事件携带严格布尔 `active: true` 启用；事件附带单调递增 `generation`（旧于已处理代次或非有限数值的事件被忽略）；延迟归零、暂停/离线、扩展端口断开或 content script 关闭时立即停用并还原 `HTMLCanvasElement.prototype.getContext`（若已被第三方再次包装则不覆盖第三方包装函数）。站点禁用表 `disabledHosts` 仅使用自有属性判断并做主机名校验净化。
- **帧缓存字节预算**：视频帧缓存受 `256 MiB` 页面总字节预算约束（多播放器按活跃数量均分，下限 `32 MiB`）。在较高延迟或高刷新率下会自动降低捕获分辨率并按字节上限淘汰旧帧，以控制浏览器内存占用。
- **已知限制**：Netflix、Disney+ 等启用硬件 DRM 版权保护的视频流不允许扩展读取画面帧，扩展会自动跳过并保留原样播放。
