using AirToss.Core;

namespace AirToss.UI;

internal sealed record HomePodColor(string Key, string Name);

internal sealed record HomePodProduct(string Name, Func<HomePodColor[]> ColorsFactory)
{
    public HomePodColor[] Colors => ColorsFactory();
}

internal static class HomePodCatalog
{
    static HomePodColor White => new("white", L.Z("白色"));
    static HomePodColor Midnight => new("midnight", L.Z("午夜色"));
    static HomePodColor Gray => new("spacegray", L.Z("深空灰色"));
    static HomePodColor Blue => new("blue", L.Z("蓝色"));

    static HomePodProduct Mini => new("HomePod mini", () =>
        [White, Midnight, Gray, Blue, new("yellow", L.Z("黄色")), new("orange", L.Z("橙色"))]);

    static HomePodProduct Mini2 => new("HomePod mini 2", () =>
        [White, Midnight, Blue, new("pink", L.Z("粉色")), new("green", L.Z("绿色"))]);

    static HomePodProduct Original => new(L.Z("HomePod（第一代）"), () => [White, Gray]);

    static HomePodProduct Second => new(L.Z("HomePod（第二代）"), () => [White, Midnight]);

    static HomePodProduct Unknown => new(L.Z("AirPlay 音箱"), () => []);

    public static HomePodProduct Resolve(string? model) => model?.Trim().ToLowerInvariant() switch
    {
        "audioaccessory1,1" or "audioaccessory1,2" or "a1639" => Original,
        "audioaccessory5,1" or "audioaccessorysingle5,1" or "a2374" or "a2531" => Mini,
        "audioaccessory6,1" or "a2825" or "a2878" => Second,
        "audioaccessory11,1" or "a3374" => Mini2,
        _ => Unknown
    };
}
