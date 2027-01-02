using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AirToss.Core;

namespace AirToss;

internal sealed class LanPeerManager : IDisposable
{
    static readonly TimeSpan DefaultStateTtl = TimeSpan.FromSeconds(15);
    static readonly TimeSpan BeaconTtl = TimeSpan.FromMinutes(2);

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };
    readonly CancellationTokenSource stop = new();
    readonly ConcurrentDictionary<string, DiscoveredBeacon> discovered = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, CachedState> remoteStates = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, Endpoint> verifiedEndpoints = new(StringComparer.OrdinalIgnoreCase);
    readonly Func<string> localDeviceId;
    readonly Func<string> localDeviceName;
    readonly Func<int> localPort;
    readonly TimeSpan stateTtl;
    readonly Func<DateTime> utcNow;
    UdpClient? udp;
    int disposed;

    readonly record struct Endpoint(string Host, int Port);
    sealed record CachedState(LanRemoteState State, DateTime FetchedUtc);
    sealed record DiscoveredBeacon(string DeviceId, string Name, string Platform, string Host, int Port, DateTime SeenUtc);
    sealed record BeaconPacket(string? Type, string? DeviceId, string? DeviceName, string? Platform, int Port);
    public sealed record PingReply(string? App, string? DeviceId, string? DeviceName, string? Platform, int Protocol);
    sealed record PairReply(string? Token, string? DeviceId, string? DeviceName, string? Platform, string? Error, int? Protocol = null);
    sealed record ErrorReply(string? Error);

    public event Action? Changed;

    public LanPeerManager(
        Func<string> localDeviceId,
        Func<string> localDeviceName,
        Func<int> localPort,
        TimeSpan? stateTtl = null,
        Func<DateTime>? utcNow = null)
    {
        this.localDeviceId = localDeviceId;
        this.localDeviceName = localDeviceName;
        this.localPort = localPort;
        this.stateTtl = stateTtl is { } ttl && ttl > TimeSpan.Zero ? ttl : DefaultStateTtl;
        this.utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public static string[] LocalIpv4Addresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                            n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && LanControlProtocol.IsPrivateV4(a.Address) && !IPAddress.IsLoopback(a.Address))
                .Select(a => a.Address.ToString())
                .Distinct()
                .ToArray();
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    public void StartBeacon()
    {
        if (udp is not null) return;
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AIRTOSS_TEST_INSTANCE")) ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WINPOD_TEST_INSTANCE")))
        {
            return;
        }
        try
        {
            udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, LanControlProtocol.BeaconPort));
            udp.EnableBroadcast = true;
            try { udp.JoinMulticastGroup(IPAddress.Parse(LanControlProtocol.MulticastAddress)); }
            catch (SocketException) { }
            _ = ListenLoopAsync();
            _ = BroadcastDiscoverAsync();
        }
        catch (SocketException)
        {
            try { udp?.Dispose(); } catch { }
            udp = null;
        }
    }

    public void StopBeacon()
    {
        try { udp?.Dispose(); } catch { }
        udp = null;
    }

    public async Task BroadcastDiscoverAsync()
    {
        if (udp is null) return;
        try
        {
            var discover = JsonSerializer.SerializeToUtf8Bytes(new { type = "discover", device_id = localDeviceId() }, JsonOptions);
            await udp.SendAsync(discover, new IPEndPoint(IPAddress.Broadcast, LanControlProtocol.BeaconPort)).ConfigureAwait(false);
            await udp.SendAsync(discover, new IPEndPoint(IPAddress.Parse(LanControlProtocol.MulticastAddress), LanControlProtocol.BeaconPort)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    async Task SendAnnounceAsync(IPEndPoint target)
    {
        if (udp is null || localPort() <= 0) return;
        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "announce",
                device_id = localDeviceId(),
                device_name = localDeviceName(),
                platform = "windows",
                port = localPort()
            }, JsonOptions);
            await udp.SendAsync(payload, target).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    async Task ListenLoopAsync()
    {
        var sock = udp;
        if (sock is null) return;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var packet = await sock.ReceiveAsync(stop.Token).ConfigureAwait(false);
                var msg = JsonSerializer.Deserialize<BeaconPacket>(packet.Buffer, JsonOptions);
                if (msg is null || string.Equals(msg.DeviceId, localDeviceId(), StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(msg.Type, "discover", StringComparison.OrdinalIgnoreCase))
                {
                    _ = SendAnnounceAsync(new IPEndPoint(packet.RemoteEndPoint.Address, LanControlProtocol.BeaconPort));
                    continue;
                }
                if (string.Equals(msg.Type, "announce", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(msg.DeviceId) &&
                    msg.Port is >= 1 and <= 65535)
                {
                    UpsertBeacon(msg.DeviceId,
                        string.IsNullOrWhiteSpace(msg.DeviceName) ? packet.RemoteEndPoint.Address.ToString() : msg.DeviceName,
                        string.IsNullOrWhiteSpace(msg.Platform) ? "unknown" : msg.Platform,
                        packet.RemoteEndPoint.Address.ToString(),
                        msg.Port,
                        utcNow());
                    Changed?.Invoke();
                }
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (Exception e) when (e is SocketException or JsonException)
            {
            }
        }
    }

    internal void RecordBeacon(string deviceId, string name, string platform, string host, int port) =>
        UpsertBeacon(deviceId, name, platform, host, port, utcNow());

    void UpsertBeacon(string deviceId, string name, string platform, string host, int port, DateTime seenUtc)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || port is < 1 or > 65535) return;
        if (!TryPrivateIpv4(host, out string normalizedHost)) return;
        discovered[deviceId.Trim()] = new DiscoveredBeacon(deviceId.Trim(), name, platform, normalizedHost, port, seenUtc);
    }

    static bool TryPrivateIpv4(string host, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(host) || !IPAddress.TryParse(host.Trim(), out var ip)) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != AddressFamily.InterNetwork || !LanControlProtocol.IsPrivateV4(ip)) return false;
        normalized = ip.ToString();
        return true;
    }

    bool TryGetFreshBeacon(string deviceId, out DiscoveredBeacon beacon)
    {
        beacon = null!;
        if (!discovered.TryGetValue(deviceId, out var b)) return false;
        var age = utcNow() - b.SeenUtc;
        if (age < TimeSpan.Zero || age >= BeaconTtl) return false;
        beacon = b;
        return true;
    }

    (string Host, int Port, bool FromBeacon) ResolveTarget(LanSavedPeer peer)
    {
        if (TryGetFreshBeacon(peer.DeviceId, out var b))
            return (b.Host, b.Port, true);
        string host = LanControlProtocol.PeerAddress(peer.Host);
        if (peer.Port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(peer.Port));
        return (host, peer.Port, false);
    }

    public LanPeerSnapshot[] BuildSnapshots(IReadOnlyList<LanSavedPeer> savedPeers)
    {
        var map = new Dictionary<string, LanPeerSnapshot>(StringComparer.OrdinalIgnoreCase);
        List<LanSavedPeer> list;
        try { list = savedPeers.Where(x => x is not null).ToList(); }
        catch { list = []; }

        foreach (var saved in list)
        {
            bool freshBeacon = TryGetFreshBeacon(saved.DeviceId, out _);
            Endpoint ep = verifiedEndpoints.TryGetValue(saved.DeviceId, out var ve)
                ? ve
                : new Endpoint(saved.Host, saved.Port);
            CachedState? cached = null;
            bool freshState = false;
            if (remoteStates.TryGetValue(saved.DeviceId, out var found))
            {
                cached = found;
                freshState = utcNow() - found.FetchedUtc < stateTtl;
            }

            if (freshState && cached is not null)
            {
                var st = cached.State;
                map[saved.DeviceId] = new LanPeerSnapshot(
                    saved.DeviceId, st.DeviceName, st.Platform, ep.Host, ep.Port,
                    true, true, IsStreaming(st), st.Status, st.CurrentReceiverId, st.CurrentReceiverName,
                    st.Volume, st.LatencyMs, st.CanConnect, st.LiveLatency, st.CanRequestConnect);
            }
            else
            {
                string status = cached is not null
                    ? (freshBeacon ? L.Z("在线（状态待刷新）") : L.Z("离线/上次已知：{0}", cached.State.Status))
                    : (freshBeacon ? L.Z("在线（点击刷新状态）") : L.Z("离线或未响应"));
                map[saved.DeviceId] = new LanPeerSnapshot(
                    saved.DeviceId, saved.Name, saved.Platform, ep.Host, ep.Port,
                    true, freshBeacon, false, status, null, null, null, 240);
            }
        }

        foreach (var b in discovered.Values)
        {
            if (!TryGetFreshBeacon(b.DeviceId, out _) || map.ContainsKey(b.DeviceId)) continue;
            map[b.DeviceId] = new LanPeerSnapshot(
                b.DeviceId, b.Name, b.Platform, b.Host, b.Port,
                false, true, false, L.Z("未配对"), null, null, null, 240);
        }

        return map.Values
            .OrderByDescending(p => p.Paired)
            .ThenByDescending(p => p.Online)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    static bool IsStreaming(LanRemoteState st) => st.Streaming || st.Active;

    static bool TryGetBoolProperty(JsonElement root, string name, out bool value)
    {
        value = false;
        if (!root.TryGetProperty(name, out var el)) return false;
        if (el.ValueKind == JsonValueKind.True) { value = true; return true; }
        if (el.ValueKind == JsonValueKind.False) { value = false; return true; }
        return false;
    }

    public async Task<LanRemoteState?> RefreshPeerAsync(LanSavedPeer peer)
    {
        string host;
        int port;
        try
        {
            var target = ResolveTarget(peer);
            host = target.Host;
            port = target.Port;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{host}:{port}/v1/state");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", peer.Token);
            using var resp = await http.SendAsync(request, stop.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    if (remoteStates.TryRemove(peer.DeviceId, out _)) Changed?.Invoke();
                }
                return null;
            }

            var text = await resp.Content.ReadAsStringAsync(stop.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var st = doc.RootElement.Deserialize<LanRemoteState>(JsonOptions);
            if (st is null || string.IsNullOrWhiteSpace(st.DeviceId) ||
                !string.Equals(st.DeviceId.Trim(), peer.DeviceId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            bool streaming = TryGetBoolProperty(doc.RootElement, "streaming", out bool sVal) ? sVal : st.Streaming || st.Active;
            bool sessionActive = TryGetBoolProperty(doc.RootElement, "session_active", out bool saVal) ? saVal : st.SessionActive || st.Active;
            st = st with
            {
                Streaming = streaming,
                SessionActive = sessionActive,
                Status = st.Status ?? "",
                Devices = st.Devices ?? [],
                DeviceName = string.IsNullOrWhiteSpace(st.DeviceName) ? peer.Name : st.DeviceName,
                Platform = string.IsNullOrWhiteSpace(st.Platform) ? peer.Platform : st.Platform
            };
            remoteStates[peer.DeviceId] = new CachedState(st, utcNow());
            verifiedEndpoints[peer.DeviceId] = new Endpoint(host, port);
            Changed?.Invoke();
            return st;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or ObjectDisposedException)
        {
            return null;
        }
    }

    public async Task<LanRemoteState?> SendPostAsync(LanSavedPeer peer, string path, object? payload = null)
    {
        string host;
        int port;
        try
        {
            var target = ResolveTarget(peer);
            host = target.Host;
            port = target.Port;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            throw new InvalidOperationException(L.Z("对方局域网地址无效，请确认对方在同一局域网内。"), e);
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{host}:{port}{path}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", peer.Token);
        if (payload is not null)
        {
            req.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
        }
        using var resp = await SendWithTimeoutMessageAsync(req).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(stop.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string? err = null;
            try { err = JsonSerializer.Deserialize<ErrorReply>(text, JsonOptions)?.Error; } catch (JsonException) { }
            if (err is { Length: > 200 }) err = err[..200];
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? L.Z("远端操作失败（HTTP {0}）。", (int)resp.StatusCode) : err);
        }
        bool acceptedAsync = resp.StatusCode == System.Net.HttpStatusCode.Accepted;
        var state = await RefreshAndVerifyAfterPostAsync(peer, path, acceptedAsync).ConfigureAwait(false);
        return state;
    }

    async Task<HttpResponseMessage> SendWithTimeoutMessageAsync(HttpRequestMessage req)
    {
        try
        {
            return await http.SendAsync(req, stop.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            throw new InvalidOperationException(L.Z("与对方通信超时或连接中断，请确认对方 AirToss 仍在运行。"));
        }
    }

    async Task<LanRemoteState?> RefreshAndVerifyAfterPostAsync(LanSavedPeer peer, string path, bool acceptedAsync = false)
    {
        var state = await RefreshPeerAsync(peer).ConfigureAwait(false);
        if (path == "/v1/handoff-release" || path == "/v1/disconnect")
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(acceptedAsync ? 12 : 3);
            while (true)
            {
                bool stillActive = state is not null && (state.Active || state.Streaming);
                if (!stillActive) break;
                if (DateTime.UtcNow >= deadline) break;
                await Task.Delay(acceptedAsync ? 400 : 250, stop.Token).ConfigureAwait(false);
                state = await RefreshPeerAsync(peer).ConfigureAwait(false);
            }
            if (path == "/v1/handoff-release" && state is null)
                throw new InvalidOperationException(L.Z("已请求释放播放，但未能确认对方状态，请稍后刷新确认。"));
            if (state is not null && (state.Active || state.Streaming))
                throw new InvalidOperationException(L.Z("对方尚未确认停止播放，请稍后刷新状态再试。"));
        }
        return state;
    }

    public async Task<PingReply?> PingAsync(string host, int port)
    {
        string validHost = LanControlProtocol.PeerAddress(host);
        if (port is < 1 or > 65535)
            throw new ArgumentException(L.Z("端口范围为 1–65535。"), nameof(port));
        try
        {
            using var resp = await http.GetAsync($"http://{validHost}:{port}/ping", stop.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var text = await resp.Content.ReadAsStringAsync(stop.Token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<PingReply>(text, JsonOptions);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or OperationCanceledException)
        {
            return null;
        }
    }

    public async Task<LanSavedPeer> PairAsync(string host, int port, string pin)
    {
        string targetHost = LanControlProtocol.PeerAddress(host);
        if (port is < 1 or > 65535)
            throw new ArgumentException(L.Z("端口范围为 1–65535，默认端口为 47892。"), nameof(port));

        var body = JsonSerializer.Serialize(new
        {
            pin = pin.Trim(),
            client_id = localDeviceId(),
            client_name = localDeviceName(),
            platform = "windows"
        }, JsonOptions);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{targetHost}:{port}/pair")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

        HttpResponseMessage resp;
        try { resp = await http.SendAsync(req, stop.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            throw new InvalidOperationException(TransportPairError(e, targetHost, port));
        }
        using (resp)
        {
            string text;
            try { text = await resp.Content.ReadAsStringAsync(stop.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException)
            {
                throw new InvalidOperationException(TransportPairError(e, targetHost, port));
            }
            return ParsePairResponse(resp, text, targetHost, port);
        }
    }

    LanSavedPeer ParsePairResponse(HttpResponseMessage resp, string text, string targetHost, int port)
    {
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(HttpPairError(resp.StatusCode, targetHost, port));
        PairReply? reply;
        try { reply = JsonSerializer.Deserialize<PairReply>(text, JsonOptions); }
        catch (JsonException)
        {
            throw new InvalidOperationException(L.Z("对方未返回有效的配对响应（非 JSON）：请确认地址和端口指向 AirToss 局域网中枢。"));
        }
        if (reply?.Protocol is { } proto && proto != LanControlProtocol.ProtocolVersion)
            throw new InvalidOperationException(L.Z("协议版本不兼容（对方 protocol={0}，当前支持 {1}），请升级或核对 AirToss 版本。", proto, LanControlProtocol.ProtocolVersion));
        if (reply is null || string.IsNullOrWhiteSpace(reply.Token))
            throw new InvalidOperationException(L.Z("配对成功但对方未返回授权令牌：可能版本不兼容，请确认对方为兼容的 AirToss（协议 v1）。"));
        if (string.IsNullOrWhiteSpace(reply.DeviceId))
            throw new InvalidOperationException(L.Z("对方返回的数据不完整（缺少设备标识）：请确认对方为兼容的 AirToss。"));
        return new LanSavedPeer(
            reply.DeviceId.Trim(),
            string.IsNullOrWhiteSpace(reply.DeviceName) ? targetHost : reply.DeviceName,
            string.IsNullOrWhiteSpace(reply.Platform) ? "unknown" : reply.Platform,
            targetHost,
            port,
            reply.Token);
    }

    static string HttpPairError(HttpStatusCode status, string host, int port)
    {
        int code = (int)status;
        return code switch
        {
            400 => L.Z("配对请求格式错误（HTTP 400）：请确认对方为兼容的 AirToss 版本后重试。"),
            401 => L.Z("对方拒绝访问（HTTP 401）：请重新配对。"),
            403 => L.Z("配对码不正确（HTTP 403）：请核对对方屏幕上显示的最新 6 位配对码后重试。"),
            404 => L.Z("对方返回错误 404：该地址可能不是 AirToss 中枢或端口错误（当前端口 {0}，默认端口 {1}）。", port, LanControlProtocol.ControlPort),
            429 => L.Z("配对失败次数过多（HTTP 429）：请 1 分钟后重试。"),
            503 => L.Z("对方正忙（HTTP 503）：对方可能正在保存配置或暂时无响应，请稍后重试。"),
            >= 400 and < 500 => L.Z("对方返回错误（HTTP {0}）：请确认对方为兼容的 AirToss 版本，并核对地址（{1}:{2}）。", code, host, port),
            >= 500 and < 600 => L.Z("对方服务内部错误（HTTP {0}）：请稍后重试或重启对方的局域网中枢。", code),
            _ => L.Z("配对失败（HTTP {0}）：请确认对方为 AirToss 局域网中枢，并核对地址（{1}:{2}）。", code, host, port)
        };
    }

    static string TransportPairError(Exception error, string host, int port)
    {
        string target = $"{host}:{port}";
        bool timeout = false;
        bool refused = false;
        bool unreachable = false;
        bool badHost = false;
        Exception? current = error;
        int guard = 0;
        while (current is not null && guard++ < 10)
        {
            if (current is OperationCanceledException or TaskCanceledException) timeout = true;
            if (current is SocketException se)
            {
                if (se.SocketErrorCode == SocketError.TimedOut) timeout = true;
                if (se.SocketErrorCode == SocketError.ConnectionRefused) refused = true;
                if (se.SocketErrorCode is SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown)
                    unreachable = true;
                if (se.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain)
                    badHost = true;
            }
            current = current.InnerException!;
        }
        if (timeout) return L.Z("连接超时（{0}）：请确认与电脑连接同一 Wi-Fi、已放行 TCP 端口，并核对 IP 地址。", target);
        if (refused) return L.Z("对方未开启局域网中枢或端口未监听（{0}）：请确认对方 AirToss 已启动并打开「局域网中枢」，端口为 {1}。", target, port);
        if (unreachable) return L.Z("无法到达对方地址（{0}）：请确认两端在同一 Wi-Fi，若开启 VPN 请确认未拦截局域网。", target);
        if (badHost) return L.Z("地址无效或无法解析（{0}）：请核对对方局域网 IPv4 地址。", target);
        return L.Z("与对方通信失败（{0}）：请确认两端连接同一 Wi-Fi，且对方局域网中控端口已在防火墙放行。", target);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { stop.Cancel(); } catch { }
        StopBeacon();
        http.Dispose();
        stop.Dispose();
    }
}
