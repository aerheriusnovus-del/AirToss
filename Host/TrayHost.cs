using System.Text.Json;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using WinPod.Services;
using WinPod.Core;
using FormsTimer = System.Windows.Forms.Timer;

namespace WinPod;

internal sealed class TrayHost : ApplicationContext
{
    readonly HotkeyWindow window = new();
    readonly NotifyIcon tray = new();
    readonly Icon idle = new(Path.Combine(AppContext.BaseDirectory,"TrayIdle.ico"));
    readonly Icon playing = new(Path.Combine(AppContext.BaseDirectory,"TrayActive.ico"));
    readonly WindowsDiscovery discovery = new();
    readonly AudioService audio = new();
    readonly Journal journal = new();
    readonly SettingsStore store = new(Path.Combine(AppPaths.DataDirectory,"config.json"));
    readonly SessionController session;
    readonly WarmEngineFactory engineFactory;
    readonly WindowsVolumeSync sync;
    readonly CommandServer server;
    readonly RouteWatch routes;
    readonly StudioMixer mixer = new();
    readonly FormsTimer tracking = new() {Interval=1500};
    bool trackingBusy;
    string? lastTrackingError;
    readonly FormsTimer settle = new() {Interval = 300};
    readonly FormsTimer endpointCheck = new() {Interval = 1000};
    readonly FormsTimer connectAnim = new() {Interval = 220};
    readonly FormsTimer gameWatch = new() {Interval = 2500};
    readonly SemaphoreSlim changes = new(1);
    readonly TrayMenu menu;
    readonly ContextMenuStrip trayTrigger = new();
    AppSettings settings;
    IReadOnlyList<Receiver> found = [];
    string? wanted, source, pinName, lastOwnReceiverId, busyDeviceId, busyDeviceName;
    string? preGameReceiverId, preGameRecMode;
    int? preGameRecMs, preGameTargetLatency;
    bool preGameHadRecEntry, connectAnimPhase, checkingGame;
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
        if (!File.Exists(Path.Combine(AppPaths.DataDirectory,"config.json")))
        {
            settings.SyncWindowsVolume = true;
            settings.ForceReconnect = true;
        }
        settings.WindowsMasterVolume = settings.SyncWindowsVolume = settings.MuteWhileStreaming = true;
        settings.CaptureMode = "loopback";
        hotkey = settings.Extra?.GetValueOrDefault("shortcut").ValueKind == System.Text.Json.JsonValueKind.String
            ? settings.Extra["shortcut"].GetString() ?? "H" : "H";
        windowHotkey = settings.Extra?.GetValueOrDefault("windowShortcut").ValueKind == JsonValueKind.String
            ? settings.Extra["windowShortcut"].GetString() ?? "" : "3:87";
        hotkeyReady = window.SetHotkey(1,hotkey);
        windowHotkeyReady = window.SetHotkey(2,windowHotkey);
        window.Pressed += id => {
            if(id==1) { lastHotkeyUtc = DateTime.UtcNow; Run(new("toggle")); }
            else OpenWindow();
        };
        connectAnim.Tick += (_, _) => {
            connectAnimPhase = !connectAnimPhase;
            tray.Icon = connectAnimPhase ? playing : idle;
        };
        gameWatch.Tick += (_, _) => _ = CheckGameModeAsync();
        var profile=Path.Combine(AppPaths.DataDirectory,"engine-profile");
        var legacy=Path.Combine(profile,"AirFlash","native-credentials");
        var current=Path.Combine(profile,"WinPod","native-credentials");
        if(Directory.Exists(legacy)){
            Directory.CreateDirectory(current);
            foreach(var file in Directory.EnumerateFiles(legacy)){
                var target=Path.Combine(current,Path.GetFileName(file));
                if(!File.Exists(target))File.Copy(file,target);
            }
        }
        try{Audio(mixer.Recover).GetAwaiter().GetResult();}
        catch(Exception e){journal.Add("提醒","上次的默认输出未能恢复",e.Message);}
        try{audio.RecoverIfNeededAsync().GetAwaiter().GetResult();}
        catch(Exception e){journal.Add("提醒","上次的音量恢复遇到问题",e.Message);}
        tracking.Tick+=async (_,_)=>{
            if(trackingBusy||closing||mixerGate.CurrentCount==0)return;trackingBusy=true;
            try{await Audio(mixer.Track);lastTrackingError=null;}
            catch(Exception e){if(lastTrackingError!=e.Message)journal.Add("提醒","程序音频路由需要检查",e.Message);lastTrackingError=e.Message;}
            finally{trackingBusy=false;}
        };
        tracking.Enabled=mixer.NeedsTracking;
        engineFactory = new WarmEngineFactory(Path.Combine(AppContext.BaseDirectory,"winpod-engine.exe"), environment:
            new Dictionary<string,string>{{"APPDATA",Path.Combine(AppPaths.DataDirectory,"engine-profile")}});
        AppPaths.Diagnostic = detail => {
            if(detail.Contains("failed",StringComparison.OrdinalIgnoreCase) || detail.Contains("deferred",StringComparison.OrdinalIgnoreCase))
                Post(()=>journal.Add("提醒","Windows 音量设备需要重新确认",detail));
        };
        session = new(engineFactory,audio,timing: SessionTiming.Default with {Retry = TimeSpan.FromMilliseconds(350)});
        sync = new(audio,(id,value) => session.SetDeviceVolumeAsync(id,value,100,true));
        menu = new(() => Snapshot(false), Run, OpenWindow, () => OpenWindow(true), Quit);
        sync.TargetChanged += () => Post(() => { revision++; menu.RefreshIfVisible(); });
        session.Ended += state => Post(async ()=>{await changes.WaitAsync();try{if(ReferenceEquals(state,session.Snapshot)){RestoreGameLatencyInMemory();gameWatch.Stop();await Audio(mixer.Disconnect);}}catch(Exception e){journal.Add("提醒","无法恢复电脑输出",e.Message);}finally{changes.Release();}});
        session.Changed += state => Post(() => Observe(state));
        discovery.Changed += list => Post(() => Catalog(list));
        discovery.Failed += message => Post(() => journal.Add("提醒","暂时无法发现音箱",message));
        audio.EndpointsChanged += () => Post(() => {if(session.Snapshot.IsActive) CheckEndpoint();});
        settle.Tick += (_,_) => { settle.Stop(); CheckRoute(); };
        endpointCheck.Tick += (_,_) => CheckEndpoint();
        routes = new(() => Post(() => {settle.Stop(); settle.Start();}));
        trayTrigger.Opening += (_, e) => {
            e.Cancel = true;
            var anchor = Cursor.Position;
            Post(() => menu.ShowAt(anchor));
        };
        tray.Icon = idle; tray.Text = "WinPod · 未连接"; tray.ContextMenuStrip = trayTrigger; tray.Visible = true;
        tray.MouseClick += (_,e) => {if(e.Button == MouseButtons.Left) OpenWindow();};
        server = new(Dispatch,()=>Post(Quit));
        journal.Add("就绪","WinPod 已就绪", "关闭主窗口后仍可通过托盘或快捷键连接。");
        if (!hotkeyReady) journal.Add("提醒","全局快捷键被占用","可在连接设置中更换组合键。");
        if(mixer.LoadWarning is {} msg)journal.Add("提醒","混音配置已恢复",msg);
        if (store.LoadWarning is { } warning) journal.Add("提醒","已加载默认设置",warning);
        engineFactory.WarmUp();
        discovery.Start();
        if (!silent) OpenWindow();
    }

    // The host owns session state. Every input, including IPC, arrives on its message loop.
    void Post(Action action)
    {
        if (closing || window.IsDisposed) return;
        try {window.BeginInvoke((Action)(() => {if (!closing) action();}));}
        catch(InvalidOperationException) when (closing || window.IsDisposed) {}
    }
    Task<Reply> Dispatch(Command command)
    {
        var completion = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (closing) return Task.FromResult(new Reply("WinPod 正在退出"));
        Post(async () => completion.TrySetResult(await Execute(command)));
        return completion.Task;
    }
    async void Run(Command command)
    {
        var reply = await Execute(command);
        if (reply.Error != null)
        {
            tray.ShowBalloonTip(2500,"WinPod",reply.Error,ToolTipIcon.Info);
            if (command.Action == "toggle" && Devices().Count == 0) OpenWindow();
        }
    }
    List<Receiver> Devices() => found.Concat(settings.ManualReceivers.Select(m=>new Receiver(m.Id,m.Name,m.Host,m.Port){IsManual=true}))
        .DistinctBy(r=>r.Id).OrderBy(r=>r.Name).ToList();
    void Catalog(IReadOnlyList<Receiver> list)
    {
        if (found.Select(r=>(r.Id,r.TransportKey,r.Name,r.Model,r.IsBusy)).SequenceEqual(list.Select(r=>(r.Id,r.TransportKey,r.Name,r.Model,r.IsBusy)))) return;
        found = list; revision++;
        if (list.FirstOrDefault(r=>r.Id==settings.LastReceiverId) is {} last && RememberReceiver(last))
        {
            try { PersistSettings(); }
            catch (Exception e) when(e is IOException or UnauthorizedAccessException)
            { journal.Add("提醒","暂时无法保存音箱的展示信息",e.Message); }
        }
        if(wanted != null && settings.ForceReconnect && list.FirstOrDefault(r=>r.Id==wanted && r.Complete) is { } match &&
            session.Snapshot.Receiver is { } previous && match.TransportKey != previous.TransportKey)
            Run(new("recover",match.Id,Text:"设备公布了新的局域网地址"));
    }
    async void Observe(SessionSnapshot state)
    {
        if(closing) return;
        journal.Observe(state);
        if(!ReferenceEquals(session.Snapshot,state)) return;
        try
        {
            if(trayState != state.State)
            {
                trayState = state.State;
                bool animating = state.State is PlaybackState.Connecting or PlaybackState.Pairing;
                if (animating)
                {
                    if (!connectAnim.Enabled) { connectAnimPhase = true; tray.Icon = playing; connectAnim.Start(); }
                }
                else
                {
                    connectAnim.Stop();
                    tray.Icon = state.IsActive ? playing : idle;
                }
                tray.Text = "WinPod · " + Journal.Label(state.State);
                bool recentHotkey = (DateTime.UtcNow - lastHotkeyUtc).TotalSeconds < 15;
                if (state.State == PlaybackState.Streaming)
                {
                    busyDeviceId = busyDeviceName = null;
                    if (recentHotkey)
                    {
                        NotifyHotkey($"已连接到 {state.Receiver?.Name ?? "HomePod"}");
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
                        journal.Add("避让", $"{busyReceiver.Name} 正在被其他设备使用", "音箱回传正在播放，已自动避让。");
                        if (recentHotkey) NotifyHotkey($"{busyReceiver.Name} 正被其他设备播放，已自动避让");
                        else tray.ShowBalloonTip(3000, "WinPod", $"{busyReceiver.Name} 正被其他设备播放，已自动避让", ToolTipIcon.Info);
                    }
                    else if (recentHotkey)
                    {
                        NotifyHotkey($"连接失败：{state.Message}", ToolTipIcon.Warning);
                    }
                    lastHotkeyUtc = default;
                }
                menu.RefreshIfVisible();
            }
            gameWatch.Enabled = settings.AutoGameLatency && state.IsActive;
            endpointCheck.Enabled = state.IsActive;
            revision++;
            await sync.UpdateAsync(state,true,state.CaptureEndpointId,true);
        }
        catch(Exception e) { if(!closing) journal.Add("异常","音量监听遇到问题",e.Message); }
    }
    async void CheckEndpoint()
    {
        if(checking || closing || wanted == null || !session.Snapshot.IsActive) return;
        checking = true;
        try
        {
            var snapshot = session.Snapshot;
            var current = mixer.CaptureOutput;
            if(current != null && snapshot.CaptureEndpointId != current && ReferenceEquals(session.Snapshot.Receiver,snapshot.Receiver) && wanted != null)
                await Execute(new("endpoint",wanted,Text:"Windows 默认输出已变化，采集和音量键一起切换"));
        }
        catch(Exception e) {if(!closing) journal.Add("提醒","无法读取当前输出设备",e.Message);}
        finally {checking=false;}
    }
    void CheckRoute()
    {
        var state = session.Snapshot;
        if(!settings.ForceReconnect || wanted == null || state.Receiver == null || state.State == PlaybackState.Pairing) return;
        var next = RouteWatch.Source(state.Receiver.Address);
        if(next == source && state.IsActive) return;
        var changed = next != source;
        source = next;
        if(next != null && (changed || state.Diagnostics?.LastFault?.Retryable == true))
            Run(new("recover",wanted,Text:"到音箱的网络路径已恢复或发生变化"));
    }
    bool RememberReceiver(Receiver receiver)
    {
        string? model=receiver.Model.Length>0?receiver.Model:receiver.Id==settings.LastReceiverId?settings.LastReceiverModel:null;
        if(settings.LastReceiverId==receiver.Id && settings.LastReceiverName==receiver.Name && settings.LastReceiverModel==model)return false;
        settings.LastReceiverId=receiver.Id;
        settings.LastReceiverName=receiver.Name;
        settings.LastReceiverModel=model;
        return true;
    }
    Panel Snapshot(bool details)
    {
        var s = session.Snapshot;
        var id = s.Receiver?.Id;
        var devices=Devices().Select(r=>new Device(r.Id,r.Name,settings.Latency(r.Id),r.Model.Length==0 && r.Id==settings.LastReceiverId?settings.LastReceiverModel??"":r.Model, r.IsBusy && !(s.IsActive && s.Receiver?.Id == r.Id))).ToArray();
        var last=settings.LastReceiverId is {} lastId && settings.LastReceiverName is {} name
            ? new Device(lastId,name,settings.Latency(lastId),settings.LastReceiverModel??"") : null;
        return new(Journal.Label(s.State),s.IsActive,id,settings.LastReceiverId,devices,
            settings.Latency(id ?? settings.LastReceiverId ?? ""),id == null ? null : sync.WindowsTarget(id),
            id != null && sync.CanToggleMute(id),hotkey,hotkeyReady,settings.ForceReconnect,settings.StandbyEnabled,
            settings.StreamSampleRate,pinName,details ? journal.Events() : journal.Latest(),details ? journal.Samples() : [],revision+journal.Revision,windowHotkey,windowHotkeyReady,last,
            settings.HotkeyToastEnabled,settings.AvoidBusySpeaker,settings.AutoGameLatency,busyDeviceId,busyDeviceName);
    }
    readonly SemaphoreSlim mixerGate=new(1);
    Task<StudioView>? studioRead;
    async Task<T> Mix<T>(Func<T> operation){
        await mixerGate.WaitAsync().ConfigureAwait(false);
        try{return await Task.Run(operation).ConfigureAwait(false);}
        finally{mixerGate.Release();}
    }
    Task Audio(Action operation)=>Mix(()=>{operation();return true;});
    Task<StudioView> ReadStudio(){
        if(studioRead is not {IsCompleted:false})studioRead=Mix(mixer.View);
        return studioRead;
    }
    async Task<Reply> Execute(Command cmd)
    {
        if(closing) return new("WinPod 正在退出");
        try
        {
            if(cmd.Action == "studio") return new(Studio:await ReadStudio());
            if(cmd.Action == "state") return new(State:Snapshot(cmd.Value == 1));
            if(cmd.Action == "open"){OpenWindow();return new();}
            if(cmd.Action == "exit") return new();
            if(cmd.Action == "pin"){pendingPin?.TrySetResult(cmd.Text); return new();}
            if(cmd.Action == "mark"){journal.Add("标记","听到卡顿","对照前后十秒的采集与网络反馈趋势。"); return new();}
            if(cmd.Action is "mute" or "volume")
            {
                var id = session.Snapshot.Receiver?.Id;
                if(id == null || sync.WindowsTarget(id) == null) throw new InvalidOperationException("连接音箱并等候首次音量确认后即可调节。");
                if(cmd.Action == "mute") await sync.ToggleMuteAsync(id);
                else await sync.SetUserVolumeAsync(id,Math.Clamp(cmd.Value,0,100));
                return new();
            }
            await changes.WaitAsync();
            try {await Change(cmd);}
            finally {changes.Release();}
            return new();
        }
        catch(Exception e) {journal.Add("异常","操作未完成",e.Message); return new(e.Message);}
    }
    async Task Change(Command cmd)
    {
        var state = session.Snapshot;
        switch(cmd.Action)
        {
            case "toggle" when state.IsActive || wanted != null && state.State == PlaybackState.Connecting:
            case "stop":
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
                await session.StopAsync();
                await sync.UpdateAsync(session.Snapshot,true,null,true);
                await Audio(mixer.Disconnect);
                if (wasHotkeyDisconnect)
                {
                    NotifyHotkey($"已断开 {disconnectedName ?? "HomePod"}");
                    lastHotkeyUtc = default;
                }
                break;
            case "dismiss-busy":
                busyDeviceId = busyDeviceName = null;
                break;
            case "connect": case "toggle": case "pair": case "recover": case "endpoint":
                bool recovery = cmd.Action is "recover" or "endpoint";
                if(recovery && (wanted != cmd.Id || cmd.Action == "recover" && !settings.ForceReconnect)) return;
                var devices = Devices();
                var id = cmd.Id ?? settings.LastReceiverId;
                var receiver = devices.FirstOrDefault(r=>r.Id == id) ?? (recovery ? state.Receiver : null);
                if(receiver == null && id == null && devices.Count == 1) receiver = devices[0];
                if(receiver == null) throw new InvalidOperationException("请在主窗口选择在线的音箱，或手动添加地址。");
                bool forceTakeover = cmd.Value == 1 || recovery || !settings.AvoidBusySpeaker;
                bool skipMdnsBusy = forceTakeover || (receiver.Id == lastOwnReceiverId && (DateTime.UtcNow - lastOwnDisconnectUtc).TotalSeconds < 20);
                if (cmd.Action != "pair" && !skipMdnsBusy && receiver.IsBusy)
                {
                    busyDeviceId = receiver.Id;
                    busyDeviceName = receiver.Name;
                    journal.Add("避让", $"{receiver.Name} 正在被其他设备使用", "已自动避让，如需接管可在主窗口确认。");
                    if (cmd.Action == "toggle")
                    {
                        NotifyHotkey($"{receiver.Name} 正被其他设备播放，已自动避让");
                        lastHotkeyUtc = default;
                    }
                    break;
                }
                busyDeviceId = busyDeviceName = null;
                bool wasHotkeyConnect = cmd.Action == "toggle" && (DateTime.UtcNow - lastHotkeyUtc).TotalSeconds < 2;
                if (!connectAnim.Enabled) { connectAnimPhase = true; tray.Icon = playing; connectAnim.Start(); }
                if (wasHotkeyConnect) NotifyHotkey($"正在连接 {receiver.Name}…");
                if(recovery) journal.Add("恢复",cmd.Text!);
                await audio.RecoverIfNeededAsync();
                await Audio(() => mixer.Connect(trackImmediately: false));
                bool captureChanged = settings.CaptureMode != "endpoint" || settings.CaptureEndpoint != mixer.CaptureOutput;
                settings.CaptureMode="endpoint";
                settings.CaptureEndpoint=mixer.CaptureOutput;
                wanted = receiver.Id;
                source = RouteWatch.Source(receiver.Address);
                try {if(cmd.Action == "pair") await session.PairAsync(receiver,settings,AskPin);
                else await session.StartAsync(receiver,settings,forceTakeover);}
                catch{connectAnim.Stop();tray.Icon=idle;wanted=null;await Audio(mixer.Disconnect);throw;}
                if (mixer.NeedsTracking) _ = TrackAfterConnectAsync();
                if (RememberReceiver(receiver) || captureChanged) PersistSettings();
                break;
            case "manual":
                if (!IPAddress.TryParse(cmd.Text,out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || cmd.Value is <1 or >65535) throw new ArgumentException("请输入有效的音箱 IPv4 地址和端口。");
                string manualId = $"manual:{address}:{cmd.Value}";
                if(!settings.ManualReceivers.Any(r=>r.Id==manualId))
                    settings.ManualReceivers.Add(new(manualId,cmd.Id?.Trim() is {Length:>0} label ? label : "手动音箱",address.ToString(),cmd.Value));
                PersistSettings(); break;
            case "forget":
                var item = settings.ManualReceivers.FirstOrDefault(m=>m.Id==cmd.Id);
                if(item != null){settings.ManualReceivers.Remove(item);PersistSettings();} break;
            case "latency":
                if(cmd.Value is <0 or >2000) throw new ArgumentException("目标延迟范围为 0–2000 ms。");
                ClearGameLatencyOverride();
                var targetId = cmd.Id ?? state.Receiver?.Id ?? settings.LastReceiverId;
                settings.LatencyMode="custom"; settings.CustomBufferMs=cmd.Value;
                if(targetId != null){var options=settings.Options(targetId);options.LatencyMode="custom"; options.CustomBufferMs=cmd.Value;}
                PersistSettings();
                if(state.IsActive) await session.UpdateSettingsAsync(settings);
                journal.Add("设置",$"目标延迟已设为 {cmd.Value} ms","实际出声延迟需通过声学测量。"); break;
            case "options":
                if(cmd.Text is not ("44100" or "48000")) throw new ArgumentException("采样率无效。");
                settings.StreamSampleRate=cmd.Text;
                settings.ForceReconnect=(cmd.Value & 1)!=0; settings.StandbyEnabled=(cmd.Value & 2)!=0;
                if ((cmd.Value & 256) != 0)
                {
                    settings.HotkeyToastEnabled = (cmd.Value & 4) != 0;
                    settings.AvoidBusySpeaker = (cmd.Value & 8) != 0;
                    settings.AutoGameLatency = (cmd.Value & 16) != 0;
                }
                if (!settings.AutoGameLatency && preGameReceiverId != null)
                {
                    RestoreGameLatencyInMemory();
                }
                gameWatch.Enabled = settings.AutoGameLatency && session.Snapshot.IsActive;
                PersistSettings();
                if(session.Snapshot.IsActive) await session.UpdateSettingsAsync(settings);
                break;
            case "route-options":
                await Audio(()=>mixer.Configure(cmd.Id??"",cmd.Text??""));break;
            case "app-rule":
                var rule=JsonSerializer.Deserialize<MixRule>(cmd.Text??"")??throw new ArgumentException("缺少应用规则。");
                await Audio(()=>mixer.SetRule(cmd.Id??"",rule));tracking.Enabled=mixer.NeedsTracking;break;
            case "hotkey":
                var key=cmd.Text??"";
                bool show=cmd.Id=="window";
                int slot=show?2:1;
                string prior=show?windowHotkey:hotkey;
                if(key.Length!=0)Chord.Parse(key);
                if(!window.SetHotkey(slot,key)){
                    bool restored=window.SetHotkey(slot,prior);
                    if(show)windowHotkeyReady=restored;else hotkeyReady=restored;
                    throw new InvalidOperationException("这个组合键已被占用，请换一组。");
                }
                if(show){windowHotkey=key;windowHotkeyReady=true;}else{hotkey=key;hotkeyReady=true;}
                settings.Extra??=new();settings.Extra[show?"windowShortcut":"shortcut"]=JsonSerializer.SerializeToElement(key);
                PersistSettings();break;
            default: throw new ArgumentException("未知操作。");
        }
        revision++;
    }
    async Task<string?> AskPin(Receiver receiver,CancellationToken token)
    {
        var ask=new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(()=> {if(!token.IsCancellationRequested){pendingPin=ask;pinName=receiver.Name;revision++;OpenWindow();}});
        try {return await ask.Task.WaitAsync(token);}
        finally {Post(()=>{if(pendingPin==ask){pendingPin=null;pinName=null;revision++;}});}
    }

    bool openedWindow;
    void OpenWindow() => OpenWindow(false);
    void OpenWindow(bool settingsPage)
    {
        try
        {
            if(ui is { HasExited:false })
            {
                ui.Refresh();
                var handle=ui.MainWindowHandle;
                if(handle!=IntPtr.Zero){if(IsIconic(handle)) ShowWindow(handle,9);if(settingsPage) PostMessage(handle,Wire.ShowSettingsMessage,0,0);SetForegroundWindow(handle);}
                return;
            }
            ui?.Dispose();
            ui=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"UI","WinPod.Window.exe")){UseShellExecute=false,Arguments=(settingsPage?"--settings ":"")+(openedWindow?"--warm":"")});
            openedWindow |= ui != null;
        }
        catch(Exception e){journal.Add("异常","主窗口无法打开",e.Message);tray.ShowBalloonTip(4000,"WinPod",e.Message,ToolTipIcon.Error);}
    }
    async Task TrackAfterConnectAsync()
    {
        try { await Audio(mixer.Track); }
        catch (Exception e) { Post(() => journal.Add("提醒", "程序音频路由需要检查", e.Message)); }
    }

    void NotifyHotkey(string text, ToolTipIcon icon = ToolTipIcon.Info)
    {
        if (settings.HotkeyToastEnabled)
        {
            tray.ShowBalloonTip(2200, "WinPod", text, icon);
        }
    }

    void ClearGameLatencyOverride()
    {
        preGameReceiverId = preGameRecMode = null;
        preGameRecMs = preGameTargetLatency = null;
        preGameHadRecEntry = false;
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
        ClearGameLatencyOverride();
    }

    void PersistSettings()
    {
        if (preGameReceiverId is null)
        {
            store.Save(settings);
            return;
        }
        var persisted = settings.Clone();
        if (!preGameHadRecEntry) persisted.Receivers.Remove(preGameReceiverId);
        else if (persisted.Receivers.TryGetValue(preGameReceiverId, out var ro))
        {
            ro.LatencyMode = preGameRecMode;
            ro.CustomBufferMs = preGameRecMs;
        }
        store.Save(persisted);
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
                if (inFullscreenGame && preGameReceiverId == null && session.Snapshot.Receiver is { } activeReceiver)
                {
                    int current = settings.Latency(activeReceiver.Id);
                    if (current > 120)
                    {
                        preGameReceiverId = activeReceiver.Id;
                        preGameTargetLatency = current;
                        preGameHadRecEntry = settings.Receivers.TryGetValue(activeReceiver.Id, out var existing);
                        preGameRecMode = existing?.LatencyMode;
                        preGameRecMs = existing?.CustomBufferMs;
                        var options = settings.Options(activeReceiver.Id);
                        options.LatencyMode = "custom";
                        options.CustomBufferMs = 120;
                        await session.UpdateSettingsAsync(settings);
                        revision++;
                        journal.Add("场景", "检测到全屏游戏，已切至游戏模式（120 ms）");
                    }
                }
                else if (!inFullscreenGame && preGameTargetLatency is int savedLatency && preGameReceiverId != null)
                {
                    RestoreGameLatencyInMemory();
                    await session.UpdateSettingsAsync(settings);
                    revision++;
                    journal.Add("场景", $"已退出全屏游戏，延迟恢复为 {savedLatency} ms");
                }
            }
            finally { changes.Release(); }
        }
        catch (Exception e) { if (!closing) journal.Add("提醒", "全屏游戏低延迟切换失败", e.Message); }
        finally { checkingGame = false; }
    }

    async void Quit()
    {
        if(closing)return;closing=true;wanted=null;
        server.Dispose(); routes.Dispose(); settle.Dispose();endpointCheck.Dispose();connectAnim.Dispose();gameWatch.Dispose();tracking.Dispose();discovery.Dispose();
        try
        {
            await changes.WaitAsync();
            try{RestoreGameLatencyInMemory();await session.StopAsync();await sync.DisposeAsync();await session.DisposeAsync();await engineFactory.DisposeAsync();try{await Audio(mixer.Shutdown);}finally{await audio.DisposeAsync();}}
            finally{changes.Release();}
            if(ui is {HasExited:false}) ui.CloseMainWindow();
        }
        finally{tray.Visible=false;tray.Dispose();trayTrigger.Dispose();menu.Dispose();window.Dispose();idle.Dispose();playing.Dispose();ui?.Dispose();ExitThread();}
    }
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd,uint message,nint w,nint l);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd,int command);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
}

internal sealed class HotkeyWindow : Control
{
    public event Action<int>? Pressed;
    public bool SetHotkey(int slot,string key)
    {
        UnregisterHotKey(Handle,slot);
        if(key.Length==0)return true;
        var chord=Chord.Parse(key);
        return RegisterHotKey(Handle,slot,chord.Mods|0x4000,chord.Key);
    }
    protected override void WndProc(ref Message m)
    {if(m.Msg==0x312 && (m.WParam==1 || m.WParam==2)) Pressed?.Invoke((int)m.WParam); else base.WndProc(ref m);}
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd,int id,uint modifiers,uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd,int id);
}
