using System.Globalization;
using System.Text.RegularExpressions;
using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic;

public sealed record RegionInfo(string Id, string Label, string Group);

public sealed record CnRegionGroup(string Code, string Name, IReadOnlyList<string> LegacyServers);

public static partial class FormatUtils
{
    public static readonly IReadOnlyList<RegionInfo> CnPlatformRegions =
    [
        new("HN1", "艾欧尼亚", "独立大区"),
        new("HN10", "黑色玫瑰", "独立大区"),
        new("BGP2", "峡谷之巅", "独立大区"),
        new("NJ100", "联盟一区", "联盟大区"),
        new("GZ100", "联盟二区", "联盟大区"),
        new("CQ100", "联盟三区", "联盟大区"),
        new("TJ100", "联盟四区", "联盟大区"),
        new("TJ101", "联盟五区", "联盟大区")
    ];

    public static readonly IReadOnlyList<CnRegionGroup> CnRegionOverview =
    [
        new("NJ100", "联盟一区", ["祖安", "皮尔特沃夫", "巨神峰", "教育网", "男爵领域", "均衡教派", "影流", "守望之海"]),
        new("GZ100", "联盟二区", ["卡拉曼达", "暗影岛", "征服之海", "诺克萨斯", "战争学院", "雷瑟守备"]),
        new("CQ100", "联盟三区", ["班德尔城", "裁决之地", "水晶之痕", "钢铁烈阳", "皮城警备"]),
        new("TJ100", "联盟四区", ["比尔吉沃特", "弗雷尔卓德", "扭曲丛林"]),
        new("TJ101", "联盟五区", ["德玛西亚", "无畏先锋", "恕瑞玛", "巨龙之巢"]),
        new("HN10", "黑色玫瑰", ["黑色玫瑰（独立大区）"]),
        new("HN1", "艾欧尼亚", ["艾欧尼亚（独立大区）"]),
        new("BGP2", "峡谷之巅", ["峡谷之巅（独立大区）"])
    ];

