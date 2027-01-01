using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AirToss.Core;

namespace AirToss;

public sealed class WebHubServerOptions
{
    public IPAddress BindAddress { get; init; } = IPAddress.Loopback;
    public int Port { get; init; }
    public X509Certificate2? Certificate { get; init; }
    public bool IsLan { get; init; }
    public Func<bool>? LanPrivateProfileCheck { get; init; }
    public IReadOnlyCollection<string>? AllowedHosts { get; init; }
    public int MaxBodyBytes { get; init; } = 16384;
    public int MaxConcurrentConnections { get; init; } = 64;
    public int MaxSsePerDevice { get; init; } = 4;
    public int MaxSseTotal { get; init; } = 24;
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan RefreshInterval { get; init; } = TimeSpan.FromSeconds(2.5);
}

public sealed class WebHubServer : IDisposable
{
    public const string SessionCookieName = "airtoss_hub";
    public const string CsrfHeaderName = "X-CSRF-Token";
    public const string DefaultContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self' data:; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";

    private const int MaxHeaderBytes = 8192;
    private const int MaxHeaderLines = 64;

    private readonly CommandDispatcher _service;
    private readonly WebHubServerOptions _options;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _connections;
    private readonly TcpListener? _listener;
    private readonly object _sseSync = new();
    private readonly Dictionary<string, int> _sseByDevice = new(StringComparer.Ordinal);
    private int _sseTotal;
    private int _disposed;

    public int Port { get; }
    public string Scheme => _options.Certificate is not null ? "https" : "http";
    public bool IsLan => _options.IsLan;
    public bool UseTls => _options.Certificate is not null;

