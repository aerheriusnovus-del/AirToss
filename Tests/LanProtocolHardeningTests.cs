using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AirToss;
using AirToss.Core;
using Xunit;

namespace AirToss.Tests;

public sealed class LanProtocolHardeningTests
{
    const string TestToken = "synthetic-bearer-token-for-tests";

    sealed class FakeHandler(string pin) : ILanControlHandler
    {
        public string DeviceId { get; set; } = "win-test-1";
        public string DeviceName { get; set; } = "Test PC";
        public string Platform => "windows";
        public string ExpectedPin => pin;
        public List<LanPairedClient> Clients { get; } = [];
        public bool Active { get; set; }
        public bool Streaming { get; set; }
        public bool SessionActive { get; set; }
        public string Status { get; set; } = "未连接";
        public string? CurrentId { get; set; }
        public int Volume { get; set; } = 50;
        public int Latency { get; set; } = 240;
        public int ConnectCalls { get; set; }
        public int VolumeCalls { get; set; }
        public int LatencyCalls { get; set; }
        public int ReleaseCalls { get; set; }
        public string? LastConnectId { get; set; }
        public bool LastForce { get; set; }
        public string? LastReleaseId { get; set; }
        public Exception? AddException { get; set; }
        public Func<Task<string?>>? OnConnect { get; set; }
        public Func<int, Task<string?>>? OnSetVolume { get; set; }

        public IReadOnlyList<LanPairedClient> GetPairedClients()
        {
            lock (Clients) return Clients.Where(c => c is not null).ToArray();
        }

        public LanPairedClient AddPairedClient(LanPairedClient client)
        {
            if (AddException is not null) throw AddException;
            lock (Clients)
            {
                Clients.RemoveAll(c => c is null || c.ClientId == client.ClientId);
                Clients.Add(client);
            }
            return client;
        }

        public LanRemoteState GetState() => new(
            DeviceId, DeviceName, Platform, Active, Status,
            CurrentId, Active ? "HomePod mini" : null, Volume, Latency,
            [new LanRemoteDevice("hp-1", "HomePod mini", false, false)],
            LiveLatency: false, Streaming: Streaming, SessionActive: SessionActive || Active,
            PacketsSent: 321, TargetLatencyMs: Latency, AppliedLatencyMs: Latency);

        public async Task<string?> ConnectAsync(string? receiverId, bool force)
        {
            ConnectCalls++;
            LastConnectId = receiverId;
            LastForce = force;
            if (OnConnect is not null) return await OnConnect();
            Active = true;
            Streaming = true;
            CurrentId = receiverId ?? "hp-1";
            Status = "正在播放";
            return null;
        }

        public Task<string?> DisconnectAsync()
        {
            Active = false;
            Streaming = false;
            CurrentId = null;
            return Task.FromResult<string?>(null);
        }

        public Task<string?> ReleaseForHandoffAsync(string? receiverId)
        {
            ReleaseCalls++;
            LastReleaseId = receiverId;
            Active = false;
            Streaming = false;
            CurrentId = null;
            return Task.FromResult<string?>(null);
        }

        public async Task<string?> SetVolumeAsync(int volume)
        {
            VolumeCalls++;
            if (OnSetVolume is not null) return await OnSetVolume(volume);
            Volume = volume;
            return null;
        }

        public Task<string?> ToggleMuteAsync() => Task.FromResult<string?>(null);

        public Task<string?> SetLatencyAsync(int latencyMs)
        {
            LatencyCalls++;
            Latency = latencyMs;
            return Task.FromResult<string?>(null);
        }
    }

    static async Task<(HttpClient Http, string Token, FakeHandler Fake, LanControlServer Server)> CreatePairedServerAsync(
        TimeSpan? handlerTimeout = null)
    {
        var fake = new FakeHandler("123456");
        var server = new LanControlServer(fake, port: 0, handlerTimeout: handlerTimeout);
        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
        var pair = await http.PostAsync("/pair", JsonContent("""{"pin":"123456","client_id":"c1","client_name":"Test","platform":"android"}"""));
        Assert.Equal(HttpStatusCode.OK, pair.StatusCode);
        using var doc = JsonDocument.Parse(await pair.Content.ReadAsStringAsync());
        string token = doc.RootElement.GetProperty("token").GetString()!;
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (http, token, fake, server);
    }

