using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using AirToss.Core;
using AirToss.Services;
using FormsTimer = System.Windows.Forms.Timer;

namespace AirToss;

internal sealed partial class TrayHost : ApplicationContext
{
    readonly HotkeyWindow window = new();
    readonly NotifyIcon tray = new();
    readonly Icon idle = new(Path.Combine(AppContext.BaseDirectory, "TrayIdle.ico"));
    readonly Icon playing = new(Path.Combine(AppContext.BaseDirectory, "TrayActive.ico"));
    readonly WindowsDiscovery discovery = new();
    readonly AudioService audio = new();
    readonly Journal journal = new();
    readonly SettingsStore store = new(Path.Combine(AppPaths.DataDirectory, "config.json"));
    readonly SessionController session;
    readonly WarmEngineFactory engineFactory;
    readonly WindowsVolumeSync sync;
    readonly CommandServer server;
    readonly BrowserBridge bridge;
    readonly LanPeerManager lanPeers;
    LanControlServer? lanServer;
    readonly RouteWatch routes;

    sealed record BridgeStatus(
        string app,
        bool active,
        string status,
        string device,
        int latency_ms,
        int? calibrated_offset_ms,
        int? effective_delay_ms,
        int target_latency_ms = 0,
        long state_revision = 0,
        string? session_id = null,
        string? transition_id = null,
        string estimate_quality = "unknown",
        int? last_stable_effective_ms = null,
        object? latency = null);

    volatile BridgeStatus bridgeStatus = new("AirToss", false, "未连接", "", 240, null, null);
    readonly StudioMixer mixer = new();
    readonly FormsTimer tracking = new() { Interval = 1500 };
    bool trackingBusy;
    string? lastTrackingError;
    readonly FormsTimer settle = new() { Interval = 300 };
    readonly FormsTimer endpointCheck = new() { Interval = 1000 };
    readonly FormsTimer connectAnim = new() { Interval = 220 };
    readonly FormsTimer gameWatch = new() { Interval = 2500 };
    readonly GameLatencyHysteresis _gameHysteresis = new(enterDwellMs: 5000, exitDwellMs: 5000, cooldownMs: 15000);
    readonly SemaphoreSlim changes = new(1);
    readonly TrayMenu menu;
    readonly ContextMenuStrip trayTrigger = new();
    AppSettings settings;
    IReadOnlyList<Receiver> found = [];
    string? wanted, source, pinName, lastOwnReceiverId, busyDeviceId, busyDeviceName;
    string? preGameReceiverId, preGameRecMode, preGameLatencyPolicy;
    int? preGameRecMs, preGameTargetLatency, preGameAdaptiveOffsetMs;
    bool preGameHadRecEntry, connectAnimPhase, checkingGame, startupAutoConnectPending, idleDisconnecting;
    DateTime lastOwnDisconnectUtc, lastHotkeyUtc;
    TaskCompletionSource<string?>? pendingPin;
    Process? ui;
    string hotkey, windowHotkey;
    bool hotkeyReady, windowHotkeyReady, closing, checking;
    PlaybackState? trayState;
    long revision;

