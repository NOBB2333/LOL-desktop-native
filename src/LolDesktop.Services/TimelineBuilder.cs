using System.Text.Json;
using LolDesktop.Core.Domain;

namespace LolDesktop.Services;

/// <summary>
/// Parses and merges LCU timeline, LCU game details, and optional Tencent SGP DETAILS payloads.
/// Enforces timestamp alignment (never index-based), positive-local preference, max 90 minutes,
/// and absolute team resolution (participants -> killerTeamId -> inverted building teamId).
/// </summary>
public static class TimelineBuilder
{
    public const int MaxMinutes = 90;

    private static readonly HashSet<string> WatchedEvents = new(StringComparer.Ordinal)
    {
        "CHAMPION_KILL",
        "ELITE_MONSTER_KILL",
        "BUILDING_KILL",
        "TURRET_PLATE_DESTROYED",
        "ITEM_PURCHASED",
        "ITEM_SOLD",
        "ITEM_UNDO",
        "ITEM_DESTROYED",
        "SKILL_LEVEL_UP",
        "WARD_PLACED",
        "WARD_KILL"
    };

    public static MatchTimeline ParseAndMerge(
        long gameId,
        string lcuTimelineJson,
        string lcuGameJson,
        string? sgpDetailsJson = null)
    {
        var participants = ParseParticipants(lcuGameJson, out int gameDurationSeconds);
        var teamByPid = new Dictionary<int, int>(participants.Count);
        var champByPid = new Dictionary<int, int>(participants.Count);
        foreach (MatchTimelineParticipant p in participants)
        {
            teamByPid[p.ParticipantId] = p.Team;
            champByPid[p.ParticipantId] = p.ChampionId;
        }

        int ResolveTeam(int participantId)
        {
            if (participantId > 0 && teamByPid.TryGetValue(participantId, out int team) && IsValidTeam(team))
                return team;
            if (participantId >= 1 && participantId <= 10)
                return participantId <= 5 ? DomainConstants.TeamBlue : DomainConstants.TeamRed;
            return 0;
        }

        int ResolveChamp(int participantId) =>
            participantId > 0 && champByPid.TryGetValue(participantId, out int cid) ? cid : 0;

        Dictionary<long, JsonElement> sgpFramesByTimestamp = [];
        List<JsonDocument> ownedDocs = [];
        try
        {
            if (!string.IsNullOrWhiteSpace(sgpDetailsJson))
            {
                try
                {
                    var sgpDoc = JsonDocument.Parse(sgpDetailsJson);
                    ownedDocs.Add(sgpDoc);
                    sgpFramesByTimestamp = ExtractSgpTimelineFrames(sgpDoc.RootElement, ownedDocs);
                }
                catch (JsonException)
                {
                    sgpFramesByTimestamp = [];
                }
            }

            // SGP and LCU sample the same minute marks but their millisecond timestamps routinely differ
            // (e.g. 60012 vs 60022). Align by nearest minute (never by exact ms or array index).
            Dictionary<int, (long Timestamp, JsonElement Frame)> sgpFramesByMinute = IndexFramesByMinute(sgpFramesByTimestamp);
            var usedSgpMinutes = new HashSet<int>();

            var frameByMinute = new Dictionary<int, (MatchTimelineFrame Frame, long Quality)>();
            var events = new List<MatchTimelineEvent>();
            var eventKeyCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            int maxObservedSeconds = gameDurationSeconds;

            void AddEvents(JsonElement frameEl, bool fromSgp)
            {
                if (!TryGetArray(frameEl, "events", out JsonElement eventsEl)) return;
                foreach (JsonElement evEl in eventsEl.EnumerateArray())
                {
                    MatchTimelineEvent? ev = ParseEvent(evEl, ResolveTeam, ResolveChamp);
                    if (ev is null) continue;
                    string key = EventDedupeKey(ev);
                    if (fromSgp)
                    {
                        // Skip SGP copies of events LCU already delivered (multiset, so genuine
                        // same-second duplicates such as two potions are preserved).
                        if (eventKeyCounts.TryGetValue(key, out int seen) && seen > 0)
                        {
                            eventKeyCounts[key] = seen - 1;
                            continue;
                        }
                    }
                    else
                    {
                        eventKeyCounts[key] = eventKeyCounts.GetValueOrDefault(key) + 1;
                    }
                    events.Add(ev);
                    if (ev.Seconds > maxObservedSeconds)
                        maxObservedSeconds = ev.Seconds;
                }
            }

            if (!string.IsNullOrWhiteSpace(lcuTimelineJson))
            {
                try
                {
                    using var timelineDoc = JsonDocument.Parse(lcuTimelineJson);
                    JsonElement root = timelineDoc.RootElement;
                    if (TryGetFramesArray(root, out JsonElement framesEl))
                    {
                        foreach (JsonElement frameEl in framesEl.EnumerateArray())
                        {
                            if (frameEl.ValueKind != JsonValueKind.Object) continue;
                            long timestamp = GetInt64(frameEl, "timestamp");
                            int minute = (int)Math.Round(timestamp / 60000.0);
                            if (minute > 0 && minute <= MaxMinutes)
                            {
                                bool hasSgp = sgpFramesByMinute.TryGetValue(minute, out var sgpEntry);
                                if (hasSgp) usedSgpMinutes.Add(minute);
                                MatchTimelineFrame merged = BuildFrame(
                                    minute, timestamp, frameEl, hasSgp ? sgpEntry.Frame : (JsonElement?)null, ResolveTeam);
                                long quality = ComputeFrameQuality(merged);
                                if (!frameByMinute.TryGetValue(minute, out var existing) || quality >= existing.Quality)
                                    frameByMinute[minute] = (merged, quality);
                            }

                            AddEvents(frameEl, fromSgp: false);
                        }
                    }
                }
                catch (JsonException)
                {
                }
            }

            // Union SGP events with LCU events (deduplicated). Tencent LCU timelines only carry
            // CHAMPION_KILL / ELITE_MONSTER_KILL / BUILDING_KILL; item, skill, ward and plate events
            // only exist on SGP DETAILS, so they must never be dropped just because LCU had kills.
            foreach (long ts in sgpFramesByTimestamp.Keys.Order())
                AddEvents(sgpFramesByTimestamp[ts], fromSgp: true);

            // Minutes only present on SGP (or every minute when LCU had no frames) come from SGP alone.
            foreach ((int minute, (long timestamp, JsonElement sgpFrame)) in sgpFramesByMinute)
            {
                if (minute <= 0 || minute > MaxMinutes || usedSgpMinutes.Contains(minute) || frameByMinute.ContainsKey(minute))
                    continue;
                MatchTimelineFrame frame = BuildFrame(minute, timestamp, null, sgpFrame, ResolveTeam);
                frameByMinute[minute] = (frame, ComputeFrameQuality(frame));
            }

            var sortedFrames = frameByMinute.Values
                .Select(x => x.Frame)
                .OrderBy(f => f.Minute)
                .ToList();

            // Stable sort: same-second item events (purchase + consumed components, undo) keep Riot's order.
            events = events.OrderBy(e => e.Seconds).ToList();

            int duration = gameDurationSeconds > 0
                ? gameDurationSeconds
                : sortedFrames.Count > 0
                    ? Math.Max(maxObservedSeconds, sortedFrames[^1].Minute * 60)
                    : maxObservedSeconds;

            return new MatchTimeline(gameId, duration, participants, sortedFrames, events);
        }
        finally
        {
            foreach (JsonDocument doc in ownedDocs)
                doc.Dispose();
        }
    }

