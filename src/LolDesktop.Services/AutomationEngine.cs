using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Tools;
using LolDesktop.Lcu;

namespace LolDesktop.Services;

/// <summary>
/// Stateful automation coordinator covering ReadyCheck dual-route auto-accept,
/// ChampSelect pick/ban strategies, and ARAM bench priority swaps.
/// Strictly respects <see cref="AutomationConfig.AdvisoryMode"/> (zero writes).
/// </summary>
public sealed class AutomationEngine
{
    public const int MinShowAndLockDelayMs = 250;
    public const int ReadyCheckConfirmRetryWindowMs = 300;
    public const int AramSwapCooldownMs = 3000;
    public const int AramTradeCooldownMs = 2000;

    private static readonly string[] ReadyCheckRoutes =
    [
        "/lol-matchmaking/v1/ready-check",
        "/lol-lobby-team-builder/v1/ready-check"
    ];

    private readonly Lock _gate = new();
    private long _readyCheckSeenMs;
    private long _lastAcceptAttemptMs;
    private readonly Dictionary<int, long> _actionHoverMs = [];
    private readonly Dictionary<int, long> _benchFirstSeenMs = [];
    private long _lastAramSwapMs;
    private long _lastAramTradeMs;

    public async Task<IReadOnlyList<AutomationActionResult>> TickAsync(
        AutomationConfig config,
        string? phase,
        LcuHttpClient http,
        CancellationToken ct = default,
        IReadOnlyDictionary<int, double>? aramWinRates = null)
    {
        var results = new List<AutomationActionResult>();
        if (!config.Enabled || !http.HasCredentials)
            return results;

        if (config.AutoAccept && string.Equals(phase, "ReadyCheck", StringComparison.OrdinalIgnoreCase))
        {
            AutomationActionResult? acc = await HandleReadyCheckAsync(config, http, ct).ConfigureAwait(false);
            if (acc is not null) results.Add(acc);
        }
        else
        {
            lock (_gate)
            {
                _readyCheckSeenMs = 0;
                _lastAcceptAttemptMs = 0;
            }
        }

        if ((config.AutoPick || config.AutoBan || config.AramGrab || config.AramAutoTrade) &&
            string.Equals(phase, "ChampSelect", StringComparison.OrdinalIgnoreCase))
        {
            await HandleChampSelectAsync(config, http, results, aramWinRates, ct).ConfigureAwait(false);
        }
        else
        {
            lock (_gate)
            {
                _actionHoverMs.Clear();
                _benchFirstSeenMs.Clear();
            }
        }

        return results;
    }

