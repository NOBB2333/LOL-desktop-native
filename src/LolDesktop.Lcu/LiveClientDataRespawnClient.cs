using System.Globalization;
using System.Text.Json;
using LolDesktop.Core.Domain;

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
    public static readonly TimeSpan PollTimeout = TimeSpan.FromMilliseconds(1200);

    private readonly LcuHttpClient _http;
    private readonly Lock _stateLock = new();
    private bool _wasDead;
    private double _prevRemainingSeconds;
    private double _totalRespawnSeconds;
    private double _lastGameTimeSeconds = -1;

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