    /// <summary>
    /// Extracts SGP timeline frames indexed by exact millisecond timestamp.
    /// Supports both object/array form (real Tencent response) and escaped JSON string form under "json".
    /// </summary>
    public static Dictionary<long, JsonElement> ExtractSgpTimelineFrames(JsonElement root, List<JsonDocument> ownedDocs)
    {
        var map = new Dictionary<long, JsonElement>();
        JsonElement current = root;

        if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty("json", out JsonElement jsonProp))
        {
            if (jsonProp.ValueKind == JsonValueKind.String)
            {
                string? inner = jsonProp.GetString();
                if (!string.IsNullOrWhiteSpace(inner))
                {
                    try
                    {
                        var innerDoc = JsonDocument.Parse(inner);
                        ownedDocs.Add(innerDoc);
                        current = innerDoc.RootElement;
                    }
                    catch (JsonException)
                    {
                        return map;
                    }
                }
            }
            else if (jsonProp.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                current = jsonProp;
            }
        }

        if (!TryGetFramesArray(current, out JsonElement framesEl))
            return map;

        foreach (JsonElement frameEl in framesEl.EnumerateArray())
        {
            if (frameEl.ValueKind != JsonValueKind.Object) continue;
            if (!frameEl.TryGetProperty("timestamp", out JsonElement tsEl) || !TryReadInt64(tsEl, out long ts))
                continue;
            map[ts] = frameEl;
        }

