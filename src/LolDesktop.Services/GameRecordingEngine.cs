using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Storage;
using LolDesktop.Lcu;

namespace LolDesktop.Services;

/// <summary>
/// Captures Live Client Data snapshots into local SQLite storage using the authoritative
/// <c>gameId</c> from <c>/lol-gameflow/v1/session</c> (never from <c>allgamedata.gameData</c>).
/// Prunes safely on config changes even when recording is disabled.
/// </summary>
public sealed class GameRecordingEngine
{
    private static readonly HashSet<string> ActivePhases = new(StringComparer.OrdinalIgnoreCase)
    {
        "GameStart",
        "InProgress",
        "Reconnect"
    };

    private readonly Lock _gate = new();
    private long _lastCaptureMs;
    private (bool Enabled, int RetentionDays)? _lastConfigState;

    public static GameRecordingFrame? ParseFrame(
        long gameId,
        string allGameDataJson,
        string? sampledAt = null,
        IReadOnlyDictionary<string, int>? championIdByName = null)
    {
        if (gameId <= 0 || string.IsNullOrWhiteSpace(allGameDataJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(allGameDataJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            double t = 0;
            if (root.TryGetProperty("gameData", out JsonElement gameData) && gameData.ValueKind == JsonValueKind.Object)
                t = Math.Max(0, GetDouble(gameData, "gameTime"));

            var players = new List<GameRecordingPlayer>(10);
            if (root.TryGetProperty("allPlayers", out JsonElement allPlayers) && allPlayers.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement p in allPlayers.EnumerateArray())
                {
                    if (p.ValueKind != JsonValueKind.Object) continue;
                    string rid = ReadRiotId(p);
                    string champ = GetString(p, "championName");
                    int cid = championIdByName is not null && championIdByName.TryGetValue(champ, out int resolvedCid)
                        ? resolvedCid
                        : 0;

                    int kills = 0, deaths = 0, assists = 0, cs = 0;
                    double ward = 0;
                    if (p.TryGetProperty("scores", out JsonElement scores) && scores.ValueKind == JsonValueKind.Object)
                    {
                        kills = (int)Math.Max(0, GetInt64(scores, "kills"));
                        deaths = (int)Math.Max(0, GetInt64(scores, "deaths"));
                        assists = (int)Math.Max(0, GetInt64(scores, "assists"));
                        cs = (int)Math.Max(0, GetInt64(scores, "creepScore"));
                        ward = Math.Max(0, GetDouble(scores, "wardScore"));
                    }

                    var items = new List<int>(7);
                    if (p.TryGetProperty("items", out JsonElement itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in itemsEl.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.Object) continue;
                            int itemId = (int)GetInt64(item, "itemID");
                            int count = (int)GetInt64(item, "count");
                            if (itemId > 0 && count > 0)
                                items.Add(itemId);
                        }
                    }

                    var spells = new List<string>(2);
                    if (p.TryGetProperty("summonerSpells", out JsonElement spEl) && spEl.ValueKind == JsonValueKind.Object)
                    {
                        AddSpellName(spEl, "summonerSpellOne", spells);
                        AddSpellName(spEl, "summonerSpellTwo", spells);
                    }

                    // Honest real shape: Live Client Data allPlayers has empty puuid.
                    players.Add(new GameRecordingPlayer(
                        Puuid: "",
                        Rid: rid,
                        Team: GetString(p, "team"),
                        Champ: champ,
                        Cid: cid,
                        Pos: GetString(p, "position"),
                        Lvl: (int)Math.Max(0, GetInt64(p, "level")),
                        K: kills,
                        D: deaths,
                        A: assists,
                        Cs: cs,
                        Ward: ward,
                        Dead: GetBool(p, "isDead"),
                        Respawn: Math.Max(0, GetDouble(p, "respawnTimer")),
                        Bot: GetBool(p, "isBot"),
                        Items: items,
                        Spells: spells));
                }
            }

            GameRecordingSelf? me = null;
            if (root.TryGetProperty("activePlayer", out JsonElement ap) && ap.ValueKind == JsonValueKind.Object)
            {
                string apRid = ReadRiotId(ap);
                double gold = GetDouble(ap, "currentGold");
                int lvl = (int)Math.Max(0, GetInt64(ap, "level"));
                double ad = 0, apwr = 0, armor = 0, mr = 0, ms = 0, hp = 0, maxHp = 0;

                if (ap.TryGetProperty("championStats", out JsonElement cs) && cs.ValueKind == JsonValueKind.Object)
                {
                    ad = GetDouble(cs, "attackDamage");
                    apwr = GetDouble(cs, "abilityPower");
                    armor = GetDouble(cs, "armor");
                    mr = GetDouble(cs, "magicResist");
                    ms = GetDouble(cs, "moveSpeed");
                    hp = GetDouble(cs, "currentHealth");
                    maxHp = GetDouble(cs, "maxHealth");
                }

                if (apRid.Length > 0 || maxHp > 0 || gold > 0)
                    me = new GameRecordingSelf(apRid, gold, lvl, ad, apwr, armor, mr, ms, hp, maxHp);
            }

            return new GameRecordingFrame(
                t,
                gameId,
                sampledAt ?? DateTimeOffset.UtcNow.ToString("O"),
                players,
                me);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<bool> CaptureTickAsync(
        AppConfig config,
        string? phase,
        LcuHttpClient http,
        LolDatabase db,
        string? region = null,
        string? ownerPuuid = null,
        IReadOnlyDictionary<string, int>? championIdByName = null,
        CancellationToken ct = default)
    {
        RecordingConfig rec = config.Providers.Recording;
        int retentionDays = rec.EffectiveRetentionDays;
        long nowSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        bool configChanged;
        lock (_gate)
        {
            var current = (rec.Enabled, retentionDays);
            configChanged = _lastConfigState is null || _lastConfigState.Value != current;
            _lastConfigState = current;
        }

        // Always prune on config change, even when recording is disabled.
        if (configChanged)
            db.PruneGameRecordings(retentionDays, nowSeconds, region, ownerPuuid);

        if (!rec.Enabled)
            return false;

        if (string.Equals(config.Connection.Kind, "ssh", StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.IsNullOrWhiteSpace(phase) || !ActivePhases.Contains(phase))
            return false;

        int intervalSeconds = AppConfigDefaults.ClampRecordingInterval(rec.IntervalSeconds);
        long nowMs = Environment.TickCount64;
        lock (_gate)
        {
            if (_lastCaptureMs > 0 && nowMs - _lastCaptureMs < intervalSeconds * 1000L)
                return false;
        }

        if (!http.HasCredentials)
            return false;

        // Authoritative gameId MUST come from /lol-gameflow/v1/session, never allgamedata.gameData.
        (long gameId, string gameMode) = await ReadSessionGameInfoAsync(http, ct).ConfigureAwait(false);
        if (gameId <= 0)
            return false;

        string allGameDataJson;
        try
        {
            allGameDataJson = await http.GetLiveClientDataAsync("/liveclientdata/allgamedata", cancellationToken: ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }

        GameRecordingFrame? frame = ParseFrame(
            gameId,
            allGameDataJson,
            DateTimeOffset.FromUnixTimeSeconds(nowSeconds > 0 ? nowSeconds : DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString("O"),
            championIdByName);
        if (frame is null)
            return false;

        bool appended = db.AppendGameRecordingFrame(
            frame, intervalSeconds, gameMode, retentionDays, nowSeconds, region, ownerPuuid);
        if (appended)
        {
            lock (_gate)
                _lastCaptureMs = nowMs;
        }

        return appended;
    }

    private static async Task<(long GameId, string GameMode)> ReadSessionGameInfoAsync(LcuHttpClient http, CancellationToken ct)
    {
        try
        {
            string sessionJson = await http.GetJsonAsync("/lol-gameflow/v1/session", BudgetKind.Events, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(sessionJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (0, "");
            if (!root.TryGetProperty("gameData", out JsonElement gameData) || gameData.ValueKind != JsonValueKind.Object)
                return (0, "");

            long gameId = GetInt64(gameData, "gameId");
            string gameMode = "";
            if (gameData.TryGetProperty("queue", out JsonElement queue) && queue.ValueKind == JsonValueKind.Object)
                gameMode = GetString(queue, "gameMode");
            return (gameId, gameMode);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return (0, "");
        }
    }

    private static string ReadRiotId(JsonElement obj)
    {
        string riotId = GetString(obj, "riotId").Trim();
        if (riotId.Length > 0) return riotId;

        string name = GetString(obj, "riotIdGameName").Trim();
        string tag = GetString(obj, "riotIdTagLine").Trim();
        if (name.Length > 0)
            return tag.Length > 0 ? $"{name}#{tag}" : name;

        return GetString(obj, "summonerName").Trim();
    }

    private static void AddSpellName(JsonElement spellsObj, string propertyName, List<string> target)
    {
        if (!spellsObj.TryGetProperty(propertyName, out JsonElement sp) || sp.ValueKind != JsonValueKind.Object)
            return;
        string display = GetString(sp, "displayName").Trim();
        if (display.Length == 0) display = GetString(sp, "rawDisplayName").Trim();
        if (display.Length > 0) target.Add(display);
    }

    private static string GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? ""
            : "";

    private static bool GetBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.True;

    private static long GetInt64(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long v)
            ? v
            : 0;

    private static double GetDouble(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.Number &&
        prop.TryGetDouble(out double d) && double.IsFinite(d)
            ? d
            : 0.0;
}