    public TrayHost(bool silent)
    {
        _ = window.Handle;
        settings = store.Load();
        L.SetLanguage(settings.UiLanguage);
        hotkey = settings.Extra?.GetValueOrDefault("shortcut").ValueKind == JsonValueKind.String
            ? settings.Extra["shortcut"].GetString() ?? "H"
            : "H";
        windowHotkey = settings.Extra?.GetValueOrDefault("windowShortcut").ValueKind == JsonValueKind.String
            ? settings.Extra["windowShortcut"].GetString() ?? ""
            : "3:87";
        hotkeyReady = window.SetHotkey(1, hotkey);
        windowHotkeyReady = window.SetHotkey(2, windowHotkey);
        window.Pressed += id =>
        {
            if (id == 1)
            {
                lastHotkeyUtc = DateTime.UtcNow;
                Run(new("toggle"));
            }
            else
            {
                OpenWindow();
            }
        };
        connectAnim.Tick += (_, _) =>
        {
            connectAnimPhase = !connectAnimPhase;
            tray.Icon = connectAnimPhase ? playing : idle;
        };
        gameWatch.Tick += (_, _) => _ = CheckGameModeAsync();

        var profile = Path.Combine(AppPaths.DataDirectory, "engine-profile");
        LegacyMigration.MigrateCredentials(profile);

        try { Audio(mixer.Recover).GetAwaiter().GetResult(); }
        catch (Exception e) { journal.Add("提醒", L.Z("上次的默认输出未能恢复"), e.Message); }
        try { audio.RecoverIfNeededAsync().GetAwaiter().GetResult(); }
        catch (Exception e) { journal.Add("提醒", L.Z("上次的音量恢复遇到问题"), e.Message); }

        tracking.Tick += async (_, _) =>
        {
            if (trackingBusy || closing || mixerGate.CurrentCount == 0) return;
            trackingBusy = true;
            try
            {
                await Audio(mixer.Track);
                lastTrackingError = null;
                tracking.Enabled = mixer.NeedsTracking;
            }
            catch (Exception e)
            {
                if (lastTrackingError != e.Message) journal.Add("提醒", L.Z("程序音频路由需要检查"), e.Message);
                lastTrackingError = e.Message;
            }
            finally
            {
                trackingBusy = false;
            }
        };
        tracking.Enabled = mixer.NeedsTracking;

        engineFactory = new WarmEngineFactory(
            Path.Combine(AppContext.BaseDirectory, "airtoss-engine.exe"),
            log: line => journal.AddDiagnosticLog("引擎", line),
            environment: new Dictionary<string, string>
            {
                { "APPDATA", Path.Combine(AppPaths.DataDirectory, "engine-profile") }
            });
        AppPaths.Diagnostic = detail =>
        {
            if (detail.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                detail.Contains("deferred", StringComparison.OrdinalIgnoreCase))
            {
                Post(() => journal.Add("提醒", L.Z("Windows 音量设备需要重新确认"), detail));
            }
        };
        session = new(engineFactory, audio,
            log: msg =>
            {
                journal.AddDiagnosticLog("会话", msg);
                if (msg.StartsWith("Latency transition", StringComparison.Ordinal) ||
                    msg.StartsWith("Latency command", StringComparison.Ordinal) ||
                    msg.StartsWith("Engine capabilities", StringComparison.Ordinal))
                    Post(() => journal.Add("诊断", msg.Length > 160 ? msg[..160] : msg));
            },
            timing: SessionTiming.Default with { Retry = TimeSpan.FromMilliseconds(350) });
        sync = new(audio, (id, value) => session.SetDeviceVolumeAsync(id, value, 100, true));
        menu = new(() => Snapshot(false), ReadStudio, Run, OpenWindow, () => OpenWindow(true), Quit);
        sync.TargetChanged += () => Post(() => { revision++; menu.RefreshIfVisible(); });
        session.Ended += state => Post(async () =>
        {
            await changes.WaitAsync();
            try
            {
                if (ReferenceEquals(state, session.Snapshot))
                {
                    RestoreGameLatencyInMemory();
                    gameWatch.Stop();
                    await Audio(mixer.Disconnect);
                }
            }
            catch (Exception e)
            {
                journal.Add("提醒", L.Z("无法恢复电脑输出"), e.Message);
            }
            finally
            {
                changes.Release();
            }
        });
        session.Changed += state => Post(() => Observe(state));
        discovery.Changed += list => Post(() => Catalog(list));
        discovery.Failed += message => Post(() => journal.Add("提醒", L.Z("暂时无法发现音箱"), message));
        audio.EndpointsChanged += () => Post(() => { if (session.Snapshot.IsActive) CheckEndpoint(); });
        settle.Tick += (_, _) => { settle.Stop(); CheckRoute(); };
        endpointCheck.Tick += (_, _) => CheckEndpoint();
        routes = new(() => Post(() => { settle.Stop(); settle.Start(); }));
        trayTrigger.Opening += (_, e) =>
        {
            e.Cancel = true;
            var anchor = Cursor.Position;
            Post(() => menu.ShowAt(anchor));
        };
        tray.Icon = idle;
        tray.Text = L.Z("AirToss 实验版 · 未连接");
        tray.ContextMenuStrip = trayTrigger;
        tray.Visible = true;
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) OpenWindow(); };

        server = new(Dispatch, () => Post(Quit));
        UpdateBridgeStatus();
        bridge = new(() => bridgeStatus, msg => Post(() => journal.Add("提醒", L.Z("浏览器同步接口未启动"), msg)));
        EnsureLanIdentity();
        lanPeers = new LanPeerManager(
            () => settings.LanDeviceId,
            () => settings.LanDeviceName,
            () => lanServer?.Port ?? 0);
        lanPeers.Changed += () => Post(() => revision++);
        if (settings.LanControlEnabled) StartLanControl();
        InitializeWebHub();
        journal.Add("就绪", L.Z("AirToss 已就绪"), L.Z("关闭主窗口后仍可通过托盘或快捷键连接。"));
        if (!hotkeyReady) journal.Add("提醒", L.Z("全局快捷键被占用"), L.Z("可在连接设置中更换组合键。"));
        if (mixer.LoadWarning is { } msg) journal.Add("提醒", L.Z("混音配置已恢复"), msg);
        if (store.LoadWarning is { } warning) journal.Add("提醒", L.Z("已加载默认设置"), warning);

        engineFactory.WarmUp();
        startupAutoConnectPending = settings.AutoConnectOnDiscover;
        if (settings.StartAtLogin) ApplyStartAtLogin(true);
        discovery.Start();
        if (startupAutoConnectPending) Post(TryStartupAutoConnect);
        if (!silent) OpenWindow();
    }

    // The host owns session state. Every input, including IPC, arrives on its message loop.
    void Post(Action action)
    {
        if (closing || window.IsDisposed) return;
        try { window.BeginInvoke((Action)(() => { if (!closing) action(); })); }
        catch (InvalidOperationException) when (closing || window.IsDisposed) { }
    }

    Task<Reply> Dispatch(Command command)
    {
        var completion = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (closing) return Task.FromResult(new Reply(L.Z("AirToss 正在退出")));
        Post(async () => completion.TrySetResult(await Execute(command)));
        return completion.Task;
    }

    async void Run(Command command)
    {
        var reply = await Execute(command);
        if (reply.Error != null)
        {
            tray.ShowBalloonTip(2500, "AirToss", reply.Error, ToolTipIcon.Info);
            if (command.Action == "toggle" && Devices().Count == 0) OpenWindow();
        }
    }

    List<Receiver> Devices()
    {
        var physical = found.Concat(settings.ManualReceivers.Select(m => new Receiver(m.Id, m.Name, m.Host, m.Port) { IsManual = true }))
            .DistinctBy(r => r.Id)
            .ToList();
        var result = new List<Receiver>(physical);
        foreach (var group in settings.StereoGroups)
        {
            var primary = physical.FirstOrDefault(r => !r.IsGroup && r.Id == group.PrimaryId);
            var secondary = physical.FirstOrDefault(r => !r.IsGroup && r.Id == group.SecondaryId);
            var members = new List<Receiver>(2);
            if (primary != null) members.Add(primary with { IsLeader = true });
            if (secondary != null) members.Add(secondary with { IsLeader = false });
            var lead = primary ?? secondary;
            result.Add(new Receiver(group.Id, group.Name, lead?.Address ?? "", lead?.Port ?? 7000)
            {
                StereoId = group.Id,
                GroupName = group.Name,
                Model = lead?.Model ?? "",
                Members = members.ToArray()
            });
        }
        return result.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    void TryStartupAutoConnect()
    {
        if (!startupAutoConnectPending || closing || session.Snapshot.IsActive || wanted != null) return;
        var all = Devices();
        var target = all.FirstOrDefault(r => r.Id == settings.LastReceiverId && r.Complete)
            ?? (settings.LastReceiverId == null && all.Count == 1 && all[0].Complete ? all[0] : null);
        if (target == null) return;
        startupAutoConnectPending = false;
        if (settings.AvoidBusySpeaker && target.IsBusy)
        {
            journal.Add("避让", L.Z("{0} 正在被其他设备使用", target.Name), L.Z("开机自动连回已避让。"));
            return;
        }
        journal.Add("自动", L.Z("正在自动连回 {0}", target.Name));
        Run(new("connect", target.Id));
    }

    void Catalog(IReadOnlyList<Receiver> list)
    {
        bool sameCatalog = found.Select(r => (r.Id, r.TransportKey, r.Name, r.Model, r.IsBusy))
            .SequenceEqual(list.Select(r => (r.Id, r.TransportKey, r.Name, r.Model, r.IsBusy)));
        if (sameCatalog && !startupAutoConnectPending) return;
        if (!sameCatalog)
        {
            found = list;
            revision++;
            if (list.FirstOrDefault(r => r.Id == settings.LastReceiverId) is { } last && RememberReceiver(last))
            {
                try { PersistSettings(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    journal.Add("提醒", L.Z("暂时无法保存音箱的展示信息"), e.Message);
                }
            }
            if (wanted != null &&
                settings.ForceReconnect &&
                list.FirstOrDefault(r => r.Id == wanted && r.Complete) is { } match &&
                session.Snapshot.Receiver is { } previous &&
                match.TransportKey != previous.TransportKey)
            {
                Run(new("recover", match.Id, Text: L.Z("设备公布了新的局域网地址")));
            }
        }
        TryStartupAutoConnect();
    }

    string? lastHubEventKey;

    async void Observe(SessionSnapshot state)
    {
        if (closing) return;
        journal.Observe(state);
        string hubKey = $"{state.ConnectionId}|{state.State}|{state.TargetLatency}|{state.LastTransitionReport?.RequestId}|{state.LastTransitionReport?.Status}";
        if (hubKey != lastHubEventKey)
        {
            lastHubEventKey = hubKey;
            hubEventRing.Publish(state.State is PlaybackState.Streaming or PlaybackState.Error ? "session" : "state",
                JsonSerializer.Serialize(new
                {
                    status = state.State.ToString(),
                    targetMs = state.TargetLatency,
                    effectiveDelayMs = state.LatencyTransition?.EstimatedEffectiveMs,
                    transitionId = state.LatencyTransition?.RequestId,
                    reportStatus = state.LastTransitionReport?.Status
                }),
                state.ControlRevision, state.ConnectionId, isTelemetry: false);
        }
        if (!ReferenceEquals(session.Snapshot, state)) return;
        try
        {
            string adaptivePolicy = preGameReceiverId == null ? settings.LatencyPolicy : "manual";
            if (state.Receiver is { } observedDevice && settings.LatencyPolicy != "manual" &&
                journal.EvaluateLatencyDecision(state, adaptivePolicy, settings.ManualLatency(observedDevice.Id), settings.AdaptiveOffsetMs) is { } decision)
            {
                if (await changes.WaitAsync(0))
                {
                    try
                    {
                        if (session.Snapshot.ConnectionId == state.ConnectionId && settings.LatencyPolicy == adaptivePolicy)
                        {
                            int previousOffset = settings.AdaptiveOffsetMs;
                            settings.AdaptiveOffsetMs = decision.NewOffsetMs;
                            int effectiveTarget = settings.Latency(observedDevice.Id);
                            if (session.CanSmoothLatency(effectiveTarget))
                            {
                                PersistSettings();
                                await session.UpdateSettingsAsync(settings, "adaptive");
                                journal.Add("延迟", L.Z("智能目标延迟调整为 {0} ms", effectiveTarget), decision.Reason);
                            }
                            else
                            {
                                settings.AdaptiveOffsetMs = previousOffset;
                            }
                        }
                    }
                    finally { changes.Release(); }
                }
            }
            if (trayState != state.State)
            {
                trayState = state.State;
                bool animating = state.State is PlaybackState.Connecting or PlaybackState.Pairing;
                if (animating)
                {
                    if (!connectAnim.Enabled)
                    {
                        connectAnimPhase = true;
                        tray.Icon = playing;
                        connectAnim.Start();
                    }
                }
                else
                {
                    connectAnim.Stop();
                    tray.Icon = state.IsActive ? playing : idle;
                }
                tray.Text = L.Z("AirToss 实验版 · {0}", Journal.Label(state.State));
                bool recentHotkey = (DateTime.UtcNow - lastHotkeyUtc).TotalSeconds < 15;
                if (state.State == PlaybackState.Streaming)
                {
                    busyDeviceId = busyDeviceName = null;
                    if (recentHotkey)
                    {
                        NotifyHotkey(L.Z("已连接到 {0}", state.Receiver?.Name ?? "HomePod"));
                        lastHotkeyUtc = default;
                    }
                }
                else if (state.State == PlaybackState.Error)
                {
                    if (state.Diagnostics?.LastFault?.Code == "speaker_busy" && state.Receiver is { } busyReceiver)
                    {
                        wanted = source = null;
                        busyDeviceId = busyReceiver.Id;
                        busyDeviceName = busyReceiver.Name;
                        journal.Add("避让", L.Z("{0} 正在被其他设备使用", busyReceiver.Name), L.Z("音箱回传正在播放，已自动避让。"));
                        if (recentHotkey) NotifyHotkey(L.Z("{0} 正被其他设备播放，已自动避让", busyReceiver.Name));
                        else tray.ShowBalloonTip(3000, "AirToss", L.Z("{0} 正被其他设备播放，已自动避让", busyReceiver.Name), ToolTipIcon.Info);
                    }
                    else
                    {
                        // Terminal Error is published only after auto-reconnect gives up (or non-retryable failure).
                        wanted = source = null;
                        if (recentHotkey)
                        {
                            NotifyHotkey(L.Z("连接失败：{0}", state.Message), ToolTipIcon.Warning);
                        }
                    }
                    lastHotkeyUtc = default;
                }
                menu.RefreshIfVisible();
            }

            gameWatch.Enabled = settings.AutoGameLatency && state.IsActive;
            endpointCheck.Enabled = state.IsActive;
            if (settings.IdleDisconnectEnabled &&
                !idleDisconnecting &&
                state.State is PlaybackState.Streaming or PlaybackState.Standby &&
                state.Metrics?.SilenceSeconds is { } silenceSec)
            {
                if (silenceSec >= settings.IdleDisconnectMinutes * 60.0 &&
                    (!settings.IdleDisconnectScheduleOnly ||
                     AppSettings.IsInTimeRange(TimeOnly.FromDateTime(DateTime.Now), settings.IdleDisconnectStart, settings.IdleDisconnectEnd)))
                {
                    idleDisconnecting = true;
                    int minutes = settings.IdleDisconnectMinutes;
                    string detail = settings.IdleDisconnectScheduleOnly
                        ? L.Z("生效时段 {0}–{1}", settings.IdleDisconnectStart, settings.IdleDisconnectEnd)
                        : L.Z("全天候生效");
                    Post(async () =>
                    {
                        try
                        {
                            if (closing || !session.Snapshot.IsActive) return;
                            await Execute(new("stop"));
                            journal.Add("定时", L.Z("静音满 {0} 分钟，已自动断开", minutes), detail);
                            NotifyHotkey(L.Z("静音满 {0} 分钟，已自动断开", minutes));
                        }
                        finally
                        {
                            idleDisconnecting = false;
                        }
                    });
                }
            }
            revision++;
            UpdateBridgeStatus();
            await sync.UpdateAsync(state, true, state.CaptureEndpointId, true);
        }
        catch (Exception e)
        {
            if (!closing) journal.Add("异常", L.Z("音量监听遇到问题"), e.Message);
        }
    }

    async void CheckEndpoint()
    {
        if (checking || closing || wanted == null || !session.Snapshot.IsActive) return;
        checking = true;
        try
        {
            var snapshot = session.Snapshot;
            if (mixer.DirectMode)
            {
                await Mix(mixer.RefreshDirectCapture);
            }
            var current = mixer.CaptureOutput;
            if (current != null &&
                snapshot.CaptureEndpointId != current &&
                snapshot.Receiver is { } snapReceiver &&
                wanted == snapReceiver.Id &&
                DateTime.UtcNow.Subtract(lastEndpointSwitchUtc).TotalSeconds >= 5)
            {
                lastEndpointSwitchUtc = DateTime.UtcNow;
                await Execute(new("endpoint", wanted, Text: L.Z("Windows 默认输出已变化，切换采集端点")));
            }
        }
        catch (Exception e)
        {
            if (!closing) journal.Add("提醒", L.Z("无法读取当前输出设备"), e.Message);
        }
        finally
        {
            checking = false;
        }
    }

    void CheckRoute()
    {
        var state = session.Snapshot;
        // Only route events on an active stream may trigger recovery; terminal Error/Idle never auto-wake.
        if (!settings.ForceReconnect || wanted == null || state.Receiver == null || !state.IsActive || state.State == PlaybackState.Pairing) return;
        var next = RouteWatch.Source(state.Receiver.Address);
        if (next == null) return; // transient route lookup failure is not a path change
        if (next == source) return;
        source = next;
        journal.ResetLatencyObservation();
        Run(new("recover", wanted, Text: L.Z("到音箱的网络路径已恢复或发生变化")));
    }

    bool RememberReceiver(Receiver receiver)
    {
        string? model = receiver.Model.Length > 0
            ? receiver.Model
            : receiver.Id == settings.LastReceiverId ? settings.LastReceiverModel : null;
        if (settings.LastReceiverId == receiver.Id &&
            settings.LastReceiverName == receiver.Name &&
            settings.LastReceiverModel == model)
        {
            return false;
        }
        settings.LastReceiverId = receiver.Id;
        settings.LastReceiverName = receiver.Name;
        settings.LastReceiverModel = model;
        return true;
    }

    Panel Snapshot(bool details, bool hub = false)
    {
        var s = session.Snapshot;
        var id = s.Receiver?.Id;
        var devices = Devices().Select(r => new Device(
            r.Id,
            r.Name,
            settings.Latency(r.Id),
            r.Model.Length == 0 && r.Id == settings.LastReceiverId ? settings.LastReceiverModel ?? "" : r.Model,
            r.IsBusy && !(s.IsActive && s.Receiver?.Id == r.Id),
            r.IsGroup,
            r.Id.StartsWith("pair:", StringComparison.Ordinal),
            r.Complete,
            r.IsGroup ? r.Members.Select(m => $"{m.Name} ({m.Address})").ToArray() : null)).ToArray();
        var last = settings.LastReceiverId is { } lastId && settings.LastReceiverName is { } name
            ? new Device(lastId, name, settings.Latency(lastId), settings.LastReceiverModel ?? "")
            : null;
        return new(
            Journal.Label(s.State),
            s.IsActive,
            id,
            settings.LastReceiverId,
            devices,
            settings.Latency(id ?? settings.LastReceiverId ?? ""),
            id == null ? null : sync.WindowsTarget(id),
            id != null && sync.CanToggleMute(id),
            hotkey,
            hotkeyReady,
            settings.ForceReconnect,
            settings.StandbyEnabled,
            settings.StreamSampleRate,
            pinName,
            details ? journal.Events() : journal.Latest(),
            details ? journal.Samples() : journal.LatestSample() is { } latest ? [latest] : [],
            revision + journal.Revision,
            windowHotkey,
            windowHotkeyReady,
            last,
            settings.HotkeyToastEnabled,
            settings.AvoidBusySpeaker,
            settings.AutoGameLatency,
            busyDeviceId,
            busyDeviceName,
            settings.StartAtLogin,
            settings.AutoConnectOnDiscover,
            settings.IdleDisconnectEnabled,
            settings.IdleDisconnectMinutes,
            settings.IdleDisconnectScheduleOnly,
            settings.IdleDisconnectStart,
            settings.IdleDisconnectEnd,
            settings.CalibratedOffsetMs,
            details && s.IsActive ? journal.ConnectionPacketCounts() : null,
            settings.OutputFadeMs,
            settings.LatencyPolicy,
            SuggestedLatency(id ?? settings.LastReceiverId),
            hub ? BuildLanControlView() : null,
            LatencyState: s.LatencyTransition?.State ?? (s.State == PlaybackState.Streaming ? "Stable" : "Idle"),
            AppliedExtraMs: s.LatencyTransition?.AppliedExtraMs ?? s.Metrics?.AppliedExtraMs,
            TargetExtraMs: s.LatencyTransition?.TargetExtraMs ?? s.Metrics?.ExtraTargetMs,
            EstimatedEffectiveMs: s.LatencyTransition?.EstimatedEffectiveMs ?? s.Metrics?.EstimatedEffectiveMs,
            ReceiverBaseMs: s.LatencyTransition?.ReceiverBaseMs ?? s.Metrics?.ReceiverLatencyMs,
            AlgorithmLatencyMs: s.LatencyTransition?.AlgorithmMs ?? s.Metrics?.AlgorithmLatencyMs,
            BufferedQueueMs: s.LatencyTransition?.BufferedQueueMs ?? s.Metrics?.BufferedQueueMs,
            LatencyErrorMs: s.LatencyTransition?.ErrorMs,
            LatencyEtaMs: s.LatencyTransition?.EtaMs,
            LatencyAlgorithm: s.LatencyTransition?.Algorithm,
            LatencyRateRatio: s.LatencyTransition?.RateRatio,
            DriftPpm: s.LatencyTransition?.DriftPpm,
            LatencyFailureReason: DelayTransitionReport.DisplayFailureReason(s.LatencyTransition?.FailureReason),
            LatencyReportText: s.LastTransitionReport is { } report
                ? report.ToReadableText() + Environment.NewLine + L.Z("最近诊断日志：") + Environment.NewLine + LastDiagnosticLines(6)
                : null,
            LatencySmoothProfile: settings.LatencySmoothProfile,
            NetworkProtectionProfile: settings.NetworkProtectionProfile,
            CanCalibrateNow: TransitionPlanner.CanCalibrate(s),
            SmoothMinMs: s.IsActive
                ? (int)Math.Ceiling(s.LatencyTransition?.SmoothMinMs ?? s.Metrics?.SmoothMinMs ?? s.LatencyTransition?.ReceiverBaseMs ?? 120)
                : 120,
            SmoothMaxMs: s.IsActive && s.LatencyTransition?.ReceiverBaseMs is { } maxBaseMs
                ? (int)Math.Min(2000, Math.Floor(maxBaseMs) + (s.EngineCapabilities?.MaxExtraMs ?? 380))
                : 500,
            ControlRevision: s.ControlRevision,
            LatencyTransitionId: s.LatencyTransition?.RequestId,
            LatencyJobId: s.LatencyTransition?.JobId,
            LatencyFromMs: s.LatencyTransition?.FromMs,
            LatencyProgress: s.LatencyTransition?.Progress,
            LastStableEffectiveMs: s.LatencyTransition?.LastStableEffectiveMs,
            EstimateQuality: s.LatencyTransition?.EstimateQuality ?? "unknown",
            LatencyReportStatus: s.LastTransitionReport?.Status ?? "",
            GameLatencyManualOverride: _gameHysteresis.ManualOverride,
            GameLatencyActive: _gameHysteresis.InGame,
            WebHub: BuildWebHubPanelInfo(),
            UiLanguage: settings.UiLanguage);
    }

    string LastDiagnosticLines(int count)
    {
        var lines = journal.DiagnosticLogsText().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(Environment.NewLine, lines.TakeLast(count));
    }

    void UpdateBridgeStatus()
    {
        var s = session.Snapshot;
        var id = s.Receiver?.Id ?? settings.LastReceiverId ?? "";
        int targetLatency = settings.Latency(id);
        int? calibrated = settings.CalibratedOffsetMs;
        var lt = s.LatencyTransition;
        bool active = s.IsActive;
        double? estMs = lt?.EstimatedEffectiveMs ?? s.Metrics?.EstimatedEffectiveMs;
        string quality = active ? (lt?.EstimateQuality ?? (estMs is null ? "unknown" : "estimated")) : "unknown";
        if (estMs is null) quality = quality == "stale" ? "stale" : "unknown";
        int? effective = active && quality == "estimated" && estMs is { } e ? (int)Math.Round(e) : null;
        int? lastStable = lt?.LastStableEffectiveMs is { } ls ? (int)Math.Round(ls) : null;
        string? transitionId = lt?.RequestId;
        long rev = s.ControlRevision;
        string latencyState = lt?.State ?? (s.State == PlaybackState.Streaming ? "Stable" : "Idle");
        double progress = lt?.Progress ?? (latencyState == "Stable" ? 1.0 : 0.0);
        var latencyObj = new
        {
            targetMs = targetLatency,
            effectiveDelayMs = effective,
            lastStableEffectiveMs = lastStable,
            estimateQuality = quality,
            transitionId,
            state = latencyState,
            progress,
            sessionId = s.ConnectionId,
            stateRevision = rev
        };
        bridgeStatus = new(
            "AirToss",
            active,
            Journal.Label(s.State),
            s.Receiver?.Name ?? settings.LastReceiverName ?? "",
            targetLatency,
            calibrated,
            effective,
            target_latency_ms: targetLatency,
            state_revision: rev,
            session_id: s.ConnectionId,
            transition_id: transitionId,
            estimate_quality: quality,
            last_stable_effective_ms: lastStable,
            latency: latencyObj);
    }

    readonly SemaphoreSlim mixerGate = new(1);
    DateTime lastRecoverExecutedUtc, lastEndpointSwitchUtc;
    Task<StudioView>? studioRead;

    async Task<T> Mix<T>(Func<T> operation)
    {
        if (!await mixerGate.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false))
            throw new TimeoutException(L.Z("混音台操作繁忙，本次请求已超时取消。"));
        try { return await Task.Run(operation).ConfigureAwait(false); }
        finally { mixerGate.Release(); }
    }

    Task Audio(Action operation) => Mix(() => { operation(); return true; });

    Task<StudioView> ReadStudio()
    {
        if (studioRead is not { IsCompleted: false }) studioRead = Mix(mixer.View);
        return studioRead;
    }

    async Task<DiagnosticCheck[]> DiagnoseAsync()
    {
        var state = session.Snapshot;
        int foundCount = Devices().Count(d => d.Complete && !d.IsManual);
        var checks = new List<DiagnosticCheck>
        {
            new(L.Z("运行环境"), "通过", L.Z("主窗口与托盘可以通信。")),
            new(L.Z("局域网发现"), foundCount > 0 ? "通过" : "待确认",
                foundCount > 0 ? L.Z("已发现 {0} 个可用接收端。", foundCount) : L.Z("等待设备发现，或检查电脑和音箱是否处于可互访的网络。")),
            new(L.Z("全局快捷键"), hotkeyReady && windowHotkeyReady ? "通过" : "需处理",
                hotkeyReady && windowHotkeyReady ? L.Z("快捷键可用或已按设置关闭。") : L.Z("至少有一个快捷键未能注册，请检查冲突。")),
            new(L.Z("音频引擎"), state.State == PlaybackState.Streaming ? "通过" :
                state.State == PlaybackState.Error ? "需处理" : "待确认",
                L.Z("当前状态为{0}。", Journal.Label(state.State))),
            new(L.Z("采样率"), state.StreamRate > 0 && state.IsActive ? "通过" : "待确认",
                L.Z("配置为 {0} Hz。连接后可核对工作采样率。", settings.StreamSampleRate))
        };
        try
        {
            var view = await ReadStudio();
            bool hasCable = view.Outputs.Any(d => d.Cable && !d.Auxiliary);
            checks.Add(new(L.Z("虚拟声卡"), hasCable ? "通过" : "待确认",
                hasCable ? L.Z("检测到虚拟输出。") : L.Z("免虚拟声卡直连可用时，可在音频设置中选择直连。")));
            checks.Add(new("Windows 输出", view.DefaultOutput.Length == 0 ? "需处理" : "通过",
                view.DefaultOutput.Length == 0 ? L.Z("未读到默认输出。") : L.Z("已读到默认输出。")));
            bool recovery = await Mix(() => mixer.HasPendingOutputRecovery);
            checks.Add(new("遗留输出恢复", recovery ? "需处理" : "通过",
                recovery ? L.Z("发现未清理的输出记录。可以尝试恢复。") : L.Z("无待恢复记录。")));
        }
        catch
        {
            checks.Add(new(L.Z("输出与声卡"), "待确认", L.Z("暂时无法读取 Windows 音频设备，请刷新重试。")));
        }
        return checks.ToArray();
    }

    async Task<Reply> Execute(Command cmd)
    {
        if (closing) return new(L.Z("AirToss 正在退出"));
        try
        {
            if (cmd.Action is "web-hub-toggle" or "web-hub-lan-toggle" or "web-hub-save-cert" or "web-hub-open" or
                "web-hub-approve-pairing" or "web-hub-reject-pairing" or "web-hub-revoke-device")
            {
                var webReply = await ExecuteWebHubCommandAsync(cmd);
                return webReply with { State = Snapshot(false, true) };
            }
            if (cmd.Action == "studio") return new(Studio: await ReadStudio());
            if (cmd.Action == "diagnose") return new(Checks: await DiagnoseAsync());
            if (cmd.Action == "state") return new(State: Snapshot(cmd.Value == 1, cmd.Value == 2));
            if (cmd.Action == "lan-peer-refresh")
            {
                if (settings.LanControlEnabled)
                {
                    await lanPeers.BroadcastDiscoverAsync();
                    await Task.WhenAll(settings.LanSavedPeers.ToArray().Select(lanPeers.RefreshPeerAsync));
                    revision++;
                }
                return new();
            }
            if (cmd.Action == "open") { OpenWindow(); return new(); }
            if (cmd.Action == "exit") return new();
            if (cmd.Action == "pin") { pendingPin?.TrySetResult(cmd.Text); return new(); }
            if (cmd.Action == "mark") { journal.Add("标记", L.Z("听到卡顿"), L.Z("对照前后十秒的采集与网络反馈趋势。")); return new(); }
            if (cmd.Action is "mute" or "volume")
            {
                var id = session.Snapshot.Receiver?.Id;
                if (id == null || sync.WindowsTarget(id) == null)
                {
                    throw new InvalidOperationException(L.Z("连接音箱并等候首次音量确认后即可调节。"));
                }
                if (cmd.Action == "mute") await sync.ToggleMuteAsync(id);
                else await sync.SetUserVolumeAsync(id, Math.Clamp(cmd.Value, 0, 100));
                return new();
            }
            await changes.WaitAsync();
            try { await Change(cmd); }
            finally { changes.Release(); }
            return new();
        }
        catch (HubRevisionConflictException conflict)
        {
            journal.Add("冲突", L.Z("控制命令因状态版本冲突被拒绝"), conflict.Message);
            return new Reply(conflict.Message, Snapshot(false), null, null, true, conflict.Actual);
        }
        catch (Exception e)
        {
            journal.Add("异常", L.Z("操作未完成"), e.Message);
            return new(e.Message);
        }
    }

    async Task Change(Command cmd)
    {
        var state = session.Snapshot;
        switch (cmd.Action)
        {
            case "toggle" when state.IsActive || wanted != null && state.State == PlaybackState.Connecting:
            case "stop":
                startupAutoConnectPending = false;
                activeHandoffId = null;
                _gameHysteresis.Reset();
                bool wasHotkeyDisconnect = cmd.Action == "toggle" && (DateTime.UtcNow - lastHotkeyUtc).TotalSeconds < 2;
                string? disconnectedName = state.Receiver?.Name;
                if (state.Receiver is { } stoppedReceiver)
                {
                    lastOwnReceiverId = stoppedReceiver.Id;
                    lastOwnDisconnectUtc = DateTime.UtcNow;
                }
                RestoreGameLatencyInMemory();
                gameWatch.Stop();
                wanted = source = busyDeviceId = busyDeviceName = null;
                await session.StopAsync(fade: cmd.Action is "stop" or "toggle");
                await sync.UpdateAsync(session.Snapshot, true, null, true);
                settings.RuntimeCaptureEndpoint = null;
                await Audio(mixer.Disconnect);
                if (wasHotkeyDisconnect)
                {
                    NotifyHotkey(L.Z("已断开 {0}", disconnectedName ?? "HomePod"));
                    lastHotkeyUtc = default;
                }
                break;

            case "dismiss-busy":
                busyDeviceId = busyDeviceName = null;
                break;

            case "connect":
            case "toggle":
            case "pair":
            case "recover":
            case "endpoint":
                startupAutoConnectPending = false;
                bool recovery = cmd.Action is "recover" or "endpoint";
                if (recovery && (wanted != cmd.Id || cmd.Action == "recover" && !settings.ForceReconnect)) return;
                if (recovery && (!state.IsActive || state.Receiver?.Id != cmd.Id || (cmd.Action == "recover" && DateTime.UtcNow.Subtract(lastRecoverExecutedUtc).TotalSeconds < 5))) return;
                if (recovery) lastRecoverExecutedUtc = DateTime.UtcNow;
                var devices = Devices();
                var id = cmd.Id ?? settings.LastReceiverId;
                var receiver = devices.FirstOrDefault(r => r.Id == id) ?? (recovery ? state.Receiver : null);
                if (receiver == null && id == null && devices.Count == 1) receiver = devices[0];
                if (receiver == null) throw new InvalidOperationException(L.Z("请在主窗口选择在线的音箱，或手动添加地址。"));
                if (cmd.Action == "connect" && cmd.Value != 1 && !recovery &&
                    state.State == PlaybackState.Streaming && state.Receiver?.Id == receiver.Id)
                {
                    journal.Add("连接", L.Z("已在播放 {0}，忽略重复的连接请求", receiver.Name), L.Z("幂等去重：未重建会话。"));
                    break;
                }
                bool forceTakeover = cmd.Value == 1 || !settings.AvoidBusySpeaker;
                bool skipMdnsBusy = forceTakeover || recovery ||
                    (receiver.Id == lastOwnReceiverId && (DateTime.UtcNow - lastOwnDisconnectUtc).TotalSeconds < 20);
                if (cmd.Action != "pair" && !skipMdnsBusy && receiver.IsBusy)
                {
                    busyDeviceId = receiver.Id;
                    busyDeviceName = receiver.Name;
                    journal.Add("避让", L.Z("{0} 正在被其他设备使用", receiver.Name), L.Z("已自动避让，如需接管可在主窗口确认。"));
                    if (cmd.Action == "toggle")
                    {
                        NotifyHotkey(L.Z("{0} 正被其他设备播放，已自动避让", receiver.Name));
                        lastHotkeyUtc = default;
                    }
                    break;
                }
                busyDeviceId = busyDeviceName = null;
                bool wasHotkeyConnect = cmd.Action == "toggle" && (DateTime.UtcNow - lastHotkeyUtc).TotalSeconds < 2;
                if (!connectAnim.Enabled)
                {
                    connectAnimPhase = true;
                    tray.Icon = playing;
                    connectAnim.Start();
                }
                if (wasHotkeyConnect) NotifyHotkey(L.Z("正在连接 {0}…", receiver.Name));
                if (recovery) journal.Add("恢复", cmd.Text!);
                await audio.RecoverIfNeededAsync();
                await Audio(() => { mixer.StreamSampleRate = uint.TryParse(settings.StreamSampleRate, out var sr) ? sr : 48000; mixer.Connect(trackImmediately: false); });
                if (mixer.DirectMode && !recovery)
                {
                    journal.Add("路由", L.Z("免虚拟声卡直连模式"), L.Z("直接采集并静音本地输出，无需虚拟声卡。"));
                }
                if (mixer.LastConnectNotice is { } connectNotice)
                {
                    journal.Add("路由", L.Z("采集模式回退提示"), connectNotice);
                }
                string? previousCapture = settings.EffectiveEndpoint;
                settings.RuntimeCaptureEndpoint = mixer.CaptureOutput;
                bool captureChanged = previousCapture != settings.EffectiveEndpoint;
                wanted = receiver.Id;
                source = RouteWatch.Source(receiver.Address);
                try
                {
                    if (cmd.Action == "pair") await session.PairAsync(receiver, settings, AskPin);
                    else await session.StartAsync(receiver, settings, forceTakeover);
                }
                catch
                {
                    connectAnim.Stop();
                    tray.Icon = idle;
                    wanted = null;
                    settings.RuntimeCaptureEndpoint = null;
                    await Audio(mixer.Disconnect);
                    throw;
                }
                if (mixer.NeedsTracking) _ = TrackAfterConnectAsync();
                if (RememberReceiver(receiver) || captureChanged) PersistSettings();
                break;

            case "manual":
                if (!IPAddress.TryParse(cmd.Text, out var address) ||
                    address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
                    cmd.Value is < 1 or > 65535)
                {
                    throw new ArgumentException(L.Z("请输入有效的音箱 IPv4 地址和端口。"));
                }
                string manualId = $"manual:{address}:{cmd.Value}";
                if (!settings.ManualReceivers.Any(r => r.Id == manualId))
                {
                    settings.ManualReceivers.Add(new(manualId, cmd.Id?.Trim() is { Length: > 0 } label ? label : L.Z("手动音箱"), address.ToString(), cmd.Value));
                }
                PersistSettings();
                break;

            case "forget":
                var item = settings.ManualReceivers.FirstOrDefault(m => m.Id == cmd.Id);
                if (item != null)
                {
                    settings.ManualReceivers.Remove(item);
                    PersistSettings();
                }
                break;

            case "latency":
                if (cmd.Value is < 0 or > 2000) throw new ArgumentException(L.Z("目标延迟范围为 0–2000 ms。"));
                _gameHysteresis.NoteManualLatencyOverride();
                ClearGameLatencyOverride();
                var targetId = cmd.Id ?? state.Receiver?.Id ?? settings.LastReceiverId;
                settings.LatencyPolicy = "manual";
                if (targetId != null) settings.LatencySuggestions?.Remove(targetId);
                SetTargetLatency(null, cmd.Value);
                SetTargetLatency(targetId, cmd.Value);
                PersistSettings();
                if (state.IsActive) await session.UpdateSettingsAsync(settings, "manual", cmd.RequestId, cmd.ExpectedRevision);
                bool smoothNow = state.IsActive && session.CanSmoothLatency(cmd.Value);
                journal.Add("设置", L.Z("目标延迟已设为 {0} ms", cmd.Value),
                    smoothNow ? L.Z("由本机弹性队列平滑过渡；音箱基础缓冲保持不变。") : L.Z("实际出声延迟受设备与网络影响，需声学测量确认。"));
                break;

            case "latency-policy":
                if (cmd.Text is not ("manual" or "aggressive" or "balanced" or "stable"))
                    throw new ArgumentException(L.Z("无效的延迟模式。"));
                bool enteringAdaptive = settings.LatencyPolicy == "manual" && cmd.Text != "manual";
                if (settings.LatencyPolicy != cmd.Text)
                {
                    settings.LatencySuggestions?.Clear();
                    if (enteringAdaptive) settings.AdaptiveOffsetMs = 0;
                }
                settings.LatencyPolicy = cmd.Text;
                journal.ResetLatencyObservation();
                PersistSettings();
                if (state.IsActive) await session.UpdateSettingsAsync(settings, cmd.Text == "manual" ? "manual" : "adaptive");
                break;

            case "ui-language":
                if (cmd.Text is not ("system" or "zh" or "en")) throw new ArgumentException(L.Z("不支持的语言选项。"));
                settings.UiLanguage = cmd.Text;
                PersistSettings();
                journal.ClearForLanguageChange();
                journal.Add(L.Z("设置"), L.Z("界面语言偏好已更新"), settings.UiLanguage);
                break;

            case "network-protection":
                if (cmd.Text is not ("auto" or "120" or "240" or "500"))
                    throw new ArgumentException(L.Z("网络保护缓冲档位应为 auto、120、240 或 500。"));
                settings.NetworkProtectionProfile = cmd.Text;
                PersistSettings();
                if (state.IsActive) await session.UpdateSettingsAsync(settings, "manual");
                journal.Add("设置", cmd.Text == "auto" ? L.Z("网络保护缓冲设为自动") : L.Z("网络保护缓冲设为 {0} ms", cmd.Text),
                    L.Z("网络保护决定音箱抗 Wi-Fi 抖动能力；本机附加补偿不改变音箱抗断网能力。"));
                break;

            case "latency-smooth-profile":
                if (cmd.Text is not ("quality" or "balanced" or "fast" or "gentle" or "resample" or "instant"))
                    throw new ArgumentException(L.Z("无效的平滑切换模式。"));
                settings.LatencySmoothProfile = cmd.Text;
                PersistSettings();
                if (state.IsActive) await session.UpdateSettingsAsync(settings, "manual");
                journal.Add("设置", L.Z("平滑切换模式设为 {0}", cmd.Text), L.Z("切换模式立即作用于下一次延迟调整。"));
                break;

            case "apply-latency-suggestion":
                var suggestedId = state.Receiver?.Id ?? settings.LastReceiverId;
                if (preGameReceiverId != null || suggestedId != cmd.Id || SuggestedLatency(suggestedId) != cmd.Value)
                    throw new InvalidOperationException(L.Z("延迟建议已变化，请刷新后重试。"));
                SetTargetLatency(suggestedId, cmd.Value);
                PersistSettings();
                if (state.IsActive) await session.UpdateSettingsAsync(settings);
                journal.Add("延迟", L.Z("已应用建议延迟 {0} ms", cmd.Value));
                break;

            case "output-fade":
                if (cmd.Value is not (0 or 80 or 120 or 200)) throw new ArgumentException(L.Z("无效的淡化时长。"));
                settings.OutputFadeMs = cmd.Value;
                PersistSettings();
                if (state.IsActive) await session.UpdateSettingsAsync(settings);
                break;

            case "options":
                if (cmd.Text is not ("44100" or "48000")) throw new ArgumentException(L.Z("采样率无效。"));
                settings.StreamSampleRate = cmd.Text;
                settings.ForceReconnect = (cmd.Value & 1) != 0;
                settings.StandbyEnabled = (cmd.Value & 2) != 0;
                if ((cmd.Value & 256) != 0)
                {
                    settings.HotkeyToastEnabled = (cmd.Value & 4) != 0;
                    settings.AvoidBusySpeaker = (cmd.Value & 8) != 0;
                    settings.AutoGameLatency = (cmd.Value & 16) != 0;
                }
                if (!settings.AutoGameLatency)
                {
                    _gameHysteresis.Reset();
                    if (preGameReceiverId != null) RestoreGameLatencyInMemory();
                }
                gameWatch.Enabled = settings.AutoGameLatency && session.Snapshot.IsActive;
                PersistSettings();
                if (session.Snapshot.IsActive) await session.UpdateSettingsAsync(settings);
                break;

            case "automation":
                var auto = JsonSerializer.Deserialize<AutomationPayload>(cmd.Text ?? "") ?? throw new ArgumentException(L.Z("缺少自动化设置。"));
                if (auto.IdleDisconnectMinutes is < 1 or > 240) throw new ArgumentException(L.Z("静音自动断开时长范围为 1–240 分钟。"));
                if (!AppSettings.TryParseClock(auto.IdleStart, out var startT) || !AppSettings.TryParseClock(auto.IdleEnd, out var endT))
                {
                    throw new ArgumentException(L.Z("请输入有效的时间段（HH:mm）。"));
                }
                settings.StartAtLogin = auto.StartAtLogin;
                settings.AutoConnectOnDiscover = auto.AutoConnect;
                settings.IdleDisconnectEnabled = auto.IdleDisconnect;
                settings.IdleDisconnectMinutes = auto.IdleDisconnectMinutes;
                settings.IdleDisconnectScheduleOnly = auto.IdleScheduleOnly;
                settings.IdleDisconnectStart = startT.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                settings.IdleDisconnectEnd = endT.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                ApplyStartAtLogin(settings.StartAtLogin);
                PersistSettings();
                break;

            case "stereo-add":
                var pair = JsonSerializer.Deserialize<StereoPairPayload>(cmd.Text ?? "") ?? throw new ArgumentException(L.Z("缺少立体声配置。"));
                if (string.IsNullOrWhiteSpace(pair.PrimaryId) || string.IsNullOrWhiteSpace(pair.SecondaryId) || pair.PrimaryId == pair.SecondaryId)
                {
                    throw new ArgumentException(L.Z("请选择两台不同的独立音箱。"));
                }
                var standalone = Devices().Where(r => !r.IsGroup).ToArray();
                var p1 = standalone.FirstOrDefault(r => r.Id == pair.PrimaryId) ?? throw new ArgumentException(L.Z("未找到主音箱，请刷新设备列表。"));
                var p2 = standalone.FirstOrDefault(r => r.Id == pair.SecondaryId) ?? throw new ArgumentException(L.Z("未找到副音箱，请刷新设备列表。"));
                bool pairExists = settings.StereoGroups.Any(g =>
                    (g.PrimaryId == p1.Id && g.SecondaryId == p2.Id) ||
                    (g.PrimaryId == p2.Id && g.SecondaryId == p1.Id));
                if (pairExists) throw new ArgumentException(L.Z("这两台音箱已经组合成立体声对了。"));
                string pairLabel = string.IsNullOrWhiteSpace(pair.Name) ? $"{p1.Name} + {p2.Name}" : pair.Name.Trim();
                settings.StereoGroups.Add(new($"pair:{Guid.NewGuid():N}", pairLabel, p1.Id, p2.Id));
                PersistSettings();
                journal.Add("设备", L.Z("已组合立体声对：{0}", pairLabel), $"{p1.Name} · {p2.Name}");
                break;

            case "stereo-remove":
                var group = settings.StereoGroups.FirstOrDefault(g => g.Id == cmd.Id) ?? throw new ArgumentException(L.Z("未找到对应的自定义立体声对。"));
                settings.StereoGroups.Remove(group);
                PersistSettings();
                journal.Add("设备", L.Z("已解散立体声对：{0}", group.Name));
                break;

            case "calibration":
                if (cmd.Value >= 0 && !TransitionPlanner.CanCalibrate(session.Snapshot))
                    throw new InvalidOperationException(L.Z("音画校准需在 Stable 稳定播放状态下进行，请等待当前过渡完成。"));
                if (cmd.Value < 0)
                {
                    settings.CalibratedOffsetMs = null;
                    journal.Add("校准", L.Z("已清除自定义音画校准偏移"));
                }
                else if (cmd.Value <= 2000)
                {
                    settings.CalibratedOffsetMs = cmd.Value;
                    journal.Add("校准", L.Z("音画同步校准偏移已设为 {0} ms", cmd.Value), L.Z("配套浏览器扩展将自动同步该延迟。"));
                }
                else
                {
                    throw new ArgumentException(L.Z("校准偏移范围为 0–2000 ms。"));
                }
                PersistSettings();
                break;

            case "route-options":
                await Audio(() => mixer.Configure(cmd.Id ?? "", cmd.Text ?? ""));
                break;

            case "switch-local-output":
                string outputId = cmd.Id ?? "";
                await Audio(() => mixer.CheckLocalOutput(outputId));
                if (state.IsActive || wanted != null)
                    await Change(new("stop"));
                try
                {
                    await Audio(() => mixer.SwitchLocalOutput(outputId));
                }
                catch
                {
                    if (state.State is PlaybackState.Streaming or PlaybackState.Standby &&
                        state.Receiver is { } previousReceiver)
                    {
                        try { await Change(new("connect", previousReceiver.Id)); }
                        catch (Exception restoreError)
                        {
                            journal.Add("提醒", L.Z("原 HomePod 未能恢复连接"), restoreError.Message);
                        }
                    }
                    throw;
                }
                journal.Add("路由", L.Z("已切换 Windows 默认播放设备"));
                break;

            case "repair-output":
                if (state.IsActive || wanted != null)
                    throw new InvalidOperationException(L.Z("请先断开 HomePod，再恢复残留输出。"));
                if (!await Mix(() => mixer.HasPendingOutputRecovery))
                    return;
                await Audio(mixer.Recover);
                if (await Mix(() => mixer.HasPendingOutputRecovery))
                    throw new InvalidOperationException(L.Z("旧的输出记录仍未恢复，可在 Windows 声音设置中选择可用设备。"));
                journal.Add("恢复", L.Z("已处理遗留的默认输出记录"));
                break;

            case "app-rule":
                var rule = JsonSerializer.Deserialize<MixRule>(cmd.Text ?? "") ?? throw new ArgumentException(L.Z("缺少应用规则。"));
                await Audio(() => mixer.SetRule(cmd.Id ?? "", rule));
                tracking.Enabled = mixer.NeedsTracking;
                break;

            case "app-automation":
                await Audio(() => mixer.SetApplicationAutomation(cmd.Id ?? "", cmd.Text ?? ""));
                tracking.Enabled = mixer.NeedsTracking;
                journal.Add("自动化", string.IsNullOrEmpty(cmd.Text) ? L.Z("已移除应用输出规则") : L.Z("已保存应用输出规则"));
                break;

            case "lan-toggle":
                settings.LanControlEnabled = cmd.Value == 1;
                EnsureLanIdentity();
                if (settings.LanControlEnabled) StartLanControl();
                else StopLanControl();
                PersistSettings();
                break;

            case "lan-refresh-pin":
                settings.LanPairingPin = LanControlAuth.GeneratePin();
                PersistSettings();
                break;

            case "lan-clear-clients":
                settings.LanPairedClients = [];
                PersistSettings();
                journal.Add("中控", L.Z("已清空局域网已配对设备"));
                break;

            case "lan-revoke-client":
                if (string.IsNullOrWhiteSpace(cmd.Id)) throw new ArgumentException(L.Z("缺少要吊销的设备标识。"));
                int removedClients = settings.LanPairedClients.RemoveAll(c => string.Equals(c.ClientId, cmd.Id, StringComparison.OrdinalIgnoreCase));
                if (removedClients > 0)
                {
                    PersistSettings();
                    journal.Add("中控", L.Z("已吊销指定局域网设备的控制权限"), L.Z("该设备旧令牌立即失效，其他已配对设备不受影响。"));
                }
                break;

            case "lan-pair-peer":
                {
                    var req = JsonSerializer.Deserialize<LanPairPeerPayload>(cmd.Text ?? "") ?? throw new ArgumentException(L.Z("缺少配对参数。"));
                    var paired = await lanPeers.PairAsync(req.Host.Trim(), req.Port, req.Pin.Trim());
                    settings.LanSavedPeers.RemoveAll(p => string.Equals(p.DeviceId, paired.DeviceId, StringComparison.OrdinalIgnoreCase));
                    settings.LanSavedPeers.Add(paired);
                    PersistSettings();
                    await lanPeers.RefreshPeerAsync(paired);
                    SyncWebHubAndroidAdapters();
                    journal.Add("中控", L.Z("已配对局域网设备 {0}", paired.Name));
                }
                break;

            case "lan-remove-peer":
                settings.LanSavedPeers.RemoveAll(p => string.Equals(p.DeviceId, cmd.Id, StringComparison.OrdinalIgnoreCase));
                PersistSettings();
                SyncWebHubAndroidAdapters();
                break;

            case "lan-peer-volume":
            case "lan-peer-latency":
                {
                    var peer = settings.LanSavedPeers.FirstOrDefault(p => p.DeviceId == cmd.Id)
                        ?? throw new InvalidOperationException(L.Z("未找到已配对设备。"));
                    var path = cmd.Action == "lan-peer-volume" ? "/v1/volume" : "/v1/latency";
                    await lanPeers.SendPostAsync(peer, path, new { value = cmd.Value });
                }
                break;

            case "lan-peer-disconnect":
                {
                    var peer = settings.LanSavedPeers.FirstOrDefault(p => string.Equals(p.DeviceId, cmd.Id, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException(L.Z("未找到已配对设备。"));
                    await lanPeers.SendPostAsync(peer, "/v1/disconnect");
                    journal.Add("中控", L.Z("已请求 {0} 断开 HomePod", peer.Name));
                }
                break;

            case "lan-handoff-here":
                {
                    var peer = settings.LanSavedPeers.FirstOrDefault(p => string.Equals(p.DeviceId, cmd.Id, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException(L.Z("未找到已配对设备。"));
                    var remote = await lanPeers.RefreshPeerAsync(peer);
                    if (remote is not { Active: true, CurrentReceiverId: not null })
                        throw new InvalidOperationException(L.Z("对方当前未连接 HomePod。"));
                    var receiverId = remote.CurrentReceiverId;
                    var local = Devices().FirstOrDefault(d => d.Complete && d.Id == receiverId);
                    if (local == null)
                    {
                        var matches = Devices().Where(d => d.Complete && d.Name == remote.CurrentReceiverName).Take(2).ToArray();
                        if (matches.Length == 1) local = matches[0];
                    }
                    if (local == null) throw new InvalidOperationException(L.Z("本机尚未发现对方正在使用的 HomePod。"));
                    string handoffId = Guid.NewGuid().ToString("N");
                    activeHandoffId = handoffId;
                    await Change(new Command("connect", local.Id, 1));
                    journal.Add("中控", L.Z("正在从 {0} 接管播放", peer.Name));
                    _ = ReleasePeerAfterLocalPlaybackAsync(peer, local.Id, receiverId, handoffId);
                }
                break;

            case "lan-handoff-to-peer":
                {
                    var peer = settings.LanSavedPeers.FirstOrDefault(p => string.Equals(p.DeviceId, cmd.Id, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException(L.Z("未找到已配对设备。"));
                    var localId = session.Snapshot.Receiver?.Id ?? settings.LastReceiverId
                        ?? throw new InvalidOperationException(L.Z("本机未选择 HomePod。"));
                    var remote = await lanPeers.RefreshPeerAsync(peer)
                        ?? throw new InvalidOperationException(L.Z("对方设备未响应。"));
                    var localName = session.Snapshot.Receiver?.Name ?? settings.LastReceiverName;
                    var matches = remote.Devices.Where(d => d.Name == localName).Take(2).ToArray();
                    var target = remote.Devices.FirstOrDefault(d => d.Id == localId)
                        ?? (matches.Length == 1 ? matches[0] : null)
                        ?? throw new InvalidOperationException(L.Z("对方尚未发现这台 HomePod。"));
                    if (remote.CanRequestConnect && (!remote.CanConnect || remote.HandoffReleaseOnReady))
                    {
                        await lanPeers.SendPostAsync(peer, "/v1/connect", new { id = target.Id, force = true, source_receiver_id = localId });
                        journal.Add("中控", L.Z("已向 {0} 发送接力请求", peer.Name),
                            remote.CanConnect ? L.Z("等待对方接通音箱。") : L.Z("请在手机确认音频捕获授权。"));
                        break;
                    }
                    if (!remote.CanConnect) throw new InvalidOperationException(L.Z("对方尚未准备好接力。"));
                    var wasPlaying = session.Snapshot.IsActive;
                    if (wasPlaying) await Change(new Command("stop"));
                    try
                    {
                        await lanPeers.SendPostAsync(peer, "/v1/connect", new { id = target.Id, force = true });
                    }
                    catch
                    {
                        if (wasPlaying) await Change(new Command("connect", localId, 1));
                        throw;
                    }
                    journal.Add("中控", L.Z("已请求 {0} 接力", peer.Name));
                }
                break;

            case "hotkey":
                var key = cmd.Text ?? "";
                bool show = cmd.Id == "window";
                int slot = show ? 2 : 1;
                string prior = show ? windowHotkey : hotkey;
                if (key.Length != 0) Chord.Parse(key);
                if (!window.SetHotkey(slot, key))
                {
                    bool restored = window.SetHotkey(slot, prior);
                    if (show) windowHotkeyReady = restored;
                    else hotkeyReady = restored;
                    throw new InvalidOperationException(L.Z("这个组合键已被占用，请换一组。"));
                }
                if (show)
                {
                    windowHotkey = key;
                    windowHotkeyReady = true;
                }
                else
                {
                    hotkey = key;
                    hotkeyReady = true;
                }
                settings.Extra ??= new();
                settings.Extra[show ? "windowShortcut" : "shortcut"] = JsonSerializer.SerializeToElement(key);
                PersistSettings();
                break;

            default:
                throw new ArgumentException(L.Z("未知操作。"));
        }
        revision++;
        UpdateBridgeStatus();
    }

    string? activeHandoffId;

    async Task ReleasePeerAfterLocalPlaybackAsync(LanSavedPeer peer, string localId, string remoteId, string handoffId)
    {
        try
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            long? previousPackets = null;
            DateTime lastConfirmAt = default;
            int confirmations = 0;
            while (!closing && wanted == localId && activeHandoffId == handoffId && elapsed.Elapsed < TimeSpan.FromSeconds(25))
            {
                var current = session.Snapshot;
                if (current.Receiver?.Id != localId || current.State == PlaybackState.Error) break;
                bool freshSignal = current.Metrics?.SilenceSeconds is { } silence && silence is >= 0 and <= 4.0;
                long? minPackets = null;
                if (current.Diagnostics?.Transport?.Members is { Count: > 0 } members)
                {
                    var counts = members.Where(m => m.PacketsSent is not null).Select(m => m.PacketsSent!.Value).ToArray();
                    if (counts.Length > 0) minPackets = counts.Min();
                }
                bool packetProgress = minPackets is > 0 && previousPackets is { } prev && minPackets > prev;
                previousPackets = minPackets;
                if (current.State == PlaybackState.Streaming && freshSignal && packetProgress)
                {
                    var now = DateTime.UtcNow;
                    if (lastConfirmAt == default || (now - lastConfirmAt).TotalMilliseconds >= 700)
                    {
                        confirmations++;
                        lastConfirmAt = now;
                    }
                    if (confirmations >= 2)
                    {
                        if (activeHandoffId != handoffId || closing) return;
                        await lanPeers.SendPostAsync(peer, "/v1/handoff-release", new { receiver_id = remoteId, handoff_id = handoffId });
                        if (!closing && activeHandoffId == handoffId)
                        {
                            activeHandoffId = null;
                            journal.Add("中控", L.Z("已从 {0} 接管播放", peer.Name), L.Z("已确认本机有声采集与连续发包后释放原设备。"));
                        }
                        return;
                    }
                }
                else
                {
                    confirmations = 0;
                }
                await Task.Delay(250);
            }
            if (!closing && wanted == localId && activeHandoffId == handoffId)
            {
                activeHandoffId = null;
                journal.Add("提醒", L.Z("本机未确认稳定有声推流，未要求原设备停播"), L.Z("原设备将继续播放，可稍后重试接力。"));
            }
        }
        catch (Exception e)
        {
            if (!closing) journal.Add("异常", L.Z("通知原设备释放播放失败"), e.Message);
        }
    }

    async Task<string?> AskPin(Receiver receiver, CancellationToken token)
    {
        var ask = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            if (!token.IsCancellationRequested)
            {
                pendingPin = ask;
                pinName = receiver.Name;
                revision++;
                OpenWindow();
            }
        });
        try { return await ask.Task.WaitAsync(token); }
        finally
        {
            Post(() =>
            {
                if (pendingPin == ask)
                {
                    pendingPin = null;
                    pinName = null;
                    revision++;
                }
            });
        }
    }

    bool openedWindow;
    void OpenWindow() => OpenWindow(false);

    void OpenWindow(bool settingsPage)
    {
        try
        {
            if (ui is { HasExited: false })
            {
                ui.Refresh();
                var handle = ui.MainWindowHandle;
                if (handle != IntPtr.Zero)
                {
                    if (IsIconic(handle)) ShowWindow(handle, 9);
                    if (settingsPage) PostMessage(handle, Wire.ShowSettingsMessage, 0, 0);
                    SetForegroundWindow(handle);
                }
                return;
            }
            ui?.Dispose();
            ui = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "UI", "AirToss.Window.exe"))
            {
                UseShellExecute = false,
                Arguments = (settingsPage ? "--settings " : "") + (openedWindow ? "--warm" : "")
            });
            openedWindow |= ui != null;
        }
        catch (Exception e)
        {
            journal.Add("异常", L.Z("主窗口无法打开"), e.Message);
            tray.ShowBalloonTip(4000, "AirToss", e.Message, ToolTipIcon.Error);
        }
    }

    async Task TrackAfterConnectAsync()
    {
        try { await Audio(mixer.Track); }
        catch (Exception e) { Post(() => journal.Add("提醒", L.Z("程序音频路由需要检查"), e.Message)); }
    }

    void ApplyStartAtLogin(bool enabled)
    {
        if (Wire.IsTestInstance) return;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key == null) return;
            if (enabled && Environment.ProcessPath is { Length: > 0 } exePath)
            {
                key.SetValue("AirToss", $"\"{exePath}\" --tray");
                if (key.GetValue("WinPod") is string legacyRun &&
                    legacyRun.Contains("WinPod.exe", StringComparison.OrdinalIgnoreCase))
                {
                    key.DeleteValue("WinPod", throwOnMissingValue: false);
                }
            }
            else if (!enabled)
            {
                key.DeleteValue("AirToss", throwOnMissingValue: false);
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            journal.Add("提醒", L.Z("无法写入开机自启配置"), e.Message);
        }
    }

    void NotifyHotkey(string text, ToolTipIcon icon = ToolTipIcon.Info)
    {
        if (settings.HotkeyToastEnabled)
        {
            tray.ShowBalloonTip(2200, "AirToss", text, icon);
        }
    }

    void ClearGameLatencyOverride()
    {
        preGameReceiverId = preGameRecMode = preGameLatencyPolicy = null;
        preGameRecMs = preGameTargetLatency = null;
        preGameAdaptiveOffsetMs = null;
        preGameHadRecEntry = false;
    }

    int? SuggestedLatency(string? id)
    {
        if (id == null || settings.LatencyPolicy == "manual" || preGameReceiverId != null) return null;
        int suggestion = settings.LatencySuggestions?.GetValueOrDefault(id) ?? 0;
        return suggestion is >= 120 and <= 2000 && suggestion != settings.Latency(id) ? suggestion : null;
    }

    void SetTargetLatency(string? id, int ms)
    {
        if (id == null)
        {
            settings.LatencyMode = "custom";
            settings.CustomBufferMs = ms;
            return;
        }
        var options = settings.Options(id);
        options.LatencyMode = "custom";
        options.CustomBufferMs = ms;
    }

    void RestoreGameLatencyInMemory()
    {
        if (preGameReceiverId is not { } id) return;
        if (!preGameHadRecEntry) settings.Receivers.Remove(id);
        else if (settings.Receivers.TryGetValue(id, out var ro))
        {
            ro.LatencyMode = preGameRecMode;
            ro.CustomBufferMs = preGameRecMs;
        }
        if (preGameLatencyPolicy is { } savedPolicy) settings.LatencyPolicy = savedPolicy;
        if (preGameAdaptiveOffsetMs is { } savedOffset) settings.AdaptiveOffsetMs = savedOffset;
        ClearGameLatencyOverride();
    }

    void PersistSettings()
    {
        L.SetLanguage(settings.UiLanguage);
        if (preGameReceiverId is null)
        {
            store.Save(settings);
            Post(() => menu.RefreshIfVisible());
            return;
        }
        var persisted = settings.Clone();
        if (!preGameHadRecEntry) persisted.Receivers.Remove(preGameReceiverId);
        else if (persisted.Receivers.TryGetValue(preGameReceiverId, out var ro))
        {
            ro.LatencyMode = preGameRecMode;
            ro.CustomBufferMs = preGameRecMs;
        }
        if (preGameLatencyPolicy is { } policy) persisted.LatencyPolicy = policy;
        if (preGameAdaptiveOffsetMs is { } offset) persisted.AdaptiveOffsetMs = offset;
        store.Save(persisted);
        Post(() => menu.RefreshIfVisible());
    }

    async Task CheckGameModeAsync()
    {
        if (checkingGame || closing || !settings.AutoGameLatency || !session.Snapshot.IsActive) return;
        checkingGame = true;
        try
        {
            if (SHQueryUserNotificationState(out var qstate) != 0) return;
            bool inFullscreenGame = qstate == 3;
            await changes.WaitAsync();
            try
            {
                if (closing || !settings.AutoGameLatency || !session.Snapshot.IsActive) return;
                var action = _gameHysteresis.Observe(Environment.TickCount64, inFullscreenGame);
                if (action == GameLatencyAutoAction.Enter && preGameReceiverId == null && session.Snapshot.Receiver is { } activeReceiver)
                {
                    int current = settings.ManualLatency(activeReceiver.Id);
                    if (current > 120)
                    {
                        preGameReceiverId = activeReceiver.Id;
                        preGameTargetLatency = current;
                        preGameHadRecEntry = settings.Receivers.TryGetValue(activeReceiver.Id, out var existing);
                        preGameRecMode = existing?.LatencyMode;
                        preGameRecMs = existing?.CustomBufferMs;
                        preGameLatencyPolicy = settings.LatencyPolicy;
                        preGameAdaptiveOffsetMs = settings.AdaptiveOffsetMs;
                        settings.LatencyPolicy = "manual";
                        var options = settings.Options(activeReceiver.Id);
                        options.LatencyMode = "custom";
                        options.CustomBufferMs = 120;
                        await session.UpdateSettingsAsync(settings, "game");
                        revision++;
                        UpdateBridgeStatus();
                        journal.Add("场景", L.Z("检测到全屏游戏并稳定驻留，已切至游戏低延迟（120 ms）"));
                    }
                }
                else if (action == GameLatencyAutoAction.Exit && preGameTargetLatency is int savedLatency)
                {
                    RestoreGameLatencyInMemory();
                    await session.UpdateSettingsAsync(settings, "game");
                    revision++;
                    UpdateBridgeStatus();
                    journal.Add("场景", L.Z("已退出全屏游戏（或手动覆盖后场景结束），延迟恢复为 {0} ms", savedLatency));
                }
            }
            finally
            {
                changes.Release();
            }
        }
        catch (Exception e)
        {
            if (!closing) journal.Add("提醒", L.Z("全屏游戏低延迟切换失败"), e.Message);
        }
        finally
        {
            checkingGame = false;
        }
    }

    async void Quit()
    {
        if (closing) return;
        closing = true;
        wanted = null;
        server.Dispose();
        bridge.Dispose();
        StopLanControl();
        DisposeWebHub();
        lanPeers.Dispose();
        routes.Dispose();
        settle.Dispose();
        endpointCheck.Dispose();
        connectAnim.Dispose();
        gameWatch.Dispose();
        tracking.Dispose();
        discovery.Dispose();
        try
        {
            await changes.WaitAsync();
            try
            {
                RestoreGameLatencyInMemory();
                await session.StopAsync();
                await sync.DisposeAsync();
                await session.DisposeAsync();
                await engineFactory.DisposeAsync();
                try { await Audio(mixer.Shutdown); }
                finally { await audio.DisposeAsync(); }
            }
            finally
            {
                changes.Release();
            }
            if (ui is { HasExited: false }) ui.CloseMainWindow();
        }
        finally
        {
            tray.Visible = false;
            tray.Dispose();
            trayTrigger.Dispose();
            menu.Dispose();
            window.Dispose();
            idle.Dispose();
            playing.Dispose();
            ui?.Dispose();
            ExitThread();
        }
    }

    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, uint message, nint w, nint l);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
}

internal sealed class HotkeyWindow : Control
{
    public event Action<int>? Pressed;

    public bool SetHotkey(int slot, string key)
    {
        UnregisterHotKey(Handle, slot);
        if (key.Length == 0) return true;
        var chord = Chord.Parse(key);
        return RegisterHotKey(Handle, slot, chord.Mods | 0x4000, chord.Key);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x312 && (m.WParam == 1 || m.WParam == 2))
        {
            Pressed?.Invoke((int)m.WParam);
        }
        else
        {
            base.WndProc(ref m);
        }
    }

    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}
