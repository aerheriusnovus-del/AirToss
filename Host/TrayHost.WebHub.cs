using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AirToss.Core;
using AirToss.Services;
using FormsTimer = System.Windows.Forms.Timer;

namespace AirToss;

internal sealed partial class TrayHost
{
    CommandDispatcher? webHub;
    WebHubServer? webHubLoopbackServer;
    WebHubServer? webHubLanServer;
    X509Certificate2? webHubLanCertificate;
    string webHubLoopbackStatusKey = "", webHubLanStatusKey = "";
    string? webHubLoopbackStatusArg, webHubLanStatusArg;

    string FormatWebHubStatus(string key, string? arg) =>
        key.Length == 0 ? "" : arg is null ? L.Z(key) : L.Z(key, arg);
    string WebHubLoopbackStatus => FormatWebHubStatus(webHubLoopbackStatusKey, webHubLoopbackStatusArg);
    string WebHubLanStatus => FormatWebHubStatus(webHubLanStatusKey, webHubLanStatusArg);
    string? lastWebHubLanErrorKey;
    FormsTimer? webHubTimer;
    bool webHubBackgroundRefreshBusy;
    readonly object webHubPeerSync = new();
    readonly Dictionary<string, LanSavedPeer> webHubPeerSnapshot = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, AndroidSenderAdapter> webHubAndroidAdapters = new(StringComparer.OrdinalIgnoreCase);

    void InitializeWebHub()
    {
        if (webHub is not null) return;
        var credentialStore = new JsonWebHubDeviceStore(Path.Combine(AppPaths.DataDirectory, "web-hub-devices.json"));
        var audit = new WebHubAuditLog(512, Path.Combine(AppPaths.DataDirectory, "web-hub-audit.jsonl"));
        var auth = new WebHubAuthManager(store: credentialStore, audit: audit);
        webHub = new CommandDispatcher(
            new ISenderAdapter[] { new WindowsSenderAdapter(new TrayWindowsBridge(this)) },
            auth);
        SyncWebHubAndroidAdapters();
        if (settings.WebHubEnabled) StartWebHubLoopback();
        if (settings.WebHubLanEnabled) StartWebHubLan(initializing: true);
        _ = Task.Run(async () => { try { await webHub.RefreshAsync(); } catch { } });

        webHubTimer = new FormsTimer { Interval = 4000 };
        webHubTimer.Tick += (_, _) =>
        {
            SyncWebHubAndroidAdapters();
            WatchWebHubLanProfile();
            if (IsWebHubAnyRunning() && !webHubBackgroundRefreshBusy)
            {
                webHubBackgroundRefreshBusy = true;
                _ = Task.Run(async () =>
                {
                    try { await webHub.RefreshAsync(); }
                    catch { }
                    finally { webHubBackgroundRefreshBusy = false; }
                });
            }
        };
        webHubTimer.Start();
    }

    void DisposeWebHub()
    {
        webHubTimer?.Stop();
        webHubTimer?.Dispose();
        webHubTimer = null;
        try { webHubLoopbackServer?.Dispose(); } catch { }
        try { webHubLanServer?.Dispose(); } catch { }
        webHubLoopbackServer = null;
        webHubLanServer = null;
        webHubLanCertificate?.Dispose();
        webHubLanCertificate = null;
        var dispatcher = webHub;
        if (dispatcher is not null) _ = Task.Run(async () => { try { await dispatcher.DisposeAsync(); } catch { } });
    }

    bool IsWebHubAnyRunning() => webHubLoopbackServer is not null || webHubLanServer is not null;

    static bool ValidWebPort(int port) => port is >= 1 and <= 65535;

