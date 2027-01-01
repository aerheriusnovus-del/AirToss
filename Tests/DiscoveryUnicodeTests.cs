using AirToss.Core;
using Xunit;

namespace AirToss.Tests;

public sealed class DiscoveryUnicodeTests
{
    [Fact]
    public void ChineseInstanceAndEmojiNamesSurviveFullDiscoveryNames()
    {
        var txt = new Dictionary<string, string> { ["deviceid"] = "AA:BB:CC:DD:EE:01" };
        var receivers = ReceiverAggregator.Build(
        [
            new ServiceRecord("客厅 HomePod._airplay._tcp.local", "_airplay._tcp.local", "10.0.0.8", 7000, txt),
            new ServiceRecord("Liang's ._音箱 🎵._airplay._tcp.local", "_airplay._tcp.local", "10.0.0.9", 7000, new Dictionary<string, string> { ["pi"] = "pi-1234" }),
            new ServiceRecord("AABB@书房的音箱._raop._tcp.local", "_raop._tcp.local", "10.0.0.10", 7000, new Dictionary<string, string> { ["deviceid"] = "AA:BB:CC:DD:EE:02" })
        ]);
        Assert.Equal(3, receivers.Count);
        Assert.Contains(receivers, r => r.Name == "客厅 HomePod");
        Assert.Contains(receivers, r => r.Name == "Liang's ._音箱 🎵");
        Assert.Contains(receivers, r => r.Name == "书房的音箱" && r.DeviceId == "AA:BB:CC:DD:EE:02");
    }

    [Fact]
    public void StableIdentitySurvivesDhcpAddressChanges()
    {
        var first = Assert.Single(ReceiverAggregator.Build(
            [new ServiceRecord("卧室 HomePod._airplay._tcp.local", "_airplay._tcp.local", "10.0.0.20", 7000, new Dictionary<string, string> { ["pi"] = "A1B2-C3D4" })]));
        var moved = Assert.Single(ReceiverAggregator.Build(
            [new ServiceRecord("卧室 HomePod._airplay._tcp.local", "_airplay._tcp.local", "192.168.31.50", 7000, new Dictionary<string, string> { ["pi"] = "A1B2-C3D4" })]));
        Assert.Equal("A1B2-C3D4", first.DeviceId);
        Assert.Equal(first.Id, moved.Id);
        Assert.Equal("10.0.0.20", first.Address);
        Assert.Equal("192.168.31.50", moved.Address);
        Assert.NotEqual(first.TransportKey, moved.TransportKey);
    }
}
