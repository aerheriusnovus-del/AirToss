# WinPod

Windows 系统音频经 AirPlay 2 播放到 HomePod。主窗口使用 WinUI 3，托盘、音量监听和音频会话独立于窗口运行。

## 使用

- Windows x64 上启动 `dist/WinPod.exe`。发行目录需整体保留。本机构建使用 Windows App Runtime 1.8 x64，.NET 运行时已随包附带。
- 在「设备」中选择 HomePod，然后点击连接。DNS-SD 自动发现设备，也可手动填写局域网 IPv4 地址、端口或发起配对。
- `Ctrl + Alt + H` 切换连接，设置中可更换或关闭快捷键。托盘左键打开主窗口，右键可连接、调音量、静音、选延迟和退出。
- 播放页可用滑块或数字输入调节 0–2000 ms 的目标延迟，也可点选 120、180、240 或 300 ms。首次使用 240 ms。切换播放参数时可能短暂重建会话。
- 连接时自动切到 VB-CABLE，断开或连接最终失败时恢复所选电脑输出。系统通讯设备保持原设置。音量键和任务栏音量可调节 HomePod。
- 播放页根据设备广播的型号显示 HomePod 实物图。点铅笔可更改这台设备在 WinPod 的展示名称和机身颜色。「个性化」支持浅色、深色、跟随系统和自定义主题色。
- 「声音路由」按程序保存输出、音量及均衡器。先让程序发声，刷新后选中它，再应用设置。部分应用在重开音频流后响应 Windows 输出策略。逐程序均衡使用独立的 VB-Audio Hi-Fi Cable 作为处理输入，Windows 需支持进程回环采集（内部版本 20348 或以上）。有实际增益变化的程序在发声时才运行滤波。简易曲线与详细十段共用增益，前置及各频段均为 ±12 dB。
- 首次打开主窗口时显示居中的 WinPod 图标，随后进入主界面。托盘再次呼出直接进入主界面。
- 默认用 Ctrl + Alt + H 切换连接，Ctrl + Alt + W 呼出主窗口。在「设置」点击当前组合后按键即可录入，Esc 取消。全局组合键发生冲突时保留原映射。
- 「运行记录」显示中文时间线、采集至发送耗时和网络反馈趋势。点击「标记卡顿」可把听到的异常和采样对齐。导出使用本地文件选择器，只包含摘要与数值。最近 160 条事件、300 个采样保存在内存中，退出后清空。
- 关闭主窗口可继续播放。在托盘选「退出 WinPod」会停止会话并恢复受管理的音频状态。配置、会话恢复记录和独立配对资料保存在当前用户的 `%LOCALAPPDATA%\WinPod`。

## 编译和验证

使用 .NET 10 x64 SDK、Windows SDK 和 NuGet。在项目根目录运行：

```powershell
./build.ps1
dotnet test Tests/WinPod.Tests.csproj -c Release
./Tests/smoke.ps1 -WithWindow
```

构建脚本可通过 `-DotNet` 指定 SDK。冒烟检查使用独立的临时配置和管道，覆盖延迟预设、自定义值、手动设备、快捷键设置、中文事件、窗口控件、页面切换、拖动期间暂停刷新及关闭后的后台存活。测试期间若正式版已占用快捷键，隔离实例会显示快捷键冲突。

## 实现与来源

- `Host` 管理托盘、局域网发现、路由变化、Core Audio 和用户命令。断开时音频工作线程阻塞等待。播放中遇到 Windows 默认端点改变时重新绑定采集和音量监听。
- `UI` 是按需启动的 WinUI 3 进程。设备实物图、图表和窗口材质都在此进程。系统原生标题栏负责移动窗口，移动和最小化时暂停状态刷新。
- `Core` 与 `Engine` 源自 [AirFlash](https://github.com/Ding-Kyoma/AirFlash) v0.2.11 的 WindowsMaster 定制版本。保留 v11 的音量响应及后续端点绑定修复。WinPod 独立编译 winpod-engine.exe，使用自己的进程、配置、配对目录和 SDK 缓存。Rust 源码及锁文件在 `Engine`，许可和第三方声明在 `Licenses`。

- 在 x64 Visual Studio 开发环境中运行 `Native/build.cmd` 可重建混音组件。在 `Engine` 中执行 `cargo build --release --locked`，将 `target/release/winpod-engine.exe` 复制到 Engine 后再发布。逐程序回环采用 [微软 ApplicationLoopback 示例](https://learn.microsoft.com/en-us/samples/microsoft/windows-classic-samples/applicationloopbackaudio-sample/) 中的 Windows 进程采集接口，输出策略接口参照 [EarTrumpet](https://github.com/File-New-Project/EarTrumpet)。
