using AirToss.Core;
using Xunit;

namespace AirToss.Tests;

public sealed class StudioRouteResolutionTests
{
    static void AssertMatch(RouteResolution r, bool apply, bool local, bool captured, string? warning = null)
    {
        Assert.True(apply == r.ShouldApply && local == r.IsAudibleLocally && captured == r.IsCapturedToHomePod && warning == r.WarningOrErrorCode,
            $"got=(apply:{r.ShouldApply}, local:{r.IsAudibleLocally}, cap:{r.IsCapturedToHomePod}, warn:{r.WarningOrErrorCode})");
        Assert.Equal(warning, r.WarningOrErrorCode);
    }

    static string Check(string target, RouteContext ctx, bool apply, bool local, bool captured, string? warning = null)
    {
        var r = StudioRouting.ResolveAppRoute(target, ctx);
        AssertMatch(r, apply, local, captured, warning);
        return r.EffectiveDestinationId;
    }

    [Fact]
    public void ExplicitScenarioChecks()
    {
        var same = new RouteContext("A", "A", "", "A", true, true);
        Check("homepod", same, true, false, true);
        Check("speaker", same, false, false, true, "direct-speaker-captured");
        Check("default", same, true, false, true);
        Check("B", same, true, true, false);

        var sep = same with { SpeakerId = "B", DefaultEndpointId = "B" };
        Check("speaker", sep, true, true, false);
        Check("homepod", sep, true, false, true);
        Check("default", sep, true, true, false);
        Check("speaker", sep with { Connected = false }, true, true, false);

        var cable = new RouteContext("CABLE", "CABLE", "CABLE", "A", true, false);
        Check("homepod", cable, true, false, true);
        Check("speaker", cable, true, true, false);
        Check("default", cable, true, false, true);
        Check("CABLE", cable, true, false, true);

        var cableIdle = cable with { Connected = false, CaptureOutputId = null };
        Check("homepod", cableIdle, true, true, false);
        Check("speaker", cableIdle, true, true, false);
        Check("speaker", new RouteContext("A", "A", "CABLE", "A", true, true), false, false, true, "direct-speaker-captured");
        Check("speaker", new RouteContext("B", "A", "CABLE", "B", true, true), true, true, false);
    }

    [Fact]
    public void HardwareServiceIdentifiesRenamedVirtualCableAndFormFactorSpeakers()
    {
        var renamedCable = StudioRouting.Classify(new("cable1", "我的音箱", "自定义描述", "VBAudioVACWDM", 1));
        Assert.True(renamedCable.IsCable);
        Assert.False(renamedCable.IsSpeaker);

        var sameDriverAux = StudioRouting.Classify(new("cable16", "改名辅助线", "描述", "VBAudioVACWDM", 2));
        Assert.True(StudioRouting.Conflicts(renamedCable, sameDriverAux));
        Assert.Equal("VBAudioVACWDM", renamedCable.DriverName);

        var hifi = StudioRouting.Classify(new("hifi", "Hi-Fi 输入", "Hi-Fi", "VBAudioHFVAIO", 1));
        Assert.True(hifi.IsCable);
        Assert.False(StudioRouting.Conflicts(renamedCable, hifi));

        var headphones = StudioRouting.Classify(new("hp", "耳机 (USB DAC)", "USB Audio", "usb", 3));
        Assert.False(headphones.IsCable);
        Assert.False(headphones.IsSpeaker);
        var speakers = StudioRouting.Classify(new("spk", "扬声器 (USB DAC)", "USB Audio", "usb", 1));
        Assert.True(speakers.IsSpeaker);

        var chosen = StudioRouting.SelectEndpoints([headphones, speakers, renamedCable], "cable1", "");
        Assert.Equal("spk", chosen.Speaker);
    }
}