    static StringContent JsonContent(string body) => new(body, Encoding.UTF8, "application/json");

    static async Task<string> SendRawRequestAsync(int port, string raw)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        var bytes = Encoding.ASCII.GetBytes(raw);
        await stream.WriteAsync(bytes);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var output = new MemoryStream();
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(buffer, cts.Token);
                if (n == 0) break;
                output.Write(buffer, 0, n);
            }
        }
        catch (OperationCanceledException) { }
        return Encoding.UTF8.GetString(output.ToArray());
    }

    static int StatusCodeOf(string rawResponse)
    {
        Assert.False(string.IsNullOrWhiteSpace(rawResponse), "Expected an HTTP response, got EOF.");
        string firstLine = rawResponse.Split("\r\n")[0];
        return int.Parse(firstLine.Split(' ')[1]);
    }

    sealed class StubHttpServer : IDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource cts = new();
        readonly List<(string Method, string Path, string? Authorization, string Body)> requests = new();

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public Func<string, string, (int Status, string Body)> Responder { get; set; } = (_, _) => (200, "{}");
        public List<(string Method, string Path, string? Authorization, string Body)> Requests
        {
            get { lock (requests) return requests.ToList(); }
        }

        public void Start() => _ = AcceptLoopAsync();

        async Task AcceptLoopAsync()
        {
            listener.Start();
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }
                _ = Task.Run(() => HandleAsync(client));
            }
        }

        async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    using var ms = new MemoryStream();
                    var chunk = new byte[1024];
                    int headerEnd = -1;
                    while (headerEnd < 0)
                    {
                        int n = await stream.ReadAsync(chunk, cts.Token);
                        if (n == 0) return;
                        ms.Write(chunk, 0, n);
                        var arr = ms.ToArray();
                        for (int i = Math.Max(0, arr.Length - n - 3); i <= arr.Length - 4; i++)
                        {
                            if (arr[i] == 13 && arr[i + 1] == 10 && arr[i + 2] == 13 && arr[i + 3] == 10)
                            {
                                headerEnd = i + 4;
                                break;
                            }
                        }
                        if (ms.Length > 65536) return;
                    }
                    string head = Encoding.ASCII.GetString(ms.ToArray(), 0, headerEnd);
                    var lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                    var first = lines[0].Split(' ');
                    string method = first.Length > 0 ? first[0] : "";
                    string path = first.Length > 1 ? first[1] : "";
                    string? auth = null;
                    int contentLength = 0;
                    foreach (string line in lines.Skip(1))
                    {
                        int colon = line.IndexOf(':');
                        if (colon <= 0) continue;
                        string name = line[..colon].Trim();
                        string val = line[(colon + 1)..].Trim();
                        if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) auth = val;
                        if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, out int cl)) contentLength = cl;
                    }
                    var current = ms.ToArray();
                    int have = current.Length - headerEnd;
                    var bodyBytes = new byte[Math.Max(0, contentLength)];
                    int copy = Math.Min(have, bodyBytes.Length);
                    if (copy > 0) Array.Copy(current, headerEnd, bodyBytes, 0, copy);
                    int offset = copy;
                    while (offset < bodyBytes.Length)
                    {
                        int r = await stream.ReadAsync(bodyBytes.AsMemory(offset, bodyBytes.Length - offset), cts.Token);
                        if (r == 0) break;
                        offset += r;
                    }
                    string reqBody = Encoding.UTF8.GetString(bodyBytes);
                    lock (requests) requests.Add((method, path, auth, reqBody));
                    var (status, body) = Responder(method, path);
                    string reason = status switch
                    {
                        200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden",
                        404 => "Not Found", 409 => "Conflict", 500 => "Internal Server Error", _ => "Status"
                    };
                    var payload = Encoding.UTF8.GetBytes(body ?? "");
                    string responseHead = $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(responseHead));
                    await stream.WriteAsync(payload);
                }
                catch { }
            }
        }

        public void Dispose()
        {
            try { cts.Cancel(); } catch { }
            try { listener.Stop(); } catch { }
            cts.Dispose();
        }
    }

    [Theory]
    [InlineData("/v1/volume", "{}")]
    [InlineData("/v1/volume", """{"value":null}""")]
    [InlineData("/v1/volume", """{"value":"x"}""")]
    [InlineData("/v1/volume", """{"value":1.5}""")]
    [InlineData("/v1/volume", """{"value":true}""")]
    [InlineData("/v1/volume", "[]")]
    [InlineData("/v1/volume", "")]
    [InlineData("/v1/volume", """{"value":3000000000}""")]
    [InlineData("/v1/latency", "{}")]
    [InlineData("/v1/latency", """{"value":null}""")]
    [InlineData("/v1/latency", """{"value":"x"}""")]
    [InlineData("/v1/latency", """{"value":1.5}""")]
    [InlineData("/v1/latency", """{"value":false}""")]
    [InlineData("/v1/latency", "123")]
    [InlineData("/v1/latency", "{bad json")]
    public async Task StrictValueEndpointsRejectInvalidBodiesWithoutCallingHandler(string path, string body)
    {
        var (http, _, fake, server) = await CreatePairedServerAsync();
        using (http) using (server)
        {
            var resp = await http.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.TryGetProperty("error", out _));
            Assert.Equal(0, fake.VolumeCalls);
            Assert.Equal(0, fake.LatencyCalls);
            Assert.Equal(50, fake.Volume);
            Assert.Equal(240, fake.Latency);
        }
    }

    [Fact]
    public async Task StrictValueEndpointsAcceptAndClampValidIntegers()
    {
        var (http, _, fake, server) = await CreatePairedServerAsync();
        using (http) using (server)
        {
            Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/v1/volume", JsonContent("""{"value":72}"""))).StatusCode);
            Assert.Equal(72, fake.Volume);
            Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/v1/volume", JsonContent("""{"value":-9}"""))).StatusCode);
            Assert.Equal(0, fake.Volume);
            Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/v1/volume", JsonContent("""{"value":999}"""))).StatusCode);
            Assert.Equal(100, fake.Volume);
            Assert.Equal(3, fake.VolumeCalls);

            Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/v1/latency", JsonContent("""{"value":180}"""))).StatusCode);
            Assert.Equal(180, fake.Latency);
            Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/v1/latency", JsonContent("""{"value":9999}"""))).StatusCode);
            Assert.Equal(2000, fake.Latency);
            Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/v1/latency", JsonContent("""{"value":-5}"""))).StatusCode);
            Assert.Equal(0, fake.Latency);
            Assert.Equal(3, fake.LatencyCalls);
        }
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("[]")]
    [InlineData("123")]
    [InlineData("true")]
    [InlineData("\"text\"")]
    [InlineData("""{"id":123}""")]
    [InlineData("""{"id":true}""")]
    [InlineData("""{"id":""}""")]
    [InlineData("""{"id":"   "}""")]
    [InlineData("""{"force":"true"}""")]
    [InlineData("""{"force":1}""")]
    [InlineData("""{"force":null}""")]
    public async Task StrictConnectRejectsMalformedBodiesWithoutCallingHandler(string body)
    {
        var (http, _, fake, server) = await CreatePairedServerAsync();
        using (http) using (server)
        {
            var resp = await http.PostAsync("/v1/connect", new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            Assert.Equal(0, fake.ConnectCalls);
            Assert.False(fake.Active);
        }
    }

    [Fact]
    public async Task StrictConnectAllowsDefaultEmptyAndValidatedFields()
    {
        var (http, _, fake, server) = await CreatePairedServerAsync();
        using (http) using (server)
        {
            Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/v1/connect", JsonContent("{}"))).StatusCode);
            Assert.Equal(1, fake.ConnectCalls);
            Assert.Null(fake.LastConnectId);
            Assert.False(fake.LastForce);

            Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/v1/connect", JsonContent(""))).StatusCode);
            Assert.Equal(2, fake.ConnectCalls);

            Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/v1/connect", JsonContent("""{"id":null}"""))).StatusCode);
            Assert.Equal(3, fake.ConnectCalls);

            Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/v1/connect", JsonContent("""{"id":"hp-9","force":true}"""))).StatusCode);
            Assert.Equal(4, fake.ConnectCalls);
            Assert.Equal("hp-9", fake.LastConnectId);
            Assert.True(fake.LastForce);
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"receiver_id":""}""")]
    [InlineData("""{"receiver_id":"   "}""")]
    [InlineData("""{"receiver_id":null}""")]
    [InlineData("""{"receiver_id":99}""")]
    [InlineData("{bad")]
    [InlineData("[]")]
    public async Task StrictHandoffReleaseRejectsMissingOrBlankReceiver(string body)
    {
        var (http, _, fake, server) = await CreatePairedServerAsync();
        using (http) using (server)
        {
            var resp = await http.PostAsync("/v1/handoff-release", JsonContent(body));
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            Assert.Equal(0, fake.ReleaseCalls);
            Assert.False(fake.Active);
        }
    }

    [Fact]
    public async Task StrictHandoffReleasePassesValidatedReceiverId()
    {
        var (http, _, fake, server) = await CreatePairedServerAsync();
        using (http) using (server)
        {
            fake.Active = true;
            fake.Streaming = true;
            var resp = await http.PostAsync("/v1/handoff-release", JsonContent("""{"receiver_id":"hp-7"}"""));
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal(1, fake.ReleaseCalls);
            Assert.Equal("hp-7", fake.LastReleaseId);
        }
    }

    [Theory]
    [InlineData("Content-Length: abc\r\n", 1, 400)]
    [InlineData("Content-Length: -5\r\n", 1, 400)]
    [InlineData("Content-Length: 1abc\r\n", 1, 400)]
    [InlineData("Content-Length: 10\r\nContent-Length: 20\r\n", 20, 400)]
    [InlineData("Content-Length: 10, 11\r\n", 11, 400)]
    [InlineData("Content-Length: 999999999999999999999999\r\n", 0, 400)]
    [InlineData("Content-Length: 9000\r\n", 0, 413)]
    public async Task MalformedOrMismatchedContentLengthRejectedBeforeHandler(string clHeaders, int bodyBytesToSend, int expectedStatus)
    {
        var (http, _, fake, server) = await CreatePairedServerAsync();
        using (http) using (server)
        {
            string token = http.DefaultRequestHeaders.Authorization!.Parameter!;
            string body = new('a', bodyBytesToSend);
            string raw = $"POST /v1/volume HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer {token}\r\nContent-Type: application/json\r\n{clHeaders}\r\n{body}";
            var resp = await SendRawRequestAsync(server.Port, raw);
            Assert.Equal(expectedStatus, StatusCodeOf(resp));
            Assert.Equal(0, fake.VolumeCalls);
        }
    }

    [Fact]
    public async Task MatchingDuplicateContentLengthIsAccepted()
    {
        var (http, _, fake, server) = await CreatePairedServerAsync();
        using (http) using (server)
        {
            string token = http.DefaultRequestHeaders.Authorization!.Parameter!;
            const string body = "{\"value\":5}";
            string raw = $"POST /v1/volume HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer {token}\r\nContent-Type: application/json\r\nContent-Length: 11\r\ncontent-length: 11\r\n\r\n{body}";
            var resp = await SendRawRequestAsync(server.Port, raw);
            Assert.Equal(200, StatusCodeOf(resp));
            Assert.Equal(1, fake.VolumeCalls);
            Assert.Equal(5, fake.Volume);
        }
    }

    [Fact]
    public async Task SlowHandlerReturns504JsonInsteadOfHangingOrBareEof()
    {
        var fake = new FakeHandler("123456");
        fake.Clients.Add(new LanPairedClient("c1", "T", "test", LanControlAuth.HashToken(TestToken), DateTime.UtcNow));
        fake.OnConnect = () => new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        using var server = new LanControlServer(fake, port: 0, handlerTimeout: TimeSpan.FromMilliseconds(250));
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}"), Timeout = TimeSpan.FromSeconds(5) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestToken);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var resp = await http.PostAsync("/v1/connect", JsonContent("{}"));
        sw.Stop();
        Assert.Equal(HttpStatusCode.GatewayTimeout, resp.StatusCode);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3));
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task ThrowingHandlerReturns500JsonAndNeverLeaksTokenOrPin()
    {
        var logs = new List<string>();
        var fake = new FakeHandler("654321");
        fake.Clients.Add(new LanPairedClient("c1", "T", "test", LanControlAuth.HashToken(TestToken), DateTime.UtcNow));
        fake.OnSetVolume = _ => Task.FromException<string?>(new InvalidOperationException($"boom {TestToken} pin=654321"));
        using var server = new LanControlServer(fake, msg => { lock (logs) logs.Add(msg); }, port: 0);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestToken);
        var resp = await http.PostAsync("/v1/volume", JsonContent("""{"value":50}"""));
        Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);
        string text = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        Assert.True(doc.RootElement.TryGetProperty("error", out _));
        Assert.DoesNotContain(TestToken, text);
        Assert.DoesNotContain("654321", text);
        Assert.DoesNotContain("boom", text);
        Assert.NotEmpty(logs);
        Assert.All(logs, l => { Assert.DoesNotContain(TestToken, l); Assert.DoesNotContain("654321", l); });
    }

    [Fact]
    public async Task PairPersistenceFailureReturns503AndDoesNotIssueToken()
    {
        var fake = new FakeHandler("123456") { AddException = new InvalidOperationException("disk full pin=123456") };
        using var server = new LanControlServer(fake, port: 0);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
        var resp = await http.PostAsync("/pair", JsonContent("""{"pin":"123456","client_id":"c1"}"""));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        string text = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        Assert.False(doc.RootElement.TryGetProperty("token", out _));
        Assert.DoesNotContain("disk full", text);
        Assert.Empty(fake.Clients);
    }

    [Fact]
    public async Task StateIncludesStreamingSessionActivePacketsAndLatencyFieldsAnd401Works()
    {
        var (http, _, fake, server) = await CreatePairedServerAsync();
        using (http) using (server)
        {
            fake.Active = true;
            fake.Streaming = true;
            fake.SessionActive = true;
            fake.Status = "正在播放";
            using var doc = JsonDocument.Parse(await http.GetStringAsync("/v1/state"));
            var root = doc.RootElement;
            Assert.True(root.GetProperty("active").GetBoolean());
            Assert.True(root.GetProperty("streaming").GetBoolean());
            Assert.True(root.GetProperty("session_active").GetBoolean());
            Assert.Equal(321, root.GetProperty("packets_sent").GetInt64());
            Assert.Equal(240, root.GetProperty("target_latency_ms").GetInt32());
            Assert.Equal(240, root.GetProperty("applied_latency_ms").GetInt32());

            using var unauth = new HttpClient { BaseAddress = http.BaseAddress };
            Assert.Equal(HttpStatusCode.Unauthorized, (await unauth.GetAsync("/v1/state")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await unauth.PostAsync("/v1/volume", JsonContent("""{"value":10}"""))).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await unauth.PostAsync("/v1/latency", JsonContent("""{"value":180}"""))).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await unauth.PostAsync("/v1/handoff-release", JsonContent("""{"receiver_id":"hp-1"}"""))).StatusCode);
            Assert.Equal(0, fake.VolumeCalls);
        }
    }

    [Fact]
    public void PinRateLimiterNormalizesKeysConsistently()
    {
        var limiter = new PinRateLimiter(maxFailures: 2, window: TimeSpan.FromMinutes(1), lockout: TimeSpan.FromMinutes(1));
        limiter.RecordFailure(" 10.0.0.5 ");
        Assert.False(limiter.IsLockedOut("10.0.0.5"));
        limiter.RecordFailure("10.0.0.5");
        Assert.True(limiter.IsLockedOut(" 10.0.0.5 "));
        limiter.RecordSuccess("10.0.0.5");
        Assert.False(limiter.IsLockedOut("10.0.0.5"));
        limiter.RecordFailure("10.0.0.5");
        Assert.False(limiter.IsLockedOut(" 10.0.0.5 "));
        limiter.RecordSuccess("10.0.0.5");
    }

    [Fact]
    public void PinRateLimiterPrunesExpiredEntries()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var limiter = new PinRateLimiter(maxFailures: 2, window: TimeSpan.FromSeconds(10), lockout: TimeSpan.FromSeconds(3), clock: () => now);
        var field = typeof(PinRateLimiter).GetField("entries", BindingFlags.Instance | BindingFlags.NonPublic)!;
        int Count()
        {
            object dict = field.GetValue(limiter)!;
            return (int)dict.GetType().GetProperty("Count")!.GetValue(dict)!;
        }

        limiter.RecordFailure("Key-A");
        limiter.RecordFailure("key-a");
        Assert.True(limiter.IsLockedOut("KEY-A"));
        Assert.Equal(1, Count());

        now = now.AddSeconds(4);
        Assert.False(limiter.IsLockedOut("key-a"));
        Assert.Equal(0, Count());

        limiter.RecordFailure("Key-B");
        Assert.Equal(1, Count());
        now = now.AddSeconds(11);
        Assert.False(limiter.IsLockedOut("key-b"));
        Assert.Equal(0, Count());
    }

    static string RemoteStateJson(string deviceId, bool active, bool? streaming = true, string status = "Playing")
    {
        var fields = new Dictionary<string, object?>
        {
            ["device_id"] = deviceId,
            ["device_name"] = "Remote PC",
            ["platform"] = "windows",
            ["active"] = active,
            ["status"] = status,
            ["latency_ms"] = 200,
            ["devices"] = Array.Empty<object>()
        };
        if (streaming.HasValue) fields["streaming"] = streaming.Value;
        return JsonSerializer.Serialize(fields);
    }

    static LanSavedPeer SavedPeer(string deviceId, int port) =>
        new(deviceId, "Remote PC", "windows", "127.0.0.1", port, TestToken);

    [Fact]
    public async Task PeerManagerPrefersBeaconAndAdoptsVerifiedNewEndpoint()
    {
        using var stub = new StubHttpServer();
        stub.Responder = (method, path) => path == "/v1/state"
            ? (200, RemoteStateJson("peer-1", true, true))
            : (200, "{}");
        stub.Start();
        using var mgr = new LanPeerManager(() => "local-pc", () => "Local", () => 47892);
        mgr.RecordBeacon("peer-1", "Remote PC", "windows", "127.0.0.1", stub.Port);
        var peer = SavedPeer("peer-1", 1);

        var st = await mgr.RefreshPeerAsync(peer);
        Assert.NotNull(st);
        Assert.True(st!.Streaming);
        var snapshot = Assert.Single(mgr.BuildSnapshots([peer]));
        Assert.True(snapshot.Online);
        Assert.True(snapshot.Active);
        Assert.Equal(stub.Port, snapshot.Port);
        Assert.Equal($"Bearer {TestToken}", stub.Requests.First(r => r.Path == "/v1/state").Authorization);
    }

    [Fact]
    public async Task PeerManagerRejectsMismatchedDeviceIdWithoutApplyingResponse()
    {
        using var stub = new StubHttpServer();
        stub.Responder = (_, path) => path == "/v1/state"
            ? (200, JsonSerializer.Serialize(new { device_id = "intruder", active = true, streaming = true, status = "INTRUDER_STATE" }))
            : (200, "{}");
        stub.Start();
        using var mgr = new LanPeerManager(() => "local-pc", () => "Local", () => 47892);
        var peer = SavedPeer("peer-1", stub.Port);
        Assert.Null(await mgr.RefreshPeerAsync(peer));
        var snapshot = Assert.Single(mgr.BuildSnapshots([peer]));
        Assert.False(snapshot.Online);
        Assert.False(snapshot.Active);
        Assert.NotEqual("INTRUDER_STATE", snapshot.Status);
    }

    [Fact]
    public async Task PeerManagerStateCacheExpiresAfterTtlAndNeverShowsStaleActive()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        using var stub = new StubHttpServer();
        stub.Responder = (_, path) => path == "/v1/state"
            ? (200, RemoteStateJson("peer-1", true, true))
            : (200, "{}");
        stub.Start();
        using var mgr = new LanPeerManager(() => "local-pc", () => "Local", () => 47892, TimeSpan.FromSeconds(15), () => now);
        var peer = SavedPeer("peer-1", stub.Port);
        await mgr.RefreshPeerAsync(peer);
        Assert.True(Assert.Single(mgr.BuildSnapshots([peer])).Active);

        now = now.AddSeconds(16);
        var stale = Assert.Single(mgr.BuildSnapshots([peer]));
        Assert.False(stale.Online);
        Assert.False(stale.Active);
        Assert.Contains("last known", stale.Status);

        mgr.RecordBeacon("peer-1", "Remote PC", "windows", "127.0.0.1", stub.Port);
        var beaconOnly = Assert.Single(mgr.BuildSnapshots([peer]));
        Assert.True(beaconOnly.Online);
        Assert.False(beaconOnly.Active);
        Assert.Contains("pending refresh", beaconOnly.Status);
    }

    [Fact]
    public async Task LegacyAndroidStateWithoutStreamingFallsBackToActive()
    {
        using var stub = new StubHttpServer();
        stub.Responder = (_, _) => (200, RemoteStateJson("peer-1", true, null, "Android playing"));
        stub.Start();
        using var mgr = new LanPeerManager(() => "local-pc", () => "Local", () => 47892);
        var st = await mgr.RefreshPeerAsync(SavedPeer("peer-1", stub.Port));
        Assert.NotNull(st);
        Assert.True(st!.Active);
        Assert.True(st.Streaming);
        Assert.True(st.SessionActive);
        Assert.NotNull(st.Devices);
    }

    [Fact]
    public async Task PingAsyncRejectsNonPrivateHostsAndHandlesNonJson()
    {
        using var stub = new StubHttpServer();
        bool returnJson = true;
        stub.Responder = (_, path) => path == "/ping"
            ? (200, returnJson ? """{"app":"AirToss","device_id":"dev-p","protocol":1}""" : "not-json<")
            : (200, "{}");
        stub.Start();
        using var mgr = new LanPeerManager(() => "local-pc", () => "Local", () => 47892);
        await Assert.ThrowsAsync<ArgumentException>(() => mgr.PingAsync("8.8.8.8", stub.Port));
        await Assert.ThrowsAsync<ArgumentException>(() => mgr.PingAsync("172.32.1.1", stub.Port));
        await Assert.ThrowsAsync<ArgumentException>(() => mgr.PingAsync("192.168.1.2", 0));

        var reply = await mgr.PingAsync("127.0.0.1", stub.Port);
        Assert.NotNull(reply);
        Assert.Equal("dev-p", reply!.DeviceId);
        returnJson = false;
        Assert.Null(await mgr.PingAsync("127.0.0.1", stub.Port));
    }

    [Fact]
    public async Task PairAsyncReturnsCleanChineseErrorsAndChecksProtocolAndToken()
    {
        int status = 403;
        string body = """{"error":"PIN 123456 was wrong"}""";
        using var stub = new StubHttpServer();
        stub.Responder = (_, path) => path == "/pair" ? (status, body) : (200, "{}");
        stub.Start();
        using var mgr = new LanPeerManager(() => "local-pc", () => "Local", () => 47892);

        var badPin = await Assert.ThrowsAsync<InvalidOperationException>(() => mgr.PairAsync("127.0.0.1", stub.Port, "123456"));
        Assert.Contains("pairing code", badPin.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("123456", badPin.Message);

        status = 200;
        body = "<html>not airtoss</html>";
        var nonJson = await Assert.ThrowsAsync<InvalidOperationException>(() => mgr.PairAsync("127.0.0.1", stub.Port, "123456"));
        Assert.Contains("JSON", nonJson.Message);
        Assert.DoesNotContain("JsonException", nonJson.Message);

        body = """{"protocol":2,"token":"top-secret-token-xyz","device_id":"d1"}""";
        var proto = await Assert.ThrowsAsync<InvalidOperationException>(() => mgr.PairAsync("127.0.0.1", stub.Port, "123456"));
        Assert.Contains("protocol version", proto.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("top-secret-token-xyz", proto.Message);

        body = """{"token":"","device_id":"d1"}""";
        var noToken = await Assert.ThrowsAsync<InvalidOperationException>(() => mgr.PairAsync("127.0.0.1", stub.Port, "123456"));
        Assert.Contains("authorization token", noToken.Message);

        body = """{"protocol":1,"token":"good-token","device_id":"d1","device_name":"PC","platform":"windows"}""";
        var paired = await mgr.PairAsync("127.0.0.1", stub.Port, "123456");
        Assert.Equal("good-token", paired.Token);
        Assert.Equal("d1", paired.DeviceId);
        Assert.Equal(stub.Port, paired.Port);
    }

    [Fact]
    public async Task HandoffReleaseViaManagerVerifiesRemoteNoLongerActive()
    {
        bool stillPlaying = true;
        using var stub = new StubHttpServer();
        stub.Responder = (_, path) => path == "/v1/state"
            ? (200, RemoteStateJson("peer-1", stillPlaying, stillPlaying))
            : (200, "{}");
        stub.Start();
        using var mgr = new LanPeerManager(() => "local-pc", () => "Local", () => 47892);
        var peer = SavedPeer("peer-1", stub.Port);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            mgr.SendPostAsync(peer, "/v1/handoff-release", new { receiver_id = "hp-1" }));
        stillPlaying = false;
        var released = await mgr.SendPostAsync(peer, "/v1/handoff-release", new { receiver_id = "hp-1" });
        Assert.NotNull(released);
        Assert.False(released!.Active);
    }
}
