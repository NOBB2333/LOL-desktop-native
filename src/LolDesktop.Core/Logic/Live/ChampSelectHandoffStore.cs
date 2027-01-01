using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Live;

/// <summary>
/// Thread-safe bounded ring cache (max 8 entries, 20-min TTL) that bridges ChampSelect metadata
/// (assigned lane, summoner spells, official teamParticipantId) into subsequent InGame GSM snapshots.
/// </summary>
public sealed class ChampSelectHandoffStore
{
    public const int MaxEntries = 8;
    public static readonly TimeSpan EntryTtl = TimeSpan.FromMinutes(20);

    private readonly Lock _gate = new();
    private readonly List<Entry> _entries = new(MaxEntries);

    private readonly record struct Entry(long GameId, DateTimeOffset CapturedAt, ChampSelectHandoffSnapshot Snapshot);

    public int Count
    {
        get
        {
            lock (_gate)
            {
                PruneExpiredLocked(DateTimeOffset.UtcNow);
                return _entries.Count;
            }
        }
    }

    public void Capture(ChampSelectHandoffSnapshot snapshot, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.GameId <= 0) return;

        DateTimeOffset clock = now ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            PruneExpiredLocked(clock);
            int existing = _entries.FindIndex(e => e.GameId == snapshot.GameId);
            if (existing >= 0)
                _entries.RemoveAt(existing);

            _entries.Add(new Entry(snapshot.GameId, clock, snapshot));
            while (_entries.Count > MaxEntries)
                _entries.RemoveAt(0);
        }
    }

    public ChampSelectHandoffSnapshot? TryGet(long gameId, DateTimeOffset? now = null)
    {
        if (gameId <= 0) return null;
        DateTimeOffset clock = now ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            PruneExpiredLocked(clock);
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (_entries[i].GameId == gameId)
                    return _entries[i].Snapshot;
            }
            return null;
        }
    }

    /// <summary>
    /// Merges missing lane/spell/teamParticipantId fields from a saved ChampSelect snapshot
    /// into <paramref name="snapshot"/> without overwriting valid existing values.
    /// </summary>
    public GsmMatchSnapshot MergeInto(GsmMatchSnapshot snapshot, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ChampSelectHandoffSnapshot? handoff = TryGet(snapshot.GameId, now);
        if (handoff is null || handoff.Slots.Count == 0)
            return snapshot;

        var merged = new List<GsmParticipantInfo>(snapshot.Participants.Count);
        bool changed = false;

        foreach (GsmParticipantInfo p in snapshot.Participants)
        {
            ChampSelectHandoffSlot? match = FindSlot(handoff.Slots, p);
            if (match is null)
            {
                merged.Add(p);
                continue;
            }

            string pos = string.IsNullOrWhiteSpace(p.AssignedPosition) ? match.AssignedPosition : p.AssignedPosition;
            int s1 = p.Spell1Id > 0 ? p.Spell1Id : match.Spell1Id;
            int s2 = p.Spell2Id > 0 ? p.Spell2Id : match.Spell2Id;
            int? tpid = p.TeamParticipantId ?? match.TeamParticipantId;

            if (pos != p.AssignedPosition || s1 != p.Spell1Id || s2 != p.Spell2Id || tpid != p.TeamParticipantId)
            {
                changed = true;
                merged.Add(p with
                {
                    AssignedPosition = pos,
                    Spell1Id = s1,
                    Spell2Id = s2,
                    TeamParticipantId = tpid
                });
            }
            else
            {
                merged.Add(p);
            }
        }

        return changed ? snapshot with { Participants = merged } : snapshot;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    private void PruneExpiredLocked(DateTimeOffset clock)
    {
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            if (clock - _entries[i].CapturedAt > EntryTtl)
                _entries.RemoveAt(i);
        }
    }

    private static ChampSelectHandoffSlot? FindSlot(IReadOnlyList<ChampSelectHandoffSlot> slots, GsmParticipantInfo p)
    {
        if (!string.IsNullOrWhiteSpace(p.Puuid))
        {
            foreach (ChampSelectHandoffSlot s in slots)
            {
                if (string.Equals(s.Puuid, p.Puuid, StringComparison.OrdinalIgnoreCase))
                    return s;
            }
        }

        if (p.ChampionId > 0)
        {
            foreach (ChampSelectHandoffSlot s in slots)
            {
                if (s.ChampionId == p.ChampionId && s.TeamId == p.TeamId)
                    return s;
            }
        }

        return null;
    }
}
