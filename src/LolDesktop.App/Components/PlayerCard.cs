using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Live;
using LolDesktop.Core.Logic.Tags;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

public sealed partial class PlayerCard : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public PlayerProfile Player { get; set; } = null!;
    public PlayerTagSettings TagSettings { get; set; } = null!;
    public bool IsSelf { get; set; }
    public int? PremadeToneIndex { get; set; }
    public IReadOnlyList<string>? Notes { get; set; }
    public string? EncounterRelationLabel { get; set; }
    public IReadOnlyList<EncounterRecord>? PlayerEncounters { get; set; }
    public JunglePathMap? JungleMap { get; set; }
    public int RecentMatchLimit { get; set; } = 5;
    public int RecentColumns { get; set; } = 1;
    public bool IsDark { get; set; }
    public bool PrivacyActive { get; set; }
    public bool MaskSelfName { get; set; }
    public int PlayerIndex { get; set; }
    public Action<PlayerProfile>? OnSelect { get; set; }
    public Action<long>? OnOpenMatch { get; set; }
    public Action<PlayerProfile>? OnFocusJungle { get; set; }
    public Action<PlayerProfile>? OnEditNotes { get; set; }
    public Action<EncounterRecord>? OnInspectEncounter { get; set; }
    public Action? OnOpenEncounters { get; set; }
    public Action? OnOpenPlayerProfile { get; set; }

    protected override bool PropsEqual(Component other) => other is PlayerCard o
        && ReferenceEquals(Backend, o.Backend)
        && ReferenceEquals(Player, o.Player)
        && IsSelf == o.IsSelf
        && PremadeToneIndex == o.PremadeToneIndex
        && ReferenceEquals(Player.TopMasteries, o.Player.TopMasteries)
        && Player.IsAutofill == o.Player.IsAutofill
        && Player.OfficialTeamParticipantId == o.Player.OfficialTeamParticipantId
        && ReferenceEquals(JungleMap, o.JungleMap)
        && RecentMatchLimit == o.RecentMatchLimit
        && RecentColumns == o.RecentColumns
        && IsDark == o.IsDark
        && PrivacyActive == o.PrivacyActive
        && MaskSelfName == o.MaskSelfName
        && PlayerIndex == o.PlayerIndex
        && string.Equals(EncounterRelationLabel, o.EncounterRelationLabel, StringComparison.Ordinal)
        && ReferenceEquals(PlayerEncounters, o.PlayerEncounters)
        && (PlayerEncounters?.Count ?? 0) == (o.PlayerEncounters?.Count ?? 0)
        && (Notes?.Count ?? 0) == (o.Notes?.Count ?? 0)
        && (OnInspectEncounter is null) == (o.OnInspectEncounter is null)
        && (OnOpenEncounters is null) == (o.OnOpenEncounters is null)
        && (OnOpenPlayerProfile is null) == (o.OnOpenPlayerProfile is null);

    protected override void AdoptProps(Component other)
    {
        var o = (PlayerCard)other;
        Backend = o.Backend;
        Player = o.Player;
        TagSettings = o.TagSettings;
        IsSelf = o.IsSelf;
        PremadeToneIndex = o.PremadeToneIndex;
        Notes = o.Notes;
        EncounterRelationLabel = o.EncounterRelationLabel;
        PlayerEncounters = o.PlayerEncounters;
        JungleMap = o.JungleMap;
        RecentMatchLimit = o.RecentMatchLimit;
        RecentColumns = o.RecentColumns;
        IsDark = o.IsDark;
        PrivacyActive = o.PrivacyActive;
        MaskSelfName = o.MaskSelfName;
        PlayerIndex = o.PlayerIndex;
        OnSelect = o.OnSelect;
        OnOpenMatch = o.OnOpenMatch;
        OnFocusJungle = o.OnFocusJungle;
        OnEditNotes = o.OnEditNotes;
        OnInspectEncounter = o.OnInspectEncounter;
        OnOpenEncounters = o.OnOpenEncounters;
        OnOpenPlayerProfile = o.OnOpenPlayerProfile;
    }

    protected override Node Build()
    {
        PlayerProfile p = Player;
        var facts = PlayerTagEngine.ComputeFacts(p);
        string cardCls = IsSelf ? "lol-player-card lol-player-card-self" : "lol-player-card";
        double scorePct = Math.Clamp(p.Score.Total, 0, 100);
        int matchLimit = Math.Clamp(RecentMatchLimit, 1, 20);
        bool twoColRecent = RecentColumns >= 2;

        string? cardStyle = null;
        var children = new List<Node>();

        // Visible premade header badge & floating rounded-cap accent bar (zero tapered border-left wedge)
        if (PremadeToneIndex is { } ti && ti >= 0)
        {
            var palette = IsDark ? PlayerTagEngine.PremadeColorsDark : PlayerTagEngine.PremadeColorsLight;
            var (bg, fg) = palette[ti % palette.Length];
            cardStyle = "position:relative;";
            children.Add(new Div
            {
                Key = $"pm-bar-{p.EffectiveRosterKey}",
                Class = "lol-side-pill",
                Style = $"top:12px;bottom:12px;background:{bg};"
            });
            string letter = PremadeGroups.LetterForIndex(ti);
            string premadeLabel = p.OfficialTeamParticipantId is > 0
                ? (p.PremadeWith.Count > 0 ? $"官方组排 · {p.PremadeWith.Count + 1}人" : "官方组排")
                : (p.PremadeWith.Count > 0 ? $"组排 {p.PremadeWith.Count + 1} 人" : "同队组排");
            children.Add(new Div
            {
                Class = "lol-row-between",
                Children =
                [
                    new Div
                    {
                        Class = "lol-tag",
                        Style = $"background:{bg};color:{fg};border-color:{bg};",
                        Children = [new Text($"小队 {letter}")]
                    },
                    new Text(premadeLabel) { Class = "lol-caption" }
                ]
            });
        }

        // Identity Header + SummonerSpells + Subtle "备注" button
        var spellIcons = p.SummonerSpells.Take(2).Select((sp, idx) => (Node)new AssetIcon
        {
            Key = $"sp-{p.EffectiveRosterKey}-{idx}-{sp.Id}",
            Backend = Backend,
            Kind = "spell",
            AssetId = sp.Id,
            Label = sp.Name,
            Size = "sm"
        }).ToList();

        var posRowNodes = new List<Node>(3)
        {
            new Text(FormatUtils.PositionLabel(p.AssignedPosition)) { Class = "lol-caption lol-accent lol-nowrap shrink-0" },
            new Text(p.SummonerLevel is > 0 ? $"Lv.{p.SummonerLevel}" : "Lv.—") { Class = "lol-caption lol-mono lol-nowrap shrink-0" }
        };
        if (p.IsAutofill)
            posRowNodes.Add(new Div { Key = $"af-{p.EffectiveRosterKey}", Class = "lol-autofill-tag", Children = [new Text("补位")] });

        children.Add(new Div
        {
            Class = "lol-row-tight items-start",
            Children =
            [
                new Div
                {
                    Class = "lol-col-tight shrink-0 items-center",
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
                        spellIcons.Count > 0
                            ? new Div { Class = "lol-row-tight", Children = new NodeList(spellIcons) }
                            : new Div()
                    ]
                },
                new Div
                {
                    Class = "lol-col-tight min-w-0 lol-grow",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-tight min-w-0 flex-wrap",
                            Children = new NodeList(posRowNodes)
                        },
                        new Text(PrivacyMasker.MaskName(p.RiotId, p.AssignedPosition, PlayerIndex, PrivacyActive, IsSelf, MaskSelfName)) { Class = "lol-h3 lol-truncate" },
                        new Div
                        {
                            Class = "lol-col-tight",
                            Children =
                            [
                                new Text($"单双 {FormatUtils.RankLabel(p.SoloRank)}") { Class = "lol-caption lol-truncate" },
                                p.FlexRank is not null
                                    ? new Text($"灵活 {FormatUtils.RankLabel(p.FlexRank)}") { Class = "lol-caption lol-truncate" }
                                    : new Div()
                            ]
                        }
                    ]
                }
            ]
        });

        // MainPositions chips + compact inline 备注 chip (never overlaps Lv. badge!)
        var metaChips = new List<Node>();
        if (p.MainPositions is { Count: > 0 } mainPos)
        {
            for (int idx = 0; idx < Math.Min(3, mainPos.Count); idx++)
            {
                string pos = mainPos[idx];
                metaChips.Add(new Div
                {
                    Key = $"mp-{p.EffectiveRosterKey}-{idx}-{pos}",
                    Class = "lol-tag",
                    Children = [new Text($"主 {FormatUtils.PositionLabel(pos)}")]
                });
            }
        }
        metaChips.Add(new Div
        {
            Key = $"note-btn-{p.EffectiveRosterKey}",
            Class = Notes is { Count: > 0 } ? "lol-tag lol-tag-accent cursor-pointer" : "lol-tag cursor-pointer",
            OnClick = e =>
            {
                e.StopPropagation();
                if (OnEditNotes is { } edit) edit(p);
                else OnSelect?.Invoke(p);
            },
            Children = [new Text(Notes is { Count: > 0 } ? $"备注 {Notes.Count}" : "+ 备注")]
        });
        children.Add(new Div { Class = "lol-tag-row", Children = new NodeList(metaChips) });

        // Score bar
        children.Add(new Div
        {
            Class = "lol-col-tight",
            Children =
            [
                new Div
                {
                    Class = "lol-row-between",
                    Children =
                    [
                        new Text("综合评估") { Class = "lol-caption" },
                        new Text($"{p.Score.Total:0} / 100") { Class = "lol-h3 lol-mono" }
                    ]
                },
                new Div
                {
                    Class = "lol-score-bar-track",
                    Children = [new Div { Class = "lol-score-bar-fill", Style = string.Create(CultureInfo.InvariantCulture, $"width:{scorePct:F0}%;") }]
                }
            ]
        });

        // KPI Row
        children.Add(new Div
        {
            Class = "lol-row-between lol-panel-muted py-1 px-2",
            Children =
            [
                new Div { Class = "lol-col-tight", Children = [new Text(facts.FinishedCount > 0 ? $"近{facts.FinishedCount}场" : "战绩") { Class = "lol-caption" }, new Text($"{facts.Wins}W {facts.Losses}L") { Class = "lol-caption lol-mono font-bold" }] },
                new Div { Class = "lol-col-tight", Children = [new Text("胜率") { Class = "lol-caption" }, new Text($"{facts.WinRate * 100:0}%") { Class = "lol-caption lol-mono font-bold" }] },
                new Div { Class = "lol-col-tight", Children = [new Text("KDA") { Class = "lol-caption" }, new Text($"{facts.AverageKda:F1}") { Class = "lol-caption lol-mono font-bold" }] }
            ]
        });

        // Win/loss trend bar (colored W/L ticks)
        var trendMatches = p.RecentMatches.Take(Math.Min(10, Math.Max(matchLimit, 5))).ToList();
        if (trendMatches.Count > 0)
        {
            var ticks = trendMatches.Select((rm, idx) => (Node)new Div
            {
                Key = $"tr-{p.EffectiveRosterKey}-{idx}-{rm.GameId}",
                Style = $"flex:1;height:5px;border-radius:2px;background:{(rm.Win ? "var(--lol-win)" : "var(--lol-red)")};"
            }).ToList();
            children.Add(new Div
            {
                Class = "lol-row-tight",
                Style = "gap:2px;",
                Children = new NodeList(ticks)
            });
        }

        // TopChampions mini icon strip (strictly Top 3 on a single row; drawer shows Top 5)
        if (p.TopChampions.Count > 0)
        {
            var champNodes = p.TopChampions.Take(3).Select((c, idx) => (Node)new Div
            {
                Key = $"tc-{p.EffectiveRosterKey}-{idx}-{c.ChampionId}",
                Class = "lol-row-tight shrink-0",
                Style = "padding:1px 5px 1px 2px;border-radius:5px;background:var(--lol-surface-1);border:1px solid var(--lol-border-subtle);",
                Children =
                [
                    new AssetIcon { Key = $"tc-ic-{p.EffectiveRosterKey}-{idx}-{c.ChampionId}", Backend = Backend, Kind = "champion", AssetId = c.ChampionId, Label = c.ChampionName, Size = "sm" },
                    new Text($"{c.WinRate * 100:0}%") { Class = c.WinRate >= 0.5 ? "lol-win lol-mono text-xs lol-nowrap" : "lol-red lol-mono text-xs lol-nowrap" }
                ]
            }).ToList();
            children.Add(new Div { Class = "lol-row-tight", Style = "gap:4px;flex-wrap:nowrap;overflow:hidden;", Children = new NodeList(champNodes) });
        }

        // Top-3 Champion Mastery (成就等级) compact strip; drawer shows Top 5 with full points
        if (p.TopMasteries is { Count: > 0 } masteries)
        {
            var masteryNodes = new List<Node>(4)
            {
                new Text("成就") { Key = $"ms-lbl-{p.EffectiveRosterKey}", Class = "lol-caption lol-nowrap shrink-0", Style = "font-size:10px;" }
            };
            foreach (var (m, idx) in masteries.Take(3).Select((item, i) => (item, i)))
            {
                masteryNodes.Add(new Div
                {
                    Key = $"ms-{p.EffectiveRosterKey}-{idx}-{m.ChampionId}",
                    Class = "lol-mastery-chip",
                    Children =
                    [
                        new AssetIcon { Key = $"ms-ic-{p.EffectiveRosterKey}-{idx}-{m.ChampionId}", Backend = Backend, Kind = "champion", AssetId = m.ChampionId, Label = m.ChampionName, Size = "2xs" },
                        new Text($"{m.ChampionLevel}级") { Class = m.ChampionLevel >= 7 ? "lol-mastery-lvl lol-mastery-lvl-high lol-mono" : "lol-mastery-lvl lol-mono" }
                    ]
                });
            }
            children.Add(new Div { Class = "lol-mastery-strip", Children = new NodeList(masteryNodes) });
        }

        // Interactive Tags
        children.Add(new PlayerTagArea
        {
            Backend = Backend,
            Player = p,
            Settings = TagSettings,
            IsSelf = IsSelf,
            PremadeToneIndex = PremadeToneIndex,
            Notes = Notes,
            EncounterRelationLabel = EncounterRelationLabel,
            PlayerEncounters = PlayerEncounters,
            IsDark = IsDark,
            OnInspectEncounter = OnInspectEncounter,
            OnOpenEncounters = OnOpenEncounters,
            OnOpenPlayerProfile = OnOpenPlayerProfile ?? (OnSelect is { } sel ? () => sel(p) : null)
        });

        // Clickable recent match rows (1-column detailed or 2-column compact grid)
        var recentRows = new List<Node>();
        foreach (RecentMatch rm in p.RecentMatches.Take(matchLimit))
        {
            long gid = rm.GameId;
            bool isWin = rm.Win;
            string badgeCls = isWin ? "lol-recent-badge lol-recent-badge-win" : "lol-recent-badge lol-recent-badge-loss";
            string outcomeLabel = isWin ? "胜" : "负";
            if (twoColRecent)
            {
                recentRows.Add(new Div
                {
                    Key = $"rm-{p.EffectiveRosterKey}-{gid}",
                    Class = isWin
                        ? "lol-row-tight min-w-0 lol-recent-row lol-recent-row-compact lol-recent-row-win"
                        : "lol-row-tight min-w-0 lol-recent-row lol-recent-row-compact lol-recent-row-loss",
                    OnClick = ev =>
                    {
                        ev.StopPropagation();
                        if (OnOpenMatch is { } openMatch && gid > 0) openMatch(gid);
                        else OnSelect?.Invoke(p);
                    },
                    Children =
                    [
                        new AssetIcon { Key = $"rm-ic-{p.EffectiveRosterKey}-{gid}", Backend = Backend, Kind = "champion", AssetId = rm.ChampionId, Label = rm.ChampionName, Size = "2xs" },
                        new Div { Class = badgeCls, Children = [new Text(outcomeLabel)] },
                        new Text($"{rm.Kills}/{rm.Deaths}/{rm.Assists}") { Class = "lol-recent-kda lol-mono lol-truncate" }
                    ]
                });
            }
            else
            {
                recentRows.Add(new Div
                {
                    Key = $"rm-{p.EffectiveRosterKey}-{gid}",
                    Class = isWin
                        ? "lol-row-between lol-recent-row lol-recent-row-win"
                        : "lol-row-between lol-recent-row lol-recent-row-loss",
                    OnClick = ev =>
                    {
                        ev.StopPropagation();
                        if (OnOpenMatch is { } openMatch && gid > 0) openMatch(gid);
                        else OnSelect?.Invoke(p);
                    },
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-tight min-w-0",
                            Children =
                            [
                                new AssetIcon { Key = $"rm-ic-{p.EffectiveRosterKey}-{gid}", Backend = Backend, Kind = "champion", AssetId = rm.ChampionId, Label = rm.ChampionName, Size = "sm" },
                                new Div { Class = badgeCls, Children = [new Text(outcomeLabel)] },
                                new Text($"{rm.Kills}/{rm.Deaths}/{rm.Assists}") { Class = "lol-recent-kda lol-mono" }
                            ]
                        },
                        new Text(FormatUtils.PercentOrDash(rm.KillParticipation)) { Class = "lol-caption lol-mono lol-nowrap shrink-0" }
                    ]
                });
            }
        }
        children.Add(new Div
        {
            Class = twoColRecent ? "lol-recent-grid-2" : "lol-recent-list",
            Children = new NodeList(recentRows)
        });

        // Clickable inline Jungle Map for current jungler only
        if (JungleCampCatalog.IsCurrentJungler(p) && JungleMap is not null)
        {
            children.Add(new Div
            {
                Class = "lol-col-tight items-center pt-1 cursor-pointer",
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (OnFocusJungle is { } fj) fj(p);
                    else OnSelect?.Invoke(p);
                },
                Children =
                [
                    new Text($"{p.JunglePreference?.Label ?? "打野路线"} · 点击看详情") { Class = "lol-caption lol-accent" },
                    new JungleRouteMapLeaf { PathMap = JungleMap, Full = false }
                ]
            });
        }

        return new Div
        {
            Class = cardCls,
            Style = cardStyle,
            OnClick = ev => OnSelect?.Invoke(p),
            Children = new NodeList(children)
        };
    }
}
