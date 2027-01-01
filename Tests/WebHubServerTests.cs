using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AirToss.Core;
using Xunit;

namespace AirToss.Tests;

public sealed class WebHubServerTests
{
    private sealed record HubClient(string DeviceId, string Role, string Cookie, string CsrfToken);

    private sealed class TestHub : IAsyncDisposable
    {
        private TestHub(FakeSenderAdapter adapter, CommandDispatcher dispatcher, WebHubServer server, HttpClient http)
        {
            Adapter = adapter;
            Dispatcher = dispatcher;
            Server = server;
            Http = http;
        }

        public FakeSenderAdapter Adapter { get; }
        public CommandDispatcher Dispatcher { get; }
        public WebHubServer Server { get; }
        public HttpClient Http { get; }
        public string BaseUrl => Server.BaseUrl;
        public string Url(string path) => Server.BaseUrl + path;

        public static TestHub Start(
            WebHubServerOptions? options = null,
            FakeSenderAdapter? adapter = null,
            Func<string, HttpClient>? clientFactory = null)
        {
            adapter ??= new FakeSenderAdapter();
            var dispatcher = new CommandDispatcher([adapter], pollInterval: TimeSpan.FromMilliseconds(20));
            options ??= new WebHubServerOptions
            {
                Port = 0,
                RefreshInterval = TimeSpan.Zero,
                HeartbeatInterval = TimeSpan.FromSeconds(30),
                ReadTimeout = TimeSpan.FromSeconds(5),
                WriteTimeout = TimeSpan.FromSeconds(5)
            };
            var server = new WebHubServer(dispatcher, options);
            HttpClient http;
            if (clientFactory is not null)
            {
                http = clientFactory(server.BaseUrl);
            }
            else
            {
                var handler = new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false };
                http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            }
            http.BaseAddress = new Uri(server.BaseUrl + "/");
            return new TestHub(adapter, dispatcher, server, http);
        }

        public async Task<HttpResponseMessage> SendRawAsync(
            HttpMethod method,
            string path,
            string? body = null,
            string? cookie = null,
            string? csrf = null,
            string? contentType = "application/json",
            Action<HttpRequestMessage>? customize = null,
            CancellationToken ct = default)
        {
            var request = new HttpRequestMessage(method, Url(path));
            if (body is not null)
                request.Content = new StringContent(body, Encoding.UTF8, contentType ?? "application/json");
            if (cookie is not null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            if (csrf is not null) request.Headers.TryAddWithoutValidation(WebHubServer.CsrfHeaderName, csrf);
            customize?.Invoke(request);
            return await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
        }

        public async Task<(string PairingId, string Code)> RequestPairingAsync(string name)
        {
            using var response = await SendRawAsync(HttpMethod.Post, "/api/v1/pairing/request", JsonSerializer.Serialize(new { deviceName = name }));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("pending_host_confirmation", doc.RootElement.GetProperty("status").GetString());
            return (doc.RootElement.GetProperty("pairingId").GetString()!, doc.RootElement.GetProperty("code").GetString()!);
        }

        public async Task<HubClient> PairAsync(string name, string role = WebHubRoles.Controller, bool verifyPending = true)
        {
            var (pairingId, code) = await RequestPairingAsync(name);
            if (verifyPending)
            {
                using var pending = await SendRawAsync(HttpMethod.Post, "/api/v1/pairing/confirm", JsonSerializer.Serialize(new { pairingId, code }));
                Assert.Equal(HttpStatusCode.Conflict, pending.StatusCode);
                using var pendingDoc = JsonDocument.Parse(await pending.Content.ReadAsStringAsync());
                Assert.Equal("pairing_pending_confirmation", pendingDoc.RootElement.GetProperty("code").GetString());
            }
            Dispatcher.Auth.ApprovePairingByHost(pairingId, role);
            using var confirm = await SendRawAsync(HttpMethod.Post, "/api/v1/pairing/confirm", JsonSerializer.Serialize(new { pairingId, code }));
            Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
            string setCookie = Assert.Single(confirm.Headers.GetValues("Set-Cookie"));
            Assert.Contains("HttpOnly", setCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("SameSite=Strict", setCookie, StringComparison.OrdinalIgnoreCase);
            if (Server.UseTls) Assert.Contains("; Secure", setCookie, StringComparison.OrdinalIgnoreCase);
            else Assert.DoesNotContain("Secure", setCookie, StringComparison.OrdinalIgnoreCase);
            string cookie = setCookie.Split(';')[0];
            using var doc = JsonDocument.Parse(await confirm.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("authenticated").GetBoolean());
            return new HubClient(
                doc.RootElement.GetProperty("deviceId").GetString()!,
                doc.RootElement.GetProperty("role").GetString()!,
                cookie,
                doc.RootElement.GetProperty("csrfToken").GetString()!);
        }

        public Task<HttpResponseMessage> CommandAsync(
            HubClient client,
            string action,
            string requestId,
            object? payload = null,
            string? senderId = null,
            long? expectedRevision = null,
            string? receiverKey = null,
            long? fencingToken = null,
            int protocolVersion = 1,
            string? deviceIdOverride = null)
        {
            string body = JsonSerializer.Serialize(new
            {
                protocolVersion,
                requestId,
                clientId = "web-test",
                deviceId = deviceIdOverride ?? client.DeviceId,
                expectedRevision,
                action,
                payload = payload ?? new { },
                senderId,
                receiverKey,
                fencingToken
            });
            return SendRawAsync(HttpMethod.Post, "/api/v1/commands", body, client.Cookie, client.CsrfToken);
        }

        public async ValueTask DisposeAsync()
        {
            Server.Dispose();
            Http.Dispose();
            await Dispatcher.DisposeAsync();
        }
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response)
    {
        string text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text);
    }