        return map;
    }

    private static Dictionary<int, (long Timestamp, JsonElement Frame)> IndexFramesByMinute(Dictionary<long, JsonElement> framesByTimestamp)
    {
        var byMinute = new Dictionary<int, (long Timestamp, JsonElement Frame)>();
        foreach ((long ts, JsonElement frame) in framesByTimestamp)
        {
            int minute = (int)Math.Round(ts / 60000.0);
            // Keep the sample closest to the exact minute mark when two land on the same minute.
            if (!byMinute.TryGetValue(minute, out var existing) ||
                Math.Abs(ts - minute * 60000L) < Math.Abs(existing.Timestamp - minute * 60000L))
                byMinute[minute] = (ts, frame);
        }
        return byMinute;
    }

    private static string EventDedupeKey(MatchTimelineEvent ev) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{ev.Type}|{ev.Seconds}|{ev.KillerId}|{ev.VictimId}|{ev.ItemId}|{ev.SkillSlot}|{ev.BeforeItemId}|{ev.AfterItemId}|{ev.CreatorId}|{ev.MonsterType}|{ev.BuildingType}|{ev.LaneType}|{ev.TowerType}");

    private static bool TryGetFramesArray(JsonElement root, out JsonElement framesEl)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            framesEl = root;
            return true;
        }

        if (root.ValueKind == JsonValueKind.Object)
        {
            if (TryGetArray(root, "frames", out framesEl))
                return true;
            if (root.TryGetProperty("info", out JsonElement info) && info.ValueKind == JsonValueKind.Object &&
                TryGetArray(info, "frames", out framesEl))
                return true;
        }

        framesEl = default;
        return false;
    }

    private static List<MatchTimelineParticipant> ParseParticipants(string lcuGameJson, out int gameDurationSeconds)
    {
        gameDurationSeconds = 0;
        var result = new List<MatchTimelineParticipant>();
        if (string.IsNullOrWhiteSpace(lcuGameJson)) return result;

        try
        {
            using var doc = JsonDocument.Parse(lcuGameJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("info", out JsonElement info) &&
                info.ValueKind == JsonValueKind.Object)
            {
                root = info;
            }

            if (root.ValueKind != JsonValueKind.Object) return result;
            gameDurationSeconds = (int)Math.Max(0, GetInt64(root, "gameDuration"));

            if (TryGetArray(root, "participants", out JsonElement partsEl))
            {
                int idx = 0;
                foreach (JsonElement p in partsEl.EnumerateArray())
                {
                    idx++;
                    if (p.ValueKind != JsonValueKind.Object) continue;
                    int pid = (int)GetInt64(p, "participantId");
                    if (pid <= 0) pid = idx;
                    int team = (int)GetInt64(p, "teamId");
                    if (!IsValidTeam(team)) team = pid <= 5 ? DomainConstants.TeamBlue : DomainConstants.TeamRed;
                    int champId = (int)GetInt64(p, "championId");
                    result.Add(new MatchTimelineParticipant(pid, team, champId));
                }
            }
        }
        catch (JsonException)
        {
        }

        result.Sort((a, b) => a.ParticipantId.CompareTo(b.ParticipantId));
        return result;
    }

    private static MatchTimelineFrame BuildFrame(
        int minute,
        long timestampMs,
        JsonElement? localFrame,
        JsonElement? sgpFrame,
        Func<int, int> resolveTeam)
    {
        var gold = new int[10];
        var level = new int[10];
        var damage = new int[10];
        var taken = new int[10];
        var buildings = new int[10];
        var xpArr = new int[10];
        var csArr = new int[10];
        var positions = new MapPoint[10];

        int blueGold = 0, redGold = 0, blueCs = 0, redCs = 0, blueXp = 0, redXp = 0;
        bool anyBuildingDamage = false;

        for (int pid = 1; pid <= 10; pid++)
        {
            int idx = pid - 1;
            JsonElement? localPf = localFrame.HasValue ? FindParticipantFrame(localFrame.Value, pid) : null;
            JsonElement? sgpPf = sgpFrame.HasValue ? FindParticipantFrame(sgpFrame.Value, pid) : null;

            int g = PreferPositive(ReadGold(localPf), ReadGold(sgpPf));
            int lvl = Math.Max(1, PreferPositive(ReadLevel(localPf), ReadLevel(sgpPf)));
            int dmg = PreferPositive(ReadDamageToChampions(localPf), ReadDamageToChampions(sgpPf));
            int tkn = PreferPositive(ReadDamageTaken(localPf), ReadDamageTaken(sgpPf));
            int bld = PreferPositive(ReadDamageToBuildings(localPf), ReadDamageToBuildings(sgpPf));
            if (bld > 0) anyBuildingDamage = true;
            int cs = PreferPositive(ReadCs(localPf), ReadCs(sgpPf));
            int xp = PreferPositive(ReadXp(localPf), ReadXp(sgpPf));
            MapPoint pos = ReadPosition(localPf);
            if (!pos.IsKnown) pos = ReadPosition(sgpPf);

            gold[idx] = g;
            level[idx] = lvl;
            damage[idx] = dmg;
            taken[idx] = tkn;
            buildings[idx] = bld;
            xpArr[idx] = xp;
            csArr[idx] = cs;
            positions[idx] = pos;

            int team = resolveTeam(pid);
            if (team == DomainConstants.TeamRed)
            {
                redGold += g;
                redCs += cs;
                redXp += xp;
            }
            else
            {
                blueGold += g;
                blueCs += cs;
                blueXp += xp;
            }
        }

        bool hasXp = blueXp > 0 || redXp > 0;
        return new MatchTimelineFrame(
            minute,
            blueGold,
            redGold,
            blueGold - redGold,
            blueCs,
            redCs,
            gold,
            level,
            damage,
            taken,
            positions,
            hasXp ? blueXp : null,
            hasXp ? redXp : null,
            hasXp ? xpArr : null,
            csArr,
            timestampMs > 0 ? timestampMs : null,
            anyBuildingDamage ? buildings : null);
    }

    private static MatchTimelineEvent? ParseEvent(
        JsonElement ev,
        Func<int, int> resolveTeam,
        Func<int, int> resolveChamp)
    {
        if (ev.ValueKind != JsonValueKind.Object) return null;
        string type = GetString(ev, "type");
        if (!WatchedEvents.Contains(type)) return null;

        long ts = GetInt64(ev, "timestamp");
        int seconds = (int)Math.Max(0, Math.Round(ts / 1000.0));
        int participantId = (int)GetInt64(ev, "participantId");
        int rawKillerId = (int)GetInt64(ev, "killerId");
        int rawCreatorId = (int)GetInt64(ev, "creatorId");
        int killerId = rawKillerId;
        int victimId = (int)GetInt64(ev, "victimId");
        int? itemId = null;
        int? skillSlot = null;
        string? levelUpType = null;
        string? wardType = null;
        int? creatorId = null;
        int? beforeItemId = null;
        int? afterItemId = null;

        switch (type)
        {
            case "ITEM_PURCHASED":
            case "ITEM_SOLD":
            case "ITEM_DESTROYED":
                if (participantId > 0) killerId = participantId;
                int parsedItemId = (int)GetInt64(ev, "itemId");
                if (parsedItemId > 0) itemId = parsedItemId;
                break;
            case "ITEM_UNDO":
                if (participantId > 0) killerId = participantId;
                int parsedBefore = (int)GetInt64(ev, "beforeId");
                int parsedAfter = (int)GetInt64(ev, "afterId");
                if (parsedBefore > 0) beforeItemId = parsedBefore;
                if (parsedAfter > 0) afterItemId = parsedAfter;
                break;
            case "SKILL_LEVEL_UP":
                if (participantId > 0) killerId = participantId;
                int parsedSkillSlot = (int)GetInt64(ev, "skillSlot");
                if (parsedSkillSlot > 0) skillSlot = parsedSkillSlot;
                levelUpType = NullIfEmpty(GetString(ev, "levelUpType"));
                break;
            case "WARD_PLACED":
                int resolvedCreator = rawCreatorId > 0 ? rawCreatorId : participantId;
                if (resolvedCreator > 0) creatorId = resolvedCreator;
                wardType = NullIfEmpty(GetString(ev, "wardType"));
                break;
            case "WARD_KILL":
                if (killerId <= 0 && participantId > 0) killerId = participantId;
                wardType = NullIfEmpty(GetString(ev, "wardType"));
                break;
        }

        // Team resolution invariant:
        // 1) participants[actorId-1].team (fallback <=5?100:200)
        // 2) killerTeamId
        // 3) invert teamId (300 - owner) for BUILDING_KILL
        int actorForTeam = killerId > 0 ? killerId : (creatorId ?? 0);
        int team = 0;
        if (actorForTeam > 0)
        {
            team = resolveTeam(actorForTeam);
        }
        if (!IsValidTeam(team))
        {
            int killerTeamId = (int)GetInt64(ev, "killerTeamId");
            if (IsValidTeam(killerTeamId))
                team = killerTeamId;
        }
        if (!IsValidTeam(team) && string.Equals(type, "BUILDING_KILL", StringComparison.Ordinal))
        {
            int ownerTeamId = (int)GetInt64(ev, "teamId");
            if (IsValidTeam(ownerTeamId))
                team = 300 - ownerTeamId;
        }

        var assistIds = new List<int>();
        if (TryGetArray(ev, "assistingParticipantIds", out JsonElement assistsEl))
        {
            foreach (JsonElement a in assistsEl.EnumerateArray())
            {
                if (TryReadInt64(a, out long aid) && aid > 0)
                    assistIds.Add((int)aid);
            }
        }

        MapPoint pos = ReadPosition(ev);
        int killerChamp = (int)GetInt64(ev, "killerChampionId");
        if (killerChamp <= 0) killerChamp = resolveChamp(killerId);
        int victimChamp = (int)GetInt64(ev, "victimChampionId");
        if (victimChamp <= 0) victimChamp = resolveChamp(victimId);

        int shutdownBounty = (int)Math.Max(0, GetInt64(ev, "shutdownBounty"));

        return new MatchTimelineEvent(
            type,
            seconds,
            team,
            killerId,
            victimId,
            assistIds.Count,
            assistIds,
            killerChamp,
            victimChamp,
            pos.X,
            pos.Y,
            GetString(ev, "monsterType"),
            GetString(ev, "monsterSubType"),
            GetString(ev, "buildingType"),
            GetString(ev, "towerType"),
            GetString(ev, "laneType"),
            shutdownBounty,
            itemId,
            skillSlot,
            levelUpType,
            wardType,
            creatorId,
            beforeItemId,
            afterItemId);
    }

    private static JsonElement? FindParticipantFrame(JsonElement frame, int participantId)
    {
        if (frame.ValueKind != JsonValueKind.Object) return null;
        if (!frame.TryGetProperty("participantFrames", out JsonElement pfs)) return null;

        if (pfs.ValueKind == JsonValueKind.Object)
        {
            string key = participantId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (pfs.TryGetProperty(key, out JsonElement entry) && entry.ValueKind == JsonValueKind.Object)
                return entry;
        }
        else if (pfs.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement entry in pfs.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.Object && (int)GetInt64(entry, "participantId") == participantId)
                    return entry;
            }
        }

        return null;
    }

    private static int PreferPositive(int local, int sgp) => local > 0 ? local : sgp;

    private static int ReadGold(JsonElement? pf) =>
        pf is { } el ? (int)Math.Max(0, GetInt64(el, "totalGold")) : 0;

    private static int ReadLevel(JsonElement? pf) =>
        pf is { } el ? (int)Math.Max(0, GetInt64(el, "level")) : 0;

    private static int ReadCs(JsonElement? pf) =>
        pf is { } el ? (int)Math.Max(0, GetInt64(el, "minionsKilled") + GetInt64(el, "jungleMinionsKilled")) : 0;

    private static int ReadXp(JsonElement? pf) =>
        pf is { } el ? (int)Math.Max(0, GetInt64(el, "xp")) : 0;

    private static int ReadDamageToChampions(JsonElement? pf)
    {
        if (pf is not { } el) return 0;
        if (el.TryGetProperty("damageStats", out JsonElement ds) && ds.ValueKind == JsonValueKind.Object)
        {
            long total = GetInt64(ds, "totalDamageDoneToChampions");
            if (total <= 0)
                total = GetInt64(ds, "physicalDamageDoneToChampions") + GetInt64(ds, "magicDamageDoneToChampions") +
                        GetInt64(ds, "trueDamageDoneToChampions");
            if (total > 0) return (int)Math.Min(int.MaxValue, total);
        }
        long flat = GetInt64(el, "totalDamageDoneToChampions");
        if (flat <= 0)
            flat = GetInt64(el, "physicalDamageDoneToChampions") + GetInt64(el, "magicDamageDoneToChampions") +
                   GetInt64(el, "trueDamageDoneToChampions");
        return (int)Math.Clamp(flat, 0, int.MaxValue);
    }

    private static int ReadDamageTaken(JsonElement? pf)
    {
        if (pf is not { } el) return 0;
        if (el.TryGetProperty("damageStats", out JsonElement ds) && ds.ValueKind == JsonValueKind.Object)
        {
            long total = GetInt64(ds, "totalDamageTaken");
            if (total <= 0)
                total = GetInt64(ds, "physicalDamageTaken") + GetInt64(ds, "magicDamageTaken") + GetInt64(ds, "trueDamageTaken");
            if (total > 0) return (int)Math.Min(int.MaxValue, total);
        }
        return (int)Math.Clamp(GetInt64(el, "totalDamageTaken"), 0, int.MaxValue);
    }

    private static int ReadDamageToBuildings(JsonElement? pf)
    {
        if (pf is not { } el) return 0;
        if (el.TryGetProperty("damageStats", out JsonElement ds) && ds.ValueKind == JsonValueKind.Object)
        {
            long v = Math.Max(GetInt64(ds, "totalDamageDoneToBuildings"), GetInt64(ds, "damageDealtToBuildings"));
            if (v > 0) return (int)Math.Min(int.MaxValue, v);
        }
        long flat = Math.Max(GetInt64(el, "totalDamageDoneToBuildings"), GetInt64(el, "damageDealtToBuildings"));
        return (int)Math.Clamp(flat, 0, int.MaxValue);
    }

    private static MapPoint ReadPosition(JsonElement? obj)
    {
        if (obj is not { } el || el.ValueKind != JsonValueKind.Object) return new MapPoint(0, 0);
        if (!el.TryGetProperty("position", out JsonElement pos) || pos.ValueKind != JsonValueKind.Object)
            return new MapPoint(0, 0);
        double x = GetDouble(pos, "x");
        double y = GetDouble(pos, "y");
        return new MapPoint(x, y);
    }

    private static long ComputeFrameQuality(MatchTimelineFrame frame)
    {
        long score = frame.BlueGold + frame.RedGold + (frame.BlueXp ?? 0) + (frame.RedXp ?? 0);
        foreach (int d in frame.Damage) score += d;
        foreach (int t in frame.Taken) score += t;
        foreach (MapPoint p in frame.Positions) if (p.IsKnown) score += 100;
        return score;
    }

    private static bool IsValidTeam(int team) => team is DomainConstants.TeamBlue or DomainConstants.TeamRed;

    private static bool TryGetArray(JsonElement obj, string name, out JsonElement array)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.Array)
        {
            array = prop;
            return true;
        }
        array = default;
        return false;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? ""
            : "";

    private static long GetInt64(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement prop) && TryReadInt64(prop, out long value) ? value : 0;

    private static double GetDouble(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double d) && double.IsFinite(d)
            ? d
            : 0.0;

    private static bool TryReadInt64(JsonElement el, out long value)
    {
        if (el.ValueKind == JsonValueKind.Number)
        {
            if (el.TryGetInt64(out value)) return true;
            if (el.TryGetDouble(out double d) && double.IsFinite(d))
            {
                value = (long)Math.Round(d);
                return true;
            }
        }
        else if (el.ValueKind == JsonValueKind.String &&
                 long.TryParse(el.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        value = 0;
        return false;
    }
}
