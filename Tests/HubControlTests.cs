using AirToss.Core;
using Xunit;

namespace AirToss.Tests;

public sealed class HubControlTests
{
    [Fact]
    public void LatencyJobsAreIdempotentForSamePayloadAndRejectConflictingPayload()
    {
        var tracker = new LatencyJobTracker();
        var first = tracker.TryBegin("req-1", "180|balanced|120", "s1");
        Assert.Equal(LatencyBeginKind.Created, first.Kind);
        tracker.UpdateState("req-1", "Running");

        for (int i = 0; i < 10; i++)
        {
            var retry = tracker.TryBegin("req-1", "180|balanced|120", "s1");
            Assert.Equal(LatencyBeginKind.DuplicateExisting, retry.Kind);
            Assert.Equal(first.Job.JobId, retry.Job.JobId);
            Assert.Equal("Running", retry.Job.State);
        }

        var conflict = tracker.TryBegin("req-1", "300|balanced|120", "s1");
        Assert.Equal(LatencyBeginKind.Conflict, conflict.Kind);
        Assert.Single(tracker.ActiveJobs());
    }

    [Fact]
    public void SupersededJobsAreNotMarkedFailed()
    {
        var tracker = new LatencyJobTracker();
        tracker.TryBegin("old-req", "60|balanced|120");
        tracker.UpdateState("old-req", "Running");
        tracker.UpdateState("old-req", "Superseded", supersededBy: "new-req");
        tracker.UpdateState("old-req", "Failed", "late timeout should not overwrite");

        var job = tracker.Get("old-req")!;
        Assert.Equal("Superseded", job.State);
        Assert.Equal("new-req", job.SupersededBy);
        Assert.Equal("old-req", job.TransitionId);
        Assert.NotEqual(job.JobId, job.TransitionId);
        Assert.NotNull(tracker.Get(job.JobId));
    }

    [Fact]
    public void ProtocolNegotiationRejectsUnknownVersionsAndMissingCapabilities()
    {
        Assert.False(HubProtocol.Negotiate(99, 100).Ok);
        Assert.False(HubProtocol.Negotiate(3, 10).Ok);
        var missing = HubProtocol.Negotiate(1, 2, ["nonexistent-capability"]);
        Assert.False(missing.Ok);
        Assert.Contains("missing_capability", missing.Error);
        var ok = HubProtocol.Negotiate(1, 2, ["liveLatency", "expectedRevision"]);
        Assert.True(ok.Ok);
        Assert.Equal(2, ok.Version);
        Assert.Equal(2, ok.NegotiatedCapabilities.Length);
    }

    [Fact]
    public void EventRingCoalescesTelemetryAndFlagsResyncOnlyOnLifecycleGap()
    {
        var ring = new HubEventRing(capacity: 16);
        for (int i = 0; i < 50; i++)
            ring.Publish("progress", $"{{\"i\":{i}}}", stateRevision: 1, isTelemetry: true);
        var batch = ring.ReadAfter(0);
        Assert.False(batch.ResyncRequired, "telemetry coalescing must not force lifecycle resync");
        Assert.Single(batch.Events);
        Assert.Equal("{\"i\":49}", batch.Events[0].PayloadJson);

        var small = new HubEventRing(capacity: 16);
        for (int i = 0; i < 20; i++)
            small.Publish("lifecycle", $"{{\"n\":{i}}}", stateRevision: i + 1, isTelemetry: false);
        var staleReader = small.ReadAfter(2);
        Assert.True(staleReader.ResyncRequired, "reader that missed evicted lifecycle events must resync from snapshot");

        var ringWithMixed = new HubEventRing(capacity: 16);
        ringWithMixed.Publish("state", "a", 1, isTelemetry: false);
        for (int i = 0; i < 40; i++) ringWithMixed.Publish("progress", "t", 1, isTelemetry: true);
        ringWithMixed.Publish("state", "b", 2, isTelemetry: false);
        var cleanReader = ringWithMixed.ReadAfter(1);
        Assert.False(cleanReader.ResyncRequired);
        Assert.Contains(cleanReader.Events, e => e.Type == "state" && e.PayloadJson == "b");
    }

    [Fact]
    public void GameLatencyHysteresisAppliesDwellCooldownAndManualOverride()
    {
        var policy = new GameLatencyHysteresis(enterDwellMs: 5000, exitDwellMs: 5000, cooldownMs: 15000);
        Assert.Equal(GameLatencyAutoAction.None, policy.Observe(0, true));
        Assert.Equal(GameLatencyAutoAction.None, policy.Observe(3000, true));
        Assert.Equal(GameLatencyAutoAction.None, policy.Observe(4000, false));
        Assert.Equal(GameLatencyAutoAction.None, policy.Observe(10000, true));
        Assert.Equal(GameLatencyAutoAction.Enter, policy.Observe(15000, true));
        Assert.True(policy.InGame);

        policy.NoteManualLatencyOverride();
        Assert.Equal(GameLatencyAutoAction.Exit, policy.Observe(23000, false));
        Assert.Equal(GameLatencyAutoAction.None, policy.Observe(24000, false));
        Assert.False(policy.InGame);
        Assert.False(policy.ManualOverride);

        Assert.Equal(GameLatencyAutoAction.None, policy.Observe(30000, true));
        Assert.Equal(GameLatencyAutoAction.None, policy.Observe(35000, true));
        Assert.Equal(GameLatencyAutoAction.Enter, policy.Observe(41000, true));
    }

    [Fact]
    public void SlidingRateLimiterBoundsBurstWithinWindow()
    {
        var limiter = new SlidingRateLimiter(3, TimeSpan.FromSeconds(60));
        Assert.True(limiter.TryAcquire());
        Assert.True(limiter.TryAcquire());
        Assert.True(limiter.TryAcquire());
        Assert.False(limiter.TryAcquire());
    }
}
