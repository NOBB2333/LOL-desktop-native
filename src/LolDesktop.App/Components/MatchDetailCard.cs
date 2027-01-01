using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Matches;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Match row card honoring:
/// - Collapsed row: identity (champ + spells + runes), result + deduplicated priority badges,
///   K/D/A + KDA/KP, damage bar + gold/CS, 7(+1) item slots, optional right-side 5v5 mini roster, chevron
/// - Expanded body: compact summary bar, reusable BanDetailsStrip &amp; MatchParticipantTable
/// - Retryable deep fetch error state if loading full match detail fails
/// - Lazy-mounts MatchDeepDetail ONLY when expanded
/// </summary>
public sealed partial class MatchDetailCard : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public MatchSummary Match { get; set; } = null!;
    public string? SubjectPuuid { get; set; }
    public bool IsDark { get; set; }
    public bool InitiallyExpanded { get; set; }
    public bool? Expanded { get; set; }
    public Action<bool>? OnExpandedChanged { get; set; }
    public IReadOnlyDictionary<string, int>? EncounterCounts { get; set; }
    public bool EnableDeepDetail { get; set; } = true;
    public bool ShowMiniRoster { get; set; } = true;
    public Action<MatchSummary>? OnOpenFullDetail { get; set; }

    protected override bool PropsEqual(Component other) => other is MatchDetailCard o
        && ReferenceEquals(Backend, o.Backend)
        && Match.GameId == o.Match.GameId
        && Match.Participants.Count == o.Match.Participants.Count
        && string.Equals(SubjectPuuid, o.SubjectPuuid, StringComparison.OrdinalIgnoreCase)
        && IsDark == o.IsDark
        && Expanded == o.Expanded
        && ReferenceEquals(EncounterCounts, o.EncounterCounts)
        && EnableDeepDetail == o.EnableDeepDetail
        && ShowMiniRoster == o.ShowMiniRoster;

    protected override void AdoptProps(Component other)
    {
        var o = (MatchDetailCard)other;
        bool gameChanged = o.Match.GameId != Match.GameId;
        bool prevExpanded = Expanded ?? _expanded.Peek();
        Backend = o.Backend;
        Match = o.Match;
        SubjectPuuid = o.SubjectPuuid;
        IsDark = o.IsDark;
        Expanded = o.Expanded;
        OnExpandedChanged = o.OnExpandedChanged;
        EncounterCounts = o.EncounterCounts;
        EnableDeepDetail = o.EnableDeepDetail;
        ShowMiniRoster = o.ShowMiniRoster;
        OnOpenFullDetail = o.OnOpenFullDetail;
        bool nextExpanded = Expanded ?? _expanded.Peek();
        if (gameChanged)
        {
            _loadedDetail.Value = null;
            _detailError.Value = null;
            _detailRequested = false;
            if (nextExpanded)
                EnsureDetailLoaded(force: false);
        }
        else if (nextExpanded && !prevExpanded)
        {
            EnsureDetailLoaded(force: false);
        }
    }

    private readonly State<bool> _expanded = new(false);
    private readonly State<MatchSummary?> _loadedDetail = new((MatchSummary?)null);
    private readonly State<bool> _detailLoading = new(false);
    private readonly State<string?> _detailError = new((string?)null);
    private bool _detailRequested;
    private bool _mounted;

    protected override void OnMount()
    {
        _mounted = true;
        if (Expanded is null && InitiallyExpanded)
            _expanded.Value = true;
        if (Expanded ?? InitiallyExpanded)
            EnsureDetailLoaded(force: false);
    }

    protected override void OnUnmount() => _mounted = false;

    private static (string Label, string TagClass)? PerformanceBadge(string? perf) => perf switch
    {
        "carry" => ("Carry", "lol-tag lol-tag-positive"),
        "carried" => ("躺赢", "lol-tag lol-tag-info"),
        "struggling" => ("低迷", "lol-tag lol-tag-negative"),
        _ => null
    };

    private static string OutcomeTagClass(MatchSummary m)
    {
        if (m.IsUnfinished) return "lol-tag lol-tag-warning";
        string lbl = m.OutcomeLabel ?? "";
        if (lbl.Contains("碾压", StringComparison.Ordinal)) return "lol-tag lol-tag-accent";
        if (lbl.Contains("躺赢", StringComparison.Ordinal)) return "lol-tag lol-tag-info";
        if (lbl.Contains("惜败", StringComparison.Ordinal)) return "lol-tag lol-tag-warning";
        return m.Result == "胜利" ? "lol-tag lol-tag-positive" : "lol-tag lol-tag-negative";
    }

    private void EnsureDetailLoaded(bool force)
    {
        if (!force && _detailRequested) return;
        if (!force && Match.Participants.Count >= 10 && Match.BanDetails is { Count: > 0 }) return;
        if (_detailLoading.Peek()) return;

        _detailRequested = true;
        _detailLoading.Value = true;
        _detailError.Value = null;

        long gid = Match.GameId;
        string? subj = SubjectPuuid;
        ILolBackend backend = Backend;

        _ = Task.Run(async () =>
        {
            MatchSummary? detail = null;
            string? err = null;
            try
            {
                detail = await backend.GetMatchDetailAsync(gid, subj).ConfigureAwait(false);
                if (detail is null)
                    err = "未能获取该对局的十人明细数据。";
            }
            catch (Exception ex)
            {
                err = string.IsNullOrWhiteSpace(ex.Message) ? "读取对局明细失败，请稍后重试。" : ex.Message;
            }
            finally
            {
                UiDispatcher.Post(() =>
                {
                    if (!_mounted || Match.GameId != gid) return;
                    if (err is null && detail is not null)
                        _loadedDetail.Value = detail;
                    else
                        _detailError.Value = err;
                    _detailLoading.Value = false;
                });
            }
        });
    }

    private Node BuildMiniRoster(MatchSummary m)
    {
        var participants = m.Participants;
        bool hasAbsoluteTeam = participants.Any(p => p.Team is > 0);
        List<MatchParticipant> bluePlayers;
        List<MatchParticipant> redPlayers;
        if (hasAbsoluteTeam)
        {
            bluePlayers = participants.Where(p => p.Team == DomainConstants.TeamBlue).Take(5).ToList();
            redPlayers = participants.Where(p => p.Team == DomainConstants.TeamRed).Take(5).ToList();
            if (bluePlayers.Count == 0 && redPlayers.Count == 0)
            {
                bluePlayers = participants.Where(p => p.Side != "enemy").Take(5).ToList();
                redPlayers = participants.Where(p => p.Side == "enemy").Take(5).ToList();
            }
        }
        else
        {
            // Legacy cache fallback lacking absolute Team field
            bluePlayers = participants.Where(p => p.Side != "enemy").Take(5).ToList();
            redPlayers = participants.Where(p => p.Side == "enemy").Take(5).ToList();
        }

        bool hasExactSubject = !string.IsNullOrWhiteSpace(SubjectPuuid)
            && participants.Any(p => string.Equals(p.Puuid, SubjectPuuid, StringComparison.OrdinalIgnoreCase));

        bool IsSelfParticipant(MatchParticipant p)
        {
            if (hasExactSubject)
                return string.Equals(p.Puuid, SubjectPuuid, StringComparison.OrdinalIgnoreCase);
            return p.ChampionId == m.ChampionId && p.Side != "enemy";
        }

        Node RenderMiniCol(string key, List<MatchParticipant> list) => new Div
        {
            Key = key,
            Class = "lol-md-mini-col",
            Children = new NodeList(list.Select((p, idx) =>
            {
                bool isSelf = IsSelfParticipant(p);
                string displayName = string.IsNullOrWhiteSpace(p.GameName) ? p.DisplayRiotId : p.GameName;
                return (Node)new Div
                {
                    Key = $"{key}-p-{idx}-{p.Puuid}-{p.ChampionId}",
                    Class = isSelf ? "lol-md-mini-player lol-md-mini-self" : "lol-md-mini-player",
                    Children =
                    [
                        new AssetIcon
                        {
                            Key = $"{key}-ic-{idx}-{p.ChampionId}",
                            Backend = Backend,
                            Kind = "champion",
                            AssetId = p.ChampionId,
                            Label = p.ChampionName,
                            Size = "2xs"
                        },
                        new Text(displayName)
                        {
                            Class = isSelf ? "lol-accent lol-truncate" : "lol-caption lol-truncate",
                            Style = "font-size:10.5px;min-width:0;flex:1;"
                        }
                    ]
                };
            }).ToList())
        };

        return new Div
        {
            Class = "lol-md-mini-roster",
            Style = "margin-left:auto;max-width:208px;flex:1;min-width:140px;",
            Children =
            [
                RenderMiniCol($"mr-b-{m.GameId}", bluePlayers),
                RenderMiniCol($"mr-r-{m.GameId}", redPlayers)
            ]
        };
    }

    protected override Node Build()
    {
        MatchSummary baseMatch = Match;
        MatchSummary m = _loadedDetail.Value is { GameId: var lg } ld && lg == baseMatch.GameId
            ? ld
            : baseMatch;

        bool isWin = !m.IsUnfinished && m.Result == "胜利";
        bool exp = Expanded ?? _expanded.Value;
        bool hasTeams = m.Participants.Count >= 2;
        bool renderMiniRoster = ShowMiniRoster && hasTeams;

        // Col 1: Identity (~86px): Champion lg + 2 stacked Spells + 2 stacked round Runes
        var spells = (m.SummonerSpells ?? []).Take(2).ToList();
        var runes = (m.Runes ?? []).Take(2).ToList();
        var spellNodes = new List<Node>(2);
        for (int i = 0; i < 2; i++)
        {
            spellNodes.Add(i < spells.Count
                ? new AssetIcon { Key = $"md-hsp-{m.GameId}-{i}-{spells[i].Id}", Backend = Backend, Kind = "spell", AssetId = spells[i].Id, Label = spells[i].Name, Size = "xs" }
                : new Div { Key = $"md-hsp-e-{m.GameId}-{i}", Class = "lol-icon-frame lol-icon-xs" });
        }
        var runeNodes = new List<Node>(2);
        for (int i = 0; i < 2; i++)
        {
            runeNodes.Add(i < runes.Count
                ? new AssetIcon { Key = $"md-hrn-{m.GameId}-{i}-{runes[i].Id}", Backend = Backend, Kind = "perk", AssetId = runes[i].Id, Label = runes[i].Name, Size = "xs", Round = true }
                : new Div { Key = $"md-hrn-e-{m.GameId}-{i}", Class = "lol-icon-frame lol-icon-round lol-icon-xs" });
        }

        // Col 2: Result + deduplicated priority badges (max 2 beside Result)
        var badgeNodes = new List<Node>(3)
        {
            new Text(m.IsUnfinished ? "未完成" : m.Result)
            {
                Class = m.IsUnfinished ? "lol-amber text-xs lol-nowrap" : isWin ? "lol-win text-xs lol-nowrap" : "lol-red text-xs lol-nowrap"
            }
        };
        var seenLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { m.IsUnfinished ? "未完成" : m.Result };
        int extraCount = 0;
        if (!string.IsNullOrWhiteSpace(m.Mvp) && seenLabels.Add(m.Mvp.Trim()) && extraCount < 2)
        {
            badgeNodes.Add(new Div { Key = $"mvp-{m.GameId}", Class = "lol-tag lol-tag-accent lol-nowrap", Children = [new Text(m.Mvp)] });
            extraCount++;
        }
        if (PerformanceBadge(m.Performance) is { } pb && seenLabels.Add(pb.Label) && extraCount < 2)
        {
            badgeNodes.Add(new Div { Key = $"pf-{m.GameId}", Class = $"{pb.TagClass} lol-nowrap", Children = [new Text(pb.Label)] });
            extraCount++;
        }
        else if (!string.IsNullOrWhiteSpace(m.OutcomeLabel) && seenLabels.Add(m.OutcomeLabel.Trim()) && extraCount < 2)
        {
            badgeNodes.Add(new Div { Key = $"oc-{m.GameId}", Class = $"{OutcomeTagClass(m)} lol-nowrap", Children = [new Text(m.OutcomeLabel)] });
            extraCount++;
        }
        if (m.TowerLeader && extraCount < 2 && seenLabels.Add("推塔王"))
        {
            badgeNodes.Add(new Div { Key = $"tl-{m.GameId}", Class = "lol-tag lol-tag-warning lol-nowrap", Children = [new Text("推塔王")] });
            extraCount++;
        }

        var metaParts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(m.QueueName)) metaParts.Add(m.QueueName);
        string posLabel = FormatUtils.PositionLabel(m.Position);
        if (!string.IsNullOrWhiteSpace(posLabel) && posLabel != "—") metaParts.Add(posLabel);
        metaParts.Add(m.IsUnfinished && m.DurationMinutes <= 0 ? "未完成" : FormatUtils.DurationLabel(m.DurationMinutes));
        string relTime = FormatUtils.RelativeTime(m.PlayedAt);
        if (!string.IsNullOrWhiteSpace(relTime) && relTime != "—") metaParts.Add(relTime);
        string metaLine = string.Join(" · ", metaParts);

        // Col 4: Damage w/ Mini Bar (honest "—" when <2 participants)
        string dmgShareText = hasTeams ? $"{Math.Round(m.DamageShare * 100):0}%" : "—";
        double dmgBarPct = hasTeams ? Math.Clamp(m.DamageShare * 100.0, 0, 100) : 0;
        string dmgFillCls = m.IsUnfinished ? "lol-p-bar-fill-taken" : isWin ? "lol-p-bar-fill-blue" : "lol-p-bar-fill-red";

        // Col 5: Items (0..5 + trinket 6; slot 7 ONLY if populated)
        var outerSlots = LineupPairing.ItemsWithSlots(m.Items, 8);
        int slotCount = outerSlots[7] is { Id: > 0 } ? 8 : 7;
        var outerItemNodes = new List<Node>(slotCount);
        for (int s = 0; s < slotCount; s++)
        {
            ItemSummary? it = outerSlots[s];
            string cls = s == 6 ? "lol-item-slot lol-item-slot-trinket" : "lol-item-slot";
            outerItemNodes.Add(it is { Id: > 0 }
                ? new AssetIcon { Key = $"oi-{m.GameId}-{s}-{it.Id}", Backend = Backend, Kind = "item", AssetId = it.Id, Label = it.Name, Size = "item" }
                : new Div { Key = $"oi-{m.GameId}-{s}", Class = cls });
        }

        var rowChildren = new List<Node>(7)
        {
            new Div
            {
                Key = $"md-c1-{m.GameId}",
                Class = "lol-row-tight shrink-0 items-center",
                Style = "width:86px;gap:3px;",
                Children =
                [
                    new AssetIcon { Backend = Backend, Kind = "champion", AssetId = m.ChampionId, Label = m.ChampionName, Size = "lg" },
                    new Div { Class = "lol-col-tight", Style = "gap:2px;", Children = new NodeList(spellNodes) },
                    new Div { Class = "lol-col-tight", Style = "gap:2px;", Children = new NodeList(runeNodes) }
                ]
            },
            new Div
            {
                Key = $"md-c2-{m.GameId}",
                Class = "lol-col-tight w-44 shrink-0 min-w-0",
                Children =
                [
                    new Div { Class = "lol-row-tight flex-nowrap overflow-hidden min-w-0", Style = "gap:6px;", Children = new NodeList(badgeNodes) },
                    new Text(metaLine) { Class = "lol-caption lol-truncate" }
                ]
            },
            new Div
            {
                Key = $"md-c3-{m.GameId}",
                Class = "lol-col-tight w-32 shrink-0 min-w-0",
                Children =
                [
                    new Text($"{m.Kills} / {m.Deaths} / {m.Assists}") { Class = "lol-h2 lol-mono lol-nowrap" },
                    new Text($"KDA {FormatUtils.KdaRatioText(m.Kills, m.Deaths, m.Assists)} · 参团 {FormatUtils.PercentOrDash(m.KillParticipation)}") { Class = "lol-caption lol-mono lol-truncate" }
                ]
            },
            new Div
            {
                Key = $"md-c4-{m.GameId}",
                Class = "lol-col-tight w-40 shrink-0 min-w-0",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-between min-w-0",
                        Children =
                        [
                            new Text($"输出 {FormatUtils.CompactNumber(m.DamageDealt)}") { Class = "lol-caption lol-mono lol-nowrap" },
                            new Text(dmgShareText) { Class = "lol-caption lol-mono lol-nowrap" }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-md-dmg-bar",
                        Style = "width:100%;",
                        Children = [new Div { Class = dmgFillCls, Style = string.Create(CultureInfo.InvariantCulture, $"width:{dmgBarPct:F1}%;") }]
                    },
                    new Text($"经济 {FormatUtils.CompactGold(m.GoldEarned)} · 补刀 {m.Cs}") { Class = "lol-caption lol-mono lol-truncate" }
                ]
            },
            new Div
            {
                Key = $"md-c5-{m.GameId}",
                Class = "lol-row-tight shrink-0",
                Style = "gap:3px;",
                Children = new NodeList(outerItemNodes)
            }
        };

        if (renderMiniRoster)
            rowChildren.Add(BuildMiniRoster(m));

        rowChildren.Add(new Div
        {
            Key = $"md-c7-{m.GameId}",
            Class = "shrink-0 flex items-center",
            Style = renderMiniRoster ? null : "margin-left:auto;",
            Children = [new Icon(exp ? ArcIcons.ChevronUp : ArcIcons.ChevronDown) { Size = "15px" }]
        });

        var headerRow = new Div
        {
            Class = "lol-md-row",
            OnClick = ev =>
            {
                if (Expanded is { } controlled)
                {
                    bool next = !controlled;
                    OnExpandedChanged?.Invoke(next);
                    if (next) EnsureDetailLoaded(force: false);
                }
                else
                {
                    bool next = !_expanded.Peek();
                    _expanded.Value = next;
                    if (next) EnsureDetailLoaded(force: false);
                }
            },
            Children = new NodeList(rowChildren)
        };

        string cardCls = m.IsUnfinished ? "lol-match-card lol-match-unfinished" : isWin ? "lol-match-card lol-match-win" : "lol-match-card lol-match-loss";
        if (!exp)
            return new Div { Class = cardCls, Children = [headerRow] };

        var expandedChildren = new List<Node>();

        // Compact expanded summary bar (self spells, runes, heal, damage taken, turrets, optional full detail button)
        var summaryRight = new List<Node>();
        if (m.SummonerSpells is { Count: > 0 })
        {
            summaryRight.Add(new Div
            {
                Key = $"md-sp-{m.GameId}",
                Class = "lol-row-tight",
                Children = new NodeList(m.SummonerSpells.Take(2).Select((sp, i) =>
                    new AssetIcon { Key = $"ms-{i}-{sp.Id}", Backend = Backend, Kind = "spell", AssetId = sp.Id, Label = sp.Name, Size = "xs" }).Cast<Node>().ToList())
            });
        }
        if (m.Runes is { Count: > 0 })
        {
            summaryRight.Add(new Div
            {
                Key = $"md-rn-{m.GameId}",
                Class = "lol-row-tight",
                Children = new NodeList(m.Runes.Take(2).Select((rn, i) =>
                    new AssetIcon { Key = $"mr-{i}-{rn.Id}", Backend = Backend, Kind = "perk", AssetId = rn.Id, Label = rn.Name, Size = "xs", Round = true }).Cast<Node>().ToList())
            });
        }
        if (OnOpenFullDetail is { } openFull)
        {
            summaryRight.Add(new AwA.Arc.Button
            {
                Key = $"md-open-{m.GameId}",
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                OnClick = ev => openFull(m),
                Children = [new Text("完整详情")]
            });
        }

        expandedChildren.Add(new Div
        {
            Class = "lol-row-between flex-wrap lol-panel-muted py-1.5 px-2.5",
            Children =
            [
                new Div
                {
                    Class = "lol-row-wrap",
                    Children =
                    [
                        new Text($"承伤 {FormatUtils.CompactNumber(m.DamageTaken)} ({Math.Round(m.DamageTakenShare * 100):0}%)") { Class = "lol-caption lol-mono" },
                        new Text($"治疗 {FormatUtils.CompactNumber(m.Heal)}") { Class = "lol-caption lol-mono" },
                        new Text($"推塔 {m.TurretKills} 座 · {FormatUtils.CompactNumber(m.TowerDamage)}") { Class = "lol-caption lol-mono" },
                        m.TowerLeader ? new Div { Class = "lol-tag lol-tag-warning", Children = [new Text("推塔王")] } : new Div()
                    ]
                },
                new Div { Class = "lol-row-tight", Children = new NodeList(summaryRight) }
            ]
        });

        // Detail fetch error / loading banner with retry
        if (!string.IsNullOrEmpty(_detailError.Value))
        {
            expandedChildren.Add(new Div
            {
                Class = "lol-banner-amber",
                Children =
                [
                    new Text($"明细拉取失败：{_detailError.Value}") { Class = "lol-caption lol-amber lol-grow" },
                    new AwA.Arc.Button
                    {
                        Variant = ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        Disabled = _detailLoading.Value,
                        OnClick = ev => EnsureDetailLoaded(force: true),
                        Children = [new Text("重试")]
                    }
                ]
            });
        }
        else if (_detailLoading.Value && m.Participants.Count < 2)
        {
            expandedChildren.Add(new Text("正在读取十人明细、召唤师技能与符文…") { Class = "lol-caption" });
        }

        // Shared BanDetailsStrip + dense MatchParticipantTable
        expandedChildren.Add(new BanDetailsStrip
        {
            Key = $"md-bans-{m.GameId}",
            Backend = Backend,
            Match = m,
            ShowPickTurn = false,
            EmptyText = "无禁用记录"
        });

        if (hasTeams)
        {
            expandedChildren.Add(new MatchParticipantTable
            {
                Key = $"md-tbl-{m.GameId}",
                Backend = Backend,
                Match = m,
                SubjectPuuid = SubjectPuuid,
                Dense = true
            });
        }
        else if (!_detailLoading.Value && string.IsNullOrEmpty(_detailError.Value))
        {
            expandedChildren.Add(new Text("暂无十人数据。") { Class = "lol-caption" });
        }

        if (EnableDeepDetail)
        {
            string? subj = !string.IsNullOrWhiteSpace(SubjectPuuid)
                ? SubjectPuuid
                : m.Participants.FirstOrDefault()?.Puuid;
            expandedChildren.Add(new MatchDeepDetail
            {
                Backend = Backend,
                GameId = m.GameId,
                SubjectPuuid = subj,
                EncounterCounts = EncounterCounts,
                IsDark = IsDark
            });
        }

        return new Div
        {
            Class = cardCls,
            Children = [headerRow, new Div { Class = "lol-match-expanded", Children = new NodeList(expandedChildren) }]
        };
    }
}
