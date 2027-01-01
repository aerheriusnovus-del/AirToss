using AirToss.Core;
using Xunit;

namespace AirToss.Tests;

public sealed class AdaptiveDelayTests
{
    [Fact]
    public void MissingFeedbackNeverSelectsAValue()
    {
        var policy = new AdaptiveDelay();
        for (long time = 1000; time <= 120000; time += 1000)
            Assert.Null(policy.Observe(time, null, 0, 0, 180, "balanced", true));
    }

    [Fact]
    public void PoorWindowRaisesTargetWithinRange()
    {
        var policy = new AdaptiveDelay();
        int? result = null;
        for (long time = 1000; time <= 11000; time += 1000)
            result = policy.Observe(time, 15, time == 5000 ? 2 : 0, 0, 490, "stable", true);
        Assert.Equal(500, result);
    }

    [Fact]
    public void DisabledModeCannotSelectAValue()
    {
        var policy = new AdaptiveDelay();
        for (long time = 1000; time <= 120000; time += 1000)
            Assert.Null(policy.Observe(time, 15, 5, 0, 180, "balanced", false));
    }

    [Fact]
    public void StableNetworkReducesTargetGraduallyWithoutCrossingFloor()
    {
        var policy = new AdaptiveDelay();
        int target = 160;
        int changes = 0;
        for (long time = 1000; time <= 250000; time += 1000)
        {
            var next = policy.Observe(time, 15, 0, 0, target, "aggressive", true);
            if (next.HasValue) { target = next.Value; changes++; }
        }
        Assert.Equal(120, target);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void UnderrunRaisesTargetAndResetsStability()
    {
        var policy = new AdaptiveDelay();
        int? result = null;
        for (long time = 1000; time <= 11000; time += 1000)
            result = policy.Observe(time, 12, 0, time == 4000 ? 1 : 0, 180, "balanced", true);
        Assert.Equal(220, result);
    }
}

public sealed class LatencyPolicyExtendedTests
{
        [Fact]
        public void AdaptiveOffsetNeverOverwritesManualPreference()
        {
            var settings = new AppSettings { LatencyMode = "custom", CustomBufferMs = 300, LatencyPolicy = "manual", AdaptiveOffsetMs = 40 };
            Assert.Equal(300, settings.Latency("pod"));
            settings.LatencyPolicy = "balanced";
            Assert.Equal(340, settings.Latency("pod"));
            Assert.Equal(300, settings.ManualLatency("pod"));
            settings.LatencyPolicy = "manual";
            Assert.Equal(300, settings.Latency("pod"));
            Assert.Equal(300, settings.Options("pod").CustomBufferMs ?? settings.CustomBufferMs);
        }

        [Fact]
        public void AdaptiveContextExplainsLocalUnderrunSeparatelyFromNetwork()
        {
            var adaptive = new AdaptiveDelay();
            AdaptiveDecision? decision = null;
            for (long now = 1000; now <= 12_000; now += 1000)
            {
                decision = adaptive.Observe(new AdaptiveContext(now, null, null, 0, now == 1000 ? 1 : 0, 0, 300, 0, "balanced", true, false));
                if (decision != null) break;
            }
            Assert.NotNull(decision);
            Assert.Equal("local_underrun", decision!.Category);
            Assert.Contains("本机采集欠载", decision.Reason);
            Assert.Equal(330, decision.TargetMs);
            Assert.Equal(30, decision.NewOffsetMs);
        }

        [Fact]
        public void AdaptiveContextPausesInTransitionAndDeduplicatesRttSeq()
        {
            var adaptive = new AdaptiveDelay();
            for (long now = 0; now < 30_000; now += 10_000)
            {
                var paused = adaptive.Observe(new AdaptiveContext(now + 1000, 5, 1, 10, 5, 20, 240, 0, "balanced", true, true));
                Assert.Null(paused);
            }
            AdaptiveDecision? result = null;
            for (long now = 1000; now <= 200_000; now += 10_000)
            {
                result ??= adaptive.Observe(new AdaptiveContext(now, 5, 1, 0, 0, 0, 240, 0, "aggressive", true, false));
                if (result != null) break;
            }
            Assert.Null(result);
        }

        [Fact]
        public void AdaptiveTargetSupportsArbitraryValuesBeyondFiveHundred()
        {
            var adaptive = new AdaptiveDelay();
            AdaptiveDecision? decision = null;
            for (int window = 0; window < 6 && decision is null; window++)
            {
                for (int s = 0; s < 10; s++)
                {
                    decision = adaptive.Observe(new AdaptiveContext(10_000 * window + s * 1000 + 100, 20, window * 10 + s, 0, 1, 0, 480, 80, "balanced", true, false));
                    if (decision != null) break;
                }
            }
            Assert.NotNull(decision);
            Assert.InRange(decision!.TargetMs, 120, 2000);
            Assert.NotEqual(500, decision.TargetMs);
        }

        [Theory]
        [InlineData(120, 120, 0, LatencyPlanKind.Smooth)]
        [InlineData(2000, 120, 1880, LatencyPlanKind.Smooth)]
        [InlineData(100, 120, -1, LatencyPlanKind.Reconfigure)]
        [InlineData(200, 50, 150, LatencyPlanKind.Smooth)]
        public void PlannerUsesSessionBaseAndCapabilityInsteadOfFixed120(int target, int baseMs, int expectedExtra, LatencyPlanKind expectedKind)
        {
            var caps = EngineCapabilities.Current;
            var plan = TransitionPlanner.Plan(target, "balanced", baseMs, true, true, PlaybackState.Streaming, caps);
            Assert.Equal(expectedKind, plan.Kind);
            if (expectedKind == LatencyPlanKind.Smooth) Assert.Equal(expectedExtra, plan.ExtraMs);
        }

        [Fact]
        public void PlannerRespectsLegacyEngineAndCalibrationGate()
        {
            var legacy = EngineCapabilities.Legacy;
            Assert.Equal(LatencyPlanKind.Smooth, TransitionPlanner.Plan(300, "balanced", 120, true, true, PlaybackState.Streaming, legacy).Kind);
            Assert.Equal(LatencyPlanKind.Reconfigure, TransitionPlanner.Plan(600, "balanced", 120, true, true, PlaybackState.Streaming, legacy).Kind);
            Assert.Equal(LatencyPlanKind.Reconfigure, TransitionPlanner.Plan(300, "balanced", 100, true, true, PlaybackState.Streaming, legacy).Kind);
            var transitioning = new SessionSnapshot(PlaybackState.Streaming, LatencyTransition: new LatencyTransitionInfo("Transitioning"));
            Assert.False(TransitionPlanner.CanCalibrate(transitioning));
            var stable = new SessionSnapshot(PlaybackState.Streaming, LatencyTransition: new LatencyTransitionInfo("Stable"));
            Assert.True(TransitionPlanner.CanCalibrate(stable));
        }
}
