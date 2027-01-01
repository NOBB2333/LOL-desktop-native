using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Matches;

/// <summary>
/// Matches Live Client Data recording players against timeline seats.
/// INVARIANT: NEVER match by puuid (it is empty on every real allPlayers frame)!
/// 3-tier fallback with claimed set: full rid -> name-only -> team + championId (or unclaimed teammate).
/// </summary>
public static class RecordingLineup
{
    public static int FrameTeamCode(string? team) => (team ?? "").Trim().ToUpperInvariant() switch
    {
        "ORDER" => DomainConstants.TeamBlue,
        "CHAOS" => DomainConstants.TeamRed,
        _ => 0
    };

    public static GameRecordingFrame? RecordedFrameAt(IReadOnlyList<GameRecordingFrame> frames, double seconds)
    {
        if (frames.Count == 0) return null;
        GameRecordingFrame? best = null;
        foreach (GameRecordingFrame frame in frames)
        {
            if (frame.T <= seconds) best = frame;
            else break;
        }
        return best ?? frames[0];
    }

    public static string NamePartOf(string? riotIdOrName)
    {
        if (string.IsNullOrWhiteSpace(riotIdOrName)) return "";
        string trimmed = riotIdOrName.Trim();
        int hash = trimmed.IndexOf('#');
        return (hash >= 0 ? trimmed[..hash] : trimmed).Trim();
    }

    private static string Normalize(string? value) => (value ?? "").Trim().ToLowerInvariant();

    public static Dictionary<int, GameRecordingPlayer> MatchFrameToSeats(
        GameRecordingFrame? frame,
        IReadOnlyList<MatchTimelineParticipant> seats,
        IReadOnlyDictionary<int, MatchParticipant> pairedPlayers)
    {
        var result = new Dictionary<int, GameRecordingPlayer>();
        if (frame is null || frame.Players.Count == 0) return result;
        var claimed = new HashSet<int>();

        foreach (MatchTimelineParticipant seat in LineupPairing.RealSeats(seats))
        {
            pairedPlayers.TryGetValue(seat.ParticipantId, out MatchParticipant? player);
            GameRecordingPlayer? matched = RecordedPlayerForSeat(frame.Players, seat, player, claimed);
            if (matched is not null)
                result[seat.ParticipantId] = matched;
        }
        return result;
    }

    public static GameRecordingPlayer? RecordedPlayerForSeat(
        IReadOnlyList<GameRecordingPlayer> framePlayers,
        MatchTimelineParticipant seat,
        MatchParticipant? player,
        ISet<int> claimed)
    {
        bool InTeam(GameRecordingPlayer fp) =>
            seat.Team <= 0 || FrameTeamCode(fp.Team) is 0 || FrameTeamCode(fp.Team) == seat.Team;

        bool ChampionAgrees(GameRecordingPlayer fp) =>
            fp.Cid <= 0 || seat.ChampionId <= 0 || fp.Cid == seat.ChampionId;

        string targetFullRid = player is not null && !string.IsNullOrWhiteSpace(player.TagLine)
            ? Normalize($"{player.GameName}#{player.TagLine}")
            : Normalize(player?.GameName);
        string targetNameOnly = Normalize(NamePartOf(player?.GameName));

        // Tier 1: Exact normalized full rid (name#tag)
        if (!string.IsNullOrEmpty(targetFullRid))
        {
            for (int i = 0; i < framePlayers.Count; i++)
            {
                if (claimed.Contains(i)) continue;
                GameRecordingPlayer fp = framePlayers[i];
                if (!InTeam(fp) || !ChampionAgrees(fp)) continue;
                if (Normalize(fp.Rid) == targetFullRid)
                {
                    claimed.Add(i);
                    return fp;
                }
            }
        }

        // Tier 2: Name-only match (handles LCU missing tagLine)
        if (!string.IsNullOrEmpty(targetNameOnly))
        {
            for (int i = 0; i < framePlayers.Count; i++)
            {
                if (claimed.Contains(i)) continue;
                GameRecordingPlayer fp = framePlayers[i];
                if (!InTeam(fp) || !ChampionAgrees(fp)) continue;
                if (Normalize(NamePartOf(fp.Rid)) == targetNameOnly)
                {
                    claimed.Add(i);
                    return fp;
                }
            }
        }

        // Tier 3a: Same team + exact championId
        if (seat.ChampionId > 0)
        {
            for (int i = 0; i < framePlayers.Count; i++)
            {
                if (claimed.Contains(i)) continue;
                GameRecordingPlayer fp = framePlayers[i];
                if (!InTeam(fp)) continue;
                if (fp.Cid == seat.ChampionId)
                {
                    claimed.Add(i);
                    return fp;
                }
            }
        }

        return null;
    }
}
