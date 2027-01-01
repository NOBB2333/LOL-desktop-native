namespace LolDesktop.Core.Logic.Champions;

public sealed record ScopeOption(string Value, string Label);

public static class ChampionStatsScope
{
    public const string FallbackRegion = "global";
    public const string FallbackTier = "emerald_plus";

    public static readonly IReadOnlyList<ScopeOption> Regions =
    [
        new("global", "全球 (Global)"), new("kr", "韩服 (KR)"), new("na", "美服 (NA)"),
        new("euw", "欧西 (EUW)"), new("eune", "欧东 (EUNE)"), new("jp", "日服 (JP)"),
        new("br", "巴西 (BR)"), new("lan", "拉美北 (LAN)"), new("las", "拉美南 (LAS)"),
        new("oce", "大洋洲 (OCE)"), new("tr", "土耳其 (TR)"), new("ru", "俄服 (RU)"),
        new("sg", "新加坡 (SG)"), new("id", "印尼 (ID)"), new("ph", "菲律宾 (PH)"),
        new("th", "泰国 (TH)"), new("vn", "越南 (VN)"), new("tw", "台服 (TW)"),
        new("me", "中东 (ME)")
    ];

    public static readonly IReadOnlyList<ScopeOption> Tiers =
    [
        new("emerald_plus", "翡翠+"), new("diamond_plus", "钻石+"),
        new("platinum_plus", "铂金+"), new("gold_plus", "黄金+"),
        new("master_plus", "大师+"), new("grandmaster", "宗师"),
        new("challenger", "王者"), new("all", "全分段")
    ];

    private static readonly Dictionary<string, string> PlatformToRegion = new(StringComparer.OrdinalIgnoreCase)
    {
        ["LA1"] = "lan", ["LA2"] = "las", ["NA1"] = "na", ["NA"] = "na",
        ["EUW1"] = "euw", ["EUW"] = "euw", ["EUN1"] = "eune", ["EUNE"] = "eune",
        ["JP1"] = "jp", ["JP"] = "jp", ["BR1"] = "br", ["BR"] = "br",
        ["OC1"] = "oce", ["OCE"] = "oce", ["TR1"] = "tr", ["TR"] = "tr",
        ["RU"] = "ru", ["SG2"] = "sg", ["SG"] = "sg", ["PH2"] = "ph", ["PH"] = "ph",
        ["TH2"] = "th", ["TH"] = "th", ["VN2"] = "vn", ["VN"] = "vn",
        ["TW2"] = "tw", ["TW"] = "tw", ["ME1"] = "me", ["ME"] = "me", ["KR"] = "kr"
    };

    public static string RegionForPlatform(string? platformId)
    {
        string norm = FormatUtils.NormalizePlatformId(platformId);
        return !string.IsNullOrEmpty(norm) && PlatformToRegion.TryGetValue(norm, out string? r) ? r : FallbackRegion;
    }
}
