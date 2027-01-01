using System.Globalization;
using System.Net;
using System.Text.Json;
using LolDesktop.Core.Domain;

namespace LolDesktop.Lcu;

/// <summary>
/// Dual-token SGP client using the LCU <c>league-session</c> JWT for <c>/gsm/v1/ledge/region/...</c>
/// live/recent match snapshots (with <c>teamParticipantId</c> and autofill detection) and same-region
/// <c>/leagues-ledge/v2/rankedStats/puuid/...</c>. Strictly read-only.
/// </summary>
public sealed class SgpGsmClient
{
    public const string LeagueSessionTokenPath = "/lol-league-session/v1/league-session-token";

    private readonly Lock _tokenLock = new();
    private string? _cachedToken;

    /// <summary>Clears the cached <c>league-session</c> JWT so the next call re-reads from LCU.</summary>
    public void InvalidateToken()
    {
        lock (_tokenLock)
            _cachedToken = null;
    }

    /// <summary>
    /// Reads and caches the JWT from <c>GET /lol-league-session/v1/league-session-token</c>.
    /// Unquotes JSON string responses cleanly.
    /// </summary>
    public async Task<string?> GetLeagueSessionTokenAsync(LcuHttpClient lcu, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        lock (_tokenLock)
        {
            if (!string.IsNullOrWhiteSpace(_cachedToken))
                return _cachedToken;
        }

        try
        {
            string raw = await lcu.GetJsonNoRetryAsync(LeagueSessionTokenPath, BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            string? token = UnquoteToken(raw);
            if (!string.IsNullOrWhiteSpace(token))
            {
                lock (_tokenLock)
                    _cachedToken = token;
            }
            return token;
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

    public async Task<GsmMatchSnapshot?> GetGsmMatchByPuuidAsync(
        LcuHttpClient lcu,
        string sgpServerId,
        string puuid,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        string? url = BuildGsmByPuuidUrl(sgpServerId, puuid);
        if (url is null) return null;

        string? json = await SendWithLeagueSessionRetryAsync(lcu, url, ct).ConfigureAwait(false);
        return json is null ? null : ParseGsmSnapshot(json);
    }

    public async Task<GsmMatchSnapshot?> GetGsmMatchByGameIdAsync(
        LcuHttpClient lcu,
        string sgpServerId,
        long gameId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        string? url = BuildGsmByGameIdUrl(sgpServerId, gameId);
        if (url is null) return null;

        string? json = await SendWithLeagueSessionRetryAsync(lcu, url, ct).ConfigureAwait(false);
        return json is null ? null : ParseGsmSnapshot(json);
    }

    /// <summary>
    /// Queries same-region <c>leagues-ledge</c> ranked stats for <paramref name="puuid"/>.
    /// Note: Riot's <c>leagues-ledge</c> endpoint does not support cross-region lookups.
    /// </summary>
    public async Task<(RankQueueSummary? Solo, RankQueueSummary? Flex)?> GetLeaguesLedgeRankedAsync(
        LcuHttpClient lcu,
        string sgpServerId,
        string puuid,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        string? url = BuildLeaguesLedgeUrl(sgpServerId, puuid);
        if (url is null) return null;

        string? json = await SendWithLeagueSessionRetryAsync(lcu, url, ct).ConfigureAwait(false);
        return json is null ? null : ParseLeaguesLedge(json);
    }

    internal static string? BuildGsmByPuuidUrl(string sgpServerId, string puuid)
    {
        if (string.IsNullOrWhiteSpace(puuid)) return null;
        string sub = SgpCatalog.StripTencentPrefix(sgpServerId);
        string? host = SgpCatalog.GetHost(sub);
        if (host is null) return null;
        return $"https://{host}/gsm/v1/ledge/region/{Uri.EscapeDataString(sub)}/puuid/{Uri.EscapeDataString(puuid.Trim())}";
    }

    internal static string? BuildGsmByGameIdUrl(string sgpServerId, long gameId)
    {
        if (gameId <= 0) return null;
        string sub = SgpCatalog.StripTencentPrefix(sgpServerId);
        string? host = SgpCatalog.GetHost(sub);
        if (host is null) return null;
        return $"https://{host}/gsm/v1/ledge/region/{Uri.EscapeDataString(sub)}/gameId/{gameId}";
    }

    internal static string? BuildLeaguesLedgeUrl(string sgpServerId, string puuid)
    {
        if (string.IsNullOrWhiteSpace(puuid)) return null;
        string sub = SgpCatalog.StripTencentPrefix(sgpServerId);
        string? host = SgpCatalog.GetHost(sub);
        if (host is null) return null;
        return $"https://{host}/leagues-ledge/v2/rankedStats/puuid/{Uri.EscapeDataString(puuid.Trim())}";
    }

    private async Task<string?> SendWithLeagueSessionRetryAsync(LcuHttpClient lcu, string url, CancellationToken ct)
    {
        string? token = await GetLeagueSessionTokenAsync(lcu, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
            return null;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                return await lcu.GetBearerUrlAsync(url, token, BudgetKind.Remote, cancellationToken: ct)
                    .ConfigureAwait(false);
            }
            catch (LcuHttpException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                InvalidateToken();
                token = await GetLeagueSessionTokenAsync(lcu, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(token))
                    return null;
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

        return null;
    }

    // ---- Pure offline parsers (unit-testable with zero network) ----

    internal static string? UnquoteToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        if (trimmed.StartsWith('"'))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.String)
                    return NullIfBlank(doc.RootElement.GetString());
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return NullIfBlank(trimmed);
    }

    /// <summary>
    /// Parses either a <c>/gsm/v1/ledge/region/{sub}/puuid/{puuid}</c> response (<c>game.teamOne/teamTwo</c>)
    /// or a <c>/gsm/v1/ledge/region/{sub}/gameId/{gameId}</c> response (<c>teamPlayerParticipantStats</c>).
    /// </summary>
    internal static GsmMatchSnapshot? ParseGsmSnapshot(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            if (root.TryGetProperty("game", out JsonElement game) && game.ValueKind == JsonValueKind.Object)
                return ParseLiveGsmGame(root, game);

            if (root.TryGetProperty("teamPlayerParticipantStats", out JsonElement _) ||
                root.TryGetProperty("otherTeamPlayerParticipantStats", out JsonElement _))
            {
                return ParseByGameIdSnapshot(root);
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static (RankQueueSummary? Solo, RankQueueSummary? Flex)? ParseLeaguesLedge(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("queues", out JsonElement queues) ||
                queues.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            RankQueueSummary? solo = null;
            RankQueueSummary? flex = null;

            foreach (JsonElement q in queues.EnumerateArray())
            {
                if (q.ValueKind != JsonValueKind.Object) continue;
                string queueType = ReadString(q, "queueType");
                string tier = ReadString(q, "tier");
                if (tier.Length == 0 ||
                    string.Equals(tier, "NA", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(tier, "NONE", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(tier, "UNRANKED", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // leagues-ledge uses "rank" (e.g., "III"), whereas LCU uses "division".
                string division = ReadString(q, "rank");
                if (division.Length == 0) division = ReadString(q, "division");

                var summary = new RankQueueSummary(
                    queueType,
                    tier,
                    division,
                    ReadInt(q, "leaguePoints"),
                    ReadInt(q, "wins"),
                    ReadInt(q, "losses"));

                if (string.Equals(queueType, "RANKED_SOLO_5x5", StringComparison.OrdinalIgnoreCase))
                    solo = summary;
                else if (string.Equals(queueType, "RANKED_FLEX_SR", StringComparison.OrdinalIgnoreCase))
                    flex = summary;
            }

            return (solo, flex);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Parses LeagueAkari-format <c>selectedRole</c> (<c>current.assignmentReason.primary.secondary[.fill]</c>)
    /// and reports whether <c>assignmentReason == "AUTOFILL"</c>.
    /// </summary>
    internal static (string Current, bool IsAutofill) ParseSelectedRole(string? selectedRole)
    {
        if (string.IsNullOrWhiteSpace(selectedRole))
            return ("", false);

        string[] segments = selectedRole.Trim().Split('.');
        if (segments.Length is not (4 or 5))
            return ("", false);

        string current = segments[0].Trim();
        string reason = segments[1].Trim();
        bool isAutofill = string.Equals(reason, "AUTOFILL", StringComparison.OrdinalIgnoreCase);
        if (string.Equals(current, "NONE", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(current, "UNSELECTED", StringComparison.OrdinalIgnoreCase))
        {
            current = "";
        }

        return (current, isAutofill);
    }

    private static GsmMatchSnapshot? ParseLiveGsmGame(JsonElement root, JsonElement game)
    {
        long gameId = ReadLong(game, "id");
        int queueId = ReadInt(game, "gameQueueConfigId");
        int mapId = ReadInt(game, "mapId");

        if (root.TryGetProperty("playerCredentials", out JsonElement creds) && creds.ValueKind == JsonValueKind.Object)
        {
            if (gameId <= 0) gameId = ReadLong(creds, "gameId");
            if (queueId <= 0) queueId = ReadInt(creds, "queueId");
        }

        var spellsByPuuid = new Dictionary<string, (int Spell1, int Spell2)>(StringComparer.OrdinalIgnoreCase);
        if (game.TryGetProperty("playerChampionSelections", out JsonElement selections) &&
            selections.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement sel in selections.EnumerateArray())
            {
                if (sel.ValueKind != JsonValueKind.Object) continue;
                string puuid = ReadString(sel, "puuid");
                if (puuid.Length == 0 || IsEmptyPuuid(puuid)) continue;
                spellsByPuuid[puuid] = (ReadInt(sel, "spell1Id"), ReadInt(sel, "spell2Id"));
            }
        }

        var participants = new List<GsmParticipantInfo>(10);
        AppendLiveTeam(game, "teamOne", DomainConstants.TeamBlue, spellsByPuuid, participants);
        AppendLiveTeam(game, "teamTwo", DomainConstants.TeamRed, spellsByPuuid, participants);

        if (participants.Count == 0 && gameId <= 0)
            return null;

        return new GsmMatchSnapshot(gameId, queueId, mapId, participants, Source: "sgp-gsm");
    }

    private static void AppendLiveTeam(
        JsonElement game,
        string teamProperty,
        int teamId,
        Dictionary<string, (int Spell1, int Spell2)> spellsByPuuid,
        List<GsmParticipantInfo> target)
    {
        if (!game.TryGetProperty(teamProperty, out JsonElement team) || team.ValueKind != JsonValueKind.Array)
            return;

        foreach (JsonElement member in team.EnumerateArray())
        {
            if (member.ValueKind != JsonValueKind.Object) continue;
            string puuid = ReadString(member, "puuid");
            if (puuid.Length == 0 || IsEmptyPuuid(puuid)) continue;

            int rawTpid = ReadInt(member, "teamParticipantId");
            int? teamParticipantId = rawTpid > 0 ? rawTpid : null;
            string selectedRole = ReadString(member, "selectedRole");
            string selectedPos = ReadString(member, "selectedPosition");
            (string roleCurrent, bool isAutofill) = ParseSelectedRole(selectedRole);

            string assignedPos = !string.IsNullOrWhiteSpace(selectedPos) ? selectedPos : roleCurrent;
            spellsByPuuid.TryGetValue(puuid, out var spells);

            target.Add(new GsmParticipantInfo(
                Puuid: puuid,
                TeamId: teamId,
                ChampionId: ReadInt(member, "championId"),
                TeamParticipantId: teamParticipantId,
                SelectedRole: selectedRole,
                AssignedPosition: assignedPos,
                IsAutofill: isAutofill,
                Spell1Id: spells.Spell1,
                Spell2Id: spells.Spell2));
        }
    }

    private static GsmMatchSnapshot? ParseByGameIdSnapshot(JsonElement root)
    {
        long gameId = ReadLong(root, "gameId");
        int queueId = ReadInt(root, "queueId");
        int mapId = ReadInt(root, "mapId");

        var participants = new List<GsmParticipantInfo>(10);
        AppendGameIdTeam(root, "teamPlayerParticipantStats", DomainConstants.TeamBlue, participants);
        AppendGameIdTeam(root, "otherTeamPlayerParticipantStats", DomainConstants.TeamRed, participants);

        if (participants.Count == 0 && gameId <= 0)
            return null;

        return new GsmMatchSnapshot(gameId, queueId, mapId, participants, Source: "sgp-gsm");
    }

    private static void AppendGameIdTeam(
        JsonElement root,
        string propertyName,
        int defaultTeamId,
        List<GsmParticipantInfo> target)
    {
        if (!root.TryGetProperty(propertyName, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            return;

        foreach (JsonElement member in arr.EnumerateArray())
        {
            if (member.ValueKind != JsonValueKind.Object) continue;
            string puuid = ReadString(member, "puuid");
            if (puuid.Length == 0 || IsEmptyPuuid(puuid)) continue;

            int teamId = ReadInt(member, "teamId");
            if (teamId is not (DomainConstants.TeamBlue or DomainConstants.TeamRed))
                teamId = defaultTeamId;

            int rawTpid = ReadInt(member, "teamParticipantId");
            int? teamParticipantId = rawTpid > 0 ? rawTpid : null;

            string selectedRole = ReadString(member, "selectedRole");
            string selectedPos = ReadString(member, "selectedPosition");
            string detectedPos = ReadString(member, "detectedTeamPosition");
            (string roleCurrent, bool isAutofill) = ParseSelectedRole(selectedRole);

            string assignedPos = !string.IsNullOrWhiteSpace(selectedPos) ? selectedPos
                : !string.IsNullOrWhiteSpace(detectedPos) ? detectedPos
                : roleCurrent;

            target.Add(new GsmParticipantInfo(
                Puuid: puuid,
                TeamId: teamId,
                ChampionId: ReadInt(member, "championId"),
                TeamParticipantId: teamParticipantId,
                SelectedRole: selectedRole,
                AssignedPosition: assignedPos,
                IsAutofill: isAutofill,
                Spell1Id: ReadInt(member, "spell1Id"),
                Spell2Id: ReadInt(member, "spell2Id")));
        }
    }

    private static bool IsEmptyPuuid(string puuid) =>
        string.Equals(puuid, "00000000-0000-0000-0000-000000000000", StringComparison.Ordinal);

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? (prop.GetString() ?? "").Trim()
            : "";

    private static int ReadInt(JsonElement obj, string name)
    {
        long v = ReadLong(obj, name);
        return v is >= int.MinValue and <= int.MaxValue ? (int)v : 0;
    }

    private static long ReadLong(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement prop)) return 0;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long n)) return n;
        if (prop.ValueKind == JsonValueKind.String &&
            long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long p))
            return p;
        return 0;
    }
}