    void StartWebHubLoopback()
    {
        if (webHub is null || webHubLoopbackServer is not null) return;
        int port = ValidWebPort(settings.WebHubPort) ? settings.WebHubPort : 47910;
        try
        {
            webHubLoopbackServer = new WebHubServer(webHub, new WebHubServerOptions
            {
                BindAddress = IPAddress.Loopback,
                Port = port
            }, msg => journal.AddDiagnosticLog("网页中枢", msg));
            webHubLoopbackStatusKey = "运行中 · {0}";
            webHubLoopbackStatusArg = webHubLoopbackServer.BaseUrl;
            journal.Add("网页中枢", L.Z("本机网页中枢已启动"), L.Z("仅绑定 Loopback：{0}", webHubLoopbackServer.BaseUrl));
        }
        catch (Exception ex)
        {
            webHubLoopbackServer = null;
            webHubLoopbackStatusKey = "启动失败：{0}";
            webHubLoopbackStatusArg = ex.Message;
            journal.Add("提醒", L.Z("网页中枢未能启动"), ex.Message);
        }
    }

    void StopWebHubLoopback()
    {
        webHubLoopbackServer?.Dispose();
        webHubLoopbackServer = null;
        webHubLoopbackStatusKey = "已关闭（Loopback 未监听）";
        webHubLoopbackStatusArg = null;
    }

    void StartWebHubLan(bool initializing = false)
    {
        if (webHub is null || webHubLanServer is not null) return;
        int port = ValidWebPort(settings.WebHubLanPort) ? settings.WebHubLanPort : 47911;
        try
        {
            if (!WebHubTls.IsPrivateNetworkProfile())
                throw new InvalidOperationException(L.Z("当前 Windows 网络配置文件不是 Private（专用网络）。为保护局域网安全，LAN 网页中枢未启动。"));
            // 证书在服务存活期间必须保持可用（PFX 私钥句柄随 Dispose 释放），由 StopWebHubLan / DisposeWebHub 负责释放。
            var cert = WebHubTls.LoadConfiguredCertificate(
                settings.WebHubCertificateThumbprint,
                settings.WebHubCertificatePfxPath,
                settings.WebHubCertificatePasswordProtected);
            string[] allowedHosts = LanPeerManager.LocalIpv4Addresses().Concat(new[] { Environment.MachineName }).ToArray();
            webHubLanServer = new WebHubServer(webHub, new WebHubServerOptions
            {
                BindAddress = IPAddress.Any,
                Port = port,
                Certificate = cert,
                IsLan = true,
                AllowedHosts = allowedHosts,
                LanPrivateProfileCheck = WebHubTls.IsPrivateNetworkProfile
            }, msg => journal.AddDiagnosticLog("网页中枢", msg));
            webHubLanCertificate = cert;
            webHubLanStatusKey = "HTTPS 运行中 · 端口 {0}";
            webHubLanStatusArg = webHubLanServer.Port.ToString();
            lastWebHubLanErrorKey = null;
            journal.Add("网页中枢", L.Z("局域网 HTTPS 网页中枢已启动"), WebHubLanStatus);
        }
        catch (Exception ex)
        {
            webHubLanServer?.Dispose();
            webHubLanServer = null;
            webHubLanCertificate?.Dispose();
            webHubLanCertificate = null;
            webHubLanStatusKey = "未启动：{0}";
            webHubLanStatusArg = ex.Message;
            string key = ex.Message;
            if (!initializing && lastWebHubLanErrorKey != key)
            {
                lastWebHubLanErrorKey = key;
                journal.Add("提醒", L.Z("局域网网页中枢未启动（不会回退明文 HTTP）"), ex.Message);
            }
        }
    }

    void StopWebHubLan(string? statusKey = null)
    {
        webHubLanServer?.Dispose();
        webHubLanServer = null;
        webHubLanCertificate?.Dispose();
        webHubLanCertificate = null;
        webHubLanStatusKey = statusKey ?? "LAN 已关闭";
        webHubLanStatusArg = null;
    }

    void WatchWebHubLanProfile()
    {
        if (!settings.WebHubLanEnabled) return;
        bool isPrivate;
        try { isPrivate = WebHubTls.IsPrivateNetworkProfile(); } catch { isPrivate = false; }
        if (!isPrivate)
        {
            if (webHubLanServer is not null)
            {
                StopWebHubLan("已停止：网络配置文件不再是 Private（专用网络）");
                journal.Add("提醒", L.Z("已自动停止局域网网页中枢"), L.Z("当前 Windows 网络配置文件已变为非 Private。"));
            }
            else
            {
                webHubLanStatusKey = "已停止：当前网络不是 Private（专用网络）";
                webHubLanStatusArg = null;
            }
            return;
        }
        if (webHubLanServer is null) StartWebHubLan();
    }