    private async Task<AutomationActionResult?> HandleReadyCheckAsync(
        AutomationConfig config,
        LcuHttpClient http,
        CancellationToken ct)
    {
        string? activeRoute = null;
        string state = "";
        string playerResponse = "";

        foreach (string route in ReadyCheckRoutes)
        {
            try
            {
                string json = await http.GetJsonAsync(route, BudgetKind.Action, cancellationToken: ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                string s = GetString(root, "state");
                if (string.Equals(s, "InProgress", StringComparison.OrdinalIgnoreCase))
                {
                    activeRoute = route;
                    state = s;
                    playerResponse = GetString(root, "playerResponse");
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }

        if (activeRoute is null || !string.Equals(state, "InProgress", StringComparison.OrdinalIgnoreCase))
            return null;

        if (string.Equals(playerResponse, "Accepted", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(playerResponse, "Declined", StringComparison.OrdinalIgnoreCase))
            return null;

        int delaySec = Math.Clamp(config.AutoAcceptDelaySeconds, 0, 5);
        long nowMs = Environment.TickCount64;

        lock (_gate)
        {
            if (_readyCheckSeenMs == 0) _readyCheckSeenMs = nowMs;
            if (nowMs - _readyCheckSeenMs < delaySec * 1000L)
                return new AutomationActionResult("ready-check", 0, 0, false, $"等待自动接受延迟 ({delaySec}s)");
        }

        if (config.AdvisoryMode)
            return new AutomationActionResult("ready-check", 0, 0, false, "建议模式：检测到准备确认（未自动接受）");

        lock (_gate)
        {
            if (_lastAcceptAttemptMs > 0 && nowMs - _lastAcceptAttemptMs < ReadyCheckConfirmRetryWindowMs)
                return new AutomationActionResult("ready-check", 0, 0, false, "等待接受确认窗口");
            _lastAcceptAttemptMs = nowMs;
        }

        bool accepted = await TryAcceptRouteAsync(http, activeRoute + "/accept", ct).ConfigureAwait(false);
        return accepted
            ? new AutomationActionResult("ready-check", 0, 0, true, $"已自动接受对局 ({activeRoute})")
            : new AutomationActionResult("ready-check", 0, 0, false, "自动接受请求失败，稍后重试");
    }

    private static async Task<bool> TryAcceptRouteAsync(LcuHttpClient http, string acceptPath, CancellationToken ct)
    {
        // First send explicit JSON null body; fall back to empty body if rejected.
        try
        {
            await http.PostJsonAsync(acceptPath, "null", BudgetKind.Action, cancellationToken: ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            try
            {
                await http.PostJsonAsync(acceptPath, null, BudgetKind.Action, cancellationToken: ct).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }
    }

    private async Task HandleChampSelectAsync(
        AutomationConfig config,
        LcuHttpClient http,
        List<AutomationActionResult> results,
        IReadOnlyDictionary<int, double>? aramWinRates,
        CancellationToken ct)
    {
        string sessionJson;
        try
        {
            sessionJson = await http.GetJsonAsync("/lol-champ-select/v1/session", BudgetKind.Action, cancellationToken: ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return;
        }

        using var doc = JsonDocument.Parse(sessionJson);
        JsonElement session = doc.RootElement;
        if (session.ValueKind != JsonValueKind.Object) return;

        int localCellId = (int)GetInt64(session, "localPlayerCellId");
        var unavailable = CollectUnavailableChampions(session);
        int currentChampId = ReadLocalTeamChampion(session, localCellId);

        if (config.AutoPick || config.AutoBan)
        {
            var activeAction = FindLocalActiveAction(session, localCellId);
            if (activeAction is { } act)
            {
                if (act.Type == "pick" && config.AutoPick && config.PickChampionIds.Count > 0)
                {
                    HashSet<int> pickable = await TryGetIdSetAsync(http, "/lol-champ-select/v1/pickable-champion-ids", ct).ConfigureAwait(false);
                    int target = PickFirstAvailable(config.PickChampionIds, unavailable, pickable, act.ChampionId);
                    if (target > 0)
                    {
                        var r = await ExecutePickAsync(config, http, act.Id, act.ChampionId, target, ct).ConfigureAwait(false);
                        results.Add(r);
                    }
                }
                else if (act.Type == "ban" && config.AutoBan && config.BanChampionIds.Count > 0)
                {
                    HashSet<int> bannable = await TryGetIdSetAsync(http, "/lol-champ-select/v1/bannable-champion-ids", ct).ConfigureAwait(false);
                    int target = PickFirstAvailable(config.BanChampionIds, unavailable, bannable, act.ChampionId);
                    if (target > 0)
                    {
                        var r = await ExecuteBanAsync(config, http, act.Id, target, ct).ConfigureAwait(false);
                        results.Add(r);
                    }
                }
            }
        }

        if (config.AramGrab && config.AramChampionIds.Count > 0 && GetBool(session, "benchEnabled"))
        {
            AutomationActionResult? swap = await HandleAramBenchAsync(config, session, currentChampId, http, ct).ConfigureAwait(false);
            if (swap is not null) results.Add(swap);
        }

        if (config.Enabled && !config.AdvisoryMode && config.AramAutoTrade && GetBool(session, "benchEnabled"))
        {
            AutomationActionResult? trade = await HandleAramTradeAsync(config, session, localCellId, currentChampId, aramWinRates, http, ct)
                .ConfigureAwait(false);
            if (trade is not null) results.Add(trade);
        }
    }

    private async Task<AutomationActionResult?> HandleAramTradeAsync(
        AutomationConfig config,
        JsonElement session,
        int localCellId,
        int currentChampId,
        IReadOnlyDictionary<int, double>? aramWinRates,
        LcuHttpClient http,
        CancellationToken ct)
    {
        if (!config.Enabled || config.AdvisoryMode || !config.AramAutoTrade || currentChampId <= 0)
            return null;

        long tradeId = 0;
        int offeredChampId = 0;

        // First query ongoing-trade (includes exact requesterChampionId and initiatedByLocalPlayer).
        try
        {
            string ongoingJson = await http.GetJsonAsync("/lol-champ-select/v1/ongoing-trade", BudgetKind.Action, cancellationToken: ct)
                .ConfigureAwait(false);
            using var ongoingDoc = JsonDocument.Parse(ongoingJson);
            JsonElement ongoing = ongoingDoc.RootElement;
            if (ongoing.ValueKind == JsonValueKind.Object &&
                string.Equals(GetString(ongoing, "state"), "RECEIVED", StringComparison.OrdinalIgnoreCase) &&
                !GetBool(ongoing, "initiatedByLocalPlayer"))
            {
                tradeId = GetInt64(ongoing, "id");
                offeredChampId = (int)GetInt64(ongoing, "requesterChampionId");
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        // Fallback: inspect session.trades when ongoing-trade endpoint is empty or unavailable.
        if ((tradeId <= 0 || offeredChampId <= 0) &&
            session.TryGetProperty("trades", out JsonElement tradesEl) &&
            tradesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement t in tradesEl.EnumerateArray())
            {
                if (t.ValueKind != JsonValueKind.Object) continue;
                if (!string.Equals(GetString(t, "state"), "RECEIVED", StringComparison.OrdinalIgnoreCase))
                    continue;
                int cellId = (int)GetInt64(t, "cellId");
                if (cellId == localCellId) continue;
                long candidateId = GetInt64(t, "id");
                int champForCell = ReadTeamChampionByCellId(session, cellId);
                if (candidateId > 0 && champForCell > 0)
                {
                    tradeId = candidateId;
                    offeredChampId = champForCell;
                    break;
                }
            }
        }

        if (tradeId <= 0 || offeredChampId <= 0)
            return null;

        AramTradeDecision decision = InhouseBalancer.EvaluateAramTrade(
            currentChampId, offeredChampId, config.AramChampionIds, aramWinRates);
        if (decision.Action is not ("accept" or "decline"))
            return null;

        long nowMs = Environment.TickCount64;
        lock (_gate)
        {
            if (_lastAramTradeMs > 0 && nowMs - _lastAramTradeMs < AramTradeCooldownMs)
                return null;
            _lastAramTradeMs = nowMs;
        }

        bool accept = string.Equals(decision.Action, "accept", StringComparison.Ordinal);
        ClientActionResult outcome = await LcuLootAndLobbyClient.RespondAramTradeAsync(http, tradeId, accept, ct)
            .ConfigureAwait(false);
        return new AutomationActionResult(
            "aram-trade",
            (int)Math.Clamp(tradeId, 0, int.MaxValue),
            offeredChampId,
            outcome.Ok,
            outcome.Ok ? $"{(accept ? "已自动接受" : "已自动拒绝")}交换：{decision.Reason}" : outcome.Message);
    }

    private static int ReadTeamChampionByCellId(JsonElement session, int cellId)
    {
        if (!session.TryGetProperty("myTeam", out JsonElement myTeam) || myTeam.ValueKind != JsonValueKind.Array)
            return 0;
        foreach (JsonElement m in myTeam.EnumerateArray())
        {
            if (m.ValueKind == JsonValueKind.Object && (int)GetInt64(m, "cellId") == cellId)
                return (int)GetInt64(m, "championId");
        }
        return 0;
    }

    private async Task<AutomationActionResult> ExecutePickAsync(
        AutomationConfig config,
        LcuHttpClient http,
        int actionId,
        int currentChampionId,
        int targetChampionId,
        CancellationToken ct)
    {
        if (config.AdvisoryMode)
            return new AutomationActionResult("pick", actionId, targetChampionId, false, "建议模式：推荐预选/锁定该英雄（未写入）");

        string strategy = AppConfigDefaults.ValidPickStrategies.Contains(config.AutoPickStrategy)
            ? config.AutoPickStrategy
            : "show-and-lock-in";
        string path = $"/lol-champ-select/v1/session/actions/{actionId}";
        long nowMs = Environment.TickCount64;

        // Always hover intent first when currentChampionId != targetChampionId.
        if (currentChampionId != targetChampionId)
        {
            string hoverBody = $"{{\"championId\":{targetChampionId},\"completed\":false}}";
            try
            {
                await http.PatchJsonAsync(path, hoverBody, BudgetKind.Action, cancellationToken: ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return new AutomationActionResult("pick", actionId, targetChampionId, false, "预选英雄请求失败");
            }

            lock (_gate) _actionHoverMs[actionId] = nowMs;

            if (strategy == "just-show")
                return new AutomationActionResult("pick", actionId, targetChampionId, true, "已预选目标英雄（仅预选模式）");

            // Re-verify currentChampionId == targetChampionId before lock-in.
            int verified = await ReadActionChampionIdAsync(http, actionId, ct).ConfigureAwait(false);
            if (verified != targetChampionId)
                return new AutomationActionResult("pick", actionId, targetChampionId, false, "预选校验未匹配目标英雄，暂不锁定");
        }
        else if (strategy == "just-show")
        {
            return new AutomationActionResult("pick", actionId, targetChampionId, false, "目标英雄已处于预选状态");
        }

        if (strategy == "show-and-lock-in")
        {
            int delayMs = Math.Max(MinShowAndLockDelayMs, Math.Clamp(config.AutoPickDelaySeconds, 0, 10) * 1000);
            long hoveredAt;
            lock (_gate)
            {
                if (!_actionHoverMs.TryGetValue(actionId, out hoveredAt))
                {
                    hoveredAt = nowMs;
                    _actionHoverMs[actionId] = hoveredAt;
                }
            }
            if (nowMs - hoveredAt < delayMs)
                return new AutomationActionResult("pick", actionId, targetChampionId, false, $"已预选，等待锁定延迟 ({delayMs}ms)");
        }

        string lockBody = $"{{\"championId\":{targetChampionId},\"completed\":true}}";
        try
        {
            await http.PatchJsonAsync(path, lockBody, BudgetKind.Action, cancellationToken: ct).ConfigureAwait(false);
            return new AutomationActionResult("pick", actionId, targetChampionId, true, "已自动锁定目标英雄");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new AutomationActionResult("pick", actionId, targetChampionId, false, "锁定英雄请求失败");
        }
    }

    private static async Task<AutomationActionResult> ExecuteBanAsync(
        AutomationConfig config,
        LcuHttpClient http,
        int actionId,
        int targetChampionId,
        CancellationToken ct)
    {
        if (config.AdvisoryMode)
            return new AutomationActionResult("ban", actionId, targetChampionId, false, "建议模式：推荐禁用该英雄（未写入）");

        string path = $"/lol-champ-select/v1/session/actions/{actionId}";
        string body = $"{{\"championId\":{targetChampionId},\"completed\":true}}";
        try
        {
            await http.PatchJsonAsync(path, body, BudgetKind.Action, cancellationToken: ct).ConfigureAwait(false);
            return new AutomationActionResult("ban", actionId, targetChampionId, true, "已自动禁用目标英雄");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new AutomationActionResult("ban", actionId, targetChampionId, false, "禁用英雄请求失败");
        }
    }

    private async Task<AutomationActionResult?> HandleAramBenchAsync(
        AutomationConfig config,
        JsonElement session,
        int currentChampId,
        LcuHttpClient http,
        CancellationToken ct)
    {
        if (!session.TryGetProperty("benchChampions", out JsonElement benchEl) || benchEl.ValueKind != JsonValueKind.Array)
            return null;

        var benchIds = new HashSet<int>();
        foreach (JsonElement b in benchEl.EnumerateArray())
        {
            if (b.ValueKind == JsonValueKind.Object)
            {
                int cid = (int)GetInt64(b, "championId");
                if (cid > 0) benchIds.Add(cid);
            }
        }

        if (benchIds.Count == 0)
        {
            lock (_gate) _benchFirstSeenMs.Clear();
            return null;
        }

        HashSet<int> pickable = await TryGetIdSetAsync(http, "/lol-champ-select/v1/pickable-champion-ids", ct).ConfigureAwait(false);

        int currentRank = int.MaxValue;
        for (int i = 0; i < config.AramChampionIds.Count; i++)
        {
            if (config.AramChampionIds[i] == currentChampId)
            {
                currentRank = i;
                break;
            }
        }

        int targetId = 0;
        for (int i = 0; i < config.AramChampionIds.Count && i < currentRank; i++)
        {
            int candidate = config.AramChampionIds[i];
            if (!benchIds.Contains(candidate)) continue;
            if (pickable.Count > 0 && !pickable.Contains(candidate)) continue;
            targetId = candidate;
            break;
        }

        if (targetId <= 0) return null;

        long nowMs = Environment.TickCount64;
        int delayMs = Math.Clamp(config.AramSwapDelaySeconds, 0, 30) * 1000;
        lock (_gate)
        {
            foreach (int stale in _benchFirstSeenMs.Keys.Where(id => !benchIds.Contains(id)).ToList())
                _benchFirstSeenMs.Remove(stale);

            if (!_benchFirstSeenMs.TryGetValue(targetId, out long firstSeen))
            {
                firstSeen = nowMs;
                _benchFirstSeenMs[targetId] = firstSeen;
            }

            if (nowMs - firstSeen < delayMs)
                return new AutomationActionResult("aram-swap", 0, targetId, false, $"等待大乱斗抢人延迟 ({config.AramSwapDelaySeconds}s)");

            if (_lastAramSwapMs > 0 && nowMs - _lastAramSwapMs < AramSwapCooldownMs)
                return new AutomationActionResult("aram-swap", 0, targetId, false, "大乱斗交换冷却中 (3s)");
        }

        if (config.AdvisoryMode)
            return new AutomationActionResult("aram-swap", 0, targetId, false, "建议模式：候选席有更高优先级英雄（未交换）");

        lock (_gate) _lastAramSwapMs = nowMs;

        try
        {
            await http.PostJsonAsync($"/lol-champ-select/v1/session/bench/swap/{targetId}", null, BudgetKind.Action, cancellationToken: ct)
                .ConfigureAwait(false);
            return new AutomationActionResult("aram-swap", 0, targetId, true, "已从候选席交换更高优先级英雄");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new AutomationActionResult("aram-swap", 0, targetId, false, "大乱斗交换请求失败");
        }
    }

    private static async Task<int> ReadActionChampionIdAsync(LcuHttpClient http, int actionId, CancellationToken ct)
    {
        try
        {
            string json = await http.GetJsonAsync("/lol-champ-select/v1/session", BudgetKind.Action, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("actions", out JsonElement groups) || groups.ValueKind != JsonValueKind.Array)
                return 0;
            foreach (JsonElement grp in groups.EnumerateArray())
            {
                if (grp.ValueKind != JsonValueKind.Array) continue;
                foreach (JsonElement act in grp.EnumerateArray())
                {
                    if (act.ValueKind == JsonValueKind.Object && (int)GetInt64(act, "id") == actionId)
                        return (int)GetInt64(act, "championId");
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }
        return 0;
    }

    private static async Task<HashSet<int>> TryGetIdSetAsync(LcuHttpClient http, string path, CancellationToken ct)
    {
        var set = new HashSet<int>();
        try
        {
            string json = await http.GetJsonAsync(path, BudgetKind.Action, cancellationToken: ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement el in doc.RootElement.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int id) && id > 0)
                        set.Add(id);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }
        return set;
    }

    private static (int Id, string Type, int ChampionId)? FindLocalActiveAction(JsonElement session, int localCellId)
    {
        if (!session.TryGetProperty("actions", out JsonElement groups) || groups.ValueKind != JsonValueKind.Array)
            return null;

        foreach (JsonElement grp in groups.EnumerateArray())
        {
            if (grp.ValueKind != JsonValueKind.Array) continue;
            foreach (JsonElement act in grp.EnumerateArray())
            {
                if (act.ValueKind != JsonValueKind.Object) continue;
                if ((int)GetInt64(act, "actorCellId") != localCellId) continue;
                if (!GetBool(act, "isInProgress") || GetBool(act, "completed")) continue;

                return ((int)GetInt64(act, "id"), GetString(act, "type").ToLowerInvariant(), (int)GetInt64(act, "championId"));
            }
        }
        return null;
    }

    private static HashSet<int> CollectUnavailableChampions(JsonElement session)
    {
        var set = new HashSet<int>();
        if (session.TryGetProperty("actions", out JsonElement groups) && groups.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement grp in groups.EnumerateArray())
            {
                if (grp.ValueKind != JsonValueKind.Array) continue;
                foreach (JsonElement act in grp.EnumerateArray())
                {
                    if (act.ValueKind == JsonValueKind.Object && GetBool(act, "completed"))
                    {
                        int cid = (int)GetInt64(act, "championId");
                        if (cid > 0) set.Add(cid);
                    }
                }
            }
        }

        if (session.TryGetProperty("myTeam", out JsonElement myTeam) && myTeam.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement m in myTeam.EnumerateArray())
            {
                int cid = (int)GetInt64(m, "championId");
                if (cid > 0) set.Add(cid);
            }
        }

        return set;
    }

    private static int ReadLocalTeamChampion(JsonElement session, int localCellId)
    {
        if (!session.TryGetProperty("myTeam", out JsonElement myTeam) || myTeam.ValueKind != JsonValueKind.Array)
            return 0;
        foreach (JsonElement m in myTeam.EnumerateArray())
        {
            if (m.ValueKind == JsonValueKind.Object && (int)GetInt64(m, "cellId") == localCellId)
                return (int)GetInt64(m, "championId");
        }
        return 0;
    }

    private static int PickFirstAvailable(
        IReadOnlyList<int> priority,
        HashSet<int> unavailable,
        HashSet<int> allowed,
        int currentActionChamp)
    {
        foreach (int id in priority)
        {
            if (id <= 0) continue;
            if (id != currentActionChamp && unavailable.Contains(id)) continue;
            if (allowed.Count > 0 && !allowed.Contains(id)) continue;
            return id;
        }
        return 0;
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
}
