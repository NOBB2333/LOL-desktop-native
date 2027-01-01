using System.Globalization;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Live;
using LolDesktop.Core.Logic.Matches;
using LolDesktop.Core.Logic.Tags;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Broadcast-style team summary strip:
/// [均胜率%] │ [均KDA] │ [BSI 均衡度] │ [N 黑 + 胜率队/败率队 pills] │ [伤害构成]
/// Clicking a premade pill or the damage chip toggles a compact roster &amp; team-damage popover card.
/// </summary>
public sealed partial class TeamTagsArea : Component
{
    public ILolBackend? Backend { get; set; }
    public IReadOnlyList<PlayerProfile> Players { get; set; } = [];
    public string Side { get; set; } = "ally";
    public bool IsDark { get; set; }
    public TeamDamageSummary? DamageBalance { get; set; }
    public IReadOnlyDictionary<string, int>? PremadeTones { get; set; }

    protected override bool PropsEqual(Component other) => other is TeamTagsArea o
        && ReferenceEquals(Backend, o.Backend)
        && ReferenceEquals(Players, o.Players)
        && string.Equals(Side, o.Side, StringComparison.Ordinal)
        && IsDark == o.IsDark
        && Equals(DamageBalance, o.DamageBalance)
        && ReferenceEquals(PremadeTones, o.PremadeTones);

    protected override void AdoptProps(Component other)
    {
        var o = (TeamTagsArea)other;
        Backend = o.Backend;
        Players = o.Players;
        Side = o.Side;
        IsDark = o.IsDark;
        DamageBalance = o.DamageBalance;
        PremadeTones = o.PremadeTones;
    }

    private readonly State<string?> _openKey = new((string?)null);

    private static string BsiToneClass(string balanceLabel) => balanceLabel switch
    {
        "均衡" => "lol-pill lol-pill-win",
        "偏核" => "lol-pill lol-pill-amber",
        "失衡" => "lol-pill lol-pill-red",
        _ => "lol-pill"
    };

    private static string DamageToneClass(string? assessment) => assessment switch
    {
        "偏物理" => "lol-team-tags-dmg lol-tag-warning",
        "偏魔法" => "lol-team-tags-dmg lol-tag-info",
        "均衡" => "lol-team-tags-dmg lol-tag-positive",
        _ => "lol-team-tags-dmg"
    };

