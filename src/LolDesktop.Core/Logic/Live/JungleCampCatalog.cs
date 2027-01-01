using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Matches;

namespace LolDesktop.Core.Logic.Live;

public sealed record JungleCampSpot(int Team, string Camp, double X, double Y, string Label, string ShortLabel);

/// <summary>
/// SINGLE SOURCE OF TRUTH for Summoner's Rift jungle camp coordinates (eliminates the old
/// Zig detectStartCamp vs TS gameMap.ts duplication).
/// </summary>
public static class JungleCampCatalog
{
    public static readonly IReadOnlyList<JungleCampSpot> Spots =
    [
        new(DomainConstants.TeamBlue, "blue", 3830, 7880, "蓝 Buff", "蓝"),
        new(DomainConstants.TeamBlue, "wolves", 3800, 6440, "三狼", "三狼"),
        new(DomainConstants.TeamBlue, "red", 7760, 4010, "红 Buff", "红"),
        new(DomainConstants.TeamBlue, "raptors", 6970, 5460, "F6", "F6"),

        new(DomainConstants.TeamRed, "blue", 10990, 7000, "蓝 Buff", "蓝"),
        new(DomainConstants.TeamRed, "wolves", 11020, 8440, "三狼", "三狼"),
        new(DomainConstants.TeamRed, "red", 7060, 10870, "红 Buff", "红"),
        new(DomainConstants.TeamRed, "raptors", 7850, 9420, "F6", "F6")
    ];

    public static readonly IReadOnlyDictionary<string, string> ZoneLabels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["top"] = "上路",
        ["mid"] = "中路",
        ["bot"] = "下路"
    };

    public static readonly string[] CampOrder = ["blue", "red", "wolves", "raptors"];

    public static string CampLabel(string camp) => camp switch
    {
        "blue" => "蓝 Buff",
        "red" => "红 Buff",
        "wolves" => "三狼",
        "raptors" => "F6",
        _ => camp
    };

    public static (int Side, string Camp) DetectStartCamp(double x, double y)
    {
        JungleCampSpot best = Spots[0];
        double bestDist = double.MaxValue;
        foreach (JungleCampSpot spot in Spots)
        {
            double dx = x - spot.X;
            double dy = y - spot.Y;
            double dist = dx * dx + dy * dy;
            if (dist < bestDist) { bestDist = dist; best = spot; }
        }
        return (best.Team, best.Camp);
    }

    public static string ClassifyZone(double x, double y)
    {
        if (x < 5000 && y > 9000) return "top";
        if (x > 9000 && y < 5000) return "bot";
        if (Math.Abs(y - x) <= 3500) return "mid";
        return y > x ? "top" : "bot";
    }

    public static string? ClassifyGankZone(double x, double y)
    {
        if (x < 5000 && y > 9000) return "top";
        if (x > 9000 && y < 5000) return "bot";
        double midPoint = (x + y) / 2.0;
        if (Math.Abs(y - x) < 4000 && midPoint > 3000 && midPoint < 12000) return "mid";
        return null;
    }

    /// <summary>Maps invade counts onto the opposite half of the map where the camp physically sits.</summary>
    public static (int Own, int Invade) ClearCountsAt(JungleCampGroups camps, int side, string camp) =>
        side == DomainConstants.TeamBlue
            ? (camps.BlueOwn.Get(camp), camps.RedInvade.Get(camp))
            : (camps.RedOwn.Get(camp), camps.BlueInvade.Get(camp));

    public static int CampMarkerSize(int count, int max, int min = 8, int span = 9) =>
        count <= 0 ? 0 : max <= 0 ? min : min + (int)Math.Round(count / (double)max * span);

    public static string DescribeCamps(JungleCampCounts counts, int limit = 2)
    {
        int total = counts.Total;
        if (total <= 0) return "无样本";
        var top = CampOrder
            .Select(c => (Camp: c, Count: counts.Get(c)))
            .Where(x => x.Count > 0)
            .OrderByDescending(x => x.Count)
            .Take(limit)
            .Select(x => $"{CampLabel(x.Camp)} 开 {(int)Math.Round(x.Count / (double)total * 100)}%");
        return string.Join(" · ", top);
    }

    public static bool IsJunglePosition(string? position)
    {
        string p = (position ?? "").Trim().ToUpperInvariant();
        return p is "JUNGLE" or "JUG";
    }

    public static bool HasSmite(IEnumerable<SpellSummary>? spells) =>
        spells is not null && spells.Any(s =>
            s.Id == DomainConstants.SmiteSpellId ||
            string.Equals(s.Name, "惩戒", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s.Name, "Smite", StringComparison.OrdinalIgnoreCase));

    public static bool IsCurrentJungler(PlayerProfile player) =>
        IsJunglePosition(player.AssignedPosition) || HasSmite(player.SummonerSpells);

    public static (double Left, double Top) ToMapImage(double x, double y, double width, double height) =>
        StructuresMap.ToImageCoords(x, y, width, height);
}