    public WebHubServer(CommandDispatcher service, WebHubServerOptions options, Action<string>? log = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _log = log;
        _connections = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentConnections), Math.Max(1, _options.MaxConcurrentConnections));

        bool loopbackBind = IPAddress.IsLoopback(_options.BindAddress);
        if (!loopbackBind && _options.Certificate is null)
            throw new InvalidOperationException(L.Z("局域网网页中枢只允许通过 HTTPS/TLS 绑定，缺少证书，拒绝明文监听。"));
        if (_options.IsLan)
        {
            if (_options.Certificate is null)
                throw new InvalidOperationException(L.Z("局域网网页中枢必须配置 HTTPS 证书，拒绝明文回退。"));
            if (_options.LanPrivateProfileCheck is not null && !_options.LanPrivateProfileCheck())
                throw new InvalidOperationException(L.Z("当前 Windows 网络配置文件不是 Private（专用网络），拒绝启动局域网网页中枢。"));
        }

        try
        {
            _listener = new TcpListener(_options.BindAddress, _options.Port);
            _listener.Start(_options.MaxConcurrentConnections);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
            if (_options.RefreshInterval > TimeSpan.Zero) _ = RefreshLoopAsync();
        }
        catch
        {
            try { _listener?.Stop(); } catch { }
            throw;
        }
    }

    public string BaseUrl
    {
        get
        {
            string host = _options.BindAddress.AddressFamily == AddressFamily.InterNetworkV6
                ? "[" + _options.BindAddress + "]" : _options.BindAddress.ToString();
            if (IPAddress.Any.Equals(_options.BindAddress) || IPAddress.IPv6Any.Equals(_options.BindAddress)) host = "127.0.0.1";
            return $"{Scheme}://{host}:{Port}";
        }
    }

    private async Task RefreshLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_options.RefreshInterval, _stop.Token).ConfigureAwait(false);
                await _service.RefreshAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Log(L.Z("后台状态刷新失败：") + ex.GetType().Name); }
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested && _listener is not null)
        {
            TcpClient? client = null;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                if (remote is null || !RemoteAllowed(remote))
                {
                    client.Dispose();
                    continue;
                }
                if (!_connections.Wait(0))
                {
                    _ = RejectBusyAsync(client);
                    continue;
                }
                _ = HandleClientAsync(client);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException)
            {
                client?.Dispose();
                if (_stop.IsCancellationRequested) return;
            }
            catch (Exception ex)
            {
                client?.Dispose();
                Log(L.Z("接受网页连接失败：") + ex.GetType().Name);
            }
        }
    }

    private bool RemoteAllowed(IPAddress remote)
    {
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        if (!_options.IsLan) return IPAddress.IsLoopback(remote);
        if (_options.LanPrivateProfileCheck is not null)
        {
            try { if (!_options.LanPrivateProfileCheck()) return false; } catch { return false; }
        }
        return LanControlProtocol.IsPrivateV4(remote);
    }

    private static async Task RejectBusyAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                var bytes = Encoding.ASCII.GetBytes("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await client.GetStream().WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
            }
        }
        catch { }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        string remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
        try
        {
            using (client)
            using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
            {
                Stream stream = client.GetStream();
                if (UseTls)
                {
                    var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                    try
                    {
                        var sslOptions = new SslServerAuthenticationOptions
                        {
                            ServerCertificate = _options.Certificate,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                            ClientCertificateRequired = false
                        };
                        using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                        handshakeTimeout.CancelAfter(_options.ReadTimeout);
                        await ssl.AuthenticateAsServerAsync(sslOptions, handshakeTimeout.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException or ObjectDisposedException)
                    {
                        ssl.Dispose();
                        return;
                    }
                    stream = ssl;
                }

                using (stream)
                {
                    lifetime.CancelAfter(_options.ReadTimeout);
                    ParsedHttpRequest? req;
                    try
                    {
                        req = await ReadRequestAsync(stream, _options.MaxBodyBytes, lifetime.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { return; }
                    catch (IOException) { return; }

                    if (req is null) return;
                    if (req.ErrorStatus is { } errorStatus)
                    {
                        await WriteJsonErrorSafeAsync(stream, errorStatus, req.ErrorCode ?? "bad_request", req.ErrorMessage ?? L.Z("请求格式错误。"), lifetime.Token).ConfigureAwait(false);
                        return;
                    }

                    lifetime.TryReset();
                    await RouteAsync(stream, req, remoteIp, lifetime.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
        catch (Exception ex)
        {
            Log(L.Z("网页中枢请求处理异常：") + ex.GetType().Name);
        }
        finally
        {
            _connections.Release();
        }
    }

    private async Task RouteAsync(Stream stream, ParsedHttpRequest req, string remoteIp, CancellationToken ct)
    {
        HubCaller? authenticatedCaller = null;
        try
        {
            if (!IsAllowedHost(req.Headers))
            {
                await WriteJsonErrorSafeAsync(stream, 403, "host_forbidden", L.Z("Host 头不在允许范围内。"), ct).ConfigureAwait(false);
                return;
            }
            if (!IsFetchContextAllowed(req))
            {
                await WriteJsonErrorSafeAsync(stream, 403, "origin_forbidden", L.Z("Origin 或 Sec-Fetch-Site 校验失败。"), ct).ConfigureAwait(false);
                return;
            }
            if (req.Method == "OPTIONS")
            {
                await WriteJsonErrorSafeAsync(stream, 405, "method_not_allowed", L.Z("同源接口不提供跨站 CORS 预检。"), ct).ConfigureAwait(false);
                return;
            }

            string path = req.Path;
            if (req.Method == "GET")
            {
                if (path is "/" or "/index.html")
                {
                    await WriteBytesSafeAsync(stream, 200, "text/html; charset=utf-8", LoadAsset("AirToss.WebHub.index.html"), ct).ConfigureAwait(false);
                    return;
                }
                if (path == "/app.js")
                {
                    await WriteBytesSafeAsync(stream, 200, "text/javascript; charset=utf-8", LoadAsset("AirToss.WebHub.app.js"), ct).ConfigureAwait(false);
                    return;
                }
                if (path == "/styles.css")
                {
                    await WriteBytesSafeAsync(stream, 200, "text/css; charset=utf-8", LoadAsset("AirToss.WebHub.styles.css"), ct).ConfigureAwait(false);
                    return;
                }
                if (path == "/favicon.ico")
                {
                    await WriteEmptySafeAsync(stream, 204, ct).ConfigureAwait(false);
                    return;
                }
            }

            if (path == "/api/v1/health" && req.Method == "GET")
            {
                await WriteJsonSafeAsync(stream, 200, new
                {
                    status = "ok",
                    protocolVersion = WebHubProtocol.ProtocolVersion,
                    epoch = _service.ServerEpoch,
                    tls = UseTls,
                    lan = IsLan,
                    serverTime = DateTimeOffset.UtcNow
                }, ct).ConfigureAwait(false);
                return;
            }

            if (path == "/api/v1/pairing/request" && req.Method == "POST")
            {
                using var body = ParseJsonObject(req.Body);
                string? deviceName = ReadBodyString(body.RootElement, "deviceName") ?? ReadBodyString(body.RootElement, "device_name");
                var result = _service.Auth.RequestPairing(deviceName, remoteIp);
                await WriteJsonSafeAsync(stream, 200, new
                {
                    pairingId = result.PairingId,
                    code = result.Code,
                    expiresAt = result.ExpiresAt,
                    status = "pending_host_confirmation"
                }, ct).ConfigureAwait(false);
                return;
            }

            if (path == "/api/v1/pairing/confirm" && req.Method == "POST")
            {
                using var body = ParseJsonObject(req.Body);
                string pairingId = ReadBodyString(body.RootElement, "pairingId") ?? "";
                string code = ReadBodyString(body.RootElement, "code") ?? "";
                var result = _service.Auth.ConfirmPairing(pairingId, code, remoteIp);
                string cookie = BuildSessionCookie(result.RawToken, UseTls);
                _service.PublishDomainEvent("device.paired", new { deviceId = result.DeviceId });
                await WriteJsonSafeAsync(stream, 200, new
                {
                    deviceId = result.DeviceId,
                    role = result.Role,
                    csrfToken = result.CsrfToken,
                    authenticated = true
                }, ct, extraHeaders: new[] { "Set-Cookie: " + cookie }).ConfigureAwait(false);
                return;
            }

            if (!path.StartsWith("/api/v1/", StringComparison.Ordinal))
            {
                await WriteJsonErrorSafeAsync(stream, 404, "not_found", L.Z("接口或页面不存在。"), ct).ConfigureAwait(false);
                return;
            }

            string? rawCookie = ExtractCookie(req.Headers, SessionCookieName);
            var (session, authError) = _service.Auth.Authenticate(rawCookie);
            if (session is null)
            {
                string code = authError ?? "unauthenticated";
                string msg = code == "device_revoked" ? L.Z("当前设备凭据已被吊销，请重新配对。") : L.Z("尚未登录或凭据已失效，请先完成配对。");
                string? clearCookie = code == "device_revoked" ? BuildExpiredSessionCookie(UseTls) : null;
                await WriteJsonErrorSafeAsync(stream, 401, code, msg, ct, clearCookie is null ? null : new[] { "Set-Cookie: " + clearCookie }).ConfigureAwait(false);
                return;
            }

            if (req.Method is "POST" or "PUT" or "DELETE" or "PATCH")
            {
                req.Headers.TryGetValue(CsrfHeaderName, out string? csrf);
                _service.Auth.VerifyCsrf(session, csrf);
            }

            var caller = new HubCaller(session.DeviceId, session.Role, session.Name);
            authenticatedCaller = caller;

            if (path == "/api/v1/snapshot" && req.Method == "GET")
            {
                bool refresh = req.Query.TryGetValue("refresh", out var rv) && rv == "1";
                var snapshot = await _service.GetSnapshotAsync(caller, refresh, ct).ConfigureAwait(false) with
                {
                    CsrfToken = session.CsrfToken,
                    Principal = session.Principal
                };
                await WriteJsonSafeAsync(stream, 200, snapshot, ct).ConfigureAwait(false);
                return;
            }

            if (path == "/api/v1/refresh" && req.Method == "POST")
            {
                var snapshot = await _service.GetSnapshotAsync(caller, true, ct).ConfigureAwait(false) with
                {
                    CsrfToken = session.CsrfToken,
                    Principal = session.Principal
                };
                await WriteJsonSafeAsync(stream, 200, snapshot, ct).ConfigureAwait(false);
                return;
            }

            if (path == "/api/v1/commands" && req.Method == "POST")
            {
                CommandEnvelope? envelope;
                try
                {
                    envelope = JsonSerializer.Deserialize<CommandEnvelope>(req.Body, WebHubJson.Options);
                }
                catch (JsonException)
                {
                    throw new WebHubException(400, "invalid_json", L.Z("命令请求不是有效的 JSON 或字段类型不正确。"));
                }
                if (envelope is null)
                    throw new WebHubException(400, "invalid_json", L.Z("命令请求体不能为空。"));
                var response = await _service.ExecuteAsync(envelope, caller, _stop.Token).ConfigureAwait(false);
                await WriteJsonElementSafeAsync(stream, response.StatusCode, response.Body, ct).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/api/v1/jobs/", StringComparison.Ordinal))
            {
                string remainder = path["/api/v1/jobs/".Length..];
                bool isCancel = remainder.EndsWith("/cancel", StringComparison.Ordinal);
                string jobId = isCancel ? remainder[..^"/cancel".Length] : remainder;
                if (string.IsNullOrWhiteSpace(jobId) || jobId.Contains('/'))
                {
                    await WriteJsonErrorSafeAsync(stream, 404, "not_found", L.Z("接口不存在。"), ct).ConfigureAwait(false);
                    return;
                }
                if (isCancel && req.Method == "POST")
                {
                    using var doc = ParseOptionalObject(req.Body);
                    string? rid = doc is null ? null : ReadBodyString(doc.RootElement, "requestId");
                    var result = _service.CancelJob(jobId, caller, rid);
                    await WriteJsonSafeAsync(stream, result.StatusCode, new { ok = true, job = _service.GetJob(jobId), requestId = rid }, ct).ConfigureAwait(false);
                    return;
                }
                if (!isCancel && req.Method == "GET")
                {
                    var job = _service.GetJob(jobId, caller) ?? throw new WebHubException(404, "job_not_found", L.Z("任务不存在或已过期清理。"));
                    await WriteJsonSafeAsync(stream, 200, new { job }, ct).ConfigureAwait(false);
                    return;
                }
            }

            if ((path.StartsWith("/api/v1/requests/", StringComparison.Ordinal) || path.StartsWith("/api/v1/commands/", StringComparison.Ordinal)) && req.Method == "GET")
            {
                int slash = path.LastIndexOf('/');
                string requestId = path[(slash + 1)..];
                var response = _service.GetRequestStatus(requestId, caller)
                    ?? throw new WebHubException(404, "request_not_found", L.Z("未找到该 requestId 对应的命令记录（可能已过期）。"));
                await WriteJsonElementSafeAsync(stream, response.StatusCode, response.Body, ct).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/api/v1/devices/", StringComparison.Ordinal) && path.EndsWith("/revoke", StringComparison.Ordinal) && req.Method == "POST")
            {
                string prefix = "/api/v1/devices/";
                string deviceId = path[prefix.Length..^"/revoke".Length].TrimEnd('/');
                if (string.IsNullOrEmpty(deviceId) || deviceId.Contains('/'))
                    throw new WebHubException(400, "invalid_payload", L.Z("缺少有效的设备 deviceId。"));
                using var doc = ParseOptionalObject(req.Body);
                bool confirm = doc is not null && doc.RootElement.TryGetProperty("confirm", out var el) && el.ValueKind == JsonValueKind.True;
                _service.Auth.RevokeDevice(caller, deviceId, confirm);
                _service.PublishDomainEvent("device.revoked", new { deviceId });
                bool self = deviceId == session.DeviceId;
                var headers = self ? new[] { "Set-Cookie: " + BuildExpiredSessionCookie(UseTls) } : null;
                await WriteJsonSafeAsync(stream, 200, new { ok = true, deviceId, revoked = true }, ct, headers).ConfigureAwait(false);
                return;
            }

            if (path == "/api/v1/audit" && req.Method == "GET")
            {
                // 权限划分已取消：所有已配对浏览器统一为管理员，均可查看审计记录。
                await WriteJsonSafeAsync(stream, 200, new { audit = _service.Auth.Audit.Read(100) }, ct).ConfigureAwait(false);
                return;
            }

            if (path == "/api/v1/events")
            {
                if (req.Method != "GET")
                    throw new WebHubException(405, "method_not_allowed", L.Z("事件流仅支持 GET。"));
                await HandleSseAsync(stream, req, session, ct).ConfigureAwait(false);
                return;
            }

            await WriteJsonErrorSafeAsync(stream, 404, "not_found", L.Z("接口不存在或方法不匹配。"), ct).ConfigureAwait(false);
        }
        catch (WebHubException ex)
        {
            await WriteJsonSafeAsync(stream, ex.StatusCode, _service.BuildHttpErrorBody(ex, authenticatedCaller), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { }
        catch (Exception ex)
        {
            Log(L.Z("接口处理失败：") + ex.GetType().Name);
            try { await WriteJsonErrorSafeAsync(stream, 500, "internal_error", L.Z("服务器内部错误，请稍后重试。"), CancellationToken.None).ConfigureAwait(false); }
            catch { }
        }
    }

    private async Task HandleSseAsync(Stream stream, ParsedHttpRequest req, WebHubSession session, CancellationToken ct)
    {
        long after = _service.Events.LastEventId;
        string? epoch = null;
        string? cursorText = null;
        if (req.Headers.TryGetValue("Last-Event-ID", out var lastId) || req.Headers.TryGetValue("X-Last-Event-ID", out lastId))
            cursorText = lastId;
        else if (req.Query.TryGetValue("lastEventId", out var qid)) cursorText = qid;
        else if (req.Query.TryGetValue("after", out var qafter)) cursorText = qafter;

        if (cursorText is { Length: > 0 })
        {
            if (!long.TryParse(cursorText, NumberStyles.None, CultureInfo.InvariantCulture, out after) || after < 0)
                throw new WebHubException(400, "invalid_cursor", L.Z("Last-Event-ID 必须是非负整数。"));
        }
        if (req.Query.TryGetValue("epoch", out var qepoch) && qepoch.Length > 0) epoch = qepoch;

        if (!TryAcquireSse(session.DeviceId, out Action release))
        {
            await WriteJsonErrorSafeAsync(stream, 429, "too_many_subscriptions", L.Z("事件订阅数量已达上限，请关闭多余页面后重试。"), ct).ConfigureAwait(false);
            return;
        }

        WebHubSubscription? subscription = null;
        try
        {
            subscription = _service.Subscribe(after, epoch, 64);
            string head =
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: text/event-stream; charset=utf-8\r\n" +
                "Cache-Control: no-store, no-transform\r\n" +
                "Connection: keep-alive\r\n" +
                "X-Accel-Buffering: no\r\n" +
                "Content-Security-Policy: " + DefaultContentSecurityPolicy + "\r\n" +
                "X-Content-Type-Options: nosniff\r\n" +
                "Referrer-Policy: no-referrer\r\n" +
                "X-Frame-Options: DENY\r\n" +
                "Cross-Origin-Resource-Policy: same-origin\r\n" +
                "Retry-After: 2\r\n\r\n";
            await WriteRawWithTimeoutAsync(stream, Encoding.UTF8.GetBytes(head), ct).ConfigureAwait(false);
            await WriteRawWithTimeoutAsync(stream, Encoding.UTF8.GetBytes($"retry: 2000\n\n"), ct).ConfigureAwait(false);

            using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
            CancellationToken loopToken = loopCts.Token;
            while (!loopToken.IsCancellationRequested)
            {
                if (!_service.Auth.IsDeviceActive(session.DeviceId)) break;
                var item = await subscription.ReadAsync(_options.HeartbeatInterval, loopToken).ConfigureAwait(false);
                if (loopToken.IsCancellationRequested || !_service.Auth.IsDeviceActive(session.DeviceId)) break;
                if (item is null)
                {
                    await WriteRawWithTimeoutAsync(stream, Encoding.ASCII.GetBytes(": heartbeat\n\n"), loopToken).ConfigureAwait(false);
                    continue;
                }
                if (item.ResyncRequired)
                {
                    long cursor = _service.Events.LastEventId;
                    string frame = FormatSseFrame(cursor, new
                    {
                        type = "resync_required",
                        reason = item.Reason ?? "event_gap",
                        lastEventId = cursor,
                        epoch = _service.ServerEpoch
                    });
                    await WriteRawWithTimeoutAsync(stream, Encoding.UTF8.GetBytes(frame), loopToken).ConfigureAwait(false);
                    break;
                }
                if (item.Event is { } ev)
                {
                    string frame = FormatSseFrame(ev.EventId, new
                    {
                        eventId = ev.EventId,
                        type = ev.Type,
                        revision = ev.Revision,
                        sessionId = ev.SessionId,
                        occurredAt = ev.OccurredAt,
                        payload = ev.Data
                    });
                    await WriteRawWithTimeoutAsync(stream, Encoding.UTF8.GetBytes(frame), loopToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (subscription is not null)
            {
                _service.Unsubscribe(subscription);
                subscription.Dispose();
            }
            release();
        }
    }

    private static string FormatSseFrame(long eventId, object payload)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload, WebHubJson.Options);
        return $"id: {eventId.ToString(CultureInfo.InvariantCulture)}\ndata: {Encoding.UTF8.GetString(json)}\n\n";
    }

    private bool TryAcquireSse(string deviceId, out Action release)
    {
        lock (_sseSync)
        {
            int perDevice = _sseByDevice.GetValueOrDefault(deviceId);
            if (perDevice >= _options.MaxSsePerDevice || _sseTotal >= _options.MaxSseTotal)
            {
                release = static () => { };
                return false;
            }
            _sseByDevice[deviceId] = perDevice + 1;
            _sseTotal++;
            bool released = false;
            release = () =>
            {
                lock (_sseSync)
                {
                    if (released) return;
                    released = true;
                    _sseTotal = Math.Max(0, _sseTotal - 1);
                    if (_sseByDevice.TryGetValue(deviceId, out int current))
                    {
                        if (current <= 1) _sseByDevice.Remove(deviceId);
                        else _sseByDevice[deviceId] = current - 1;
                    }
                }
            };
            return true;
        }
    }

    private bool IsAllowedHost(Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue("Host", out string? hostHeader) || string.IsNullOrWhiteSpace(hostHeader))
            return false;
        if (hostHeader.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) return false;
        string hostOnly;
        int port;
        try
        {
            if (hostHeader.StartsWith('['))
            {
                int close = hostHeader.IndexOf(']');
                if (close < 0) return false;
                hostOnly = hostHeader[1..close];
                if (hostHeader.Length == close + 1) port = UseTls ? 443 : 80;
                else if (hostHeader[close + 1] == ':' && int.TryParse(hostHeader[(close + 2)..], out int p)) port = p;
                else return false;
            }
            else
            {
                int colon = hostHeader.LastIndexOf(':');
                if (colon >= 0)
                {
                    if (hostHeader.IndexOf(':') != colon) return false;
                    hostOnly = hostHeader[..colon];
                    if (!int.TryParse(hostHeader[(colon + 1)..], out port)) return false;
                }
                else { hostOnly = hostHeader; port = UseTls ? 443 : 80; }
            }
        }
        catch { return false; }

        if (port != Port) return false;
        hostOnly = hostOnly.TrimEnd('.').ToLowerInvariant();
        bool hostAllowed = !_options.IsLan && hostOnly is "127.0.0.1" or "localhost" or "::1";
        if (!hostAllowed && _options.AllowedHosts is { } extra)
            hostAllowed = extra.Any(h => h.Trim().TrimEnd('.').Trim('[', ']').Equals(hostOnly, StringComparison.OrdinalIgnoreCase));
        if (!hostAllowed && _options.BindAddress is { } bind && !IPAddress.Any.Equals(bind) && !IPAddress.IPv6Any.Equals(bind))
            hostAllowed = bind.ToString().Equals(hostOnly, StringComparison.OrdinalIgnoreCase);
        return hostAllowed;
    }

    private bool IsFetchContextAllowed(ParsedHttpRequest req)
    {
        if (req.Headers.TryGetValue("Sec-Fetch-Site", out string? fetchSite))
        {
            if (fetchSite.Equals("cross-site", StringComparison.OrdinalIgnoreCase)) return false;
            if (fetchSite.Equals("same-site", StringComparison.OrdinalIgnoreCase) &&
                req.Path.StartsWith("/api/", StringComparison.Ordinal) && req.Method != "GET") return false;
        }
        if (req.Headers.TryGetValue("Origin", out string? origin) && !string.IsNullOrWhiteSpace(origin))
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
            if (!uri.Scheme.Equals(Scheme, StringComparison.OrdinalIgnoreCase)) return false;
            string expectedOrigin = new Uri($"{Scheme}://{req.Headers["Host"]}").GetLeftPart(UriPartial.Authority);
            if (!string.Equals(uri.GetLeftPart(UriPartial.Authority), expectedOrigin, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private static string? ExtractCookie(Dictionary<string, string> headers, string name)
    {
        if (!headers.TryGetValue("Cookie", out string? raw)) return null;
        foreach (string part in raw.Split(';'))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            if (part[..eq].Trim().Equals(name, StringComparison.Ordinal)) return part[(eq + 1)..].Trim();
        }
        return null;
    }

    private static string BuildSessionCookie(string rawToken, bool secure)
    {
        string cookie = $"{SessionCookieName}={rawToken}; Path=/; HttpOnly; SameSite=Strict; Max-Age=2592000";
        return secure ? cookie + "; Secure" : cookie;
    }

    private static string BuildExpiredSessionCookie(bool secure)
    {
        string cookie = $"{SessionCookieName}=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0";
        return secure ? cookie + "; Secure" : cookie;
    }

    private static JsonDocument ParseJsonObject(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            throw new WebHubException(400, "invalid_json", L.Z("请求体不能为空且必须为 JSON 对象。"));
        try
        {
            var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                doc.Dispose();
                throw new WebHubException(400, "invalid_payload", L.Z("请求体必须为 JSON 对象。"));
            }
            return doc;
        }
        catch (JsonException)
        {
            throw new WebHubException(400, "invalid_json", L.Z("请求体不是有效的 JSON。"));
        }
    }

    private static JsonDocument? ParseOptionalObject(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        return ParseJsonObject(body);
    }

    private static string? ReadBodyString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static byte[] LoadAsset(string logicalName)
    {
        var asm = Assembly.GetExecutingAssembly();
        using Stream? stream = asm.GetManifestResourceStream(logicalName);
        if (stream is null)
            throw new InvalidOperationException(L.Z("缺少嵌入网页资源 {0}。", logicalName));
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private sealed record ParsedHttpRequest(
        string Method,
        string Path,
        Dictionary<string, string> Query,
        Dictionary<string, string> Headers,
        string Body,
        int? ErrorStatus = null,
        string? ErrorCode = null,
        string? ErrorMessage = null);

    private static async Task<ParsedHttpRequest?> ReadRequestAsync(Stream stream, int maxBodyBytes, CancellationToken ct)
    {
        byte[] buffer = new byte[MaxHeaderBytes + 1];
        int total = 0;
        int headerEnd = -1;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (read == 0) return total == 0 ? null : BadRequest("truncated_headers", L.Z("请求头不完整。"));
            total += read;
            headerEnd = FindHeaderEnd(buffer.AsSpan(0, total));
            if (headerEnd >= 0) break;
            if (total > MaxHeaderBytes)
                return new ParsedHttpRequest("", "", new(), new(), "", 431, "headers_too_large", L.Z("请求头过大。"));
        }
        if (headerEnd < 0)
            return new ParsedHttpRequest("", "", new(), new(), "", 431, "headers_too_large", L.Z("请求头过大。"));

        string text = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        string[] lines = text.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0 || lines.Length - 1 > MaxHeaderLines)
            return new ParsedHttpRequest("", "", new(), new(), "", 431, "too_many_headers", L.Z("请求头行数过多。"));

        string[] parts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal) ||
            !parts[0].All(c => c is >= 'A' and <= 'Z'))
            return BadRequest("invalid_request_line", L.Z("请求行无效。"));

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var clValues = new List<string>();
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.Length == 0) continue;
            int colon = line.IndexOf(':');
            if (colon <= 0) return BadRequest("invalid_header", L.Z("请求头格式无效。"));
            string name = line[..colon].Trim();
            string value = line[(colon + 1)..].Trim();
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Origin", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(CsrfHeaderName, StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
            {
                if (headers.ContainsKey(name)) return BadRequest("duplicate_header", L.Z("关键请求头重复。"));
            }
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) clValues.Add(value);
            else if (headers.TryGetValue(name, out var prev) && name.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                headers[name] = prev + "; " + value;
            else headers[name] = value;
        }

        int contentLength = 0;
        if (clValues.Count > 0)
        {
            var tokens = clValues.SelectMany(v => v.Split(',')).Select(t => t.Trim()).ToArray();
            if (tokens.Length == 0 || tokens.Any(t => t.Length == 0 || !t.All(c => c is >= '0' and <= '9')))
                return BadRequest("invalid_content_length", L.Z("Content-Length 无效。"));
            if (!ulong.TryParse(tokens[0], NumberStyles.None, CultureInfo.InvariantCulture, out ulong first) ||
                tokens.Skip(1).Any(t => !ulong.TryParse(t, out ulong next) || next != first))
                return BadRequest("invalid_content_length", L.Z("Content-Length 冲突。"));
            if (first > (ulong)maxBodyBytes)
                return new ParsedHttpRequest("", "", new(), new(), "", 413, "payload_too_large", L.Z("请求体超过大小上限。"));
            contentLength = (int)first;
        }
        if (headers.ContainsKey("Transfer-Encoding"))
            return BadRequest("unsupported_transfer_encoding", L.Z("不支持 Transfer-Encoding。"));

        if (parts[0] is "POST" or "PUT" or "PATCH")
        {
            if (!headers.TryGetValue("Content-Type", out var ctValue) ||
                !ctValue.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            {
                return new ParsedHttpRequest("", "", new(), new(), "", 415, "unsupported_media_type", L.Z("POST 请求必须使用 application/json。"));
            }
        }

        int bodyStart = headerEnd + 4;
        int already = total - bodyStart;
        byte[] bodyBytes = new byte[contentLength];
        if (contentLength > 0)
        {
            int offset = Math.Min(already, contentLength);
            if (offset > 0) Array.Copy(buffer, bodyStart, bodyBytes, 0, offset);
            while (offset < contentLength)
            {
                int n = await stream.ReadAsync(bodyBytes.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
                if (n == 0) return BadRequest("truncated_body", L.Z("请求体不完整。"));
                offset += n;
            }
        }

        string target = parts[1];
        if (target.Length > 2048) return BadRequest("target_too_long", L.Z("请求路径过长。"));
        string pathPart = target;
        string queryPart = "";
        int q = target.IndexOf('?');
        if (q >= 0) { pathPart = target[..q]; queryPart = target[(q + 1)..]; }

        string path;
        try { path = Uri.UnescapeDataString(pathPart); }
        catch (UriFormatException) { return BadRequest("invalid_path", L.Z("路径编码无效。")); }

        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (queryPart.Length > 0)
        {
            foreach (string pair in queryPart.Split('&', StringSplitOptions.RemoveEmptyEntries).Take(16))
            {
                int eq = pair.IndexOf('=');
                try
                {
                    if (eq > 0) query[Uri.UnescapeDataString(pair[..eq].Replace("+", " "))] = Uri.UnescapeDataString(pair[(eq + 1)..].Replace("+", " "));
                }
                catch (UriFormatException) { return BadRequest("invalid_query", L.Z("查询参数编码无效。")); }
            }
        }

        string body = contentLength > 0 ? Encoding.UTF8.GetString(bodyBytes) : "";
        return new ParsedHttpRequest(parts[0], path, query, headers, body);
    }

    private static ParsedHttpRequest BadRequest(string code, string msg) =>
        new("", "", new(), new(), "", 400, code, msg);

    private static int FindHeaderEnd(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i <= span.Length - 4; i++)
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n') return i;
        return -1;
    }

    private async Task WriteJsonSafeAsync(Stream stream, int status, object payload, CancellationToken ct, string[]? extraHeaders = null)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, WebHubJson.Options);
        await WriteBytesWithHeadersAsync(stream, status, "application/json; charset=utf-8", bytes, ct, extraHeaders).ConfigureAwait(false);
    }

    private async Task WriteJsonElementSafeAsync(Stream stream, int status, JsonElement element, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(element, WebHubJson.Options);
        await WriteBytesWithHeadersAsync(stream, status, "application/json; charset=utf-8", bytes, ct, null).ConfigureAwait(false);
    }

    private async Task WriteJsonErrorSafeAsync(Stream stream, int status, string code, string message, CancellationToken ct, string[]? extraHeaders = null)
    {
        await WriteJsonSafeAsync(stream, status, new
        {
            error = new { code, message, retryable = status is 429 or 503 or 504 },
            code,
            message
        }, ct, extraHeaders).ConfigureAwait(false);
    }

    private async Task WriteBytesSafeAsync(Stream stream, int status, string contentType, byte[] bytes, CancellationToken ct) =>
        await WriteBytesWithHeadersAsync(stream, status, contentType, bytes, ct, null).ConfigureAwait(false);

    private async Task WriteEmptySafeAsync(Stream stream, int status, CancellationToken ct) =>
        await WriteBytesWithHeadersAsync(stream, status, "application/octet-stream", [], ct, null).ConfigureAwait(false);

    private async Task WriteBytesWithHeadersAsync(Stream stream, int status, string contentType, byte[] bytes, CancellationToken ct, string[]? extraHeaders)
    {
        var head = new StringBuilder()
            .Append("HTTP/1.1 ").Append(status).Append(' ').Append(ReasonPhrase(status)).Append("\r\n")
            .Append("Content-Type: ").Append(contentType).Append("\r\n")
            .Append("Content-Length: ").Append(bytes.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n")
            .Append("Cache-Control: no-store\r\n")
            .Append("Content-Security-Policy: ").Append(DefaultContentSecurityPolicy).Append("\r\n")
            .Append("X-Content-Type-Options: nosniff\r\n")
            .Append("Referrer-Policy: no-referrer\r\n")
            .Append("X-Frame-Options: DENY\r\n")
            .Append("Cross-Origin-Resource-Policy: same-origin\r\n")
            .Append("Permissions-Policy: camera=(), microphone=(), geolocation=()\r\n")
            .Append("Connection: close\r\n");
        if (extraHeaders is not null)
            foreach (var h in extraHeaders) head.Append(h).Append("\r\n");
        head.Append("\r\n");
        byte[] headBytes = Encoding.ASCII.GetBytes(head.ToString());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        timeout.CancelAfter(_options.WriteTimeout);
        try
        {
            await stream.WriteAsync(headBytes, timeout.Token).ConfigureAwait(false);
            if (bytes.Length > 0) await stream.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task WriteRawWithTimeoutAsync(Stream stream, byte[] bytes, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        timeout.CancelAfter(_options.WriteTimeout);
        await stream.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
        await stream.FlushAsync(timeout.Token).ConfigureAwait(false);
    }

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        202 => "Accepted",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        409 => "Conflict",
        410 => "Gone",
        413 => "Payload Too Large",
        415 => "Unsupported Media Type",
        429 => "Too Many Requests",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        504 => "Gateway Timeout",
        _ => "Status"
    };

    private void Log(string message)
    {
        try { _log?.Invoke(message); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _stop.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
    }
}
