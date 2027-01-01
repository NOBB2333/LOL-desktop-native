using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Live;

/// <summary>
/// Authoritative room roster &amp; live lobby merge invariants.
/// Prevents stale 10-player matches from leaking into a new Lobby/Matchmaking room!
/// </summary>
public static class RosterMerge
{
    public const int SinglePlayerRosterThreshold = 1;

    public static bool IsRoomPhase(string? phase) =>
        string.Equals(phase, "Lobby", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(phase, "Matchmaking", StringComparison.OrdinalIgnoreCase);

    public static bool IsChampSelectPhase(string? phase) =>
        string.Equals(phase, "ChampSelect", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(phase, "ReadyCheck", StringComparison.OrdinalIgnoreCase);

    public static bool IsActiveLivePhase(string? phase) => (phase ?? "").ToLowerInvariant() is
        "inprogress" or "gamestart" or "reconnect" or "endofgame" or "preendofgame" or
        "waitingforstats" or "watchinprogress" or "spectating" or "watching";

    public static bool IsSettledPhase(string? phase) => (phase ?? "").ToLowerInvariant() is
        "endofgame" or "preendofgame";

    public static int IdentityQuality(string? puuid)
    {
        if (string.IsNullOrWhiteSpace(puuid)) return 0;
        string p = puuid.Trim();
        if (p == "0" || p.Contains("-slot-", StringComparison.OrdinalIgnoreCase) ||
            p == "00000000-0000-0000-0000-000000000000")
            return 0;
        return p.All(char.IsAsciiDigit) ? 1 : 2;
    }

    public static bool IsRoomSnapshot(LiveLobby lobby) => IsRoomPhase(lobby.Phase);

    public static bool IdentitiesCompatible(LiveLobby left, LiveLobby right)
    {
        if (left.GameId > 0 && right.GameId > 0)
            return left.GameId == right.GameId;

        int leftCount = left.Ally.Count + left.Enemy.Count;
        int rightCount = right.Ally.Count + right.Enemy.Count;
        if (leftCount == 0 || rightCount == 0) return true;

        var leftKeys = AllKeys(left);
        var rightKeys = AllKeys(right);
        if (leftKeys.Count == rightKeys.Count && leftKeys.SetEquals(rightKeys))
            return true;

        // INVARIANT: if EITHER snapshot is a room (Lobby/Matchmaking), NEVER allow <=1-player wildcard merge.
        if (IsRoomSnapshot(left) || IsRoomSnapshot(right))
            return false;

        // In-game transitional allowance only
        return leftCount <= SinglePlayerRosterThreshold || rightCount <= SinglePlayerRosterThreshold;
    }

    public static LiveLobby CreateEmptyRoomSnapshot(string phase, bool isFixture = false) => new(
        null,
        "lcu-session-empty-room",
        0,
        "房间",
        phase,
        [],
        [],
        new TeamSummary("ally", 0, "暂无队伍数据", null, ["等待队友加入"], [], null),
        new TeamSummary("enemy", 0, "暂无队伍数据", null, [], [], null),
        "classic",
        null,
        null,
        DateTimeOffset.UtcNow.ToString("O"),
        isFixture,
        0);

    public static IReadOnlyList<PlayerProfile> MergeTeam(
        IReadOnlyList<PlayerProfile> baseTeam,
        IReadOnlyList<PlayerProfile> dynamicTeam)
    {
        if (baseTeam.Count == 0) return dynamicTeam;
        if (dynamicTeam.Count == 0) return baseTeam;

        bool baseIsPrimary = baseTeam.Count >= dynamicTeam.Count;
        var primary = baseIsPrimary ? baseTeam : dynamicTeam;
        var secondary = baseIsPrimary ? dynamicTeam : baseTeam;
        bool sameShape = baseTeam.Count == dynamicTeam.Count;
        var used = new bool[secondary.Count];

        var merged = new List<PlayerProfile>(primary.Count);
        for (int i = 0; i < primary.Count; i++)
        {
            PlayerProfile p = primary[i];
            int matchIdx = FindMatchingSeat(p, secondary, used, sameShape ? i : -1);
            if (matchIdx < 0)
            {
                merged.Add(p);
                continue;
            }
            used[matchIdx] = true;
            PlayerProfile q = secondary[matchIdx];
            merged.Add(baseIsPrimary ? MergeProfile(p, q) : MergeProfile(q, p));
        }
        return merged;
    }

    public static PlayerProfile MergeProfile(PlayerProfile baseP, PlayerProfile dynP)
    {
        bool dynHasRealData = dynP.DataComplete || dynP.RecentMatches.Count > 0 || dynP.SoloRank is not null;
        PlayerProfile src = dynHasRealData ? dynP : baseP;
        PlayerProfile other = dynHasRealData ? baseP : dynP;

        string bestPuuid = IdentityQuality(dynP.Puuid) >= IdentityQuality(baseP.Puuid) ? dynP.Puuid : baseP.Puuid;
        string bestName = !string.IsNullOrWhiteSpace(dynP.GameName) && dynP.GameName != "未知玩家" ? dynP.GameName : baseP.GameName;
        string bestTag = !string.IsNullOrWhiteSpace(dynP.TagLine) ? dynP.TagLine : baseP.TagLine;
        int? bestLevel = dynP.SummonerLevel ?? baseP.SummonerLevel;
        int bestChampId = dynP.ChampionId > 0 ? dynP.ChampionId : baseP.ChampionId;
        string bestChampName = !string.IsNullOrWhiteSpace(dynP.ChampionName) ? dynP.ChampionName : baseP.ChampionName;
        string bestPos = !string.IsNullOrWhiteSpace(dynP.AssignedPosition) && dynP.AssignedPosition != "UNKNOWN"
            ? dynP.AssignedPosition : baseP.AssignedPosition;
        var bestSpells = dynP.SummonerSpells.Count > 0 ? dynP.SummonerSpells : baseP.SummonerSpells;

        return src with
        {
            RosterKey = !string.IsNullOrWhiteSpace(dynP.RosterKey) ? dynP.RosterKey : baseP.RosterKey,
            Puuid = bestPuuid,
            GameName = bestName,
            TagLine = bestTag,
            SummonerLevel = bestLevel,
            ChampionId = bestChampId,
            ChampionName = bestChampName,
            AssignedPosition = bestPos,
            SummonerSpells = bestSpells,
            RecentMatches = src.RecentMatches.Count > 0 ? src.RecentMatches : other.RecentMatches,
            SoloRank = src.SoloRank ?? other.SoloRank,
            FlexRank = src.FlexRank ?? other.FlexRank,
            IsPremade = dynP.IsPremade ?? baseP.IsPremade,
            PremadeGroup = !string.IsNullOrWhiteSpace(dynP.PremadeGroup) ? dynP.PremadeGroup : baseP.PremadeGroup,
            PremadeWith = dynP.PremadeWith.Count > 0 ? dynP.PremadeWith : baseP.PremadeWith
        };
    }

    private static int FindMatchingSeat(PlayerProfile target, IReadOnlyList<PlayerProfile> candidates, bool[] used, int indexFallback)
    {
        int tq = IdentityQuality(target.Puuid);
        // 1. Quality-2 PUUID exact match
        if (tq == 2)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                if (used[i]) continue;
                if (string.Equals(candidates[i].Puuid, target.Puuid, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }
        // 2. ChampionId match (avoiding conflicting quality-2 PUUIDs or conflicting names)
        if (target.ChampionId > 0)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                if (used[i]) continue;
                PlayerProfile c = candidates[i];
                if (c.ChampionId != target.ChampionId) continue;
                if (tq == 2 && IdentityQuality(c.Puuid) == 2 && !string.Equals(c.Puuid, target.Puuid, StringComparison.OrdinalIgnoreCase))
                    continue;
                return i;
            }
        }
        // 3. Index fallback ONLY when both teams have identical shape (same length) and no name conflict
        if (indexFallback >= 0 && indexFallback < candidates.Count && !used[indexFallback])
        {
            PlayerProfile c = candidates[indexFallback];
            bool nameConflict = !string.IsNullOrWhiteSpace(target.GameName) && !string.IsNullOrWhiteSpace(c.GameName)
                && target.GameName != "未知玩家" && c.GameName != "未知玩家"
                && !string.Equals(target.GameName, c.GameName, StringComparison.OrdinalIgnoreCase);
            bool puuidConflict = tq == 2 && IdentityQuality(c.Puuid) == 2
                && !string.Equals(target.Puuid, c.Puuid, StringComparison.OrdinalIgnoreCase);
            if (!nameConflict && !puuidConflict)
                return indexFallback;
        }
        return -1;
    }

    private static HashSet<string> AllKeys(LiveLobby lobby)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (PlayerProfile p in lobby.Ally) set.Add(KeyOf(p));
        foreach (PlayerProfile p in lobby.Enemy) set.Add(KeyOf(p));
        return set;
    }

    private static string KeyOf(PlayerProfile p) =>
        IdentityQuality(p.Puuid) >= 1 ? p.Puuid : p.RiotId;
}
