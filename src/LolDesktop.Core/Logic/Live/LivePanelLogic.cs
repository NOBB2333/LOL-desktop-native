using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Live;

public static class LivePanelLogic
{
    public static readonly HashSet<string> VisibleGamePhases = new(StringComparer.OrdinalIgnoreCase)
    {
        "ChampSelect", "GameStart", "InProgress", "Reconnect",
        "WatchInProgress", "Spectating", "Watching",
        "PreEndOfGame", "WaitingForStats", "EndOfGame"
    };

    public static readonly HashSet<string> ActiveGamePhases = new(StringComparer.OrdinalIgnoreCase)
    {
        "ChampSelect", "GameStart", "InProgress", "Reconnect",
        "WatchInProgress", "Spectating", "Watching"
    };

    public static readonly HashSet<string> RoomGamePhases = new(StringComparer.OrdinalIgnoreCase)
    {
        "Lobby", "Matchmaking"
    };

    public static bool IsVisiblePhase(string? phase, bool showRoomRoster)
    {
        if (string.IsNullOrWhiteSpace(phase)) return false;
        if (VisibleGamePhases.Contains(phase)) return true;
        return showRoomRoster && RoomGamePhases.Contains(phase);
    }

    /// <summary>
    /// Sorts players in <c>TOP → JUNGLE → MIDDLE → BOTTOM → UTILITY</c> order (with Smite spell fallback)
    /// outside <c>ChampSelect</c>/<c>ReadyCheck</c> when at least two roles are known.
    /// </summary>
    public static IReadOnlyList<PlayerProfile> SortByRoleOrder(IReadOnlyList<PlayerProfile> players, string? phase)
    {
        if (players.Count < 2 || RosterMerge.IsChampSelectPhase(phase))
            return players;

        var keyed = new (PlayerProfile Player, int Rank, int Index)[players.Count];
        int knownRoles = 0;

        for (int i = 0; i < players.Count; i++)
        {
            PlayerProfile p = players[i];
            int rank = RoleRank(p);
            if (rank < 5) knownRoles++;
            keyed[i] = (p, rank, i);
        }

        if (knownRoles < 2) return players;

        Array.Sort(keyed, static (a, b) =>
        {
            int cmp = a.Rank.CompareTo(b.Rank);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });

        var sorted = new PlayerProfile[players.Count];
        for (int i = 0; i < keyed.Length; i++)
            sorted[i] = keyed[i].Player;
        return sorted;
    }

    private static int RoleRank(PlayerProfile player)
    {
        string norm = FormatUtils.NormalizePosition(player.AssignedPosition);
        int rank = norm switch
        {
            "TOP" => 0,
            "JUNGLE" => 1,
            "MIDDLE" => 2,
            "BOTTOM" => 3,
            "UTILITY" => 4,
            _ => 5
        };
        if (rank == 5 && JungleCampCatalog.HasSmite(player.SummonerSpells))
            return 1;
        return rank;
    }
}