    protected override Node Build()
    {
        if (Players.Count == 0) return new Div();

        int games = 0, wins = 0;
        foreach (PlayerProfile p in Players)
        {
            foreach (RecentMatch rm in p.RecentMatches)
            {
                if (rm.DurationMinutes <= 0) continue;
                games++;
                if (rm.Win) wins++;
            }
        }
        bool hasMatchStats = games > 0;
        double avgWr = TeamStatsLogic.TeamWinRate(Players);
        double avgKda = TeamStatsLogic.TeamKda(Players);
        double? bsi = TeamStatsLogic.TeamBsi(Players);
        string balLabel = TeamStatsLogic.TeamBalanceLabel(bsi, Players);

        IReadOnlyDictionary<string, int> toneMap = PremadeTones ?? PremadeGroups.AssignPremadeTones(Players);
        var teamTags = TeamStatsLogic.EvaluateTeam(Players, Side);
        var tagByLetter = new Dictionary<string, TeamAggregateTag>(StringComparer.OrdinalIgnoreCase);
        foreach (TeamAggregateTag t in teamTags)
        {
            int sp = t.Label.LastIndexOf(' ');
            if (sp >= 0 && sp + 1 < t.Label.Length)
                tagByLetter[t.Label[(sp + 1)..]] = t;
        }

        // Group premades ordered ascending by group size
        var groups = Players
            .Where(p => toneMap.ContainsKey(p.EffectiveRosterKey))
            .GroupBy(p => toneMap[p.EffectiveRosterKey])
            .Select(g => (Tone: g.Key, Letter: PremadeGroups.LetterForIndex(g.Key), Members: g.ToList()))
            .OrderBy(g => g.Members.Count)
            .ThenBy(g => g.Tone)
            .ToList();

        var palette = IsDark ? PlayerTagEngine.PremadeColorsDark : PlayerTagEngine.PremadeColorsLight;
        string? openKey = _openKey.Value;
        IReadOnlyList<TeamUpEvidenceGroup> evidenceGroups = TeamUpEvidence.ComputeFromProfiles(Players);

        var items = new List<Node>();

        if (hasMatchStats)
        {
            items.Add(new Text($"{avgWr * 100:0}%")
            {
                Key = "tt-wr",
                Class = avgWr >= 0.5 ? "lol-team-tags-wr lol-win lol-mono" : "lol-team-tags-wr lol-red lol-mono"
            });
            items.Add(new Div { Key = "tt-d1", Class = "lol-team-tags-div" });
            items.Add(new Text($"KDA {avgKda:F2}") { Key = "tt-kda", Class = "lol-team-tags-kda lol-mono" });
        }

        if (bsi is { } bsiVal)
        {
            if (items.Count > 0) items.Add(new Div { Key = "tt-d2", Class = "lol-team-tags-div" });
            string bsiKey = "bsi";
            bool bsiOpen = openKey == bsiKey;
            items.Add(new Div
            {
                Key = "tt-bsi-anchor",
                Class = "lol-team-popover-anchor",
                Children =
                [
                    new Div
                    {
                        Class = $"{BsiToneClass(balLabel)} cursor-pointer",
                        OnClick = ev => _openKey.Value = _openKey.Peek() == bsiKey ? null : bsiKey,
                        Children =
                        [
                            new Text($"BSI {bsiVal:F1} · {balLabel}") { Class = "lol-mono" }
                        ]
                    },
                    bsiOpen ? BuildRosterPopover("全队战力与伤害分布", Players, DamageBalance, evidenceGroups) : new Div()
                ]
            });
        }

        if (groups.Count > 0)
        {
            if (items.Count > 0) items.Add(new Div { Key = "tt-d3", Class = "lol-team-tags-div" });
            var pillNodes = new List<Node>(groups.Count);
            foreach (var grp in groups)
            {
                var (bg, fg) = palette[grp.Tone % palette.Length];
                tagByLetter.TryGetValue(grp.Letter, out TeamAggregateTag? aggTag);
                string gKey = $"grp-{grp.Letter}";
                bool isOpen = openKey == gKey;

                var segs = new List<Node>
                {
                    new Div
                    {
                        Key = $"tts-{grp.Letter}",
                        Class = "lol-team-tags-size",
                        Style = $"background:{bg};color:{fg};",
                        Children = [new Text($"{grp.Members.Count} 黑 · {grp.Letter}")]
                    }
                };
                if (aggTag is not null)
                {
                    bool isWinTeam = aggTag.Kind == "win-rate-team";
                    segs.Add(new Div
                    {
                        Key = $"ttt-{grp.Letter}",
                        Class = isWinTeam ? "lol-team-tags-type-win" : "lol-team-tags-type-loss",
                        Children = [new Text(isWinTeam ? "胜率队" : "败率队")]
                    });
                }

                pillNodes.Add(new Div
                {
                    Key = $"tt-g-{grp.Letter}",
                    Class = "lol-team-popover-anchor",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-team-tags-pill",
                            OnClick = ev => _openKey.Value = _openKey.Peek() == gKey ? null : gKey,
                            Children = new NodeList(segs)
                        },
                        isOpen
                            ? BuildRosterPopover(
                                aggTag is not null ? $"{grp.Letter} 车队 · {aggTag.Detail}" : $"{grp.Letter} 车队 · {grp.Members.Count} 人组排",
                                grp.Members,
                                DamageBalance,
                                evidenceGroups)
                            : new Div()
                    ]
                });
            }
            items.Add(new Div { Key = "tt-premade", Class = "lol-team-tags-premade", Children = new NodeList(pillNodes) });
        }

        if (DamageBalance is { KnownCount: > 0 } db)
        {
            string dmgKey = "dmg";
            bool dmgOpen = openKey == dmgKey;
            double physPct = Math.Clamp(db.PhysicalShare * 100.0, 0, 100);
            items.Add(new Div
            {
                Key = "tt-dmg-anchor",
                Class = "lol-team-popover-anchor",
                Children =
                [
                    new Div
                    {
                        Class = DamageToneClass(db.Assessment),
                        OnClick = ev => _openKey.Value = _openKey.Peek() == dmgKey ? null : dmgKey,
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-team-tags-dmg-bar",
                                Children = [new Div { Class = "lol-team-tags-dmg-phys", Style = string.Create(CultureInfo.InvariantCulture, $"width:{physPct:F0}%;") }]
                            },
                            new Text(db.Assessment) { Class = "lol-nowrap" }
                        ]
                    },
                    dmgOpen ? BuildRosterPopover("队伍伤害构成", Players, db, evidenceGroups) : new Div()
                ]
            });
        }

        return new Div
        {
            Class = "lol-team-tags",
            Children = new NodeList(items)
        };
    }

    private static string FormatSharedGameIds(IReadOnlyList<long> gameIds)
    {
        const int maxShow = 8;
        string shown = string.Join("、", gameIds.Take(maxShow).Select(id => $"#{id}"));
        return gameIds.Count > maxShow ? $"{shown} 等共 {gameIds.Count} 场" : shown;
    }

    private Node BuildRosterPopover(
        string title,
        IReadOnlyList<PlayerProfile> members,
        TeamDamageSummary? damage,
        IReadOnlyList<TeamUpEvidenceGroup> allEvidence)
    {
        var body = new List<Node>
        {
            new Div
            {
                Class = "lol-row-between",
                Children =
                [
                    new Text(title) { Class = "lol-h3 lol-truncate" },
                    new Div { Class = "cursor-pointer", OnClick = ev => _openKey.Value = null, Children = [new Text("收起") { Class = "lol-caption lol-accent" }] }
                ]
            }
        };

        foreach (PlayerProfile m in members)
        {
            var facts = PlayerTagEngine.ComputeFacts(m);
            body.Add(new Div
            {
                Key = $"ttp-{m.EffectiveRosterKey}",
                Class = "lol-team-popover-member",
                Children =
                [
                    new AssetIcon { Key = $"ttp-ic-{m.EffectiveRosterKey}-{m.ChampionId}", Backend = Backend, Kind = "champion", AssetId = m.ChampionId, Label = m.ChampionName, Size = "sm" },
                    new Div
                    {
                        Class = "lol-col-tight min-w-0 lol-grow",
                        Children =
                        [
                            new Text(m.RiotId) { Class = "lol-caption lol-truncate font-semibold" },
                            new Text($"{FormatUtils.PositionLabel(m.AssignedPosition)} · 评分 {m.Score.Total:0}") { Class = "lol-caption lol-mono" }
                        ]
                    },
                    new Text(facts.FinishedCount > 0 ? $"{facts.WinRate * 100:0}%" : "—")
                    {
                        Class = facts.WinRate >= 0.5 ? "lol-win text-xs lol-mono" : "lol-red text-xs lol-mono"
                    }
                ]
            });
        }

        var memberPuuids = members
            .Where(m => !string.IsNullOrWhiteSpace(m.Puuid))
            .Select(m => m.Puuid)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var matchingEvidence = allEvidence
            .Where(ev => ev.SharedGameIds.Count > 0 && ev.Puuids.Count(id => memberPuuids.Contains(id)) >= 2)
            .ToList();

        if (matchingEvidence.Count > 0)
        {
            var evNodes = matchingEvidence.Select(ev => (Node)new Div
            {
                Key = $"ttev-{ev.GroupIndex}",
                Class = "lol-col-tight",
                Children =
                [
                    new Text($"共同对局（至少 {ev.MinSharedGames} 场 · {ev.Puuids.Count} 人）") { Class = "lol-caption font-semibold" },
                    new Text($"共同对局 {FormatSharedGameIds(ev.SharedGameIds)}") { Class = "lol-caption lol-mono" }
                ]
            }).ToList();

            body.Add(new Div
            {
                Class = "lol-team-popover-dmg",
                Children = new NodeList(evNodes)
            });
        }

        if (damage is { KnownCount: > 0 })
        {
            double physPct = Math.Clamp(damage.PhysicalShare * 100.0, 0, 100);
            body.Add(new Div
            {
                Class = "lol-team-popover-dmg",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-between",
                        Children =
                        [
                            new Text($"伤害构成 · {damage.Assessment}") { Class = "lol-caption font-semibold" },
                            new Text($"{damage.KnownCount}/{damage.TotalCount} 英雄") { Class = "lol-caption lol-mono" }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-team-popover-dmg-track",
                        Children = [new Div { Class = "lol-team-popover-dmg-phys", Style = string.Create(CultureInfo.InvariantCulture, $"width:{physPct:F1}%;") }]
                    },
                    new Text($"物理 {damage.PhysicalShare * 100:0}% · 魔法 {damage.MagicShare * 100:0}% · 混合 {damage.MixedShare * 100:0}%") { Class = "lol-caption lol-mono" }
                ]
            });
        }

        return new Div
        {
            Class = "lol-team-popover",
            Children = new NodeList(body)
        };
    }
}