    private static readonly Dictionary<string, string> OverseasRegionLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["KR"] = "韩服",
        ["NA1"] = "美服",
        ["NA"] = "美服",
        ["EUW"] = "欧西",
        ["EUW1"] = "欧西",
        ["EUN1"] = "欧东",
        ["EUNE"] = "欧东",
        ["JP"] = "日服",
        ["JP1"] = "日服",
        ["SG2"] = "新加坡",
        ["TW2"] = "台服",
        ["PH2"] = "菲律宾",
        ["VN2"] = "越南",
        ["TH2"] = "泰国",
        ["BR1"] = "巴西",
        ["LA1"] = "拉美北",
        ["LA2"] = "拉美南",
        ["OC1"] = "大洋洲",
        ["TR1"] = "土耳其",
        ["RU"] = "俄服",
        ["PBE"] = "测试服",
        ["ME1"] = "中东"
    };

    private static readonly Dictionary<string, string> TierLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["IRON"] = "黑铁",
        ["BRONZE"] = "青铜",
        ["SILVER"] = "白银",
        ["GOLD"] = "黄金",
        ["PLATINUM"] = "铂金",
        ["EMERALD"] = "翡翠",
        ["DIAMOND"] = "钻石",
        ["MASTER"] = "大师",
        ["GRANDMASTER"] = "宗师",
        ["CHALLENGER"] = "王者",
        ["UNRANKED"] = "未定级"
    };

    private static readonly Dictionary<string, string> PositionLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["TOP"] = "上路",
        ["JUNGLE"] = "打野",
        ["JUG"] = "打野",
        ["MIDDLE"] = "中路",
        ["MID"] = "中路",
        ["BOTTOM"] = "下路",
        ["BOT"] = "下路",
        ["ADC"] = "下路",
        ["UTILITY"] = "辅助",
        ["SUPPORT"] = "辅助",
        ["SUP"] = "辅助",
        ["FILL"] = "补位"
    };

    public static string NormalizePlatformId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string value = raw.Trim().ToUpperInvariant();
        if (value.StartsWith("TENCENT_", StringComparison.Ordinal) || value.StartsWith("TENCENT-", StringComparison.Ordinal))
            value = value[8..];
        Match m = EmbeddedServerRegex().Match(value);
        return m.Success ? m.Value : value;
    }

    public static string RegionLabel(string? platformId)
    {
        if (string.IsNullOrWhiteSpace(platformId)) return "未知大区";
        string norm = NormalizePlatformId(platformId);
        foreach (RegionInfo info in CnPlatformRegions)
        {
            if (string.Equals(info.Id, norm, StringComparison.OrdinalIgnoreCase))
                return info.Label;
        }
        return OverseasRegionLabels.TryGetValue(norm, out string? label) ? label : norm;
    }

    public static string ConnectionStatusLabel(ConnectionStatus status) => status switch
    {
        ConnectionStatus.Connected => "已连接",
        ConnectionStatus.Connecting => "连接中…",
        ConnectionStatus.Error => "连接异常",
        _ => "未连接"
    };

    public static string AutomationActionLabel(string? actionType) => (actionType ?? "").Trim().ToLowerInvariant() switch
    {
        "" => "未知操作",
        "accept" or "ready-check" => "自动接受",
        "pick" => "自动选人",
        "ban" => "自动禁人",
        "hover" => "预选英雄",
        "aram-swap" or "aram-grab" => "大乱斗换人",
        "dodge" => "秒退",
        "leave-lobby" => "退出房间",
        "play-again" => "再来一局",
        "reconnect" => "重连对局",
        "shortcut" => "快捷消息",
        _ => actionType!.Trim()
    };

    public static string PresenceLabel(AccountPresence presence, bool isFixture = false) =>
        isFixture ? "演示预览" : presence switch
        {
            AccountPresence.Offline => "离线",
            AccountPresence.Online => "在线",
            AccountPresence.Away => "离开",
            AccountPresence.InQueue => "正在排队",
            AccountPresence.CustomLobby => "自定义房间",
            AccountPresence.ReadyCheck => "准备确认",
            AccountPresence.ChampSelect => "英雄选择",
            AccountPresence.InGame => "游戏中",
            AccountPresence.Spectating => "观战中",
            AccountPresence.EndOfGame => "结算中",
            _ => "状态未知"
        };

    public static string PhaseLabel(string? phase) => (phase ?? "").Trim() switch
    {
        "" or "None" => "大厅空闲",
        "Lobby" => "房间中",
        "Matchmaking" => "匹配中",
        "ReadyCheck" => "准备确认",
        "ChampSelect" => "英雄选择",
        "GameStart" => "加载对局",
        "InProgress" => "对局中",
        "Reconnect" => "等待重连",
        "PreEndOfGame" => "对局结束",
        "WaitingForStats" => "等待结算",
        "EndOfGame" => "结算页面",
        "WatchInProgress" or "Spectating" or "Watching" => "观战中",
        "FailedToLaunch" => "启动失败",
        _ => phase ?? "未知"
    };

    public static string PositionLabel(string? pos)
    {
        if (string.IsNullOrWhiteSpace(pos)) return "未知";
        string key = pos.Trim();
        return PositionLabels.TryGetValue(key, out string? label) ? label : key;
    }

    public static string NormalizePosition(string? pos)
    {
        if (string.IsNullOrWhiteSpace(pos)) return "";
        return pos.Trim().ToUpperInvariant() switch
        {
            "MID" or "MIDDLE" => "MIDDLE",
            "ADC" or "BOT" or "BOTTOM" => "BOTTOM",
            "SUP" or "SUPPORT" or "UTILITY" => "UTILITY",
            "JUG" or "JUNGLE" => "JUNGLE",
            "TOP" => "TOP",
            _ => pos.Trim().ToUpperInvariant()
        };
    }

    public static string TierLabel(string? tier)
    {
        if (string.IsNullOrWhiteSpace(tier)) return "—";
        return TierLabels.TryGetValue(tier.Trim(), out string? label) ? label : tier.Trim();
    }

    public static string RankLabel(RankQueueSummary? rank)
    {
        if (rank is null || string.IsNullOrWhiteSpace(rank.Tier)) return "—";
        string tier = rank.Tier.Trim().ToUpperInvariant();
        if (tier is "UNRANKED" or "NA") return "—";
        string cn = TierLabel(tier);
        if (tier is "MASTER" or "GRANDMASTER" or "CHALLENGER")
            return $"{cn} {rank.LeaguePoints} LP";
        string div = string.IsNullOrWhiteSpace(rank.Division) ? "" : $" {rank.Division}";
        return $"{cn}{div} {rank.LeaguePoints} LP";
    }

    public static string RankShort(string? tier, string? division)
    {
        if (string.IsNullOrWhiteSpace(tier)) return "未定级";
        string t = tier.Trim().ToUpperInvariant();
        if (t is "UNRANKED" or "NA") return "未定级";
        string cn = TierLabel(t);
        if (t is "MASTER" or "GRANDMASTER" or "CHALLENGER") return cn;
        return string.IsNullOrWhiteSpace(division) ? cn : $"{cn} {division}";
    }

    /// <summary>Honest percentage formatting: missing team data MUST display "—", never 0% or 100%.</summary>
    public static string PercentOrDash(double? ratio, int decimals = 0)
    {
        if (ratio is null || !double.IsFinite(ratio.Value)) return "—";
        double pct = ratio.Value * 100.0;
        return decimals <= 0
            ? $"{Math.Round(pct):0}%"
            : pct.ToString($"F{decimals}", CultureInfo.InvariantCulture) + "%";
    }

    public static string CompactGold(double value)
    {
        double abs = Math.Abs(value);
        if (abs < 1000.0) return $"{Math.Round(abs):0}";
        double k = abs / 1000.0;
        // Preserve 1 decimal for 2-digit k (10.4k, 12.8k); drop decimal only >= 100k.
        return k >= 100.0
            ? $"{k:F0}k"
            : $"{k:F1}k";
    }

    public static string SignedGold(double value)
    {
        if (Math.Abs(value) < 0.5) return "0";
        return value > 0 ? $"+{CompactGold(value)}" : $"-{CompactGold(value)}";
    }

    public static string ClockOf(double seconds)
    {
        int clamped = Math.Max(0, (int)Math.Round(seconds));
        int m = clamped / 60;
        int s = clamped % 60;
        return $"{m:D2}:{s:D2}";
    }

    public static string DurationLabel(double minutes)
    {
        if (!double.IsFinite(minutes) || minutes <= 0) return "未完成";
        int totalSec = (int)Math.Round(minutes * 60.0);
        return $"{totalSec / 60}分{totalSec % 60:D2}秒";
    }

    public static string KdaRatioText(int kills, int deaths, int assists)
    {
        if (deaths <= 0) return "完美";
        return ((kills + assists) / (double)deaths).ToString("F2", CultureInfo.InvariantCulture);
    }

    public static DateTimeOffset? ParseTimestamp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string fixedRaw = LegacyDotPlusRegex().Replace(raw.Trim(), ".$1Z");
        if (DateTimeOffset.TryParse(fixedRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            return dto;
        return null;
    }

    public static string ShortDateTime(string? iso)
    {
        DateTimeOffset? parsed = ParseTimestamp(iso);
        return parsed is null ? "—" : parsed.Value.LocalDateTime.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    public static string FullDateTime(string? iso)
    {
        DateTimeOffset? parsed = ParseTimestamp(iso);
        return parsed is null ? "—" : parsed.Value.LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    public static string RelativeTime(string? iso, DateTimeOffset? now = null)
    {
        DateTimeOffset? parsed = ParseTimestamp(iso);
        if (parsed is null) return "—";
        TimeSpan diff = (now ?? DateTimeOffset.UtcNow) - parsed.Value;
        if (diff.TotalMinutes < 1) return "刚刚";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}分钟前";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}小时前";
        if (diff.TotalDays < 30) return $"{(int)diff.TotalDays}天前";
        return parsed.Value.LocalDateTime.ToString("MM-dd", CultureInfo.InvariantCulture);
    }

    public static string RecordingItemImageUrl(int itemId) =>
        itemId > 0 ? $"https://ddragon.leagueoflegends.com/cdn/16.16.1/img/item/{itemId}.png" : "";

    public static string CompactNumber(int value) =>
        value >= 10_000 ? $"{value / 1000.0:F1}k" : value.ToString(CultureInfo.InvariantCulture);

    public static string TeamLabel(int team) => team switch
    {
        DomainConstants.TeamBlue => "蓝方",
        DomainConstants.TeamRed => "红方",
        _ => "未知方"
    };

    public static string DomainErrorHint(string code) => code switch
    {
        "LcuNotRunning" => "请先启动英雄联盟客户端并登录，或在设置页切到演示预览模式。",
        "LcuRequestFailed" => "客户端本地接口响应异常，可稍后重试或检查客户端状态。",
        "SummonerLookupFailed" => "未能定位该召唤师，请确认 Riot ID（名字#编号）是否正确。",
        "PlatformMismatch" => "跨区查询受限：只能查看已定位大区的等级与 SGP 战绩。",
        "AccountChanged" => "客户端登录账号已切换，请刷新页面以加载新账号数据。",
        _ => "操作未能完成，请重试。"
    };

    [GeneratedRegex(@"(HN10|HN1|BGP2|NJ100|GZ100|CQ100|TJ101|TJ100)", RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedServerRegex();

    [GeneratedRegex(@"\.\+(\d+)Z$", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyDotPlusRegex();
}
