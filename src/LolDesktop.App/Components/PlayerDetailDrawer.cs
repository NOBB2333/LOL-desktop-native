using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Encounters;
using LolDesktop.Core.Logic.Live;
using LolDesktop.Core.Logic.Matches;
using LolDesktop.Core.Logic.Tags;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

public sealed partial class PlayerDetailDrawer : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public PlayerProfile? Player { get; set; }
    public PlayerTagSettings TagSettings { get; set; } = null!;
    public IReadOnlyList<string> Notes { get; set; } = [];
    public JunglePathMap? JungleMap { get; set; }
    public bool IsDark { get; set; }
    public IReadOnlyList<PlayerProfile>? LobbyPlayers { get; set; }
    public IReadOnlyList<PlayerProfile>? AllyPlayers { get; set; }
    public IReadOnlyList<PlayerProfile>? EnemyPlayers { get; set; }
    public long? InitialMatchId { get; set; }
    public string? FocusSection { get; set; }
    public bool SuppressEncounters { get; set; }
    public Action? OnClose { get; set; }
    public Action<string>? OnSearchPlayer { get; set; }
    public Action<string, IReadOnlyList<string>>? OnSaveNotes { get; set; }
    public Action<PlayerProfile>? OnSwitchPlayer { get; set; }

    protected override bool PropsEqual(Component other) => other is PlayerDetailDrawer o
        && ReferenceEquals(Player, o.Player)
        && string.Equals(Player?.EffectiveRosterKey, o.Player?.EffectiveRosterKey, StringComparison.OrdinalIgnoreCase)
        && ReferenceEquals(JungleMap, o.JungleMap)
        && ReferenceEquals(LobbyPlayers, o.LobbyPlayers)
        && ReferenceEquals(AllyPlayers, o.AllyPlayers)
        && ReferenceEquals(EnemyPlayers, o.EnemyPlayers)
        && InitialMatchId == o.InitialMatchId
        && string.Equals(FocusSection, o.FocusSection, StringComparison.Ordinal)
        && SuppressEncounters == o.SuppressEncounters
        && IsDark == o.IsDark
        && Notes.Count == o.Notes.Count;

    protected override void AdoptProps(Component other)
    {
        var o = (PlayerDetailDrawer)other;
        bool playerChanged = !string.Equals(o.Player?.EffectiveRosterKey, Player?.EffectiveRosterKey, StringComparison.OrdinalIgnoreCase);
        bool suppressChanged = o.SuppressEncounters != SuppressEncounters;
        Backend = o.Backend;
        Player = o.Player;
        TagSettings = o.TagSettings;
        Notes = o.Notes;
        JungleMap = o.JungleMap;
        IsDark = o.IsDark;
        LobbyPlayers = o.LobbyPlayers;
        AllyPlayers = o.AllyPlayers;
        EnemyPlayers = o.EnemyPlayers;
        InitialMatchId = o.InitialMatchId;
        FocusSection = o.FocusSection;
        SuppressEncounters = o.SuppressEncounters;
        OnClose = o.OnClose;
        OnSearchPlayer = o.OnSearchPlayer;
        OnSaveNotes = o.OnSaveNotes;
        OnSwitchPlayer = o.OnSwitchPlayer;
        if (playerChanged && o.Player is not null)
        {
            ResetForPlayer(o.Player, o.Notes);
            TriggerPlayerDataLoad(o.Player);
        }
        else if (suppressChanged && !o.SuppressEncounters && o.Player is { IsBot: false } sp && !string.IsNullOrWhiteSpace(sp.Puuid))
        {
            LoadEncounters(sp.EffectiveRosterKey, sp.Puuid);
        }
    }

    private const int PageSize = 10;
    private const int MaxLoadedGames = 50;

    private readonly State<bool> _wide = new(false);
    private readonly State<string> _noteDraft = new("");
    private readonly State<IReadOnlyList<MatchSummary>> _matches = new([]);
    private readonly State<int> _page = new(0);
    private readonly State<bool> _hasMore = new(true);
    private readonly State<bool> _loadingMatches = new(false);
    private readonly State<IReadOnlyList<EncounterRecord>> _encounters = new([]);
    private readonly State<bool> _loadingEncounters = new(false);
    private readonly State<bool> _showEncountersModal = new(false);
    private readonly State<EncounterRecord?> _selectedEncounter = new((EncounterRecord?)null);
    private string _loadedForRosterKey = "";
    private bool _mounted;

    protected override void OnMount()
    {
        _mounted = true;
        if (Player is { } p)
        {
            ResetForPlayer(p, Notes);
            TriggerPlayerDataLoad(p);
        }
    }

    protected override void OnUnmount() => _mounted = false;

    private void ResetForPlayer(PlayerProfile p, IReadOnlyList<string> notes)
    {
        _noteDraft.Value = string.Join("\n", notes);
        _matches.Value = p.RecentMatches.Select(rm => ToMatchSummary(rm, p.DataStatus)).ToList();
        _page.Value = 0;
        _hasMore.Value = !string.IsNullOrWhiteSpace(p.Puuid) && !p.IsBot;
        _encounters.Value = [];
        _showEncountersModal.Value = false;
        _selectedEncounter.Value = null;
        _loadedForRosterKey = "";
    }

    private void TriggerPlayerDataLoad(PlayerProfile p)
    {
        string rKey = p.EffectiveRosterKey;
        if (string.IsNullOrWhiteSpace(p.Puuid) || p.IsBot || _loadedForRosterKey == rKey) return;
        _loadedForRosterKey = rKey;
        LoadMoreMatches(rKey, p.Puuid, reset: true);
        if (!SuppressEncounters) LoadEncounters(rKey, p.Puuid);
    }

    private void LoadMoreMatches(string rosterKey, string puuid, bool reset)
    {
        if (_loadingMatches.Peek()) return;
        int currentCount = reset ? 0 : _matches.Peek().Count;
        if (!reset && currentCount >= MaxLoadedGames)
        {
            _hasMore.Value = false;
            return;
        }
        int nextPage = reset ? 1 : _page.Peek() + 1;
        _loadingMatches.Value = true;
        ILolBackend backend = Backend;

        _ = Task.Run(async () =>
        {
            MatchHistoryPage? res = null;
            try
            {
                res = await backend.GetMatchHistoryAsync(puuid, nextPage, PageSize).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                UiDispatcher.Post(() =>
                {
                    if (!_mounted || !string.Equals(Player?.EffectiveRosterKey, rosterKey, StringComparison.OrdinalIgnoreCase)) return;
                    if (res is { Matches.Count: > 0 })
                    {
                        var existing = reset ? [] : _matches.Peek().ToList();
                        var seen = existing.Select(m => m.GameId).ToHashSet();
                        foreach (MatchSummary m in res.Matches)
                        {
                            if (existing.Count >= MaxLoadedGames) break;
                            if (seen.Add(m.GameId)) existing.Add(m);
                        }
                        _matches.Value = existing;
                        _page.Value = nextPage;
                        _hasMore.Value = res.HasMore && existing.Count < MaxLoadedGames;
                    }
                    else
                    {
                        _hasMore.Value = false;
                    }
                    _loadingMatches.Value = false;
                });
            }
        });
    }

    private void LoadEncounters(string rosterKey, string puuid)
    {
        if (_loadingEncounters.Peek()) return;
        _loadingEncounters.Value = true;
        ILolBackend backend = Backend;

        _ = Task.Run(async () =>
        {
            IReadOnlyList<EncounterRecord> enc = [];
            try
            {
                enc = await backend.GetEncountersAsync(puuid, limitGames: 40).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                UiDispatcher.Post(() =>
                {
                    if (!_mounted || !string.Equals(Player?.EffectiveRosterKey, rosterKey, StringComparison.OrdinalIgnoreCase)) return;
                    _encounters.Value = enc;
                    _loadingEncounters.Value = false;
                });
            }
        });
    }

    private static MatchSummary ToMatchSummary(RecentMatch rm, DataStatus ds)
    {
        string result = rm.Win ? "胜利" : "失败";
        return new MatchSummary(
            rm.GameId,
            rm.ChampionId,
            rm.ChampionName,
            rm.Position,
            rm.QueueId ?? 0,
            rm.QueueName,
            result,
            FormatUtils.KdaRatioText(rm.Kills, rm.Deaths, rm.Assists),
            rm.Kills,
            rm.Deaths,
            rm.Assists,
            rm.DurationMinutes,
            rm.Items,
            rm.SummonerSpells,
            rm.Runes,
            rm.DamageDealt,
            rm.DamageTaken,
            rm.DamageTakenShare ?? 0,
            rm.Heal,
            rm.GoldEarned,
            rm.Cs,
            TowerDamage: 0,
            TurretKills: 0,
            TowerLeader: false,
            rm.DamageShare,
            rm.KillParticipation,
            rm.Performance,
            rm.Mvp,
            rm.TeamKills,
            Participants: [],
            Bans: [],
            BanDetails: null,
            rm.PlayedAt,
            ds,
            IsUnfinished: rm.DurationMinutes <= 0);
    }

    private static string FormatSharedGameIds(IReadOnlyList<long> gameIds)
    {
        const int maxShow = 8;
        string shown = string.Join("、", gameIds.Take(maxShow).Select(id => $"#{id}"));
        return gameIds.Count > maxShow ? $"{shown} 等共 {gameIds.Count} 场" : shown;
    }

    protected override Node Build()
    {
        if (Player is not { } p) return new Div();

        var facts = PlayerTagEngine.ComputeFacts(p);
        var loadedMatches = _matches.Value;
        bool isJungleFocus = string.Equals(FocusSection, "jungle", StringComparison.OrdinalIgnoreCase);
        bool isNotesFocus = string.Equals(FocusSection, "notes", StringComparison.OrdinalIgnoreCase);
        bool isMatchesFocus = string.Equals(FocusSection, "matches", StringComparison.OrdinalIgnoreCase);
        bool isEncountersFocus = string.Equals(FocusSection, "encounters", StringComparison.OrdinalIgnoreCase);
        var normalizedEnc = LiveClassicBoard.NormalizePlayerEncounters(_encounters.Value);
        string? tagRelationLabel = !SuppressEncounters && normalizedEnc.Count > 0
            ? LiveClassicBoard.FormatRelationLabel(normalizedEnc)
            : null;

        IReadOnlyList<PlayerProfile> swAllies;
        IReadOnlyList<PlayerProfile> swEnemies;
        if (AllyPlayers is not null || EnemyPlayers is not null)
        {
            swAllies = AllyPlayers ?? [];
            swEnemies = EnemyPlayers ?? [];
        }
        else if (LobbyPlayers is { Count: > 1 } lobbyList)
        {
            // PlayerProfile carries no absolute Team field; fall back to Take(5) / Skip(5) split
            swAllies = lobbyList.Take(5).ToList();
            swEnemies = lobbyList.Skip(5).ToList();
        }
        else
        {
            swAllies = [];
            swEnemies = [];
        }

        var body = new List<Node>();

        // 1. Two-row 5v5 TenPlayerSwitcher
        if (swAllies.Count + swEnemies.Count > 1)
        {
            body.Add(new TenPlayerSwitcher
            {
                Key = "dr-ten-sw",
                Backend = Backend,
                AllyPlayers = swAllies,
                EnemyPlayers = swEnemies,
                ActiveRosterKey = p.EffectiveRosterKey,
                OnSelect = OnSwitchPlayer
            });
        }

        // 2. Premade group info + TeamUpEvidence shared game IDs
        var evidenceRoster = swAllies.Count + swEnemies.Count > 1
            ? swAllies.Concat(swEnemies).ToList()
            : LobbyPlayers is { Count: > 1 } lpAll ? lpAll : [p];
        var myEvidence = TeamUpEvidence.ComputeFromProfiles(evidenceRoster)
            .Where(g => !string.IsNullOrWhiteSpace(p.Puuid) && g.Puuids.Contains(p.Puuid, StringComparer.OrdinalIgnoreCase))
            .ToList();

        bool hasPremadeMeta = !string.IsNullOrWhiteSpace(p.PremadeGroup) || p.PremadeWith.Count > 0 || p.IsPremade == true;
        if (hasPremadeMeta || myEvidence.Count > 0)
        {
            string grpTitle = !string.IsNullOrWhiteSpace(p.PremadeGroup) ? $"组排小队 {p.PremadeGroup}" : "组排成员";
            string mates = p.PremadeWith.Count > 0
                ? $"同组：{string.Join("、", p.PremadeWith)}"
                : hasPremadeMeta ? "客户端识别到组队关系" : "近战重合识别到组队关系";
            string positions = p.PremadePositions.Count > 0
                ? $"常排分路：{string.Join(" / ", p.PremadePositions.Select(FormatUtils.PositionLabel))}"
                : "";

            var premadeChildren = new List<Node>
            {
                new Div
                {
                    Class = "lol-row-between flex-wrap",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-tight",
                            Children =
                            [
                                new Div { Class = "lol-tag lol-tag-info", Children = [new Text(grpTitle)] },
                                new Text(mates) { Class = "lol-caption" }
                            ]
                        },
                        !string.IsNullOrEmpty(positions) ? new Text(positions) { Class = "lol-caption" } : new Div()
                    ]
                }
            };

            foreach (TeamUpEvidenceGroup evGrp in myEvidence)
            {
                premadeChildren.Add(new Text($"共同对局证据（≥{evGrp.MinSharedGames} 场）：{FormatSharedGameIds(evGrp.SharedGameIds)}")
                {
                    Key = $"dr-ev-{evGrp.GroupIndex}",
                    Class = "lol-caption lol-mono"
                });
            }

            body.Add(new Div
            {
                Class = "lol-panel-muted py-1.5 px-2.5 gap-1",
                Children = new NodeList(premadeChildren)
            });
        }

        // 3. KPI Overview
        double confPct = p.Score.Confidence <= 1.0 ? p.Score.Confidence * 100.0 : p.Score.Confidence;
        confPct = double.IsFinite(confPct) ? Math.Clamp(confPct, 0, 100) : 0;
        body.Add(new Div
        {
            Class = "lol-kpi-grid-4",
            Children =
            [
                new Div { Class = "lol-kpi", Children = [new Text("综合评分") { Class = "lol-kpi-label" }, new Text($"{p.Score.Total:0}") { Class = "lol-kpi-value" }, new Text($"置信度 {confPct:0}%") { Class = "lol-kpi-sub" }] },
                new Div { Class = "lol-kpi", Children = [new Text("Akari 分") { Class = "lol-kpi-label" }, new Text($"{facts.Akari.Total:F2} / 17") { Class = "lol-kpi-value" }, new Text($"样本 {facts.Akari.SampleCount} 局") { Class = "lol-kpi-sub" }] },
                new Div { Class = "lol-kpi", Children = [new Text("近期胜率") { Class = "lol-kpi-label" }, new Text($"{facts.WinRate * 100:0}%") { Class = "lol-kpi-value" }, new Text($"{facts.Wins}胜 {facts.Losses}负") { Class = "lol-kpi-sub" }] },
                new Div { Class = "lol-kpi", Children = [new Text("场均 KDA") { Class = "lol-kpi-label" }, new Text($"{facts.AverageKda:F2}") { Class = "lol-kpi-value" }, new Text(PlayerTagEngine.StreakLabel(facts)) { Class = "lol-kpi-sub" }] }
            ]
        });

        // 4. CurrentChampionGames / PositionGames / Dual Rank / Concentration chips
        var overviewChips = new List<Node>();
        if (p.CurrentChampionGames > 0)
            overviewChips.Add(new Div { Key = "ov-ch", Class = "lol-pill lol-pill-accent", Children = [new Text($"当前英雄 {p.ChampionName} · {p.CurrentChampionGames} 场 ({p.CurrentChampionWinRate * 100:0}%)") { Class = "lol-mono" }] });
        if (p.PositionGames > 0)
            overviewChips.Add(new Div { Key = "ov-pos", Class = "lol-pill", Children = [new Text($"分路 {FormatUtils.PositionLabel(p.AssignedPosition)} · {p.PositionGames} 场 ({p.PositionWinRate * 100:0}%)") { Class = "lol-mono" }] });
        if (p.FlexRank is not null)
            overviewChips.Add(new Div { Key = "ov-flex", Class = "lol-pill", Children = [new Text($"灵活 {FormatUtils.RankLabel(p.FlexRank)}") { Class = "lol-mono" }] });
        if (p.ChampionPoolConcentration > 0)
            overviewChips.Add(new Div { Key = "ov-pool", Class = "lol-pill", Children = [new Text($"英雄池集中度 {p.ChampionPoolConcentration * 100:0}%") { Class = "lol-mono" }] });
        if (p.MainPositions is { Count: > 0 })
            overviewChips.Add(new Div { Key = "ov-main", Class = "lol-pill", Children = [new Text($"主分路 {string.Join("/", p.MainPositions.Select(FormatUtils.PositionLabel))}")] });
        if (overviewChips.Count > 0)
            body.Add(new Div { Class = "lol-row-wrap", Children = new NodeList(overviewChips) });

        // 5. Interactive Tags
        body.Add(new PlayerTagArea
        {
            Backend = Backend,
            Player = p,
            Settings = TagSettings,
            Notes = Notes,
            EncounterRelationLabel = tagRelationLabel,
            PlayerEncounters = normalizedEnc,
            IsDark = IsDark,
            SuppressEncounters = SuppressEncounters,
            OnInspectEncounter = rec => _selectedEncounter.Value = rec,
            OnOpenEncounters = () => _showEncountersModal.Value = true
        });

        // 6. Score.Components Breakdown Bars
        if (p.Score.Components.Count > 0)
        {
            var compNodes = p.Score.Components.Select(sc =>
            {
                double pct = sc.MaxScore > 0 ? Math.Clamp(sc.Score / sc.MaxScore * 100.0, 0, 100) : 0;
                return (Node)new Div
                {
                    Key = $"sc-{sc.Key}",
                    Class = "lol-col-tight",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-between",
                            Children =
                            [
                                new Text(sc.Label) { Class = "lol-caption font-semibold" },
                                new Text($"{sc.Score:F1} / {sc.MaxScore:0}") { Class = "lol-caption lol-mono" }
                            ]
                        },
                        new Div
                        {
                            Class = "lol-p-bar-track",
                            Children = [new Div { Class = "lol-score-bar-fill", Style = string.Create(CultureInfo.InvariantCulture, $"width:{pct:F1}%;") }]
                        },
                        !string.IsNullOrWhiteSpace(sc.Evidence) ? new Text(sc.Evidence) { Class = "lol-caption" } : new Div()
                    ]
                };
            }).ToList();

            body.Add(new Div
            {
                Class = "lol-panel-muted gap-2",
                Children =
                [
                    new Text("评分维度拆解") { Class = "lol-h3" },
                    new Div { Class = "lol-kpi-grid-2", Children = new NodeList(compNodes) }
                ]
            });
        }

        // 7. TopChampions Pool (show all available up to 8 in drawer; PlayerCard stays strictly Top 3)
        if (p.TopChampions.Count > 0)
        {
            var shownChamps = p.TopChampions.Take(8).ToList();
            var champPoolNodes = shownChamps.Select((c, idx) => (Node)new Div
            {
                Key = $"pool-{idx}-{c.ChampionId}",
                Class = "lol-row-tight lol-panel-muted py-1 px-2",
                Style = "min-width:136px;",
                Children =
                [
                    new AssetIcon { Key = $"pool-ic-{idx}-{c.ChampionId}", Backend = Backend, Kind = "champion", AssetId = c.ChampionId, Label = c.ChampionName, Size = "md" },
                    new Div
                    {
                        Class = "lol-col-tight min-w-0 lol-grow",
                        Children =
                        [
                            new Text(c.ChampionName) { Class = "lol-caption font-semibold lol-truncate" },
                            new Text($"{c.Games}场 · {c.WinRate * 100:0}%") { Class = c.WinRate >= 0.5 ? "lol-win lol-mono text-xs" : "lol-red lol-mono text-xs" }
                        ]
                    }
                ]
            }).ToList();

            body.Add(new Div
            {
                Class = "lol-col gap-1.5",
                Children =
                [
                    new Text($"常用英雄池（近期 {shownChamps.Count} 位）") { Class = "lol-h3" },
                    new Div { Class = "lol-row-wrap", Children = new NodeList(champPoolNodes) }
                ]
            });
        }

        // 7b. Champion Mastery (show all available up to 8 in drawer; PlayerCard stays strictly Top 3)
        if (p.TopMasteries is { Count: > 0 } topMasteries)
        {
            var shownMasteries = topMasteries.Take(8).ToList();
            var masteryNodes = shownMasteries.Select((m, idx) =>
            {
                string pts = m.ChampionPoints >= 10000
                    ? $"{m.ChampionPoints / 10000.0:0.#}万分"
                    : $"{m.ChampionPoints:N0}分";
                return (Node)new Div
                {
                    Key = $"dr-ms-{idx}-{m.ChampionId}",
                    Class = "lol-row-tight lol-panel-muted py-1 px-2",
                    Style = "min-width:136px;",
                    Children =
                    [
                        new AssetIcon { Key = $"dr-ms-ic-{idx}-{m.ChampionId}", Backend = Backend, Kind = "champion", AssetId = m.ChampionId, Label = m.ChampionName, Size = "md" },
                        new Div
                        {
                            Class = "lol-col-tight min-w-0 lol-grow",
                            Children =
                            [
                                new Text(m.ChampionName) { Class = "lol-caption font-semibold lol-truncate" },
                                new Text($"{m.ChampionLevel}级 · {pts}") { Class = m.ChampionLevel >= 7 ? "lol-gold lol-mono text-xs" : "lol-caption lol-mono" }
                            ]
                        }
                    ]
                };
            }).ToList();

            body.Add(new Div
            {
                Class = "lol-col gap-1.5",
                Children =
                [
                    new Text($"英雄成就熟练度（历史 {shownMasteries.Count} 位）") { Class = "lol-h3" },
                    new Div { Class = "lol-row-wrap", Children = new NodeList(masteryNodes) }
                ]
            });
        }

        // 8. Notes editor
        body.Add(new Div
        {
            Class = "lol-panel-muted gap-2",
            Style = isNotesFocus ? "border:1.5px solid var(--lol-accent);background:var(--lol-accent-soft);" : null,
            Children =
            [
                new Div
                {
                    Class = "lol-row-between",
                    Children =
                    [
                        new Text("自定义玩家备注（最多 8 行，仅存本机）") { Class = "lol-h3" },
                        isNotesFocus ? new Div { Class = "lol-tag lol-tag-accent", Children = [new Text("备注聚焦")] } : new Div()
                    ]
                },
                new AwA.Arc.Textarea { Value = _noteDraft.Value, ValueChanged = v => _noteDraft.Value = v, Placeholder = "每行一条备注，例如：擅长入侵 / 心态稳定", Rows = 3 },
                new Div
                {
                    Class = "lol-row justify-end",
                    Children =
                    [
                        new AwA.Arc.Button
                        {
                            Variant = ButtonVariant.Primary,
                            Size = ControlSize.Small,
                            OnClick = ev => OnSaveNotes?.Invoke(p.Puuid, PlayerTagEngine.NormalizeNotes([_noteDraft.Peek()])),
                            Children = [new Text("保存备注")]
                        }
                    ]
                }
            ]
        });

        // 9. 8-Metric Jungle Grid + MainChampions + Map + Aggregate Card (highlighted when FocusSection == "jungle")
        bool isCurrentJungler = string.Equals(FormatUtils.NormalizePosition(p.AssignedPosition), "JUNGLE", StringComparison.Ordinal);
        if (p.JunglePreference is not null || JungleMap is not null || (isCurrentJungler && !p.IsBot && !string.IsNullOrWhiteSpace(p.Puuid)))
        {
            JunglePreference? jp = p.JunglePreference;
            string jgStyle = isJungleFocus
                ? "border:1.5px solid var(--lol-accent);background:var(--lol-accent-soft);"
                : "";
            var jgChildren = new List<Node>
            {
                new Div
                {
                    Class = "lol-row-between flex-wrap",
                    Children =
                    [
                        new Text(jp is not null ? $"打野倾向：{jp.Label} · {jp.Evidence}" : "打野路线与数据") { Class = "lol-h3" },
                        isJungleFocus ? new Div { Class = "lol-tag lol-tag-accent", Children = [new Text("打野聚焦")] } : new Div()
                    ]
                }
            };

            if (jp is not null)
            {
                jgChildren.Add(new Div
                {
                    Class = "lol-kpi-grid-4",
                    Children =
                    [
                        new Div { Class = "lol-kpi", Children = [new Text("样本局数") { Class = "lol-kpi-label" }, new Text($"{jp.SampleSize}") { Class = "lol-kpi-value" }] },
                        new Div { Class = "lol-kpi", Children = [new Text("胜率") { Class = "lol-kpi-label" }, new Text($"{jp.WinRate * 100:0}%") { Class = "lol-kpi-value" }, new Text($"{jp.Wins} 胜") { Class = "lol-kpi-sub" }] },
                        new Div { Class = "lol-kpi", Children = [new Text("场均 KDA") { Class = "lol-kpi-label" }, new Text($"{jp.AverageKda:F2}") { Class = "lol-kpi-value" }] },
                        new Div { Class = "lol-kpi", Children = [new Text("参团率") { Class = "lol-kpi-label" }, new Text(FormatUtils.PercentOrDash(jp.AverageKillParticipation)) { Class = "lol-kpi-value" }] },
                        new Div { Class = "lol-kpi", Children = [new Text("分均补刀") { Class = "lol-kpi-label" }, new Text($"{jp.AverageCsPerMinute:F1}") { Class = "lol-kpi-value" }] },
                        new Div { Class = "lol-kpi", Children = [new Text("早期参与") { Class = "lol-kpi-label" }, new Text(jp.AverageEarlyTakedowns is { } et ? $"{et:F1}" : "—") { Class = "lol-kpi-value" }] },
                        new Div { Class = "lol-kpi", Children = [new Text("史诗野怪") { Class = "lol-kpi-label" }, new Text(jp.AverageObjectiveTakedowns is { } ot ? $"{ot:F1}" : "—") { Class = "lol-kpi-value" }] },
                        new Div { Class = "lol-kpi", Children = [new Text("反野数") { Class = "lol-kpi-label" }, new Text(jp.AverageEnemyJungleMonsters is { } ej ? $"{ej:F1}" : "—") { Class = "lol-kpi-value" }] }
                    ]
                });

                if (jp.MainChampions.Count > 0)
                {
                    var mcNodes = jp.MainChampions.Take(6).Select((c, idx) => (Node)new Div
                    {
                        Key = $"jg-mc-{idx}-{c.ChampionId}",
                        Class = "lol-pill",
                        Children =
                        [
                            new AssetIcon { Key = $"jg-mc-ic-{idx}-{c.ChampionId}", Backend = Backend, Kind = "champion", AssetId = c.ChampionId, Label = c.ChampionName, Size = "sm" },
                            new Text($"{c.ChampionName} {c.Games}场 {c.WinRate * 100:0}%") { Class = "lol-caption lol-mono" }
                        ]
                    }).ToList();
                    jgChildren.Add(new Div { Class = "lol-row-wrap", Children = new NodeList(mcNodes) });
                }
            }

            if (JungleMap is not null)
            {
                jgChildren.Add(new JungleRouteMapLeaf { PathMap = JungleMap, Full = true });
            }

            if (!p.IsBot && !string.IsNullOrWhiteSpace(p.Puuid))
            {
                jgChildren.Add(new JungleAggregateCard
                {
                    Key = $"jg-agg-{p.EffectiveRosterKey}-{p.ChampionId}",
                    Backend = Backend,
                    Puuid = p.Puuid,
                    ChampionId = p.ChampionId,
                    IsDark = IsDark
                });
            }

            body.Add(new Div
            {
                Class = "lol-panel-muted gap-2",
                Style = string.IsNullOrEmpty(jgStyle) ? null : jgStyle,
                Children = new NodeList(jgChildren)
            });
        }

        // 9b. Compact Recent Co-Players Section
        if (!p.IsBot && !string.IsNullOrWhiteSpace(p.Puuid))
        {
            body.Add(new RecentCoplayersPanel
            {
                Key = $"dr-rcp-{p.EffectiveRosterKey}",
                Backend = Backend,
                Puuid = p.Puuid,
                Compact = true,
                OnSearchPlayer = OnSearchPlayer
            });
        }

        // 10. EncounterGames section (clickable EncounterMatchRow -> EncounterMatchModal)
        if (!SuppressEncounters)
        {
            if (_loadingEncounters.Value && normalizedEnc.Count == 0)
            {
                body.Add(new Text("正在读取历史相遇记录…") { Class = "lol-caption" });
            }
            else if (normalizedEnc.Count > 0)
            {
                var rel = EncounterEngine.AggregateRelationships(normalizedEnc).FirstOrDefault();
                var encRows = normalizedEnc.Take(8).Select((r, idx) =>
                {
                    EncounterRecord recCap = r;
                    return (Node)new EncounterMatchRow
                    {
                        Key = $"enc-{r.GameId}-{idx}",
                        Backend = Backend,
                        Record = recCap,
                        ShowSelf = true,
                        OnClick = () => _selectedEncounter.Value = recCap
                    };
                }).ToList();

                body.Add(new Div
                {
                    Class = isEncountersFocus ? "lol-panel-muted gap-1.5" : "lol-col gap-1.5",
                    Style = isEncountersFocus ? "border:1.5px solid var(--lol-accent);background:var(--lol-accent-soft);" : null,
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-between flex-wrap",
                            Children =
                            [
                                new Div
                                {
                                    Class = "lol-row-tight",
                                    Children =
                                    [
                                        new Text($"历史相遇（{Math.Max(normalizedEnc.Count, p.EncounterCount)} 局 · 点击查看十人明细）") { Class = "lol-h2" },
                                        isEncountersFocus ? new Div { Class = "lol-tag lol-tag-accent", Children = [new Text("相遇聚焦")] } : new Div()
                                    ]
                                },
                                rel is not null
                                    ? new Text($"同队 {rel.AllyGames} 局({rel.AllyWins}胜) · 对位 {rel.EnemyGames} 局({rel.EnemyWins}胜)") { Class = "lol-caption lol-mono" }
                                    : new Div()
                            ]
                        },
                        ..encRows
                    ]
                });
            }
            else if (isEncountersFocus)
            {
                body.Add(new Div
                {
                    Class = "lol-panel-muted gap-1",
                    Style = "border:1.5px solid var(--lol-accent);background:var(--lol-accent-soft);",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-between",
                            Children =
                            [
                                new Text("历史相遇") { Class = "lol-h2" },
                                new Div { Class = "lol-tag lol-tag-accent", Children = [new Text("相遇聚焦")] }
                            ]
                        },
                        new Text(p.EncounterCount > 0
                            ? $"已统计到 {p.EncounterCount} 局相遇，但当前本地样本暂无完整场次明细。"
                            : "暂无与该玩家的本地历史相遇记录。") { Class = "lol-caption" }
                    ]
                });
            }
        }

        // 11. Expandable MatchDetailCard rows (ShowMiniRoster = false inside narrow drawer) + Pagination up to 50 games
        var matchNodes = loadedMatches.Select(m => (Node)new MatchDetailCard
        {
            Key = $"dr-md-{p.EffectiveRosterKey}-{m.GameId}",
            Backend = Backend,
            Match = m,
            SubjectPuuid = p.Puuid,
            IsDark = IsDark,
            InitiallyExpanded = InitialMatchId is { } initId && initId == m.GameId,
            EnableDeepDetail = true,
            ShowMiniRoster = false
        }).ToList();

        List<Node> matchSection =
        [
            new Div
            {
                Class = "lol-row-between",
                Children =
                [
                    new Text($"近期对局明细（{loadedMatches.Count} 局）") { Class = "lol-h2" },
                    _loadingMatches.Value ? new Text("加载中…") { Class = "lol-caption" } : new Div()
                ]
            },
            ..matchNodes
        ];

        if (_hasMore.Value && loadedMatches.Count < MaxLoadedGames)
        {
            matchSection.Add(new AwA.Arc.Button
            {
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                Disabled = _loadingMatches.Value,
                OnClick = ev => LoadMoreMatches(p.EffectiveRosterKey, p.Puuid, reset: false),
                Children = [new Text(_loadingMatches.Value ? "加载中…" : $"加载更多（最多 {MaxLoadedGames} 局）")]
            });
        }
        else if (loadedMatches.Count >= MaxLoadedGames)
        {
            matchSection.Add(new Text($"已达上限 {MaxLoadedGames} 局，如需更多请点击「查全部战绩」。") { Class = "lol-caption" });
        }

        body.Add(new Div
        {
            Class = isMatchesFocus ? "lol-panel-muted gap-1.5" : "lol-col gap-1.5",
            Style = isMatchesFocus ? "border:1.5px solid var(--lol-accent);" : null,
            Children = new NodeList(matchSection)
        });

        var overlayChildren = new List<Node>(2)
        {
            new Div
            {
                Class = _wide.Value ? "lol-drawer lol-drawer-wide" : "lol-drawer",
                OnClick = ev => ev.StopPropagation(),
                Children =
                [
                    new Div
                    {
                        Class = "lol-drawer-head",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-row",
                                Children =
                                [
                                    p.ChampionId > 0
                                        ? new AssetIcon { Backend = Backend, Kind = "champion", AssetId = p.ChampionId, Label = p.ChampionName, Size = "lg" }
                                        : new AssetIcon
                                        {
                                            Backend = Backend,
                                            Kind = "profile",
                                            AssetId = p.ProfileIconId > 0 ? p.ProfileIconId : DomainConstants.DefaultProfileIconId,
                                            Label = p.GameName,
                                            Size = "lg",
                                            Round = true
                                        },
                                    new Div
                                    {
                                        Class = "lol-col-tight",
                                        Children =
                                        [
                                            new Text(p.RiotId) { Class = "lol-h1" },
                                            new Text($"{FormatUtils.PositionLabel(p.AssignedPosition)} · Lv.{p.SummonerLevel?.ToString() ?? "—"} · 单双 {FormatUtils.RankLabel(p.SoloRank)}") { Class = "lol-caption" }
                                        ]
                                    }
                                ]
                            },
                            new Div
                            {
                                Class = "lol-row-tight",
                                Children =
                                [
                                    new AwA.Arc.Button { Variant = ButtonVariant.Secondary, Size = ControlSize.Small, OnClick = ev => OnSearchPlayer?.Invoke(p.RiotId), Children = [new Text("查全部战绩")] },
                                    new AwA.Arc.Button { Variant = ButtonVariant.Ghost, Size = ControlSize.Small, OnClick = ev => _wide.Value = !_wide.Peek(), Children = [new Text(_wide.Value ? "还原" : "加宽")] },
                                    new AwA.Arc.Button { Variant = ButtonVariant.Ghost, Size = ControlSize.Small, OnClick = ev => OnClose?.Invoke(), Children = [new Icon(ArcIcons.X) { Size = "15px" }] }
                                ]
                            }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-drawer-body",
                        Children = new NodeList(body)
                    }
                ]
            }
        };

        if (_showEncountersModal.Value)
        {
            overlayChildren.Add(new EncounterQuickModal
            {
                Key = $"dr-eqm-{p.EffectiveRosterKey}",
                Backend = Backend,
                Player = p,
                Records = normalizedEnc,
                IsDark = IsDark,
                OnClose = () => _showEncountersModal.Value = false,
                OnInspectEncounter = rec => _selectedEncounter.Value = rec
            });
        }

        if (_selectedEncounter.Value is { } encRec)
        {
            overlayChildren.Add(new EncounterMatchModal
            {
                Key = $"dr-emm-{encRec.GameId}-{encRec.Puuid}",
                Backend = Backend,
                Record = encRec,
                SelfPuuid = !string.IsNullOrWhiteSpace(encRec.SelfPuuid) ? encRec.SelfPuuid : null,
                IsDark = IsDark,
                OnClose = () => _selectedEncounter.Value = null
            });
        }

        return new Div
        {
            Class = "lol-backdrop",
            OnClick = ev => OnClose?.Invoke(),
            Children = new NodeList(overlayChildren)
        };
    }
}
