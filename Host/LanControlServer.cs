using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AirToss.Core;

namespace AirToss;

internal interface ILanControlHandler
{
    LanRemoteState GetState();
    string DeviceId { get; }
    string DeviceName { get; }
    string Platform { get; }
    string ExpectedPin { get; }
    IReadOnlyList<LanPairedClient> GetPairedClients();
    LanPairedClient AddPairedClient(LanPairedClient client);
    Task<string?> ConnectAsync(string? receiverId, bool force);
    Task<string?> DisconnectAsync();
    Task<string?> ReleaseForHandoffAsync(string? receiverId);
    Task<string?> SetVolumeAsync(int volume);
    Task<string?> ToggleMuteAsync();
    Task<string?> SetLatencyAsync(int latencyMs);
    async Task<LanLatencyOutcome> SetLatencyWithOptionsAsync(int latencyMs, string? requestId, long? expectedRevision) =>
        new(await SetLatencyAsync(latencyMs).ConfigureAwait(false), false, null);
    HubEventBatch GetEventBatch(long afterEventId) => new(afterEventId, true, []);
}

internal sealed class LanControlServer : IDisposable
{
    const int MaxHeaderBytes = 8192;
    const int MaxBodyBytes = 8192;
    const int MaxHeaderLines = 64;
    const int MaxConcurrentConnections = 16;

