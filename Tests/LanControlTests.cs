using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AirToss;
using AirToss.Core;
using Xunit;

namespace AirToss.Tests;

public sealed class LanControlTests
{
    sealed class FakeHandler(string pin) : ILanControlHandler
    {
        public string DeviceId => "win-test-1";
        public string DeviceName => "Test PC";
        public string Platform => "windows";
        public string ExpectedPin => pin;
        public List<LanPairedClient> Clients { get; } = [];
        public bool Active { get; set; }
        public string? CurrentId { get; set; }
        public int Volume { get; set; } = 50;
        public int Latency { get; set; } = 240;
        public bool ReleasedCalled { get; set; }

        public IReadOnlyList<LanPairedClient> GetPairedClients() => Clients.ToArray();
        public LanPairedClient AddPairedClient(LanPairedClient client)
        {
            Clients.RemoveAll(c => c.ClientId == client.ClientId);
            Clients.Add(client);
            return client;
        }
        public LanRemoteState GetState() => new(
            DeviceId, DeviceName, Platform, Active, Active ? "正在播放" : "未连接",
            CurrentId, Active ? "HomePod mini" : null, Volume, Latency,
            [new LanRemoteDevice("hp-1", "HomePod mini", false, false)]);

        public Task<string?> ConnectAsync(string? receiverId, bool force)
        {
            Active = true;
            CurrentId = receiverId ?? "hp-1";
            return Task.FromResult<string?>(null);
        }
        public Task<string?> DisconnectAsync()
        {
            Active = false;
            CurrentId = null;
            return Task.FromResult<string?>(null);
        }
        public Task<string?> ReleaseForHandoffAsync(string? receiverId)
        {
            ReleasedCalled = true;
            Active = false;
            CurrentId = null;
            return Task.FromResult<string?>(null);
        }
        public Task<string?> SetVolumeAsync(int volume)
        {
            Volume = volume;
            return Task.FromResult<string?>(null);
        }
        public Task<string?> ToggleMuteAsync() => Task.FromResult<string?>(null);
        public Task<string?> SetLatencyAsync(int latencyMs)
        {
            Latency = latencyMs;
            return Task.FromResult<string?>(null);
        }
        public bool LatencyConflict { get; set; }
        public HubEventRing Events { get; } = new(32);
        public Task<LanLatencyOutcome> SetLatencyWithOptionsAsync(int latencyMs, string? requestId, long? expectedRevision)
        {
            if (LatencyConflict || expectedRevision is < 10)
                return Task.FromResult(new LanLatencyOutcome("状态版本冲突", true, 99L));
            Latency = latencyMs;
            return Task.FromResult(new LanLatencyOutcome(null, false, null));
        }
        public HubEventBatch GetEventBatch(long afterEventId) => Events.ReadAfter(afterEventId);
    }

