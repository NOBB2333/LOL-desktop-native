using System.Globalization;
using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Analytics;

namespace LolDesktop.Lcu;

/// <summary>
/// Lightweight poller for local Live Client Data (<c>https://127.0.0.1:2999</c>) self respawn state.
/// Reuses <see cref="LcuHttpClient"/>'s dedicated insecure-local loopback <see cref="HttpClient"/>,
/// never throws on connection refused, and tracks <see cref="LiveRespawnStatus.TotalRespawnSeconds"/> across ticks.
/// </summary>
public sealed class LiveClientDataRespawnClient
{
    public const string PlayerListPath = "/liveclientdata/playerlist";
    public const string ActivePlayerNamePath = "/liveclientdata/activeplayername";
    public const string GameStatsPath = "/liveclientdata/gamestats";
    public const string AllGameDataPath = "/liveclientdata/allgamedata";
    public static readonly TimeSpan PollTimeout = TimeSpan.FromMilliseconds(1200);
    private const int MaxCurvePoints = 240;
    private const double MinCurveSampleSeconds = 10.0;

    private static readonly int[] LevelCumulativeXp =
    [
        0, 0, 280, 660, 1140, 1720, 2400, 3180, 4060, 5040,
        6120, 7300, 8580, 9960, 11440, 13020, 14700, 16480, 18360
    ];

    private readonly LcuHttpClient _http;
    private readonly Lock _stateLock = new();
    private bool _wasDead;
    private double _prevRemainingSeconds;
    private double _totalRespawnSeconds;
    private double _lastGameTimeSeconds = -1;
    private double _lastSnapshotGameTimeSeconds = -1;
    private readonly List<LiveInGamePoint> _curve = [];