    void SyncWebHubAndroidAdapters()
    {
        if (webHub is null) return;
        var saved = settings.LanSavedPeers.Where(p => string.Equals(p.Platform, "android", StringComparison.OrdinalIgnoreCase)).ToArray();
        lock (webHubPeerSync)
        {
            webHubPeerSnapshot.Clear();
            foreach (var p in saved) webHubPeerSnapshot[p.DeviceId] = p;
        }
        var keepIds = saved.Select(p => p.DeviceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in webHubAndroidAdapters.Keys.ToArray())
        {
            string deviceId = key.StartsWith("android:", StringComparison.Ordinal) ? key["android:".Length..] : key;
            if (!keepIds.Contains(deviceId)) webHubAndroidAdapters.Remove(key);
        }
        foreach (var peer in saved)
        {
            string senderId = "android:" + peer.DeviceId;
            if (!webHubAndroidAdapters.ContainsKey(senderId))
            {
                var transport = new LanPeerManagerAndroidTransport(lanPeers, () => CurrentWebHubPeer(peer.DeviceId));
                webHubAndroidAdapters[senderId] = new AndroidSenderAdapter(() => CurrentWebHubPeer(peer.DeviceId), transport);
            }
            webHub.RegisterAdapter(webHubAndroidAdapters[senderId]);
        }
        foreach (var stale in settings.LanSavedPeers.Where(p => !string.Equals(p.Platform, "android", StringComparison.OrdinalIgnoreCase)).Select(p => "android:" + p.DeviceId))
            if (webHubAndroidAdapters.TryGetValue(stale, out var old)) { webHubAndroidAdapters.Remove(stale); _ = webHub.RemoveAdapterAsync(stale); }
    }

    LanSavedPeer? CurrentWebHubPeer(string deviceId)
    {
        lock (webHubPeerSync) return webHubPeerSnapshot.GetValueOrDefault(deviceId);
    }

    WebHubPanelInfo BuildWebHubPanelInfo()
    {
        if (webHub is null)
            return new WebHubPanelInfo(settings.WebHubEnabled, false, "", L.Z("未初始化"), settings.WebHubLanEnabled, false, "",
                WebHubLanStatus.Length > 0 ? WebHubLanStatus : L.Z("LAN 未启用（需 HTTPS 证书与 Private 专用网络）"),
                settings.WebHubCertificateThumbprint, 0, 0, [], []);
        var pending = webHub.Auth.GetPendingPairings()
            .Select(p => new WebHubPendingItem(p.PairingId, p.DeviceName, p.RemoteIp, p.ExpiresAt, p.Approved)).ToArray();
        var hostCaller = new HubCaller("host-local", WebHubRoles.Admin, "本机主机");
        var devices = webHub.Auth.ListDevices(hostCaller)
            .Select(d => new WebHubDeviceItem(d.DeviceId, d.Name, d.Role, d.Revoked, d.LastActivityAt)).ToArray();
        string loopUrl = webHubLoopbackServer?.BaseUrl ?? "";
        string lanUrl = webHubLanServer is { } lan ? $"https://{FirstNonLoopbackAddress()}:{lan.Port}" : "";
        return new WebHubPanelInfo(
            settings.WebHubEnabled,
            webHubLoopbackServer is not null,
            loopUrl,
            WebHubLoopbackStatus.Length > 0 ? WebHubLoopbackStatus : L.Z("未启用（默认关闭，仅绑定 127.0.0.1）"),
            settings.WebHubLanEnabled,
            webHubLanServer is not null,
            lanUrl,
            WebHubLanStatus.Length > 0 ? WebHubLanStatus : L.Z("LAN 未启用（需 HTTPS 证书与 Private 专用网络）"),
            settings.WebHubCertificateThumbprint,
            pending.Length,
            devices.Count(d => !d.Revoked),
            pending,
            devices);
    }

