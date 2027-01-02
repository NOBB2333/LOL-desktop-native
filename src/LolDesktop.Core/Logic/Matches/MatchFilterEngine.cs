using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Matches;

/// <summary>
/// Composable multi-facet match history filter engine.
/// </summary>
public static class MatchFilterEngine
{
    public static IReadOnlyList<MatchSummary> Apply(
        IReadOnlyList<MatchSummary> matches,
        MatchFilterQuery query,
        IReadOnlyDictionary<long, MatchTimeline>? timelines = null)
    {
        ArgumentNullException.ThrowIfNull(matches);
        ArgumentNullException.ThrowIfNull(query);

        string normPos = string.IsNullOrWhiteSpace(query.Position) ||
                         string.Equals(query.Position, "all", StringComparison.OrdinalIgnoreCase)
            ? ""
            : FormatUtils.NormalizePosition(query.Position);
        string resultFilter = (query.Result ?? "all").Trim().ToLowerInvariant();
        string teammateNeedle = (query.TeammateQuery ?? "").Trim();

        var filtered = new List<MatchSummary>();
        foreach (MatchSummary m in matches)
        {
            if (query.ChampionId is > 0 && m.ChampionId != query.ChampionId.Value)
                continue;

            if (normPos.Length > 0 &&
                !string.Equals(FormatUtils.NormalizePosition(m.Position), normPos, StringComparison.Ordinal))
                continue;

            if (query.QueueId is > 0 && m.QueueId != query.QueueId.Value)
                continue;

            if (!MatchesResult(m, resultFilter))
                continue;

            if (query.ItemId is > 0 && !m.Items.Any(i => i.Id == query.ItemId.Value))
                continue;

            if (query.RuneId is > 0 && !m.Runes.Any(r => r.Id == query.RuneId.Value))
                continue;

            if (query.MinDurationMin.HasValue && m.DurationMinutes < query.MinDurationMin.Value)
                continue;

            if (query.MaxDurationMin.HasValue && m.DurationMinutes > query.MaxDurationMin.Value)
                continue;

            if (query.MinDamageShare.HasValue && m.DamageShare < query.MinDamageShare.Value)
                continue;

            if (teammateNeedle.Length > 0 && !MatchesTeammate(m, teammateNeedle))
                continue;

            if (query.OnlyMultiKill && !HasMultiKill(m, timelines))
                continue;

            filtered.Add(m);
        }

        return filtered;
    }

    private static bool MatchesResult(MatchSummary match, string resultFilter) => resultFilter switch
    {
        "" or "all" => true,
        "win" => string.Equals(match.Result, "胜利", StringComparison.Ordinal),
        "loss" => string.Equals(match.Result, "失败", StringComparison.Ordinal),
        "remake" => string.Equals(match.Result, "重开", StringComparison.Ordinal) ||
                    (match.OutcomeLabel?.Contains("重开", StringComparison.Ordinal) ?? false),
        _ => true
    };

    private static bool MatchesTeammate(MatchSummary match, string needle)
    {
        MatchParticipant? self = match.Participants.FirstOrDefault(p =>
            string.Equals(p.Side, "ally", StringComparison.OrdinalIgnoreCase) &&
            p.ChampionId == match.ChampionId &&
            p.Kills == match.Kills &&
            p.Deaths == match.Deaths);

        foreach (MatchParticipant p in match.Participants)
        {
            if (self is not null && ReferenceEquals(p, self)) continue;

            bool sameTeam = self is not null
                ? (self.Team is > 0 && p.Team is > 0
                    ? p.Team.Value == self.Team.Value
                    : string.Equals(p.Side, self.Side, StringComparison.OrdinalIgnoreCase))
                : string.Equals(p.Side, "ally", StringComparison.OrdinalIgnoreCase);

            if (!sameTeam) continue;

            if (p.DisplayRiotId.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                p.GameName.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(p.TagLine) && p.TagLine.Contains(needle, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasMultiKill(MatchSummary match, IReadOnlyDictionary<long, MatchTimeline>? timelines)
    {
        if (timelines is not null && timelines.TryGetValue(match.GameId, out MatchTimeline? tl))
        {
            Dictionary<int, MatchParticipant> paired = LineupPairing.PairSeatsWithPlayers(tl.Participants, match.Participants);
            int subjectPid = 0;
            foreach (var (pid, p) in paired)
            {
                if (string.Equals(p.Side, "ally", StringComparison.OrdinalIgnoreCase) && p.ChampionId == match.ChampionId)
                {
                    subjectPid = pid;
                    break;
                }
            }

            var kills = tl.Events.Where(e => e.Type == "CHAMPION_KILL").ToList();
            IReadOnlyList<MultiKillInfo> multiKills = TeamfightAnalyzer.DetectMultiKills(kills);
            if (subjectPid > 0)
                return multiKills.Any(mk => mk.KillerId == subjectPid && mk.Count >= 2);
            return multiKills.Any(mk => mk.Count >= 2);
        }

        string label = match.OutcomeLabel ?? "";
        return label.Contains("双杀", StringComparison.Ordinal) ||
               label.Contains("三杀", StringComparison.Ordinal) ||
               label.Contains("四杀", StringComparison.Ordinal) ||
               label.Contains("五杀", StringComparison.Ordinal);
    }
}
