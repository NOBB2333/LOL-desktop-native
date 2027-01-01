using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Matches;

/// <summary>Zero-network local archive search merging historical encounters and friends by puuid.</summary>
public static class LocalPlayerSearch
{
    public static int? ScorePlayerName(string needle, string gameName, string? tagLine)
    {
        string n = (needle ?? "").Trim().ToLowerInvariant();
        if (n.Length == 0) return null;
        string hay = string.IsNullOrWhiteSpace(tagLine)
            ? (gameName ?? "").Trim().ToLowerInvariant()
            : $"{gameName.Trim()}#{tagLine.Trim()}".ToLowerInvariant();
        int slack = Math.Min(120, Math.Max(0, hay.Length - n.Length));

        int direct = hay.IndexOf(n, StringComparison.Ordinal);
        if (direct >= 0) return 1000 - direct * 4 - slack;

        // Subsequence match
        int pos = 0;
        int gaps = 0;
        int prev = -1;
        foreach (char c in n)
        {
            int found = hay.IndexOf(c, pos);
            if (found < 0) return null;
            if (prev >= 0) gaps += found - prev - 1;
            prev = found;
            pos = found + 1;
        }
        return 500 - gaps * 3 - slack;
    }

    public static IReadOnlyList<LocalPlayerHit> Search(
        string query,
        IReadOnlyList<EncounterRecord> encounters,
        IReadOnlyList<FriendRecord> friends,
        int limit = 8)
    {
        string trimmed = (query ?? "").Trim();
        if (trimmed.Length == 0) return [];

        var byPuuid = new Dictionary<string, (string Name, string Tag, HashSet<long> Games, bool IsFriend, string? LastSeen, string LastChamp)>(
            StringComparer.OrdinalIgnoreCase);

        foreach (EncounterRecord enc in encounters)
        {
            if (string.IsNullOrWhiteSpace(enc.Puuid) || enc.LiveSnapshot) continue;
            if (!byPuuid.TryGetValue(enc.Puuid, out var cur))
                cur = (enc.GameName, enc.TagLine ?? "", new HashSet<long>(), false, enc.EncounteredAt, enc.ChampionName);

            if (enc.GameId > 0) cur.Games.Add(enc.GameId);
            if (string.CompareOrdinal(enc.EncounteredAt, cur.LastSeen ?? "") > 0)
            {
                cur.LastSeen = enc.EncounteredAt;
                if (!string.IsNullOrWhiteSpace(enc.ChampionName)) cur.LastChamp = enc.ChampionName;
                if (!string.IsNullOrWhiteSpace(enc.GameName)) cur.Name = enc.GameName;
                if (!string.IsNullOrWhiteSpace(enc.TagLine)) cur.Tag = enc.TagLine;
            }
            byPuuid[enc.Puuid] = cur;
        }

        foreach (FriendRecord f in friends)
        {
            if (string.IsNullOrWhiteSpace(f.Puuid)) continue;
            if (!byPuuid.TryGetValue(f.Puuid, out var cur))
                cur = (f.GameName, f.GameTag, new HashSet<long>(), true, f.LastGameAt, "");
            else
                cur.IsFriend = true;
            if (string.IsNullOrWhiteSpace(cur.Name)) cur.Name = f.GameName;
            if (string.IsNullOrWhiteSpace(cur.Tag)) cur.Tag = f.GameTag;
            byPuuid[f.Puuid] = cur;
        }

        var scored = new List<(int Score, LocalPlayerHit Hit)>();
        foreach (var (puuid, data) in byPuuid)
        {
            int? score = ScorePlayerName(trimmed, data.Name, data.Tag);
            if (score is null) continue;
            scored.Add((score.Value, new LocalPlayerHit(puuid, data.Name, data.Tag, data.Games.Count, data.IsFriend, data.LastSeen, data.LastChamp)));
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Hit.EncounterGames)
            .ThenByDescending(x => x.Hit.LastSeenAt ?? "")
            .ThenBy(x => x.Hit.GameName, StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("zh-CN"), false))
            .Take(Math.Max(1, limit))
            .Select(x => x.Hit)
            .ToList();
    }
}
