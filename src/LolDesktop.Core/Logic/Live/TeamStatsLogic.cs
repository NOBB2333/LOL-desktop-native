using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Tags;

namespace LolDesktop.Core.Logic.Live;

public sealed record TeamAggregateTag(string Kind, string Label, string Detail, string Side);

public static class TeamStatsLogic
{
    public const int WinRateTeamMinMatches = 13;
    public const int WinRateTeamOtherMemberWinStreak = 4;
    public const int WinRateTeamMinSize = 3;
    public const int LossRateTeamMinSize = 2;
    public const double WinRateTeamMinWinRate = 0.9;
    public const double LossRateTeamMaxWinRate = 0.25;

    public static IReadOnlyList<TeamAggregateTag> EvaluateTeam(IReadOnlyList<PlayerProfile> players, string side)
    {
        if (players.Count == 0) return [];
        var tones = PremadeGroups.AssignPremadeTones(players);
        var byGroup = players
            .Where(p => tones.ContainsKey(p.EffectiveRosterKey))
            .GroupBy(p => tones[p.EffectiveRosterKey]);

        var tags = new List<TeamAggregateTag>();
        foreach (var grp in byGroup)
        {
            var members = grp.ToList();
            int games = 0, wins = 0;
            bool hasHighStreak = false;
            foreach (PlayerProfile p in members)
            {
                var f = PlayerTagEngine.ComputeFacts(p);
                games += f.FinishedCount;
                wins += f.Wins;
                if (f.WinningStreak >= WinRateTeamOtherMemberWinStreak) hasHighStreak = true;
            }
            double avgWr = games > 0 ? wins / (double)games : 0;
            string letter = PremadeGroups.LetterForIndex(grp.Key);

            // Parity with AK: loss-rate-team overwrites win-rate-team if both match
            if (members.Count >= LossRateTeamMinSize && games >= 6 && avgWr <= LossRateTeamMaxWinRate)
                tags.Add(new("loss-rate-team", $"低胜率车队 {letter}", $"{members.Count}人 · 均胜率 {avgWr * 100:0}%", side));
            else if (members.Count >= WinRateTeamMinSize && games >= WinRateTeamMinMatches && avgWr >= WinRateTeamMinWinRate && hasHighStreak)
                tags.Add(new("win-rate-team", $"胜率车队 {letter}", $"{members.Count}人 · 均胜率 {avgWr * 100:0}%", side));
        }
        return tags;
    }

    public static double TeamKda(IReadOnlyList<PlayerProfile> players)
    {
        int k = 0, d = 0, a = 0;
        foreach (PlayerProfile p in players)
        {
            foreach (RecentMatch m in p.RecentMatches.Where(x => x.DurationMinutes > 0))
            {
                k += m.Kills; d += m.Deaths; a += m.Assists;
            }
        }
        return (k + a) / (double)Math.Max(1, d);
    }

    public static double TeamWinRate(IReadOnlyList<PlayerProfile> players)
    {
        int games = 0, wins = 0;
        foreach (PlayerProfile p in players)
        {
            foreach (RecentMatch m in p.RecentMatches.Where(x => x.DurationMinutes > 0))
            {
                games++;
                if (m.Win) wins++;
            }
        }
        return games > 0 ? wins / (double)games : 0;
    }

    /// <summary>
    /// Balanced Score Index (BSI): <c>avg / (1 + cv)</c> where <c>cv = stddev / avg</c>.
    /// Rewards high average performance with low variance across teammates.
    /// </summary>
    public static double? ComputeBsi(IReadOnlyList<double> scores)
    {
        if (scores.Count == 0) return null;
        double sum = 0;
        int valid = 0;
        foreach (double s in scores)
        {
            if (!double.IsFinite(s)) continue;
            sum += s;
            valid++;
        }
        if (valid == 0) return null;

        double avg = sum / valid;
        if (avg <= 0) return 0;

        double variance = 0;
        foreach (double s in scores)
        {
            if (!double.IsFinite(s)) continue;
            double diff = s - avg;
            variance += diff * diff;
        }
        double stddev = Math.Sqrt(variance / valid);
        double cv = stddev / avg;
        return avg / (1.0 + cv);
    }

    public static double TeamAverageScore(IReadOnlyList<PlayerProfile> players)
    {
        if (players.Count == 0) return 0;
        double sum = 0;
        int count = 0;
        foreach (PlayerProfile p in players)
        {
            double s = p.Score.Total;
            if (!double.IsFinite(s)) continue;
            sum += s;
            count++;
        }
        return count > 0 ? sum / count : 0;
    }

    public static double TeamScoreSpread(IReadOnlyList<PlayerProfile> players)
    {
        if (players.Count < 2) return 0;
        double avg = TeamAverageScore(players);
        double variance = 0;
        int count = 0;
        foreach (PlayerProfile p in players)
        {
            double s = p.Score.Total;
            if (!double.IsFinite(s)) continue;
            double diff = s - avg;
            variance += diff * diff;
            count++;
        }
        return count >= 2 ? Math.Sqrt(variance / count) : 0;
    }

    public static double? TeamBsi(IReadOnlyList<PlayerProfile> players)
    {
        if (players.Count == 0) return null;
        var scores = new List<double>(players.Count);
        foreach (PlayerProfile p in players)
        {
            if (p.Score.Confidence > 0 || p.RecentMatches.Count > 0 || p.Score.Total > 0)
                scores.Add(p.Score.Total);
        }
        return ComputeBsi(scores);
    }

    public static string TeamBalanceLabel(double? bsi, IReadOnlyList<PlayerProfile> players)
    {
        if (bsi is null || players.Count < 2) return "—";
        double avg = TeamAverageScore(players);
        if (avg <= 0) return "—";
        double cv = TeamScoreSpread(players) / avg;
        if (cv <= 0.12) return "均衡";
        if (cv <= 0.25) return "偏核";
        return "失衡";
    }
}
