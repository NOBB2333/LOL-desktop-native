using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Matches;

/// <summary>
/// Single source of truth for pairing timeline seats (absolute team 100/200) with
/// MatchParticipant entries (relative side ally/enemy + optional absolute team).
/// Prevents the classic red-side bug where every player pairs to null!
/// </summary>
public static class LineupPairing
{
    public static bool SameTeamAsSeat(MatchParticipant player, int seatTeam)
    {
        if (player.Team is { } absTeam && absTeam > 0)
            return absTeam == seatTeam;

        // Legacy cache fallback lacking absolute team field
        bool seatIsBlue = seatTeam == DomainConstants.TeamBlue;
        bool playerIsAlly = !string.Equals(player.Side, "enemy", StringComparison.OrdinalIgnoreCase);
        return seatIsBlue == playerIsAlly;
    }

    public static IReadOnlyList<MatchTimelineParticipant> RealSeats(IReadOnlyList<MatchTimelineParticipant> seats)
        => seats.Where(s => s.ParticipantId > 0 && s.ChampionId > 0).ToList();

    public static Dictionary<int, MatchParticipant> PairSeatsWithPlayers(
        IReadOnlyList<MatchTimelineParticipant> seats,
        IReadOnlyList<MatchParticipant> participants)
    {
        List<MatchParticipant> pool = [with(participants.Count), ..participants];
        var result = new Dictionary<int, MatchParticipant>(seats.Count);

        foreach (MatchTimelineParticipant seat in RealSeats(seats))
        {
            int idx = pool.FindIndex(p => p.ChampionId == seat.ChampionId && SameTeamAsSeat(p, seat.Team));
            if (idx < 0) continue;
            result[seat.ParticipantId] = pool[idx];
            pool.RemoveAt(idx);
        }
        return result;
    }

    public static IReadOnlyList<ItemSummary?> ItemsWithSlots(IReadOnlyList<ItemSummary>? items, int slotCount = 7)
    {
        var slots = new ItemSummary?[slotCount];
        if (items is null || items.Count == 0) return slots;

        bool hasExplicitSlots = items.Any(i => i.Slot is not null);
        if (hasExplicitSlots)
        {
            foreach (ItemSummary item in items)
            {
                if (item.Id <= 0 || item.Slot is not { } s || s < 0 || s >= slotCount) continue;
                slots[s] = item;
            }
        }
        else
        {
            for (int i = 0; i < Math.Min(items.Count, slotCount); i++)
            {
                if (items[i].Id > 0) slots[i] = items[i];
            }
        }
        return slots;
    }
}