    static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(8);
    static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);
    static readonly TimeSpan DefaultHandlerTimeout = TimeSpan.FromSeconds(12);

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    readonly ILanControlHandler handler;
    readonly PinRateLimiter rateLimiter;
    readonly Action<string>? onError;
    readonly TimeSpan handlerTimeout;
    readonly CancellationTokenSource stop = new();
    readonly SemaphoreSlim concurrency = new(MaxConcurrentConnections, MaxConcurrentConnections);
    readonly TcpListener? listener;
    int disposed;

    public int Port { get; }

    public LanControlServer(
        ILanControlHandler handler,
        Action<string>? onError = null,
        int port = LanControlProtocol.ControlPort,
        PinRateLimiter? rateLimiter = null,
        TimeSpan? handlerTimeout = null)
    {
        this.handler = handler;
        this.onError = onError;
        this.rateLimiter = rateLimiter ?? new PinRateLimiter();
        this.handlerTimeout = handlerTimeout is { } t && t > TimeSpan.Zero ? t : DefaultHandlerTimeout;
        if (port == LanControlProtocol.ControlPort &&
            (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AIRTOSS_TEST_INSTANCE")) ||
             !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WINPOD_TEST_INSTANCE"))))
        {
            return;
        }
        try
        {
            listener = new TcpListener(IPAddress.Any, port);
            listener.Start(MaxConcurrentConnections);
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }
        catch (SocketException e)
        {
            onError?.Invoke(L.Z("局域网中控端口 {0} 已被占用：{1}", port, e.Message));
            try { listener?.Stop(); } catch (SocketException) { }
            listener = null;
        }
    }

    async Task AcceptLoopAsync()
    {
        if (listener is null) return;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
                if (client.Client.RemoteEndPoint is not IPEndPoint endpoint ||
                    !LanControlProtocol.IsPrivateV4(endpoint.Address))
                {
                    client.Dispose();
                    continue;
                }
                if (!concurrency.Wait(0))
                {
                    _ = RejectBusyAsync(client);
                    continue;
                }
                _ = HandleClientAsync(client);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                if (stop.IsCancellationRequested) return;
            }
        }
    }

    async Task RejectBusyAsync(TcpClient client)
    {
        try
        {
            using (client)
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
            {
                timeout.CancelAfter(500);
                using var stream = client.GetStream();
                await WriteJsonAsync(stream, "503 Service Unavailable", new { error = "busy" }, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    async Task HandleClientAsync(TcpClient client)
    {
        try
        {
            using (client)
            using (var stream = client.GetStream())
            {
                string remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
                ParsedRequest? req;
                try
                {
                    using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    readTimeout.CancelAfter(ReadTimeout);
                    req = await ReadRequestAsync(stream, readTimeout.Token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                {
                    return;
                }
                if (req is null) return;
                try
                {
                    if (req.ErrorStatus is not null)
                    {
                        await WriteJsonSafeAsync(stream, req.ErrorStatus, new { error = req.ErrorMessage ?? "bad_request" }).ConfigureAwait(false);
                        return;
                    }
                    await DispatchRequestAsync(stream, req, remoteIp).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    await WriteJsonSafeAsync(stream, "504 Gateway Timeout", new { error = L.Z("操作超时，请稍后刷新状态确认结果。") }).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
                {
                }
                catch (Exception e)
                {
                    ReportError(L.Z("局域网请求处理失败"), e);
                    await WriteJsonSafeAsync(stream, "500 Internal Server Error", new { error = L.Z("服务器内部错误，请稍后重试。") }).ConfigureAwait(false);
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
        }
        finally
        {
            concurrency.Release();
        }
    }

    async Task DispatchRequestAsync(NetworkStream stream, ParsedRequest req, string remoteIp)
    {
        string path = req.Path;
        string method = req.Method;

        if (method == "GET" && path == "/ping")
        {
            await WriteJsonSafeAsync(stream, "200 OK", new
            {
                app = "AirToss",
                device_id = handler.DeviceId,
                device_name = handler.DeviceName,
                platform = handler.Platform,
                protocol = LanControlProtocol.ProtocolVersion,
                min_hub_protocol = HubProtocol.MinProtocolVersion,
                max_hub_protocol = HubProtocol.MaxProtocolVersion,
                hub_capabilities = HubProtocol.Capabilities,
                requires_pair = true
            }).ConfigureAwait(false);
            return;
        }

        if (method == "POST" && path == "/pair")
        {
            if (rateLimiter.IsLockedOut(remoteIp))
            {
                await WriteJsonSafeAsync(stream, "429 Too Many Requests", new { error = L.Z("配对失败次数过多，请 1 分钟后重试。") }).ConfigureAwait(false);
                return;
            }
            if (!TryOpenObject(req.Body, out var pairDoc) || pairDoc is null)
            {
                await WriteJsonSafeAsync(stream, "400 Bad Request", new { error = L.Z("配对请求格式错误。") }).ConfigureAwait(false);
                return;
            }
            using (pairDoc)
            {
                var root = pairDoc.RootElement;
                if (!TryGetProperty(root, "pin", out var pinEl) || pinEl.ValueKind != JsonValueKind.String ||
                    !TryGetProperty(root, "client_id", out var idEl) || idEl.ValueKind != JsonValueKind.String)
                {
                    await WriteJsonSafeAsync(stream, "400 Bad Request", new { error = L.Z("缺少配对码或客户端标识。") }).ConfigureAwait(false);
                    return;
                }
                string pin = (pinEl.GetString() ?? "").Trim();
                string clientId = (idEl.GetString() ?? "").Trim();
                if (pin.Length == 0 || clientId.Length == 0)
                {
                    await WriteJsonSafeAsync(stream, "400 Bad Request", new { error = L.Z("缺少配对码或客户端标识。") }).ConfigureAwait(false);
                    return;
                }
                if (!LanControlAuth.FixedEquals(pin, (handler.ExpectedPin ?? "").Trim()))
                {
                    rateLimiter.RecordFailure(remoteIp);
                    await WriteJsonSafeAsync(stream, "403 Forbidden", new { error = L.Z("配对码不正确。") }).ConfigureAwait(false);
                    return;
                }

                string clientName = TryGetProperty(root, "client_name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                    ? nameEl.GetString() ?? "" : "";
                string platform = TryGetProperty(root, "platform", out var platEl) && platEl.ValueKind == JsonValueKind.String
                    ? platEl.GetString() ?? "" : "";
                string token = LanControlAuth.GenerateToken();
                string hash = LanControlAuth.HashToken(token);
                var record = new LanPairedClient(
                    clientId,
                    string.IsNullOrWhiteSpace(clientName) ? L.Z("AirToss 设备") : clientName.Trim(),
                    string.IsNullOrWhiteSpace(platform) ? "unknown" : platform.Trim(),
                    hash,
                    DateTime.UtcNow);
                try
                {
                    await AwaitHandlerAsync(Task.Run(() => handler.AddPairedClient(record))).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    ReportError(L.Z("配对信息保存失败"), e);
                    await WriteJsonSafeAsync(stream, "503 Service Unavailable", new { error = L.Z("配对信息保存失败，未签发令牌，请稍后重试。") }).ConfigureAwait(false);
                    return;
                }
                rateLimiter.RecordSuccess(remoteIp);
                await WriteJsonSafeAsync(stream, "200 OK", new
                {
                    token,
                    device_id = handler.DeviceId,
                    device_name = handler.DeviceName,
                    platform = handler.Platform,
                    protocol = LanControlProtocol.ProtocolVersion
                }).ConfigureAwait(false);
            }
            return;
        }

        if (!path.StartsWith("/v1/", StringComparison.Ordinal))
        {
            await WriteJsonSafeAsync(stream, "404 Not Found", new { error = "not_found" }).ConfigureAwait(false);
            return;
        }

        string? bearer = ExtractBearer(req.Headers);
        if (LanControlAuth.VerifyToken(bearer, handler.GetPairedClients()) is null)
        {
            await WriteJsonSafeAsync(stream, "401 Unauthorized", new { error = L.Z("未配对或凭据已失效。") }).ConfigureAwait(false);
            return;
        }

        if (method == "GET" && path == "/v1/state")
        {
            var state = await AwaitHandlerAsync(Task.Run(() => handler.GetState())).ConfigureAwait(false);
            await WriteJsonSafeAsync(stream, "200 OK", state).ConfigureAwait(false);
            return;
        }

        if (method == "GET" && path.StartsWith("/v1/events", StringComparison.Ordinal))
        {
            long after = 0;
            string afterText = "";
            if (req.Headers.TryGetValue("x-last-event-id", out var headerAfter)) afterText = headerAfter;
            if (afterText.Length == 0)
            {
                int qIdx = req.Path.IndexOf("after=", StringComparison.Ordinal);
                if (qIdx >= 0) afterText = req.Path[(qIdx + 6)..].Split('&')[0];
            }
            if (!long.TryParse(afterText, out after) || after < 0) after = 0;
            var batch = handler.GetEventBatch(after);
            await WriteJsonSafeAsync(stream, "200 OK", new
            {
                resync_required = batch.ResyncRequired,
                last_event_id = batch.LastEventId,
                events = batch.Events.Select(e => new
                {
                    event_id = e.EventId,
                    state_revision = e.StateRevision,
                    session_id = e.SessionId,
                    type = e.Type,
                    payload = e.PayloadJson,
                    occurred_at = e.OccurredAt.ToString("o", CultureInfo.InvariantCulture)
                }).ToArray()
            }).ConfigureAwait(false);
            return;
        }

        if (method == "POST" && path == "/v1/connect")
        {
            if (!TryParseConnect(req.Body, out string? receiverId, out bool force))
            {
                await WriteJsonSafeAsync(stream, "400 Bad Request", new { error = L.Z("connect 请求格式错误。") }).ConfigureAwait(false);
                return;
            }
            string? err = await AwaitHandlerAsync(handler.ConnectAsync(receiverId, force)).ConfigureAwait(false);
            if (err is not null)
            {
                await WriteJsonSafeAsync(stream, "409 Conflict", new { error = err }).ConfigureAwait(false);
            }
            else
            {
                await WriteJsonSafeAsync(stream, "200 OK", new { ok = true, state = await GetStateAsync().ConfigureAwait(false) }).ConfigureAwait(false);
            }
            return;
        }

        if (method == "POST" && path == "/v1/disconnect")
        {
            string? err = await AwaitHandlerAsync(handler.DisconnectAsync()).ConfigureAwait(false);
            if (err is not null)
            {
                await WriteJsonSafeAsync(stream, "409 Conflict", new { error = err }).ConfigureAwait(false);
            }
            else
            {
                await WriteJsonSafeAsync(stream, "200 OK", new { ok = true, state = await GetStateAsync().ConfigureAwait(false) }).ConfigureAwait(false);
            }
            return;
        }

        if (method == "POST" && path == "/v1/handoff-release")
        {
            if (!TryParseHandoffRelease(req.Body, out string receiverId))
            {
                await WriteJsonSafeAsync(stream, "400 Bad Request", new { error = L.Z("receiver_id 必须为非空字符串。") }).ConfigureAwait(false);
                return;
            }
            var releaseTask = handler.ReleaseForHandoffAsync(receiverId);
            var completed = await Task.WhenAny(releaseTask, Task.Delay(TimeSpan.FromMilliseconds(1500))).ConfigureAwait(false);
            if (completed != releaseTask)
            {
                _ = releaseTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                await WriteJsonSafeAsync(stream, "202 Accepted", new
                {
                    accepted = true,
                    released = false,
                    operation_id = Guid.NewGuid().ToString("N"),
                    state = await GetStateAsync().ConfigureAwait(false)
                }).ConfigureAwait(false);
                return;
            }
            string? err = await releaseTask.ConfigureAwait(false);
            if (err is not null)
            {
                await WriteJsonSafeAsync(stream, "409 Conflict", new { error = err }).ConfigureAwait(false);
            }
            else
            {
                await WriteJsonSafeAsync(stream, "200 OK", new { released = true, state = await GetStateAsync().ConfigureAwait(false) }).ConfigureAwait(false);
            }
            return;
        }

        if (method == "POST" && path == "/v1/volume")
        {
            if (!TryReadIntegerValue(req.Body, out int value))
            {
                await WriteJsonSafeAsync(stream, "400 Bad Request", new { error = "invalid_volume" }).ConfigureAwait(false);
                return;
            }
            string? err = await AwaitHandlerAsync(handler.SetVolumeAsync(Math.Clamp(value, 0, 100))).ConfigureAwait(false);
            if (err is not null)
                await WriteJsonSafeAsync(stream, "409 Conflict", new { error = err }).ConfigureAwait(false);
            else
                await WriteJsonSafeAsync(stream, "200 OK", new { ok = true }).ConfigureAwait(false);
            return;
        }

        if (method == "POST" && path == "/v1/mute")
        {
            string? muteErr = await AwaitHandlerAsync(handler.ToggleMuteAsync()).ConfigureAwait(false);
            if (muteErr is not null)
                await WriteJsonSafeAsync(stream, "409 Conflict", new { error = muteErr }).ConfigureAwait(false);
            else
                await WriteJsonSafeAsync(stream, "200 OK", new { ok = true }).ConfigureAwait(false);
            return;
        }

        if (method == "POST" && path == "/v1/latency")
        {
            if (!TryReadIntegerValue(req.Body, out int latencyValue))
            {
                await WriteJsonSafeAsync(stream, "400 Bad Request", new { error = "invalid_latency" }).ConfigureAwait(false);
                return;
            }
            string? reqId = null;
            long? expectedRev = null;
            if (TryOpenObject(req.Body, out var doc) && doc is not null)
            {
                using (doc)
                {
                    if (TryGetProperty(doc.RootElement, "request_id", out var ridEl))
                    {
                        if (ridEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(ridEl.GetString()))
                        {
                            await WriteJsonSafeAsync(stream, "400 Bad Request", new { error = "invalid_request_id" }).ConfigureAwait(false);
                            return;
                        }
                        reqId = ridEl.GetString();
                    }
                    if (TryGetProperty(doc.RootElement, "expected_revision", out var revEl))
                    {
                        if (revEl.ValueKind != JsonValueKind.Number || !revEl.TryGetInt64(out long revVal) || revVal < 0)
                        {
                            await WriteJsonSafeAsync(stream, "400 Bad Request", new { error = "invalid_expected_revision" }).ConfigureAwait(false);
                            return;
                        }
                        expectedRev = revVal;
                    }
                }
            }
            var outcome = await AwaitHandlerAsync(handler.SetLatencyWithOptionsAsync(Math.Clamp(latencyValue, 0, 2000), reqId, expectedRev)).ConfigureAwait(false);
            if (outcome.Error is not null)
            {
                if (outcome.Conflict)
                    await WriteJsonSafeAsync(stream, "409 Conflict", new
                    {
                        error = outcome.Error,
                        conflict = true,
                        current_revision = outcome.CurrentRevision,
                        state = await GetStateAsync().ConfigureAwait(false)
                    }).ConfigureAwait(false);
                else
                    await WriteJsonSafeAsync(stream, "409 Conflict", new { error = outcome.Error }).ConfigureAwait(false);
            }
            else
            {
                await WriteJsonSafeAsync(stream, "200 OK", new { ok = true, state = await GetStateAsync().ConfigureAwait(false) }).ConfigureAwait(false);
            }
            return;
        }

        await WriteJsonSafeAsync(stream, "405 Method Not Allowed", new { error = "method_not_allowed" }).ConfigureAwait(false);
    }

    async Task<LanRemoteState> GetStateAsync() =>
        await AwaitHandlerAsync(Task.Run(() => handler.GetState())).ConfigureAwait(false);

    async Task<T> AwaitHandlerAsync<T>(Task<T> task)
    {
        try
        {
            return await task.WaitAsync(handlerTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _ = task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }

    void ReportError(string context, Exception e)
    {
        try { onError?.Invoke(L.Z("{0}（{1}）", context, e.GetType().Name)); }
        catch { }
    }

    static bool TryOpenObject(string body, out JsonDocument? doc)
    {
        doc = null;
        if (string.IsNullOrWhiteSpace(body)) return false;
        try
        {
            var parsed = JsonDocument.Parse(body);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
            {
                parsed.Dispose();
                return false;
            }
            doc = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        bool found = false;
        value = default;
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                found = true;
            }
        }
        return found;
    }

    static bool TryParseConnect(string body, out string? receiverId, out bool force)
    {
        receiverId = null;
        force = false;
        if (string.IsNullOrWhiteSpace(body)) return true;
        if (!TryOpenObject(body, out var doc) || doc is null) return false;
        using (doc)
        {
            var root = doc.RootElement;
            if (TryGetProperty(root, "id", out var idEl))
            {
                if (idEl.ValueKind == JsonValueKind.Null)
                    receiverId = null;
                else if (idEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(idEl.GetString()))
                    receiverId = idEl.GetString()!.Trim();
                else
                    return false;
            }
            if (TryGetProperty(root, "force", out var forceEl))
            {
                if (forceEl.ValueKind == JsonValueKind.True) force = true;
                else if (forceEl.ValueKind == JsonValueKind.False) force = false;
                else return false;
            }
            return true;
        }
    }


    static bool TryParseHandoffRelease(string body, out string receiverId)
    {
        receiverId = "";
        if (!TryOpenObject(body, out var doc) || doc is null) return false;
        using (doc)
        {
            if (!TryGetProperty(doc.RootElement, "receiver_id", out var el) ||
                el.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(el.GetString()))
            {
                return false;
            }
            receiverId = el.GetString()!.Trim();
            return true;
        }
    }

    static bool TryReadIntegerValue(string body, out int value)
    {
        value = 0;
        if (!TryOpenObject(body, out var doc) || doc is null) return false;
        using (doc)
        {
            if (!TryGetProperty(doc.RootElement, "value", out var el) || el.ValueKind != JsonValueKind.Number)
                return false;
            return el.TryGetInt32(out value);
        }
    }

    static string? ExtractBearer(Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue("Authorization", out string? auth)) return null;
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return auth[7..].Trim();
        return null;
    }

    sealed record ParsedRequest(
        string Method,
        string Path,
        Dictionary<string, string> Headers,
        string Body,
        string? ErrorStatus = null,
        string? ErrorMessage = null);

    static ParsedRequest Error(string status, string message) => new("", "", [], "", status, message);
    static ParsedRequest BadRequest(string message) => Error("400 Bad Request", message);

    static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';

    static async Task<ParsedRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxHeaderBytes + 1];
        int total = 0;
        int headerEnd = -1;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (read == 0) return total == 0 ? null : BadRequest("truncated_headers");
            total += read;
            headerEnd = FindHeaderEnd(buffer.AsSpan(0, total));
            if (headerEnd >= 0) break;
            if (total > MaxHeaderBytes) return Error("431 Request Header Fields Too Large", "headers_too_large");
        }
        if (headerEnd < 0) return Error("431 Request Header Fields Too Large", "headers_too_large");

        string headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0 || lines.Length - 1 > MaxHeaderLines)
            return Error("431 Request Header Fields Too Large", "too_many_headers");

        var parts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
            return BadRequest("invalid_request_line");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        List<string>? contentLengths = null;
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.Length == 0) continue;
            int colon = line.IndexOf(':');
            if (colon <= 0) return BadRequest("invalid_header");
            string name = line[..colon].Trim();
            string value = line[(colon + 1)..].Trim();
            headers[name] = value;
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                (contentLengths ??= new List<string>()).Add(value);
        }

        int contentLength = 0;
        if (contentLengths is { Count: > 0 })
        {
            var tokens = contentLengths.SelectMany(v => v.Split(',')).Select(t => t.Trim()).ToArray();
            if (tokens.Length == 0 || tokens.Any(t => t.Length == 0 || !t.All(IsAsciiDigit)))
                return BadRequest("invalid_content_length");
            if (!ulong.TryParse(tokens[0], NumberStyles.None, CultureInfo.InvariantCulture, out ulong first))
                return BadRequest("invalid_content_length");
            foreach (string token in tokens.Skip(1))
            {
                if (!ulong.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out ulong next) || next != first)
                    return BadRequest("invalid_content_length");
            }
            if (first > MaxBodyBytes) return Error("413 Payload Too Large", "body_too_large");
            contentLength = (int)first;
        }
        if (headers.ContainsKey("Transfer-Encoding")) return BadRequest("unsupported_transfer_encoding");

        int bodyStart = headerEnd + 4;
        int alreadyRead = total - bodyStart;
        var bodyBytes = new byte[contentLength];
        if (contentLength > 0)
        {
            int offset = Math.Min(alreadyRead, contentLength);
            if (offset > 0) Array.Copy(buffer, bodyStart, bodyBytes, 0, offset);
            while (offset < contentLength)
            {
                int n = await stream.ReadAsync(bodyBytes.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
                if (n == 0) return BadRequest("truncated_body");
                offset += n;
            }
        }

        string target = parts[1];
        int q = target.IndexOf('?');
        string path = q >= 0 ? target[..q] : target;
        string body = contentLength > 0 ? Encoding.UTF8.GetString(bodyBytes) : "";
        return new ParsedRequest(parts[0].ToUpperInvariant(), path, headers, body);
    }



    static int FindHeaderEnd(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i <= span.Length - 4; i++)
        {
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    async Task WriteJsonSafeAsync(NetworkStream stream, string status, object payload)
    {
        try
        {
            using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            writeTimeout.CancelAfter(WriteTimeout);
            await WriteJsonAsync(stream, status, payload, writeTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    static async Task WriteJsonAsync(NetworkStream stream, string status, object payload, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {json.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n");
        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        await stream.WriteAsync(json, ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { stop.Cancel(); } catch (ObjectDisposedException) { }
        try { listener?.Stop(); } catch (SocketException) { }
        try { stop.Dispose(); } catch (ObjectDisposedException) { }
    }
}
