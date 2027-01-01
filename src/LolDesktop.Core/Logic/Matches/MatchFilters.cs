using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Matches;

public static class MatchFilters
{
    private static readonly string[] HiddenMarkers = ["训练", "自定义", "practice", "tutorial", "custom"];
    private static readonly string[] RankedQueueNames = ["单双排", "灵活组排", "灵活排位"];

    public static bool IsHiddenMatch(MatchSummary m)
    {
        if (m.DurationMinutes <= 0) return true;
        if (m.Result is "未完成" or "待定") return true;
        string q = m.QueueName ?? "";
        return HiddenMarkers.Any(marker => q.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsRankedMatch(int queueId, string? queueName = null)
    {
        if (queueId is 420 or 440) return true;
        if (string.IsNullOrWhiteSpace(queueName)) return false;
        return RankedQueueNames.Any(n => queueName.Contains(n, StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<MatchSummary> FilterPage(
        IReadOnlyList<MatchSummary> matches,
        string? query = null,
        string resultFilter = "all",
        string queueFilter = "all")
    {
        string q = (query ?? "").Trim();
        return matches.Where(m =>
        {
            if (resultFilter == "win" && m.Result != "胜利") return false;
            if (resultFilter == "loss" && m.Result != "失败") return false;
            if (queueFilter != "all" && !string.Equals(m.QueueName, queueFilter, StringComparison.OrdinalIgnoreCase))
                return false;
            if (q.Length > 0)
            {
                bool hit = m.ChampionName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || m.QueueName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || m.Participants.Any(p => p.DisplayRiotId.Contains(q, StringComparison.OrdinalIgnoreCase));
                if (!hit) return false;
            }
            return true;
        }).ToList();
    }
}