    private static string ErrorCode(JsonDocument doc) =>
        doc.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String ? code.GetString() ?? "" : "";

    private static async Task<JsonElement> WaitHttpJobAsync(TestHub hub, HubClient client, string jobId, int timeoutMs = 6000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            using var response = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/jobs/" + jobId, cookie: client.Cookie);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var job = doc.RootElement.GetProperty("job").Clone();
            if (JobStates.IsTerminal(job.GetProperty("state").GetString()!)) return job;
            await Task.Delay(25);
        }
        throw new TimeoutException("HTTP 任务未在期限内进入终态。");
    }

    private static async Task<string> ReadLineAsync(StreamReader reader, int timeoutMs = 4000)
    {
        string? line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
        return line ?? throw new EndOfStreamException("SSE 事件流意外结束。");
    }

    private static async Task ReadSsePreambleAsync(StreamReader reader)
    {
        while (true)
        {
            string line = await ReadLineAsync(reader);
            if (line.StartsWith("retry:", StringComparison.Ordinal)) return;
            if (line.Length == 0) continue;
            throw new InvalidOperationException("SSE 首帧不是 retry 提示：" + line);
        }
    }

    private static async Task<(string? Id, JsonDocument Data)> ReadSseEventAsync(StreamReader reader, int timeoutMs = 4000)
    {
        string? id = null;
        string? data = null;
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            int remaining = (int)Math.Max(1, (deadline - DateTime.UtcNow).TotalMilliseconds);
            string? line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromMilliseconds(remaining));
            if (line is null) throw new EndOfStreamException("SSE 事件流提前结束。");
            if (line.Length == 0)
            {
                if (data is not null) return (id, JsonDocument.Parse(data));
                continue;
            }
            if (line.StartsWith(':')) continue;
            if (line.StartsWith("id:", StringComparison.Ordinal)) id = line[3..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal)) data = line[5..].Trim();
        }
    }

    private static async Task<(HttpResponseMessage Response, StreamReader Reader)> OpenSseAsync(
        TestHub hub, HubClient client, string query = "", string? lastEventId = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, hub.Url("/api/v1/events" + query));
        request.Headers.TryAddWithoutValidation("Cookie", client.Cookie);
        if (lastEventId is not null) request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        var response = await hub.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        var reader = new StreamReader(await response.Content.ReadAsStreamAsync(), Encoding.UTF8);
        return (response, reader);
    }

    private static async Task<string> RawHttpAsync(int port, string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(buffer, cts.Token);
                if (n == 0) break;
                ms.Write(buffer, 0, n);
            }
        }
        catch (OperationCanceledException) { }
        return Encoding.ASCII.GetString(ms.ToArray());
    }

    private static X509Certificate2 CreateSelfSignedCert()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=AirToss WebHub Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using var created = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));
        byte[] pfx = created.Export(X509ContentType.Pfx, "test");
        return X509CertificateLoader.LoadPkcs12(pfx, "test", X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
    }

    // ---------- 配对与认证 ----------

    [Fact]
    public async Task PairingRequiresHostApprovalAndIssuesHardenedSessionCookie()
    {
        await using var hub = TestHub.Start();
        using var anonymous = await ReadJsonAsync(await hub.SendRawAsync(HttpMethod.Get, "/api/v1/snapshot"));
        Assert.Equal("unauthenticated", ErrorCode(anonymous));

        var (pairingId, code) = await hub.RequestPairingAsync("办公室浏览器");
        Assert.Equal(8, code.Length);
        using (var pendingResp = await hub.SendRawAsync(HttpMethod.Post, "/api/v1/pairing/confirm", JsonSerializer.Serialize(new { pairingId, code })))
        {
            Assert.Equal(HttpStatusCode.Conflict, pendingResp.StatusCode);
            using var pendingDoc = await ReadJsonAsync(pendingResp);
            Assert.Equal("pairing_pending_confirmation", ErrorCode(pendingDoc));
            var item = Assert.Single(hub.Dispatcher.Auth.GetPendingPairings());
            Assert.False(item.Approved);
            Assert.Equal(5, item.AttemptsRemaining);
        }

        var client = await hub.PairAsync("办公室浏览器", WebHubRoles.Controller, verifyPending: true);

        using var snapshotResp = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/snapshot?refresh=1", cookie: client.Cookie);
        Assert.Equal(HttpStatusCode.OK, snapshotResp.StatusCode);
        Assert.True(snapshotResp.Headers.CacheControl?.NoStore ?? false);
        using var snapshot = await ReadJsonAsync(snapshotResp);
        Assert.Equal(1, snapshot.RootElement.GetProperty("protocolVersion").GetInt32());
        Assert.Equal(client.CsrfToken, snapshot.RootElement.GetProperty("csrfToken").GetString());
        Assert.Equal(client.DeviceId, snapshot.RootElement.GetProperty("principal").GetProperty("deviceId").GetString());
        var sender = Assert.Single(snapshot.RootElement.GetProperty("senders").EnumerateArray());
        Assert.Equal("windows-local", sender.GetProperty("senderId").GetString());
        Assert.Equal(WebHubProtocol.ProtocolVersion, snapshot.RootElement.GetProperty("protocolVersion").GetInt32());

        using var badCookie = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/snapshot", cookie: "airtoss_hub=not-a-real-token");
        Assert.Equal(HttpStatusCode.Unauthorized, badCookie.StatusCode);

        using var reuse = await hub.SendRawAsync(HttpMethod.Post, "/api/v1/pairing/confirm", JsonSerializer.Serialize(new { pairingId, code }));
        Assert.Equal(HttpStatusCode.BadRequest, reuse.StatusCode);
        using var reuseDoc = await ReadJsonAsync(reuse);
        Assert.Equal("pairing_not_found", ErrorCode(reuseDoc));

        using var confirmOnUnapprovedWrong = await hub.SendRawAsync(HttpMethod.Post, "/api/v1/pairing/confirm", "{}", contentType: "text/plain");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, confirmOnUnapprovedWrong.StatusCode);
    }

    [Fact]
    public async Task CsrfDeviceIdentityAndUnifiedAdminRoleAreEnforced()
    {
        await using var hub = TestHub.Start();
        // 不再区分角色：即使按旧角色名配对，签发出来的也都是管理员
        var legacyViewer = await hub.PairAsync("旧只读平板", WebHubRoles.Viewer);
        var legacyController = await hub.PairAsync("旧控制手机", WebHubRoles.Controller);
        var admin = await hub.PairAsync("管理电脑", WebHubRoles.Admin);
        Assert.Equal(WebHubRoles.Admin, legacyViewer.Role);
        Assert.Equal(WebHubRoles.Admin, legacyController.Role);
        Assert.Equal(WebHubRoles.Admin, admin.Role);

        using var noCookie = await hub.CommandAsync(new HubClient("x", "admin", "", ""), "sender.set_volume", "r-1", new { senderId = "windows-local", value = 10 }, senderId: "windows-local");
        Assert.Equal(HttpStatusCode.Unauthorized, noCookie.StatusCode);

        // 旧 viewer 角色也能控制
        using var legacyViewerCommand = await hub.CommandAsync(legacyViewer, "sender.set_volume", "r-2", new { value = 10 }, senderId: "windows-local");
        Assert.Equal(HttpStatusCode.OK, legacyViewerCommand.StatusCode);
        using (var doc = await ReadJsonAsync(legacyViewerCommand))
        {
            Assert.True(doc.RootElement.GetProperty("confirmed").GetBoolean());
            Assert.Equal(10, doc.RootElement.GetProperty("sender").GetProperty("volume").GetInt32());
        }

        // 旧 controller 角色也能强制接管
        using var legacyControllerTakeover = await hub.CommandAsync(legacyController, "receiver.takeover", "r-3", new { receiverKey = "r1" }, senderId: "windows-local");
        Assert.Equal(HttpStatusCode.Accepted, legacyControllerTakeover.StatusCode);
        string takeoverJobId;
        using (var doc = await ReadJsonAsync(legacyControllerTakeover)) takeoverJobId = doc.RootElement.GetProperty("jobId").GetString()!;
        var takeoverJob = await WaitHttpJobAsync(hub, legacyController, takeoverJobId);
        Assert.Equal(JobStates.Succeeded, takeoverJob.GetProperty("state").GetString());

        // 设备身份不匹配仍然拒绝（不是角色权限）
        using var deviceMismatch = await hub.CommandAsync(legacyController, "sender.set_volume", "r-4", new { value = 10 }, senderId: "windows-local", deviceIdOverride: legacyViewer.DeviceId);
        Assert.Equal(HttpStatusCode.Forbidden, deviceMismatch.StatusCode);

        // 任何已配对浏览器都可以吊销、读取审计和快照
        var victim = await hub.PairAsync("待吊销浏览器", WebHubRoles.Viewer);
        using var revoke = await hub.SendRawAsync(HttpMethod.Post, $"/api/v1/devices/{victim.DeviceId}/revoke", "{\"confirm\":true}", legacyController.Cookie, legacyController.CsrfToken);
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        using var victimSnapshot = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/snapshot", cookie: victim.Cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, victimSnapshot.StatusCode);
        using (var doc = await ReadJsonAsync(victimSnapshot)) Assert.Equal("device_revoked", ErrorCode(doc));

        using var legacyViewerAudit = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/audit", cookie: legacyViewer.Cookie);
        Assert.Equal(HttpStatusCode.OK, legacyViewerAudit.StatusCode);
        using (var doc = await ReadJsonAsync(legacyViewerAudit)) Assert.True(doc.RootElement.GetProperty("audit").GetArrayLength() > 0);

        using var missingCsrf = await hub.SendRawAsync(HttpMethod.Post, "/api/v1/refresh", "{}", legacyController.Cookie, csrf: null);
        Assert.Equal(HttpStatusCode.Forbidden, missingCsrf.StatusCode);
        using (var doc = await ReadJsonAsync(missingCsrf)) Assert.Equal("csrf_invalid", ErrorCode(doc));

        using var wrongCsrf = await hub.SendRawAsync(HttpMethod.Post, "/api/v1/refresh", "{}", legacyController.Cookie, csrf: "wrong-token");
        Assert.Equal(HttpStatusCode.Forbidden, wrongCsrf.StatusCode);

        using var okRefresh = await hub.SendRawAsync(HttpMethod.Post, "/api/v1/refresh", "{}", legacyController.Cookie, legacyController.CsrfToken);
        Assert.Equal(HttpStatusCode.OK, okRefresh.StatusCode);
        using (var doc = await ReadJsonAsync(okRefresh))
        {
            Assert.Equal(legacyController.CsrfToken, doc.RootElement.GetProperty("csrfToken").GetString());
            Assert.Equal(WebHubRoles.Admin, doc.RootElement.GetProperty("principal").GetProperty("role").GetString());
            Assert.Single(doc.RootElement.GetProperty("senders").EnumerateArray());
        }

        using var legacyViewerSnapshot = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/snapshot", cookie: legacyViewer.Cookie);
        Assert.Equal(HttpStatusCode.OK, legacyViewerSnapshot.StatusCode);
    }

    [Fact]
    public async Task RevocationDisablesTokenImmediatelyAndClosesActiveEventStream()
    {
        await using var hub = TestHub.Start();
        var admin = await hub.PairAsync("管理电脑", WebHubRoles.Admin);
        var viewer = await hub.PairAsync("只读平板", WebHubRoles.Viewer);

        var (sseResponse, reader) = await OpenSseAsync(hub, viewer);
        try
        {
            Assert.Equal(HttpStatusCode.OK, sseResponse.StatusCode);
            Assert.Equal("text/event-stream", sseResponse.Content.Headers.ContentType?.MediaType);
            await ReadSsePreambleAsync(reader);

            using var noConfirm = await hub.SendRawAsync(HttpMethod.Post, $"/api/v1/devices/{viewer.DeviceId}/revoke", "{\"confirm\":false}", admin.Cookie, admin.CsrfToken);
            Assert.Equal(HttpStatusCode.BadRequest, noConfirm.StatusCode);
            using (var doc = await ReadJsonAsync(noConfirm)) Assert.Equal("confirmation_required", ErrorCode(doc));

            using var unknown = await hub.SendRawAsync(HttpMethod.Post, "/api/v1/devices/device-does-not-exist/revoke", "{\"confirm\":true}", admin.Cookie, admin.CsrfToken);
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

            var sw = Stopwatch.StartNew();
            using var revoke = await hub.SendRawAsync(HttpMethod.Post, $"/api/v1/devices/{viewer.DeviceId}/revoke", "{\"confirm\":true}", admin.Cookie, admin.CsrfToken);
            Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
            using (var doc = await ReadJsonAsync(revoke))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("revoked").GetBoolean());
            }

            string? trailing = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
            while (trailing is not null && trailing.Length > 0)
                trailing = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
            // 事件流必须在吊销后很快 EOF（不是等心跳超时）
            Assert.True(sw.ElapsedMilliseconds < 3000, $"吊销后 SSE 未及时断开：{sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            sseResponse.Dispose();
        }

        using var revoked = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/snapshot", cookie: viewer.Cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        Assert.Contains("Max-Age=0", string.Join(";", revoked.Headers.GetValues("Set-Cookie")), StringComparison.OrdinalIgnoreCase);
        using (var doc = await ReadJsonAsync(revoked)) Assert.Equal("device_revoked", ErrorCode(doc));

        using var adminSnapshot = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/snapshot", cookie: admin.Cookie);
        using var snapshotDoc = await ReadJsonAsync(adminSnapshot);
        var devices = snapshotDoc.RootElement.GetProperty("devices").EnumerateArray().ToArray();
        Assert.Contains(devices, d => d.GetProperty("deviceId").GetString() == viewer.DeviceId && d.GetProperty("revoked").GetBoolean());
        Assert.Contains(devices, d => d.GetProperty("deviceId").GetString() == admin.DeviceId && !d.GetProperty("revoked").GetBoolean());
    }

    [Fact]
    public async Task PairingCodeExhaustionAndRequestRateLimitReturn429()
    {
        await using var hub = TestHub.Start();
        var (pairingId, code) = await hub.RequestPairingAsync("待批准浏览器");
        hub.Dispatcher.Auth.ApprovePairingByHost(pairingId, WebHubRoles.Controller);
        for (int i = 0; i < 4; i++)
        {
            using var invalid = await hub.SendRawAsync(HttpMethod.Post, "/api/v1/pairing/confirm", JsonSerializer.Serialize(new { pairingId, code = "BADCODE1" }));
            Assert.Equal(HttpStatusCode.Forbidden, invalid.StatusCode);
            using var invalidDoc = await ReadJsonAsync(invalid);
            Assert.Equal("pairing_code_invalid", ErrorCode(invalidDoc));
            Assert.Equal(4 - i, invalidDoc.RootElement.GetProperty("error").GetProperty("details").GetProperty("attemptsRemaining").GetInt32());
        }
        using (var exhausted = await hub.SendRawAsync(HttpMethod.Post, "/api/v1/pairing/confirm", JsonSerializer.Serialize(new { pairingId, code = "BADCODE1" })))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, exhausted.StatusCode);
            using var doc = await ReadJsonAsync(exhausted);
            Assert.Equal("pairing_attempts_exceeded", ErrorCode(doc));
        }
        Assert.Empty(hub.Dispatcher.Auth.GetPendingPairings());
        using (var locked = await hub.SendRawAsync(HttpMethod.Post, "/api/v1/pairing/confirm", JsonSerializer.Serialize(new { pairingId, code })))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
            using var doc = await ReadJsonAsync(locked);
            Assert.Equal("pairing_attempts_exceeded", ErrorCode(doc));
        }

        // 每 IP 5 分钟最多 8 次配对请求：已有 1 次，再发 7 次成功，第 9 次被限流
        for (int i = 0; i < 7; i++)
        {
            using var more = await hub.SendRawAsync(HttpMethod.Post, "/api/v1/pairing/request", JsonSerializer.Serialize(new { deviceName = "浏览器" + i }));
            Assert.Equal(HttpStatusCode.OK, more.StatusCode);
        }
        using var limited = await hub.SendRawAsync(HttpMethod.Post, "/api/v1/pairing/request", JsonSerializer.Serialize(new { deviceName = "超额浏览器" }));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        using var limitedDoc = await ReadJsonAsync(limited);
        Assert.Equal("rate_limited", ErrorCode(limitedDoc));
    }

    // ---------- 安全加固 ----------

    [Fact]
    public async Task HostOriginFetchMetadataPreflightBodyAndJsonValidationAreEnforced()
    {
        await using var hub = TestHub.Start();

        using (var health = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/health"))
        {
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            using var doc = await ReadJsonAsync(health);
            Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
            Assert.False(doc.RootElement.GetProperty("tls").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("lan").GetBoolean());
            Assert.Equal(WebHubProtocol.ProtocolVersion, doc.RootElement.GetProperty("protocolVersion").GetInt32());
            Assert.False(health.Headers.Contains("Access-Control-Allow-Origin"));
        }

        using (var badHost = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/health", customize: r => r.Headers.Host = "evil.example"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, badHost.StatusCode);
            using var doc = await ReadJsonAsync(badHost);
            Assert.Equal("host_forbidden", ErrorCode(doc));
        }
        using (var wrongPort = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/health", customize: r => r.Headers.Host = "127.0.0.1:1"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, wrongPort.StatusCode);
        }

        using (var crossOrigin = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/health", customize: r => r.Headers.TryAddWithoutValidation("Origin", "http://evil.example")))
        {
            Assert.Equal(HttpStatusCode.Forbidden, crossOrigin.StatusCode);
            using var doc = await ReadJsonAsync(crossOrigin);
            Assert.Equal("origin_forbidden", ErrorCode(doc));
        }
        using (var sameOrigin = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/health", customize: r => r.Headers.TryAddWithoutValidation("Origin", hub.BaseUrl)))
        {
            Assert.Equal(HttpStatusCode.OK, sameOrigin.StatusCode);
        }
        using (var crossSite = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/health", customize: r => r.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site")))
        {
            Assert.Equal(HttpStatusCode.Forbidden, crossSite.StatusCode);
        }
        using (var sameSitePost = await hub.SendRawAsync(HttpMethod.Post, "/api/v1/pairing/request", JsonSerializer.Serialize(new { deviceName = "s" }), customize: r => r.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-site")))
        {
            Assert.Equal(HttpStatusCode.Forbidden, sameSitePost.StatusCode);
        }
        using (var options = await hub.SendRawAsync(HttpMethod.Options, "/api/v1/commands"))
        {
            Assert.Equal(HttpStatusCode.MethodNotAllowed, options.StatusCode);
            Assert.DoesNotContain("Access-Control-Allow-Origin", options.Headers.ToString() + options.Content.Headers.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        var client = await hub.PairAsync("控制浏览器", WebHubRoles.Controller);

        // 超过 16KB 的请求体在读取阶段就被拒绝（用原始套接字避免客户端在上传大请求体时被服务端提前关闭连接干扰）
        string bigRequest =
            $"POST /api/v1/refresh HTTP/1.1\r\nHost: 127.0.0.1:{hub.Server.Port}\r\nContent-Type: application/json\r\nContent-Length: 20000\r\nConnection: close\r\n\r\n" +
            new string('a', 64);
        string bigResponse = await RawHttpAsync(hub.Server.Port, bigRequest);
        Assert.StartsWith("HTTP/1.1 413", bigResponse, StringComparison.Ordinal);
        Assert.Contains("payload_too_large", bigResponse, StringComparison.Ordinal);
        using (var malformed = await hub.SendRawAsync(HttpMethod.Post, "/api/v1/commands", "{not-json", client.Cookie, client.CsrfToken))
        {
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
            using var doc = await ReadJsonAsync(malformed);
            Assert.Equal("invalid_json", ErrorCode(doc));
        }
        using (var badVersion = await hub.CommandAsync(client, "sender.set_volume", "sec-1", new { value = 10 }, senderId: "windows-local", protocolVersion: 99))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badVersion.StatusCode);
            using var doc = await ReadJsonAsync(badVersion);
            Assert.Equal("unsupported_protocol_version", ErrorCode(doc));
        }
        using (var unknownAction = await hub.CommandAsync(client, "sender.explode", "sec-2", new { }, senderId: "windows-local"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, unknownAction.StatusCode);
            using var doc = await ReadJsonAsync(unknownAction);
            Assert.Equal("unknown_action", ErrorCode(doc));
        }

        // 原始套接字：重复关键头与 Transfer-Encoding 都拒绝
        string duplicateHost = await RawHttpAsync(hub.Server.Port,
            $"GET /api/v1/health HTTP/1.1\r\nHost: 127.0.0.1:{hub.Server.Port}\r\nHost: 127.0.0.1:{hub.Server.Port}\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400", duplicateHost, StringComparison.Ordinal);
        Assert.Contains("duplicate_header", duplicateHost, StringComparison.Ordinal);

        string transferEncoding = await RawHttpAsync(hub.Server.Port,
            $"POST /api/v1/pairing/request HTTP/1.1\r\nHost: 127.0.0.1:{hub.Server.Port}\r\nTransfer-Encoding: chunked\r\nContent-Type: application/json\r\nConnection: close\r\n\r\n0\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400", transferEncoding, StringComparison.Ordinal);
        Assert.Contains("unsupported_transfer_encoding", transferEncoding, StringComparison.Ordinal);

        string plainPost = await RawHttpAsync(hub.Server.Port,
            $"POST /api/v1/pairing/request HTTP/1.1\r\nHost: 127.0.0.1:{hub.Server.Port}\r\nContent-Type: text/plain\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{{}}");
        Assert.StartsWith("HTTP/1.1 415", plainPost, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StaticAssetsAreEmbeddedWithStrictCspAndReferencedBySelf()
    {
        await using var hub = TestHub.Start();

        using var index = await hub.SendRawAsync(HttpMethod.Get, "/");
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        Assert.Equal("text/html", index.Content.Headers.ContentType?.MediaType);
        string csp = Assert.Single(index.Headers.GetValues("Content-Security-Policy"));
        Assert.Equal(WebHubServer.DefaultContentSecurityPolicy, csp);
        Assert.DoesNotContain("unsafe-inline", csp, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unsafe-eval", csp, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("DENY", Assert.Single(index.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("nosniff", Assert.Single(index.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("no-referrer", Assert.Single(index.Headers.GetValues("Referrer-Policy")));
        string html = await index.Content.ReadAsStringAsync();
        Assert.Contains("/app.js", html, StringComparison.Ordinal);
        Assert.Contains("/styles.css", html, StringComparison.Ordinal);

        using var app = await hub.SendRawAsync(HttpMethod.Get, "/app.js");
        Assert.Equal(HttpStatusCode.OK, app.StatusCode);
        Assert.Equal("text/javascript", app.Content.Headers.ContentType?.MediaType);
        string js = await app.Content.ReadAsStringAsync();
        Assert.Contains("AirTossHub", js, StringComparison.Ordinal);
        Assert.DoesNotContain("innerHTML", js, StringComparison.Ordinal);
        Assert.DoesNotContain("eval(", js, StringComparison.Ordinal);

        using var css = await hub.SendRawAsync(HttpMethod.Get, "/styles.css");
        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        Assert.Equal("text/css", css.Content.Headers.ContentType?.MediaType);
        string cssText = await css.Content.ReadAsStringAsync();
        Assert.Contains("max-width: 760px", cssText, StringComparison.Ordinal);
        Assert.Contains("env(safe-area-inset-bottom)", cssText, StringComparison.Ordinal);

        using var favicon = await hub.SendRawAsync(HttpMethod.Get, "/favicon.ico");
        Assert.Equal(HttpStatusCode.NoContent, favicon.StatusCode);

        using var missing = await hub.SendRawAsync(HttpMethod.Get, "/nope.js");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    // ---------- HTTP 命令与任务闭环 ----------

    [Fact]
    public async Task ConnectCommandCompletesOverHttpAndTimedOutRequestIsNotReexecuted()
    {
        var adapter = new FakeSenderAdapter { VolumeDelayMs = 250 };
        await using var hub = TestHub.Start(adapter: adapter);
        var controller = await hub.PairAsync("控制浏览器", WebHubRoles.Controller);

        using (var connect = await hub.CommandAsync(controller, "sender.connect", "http-connect", new { receiverKey = "r1" }, senderId: adapter.SenderId))
        {
            Assert.Equal(HttpStatusCode.Accepted, connect.StatusCode);
            using var doc = await ReadJsonAsync(connect);
            Assert.True(doc.RootElement.GetProperty("accepted").GetBoolean());
            string jobId = doc.RootElement.GetProperty("jobId").GetString()!;
            var job = await WaitHttpJobAsync(hub, controller, jobId);
            Assert.Equal(JobStates.Succeeded, job.GetProperty("state").GetString());
            Assert.Equal(1, adapter.ConnectCalls);

            using var status = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/requests/http-connect", cookie: controller.Cookie);
            Assert.Equal(HttpStatusCode.Accepted, status.StatusCode);
            using var statusDoc = await ReadJsonAsync(status);
            Assert.Equal(jobId, statusDoc.RootElement.GetProperty("jobId").GetString());

            using var viaAlias = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/commands/http-connect", cookie: controller.Cookie);
            Assert.Equal(HttpStatusCode.Accepted, viaAlias.StatusCode);
        }

        using (var unknownJob = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/jobs/job-missing", cookie: controller.Cookie))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknownJob.StatusCode);
        }

        // 单次 HTTP 请求因网络超时被取消：服务端任务继续执行且只执行一次
        using var cts = new CancellationTokenSource(30);
        var timedOut = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var response = await hub.CommandAsync(controller, "sender.set_volume", "slow-volume", new { value = 35 }, senderId: adapter.SenderId)
                .WaitAsync(cts.Token);
        });
        Assert.IsAssignableFrom<OperationCanceledException>(timedOut);
        await Task.Delay(500);
        Assert.Equal(1, adapter.VolumeCalls);
        Assert.Equal(35, adapter.Volume);

        using (var recovered = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/requests/slow-volume", cookie: controller.Cookie))
        {
            Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
            using var doc = await ReadJsonAsync(recovered);
            Assert.Equal("slow-volume", doc.RootElement.GetProperty("requestId").GetString());
            Assert.True(doc.RootElement.GetProperty("confirmed").GetBoolean());
            Assert.Equal(35, doc.RootElement.GetProperty("sender").GetProperty("volume").GetInt32());
        }

        using (var retry = await hub.CommandAsync(controller, "sender.set_volume", "slow-volume", new { value = 35 }, senderId: adapter.SenderId))
        {
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        }
        Assert.Equal(1, adapter.VolumeCalls);

        using (var mismatch = await hub.CommandAsync(controller, "sender.set_volume", "slow-volume", new { value = 36 }, senderId: adapter.SenderId))
        {
            Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
            using var doc = await ReadJsonAsync(mismatch);
            Assert.Equal("request_id_payload_mismatch", ErrorCode(doc));
        }
        Assert.Equal(1, adapter.VolumeCalls);

        using (var missingRequest = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/requests/never-sent", cookie: controller.Cookie))
        {
            Assert.Equal(HttpStatusCode.NotFound, missingRequest.StatusCode);
        }
    }

    [Fact]
    public async Task CancelJobEndpointCancelsRunningConnect()
    {
        var adapter = new FakeSenderAdapter
        {
            ConnectHook = async (_, ct) => await Task.Delay(Timeout.InfiniteTimeSpan, ct)
        };
        await using var hub = TestHub.Start(adapter: adapter);
        var controller = await hub.PairAsync("控制浏览器", WebHubRoles.Controller);

        string jobId;
        using (var connect = await hub.CommandAsync(controller, "sender.connect", "http-cancel", new { receiverKey = "r1" }, senderId: adapter.SenderId))
        {
            Assert.Equal(HttpStatusCode.Accepted, connect.StatusCode);
            using var doc = await ReadJsonAsync(connect);
            jobId = doc.RootElement.GetProperty("jobId").GetString()!;
        }
        DateTime deadline = DateTime.UtcNow.AddSeconds(4);
        while (DateTime.UtcNow < deadline && hub.Dispatcher.GetJob(jobId)?.State != JobStates.Running)
            await Task.Delay(20);
        Assert.Equal(JobStates.Running, hub.Dispatcher.GetJob(jobId)?.State);

        using var cancel = await hub.SendRawAsync(HttpMethod.Post, $"/api/v1/jobs/{jobId}/cancel", "{\"requestId\":\"cancel-http\"}", controller.Cookie, controller.CsrfToken);
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        using var cancelDoc = await ReadJsonAsync(cancel);
        Assert.True(cancelDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(JobStates.Cancelled, cancelDoc.RootElement.GetProperty("job").GetProperty("state").GetString());

        // 已取消的任务再次取消仍返回终态，不会被覆盖
        using var again = await hub.SendRawAsync(HttpMethod.Post, $"/api/v1/jobs/{jobId}/cancel", "{\"requestId\":\"cancel-http-2\"}", controller.Cookie, controller.CsrfToken);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        using var againDoc = await ReadJsonAsync(again);
        Assert.Equal(JobStates.Cancelled, againDoc.RootElement.GetProperty("job").GetProperty("state").GetString());

        using var missing = await hub.SendRawAsync(HttpMethod.Post, "/api/v1/jobs/job-missing/cancel", "{}", controller.Cookie, controller.CsrfToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    // ---------- SSE 集成 ----------

    [Fact]
    public async Task SseDeliversLiveEventsResumesFromCursorAndSignalsResync()
    {
        await using var hub = TestHub.Start();
        var controller = await hub.PairAsync("控制浏览器", WebHubRoles.Controller);

        var (liveResp, liveReader) = await OpenSseAsync(hub, controller);
        try
        {
            Assert.Equal(HttpStatusCode.OK, liveResp.StatusCode);
            Assert.Equal("text/event-stream", liveResp.Content.Headers.ContentType?.MediaType);
            Assert.Contains("script-src 'self'", string.Join(";", liveResp.Headers.GetValues("Content-Security-Policy")), StringComparison.OrdinalIgnoreCase);
            await ReadSsePreambleAsync(liveReader);

            hub.Dispatcher.PublishDomainEvent("test.event", new { hello = 1 });
            var first = await ReadSseEventAsync(liveReader);
            Assert.Equal("test.event", first.Data.RootElement.GetProperty("type").GetString());
            Assert.Equal(1, first.Data.RootElement.GetProperty("payload").GetProperty("hello").GetInt32());
            Assert.Equal(first.Data.RootElement.GetProperty("eventId").GetInt64().ToString(), first.Id);
            long firstId = long.Parse(first.Id!);

            // 从游标续传：只收到游标之后的新事件
            var (resumeResp, resumeReader) = await OpenSseAsync(hub, controller, query: $"?lastEventId={firstId}");
            try
            {
                Assert.Equal(HttpStatusCode.OK, resumeResp.StatusCode);
                await ReadSsePreambleAsync(resumeReader);
                hub.Dispatcher.PublishDomainEvent("test.event2", new { hello = 2 });
                var resumed = await ReadSseEventAsync(resumeReader);
                Assert.Equal("test.event2", resumed.Data.RootElement.GetProperty("type").GetString());
                Assert.True(long.Parse(resumed.Id!) > firstId);
                Assert.Equal(2, resumed.Data.RootElement.GetProperty("payload").GetProperty("hello").GetInt32());
            }
            finally
            {
                resumeResp.Dispose();
            }
        }
        finally
        {
            liveResp.Dispose();
        }

        // epoch 不匹配 → resync_required 帧后关闭流
        var (epochResp, epochReader) = await OpenSseAsync(hub, controller, query: "?epoch=not-this-epoch&lastEventId=0");
        try
        {
            Assert.Equal(HttpStatusCode.OK, epochResp.StatusCode);
            await ReadSsePreambleAsync(epochReader);
            var resync = await ReadSseEventAsync(epochReader);
            Assert.Equal("resync_required", resync.Data.RootElement.GetProperty("type").GetString());
            Assert.Equal("epoch_changed", resync.Data.RootElement.GetProperty("reason").GetString());
            Assert.Equal(hub.Dispatcher.ServerEpoch, resync.Data.RootElement.GetProperty("epoch").GetString());
            string? eof = await epochReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Null(eof);
        }
        finally
        {
            epochResp.Dispose();
        }

        // 游标超前 → resync_required（cursor_ahead）
        var (aheadResp, aheadReader) = await OpenSseAsync(hub, controller, lastEventId: "999999");
        try
        {
            Assert.Equal(HttpStatusCode.OK, aheadResp.StatusCode);
            await ReadSsePreambleAsync(aheadReader);
            var resync = await ReadSseEventAsync(aheadReader);
            Assert.Equal("resync_required", resync.Data.RootElement.GetProperty("type").GetString());
            Assert.Equal("cursor_ahead", resync.Data.RootElement.GetProperty("reason").GetString());
        }
        finally
        {
            aheadResp.Dispose();
        }

        // 非法游标直接 400
        using (var invalidReq = new HttpRequestMessage(HttpMethod.Get, hub.Url("/api/v1/events")))
        {
            invalidReq.Headers.TryAddWithoutValidation("Cookie", controller.Cookie);
            invalidReq.Headers.TryAddWithoutValidation("Last-Event-ID", "abc");
            using var invalidResp = await hub.Http.SendAsync(invalidReq);
            Assert.Equal(HttpStatusCode.BadRequest, invalidResp.StatusCode);
            using var doc = await ReadJsonAsync(invalidResp);
            Assert.Equal("invalid_cursor", ErrorCode(doc));
        }

        // 未认证不能订阅
        var anonymousReq = new HttpRequestMessage(HttpMethod.Get, hub.Url("/api/v1/events"));
        using var anonymous = await hub.Http.SendAsync(anonymousReq);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Fact]
    public async Task SsePerDeviceSubscriptionLimitReturns429()
    {
        var options = new WebHubServerOptions
        {
            Port = 0,
            RefreshInterval = TimeSpan.Zero,
            HeartbeatInterval = TimeSpan.FromSeconds(30),
            ReadTimeout = TimeSpan.FromSeconds(5),
            WriteTimeout = TimeSpan.FromSeconds(5),
            MaxSsePerDevice = 1
        };
        await using var hub = TestHub.Start(options);
        var controller = await hub.PairAsync("控制浏览器", WebHubRoles.Controller);

        var (firstResp, firstReader) = await OpenSseAsync(hub, controller);
        try
        {
            Assert.Equal(HttpStatusCode.OK, firstResp.StatusCode);
            await ReadSsePreambleAsync(firstReader);

            var secondReq = new HttpRequestMessage(HttpMethod.Get, hub.Url("/api/v1/events"));
            secondReq.Headers.TryAddWithoutValidation("Cookie", controller.Cookie);
            using var second = await hub.Http.SendAsync(secondReq);
            Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
            using var doc = await ReadJsonAsync(second);
            Assert.Equal("too_many_subscriptions", ErrorCode(doc));

            // 普通请求不受事件订阅上限影响
            using var snapshot = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/snapshot", cookie: controller.Cookie);
            Assert.Equal(HttpStatusCode.OK, snapshot.StatusCode);
        }
        finally
        {
            firstResp.Dispose();
        }
    }

    // ---------- HTTPS 与启动边界 ----------

    [Fact]
    public async Task HttpsServerUsesTlsSecureCookieAndRejectsPlaintext()
    {
        using var cert = CreateSelfSignedCert();
        // 与运行时 WebHubTls.LoadConfiguredCertificate 的 PFX 路径一致：从文件以 UserKeySet 加载可用的服务端私钥。
        string pfxPath = Path.Combine(Path.GetTempPath(), "airtoss-webhub-tls-" + Guid.NewGuid().ToString("N") + ".pfx");
        await File.WriteAllBytesAsync(pfxPath, cert.Export(X509ContentType.Pfx, "test"));
        using var runtimeCert = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, "test", X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
        try
        {
            Assert.True(runtimeCert.HasPrivateKey);
            await RunHttpsServerTestAsync(runtimeCert);
        }
        finally
        {
            try { File.Delete(pfxPath); } catch (IOException) { }
        }
    }

    private static async Task RunHttpsServerTestAsync(X509Certificate2 cert)
    {
        var options = new WebHubServerOptions
        {
            Port = 0,
            Certificate = cert,
            RefreshInterval = TimeSpan.Zero,
            HeartbeatInterval = TimeSpan.FromSeconds(30),
            ReadTimeout = TimeSpan.FromSeconds(5),
            WriteTimeout = TimeSpan.FromSeconds(5)
        };
        string expectedThumbprint = cert.Thumbprint;
        await using var hub = TestHub.Start(options, clientFactory: _ =>
        {
            var handler = new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (_, presented, _, _) =>
                    presented is not null && string.Equals(presented.GetCertHashString(), expectedThumbprint, StringComparison.OrdinalIgnoreCase)
            };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        });

        Assert.True(hub.Server.UseTls);
        Assert.Equal("https", hub.Server.Scheme);
        Assert.StartsWith("https://127.0.0.1:", hub.BaseUrl, StringComparison.Ordinal);

        using (var health = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/health"))
        {
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            using var doc = await ReadJsonAsync(health);
            Assert.True(doc.RootElement.GetProperty("tls").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("lan").GetBoolean());
        }

        var client = await hub.PairAsync("HTTPS 浏览器", WebHubRoles.Admin, verifyPending: true);
        using (var snapshot = await hub.SendRawAsync(HttpMethod.Get, "/api/v1/snapshot?refresh=1", cookie: client.Cookie))
        {
            Assert.Equal(HttpStatusCode.OK, snapshot.StatusCode);
            using var doc = await ReadJsonAsync(snapshot);
            Assert.Single(doc.RootElement.GetProperty("senders").EnumerateArray());
        }

        // 明文 HTTP 访问 TLS 端口必须失败，不存在回退
        using var plain = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var response = await plain.GetAsync($"http://127.0.0.1:{hub.Server.Port}/api/v1/health");
        });
    }

    [Fact]
    public async Task ServerRefusesInsecureOrUnsafeBindings()
    {
        await using var dispatcher = new CommandDispatcher();
        // 非 Loopback 且无证书：拒绝明文监听
        var lanPlain = Assert.Throws<InvalidOperationException>(() => new WebHubServer(dispatcher, new WebHubServerOptions
        {
            BindAddress = IPAddress.Parse("192.0.2.10"),
            Port = 0
        }));
        Assert.Contains("HTTPS", lanPlain.Message, StringComparison.Ordinal);
        // 标记 IsLan 但无证书：即使绑定 Loopback 也拒绝
        var lanNoCert = Assert.Throws<InvalidOperationException>(() => new WebHubServer(dispatcher, new WebHubServerOptions { Port = 0, IsLan = true }));
        Assert.Contains("HTTPS", lanNoCert.Message, StringComparison.Ordinal);

        using var cert = CreateSelfSignedCert();
        // IsLan + 证书，但当前网络不是 Private：拒绝启动
        var nonPrivate = Assert.Throws<InvalidOperationException>(() => new WebHubServer(dispatcher, new WebHubServerOptions
        {
            Port = 0,
            IsLan = true,
            Certificate = cert,
            LanPrivateProfileCheck = () => false
        }));
        Assert.Contains("Private", nonPrivate.Message, StringComparison.Ordinal);
    }
}