    public LiveClientDataRespawnClient(LcuHttpClient http)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
    }

    public void Reset()
    {
        lock (_stateLock)
        {
            _wasDead = false;
            _prevRemainingSeconds = 0;
            _totalRespawnSeconds = 0;
            _lastGameTimeSeconds = -1;
            _lastSnapshotGameTimeSeconds = -1;
            _curve.Clear();
        }
    }

    /// <summary>
    /// Queries <c>/liveclientdata/allgamedata</c> directly into an in-memory match overview snapshot
    /// with equipped-item gold totals, live objective/kill events, and an evolving win-probability curve.
    /// Works even when SQLite disk recording is disabled.
    /// </summary>
    public async Task<LiveInGameSnapshot?> GetInGameSnapshotAsync(
        IReadOnlyDictionary<string, int>? championIdByName = null,
        IReadOnlyDictionary<int, int>? itemPriceById = null,
        CancellationToken ct = default)
    {
        try
        {
            string? json = await TryGetAsync(AllGameDataPath, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            return UpdateSnapshotFromAllGameData(json, championIdByName, itemPriceById);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal LiveInGameSnapshot? UpdateSnapshotFromAllGameData(
        string? allGameDataJson,
        IReadOnlyDictionary<string, int>? championIdByName = null,
        IReadOnlyDictionary<int, int>? itemPriceById = null)
    {
        if (string.IsNullOrWhiteSpace(allGameDataJson))
            return null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(allGameDataJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            double gameTime = 0;
            if (root.TryGetProperty("gameData", out JsonElement gameData) && gameData.ValueKind == JsonValueKind.Object)
                gameTime = Math.Max(0, ReadDouble(gameData, "gameTime"));

            double? selfCurrentGold = null;
            string? selfRiotId = null;
            if (root.TryGetProperty("activePlayer", out JsonElement ap) && ap.ValueKind == JsonValueKind.Object)
            {
                string rid = ReadRiotId(ap);
                if (rid.Length > 0) selfRiotId = rid;
                if (ap.TryGetProperty("currentGold", out _))
                    selfCurrentGold = Math.Max(0, ReadDouble(ap, "currentGold"));
            }

            string selfBase = string.IsNullOrEmpty(selfRiotId) ? "" : StripTag(selfRiotId);
            var players = new List<LiveInGamePlayer>(10);
            var teamByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            int blueKills = 0, redKills = 0;
            int blueItemGold = 0, redItemGold = 0;
            int blueCs = 0, redCs = 0;
            int blueXpEst = 0, redXpEst = 0;

            if (root.TryGetProperty("allPlayers", out JsonElement allPlayers) && allPlayers.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement p in allPlayers.EnumerateArray())
                {
                    if (p.ValueKind != JsonValueKind.Object) continue;
                    string riotId = ReadRiotId(p);
                    string summonerName = ReadString(p, "summonerName");
                    string rawTeam = ReadString(p, "team");
                    int teamCode = ResolveTeamCode(rawTeam);
                    string champ = ReadString(p, "championName");
                    int cid = championIdByName is not null && championIdByName.TryGetValue(champ, out int resolvedCid)
                        ? resolvedCid
                        : 0;
                    string pos = ReadString(p, "position");
                    int level = (int)Math.Clamp(Math.Round(ReadDouble(p, "level")), 0, 30);
                    bool isDead = p.TryGetProperty("isDead", out JsonElement deadProp) && deadProp.ValueKind == JsonValueKind.True;
                    double respawn = Math.Max(0, ReadDouble(p, "respawnTimer"));

                    int kills = 0, deaths = 0, assists = 0, cs = 0;
                    double ward = 0;
                    if (p.TryGetProperty("scores", out JsonElement scores) && scores.ValueKind == JsonValueKind.Object)
                    {
                        kills = (int)Math.Max(0, Math.Round(ReadDouble(scores, "kills")));
                        deaths = (int)Math.Max(0, Math.Round(ReadDouble(scores, "deaths")));
                        assists = (int)Math.Max(0, Math.Round(ReadDouble(scores, "assists")));
                        cs = (int)Math.Max(0, Math.Round(ReadDouble(scores, "creepScore")));
                        ward = Math.Max(0, ReadDouble(scores, "wardScore"));
                    }

                    int itemGold = 0;
                    var itemIds = new List<int>(7);
                    if (p.TryGetProperty("items", out JsonElement itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in itemsEl.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.Object) continue;
                            int itemId = (int)Math.Round(ReadDouble(item, "itemID"));
                            int count = (int)Math.Round(ReadDouble(item, "count"));
                            if (itemId <= 0) continue;
                            int effCount = Math.Max(1, count);
                            itemIds.Add(itemId);

                            int unitPrice = (int)Math.Max(0, Math.Round(ReadDouble(item, "price")));
                            if (unitPrice <= 0 && itemPriceById is not null && itemPriceById.TryGetValue(itemId, out int fallbackPrice))
                                unitPrice = Math.Max(0, fallbackPrice);
                            itemGold += unitPrice * effCount;
                        }
                    }

                    bool isSelf = !string.IsNullOrEmpty(selfRiotId) && (
                        string.Equals(riotId, selfRiotId, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(summonerName, selfRiotId, StringComparison.OrdinalIgnoreCase)
                        || (selfBase.Length > 0 && (
                            string.Equals(StripTag(riotId), selfBase, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(StripTag(summonerName), selfBase, StringComparison.OrdinalIgnoreCase))));

                    if (teamCode == DomainConstants.TeamBlue)
                    {
                        blueKills += kills;
                        blueItemGold += itemGold;
                        blueCs += cs;
                        blueXpEst += LevelCumulativeXp[Math.Clamp(level, 0, 18)];
                    }
                    else if (teamCode == DomainConstants.TeamRed)
                    {
                        redKills += kills;
                        redItemGold += itemGold;
                        redCs += cs;
                        redXpEst += LevelCumulativeXp[Math.Clamp(level, 0, 18)];
                    }

                    RegisterTeamAlias(teamByName, riotId, teamCode);
                    RegisterTeamAlias(teamByName, summonerName, teamCode);
                    RegisterTeamAlias(teamByName, ReadString(p, "riotIdGameName"), teamCode);
                    if (riotId.Contains('#'))
                        RegisterTeamAlias(teamByName, StripTag(riotId), teamCode);

                    players.Add(new LiveInGamePlayer(
                        RiotId: riotId.Length > 0 ? riotId : (summonerName.Length > 0 ? summonerName : champ),
                        Team: teamCode == DomainConstants.TeamRed ? "CHAOS" : "ORDER",
                        ChampionName: champ,
                        ChampionId: cid,
                        Position: pos,
                        Level: level,
                        Kills: kills,
                        Deaths: deaths,
                        Assists: assists,
                        Cs: cs,
                        WardScore: ward,
                        IsDead: isDead,
                        RespawnRemaining: respawn,
                        EquippedItemGold: itemGold,
                        ItemIds: itemIds,
                        IsSelf: isSelf));
                }
            }

            if (players.Count == 0)
                return null;

            int blueTowers = 0, redTowers = 0;
            int blueInhibs = 0, redInhibs = 0;
            int blueDragons = 0, redDragons = 0;
            int blueElders = 0, redElders = 0;
            int blueBarons = 0, redBarons = 0;
            int blueHeralds = 0, redHeralds = 0;
            int blueGrubs = 0, redGrubs = 0;
            int blueAtakhan = 0, redAtakhan = 0;
            double lastBlueBaronSec = -1000, lastRedBaronSec = -1000;
            double lastBlueElderSec = -1000, lastRedElderSec = -1000;
            var allEvents = new List<LiveInGameEvent>(24);

            if (root.TryGetProperty("events", out JsonElement eventsObj)
                && eventsObj.ValueKind == JsonValueKind.Object
                && eventsObj.TryGetProperty("Events", out JsonElement evArr)
                && evArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement ev in evArr.EnumerateArray())
                {
                    if (ev.ValueKind != JsonValueKind.Object) continue;
                    string evName = ReadString(ev, "EventName");
                    double evTime = Math.Max(0, ReadDouble(ev, "EventTime"));
                    string killer = ReadString(ev, "KillerName");
                    string victim = ReadString(ev, "VictimName");
                    int team = LookupTeam(teamByName, killer);

                    switch (evName)
                    {
                        case "ChampionKill":
                            if (team == 0)
                            {
                                int vTeam = LookupTeam(teamByName, victim);
                                team = vTeam == DomainConstants.TeamBlue ? DomainConstants.TeamRed
                                    : vTeam == DomainConstants.TeamRed ? DomainConstants.TeamBlue : 0;
                            }
                            allEvents.Add(new LiveInGameEvent(evName, evTime, killer, victim,
                                $"{ShortName(killer)} 击杀 {ShortName(victim)}", team));
                            break;

                        case "FirstBlood":
                            string fbRecipient = ReadString(ev, "Recipient");
                            int fbTeam = LookupTeam(teamByName, fbRecipient);
                            allEvents.Add(new LiveInGameEvent(evName, evTime, fbRecipient, "",
                                $"{ShortName(fbRecipient)} 拿下第一滴血", fbTeam));
                            break;

                        case "TurretKilled":
                        {
                            string turret = ReadString(ev, "TurretKilled");
                            if (team == 0) team = DestroyerTeamFromStructure(turret);
                            if (team == DomainConstants.TeamBlue) blueTowers++;
                            else if (team == DomainConstants.TeamRed) redTowers++;
                            string sideLbl = team == DomainConstants.TeamBlue ? "蓝方" : team == DomainConstants.TeamRed ? "红方" : "双方";
                            allEvents.Add(new LiveInGameEvent(evName, evTime, killer, turret,
                                $"{sideLbl}推掉防御塔", team));
                            break;
                        }

                        case "InhibKilled":
                        {
                            string inhib = ReadString(ev, "InhibKilled");
                            if (team == 0) team = DestroyerTeamFromStructure(inhib);
                            if (team == DomainConstants.TeamBlue) blueInhibs++;
                            else if (team == DomainConstants.TeamRed) redInhibs++;
                            string sideLbl = team == DomainConstants.TeamBlue ? "蓝方" : team == DomainConstants.TeamRed ? "红方" : "双方";
                            allEvents.Add(new LiveInGameEvent(evName, evTime, killer, inhib,
                                $"{sideLbl}摧毁水晶", team));
                            break;
                        }

                        case "DragonKill":
                        {
                            string dtype = ReadString(ev, "DragonType");
                            bool isElder = string.Equals(dtype, "Elder", StringComparison.OrdinalIgnoreCase);
                            if (isElder)
                            {
                                if (team == DomainConstants.TeamBlue) { blueElders++; lastBlueElderSec = evTime; }
                                else if (team == DomainConstants.TeamRed) { redElders++; lastRedElderSec = evTime; }
                            }
                            else
                            {
                                if (team == DomainConstants.TeamBlue) blueDragons++;
                                else if (team == DomainConstants.TeamRed) redDragons++;
                            }
                            string sideLbl = team == DomainConstants.TeamBlue ? "蓝方" : team == DomainConstants.TeamRed ? "红方" : "未知";
                            string dCn = isElder ? "远古巨龙" : DragonCn(dtype);
                            allEvents.Add(new LiveInGameEvent(evName, evTime, killer, dtype,
                                $"{sideLbl}拿下{dCn}", team));
                            break;
                        }

                        case "BaronKill":
                            if (team == DomainConstants.TeamBlue) { blueBarons++; lastBlueBaronSec = evTime; }
                            else if (team == DomainConstants.TeamRed) { redBarons++; lastRedBaronSec = evTime; }
                            allEvents.Add(new LiveInGameEvent(evName, evTime, killer, "",
                                $"{(team == DomainConstants.TeamBlue ? "蓝方" : team == DomainConstants.TeamRed ? "红方" : "未知")}击杀纳什男爵", team));
                            break;

                        case "HeraldKill":
                            if (team == DomainConstants.TeamBlue) blueHeralds++;
                            else if (team == DomainConstants.TeamRed) redHeralds++;
                            allEvents.Add(new LiveInGameEvent(evName, evTime, killer, "",
                                $"{(team == DomainConstants.TeamBlue ? "蓝方" : team == DomainConstants.TeamRed ? "红方" : "未知")}拿下峡谷先锋", team));
                            break;

                        case "HordeKill":
                            if (team == DomainConstants.TeamBlue) blueGrubs++;
                            else if (team == DomainConstants.TeamRed) redGrubs++;
                            allEvents.Add(new LiveInGameEvent(evName, evTime, killer, "",
                                $"{(team == DomainConstants.TeamBlue ? "蓝方" : team == DomainConstants.TeamRed ? "红方" : "未知")}拿下虚空巢虫", team));
                            break;

                        case "AtakhanKill":
                            if (team == DomainConstants.TeamBlue) blueAtakhan++;
                            else if (team == DomainConstants.TeamRed) redAtakhan++;
                            allEvents.Add(new LiveInGameEvent(evName, evTime, killer, "",
                                $"{(team == DomainConstants.TeamBlue ? "蓝方" : team == DomainConstants.TeamRed ? "红方" : "未知")}击杀厄塔汗", team));
                            break;

                        case "Ace":
                        {
                            string acingTeam = ReadString(ev, "AcingTeam");
                            int acing = ResolveTeamCode(acingTeam);
                            allEvents.Add(new LiveInGameEvent(evName, evTime, acingTeam, "",
                                $"{(acing == DomainConstants.TeamBlue ? "蓝方" : acing == DomainConstants.TeamRed ? "红方" : "团灭")}团灭对手", acing));
                            break;
                        }
                    }
                }
            }

            int itemGoldDiff = blueItemGold - redItemGold;
            int killDiff = blueKills - redKills;
            int towerDiff = blueTowers - redTowers;
            int dragonDiff = blueDragons - redDragons;
            int baronDiff = blueBarons - redBarons;

            Span<double> features = stackalloc double[WinProbEngine.FeatureCount];
            features[0] = itemGoldDiff / 1000.0;
            features[1] = (blueXpEst - redXpEst) / 1000.0;
            features[2] = (blueCs - redCs) / 10.0;
            features[3] = killDiff;
            features[4] = towerDiff;
            features[5] = blueInhibs - redInhibs;
            features[6] = 0.0; // Turret plates are not exposed by Live Client Data.
            features[7] = dragonDiff;
            features[8] = blueElders - redElders;
            features[9] = baronDiff;
            features[10] = blueHeralds - redHeralds;
            features[11] = blueGrubs - redGrubs;
            features[12] = blueAtakhan - redAtakhan;
            features[13] = (lastBlueBaronSec + WinProbEngine.BaronBuffSeconds > gameTime ? 1.0 : 0.0)
                - (lastRedBaronSec + WinProbEngine.BaronBuffSeconds > gameTime ? 1.0 : 0.0);
            features[14] = (lastBlueElderSec + WinProbEngine.ElderBuffSeconds > gameTime ? 1.0 : 0.0)
                - (lastRedElderSec + WinProbEngine.ElderBuffSeconds > gameTime ? 1.0 : 0.0);
            features[15] = SoulPoint(blueDragons) - SoulPoint(redDragons);

            int minute = Math.Max(1, (int)Math.Floor(gameTime / 60.0));
            double blueWinProb = Math.Round(WinProbEngine.PredictBlueWinProb(minute, features), 4);
            var point = new LiveInGamePoint(gameTime, itemGoldDiff, killDiff, towerDiff, dragonDiff, baronDiff, blueWinProb);

            LiveInGamePoint[] curveCopy;
            lock (_stateLock)
            {
                if (_lastSnapshotGameTimeSeconds >= 0 && gameTime + 5.0 < _lastSnapshotGameTimeSeconds)
                    _curve.Clear();

                _lastSnapshotGameTimeSeconds = gameTime;

                if (_curve.Count == 0)
                {
                    _curve.Add(point);
                }
                else
                {
                    LiveInGamePoint last = _curve[^1];
                    bool timeElapsed = gameTime - last.GameTimeSeconds >= MinCurveSampleSeconds;
                    bool stateChanged = gameTime - last.GameTimeSeconds >= 2.0
                        && (last.KillDiff != point.KillDiff
                            || last.TowerDiff != point.TowerDiff
                            || last.DragonDiff != point.DragonDiff
                            || last.BaronDiff != point.BaronDiff
                            || Math.Abs(last.ItemGoldDiff - point.ItemGoldDiff) >= 300);

                    if (timeElapsed || stateChanged)
                    {
                        _curve.Add(point);
                        if (_curve.Count > MaxCurvePoints)
                            _curve.RemoveAt(0);
                    }
                    else
                    {
                        _curve[^1] = point;
                    }
                }
                curveCopy = _curve.ToArray();
            }

            List<LiveInGameEvent> recentEvents = allEvents.Count <= 12
                ? allEvents.OrderByDescending(e => e.EventTimeSeconds).ToList()
                : allEvents.OrderByDescending(e => e.EventTimeSeconds).Take(12).ToList();

            return new LiveInGameSnapshot(
                GameTimeSeconds: gameTime,
                BlueKills: blueKills,
                RedKills: redKills,
                BlueTowers: blueTowers,
                RedTowers: redTowers,
                BlueDragons: blueDragons,
                RedDragons: redDragons,
                BlueBarons: blueBarons,
                RedBarons: redBarons,
                BlueHeralds: blueHeralds,
                RedHeralds: redHeralds,
                BlueItemGold: blueItemGold,
                RedItemGold: redItemGold,
                SelfCurrentGold: selfCurrentGold,
                SelfRiotId: selfRiotId,
                Players: players,
                RecentEvents: recentEvents,
                Curve: curveCopy,
                Source: "liveclientdata",
                BlueInhibs: blueInhibs,
                RedInhibs: redInhibs,
                BlueGrubs: blueGrubs,
                RedGrubs: redGrubs,
                BlueElders: blueElders,
                RedElders: redElders);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Queries <c>playerlist</c>, <c>activeplayername</c>, and <c>gamestats</c> concurrently with a
    /// short loopback timeout (&lt;= 1500 ms). Returns <c>null</c> without throwing when the game client is unavailable.
    /// </summary>
    public async Task<LiveRespawnStatus?> GetSelfRespawnStatusAsync(CancellationToken ct = default)
    {
        try
        {
            Task<string?> listTask = TryGetAsync(PlayerListPath, ct);
            Task<string?> nameTask = TryGetAsync(ActivePlayerNamePath, ct);
            Task<string?> statsTask = TryGetAsync(GameStatsPath, ct);
            await Task.WhenAll(listTask, nameTask, statsTask).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(listTask.Result))
                return null;

            return UpdateFromPayloads(listTask.Result, nameTask.Result, statsTask.Result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal LiveRespawnStatus? UpdateFromPayloads(
        string? playerListJson,
        string? activePlayerNameJson,
        string? gameStatsJson,
        DateTimeOffset? now = null)
    {
        string? activeName = ParseActivePlayerName(activePlayerNameJson);
        var self = ParseSelfFromPlayerList(playerListJson, activeName);
        if (self is null)
            return null;

        double gameTime = ParseGameTime(gameStatsJson);
        double total;
        lock (_stateLock)
        {
            if (gameTime >= 0 && _lastGameTimeSeconds >= 0 && gameTime + 5.0 < _lastGameTimeSeconds)
            {
                _wasDead = false;
                _prevRemainingSeconds = 0;
                _totalRespawnSeconds = 0;
            }
            if (gameTime >= 0)
                _lastGameTimeSeconds = gameTime;

            if (self.Value.IsDead)
            {
                if (!_wasDead || self.Value.RespawnRemaining > _prevRemainingSeconds)
                    _totalRespawnSeconds = Math.Max(self.Value.RespawnRemaining, _totalRespawnSeconds);

                _wasDead = true;
                _prevRemainingSeconds = self.Value.RespawnRemaining;
                total = _totalRespawnSeconds;
            }
            else
            {
                _wasDead = false;
                _prevRemainingSeconds = 0;
                _totalRespawnSeconds = 0;
                total = 0;
            }
        }

        return new LiveRespawnStatus(
            IsDead: self.Value.IsDead,
            RespawnRemainingSeconds: Math.Max(0, self.Value.RespawnRemaining),
            TotalRespawnSeconds: Math.Max(0, total),
            ChampionName: self.Value.ChampionName,
            Level: self.Value.Level,
            GameTimeSeconds: Math.Max(0, gameTime),
            UpdatedAtUtc: (now ?? DateTimeOffset.UtcNow).ToString("O"));
    }

    internal static string? ParseActivePlayerName(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        string trimmed = json.Trim();
        if (trimmed.StartsWith('"'))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.String)
                {
                    string val = (doc.RootElement.GetString() ?? "").Trim();
                    return val.Length > 0 ? val : null;
                }
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return trimmed.Length > 0 ? trimmed : null;
    }

    internal static double ParseGameTime(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return 0;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return 0;
            return Math.Max(0, ReadDouble(doc.RootElement, "gameTime"));
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    internal static (bool IsDead, double RespawnRemaining, string ChampionName, int Level)? ParseSelfFromPlayerList(
        string? playerListJson,
        string? activePlayerName)
    {
        if (string.IsNullOrWhiteSpace(playerListJson) || string.IsNullOrWhiteSpace(activePlayerName))
            return null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(playerListJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return null;

            string target = activePlayerName.Trim();
            string targetBase = StripTag(target);
            JsonElement? fallbackMatch = null;

            foreach (JsonElement p in doc.RootElement.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object) continue;
                string riotId = ReadString(p, "riotId");
                string summonerName = ReadString(p, "summonerName");

                if (string.Equals(riotId, target, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(summonerName, target, StringComparison.OrdinalIgnoreCase))
                {
                    return ExtractSelf(p);
                }

                if (fallbackMatch is null &&
                    (string.Equals(StripTag(riotId), targetBase, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(StripTag(summonerName), targetBase, StringComparison.OrdinalIgnoreCase)))
                {
                    fallbackMatch = p;
                }
            }

            return fallbackMatch.HasValue ? ExtractSelf(fallbackMatch.Value) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static (bool IsDead, double RespawnRemaining, string ChampionName, int Level) ExtractSelf(JsonElement p)
    {
        bool isDead = p.TryGetProperty("isDead", out JsonElement deadProp) && deadProp.ValueKind == JsonValueKind.True;
        double respawn = Math.Max(0, ReadDouble(p, "respawnTimer"));
        string champ = ReadString(p, "championName");
        int level = (int)Math.Max(0, Math.Round(ReadDouble(p, "level")));
        return (isDead, respawn, champ, level);
    }

    private static string StripTag(string name)
    {
        int hash = name.IndexOf('#');
        return hash > 0 ? name[..hash].Trim() : name.Trim();
    }

    private static string ShortName(string name)
    {
        string stripped = StripTag(name);
        return stripped.Length > 0 ? stripped : "未知";
    }

    private static string ReadRiotId(JsonElement obj)
    {
        string rid = ReadString(obj, "riotId");
        if (rid.Length > 0) return rid;
        string gn = ReadString(obj, "riotIdGameName");
        string tl = ReadString(obj, "riotIdTagLine");
        if (gn.Length > 0 && tl.Length > 0) return $"{gn}#{tl}";
        if (gn.Length > 0) return gn;
        return ReadString(obj, "summonerName");
    }

    private static int ResolveTeamCode(string rawTeam) => rawTeam.Trim().ToUpperInvariant() switch
    {
        "ORDER" or "BLUE" or "100" => DomainConstants.TeamBlue,
        "CHAOS" or "RED" or "200" => DomainConstants.TeamRed,
        _ => 0
    };

    private static void RegisterTeamAlias(Dictionary<string, int> map, string name, int team)
    {
        if (team is not (DomainConstants.TeamBlue or DomainConstants.TeamRed) || string.IsNullOrWhiteSpace(name))
            return;
        map.TryAdd(name.Trim(), team);
    }

    private static int LookupTeam(Dictionary<string, int> map, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return 0;
        string trimmed = name.Trim();
        if (map.TryGetValue(trimmed, out int exact)) return exact;
        string stripped = StripTag(trimmed);
        return stripped.Length > 0 && map.TryGetValue(stripped, out int baseTeam) ? baseTeam : 0;
    }

    private static int DestroyerTeamFromStructure(string structureName)
    {
        if (structureName.Contains("_T1_", StringComparison.OrdinalIgnoreCase)) return DomainConstants.TeamRed;
        if (structureName.Contains("_T2_", StringComparison.OrdinalIgnoreCase)) return DomainConstants.TeamBlue;
        return 0;
    }

    private static string DragonCn(string dtype) => dtype.Trim().ToUpperInvariant() switch
    {
        "FIRE" => "炼狱亚龙",
        "WATER" => "海洋亚龙",
        "AIR" or "CLOUD" => "云端亚龙",
        "EARTH" or "MOUNTAIN" => "山脉亚龙",
        "HEXTECH" => "海克斯亚龙",
        "CHEMTECH" => "炼金亚龙",
        _ => "元素亚龙"
    };

    private static double SoulPoint(int dragons) => dragons switch
    {
        <= 2 => 0.0,
        3 => 1.0,
        _ => 2.0
    };

    private async Task<string?> TryGetAsync(string path, CancellationToken ct)
    {
        try
        {
            return await _http.GetLiveClientDataAsync(path, PollTimeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static string ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? (prop.GetString() ?? "").Trim()
            : "";

    private static double ReadDouble(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement prop)) return 0;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double d) && double.IsFinite(d))
            return d;
        if (prop.ValueKind == JsonValueKind.String &&
            double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double p) &&
            double.IsFinite(p))
            return p;
        return 0;
    }
}