    [Fact]
    public async Task LatencyIdempotencyRevisionAndEventResumeEndpointsWork()
    {
        var fake = new FakeHandler("123456");
        fake.Events.Publish("state", "{\"targetMs\":240}", 10, isTelemetry: false);
        using var server = new LanControlServer(fake, port: 0, rateLimiter: new PinRateLimiter(maxFailures: 5));
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
        var pair = await http.PostAsync("/pair", new StringContent(
            """{"pin":"123456","client_id":"c1","client_name":"Client","platform":"test"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, pair.StatusCode);
        using var pairDoc = JsonDocument.Parse(await pair.Content.ReadAsStringAsync());
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", pairDoc.RootElement.GetProperty("token").GetString());

        var pingJson = await http.GetStringAsync("/ping");
        using (var pingDoc = JsonDocument.Parse(pingJson))
        {
            Assert.Equal(2, pingDoc.RootElement.GetProperty("max_hub_protocol").GetInt32());
            Assert.True(pingDoc.RootElement.GetProperty("hub_capabilities").GetArrayLength() > 0);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync("/v1/latency",
            new StringContent("""{"value":200,"expected_revision":"bad"}""", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync("/v1/latency",
            new StringContent("""{"value":200,"request_id":""}""", Encoding.UTF8, "application/json"))).StatusCode);

        var ok = await http.PostAsync("/v1/latency",
            new StringContent("""{"value":220,"request_id":"r-1","expected_revision":12}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        using (var okDoc = JsonDocument.Parse(await ok.Content.ReadAsStringAsync()))
        {
            Assert.True(okDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(okDoc.RootElement.TryGetProperty("state", out _));
        }

        fake.LatencyConflict = true;
        var conflict = await http.PostAsync("/v1/latency",
            new StringContent("""{"value":220,"expected_revision":5}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using (var cDoc = JsonDocument.Parse(await conflict.Content.ReadAsStringAsync()))
        {
            Assert.True(cDoc.RootElement.GetProperty("conflict").GetBoolean());
            Assert.Equal(99, cDoc.RootElement.GetProperty("current_revision").GetInt64());
            Assert.True(cDoc.RootElement.TryGetProperty("state", out _));
        }

        fake.Clients.RemoveAll(c => c.ClientId == "c1");
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/v1/state")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/v1/events")).StatusCode);

        using var freshClient = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
        var c2 = await freshClient.PostAsync("/pair", new StringContent(
            """{"pin":"123456","client_id":"c2","client_name":"Client2","platform":"test"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, c2.StatusCode);
        using var c2Doc = JsonDocument.Parse(await c2.Content.ReadAsStringAsync());
        freshClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", c2Doc.RootElement.GetProperty("token").GetString());
        Assert.Equal(HttpStatusCode.OK, (await freshClient.GetAsync("/v1/state")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/v1/state")).StatusCode);

        var evJson = await freshClient.GetStringAsync("/v1/events?after=0");
        using (var evDoc = JsonDocument.Parse(evJson))
        {
            Assert.False(evDoc.RootElement.GetProperty("resync_required").GetBoolean());
            Assert.True(evDoc.RootElement.GetProperty("events").GetArrayLength() >= 1);
        }
    }

    [Fact]
    public async Task PairAuthStateControlAndHandoffWorkEndToEnd()
    {
        var fake = new FakeHandler("123456");
        var limiter = new PinRateLimiter(maxFailures: 3);
        using var server = new LanControlServer(fake, port: 0, rateLimiter: limiter);
        Assert.True(server.Port > 0);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };

        // 1. Public ping exposes non-secret metadata
        var ping = await http.GetStringAsync("/ping");
        using var pingDoc = JsonDocument.Parse(ping);
        Assert.Equal("AirToss", pingDoc.RootElement.GetProperty("app").GetString());
        Assert.Equal("win-test-1", pingDoc.RootElement.GetProperty("device_id").GetString());
        Assert.True(pingDoc.RootElement.GetProperty("requires_pair").GetBoolean());

        // 2. Unauthenticated /v1/state returns 401
        var unauth = await http.GetAsync("/v1/state");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        // 3. Wrong PIN returns 403
        var wrongResp = await http.PostAsync("/pair", new StringContent(
            """{"pin":"000000","client_id":"pixel-1","client_name":"Pixel","platform":"android"}""",
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, wrongResp.StatusCode);

        // 4. Correct PIN pairs cleanly and returns bearer token
        var pairResp = await http.PostAsync("/pair", new StringContent(
            """{"pin":"123456","client_id":"pixel-1","client_name":"Pixel","platform":"android"}""",
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, pairResp.StatusCode);
        using var pairDoc = JsonDocument.Parse(await pairResp.Content.ReadAsStringAsync());
        var token = pairDoc.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.Single(fake.Clients);

        // 5. Authenticated connect, volume, latency, state, and handoff release
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/v1/connect",
            new StringContent("""{"id":"hp-1","force":true}""", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/v1/volume",
            new StringContent("""{"value":72}""", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/v1/latency",
            new StringContent("""{"value":180}""", Encoding.UTF8, "application/json"))).StatusCode);

        var st = await http.GetStringAsync("/v1/state");
        using var stDoc = JsonDocument.Parse(st);
        Assert.True(stDoc.RootElement.GetProperty("active").GetBoolean());
        Assert.Equal(72, stDoc.RootElement.GetProperty("volume").GetInt32());
        Assert.Equal(180, stDoc.RootElement.GetProperty("latency_ms").GetInt32());

        var rel = await http.PostAsync("/v1/handoff-release",
            new StringContent("""{"receiver_id":"hp-1"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, rel.StatusCode);
        Assert.True(fake.ReleasedCalled);
        Assert.False(fake.Active);

        // 6. Revoking paired client immediately invalidates bearer token
        fake.Clients.Clear();
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/v1/state")).StatusCode);
    }

    [Fact]
    public async Task PairRateLimiterLocksOutAfterRepeatedFailures()
    {
        var fake = new FakeHandler("654321");
        var limiter = new PinRateLimiter(maxFailures: 2);
        using var server = new LanControlServer(fake, port: 0, rateLimiter: limiter);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };

        for (int i = 0; i < 2; i++)
        {
            var r = await http.PostAsync("/pair", new StringContent(
                """{"pin":"111111","client_id":"bad","client_name":"Bad","platform":"android"}""",
                Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }
        var locked = await http.PostAsync("/pair", new StringContent(
            """{"pin":"654321","client_id":"bad","client_name":"Bad","platform":"android"}""",
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
    }
}
