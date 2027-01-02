using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using AirToss.Core;
using Xunit;
namespace AirToss.Tests;

public sealed class SessionTests
{
    private static Receiver Pod(string id = "a") => new(id, id, "127.0.0.1");
    private static AppSettings Settings() => new() { AutoConnectOnDiscover = false, ForceReconnect = false, MasterVolume = 10 };
    private static readonly SessionTiming Fast = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10));
    [Fact]
    public async Task ExperimentalDelayChangesWithoutRestartInRange()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.LatencyMode = "custom"; settings.CustomBufferMs = 180;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(120, process.Commands.Single(c => c.Command == "start").Parameters.Number("latency_ms"));
        Assert.Equal(60, process.Commands.Single(c => c.Command == "start").Parameters.Number("initial_extra_ms"));
        foreach (int delay in new[] { 240, 300, 500, 120, 180, 237 }) { settings.CustomBufferMs = delay; await controller.UpdateSettingsAsync(settings); }
        Assert.Equal(1, factory.OpenCount);
        var commands = process.Commands.Where(c => c.Command == "set_latency").ToArray();
        Assert.Equal(new double?[] { 120, 180, 380, 0, 60, 117 }, commands.Select(c => c.Parameters.Number("extra_ms")).ToArray());
        Assert.DoesNotContain(process.Commands, c => c.Command == "experimental_delay");
    }
    [Theory]
    [InlineData(120, "auto", 100, 20)]
    [InlineData(158, "auto", 100, 58)]
    [InlineData(180, "auto", 120, 60)]
    [InlineData(240, "auto", 120, 120)]
    [InlineData(300, "auto", 120, 180)]
    [InlineData(500, "auto", 120, 380)]
    [InlineData(2000, "auto", 120, 1880)]
    [InlineData(180, "240", 120, 60)]
    [InlineData(300, "240", 240, 60)]
    public async Task StartupSplitsTargetBetweenReceiverAndLocalBuffer(int target, string protection, int expectedReceiver, int expectedLocal)
    {
        var process = new FakeConnection { CapsMaxExtra = 2000 };
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast);
        var settings = Settings();
        settings.LatencyMode = "custom";
        settings.CustomBufferMs = target;
        settings.NetworkProtectionProfile = protection;

        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);

        var start = process.Commands.Single(c => c.Command == "start").Parameters;
        Assert.Equal(expectedReceiver, start.Number("latency_ms"));
        Assert.Equal(expectedLocal, start.Number("initial_extra_ms"));
    }

    [Theory]
    [InlineData(300)]
    [InlineData(180)]
    public async Task ChangingNetworkProtectionRenegotiatesReceiverBuffer(int initialDelay)
    {
        var first = new FakeConnection();
        var second = new FakeConnection();
        var factory = new FakeFactory(first, second);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings();
        settings.LatencyMode = "custom";
        settings.CustomBufferMs = initialDelay;
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(120, first.Commands.Single(c => c.Command == "start").Parameters.Number("latency_ms"));

        settings.CustomBufferMs = 300;
        settings.NetworkProtectionProfile = "240";
        await controller.UpdateSettingsAsync(settings);

        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(2, factory.OpenCount);
        Assert.DoesNotContain(first.Commands, c => c.Command == "set_latency");
        var start = second.Commands.Single(c => c.Command == "start");
        Assert.Equal(240, start.Parameters.Number("latency_ms"));
        Assert.Equal(60, start.Parameters.Number("initial_extra_ms"));
    }

    [Fact]
    public async Task StartIsNonblockingAndStopCancelsPendingConnection()
    {
        var process = new FakeConnection(false); var factory = new FakeFactory(process); await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings()).WaitAsync(TimeSpan.FromSeconds(1)); await process.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(PlaybackState.Connecting, controller.Snapshot.State); await controller.StopAsync(); Assert.True(process.Disposed); Assert.Equal(PlaybackState.Idle, controller.Snapshot.State);
    }
    [Fact]
    public async Task GainPrecedesAudioAndIgnoresLegacyReceiverVolume()
    {
        var process = new FakeConnection(); await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.Options("a").Volume = 25; await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var command = process.Commands.Single(c => c.Command == "start"); Assert.Equal(.1, command.Parameters.Number("gain")); Assert.Equal(120, command.Parameters.Number("latency_ms"));
        Assert.Equal(44100, command.Parameters.Number("sample_rate"));
        Assert.Equal(JsonValueKind.Array, command.Parameters.GetProperty("peers")[0].GetProperty("codecs").ValueKind);
    }
    [Fact]
    public async Task ChangingStreamRateRestartsSessionWithNewRate()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var factory = new FakeFactory(first, second); await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.StreamSampleRate = "48000";
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(48000, first.Commands.Single(c => c.Command == "start").Parameters.Number("sample_rate"));
        Assert.Equal(48000, controller.Snapshot.StreamRate);
        settings.StreamSampleRate = "44100"; await controller.UpdateSettingsAsync(settings); await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(2, factory.OpenCount); Assert.Equal(44100, second.Commands.Single(c => c.Command == "start").Parameters.Number("sample_rate"));
    }
    [Fact]
    public async Task SwitchingWaitsForPreviousCleanupAndRejectsStaleEvents()
    {
        var first = new FakeConnection(); var second = new FakeConnection(false); var factory = new FakeFactory(first, second); await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        await controller.StartAsync(Pod("b"), Settings()); await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(1)); Assert.True(first.Disposed);
        second.Emit("error", session: first.Session, message: "stale"); second.Emit("streaming"); await Until(() => controller.Snapshot.State == PlaybackState.Streaming); Assert.Equal("b", controller.Snapshot.Receiver!.Id);
    }
    [Fact]
    public async Task SwitchDuringFailureWaitsForDispose()
    {
        var first = new FakeConnection { BlockDispose = new(TaskCreationOptions.RunContinuationsAsynchronously) }; var second = new FakeConnection(); await using var controller = new SessionController(new FakeFactory(first, second), new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        first.Emit("error", message: "peer disconnected"); await first.Disposing.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var change = controller.StartAsync(Pod("b"), Settings()); Assert.False(second.Started.Task.IsCompleted); first.BlockDispose.SetResult(); await change; await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(1)); Assert.True(first.Disposed);
    }
    [Fact]
    public async Task ReconnectCleansOldProcessAndUsesFreshSession()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var audio = new FakeAudio(); await using var controller = new SessionController(new FakeFactory(first, second), audio, timing: Fast);
        var settings = Settings(); settings.ForceReconnect = true; settings.MaxReconnectAttempts = 1;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming); first.Emit("error", message: "network lost");
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(2)); Assert.True(first.Disposed); Assert.NotEqual(first.Session, second.Session);
    }
    [Fact]
    public async Task AuthenticationFailureDoesNotReconnect()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process); await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.ForceReconnect = true; await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.Emit("error", message: "authentication signature verification failed"); await Until(() => process.Disposed && controller.Snapshot.State == PlaybackState.Error); Assert.Equal(1, factory.OpenCount); Assert.Equal(PlaybackState.Error, controller.Snapshot.State);
    }
    [Fact]
    public async Task ConnectionTimeoutBecomesActionableError()
    {
        var process = new FakeConnection(false); await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast with { Connect = TimeSpan.FromMilliseconds(60) });
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Error); Assert.Contains("timed out", controller.Snapshot.Message); await Until(() => process.Disposed);
    }
    [Fact]
    public async Task ApplyingEndpointAndLatencyRestartsOnceVolumeDoesNotRestart()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var factory = new FakeFactory(first, second); await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        settings.CaptureMode = "endpoint"; settings.CaptureEndpoint = "device-id"; settings.LatencyMode = "buffered"; await controller.UpdateSettingsAsync(settings); await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(2, factory.OpenCount); Assert.Equal("device-id", second.Commands.Single(c => c.Command == "start").Parameters.Text("capture_endpoint"));
        settings.MasterVolume = 20; await controller.UpdateSettingsAsync(settings); Assert.Equal(2, factory.OpenCount); Assert.Contains(second.Commands, c => c.Command == "set_gain" && c.Parameters.Number("gain") == .2);
    }
    [Fact]
    public async Task StopAndFailedSessionRestoreMute()
    {
        var process = new FakeConnection(); var audio = new FakeAudio(); await using var controller = new SessionController(new FakeFactory(process), audio, timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => audio.Muted); process.Emit("error", message: "peer closed"); await Until(() => process.Disposed && controller.Snapshot.State == PlaybackState.Error); Assert.False(audio.Muted);
    }
    [Fact]
    public async Task TurningOffMuteWhileStreamingRestoresImmediately()
    {
        var process = new FakeConnection(); var audio = new FakeAudio(); await using var controller = new SessionController(new FakeFactory(process), audio, timing: Fast);
        var settings = Settings(); await controller.StartAsync(Pod(), settings); await Until(() => audio.Muted); settings.MuteWhileStreaming = false; await controller.UpdateSettingsAsync(settings); Assert.False(audio.Muted);
    }
    [Fact]
    public async Task SilentMetricsEnterStandbyWithoutRestart()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process); await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.StandbyEnabled = true; settings.StandbySilenceSeconds = 5;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.Emit("capture_metrics", metrics: new { last_audio_qpc_ns = 1, capture_to_send_p95_ms = (double?)null, underrun_packets = 2 });
        await Until(() => controller.Snapshot.State == PlaybackState.Standby); Assert.Equal(1, factory.OpenCount); Assert.Null(controller.Snapshot.Metrics!.CaptureToSendP95); Assert.True(controller.Snapshot.Metrics!.SilenceSeconds >= 5);
    }
    [Fact]
    public async Task RealUnderrunsPreferredOverSilencePaddingCounter()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process); await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.Emit("capture_metrics", metrics: new { underrun_packets = 5, real_underruns = 0, capture_discontinuities = 3 });
        await Until(() => controller.Snapshot.Metrics?.Underruns == 0);
        Assert.Equal(3, controller.Snapshot.Metrics!.CaptureDiscontinuities);
        process.Emit("capture_metrics", metrics: new { underrun_packets = 7, real_underruns = 2 });
        await Until(() => controller.Snapshot.Metrics?.Underruns == 2);
        process.Emit("capture_metrics", metrics: new { underrun_packets = 3 });
        await Until(() => controller.Snapshot.Metrics?.Underruns == 3);
    }
    [Fact]
    public async Task IncompleteStereoGroupNeverStartsEngine()
    {
        var factory = new FakeFactory(); await using var controller = new SessionController(factory, new FakeAudio());
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.StartAsync(Pod() with { StereoId = "pair", Members = [Pod()] }, Settings())); Assert.Equal(0, factory.OpenCount);
    }
    [Fact]
    public async Task PairCancellationDoesNotStartPlayback()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process); await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        await controller.PairAsync(Pod(), Settings(), (_, _) => Task.FromResult<string?>(null)); await Until(() => process.Disposed);
        Assert.Equal(PlaybackState.Idle, controller.Snapshot.State); Assert.DoesNotContain(process.Commands, c => c.Command == "start");
    }
    [Fact]
    public async Task PairBothMembersThenStartOneStereoSession()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var stream = new FakeConnection(); var factory = new FakeFactory(first, second, stream); await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var group = Pod() with { StereoId = "pair", Members = [Pod(), Pod("b") with { Address = "127.0.0.2" }] };
        await controller.PairAsync(group, Settings(), (_, _) => Task.FromResult<string?>("1234")); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(3, factory.OpenCount); Assert.True(first.Disposed); Assert.True(second.Disposed); Assert.Equal(2, stream.Commands.Single(c => c.Command == "start").Parameters.GetProperty("peers").GetArrayLength());
    }
    [Fact]
    public async Task RecoverableWarningsAndTransportMetricsDoNotRestartOrUnmute()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process); var audio = new FakeAudio();
        await using var controller = new SessionController(factory, audio, timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.Emit("capture_metrics", metrics: new { underrun_packets = 2, input_rate = 48000 });
        process.EmitData(new { @event = "warning", code = "feedback_delayed", host = "a", channel = "feedback", message = "slow", recovered = false });
        process.EmitData(new { @event = "warning", code = "media_send_delayed", host = "b", channel = "media", message = "busy", recovered = false });
        process.EmitData(new { @event = "transport_metrics", session_uptime_ms = 1234, sender_late_recoveries = 3, members = new object[] { new { host = "a", media = new { retransmits_sent = 4 }, health = new { feedback_delayed = true, feedback_rtt_ms = 42 } }, new { host = "b" } } });
        await Until(() => controller.Snapshot.Diagnostics?.Transport is not null);
        Assert.Equal(1, factory.OpenCount); Assert.True(audio.Muted); Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
        Assert.Equal(2, controller.Snapshot.Metrics!.Underruns); Assert.Null(controller.Snapshot.Metrics.DroppedFrames);
        Assert.Equal(2, controller.Snapshot.Diagnostics!.Warnings!.Count);
        var transport = controller.Snapshot.Diagnostics.Transport!; Assert.Equal(3, transport.SenderLateRecoveries); Assert.Equal(4, transport.Members[0].RetransmitsSent); Assert.Null(transport.Members[1].RetransmitsSent);
        process.EmitData(new { @event = "warning", code = "feedback_recovered", host = "a", channel = "feedback", message = "ok", recovered = true });
        await Until(() => controller.Snapshot.Diagnostics?.Warnings?.Count == 1);
        Assert.Equal("b", controller.Snapshot.Diagnostics!.Warnings![0].Host); Assert.True(audio.Muted);
    }
    [Fact]
    public async Task ReconnectRetainsFailureAndMetricsUntilANewPlayback()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var third = new FakeConnection(); var factory = new FakeFactory(first, second, third);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.ForceReconnect = true;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        first.Emit("capture_metrics", metrics: new { underrun_packets = 7, dropped_frames = 11 });
        first.EmitData(new { @event = "transport_metrics", sender_late_recoveries = 2, members = new[] { new { host = "a", media = new { retransmits_sent = 5 } } } });
        await Until(() => controller.Snapshot.Diagnostics?.Transport is not null);
        first.EmitData(new { @event = "error", code = "peer_closed", host = "a", channel = "events", message = "connection ended", retryable = true });
        await Until(() => factory.OpenCount == 2 && controller.Snapshot.State == PlaybackState.Streaming);
        var diagnostics = controller.Snapshot.Diagnostics!;
        Assert.Equal(1, diagnostics.ReconnectCount); Assert.Equal("peer_closed", diagnostics.LastFault!.Code);
        Assert.Equal(7, diagnostics.CaptureBeforeFault!.Underruns); Assert.Equal(2, diagnostics.TransportBeforeFault!.SenderLateRecoveries);
        Assert.Null(controller.Snapshot.Metrics); Assert.Null(diagnostics.Transport);
        second.EmitData(new { @event = "transport_metrics", sender_late_recoveries = 0, members = Array.Empty<object>() });
        await Until(() => controller.Snapshot.Diagnostics?.Transport is not null); Assert.Equal(2, controller.Snapshot.Diagnostics!.TransportBeforeFault!.SenderLateRecoveries);
        await controller.StartAsync(Pod("new"), settings); await Until(() => factory.OpenCount == 3 && controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(0, controller.Snapshot.Diagnostics!.ReconnectCount); Assert.Null(controller.Snapshot.Diagnostics.LastFault);
    }
    [Fact]
    public async Task StructuredNonretryableFaultDoesNotDependOnMessageText()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.ForceReconnect = true;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.EmitData(new { @event = "error", code = "protocol_error", host = "a", channel = "feedback", message = "invalid reply", retryable = false });
        await Until(() => process.Disposed && controller.Snapshot.State == PlaybackState.Error);
        Assert.Equal(1, factory.OpenCount); Assert.Equal("feedback", controller.Snapshot.Diagnostics!.LastFault!.Channel);
    }
    [Fact]
    public async Task StaleTransportAndWarningsCannotModifyNewPlayback()
    {
        var first = new FakeConnection(); var second = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(first, second), new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        await controller.StartAsync(Pod("new"), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        second.EmitData(new { @event = "warning", host = "old", channel = "events", message = "stale" }, first.Session);
        second.EmitData(new { @event = "transport_metrics", sender_late_recoveries = 99 }, first.Session);
        second.Emit("capture_metrics", metrics: new { underrun_packets = 1 });
        await Until(() => controller.Snapshot.Metrics?.Underruns == 1);
        Assert.Null(controller.Snapshot.Diagnostics!.Transport); Assert.Empty(controller.Snapshot.Diagnostics.Warnings ?? []);
    }
    private static async Task Until(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)); while (!predicate()) await Task.Delay(5, timeout.Token);
    }
    [Fact]
    public async Task DeviceVolumeReadsWithoutWritingAndDebouncesLatestTarget()
    {
        var process = new FakeConnection(); await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: SessionTiming.Default);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Null(controller.Snapshot.DeviceVolume!.Actual);
        await controller.SetDeviceVolumeAsync("a", 90);
        Assert.DoesNotContain(process.Commands, c => c.Command == "set_device_volume");
        process.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 28, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.DeviceVolume?.Actual == 28);
        Assert.DoesNotContain(process.Commands, c => c.Command == "set_device_volume");
        var first = controller.SetDeviceVolumeAsync("a", 40);
        var last = controller.SetDeviceVolumeAsync("a", 55);
        await Until(() => process.Commands.Any(c => c.Command == "set_device_volume"));
        var command = Assert.Single(process.Commands, c => c.Command == "set_device_volume");
        Assert.Equal(55, command.Parameters.Number("volume"));
        var sequence = command.Parameters.Integer("sequence");
        process.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 28, sequence, status = "pending", available = true });
        await Until(() => controller.Snapshot.DeviceVolume?.ReadAfterWrite == true);
        Assert.Equal(55, controller.Snapshot.DeviceVolume!.Display);
        process.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 55, sequence, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.DeviceVolume?.Target is null);
        Assert.Equal(55, controller.Snapshot.DeviceVolume!.Actual);
        await controller.StopAsync(); await Task.WhenAll(first, last);
        Assert.Null(controller.Snapshot.DeviceVolume!.Actual);
    }
    [Fact]
    public async Task StereoLeaderIsFirstAndOnlyLeaderReadoutIsAccepted()
    {
        var process = new FakeConnection(); await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast);
        var leader = new Receiver("leader", "leader", "127.0.0.2") { IsLeader = true };
        var group = Pod("stereo:pair") with { Members = [Pod(), leader] };
        await controller.StartAsync(group, Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal("127.0.0.2", process.Commands.Single(c => c.Command == "start").Parameters.GetProperty("peers")[0].Text("host"));
        process.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 90, sequence = 0, status = "confirmed", available = true });
        process.EmitData(new { @event = "device_volume", host = "127.0.0.2", volume = 30, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.DeviceVolume?.Actual == 30);
    }
    [Fact]
    public async Task ReconnectDiscardsOldVolumeAndPendingEdits()
    {
        var first = new FakeConnection(); var second = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(first, second), new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        first.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 30, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.DeviceVolume?.Actual == 30);
        var edit = controller.SetDeviceVolumeAsync("a", 80);
        await controller.StartAsync(Pod(), Settings()); await Until(() => second.Session.Length > 0 && controller.Snapshot.State == PlaybackState.Streaming);
        await edit; Assert.Null(controller.Snapshot.DeviceVolume!.Actual);
        second.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 80, sequence = 0, status = "confirmed", available = true }, first.Session);
        second.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 32, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.DeviceVolume?.Actual == 32);
        Assert.DoesNotContain(second.Commands, c => c.Command == "set_device_volume");
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinuousVolumeKeysSendDuringRepeatAndFinishWithLatestTarget(bool immediateFirst)
    {
        var process = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio());
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 30, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.DeviceVolume?.Actual == 30);
        var edits = new List<Task>();
        for (var percent = 31; percent <= 60; percent++)
        {
            edits.Add(controller.SetDeviceVolumeAsync("a", percent, 100, immediateFirst));
            await Task.Delay(20);
        }
        // A held key must change loudness before the user releases it.
        Assert.True(process.Commands.Count(c => c.Command == "set_device_volume") >= 2);
        await Until(() => process.Commands.LastOrDefault(c => c.Command == "set_device_volume")?.Parameters.Number("volume") == 60);
        var last = process.Commands.Last(c => c.Command == "set_device_volume");
        process.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 60,
            sequence = last.Parameters.Integer("sequence"), status = "confirmed", available = true });
        await Task.WhenAll(edits);
        Assert.Equal(60, controller.Snapshot.DeviceVolume!.Actual);
    }

    [Fact]
    public async Task LeadingVolumeSendIsImmediateButBurstRemainsCoalesced()
    {
        var process = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio());
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 30, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.DeviceVolume?.Actual == 30);
        var edits = new List<Task> { controller.SetDeviceVolumeAsync("a", 31, 500, immediateFirst: true) };
        // No sleep or clock threshold: the first command reaches the synchronous fake immediately.
        Assert.Equal(31, Assert.Single(process.Commands, c => c.Command == "set_device_volume").Parameters.Number("volume"));
        for (var value = 32; value <= 60; ++value)
            edits.Add(controller.SetDeviceVolumeAsync("a", value, 500, immediateFirst: true));
        Assert.Single(process.Commands, c => c.Command == "set_device_volume");
        await Until(() => process.Commands.Count(c => c.Command == "set_device_volume") == 2);
        Assert.Equal(60, process.Commands.Last(c => c.Command == "set_device_volume").Parameters.Number("volume"));
        await Task.Delay(550);
        edits.Add(controller.SetDeviceVolumeAsync("a", 61, 500, immediateFirst: true));
        Assert.Equal(61, process.Commands.Last(c => c.Command == "set_device_volume").Parameters.Number("volume"));
        await controller.StopAsync();
        await Task.WhenAll(edits);
    }

    [Fact]
    public async Task VolumeReadTimeoutDoesNotSilentlyDiscardNextUserCommand()
    {
        var process = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio());
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 30, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.DeviceVolume?.Actual == 30);
        await controller.SetDeviceVolumeAsync("a", 40, 0);
        Assert.False(controller.Snapshot.DeviceVolume!.Available);
        Assert.Equal("unconfirmed", controller.Snapshot.DeviceVolume.Status);
        Assert.Equal(30, controller.Snapshot.DeviceVolume.Actual);
        var retry = controller.SetDeviceVolumeAsync("a", 55, 0);
        await Until(() => process.Commands.Count(c => c.Command == "set_device_volume") == 2);
        var last = process.Commands.Last(c => c.Command == "set_device_volume");
        process.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 55,
            sequence = last.Parameters.Integer("sequence"), status = "confirmed", available = true });
        await retry;
        Assert.Equal(55, controller.Snapshot.DeviceVolume!.Actual);
    }

    [Fact]
    public async Task DefaultSwitchDuringConnectCannotSplitCaptureMuteAndVolumeBinding()
    {
        var first = new FakeConnection(); var second = new FakeConnection();
        var audio = new FakeAudio { DefaultId = "realtek" };
        audio.OnPrepare = () => audio.DefaultId = "cable";
        await using var controller = new SessionController(new FakeFactory(first, second), audio, timing: Fast);
        var settings = Settings(); settings.SyncWindowsVolume = true;
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal("realtek", audio.PreparedId);
        Assert.Equal("realtek", audio.MutedId);
        Assert.Equal("realtek", controller.Snapshot.CaptureEndpointId);
        Assert.Equal("realtek", first.Commands.Single(c => c.Command == "start").Parameters.Text("capture_endpoint"));
        await controller.StartAsync(Pod(), settings);
        await Until(() => second.Session.Length > 0 && controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal("cable", audio.PreparedId);
        Assert.Equal("cable", audio.MutedId);
        Assert.Equal("cable", controller.Snapshot.CaptureEndpointId);
        Assert.Equal("cable", second.Commands.Single(c => c.Command == "start").Parameters.Text("capture_endpoint"));
        await controller.StopAsync();
        Assert.Null(controller.Snapshot.CaptureEndpointId);
    }

    [Fact]
    public async Task ExplicitCaptureDoesNotResolveAnotherDefault()
    {
        var process = new FakeConnection(); var audio = new FakeAudio { DefaultId = "unrelated" };
        await using var controller = new SessionController(new FakeFactory(process), audio, timing: Fast);
        var settings = Settings(); settings.CaptureMode = "endpoint"; settings.CaptureEndpoint = "fixed";
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal("fixed", controller.Snapshot.CaptureEndpointId);
        Assert.Equal("fixed", audio.MutedId);
        Assert.Equal("fixed", process.Commands.Single(c => c.Command == "start").Parameters.Text("capture_endpoint"));
    }

    [Fact]
    public async Task SpeakerBusyFaultStopsWithoutReconnectingAndForceTakeoverIsForwarded()
    {
        var busyProcess = new FakeConnection(false);
        var takeoverProcess = new FakeConnection();
        var factory = new FakeFactory(busyProcess, takeoverProcess);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings();
        settings.ForceReconnect = true;
        settings.AvoidBusySpeaker = true;
        await controller.StartAsync(Pod(), settings);
        await busyProcess.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(busyProcess.Commands.Single(c => c.Command == "start").Parameters.GetProperty("force_takeover").GetBoolean());
        busyProcess.EmitData(new { @event = "error", code = "speaker_busy", host = "127.0.0.1", channel = "setup", message = "busy", retryable = false });
        await Until(() => busyProcess.Disposed && controller.Snapshot.State == PlaybackState.Error);
        Assert.Equal(1, factory.OpenCount);
        Assert.Equal("speaker_busy", controller.Snapshot.Diagnostics!.LastFault!.Code);

        await controller.StartAsync(Pod(), settings, forceTakeover: true);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.True(takeoverProcess.Commands.Single(c => c.Command == "start").Parameters.GetProperty("force_takeover").GetBoolean());
    }

    [Theory]
    [InlineData("loopback initialization: 0x8889000A")]
    [InlineData("loopback initialization: 0x8889000a")]
    [InlineData("loopback initialization: Ok(Err(\"0x8889000A\"))")]
    public void EngineNoticeTranslatesWasapiExclusiveInUseToChineseDiagnostic(string rawMessage)
    {
        var notice = new EngineNotice("engine_error", "", "", rawMessage, Retryable: false);
        Assert.Contains("exclusive", notice.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("0x8889000A", notice.Detail);
        Assert.DoesNotContain("engine_error", notice.Detail);
    }

    [Theory]
    [InlineData("0x88890004", "disconnected")]
    [InlineData("0x88890008", "44100 Hz")]
    [InlineData("0x88890010", "Windows Audio")]
    [InlineData("0x80070490", "No available Windows audio playback device")]
    [InlineData("capture endpoint unavailable: CABLE Input", "specified capture audio device")]
    [InlineData("loopback initialization timed out: channel disconnected", "loopback initialization timed out")]
    public void EngineNoticeTranslatesKnownWasapiAndLoopbackErrors(string rawMessage, string expectedSnippet)
    {
        var notice = new EngineNotice("engine_error", "", "", rawMessage, Retryable: false);
        Assert.Contains(expectedSnippet, notice.Detail);
        Assert.DoesNotContain("engine_error", notice.Detail);
    }

    [Theory]
    [InlineData("peer closed", "peer closed · 127.0.0.1 · media · engine_error")]
    [InlineData("timed out", "timed out · 127.0.0.1 · media · engine_error")]
    public void EngineNoticePreservesExactDetailForUnmappedMessages(string rawMessage, string expectedDetail)
    {
        var notice = new EngineNotice("engine_error", "127.0.0.1", "media", rawMessage);
        Assert.Equal(expectedDetail, notice.Detail);
    }

    [Fact]
    public async Task SessionSurfacesFriendlyWasapiHintWhilePreservingRawLastFaultMessage()
    {
        var process = new FakeConnection(false);
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings());
        await process.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        const string raw = "loopback initialization: 0x8889000A";
        process.EmitData(new { @event = "error", code = "engine_error", host = "", channel = "", message = raw, retryable = false });
        await Until(() => process.Disposed && controller.Snapshot.State == PlaybackState.Error);
        Assert.Contains("exclusive", controller.Snapshot.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("0x8889000A", controller.Snapshot.Message);
        Assert.Equal(raw, controller.Snapshot.Diagnostics!.LastFault!.Message);
    }

    [Fact]
    public async Task CommandErrorKeepsStreamAliveWithoutReconnect()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.ForceReconnect = true; settings.CustomBufferMs = 180; settings.LatencyMode = "custom";
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.RejectDelayWithError = true;
        settings.CustomBufferMs = 240;
        await controller.UpdateSettingsAsync(settings);
        await Until(() => controller.Snapshot.LastTransitionReport?.Status == "failed");
        Assert.Equal(1, factory.OpenCount);
        Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
        Assert.Contains("simulated command rejection", controller.Snapshot.LastTransitionReport!.FailureReason);
        Assert.False(process.Disposed);
    }

    [Fact]
    public async Task CommandTimeoutDoesNotRestartOrBlockSerialForever()
    {
        var process = new FakeConnection { AutoAckDelay = false }; var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast with { Read = TimeSpan.FromSeconds(10) });
        var settings = Settings(); settings.ForceReconnect = true; settings.CustomBufferMs = 180; settings.LatencyMode = "custom";
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        settings.CustomBufferMs = 240;
        await controller.UpdateSettingsAsync(settings).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, factory.OpenCount);
        Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
        Assert.Equal("failed", controller.Snapshot.LastTransitionReport?.Status);
    }

    [Fact]
    public async Task Non120BaseSmoothsUpwardAndDownwardCrossReconfiguresAtMostOnce()
    {
        var first = new FakeConnection(); var second = new FakeConnection();
        var factory = new FakeFactory(first, second);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.LatencyMode = "custom"; settings.CustomBufferMs = 300; settings.NetworkProtectionProfile = "240";
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(240, first.Commands.Single(c => c.Command == "start").Parameters.Number("latency_ms"));

        settings.CustomBufferMs = 400;
        await controller.UpdateSettingsAsync(settings);
        Assert.Equal(1, factory.OpenCount);
        Assert.Equal(160, first.Commands.Last(c => c.Command == "set_latency").Parameters.Number("extra_ms"));

        settings.CustomBufferMs = 200;
        await controller.UpdateSettingsAsync(settings);
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(2, factory.OpenCount);
        Assert.Equal(120, second.Commands.Single(c => c.Command == "start").Parameters.Number("latency_ms"));

        settings.CustomBufferMs = 300;
        await controller.UpdateSettingsAsync(settings);
        Assert.Equal(2, factory.OpenCount);
        Assert.Equal(180, second.Commands.Last(c => c.Command == "set_latency").Parameters.Number("extra_ms"));
    }

    [Fact]
    public async Task LegacyEngineNegotiationOmitsUnknownStartFieldsAndUsesExperimentalDelay()
    {
        var process = new FakeConnection { CapsVersion = 0, SupportsPreroll = false };
        var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.LatencyMode = "custom"; settings.CustomBufferMs = 180;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var start = process.Commands.Single(c => c.Command == "start").Parameters;
        Assert.False(start.TryGetProperty("initial_extra_ms", out _));
        Assert.False(start.TryGetProperty("latency_profile", out _));
        await Until(() => process.Commands.Any(c => c.Command == "experimental_delay"));
        settings.CustomBufferMs = 240;
        await controller.UpdateSettingsAsync(settings);
        Assert.Equal(1, factory.OpenCount);
        Assert.DoesNotContain(process.Commands, c => c.Command == "set_latency");
        Assert.Contains(process.Commands, c => c.Command == "experimental_delay" && c.Parameters.Number("extra_ms") == 120);
        Assert.True(controller.Snapshot.EngineCapabilities is { LatencyTransitionVersion: 0 });
    }

    [Fact]
    public async Task ProgressEventsHonorNewestRequestIdAndReportSettlement()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.LatencyMode = "custom"; settings.CustomBufferMs = 180;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        settings.CustomBufferMs = 240;
        await controller.UpdateSettingsAsync(settings);
        string activeId = process.Commands.Last(c => c.Command == "set_latency").Parameters.Text("request_id");

        process.EmitData(new { @event = "latency_transition", request_id = "stale-request", lifecycle = "Settled", state = "Stable", applied_extra_ms = 999.0 });
        await Task.Delay(80);
        Assert.NotEqual(999.0, controller.Snapshot.LatencyTransition?.AppliedExtraMs);

        process.EmitData(new { @event = "latency_transition", request_id = activeId, lifecycle = "Progress", state = "Transitioning", applied_extra_ms = 42.0, estimated_effective_latency_ms = 205.0, eta_ms = 1200.0, algorithm = "time_stretch" });
        await Until(() => controller.Snapshot.LatencyTransition?.AppliedExtraMs == 42.0);
        Assert.Equal(205.0, controller.Snapshot.LatencyTransition?.EstimatedEffectiveMs);
        Assert.Equal(1200.0, controller.Snapshot.LatencyTransition?.EtaMs);

        process.EmitData(new { @event = "latency_transition", request_id = activeId, lifecycle = "Settled", state = "Stable", applied_extra_ms = 120.0, estimated_effective_latency_ms = 240.0, error_ms = 0.0, eta_ms = 777.0, algorithm = "time_stretch" });
        await Until(() => controller.Snapshot.LastTransitionReport?.Status == "settled");
        Assert.Equal("Stable", controller.Snapshot.LatencyTransition?.State);
        Assert.Equal(0.0, controller.Snapshot.LatencyTransition?.EtaMs);
        Assert.True(TransitionPlanner.CanCalibrate(controller.Snapshot));
    }

    [Fact]
    public async Task LateProgressAfterSettlementDoesNotRestampReport()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.LatencyMode = "custom"; settings.CustomBufferMs = 180;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        settings.CustomBufferMs = 240;
        await controller.UpdateSettingsAsync(settings);
        string activeId = process.Commands.Last(c => c.Command == "set_latency").Parameters.Text("request_id");

        process.EmitData(new { @event = "latency_transition", request_id = activeId, lifecycle = "Settled", state = "Stable", applied_extra_ms = 120.0, estimated_effective_latency_ms = 240.0, error_ms = 0.0, eta_ms = 0.0, algorithm = "time_stretch" });
        await Until(() => controller.Snapshot.LastTransitionReport?.Status == "settled");
        var settledAt = controller.Snapshot.LastTransitionReport!.SettledAtUtc;
        var convergence = controller.Snapshot.LastTransitionReport!.ConvergenceMs;
        await Task.Delay(30);

        // A late Progress frame (engine phase briefly flapped back to Transitioning) must not reopen
        // the settled report or re-stamp its convergence time.
        process.EmitData(new { @event = "latency_transition", request_id = activeId, lifecycle = "Progress", state = "Transitioning", applied_extra_ms = 42.0, estimated_effective_latency_ms = 220.0, eta_ms = 900.0, algorithm = "time_stretch" });
        await Task.Delay(80);
        Assert.Equal("settled", controller.Snapshot.LastTransitionReport?.Status);
        Assert.Equal(settledAt, controller.Snapshot.LastTransitionReport?.SettledAtUtc);
        Assert.Equal(convergence, controller.Snapshot.LastTransitionReport?.ConvergenceMs);
        Assert.Equal("Stable", controller.Snapshot.LatencyTransition?.State);
        Assert.Equal(120.0, controller.Snapshot.LatencyTransition?.AppliedExtraMs);
        Assert.Equal(0.0, controller.Snapshot.LatencyTransition?.EtaMs);
    }

    [Fact]
    public void MapReportStatusKeepsTerminalReportsClosed()
    {
        Assert.Equal("accepted", LatencyTimelineMath.MapReportStatus("requested", "Progress"));
        Assert.Equal("accepted", LatencyTimelineMath.MapReportStatus("accepted", "Progress"));
        Assert.Equal("settled", LatencyTimelineMath.MapReportStatus("accepted", "Settled"));
        foreach (var terminal in new[] { "settled", "failed", "cancelled", "interrupted", "superseded", "fallback_completed" })
        {
            Assert.True(LatencyTimelineMath.IsTerminalReportStatus(terminal));
            Assert.Null(LatencyTimelineMath.MapReportStatus(terminal, "Progress"));
            Assert.Null(LatencyTimelineMath.MapReportStatus(terminal, "Settled"));
        }
        Assert.False(LatencyTimelineMath.IsTerminalReportStatus("accepted"));
    }

    [Fact]
    public async Task AutoReconnectPrefillsTargetExtraOnNewSession()
    {
        var first = new FakeConnection(); var second = new FakeConnection();
        var factory = new FakeFactory(first, second);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.ForceReconnect = true; settings.MaxReconnectAttempts = 2;
        settings.LatencyMode = "custom"; settings.CustomBufferMs = 240;
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        first.Emit("error", message: "network lost");
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var start = second.Commands.Single(c => c.Command == "start").Parameters;
        Assert.Equal(120, start.Number("latency_ms"));
        Assert.Equal(120, start.Number("initial_extra_ms"));
        Assert.Equal(2, factory.OpenCount);
    }

    [Fact]
    public async Task LatencyChangesDuringConnectingCoalesceWithoutRestarting()
    {
        var process = new FakeConnection(false); var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast with { Read = TimeSpan.FromSeconds(10) });
        var settings = Settings(); settings.LatencyMode = "custom"; settings.CustomBufferMs = 180;
        await controller.StartAsync(Pod(), settings);
        await process.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(PlaybackState.Connecting, controller.Snapshot.State);
        foreach (int target in new[] { 300, 260, 450 }) { settings.CustomBufferMs = target; await controller.UpdateSettingsAsync(settings); }
        Assert.Equal(1, factory.OpenCount);
        Assert.DoesNotContain(process.Commands, c => c.Command == "set_latency");
        process.Emit("streaming");
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming &&
            process.Commands.Count(c => c.Command == "set_latency") == 1);
        Assert.Equal(1, factory.OpenCount);
        Assert.Equal(330, process.Commands.Last(c => c.Command == "set_latency").Parameters.Number("extra_ms"));
    }

    [Fact]
    public async Task PrefillStartsAtTargetBaseAndReportsCalibrationGate()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.LatencyMode = "custom"; settings.CustomBufferMs = 240;
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(120, process.Commands.Single(c => c.Command == "start").Parameters.Number("latency_ms"));
        Assert.Equal(120, process.Commands.Single(c => c.Command == "start").Parameters.Number("initial_extra_ms"));
        Assert.True(TransitionPlanner.CanCalibrate(controller.Snapshot));
    }

    [Fact]
    public async Task AutoReconnectRetryDoesNotForceTakeoverOtherSender()
    {
        var first = new FakeConnection(); var second = new FakeConnection();
        var factory = new FakeFactory(first, second);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.ForceReconnect = true; settings.MaxReconnectAttempts = 2; settings.AvoidBusySpeaker = true;
        await controller.StartAsync(Pod(), settings, forceTakeover: true);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.True(first.Commands.Single(c => c.Command == "start").Parameters.GetProperty("force_takeover").GetBoolean());

        first.Emit("error", message: "network lost");
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(second.Commands.Single(c => c.Command == "start").Parameters.GetProperty("force_takeover").GetBoolean());
        Assert.Equal(2, factory.OpenCount);
    }

    [Fact]
    public async Task IdempotentLatencyRequestIdRetriesSendOnceAndConflictPayloadRejected()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.LatencyMode = "custom"; settings.CustomBufferMs = 180;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);

        settings.CustomBufferMs = 240;
        await controller.UpdateSettingsAsync(settings, "manual", requestId: "stable-req-1");
        for (int i = 0; i < 5; i++) await controller.UpdateSettingsAsync(settings, "manual", requestId: "stable-req-1");

        Assert.Single(process.Commands, c => c.Command == "set_latency");
        var job = controller.GetLatencyJob("stable-req-1");
        Assert.NotNull(job);
        Assert.NotEqual(job!.JobId, job.TransitionId);
        Assert.Equal("stable-req-1", job.TransitionId);

        settings.CustomBufferMs = 300;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            controller.UpdateSettingsAsync(settings, "manual", requestId: "stable-req-1"));
        Assert.Contains("requestId", ex.Message);
        Assert.Single(process.Commands, c => c.Command == "set_latency");
        Assert.Equal(1, factory.OpenCount);
        Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
    }

    [Fact]
    public async Task ExpectedRevisionConflictAllowsOnlyOneWriter()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.LatencyMode = "custom"; settings.CustomBufferMs = 180;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);

        long expected = controller.Snapshot.ControlRevision;
        Assert.True(expected > 0);
        var a = settings.Clone(); a.CustomBufferMs = 240;
        var b = settings.Clone(); b.CustomBufferMs = 300;
        await controller.UpdateSettingsAsync(a, "manual", requestId: "writer-a", expectedRevision: expected);
        long afterA = controller.Snapshot.ControlRevision;
        Assert.True(afterA != expected);

        var ex = await Assert.ThrowsAsync<HubRevisionConflictException>(() =>
            controller.UpdateSettingsAsync(b, "manual", requestId: "writer-b", expectedRevision: expected));
        Assert.Equal(expected, ex.Expected);
        Assert.Equal(240, controller.Snapshot.TargetLatency);
        Assert.Equal(1, factory.OpenCount);
        Assert.Single(process.Commands, c => c.Command == "set_latency");
        Assert.Equal(controller.Snapshot.ControlRevision, ex.Actual);
    }

    [Fact]
    public async Task LatencyFallbackRebuildNeverForceTakeoverAndNotLabeledSeamless()
    {
        var first = new FakeConnection { CapsVersion = 0, SupportsPreroll = false };
        var second = new FakeConnection { CapsVersion = 0, SupportsPreroll = false };
        var factory = new FakeFactory(first, second);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.LatencyMode = "custom"; settings.CustomBufferMs = 180;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);

        settings.CustomBufferMs = 600;
        await controller.UpdateSettingsAsync(settings);
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);

        Assert.Equal(2, factory.OpenCount);
        Assert.False(second.Commands.Single(c => c.Command == "start").Parameters.GetProperty("force_takeover").GetBoolean());
        Assert.Equal("fallback_restart", controller.Snapshot.LastTransitionReport?.Origin);
        Assert.NotEqual("settled", controller.Snapshot.LastTransitionReport?.Status);
    }

    [Fact]
    public async Task TransitionProgressUsesMeasuredWaterLevelAndKeepsLastStableEffective()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.LatencyMode = "custom"; settings.CustomBufferMs = 180;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        settings.CustomBufferMs = 240;
        await controller.UpdateSettingsAsync(settings);
        string activeId = process.Commands.Last(c => c.Command == "set_latency").Parameters.Text("request_id");

        process.EmitData(new { @event = "latency_transition", request_id = activeId, lifecycle = "Progress", state = "Transitioning", applied_extra_ms = 20.0, estimated_effective_latency_ms = 210.0, eta_ms = 600.0, algorithm = "time_stretch" });
        await Until(() => controller.Snapshot.LatencyTransition?.EstimatedEffectiveMs == 210.0);
        Assert.True(controller.Snapshot.LatencyTransition!.Progress is >= 0.3 and <= 0.7);

        process.EmitData(new { @event = "latency_transition", request_id = activeId, lifecycle = "Settled", state = "Stable", applied_extra_ms = 60.0, estimated_effective_latency_ms = 240.5, error_ms = 0.2, eta_ms = 0.0, algorithm = "time_stretch" });
        await Until(() => controller.Snapshot.LastTransitionReport?.Status == "settled");
        Assert.Equal(240.5, controller.Snapshot.LatencyTransition!.LastStableEffectiveMs!.Value, 3);
        Assert.Equal(1.0, controller.Snapshot.LatencyTransition.Progress);
        Assert.NotNull(controller.Snapshot.LastTransitionReport?.JobId);

        settings.CustomBufferMs = 300;
        await controller.UpdateSettingsAsync(settings);
        await Until(() => controller.Snapshot.LatencyTransition?.State == "Transitioning");
        Assert.Equal(240.5, controller.Snapshot.LatencyTransition!.LastStableEffectiveMs!.Value, 3);
    }

    [Fact]
    public async Task InstantProfileSelectionDoesNotReconnectButTargetChangeReconnects()
    {
        var first = new FakeConnection(); var second = new FakeConnection();
        var factory = new FakeFactory(first, second);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.LatencyMode = "custom"; settings.CustomBufferMs = 180;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);

        settings.LatencySmoothProfile = "instant";
        await controller.UpdateSettingsAsync(settings);
        Assert.Equal(1, factory.OpenCount);
        Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);

        settings.CustomBufferMs = 300;
        await controller.UpdateSettingsAsync(settings);
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(2, factory.OpenCount);
        var start = second.Commands.Single(c => c.Command == "start").Parameters;
        Assert.Equal(120, start.Number("latency_ms"));
        Assert.Equal(180, start.Number("initial_extra_ms"));
        Assert.Equal("balanced", start.Text("latency_profile"));
    }

    [Fact]
    public async Task TargetBelowCurrentSmoothFloorRebuildsWithLowLatencySpeakerBase()
    {
        var first = new FakeConnection(); var second = new FakeConnection();
        var factory = new FakeFactory(first, second);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.LatencyMode = "custom"; settings.CustomBufferMs = 180;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(120, first.Commands.Single(c => c.Command == "start").Parameters.Number("latency_ms"));

        string activeId = first.Commands.Single(c => c.Command == "start").CommandId;
        first.EmitData(new { @event = "latency_transition", request_id = activeId, lifecycle = "Started", state = "Transitioning", smooth_min_ms = 174.0, extra_target_ms = 60.0, applied_extra_ms = 60.0, estimated_effective_latency_ms = 180.0, eta_ms = 800.0, algorithm = "time_stretch" });
        await Until(() => controller.Snapshot.LatencyTransition?.SmoothMinMs == 174.0);

        settings.CustomBufferMs = 158;
        await controller.UpdateSettingsAsync(settings);
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(2, factory.OpenCount);
        var start = second.Commands.Single(c => c.Command == "start").Parameters;
        Assert.Equal(100, start.Number("latency_ms"));
        Assert.Equal(58, start.Number("initial_extra_ms"));
    }

    [Fact]
    public async Task FloorLimitedTransitionReportsFailedWithReasonAndKeepsStreaming()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.LatencyMode = "custom"; settings.CustomBufferMs = 300;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);

        settings.CustomBufferMs = 180;
        await controller.UpdateSettingsAsync(settings);
        string activeId = process.Commands.Last(c => c.Command == "set_latency").Parameters.Text("request_id");

        process.EmitData(new { @event = "latency_transition", request_id = activeId, lifecycle = "Progress", state = "Transitioning", smooth_min_ms = 217.0, extra_target_ms = 60.0, applied_extra_ms = 130.0, estimated_effective_latency_ms = 250.0, eta_ms = 900.0, algorithm = "time_stretch" });
        await Until(() => controller.Snapshot.LatencyTransition?.SmoothMinMs == 217.0);
        Assert.Equal("Transitioning", controller.Snapshot.LatencyTransition?.State);

        process.EmitData(new { @event = "latency_transition", request_id = activeId, lifecycle = "Failed", state = "Failed", smooth_min_ms = 217.0, extra_target_ms = 60.0, applied_extra_ms = 101.2, estimated_effective_latency_ms = 221.2, eta_ms = 0.0, algorithm = "time_stretch", failure_reason = "目标 180 ms 低于当前平滑下限约 217 ms（音箱缓冲与算法固定延迟），已平滑降至最低可达延迟" });
        await Until(() => controller.Snapshot.LastTransitionReport?.Status == "failed");
        Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
        Assert.Equal(1, factory.OpenCount);
        Assert.Equal("Failed", controller.Snapshot.LatencyTransition?.State);
        Assert.Contains("smooth floor", DelayTransitionReport.DisplayFailureReason(controller.Snapshot.LastTransitionReport?.FailureReason) ?? "");
        Assert.Contains("smooth floor", DelayTransitionReport.DisplayFailureReason(controller.Snapshot.LatencyTransition?.FailureReason) ?? "");

        settings.CustomBufferMs = 300;
        await controller.UpdateSettingsAsync(settings);
        string nextId = process.Commands.Last(c => c.Command == "set_latency").Parameters.Text("request_id");
        Assert.NotEqual(activeId, nextId);
        process.EmitData(new { @event = "latency_transition", request_id = nextId, lifecycle = "Started", state = "Transitioning", smooth_min_ms = 217.0, extra_target_ms = 180.0, applied_extra_ms = 120.0, estimated_effective_latency_ms = 240.0, eta_ms = 800.0, algorithm = "time_stretch" });
        await Until(() => controller.Snapshot.LastTransitionReport?.RequestId == nextId && controller.Snapshot.LastTransitionReport?.Status == "accepted");
        process.EmitData(new { @event = "latency_transition", request_id = nextId, lifecycle = "Settled", state = "Stable", smooth_min_ms = 217.0, extra_target_ms = 180.0, applied_extra_ms = 180.0, estimated_effective_latency_ms = 300.0, eta_ms = 0.0, algorithm = "time_stretch" });
        await Until(() => controller.Snapshot.LastTransitionReport?.Status == "settled");
        Assert.Null(controller.Snapshot.LatencyTransition?.FailureReason);
    }

    [Fact]
    public void WaterLevelProgressMathClampsAndHandlesZeroSpan()
    {
        Assert.Equal(0.5, LatencyTimelineMath.CalculateProgress(100, 300, 200, false));
        Assert.Equal(1.0, LatencyTimelineMath.CalculateProgress(100, 300, 350, false));
        Assert.Equal(0.0, LatencyTimelineMath.CalculateProgress(100, 300, 50, false));
        Assert.Equal(1.0, LatencyTimelineMath.CalculateProgress(100, 300, 50, true));
        Assert.Null(LatencyTimelineMath.CalculateProgress(null, 300, 150, false));
    }

    private sealed class FakeFactory(params FakeConnection[] processes) : IEngineFactory
    {
        private readonly ConcurrentQueue<FakeConnection> _processes = new(processes);
        public int OpenCount;
        public IEngineConnection Open() { Interlocked.Increment(ref OpenCount); return _processes.TryDequeue(out var p) ? p : throw new IOException("unexpected engine spawn"); }
    }
    private sealed record EngineCommand(string Session, string CommandName, JsonElement Parameters, string CommandId = "") { public string Command => CommandName; }
    private sealed class FakeConnection(bool autoReady = true) : IEngineConnection
    {
        private readonly Channel<JsonElement> _events = Channel.CreateUnbounded<JsonElement>();
        public ConcurrentQueue<EngineCommand> Commands { get; } = new();
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? BlockDispose { get; init; }
        public int CapsVersion { get; init; } = 2;
        public int CapsMaxExtra { get; init; } = 2000;
        public bool SupportsPreroll { get; init; } = true;
        public bool AutoAckDelay { get; set; } = true;
        public bool RejectDelayWithError { get; set; }
        public string Session { get; private set; } = "";
        public bool Disposed { get; private set; }
        public Task SendAsync(string session, string command, object? parameters, CancellationToken cancellation, string? commandId = null)
        {
            string id = commandId ?? Guid.NewGuid().ToString("N");
            var parametersElement = JsonSerializer.SerializeToElement(parameters ?? new { });
            Commands.Enqueue(new(session, command, parametersElement, id));
            switch (command)
            {
                case "hello":
                    EmitData(new
                    {
                        @event = "hello",
                        id,
                        engine_version = "test",
                        latency_transition_version = CapsVersion,
                        max_extra_ms = CapsMaxExtra,
                        supports_preroll = SupportsPreroll,
                        supports_progress = CapsVersion >= 1,
                        algorithms = CapsVersion >= 1 ? new[] { "resample", "time_stretch", "silence" } : new[] { "resample" },
                        supported_sample_rates = new[] { 44100, 48000 },
                        profiles = CapsVersion >= 1 ? new[] { "quality", "balanced", "fast", "resample" } : new[] { "resample" }
                    }, session);
                    break;
                case "start": Session = session; Started.TrySetResult(); if (autoReady) Emit("streaming"); break;
                case "set_latency":
                case "experimental_delay":
                    double? extra = parametersElement.Number("extra_ms");
                    if (RejectDelayWithError)
                    {
                        EmitData(new { @event = "error", id, code = "command_error", command_error = true, channel = "ipc", retryable = false, message = "simulated command rejection" }, session);
                    }
                    else if (AutoAckDelay)
                    {
                        string? requestId = parametersElement.Text("request_id");
                        if (command == "set_latency")
                        {
                            EmitData(new { @event = "latency_accepted", id, extra_ms = extra, request_id = requestId, algorithm = "time_stretch" }, session);
                        }
                        else
                        {
                            EmitData(new { @event = "experimental_delay_accepted", id, extra_ms = extra, request_id = requestId }, session);
                        }
                    }
                    break;
                case "pair": Session = session; Emit("pin_required"); break;
                case "pair_pin": Emit("paired"); break;
                case "stop": _events.Writer.TryComplete(); break;
            }
            return Task.CompletedTask;
        }
        public void EmitData(object payload, string? session = null)
        {
            var data = JsonSerializer.SerializeToNode(payload)!.AsObject(); data["version"] = 1; data["session_id"] = session ?? Session;
            _events.Writer.TryWrite(JsonSerializer.SerializeToElement(data));
        }
        public void Emit(string kind, string? session = null, string? message = null, object? metrics = null) => _events.Writer.TryWrite(JsonSerializer.SerializeToElement(new { version = 1, session_id = session ?? Session, @event = kind, message, metrics }));
        public async ValueTask<JsonElement?> ReadAsync(CancellationToken cancellation) { try { return await _events.Reader.ReadAsync(cancellation); } catch (ChannelClosedException) { return null; } }
        public async ValueTask DisposeAsync() { Disposing.TrySetResult(); if (BlockDispose is not null) await BlockDispose.Task; Disposed = true; _events.Writer.TryComplete(); }
    }
    private sealed class FakeAudio : IAudioService
    {
        public bool Muted;
        public string? DefaultId = "default";
        public string? PreparedId, MutedId;
        public Action? OnPrepare;
        public event Action? EndpointsChanged { add { } remove { } }
        public Task<string?> GetDefaultEndpointIdAsync() => Task.FromResult(DefaultId);
        public Task PrepareVolumeAsync(string? endpointId) { PreparedId = endpointId; OnPrepare?.Invoke(); return Task.CompletedTask; }
        public Task<IReadOnlyList<AudioEndpoint>> GetEndpointsAsync() => Task.FromResult<IReadOnlyList<AudioEndpoint>>([]);
        public Task MuteAsync(string? endpointId) { Muted = true; MutedId = endpointId; return Task.CompletedTask; }
        public Task RestoreAsync() { Muted = false; return Task.CompletedTask; }
    }
}