    string FirstNonLoopbackAddress() =>
        LanPeerManager.LocalIpv4Addresses().FirstOrDefault() ?? "192.168.x.x";

    async Task<Reply> ExecuteWebHubCommandAsync(Command cmd)
    {
        InitializeWebHub();
        var hub = webHub!;
        switch (cmd.Action)
        {
            case "web-hub-toggle":
            {
                settings.WebHubEnabled = cmd.Value == 1;
                if (settings.WebHubEnabled) StartWebHubLoopback();
                else StopWebHubLoopback();
                PersistSettings();
                if (settings.WebHubEnabled && webHubLoopbackServer is null)
                    throw new InvalidOperationException(WebHubLoopbackStatus);
                return new();
            }
            case "web-hub-lan-toggle":
            {
                if (cmd.Value != 1)
                {
                    settings.WebHubLanEnabled = false;
                    StopWebHubLan();
                    PersistSettings();
                    return new();
                }
                settings.WebHubLanEnabled = true;
                StopWebHubLan();
                StartWebHubLan();
                if (webHubLanServer is null)
                {
                    settings.WebHubLanEnabled = false;
                    PersistSettings();
                    throw new InvalidOperationException(WebHubLanStatus);
                }
                PersistSettings();
                return new();
            }
            case "web-hub-save-cert":
            {
                string? thumbprint = cmd.Text;
                string? pfxPath = null;
                string? password = null;
                if (cmd.Text is { Length: > 0 } text && text.TrimStart().StartsWith('{'))
                {
                    using var doc = JsonDocument.Parse(text);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("thumbprint", out var t) && t.ValueKind == JsonValueKind.String) thumbprint = t.GetString();
                    if (root.TryGetProperty("pfxPath", out var p) && p.ValueKind == JsonValueKind.String) pfxPath = p.GetString();
                    if (root.TryGetProperty("password", out var pw) && pw.ValueKind == JsonValueKind.String) password = pw.GetString();
                }
                string protectedPassword = string.IsNullOrEmpty(password) ? settings.WebHubCertificatePasswordProtected : WebHubTls.ProtectPassword(password);
                using var probe = WebHubTls.LoadConfiguredCertificate(thumbprint, pfxPath, protectedPassword);
                settings.WebHubCertificateThumbprint = thumbprint ?? "";
                settings.WebHubCertificatePfxPath = pfxPath ?? "";
                settings.WebHubCertificatePasswordProtected = string.IsNullOrEmpty(pfxPath) ? "" : protectedPassword;
                PersistSettings();
                if (settings.WebHubLanEnabled) { StopWebHubLan(); StartWebHubLan(); }
                return new();
            }
            case "web-hub-open":
            {
                if (webHubLoopbackServer is null)
                {
                    settings.WebHubEnabled = true;
                    StartWebHubLoopback();
                    PersistSettings();
                }
                string url = webHubLoopbackServer?.BaseUrl
                    ?? throw new InvalidOperationException(WebHubLoopbackStatus);
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                return new();
            }
            case "web-hub-approve-pairing":
            {
                if (string.IsNullOrWhiteSpace(cmd.Id)) throw new ArgumentException(L.Z("缺少配对请求标识。"));
                hub.Auth.ApprovePairingByHost(cmd.Id, WebHubRoles.Normalize(cmd.Text));
                return new();
            }
            case "web-hub-reject-pairing":
            {
                if (string.IsNullOrWhiteSpace(cmd.Id)) throw new ArgumentException(L.Z("缺少配对请求标识。"));
                hub.Auth.RejectPairingByHost(cmd.Id);
                return new();
            }
            case "web-hub-revoke-device":
            {
                if (string.IsNullOrWhiteSpace(cmd.Id)) throw new ArgumentException(L.Z("缺少设备标识。"));
                hub.Auth.RevokeDevice(new HubCaller("host-local", WebHubRoles.Admin, "本机主机"), cmd.Id, confirmed: true);
                hub.PublishDomainEvent("device.revoked", new { deviceId = cmd.Id });
                return new();
            }
        }
        return new Reply(L.Z("未知的网页中枢命令。"));
    }

    sealed class TrayWindowsBridge(TrayHost host) : IWindowsSenderBridge
    {
        public async Task<WindowsBridgeState> ReadAsync(CancellationToken ct = default)
        {
            var snapshot = host.session.Snapshot;
            var deviceSnapshot = await RunOnUiAsync(() =>
            {
                var list = host.Devices();
                string? latencyTarget = snapshot.Receiver?.Id ?? host.settings.LastReceiverId;
                int latency = host.settings.Latency(latencyTarget ?? "");
                bool smooth = snapshot.State is PlaybackState.Streaming or PlaybackState.Standby && latencyTarget is not null && host.session.CanSmoothLatency(latency);
                return (list, smooth);
            }, ct).ConfigureAwait(false);

            StudioView? studio = null;
            try { studio = await host.ReadStudio().ConfigureAwait(false); }
            catch { studio = null; }

            var receivers = deviceSnapshot.list
                .Where(r => r.Complete)
                .Select(r => new WindowsBridgeReceiver(r.Id, r.Name, r.IsBusy, r.Complete, r.IsGroup, r.IsGroup ? r.StereoId : null))
                .ToArray();
            var channels = studio is null ? Array.Empty<WindowsBridgeAppChannel>() : studio.Apps.Select(app =>
            {
                int volume = studio.Settings.Apps.TryGetValue(app.Key, out var rule) && rule.Volume is { } v ? v : app.Volume;
                return new WindowsBridgeAppChannel(app.Key, app.Name, app.Active, volume, volume == 0);
            }).ToArray();

            string? lastError = snapshot.State == PlaybackState.Error
                ? (string.IsNullOrWhiteSpace(snapshot.Message) ? L.Z("音频会话错误") : snapshot.Message)
                : snapshot.Diagnostics?.LastFault?.Detail;
            string connectionState = snapshot.State.ToString();
            int? volume = snapshot.Receiver?.Id is { } id ? host.sync.WindowsTarget(id) : null;
            string[] identity = await RunOnUiAsync(() => new[]
            {
                string.IsNullOrWhiteSpace(host.settings.LanDeviceId) ? "windows-local" : host.settings.LanDeviceId,
                string.IsNullOrWhiteSpace(host.settings.LanDeviceName) ? Environment.MachineName : host.settings.LanDeviceName
            }, ct).ConfigureAwait(false);

            return new WindowsBridgeState(
                identity[0],
                identity[1],
                !host.closing,
                connectionState,
                snapshot.Receiver?.Id,
                snapshot.Receiver?.Name,
                snapshot.ConnectionId,
                volume,
                lastError,
                deviceSnapshot.smooth,
                studio is not null,
                receivers,
                channels);
        }

        public async Task<WindowsBridgeActionResult> ConnectAsync(string receiverId, bool forceTakeover, CancellationToken ct = default)
        {
            if (!forceTakeover)
            {
                var pre = await RunOnUiAsync(() =>
                {
                    var r = host.Devices().FirstOrDefault(d => d.Id == receiverId);
                    return (exists: r is not null && r.Complete, busy: r?.IsBusy == true && host.session.Snapshot.Receiver?.Id != receiverId, name: r?.Name ?? receiverId);
                }, ct).ConfigureAwait(false);
                if (!pre.exists) return new WindowsBridgeActionResult("receiver_not_found", L.Z("目标音箱离线、未发现或立体声成员不完整。"));
                if (pre.busy) return new WindowsBridgeActionResult("OccupiedConflict", L.Z("音箱「{0}」正在被其他设备使用，已避让。", pre.name));
            }

            var reply = await host.Dispatch(new Command("connect", receiverId, Value: forceTakeover ? 1 : 0)).ConfigureAwait(false);
            if (reply.Error is { } error) return new WindowsBridgeActionResult("connect_failed", error);
            if (!forceTakeover && await RunOnUiAsync(() => host.busyDeviceId == receiverId, ct).ConfigureAwait(false))
                return new WindowsBridgeActionResult("OccupiedConflict", L.Z("目标音箱正被占用，已自动避让（未执行强制接管）。"));
            return WindowsBridgeActionResult.Success();
        }

        public async Task<WindowsBridgeActionResult> DisconnectAsync(CancellationToken ct = default)
        {
            var reply = await host.Dispatch(new Command("stop")).ConfigureAwait(false);
            return reply.Error is null ? WindowsBridgeActionResult.Success() : new WindowsBridgeActionResult("disconnect_failed", reply.Error);
        }

        public async Task<WindowsBridgeActionResult> SetVolumeAsync(int volume, CancellationToken ct = default)
        {
            var reply = await host.Dispatch(new Command("volume", Value: volume)).ConfigureAwait(false);
            return reply.Error is null ? WindowsBridgeActionResult.Success() : new WindowsBridgeActionResult("volume_unavailable", reply.Error);
        }

        public async Task<WindowsBridgeActionResult> SetChannelVolumeAsync(string channelId, int volume, CancellationToken ct = default)
        {
            StudioView view;
            try { view = await host.ReadStudio().ConfigureAwait(false); }
            catch (Exception ex) { return new WindowsBridgeActionResult("mixer_apply_failed", ex.Message); }
            var app = view.Apps.FirstOrDefault(a => string.Equals(a.Key, channelId, StringComparison.Ordinal));
            if (app is null || !app.Active)
                return new WindowsBridgeActionResult("channel_unavailable", L.Z("混音器通道不可用（应用当前未在运行）。"));
            var prior = view.Settings.Apps.GetValueOrDefault(app.Key) ?? new MixRule("default", app.Volume, EqProfile.Flat);
            var next = prior with { Volume = Math.Clamp(volume, 0, 100) };
            var reply = await host.Dispatch(new Command("app-rule", Id: app.Key, Text: JsonSerializer.Serialize(next))).ConfigureAwait(false);
            return reply.Error is null ? WindowsBridgeActionResult.Success() : new WindowsBridgeActionResult("mixer_apply_failed", reply.Error);
        }

        private async Task<T> RunOnUiAsync<T>(Func<T> action, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var window = host.window;
                if (window.IsDisposed) throw new InvalidOperationException(L.Z("AirToss 宿主窗口已关闭。"));
                void Run()
                {
                    try { tcs.TrySetResult(action()); }
                    catch (Exception ex) { tcs.TrySetException(ex); }
                }
                if (window.InvokeRequired) window.BeginInvoke(Run);
                else Run();
                return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                throw new IOException(L.Z("无法访问 Windows 宿主界面状态。"), ex);
            }
        }
    }
}

sealed class LanPeerManagerAndroidTransport(LanPeerManager manager, Func<LanSavedPeer?> peerProvider) : IAndroidLanTransport
{
    public Task<LanRemoteState?> RefreshAsync(CancellationToken ct = default)
    {
        var peer = peerProvider();
        return peer is null ? Task.FromResult<LanRemoteState?>(null) : manager.RefreshPeerAsync(peer);
    }

    public async Task<LanRemoteState?> PostAsync(string path, object? body, CancellationToken ct = default)
    {
        var peer = peerProvider() ?? throw new WebHubException(409, "sender_offline", L.Z("安卓设备已取消配对。"), true);
        try
        {
            return await manager.SendPostAsync(peer, path, body).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("占用", StringComparison.Ordinal) || ex.Message.Contains("使用", StringComparison.Ordinal) ||
            ex.Message.Contains("occupied", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("in use", StringComparison.OrdinalIgnoreCase))
        {
            throw new WebHubException(409, "OccupiedConflict", ex.Message, false);
        }
        catch (InvalidOperationException ex)
        {
            throw new WebHubException(409, "peer_command_failed", ex.Message, true);
        }
    }
}
