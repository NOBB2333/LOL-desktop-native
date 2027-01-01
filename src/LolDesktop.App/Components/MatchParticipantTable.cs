using System.Globalization;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Matches;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Reusable 11-column match participant breakdown table.
/// Enforces domain invariant #2: pairs teams using absolute Team (100/200) first,
/// falling back to relative Side only for legacy caches lacking Team.
/// Supports highlighting both SubjectPuuid ("本人") and additional HighlightPuuids ("当前").
/// </summary>
public sealed partial class MatchParticipantTable : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public MatchSummary Match { get; set; } = null!;
    public string? SubjectPuuid { get; set; }
    public IReadOnlyList<string>? HighlightPuuids { get; set; }
    public bool Dense { get; set; }

    protected override bool PropsEqual(Component other) => other is MatchParticipantTable o
        && ReferenceEquals(Backend, o.Backend)
        && Match.GameId == o.Match.GameId
        && Match.Participants.Count == o.Match.Participants.Count
        && string.Equals(SubjectPuuid, o.SubjectPuuid, StringComparison.OrdinalIgnoreCase)
        && Dense == o.Dense
        && StringListEqual(HighlightPuuids, o.HighlightPuuids);

    protected override void AdoptProps(Component other)
    {
        var o = (MatchParticipantTable)other;
        Backend = o.Backend;
        Match = o.Match;
        SubjectPuuid = o.SubjectPuuid;
        HighlightPuuids = o.HighlightPuuids;
        Dense = o.Dense;
    }

    private static bool StringListEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        int ac = a?.Count ?? 0;
        int bc = b?.Count ?? 0;
        if (ac != bc) return false;
        for (int i = 0; i < ac; i++)
        {
            if (!string.Equals(a![i], b![i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private bool IsSubject(string? puuid) =>
        !string.IsNullOrWhiteSpace(puuid)
        && !string.IsNullOrWhiteSpace(SubjectPuuid)
        && string.Equals(SubjectPuuid, puuid, StringComparison.OrdinalIgnoreCase);

    private bool IsExtraHighlight(string? puuid)
    {
        if (string.IsNullOrWhiteSpace(puuid) || HighlightPuuids is not { Count: > 0 }) return false;
        foreach (string h in HighlightPuuids)
        {
            if (string.Equals(h, puuid, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private List<(string Key, string Label, List<MatchParticipant> Players, bool IsRedStyle)> GroupTeams(MatchSummary m)
    {
        var groups = new List<(string Key, string Label, List<MatchParticipant> Players, bool IsRedStyle)>();
        var participants = m.Participants;
        if (participants.Count == 0) return groups;

        bool hasAbsoluteTeam = participants.Any(p => p.Team is > 0);
        if (hasAbsoluteTeam)
        {
            MatchParticipant? subject = !string.IsNullOrWhiteSpace(SubjectPuuid)
                ? participants.FirstOrDefault(p => string.Equals(p.Puuid, SubjectPuuid, StringComparison.OrdinalIgnoreCase))
                : null;
            int? subjectTeam = subject?.Team is > 0 ? subject.Team : null;

            var distinctTeams = participants
                .Select(p => p.Team is > 0 ? p.Team.Value : 0)
                .Distinct()
                .ToList();

            distinctTeams.Sort((a, b) =>
            {
                if (subjectTeam is { } st)
                {
                    if (a == st && b != st) return -1;
                    if (b == st && a != st) return 1;
                }
                return a.CompareTo(b);
            });

            foreach (int teamId in distinctTeams)
            {
                var members = participants.Where(p => (p.Team is > 0 ? p.Team.Value : 0) == teamId).ToList();
                if (members.Count == 0) continue;

                bool isRedTeam = teamId == DomainConstants.TeamRed;
                string teamName = teamId switch
                {
                    DomainConstants.TeamBlue => "蓝方",
                    DomainConstants.TeamRed => "红方",
                    _ when teamId > 0 => $"队伍 {teamId}",
                    _ => "未分组"
                };
                string label = subjectTeam is { } st
                    ? (teamId == st ? $"我方 · {teamName}" : $"敌方 · {teamName}")
                    : teamName;
                bool isRedStyle = subjectTeam is { } st2 ? teamId != st2 : isRedTeam;
                groups.Add(($"t-{m.GameId}-{teamId}", label, members, isRedStyle));
            }
            return groups;
        }

        // Legacy cache fallback lacking absolute Team field
        var allies = participants.Where(p => p.Side != "enemy").ToList();
        var enemies = participants.Where(p => p.Side == "enemy").ToList();
        if (allies.Count > 0)
            groups.Add(($"t-{m.GameId}-ally", "我方", allies, false));
        if (enemies.Count > 0)
            groups.Add(($"t-{m.GameId}-enemy", "敌方", enemies, true));
        return groups;
    }

    private static Node BuildHeaderRow() => new Div
    {
        Class = "lol-mh-thead",
        Children =
        [
            new Text("英雄 / 玩家") { Class = "lol-mh-c-player lol-caption lol-nowrap" },
            new Text("技能") { Class = "lol-mh-c-spells lol-caption lol-nowrap" },
            new Text("符文") { Class = "lol-mh-c-runes lol-caption lol-nowrap" },
            new Text("KDA") { Class = "lol-mh-c-kda lol-caption lol-nowrap" },
            new Text("补刀") { Class = "lol-mh-c-cs lol-caption lol-nowrap text-right" },
            new Text("伤害/占比") { Class = "lol-mh-c-bar lol-caption lol-nowrap" },
            new Text("承伤/占比") { Class = "lol-mh-c-bar lol-caption lol-nowrap" },
            new Text("经济") { Class = "lol-mh-c-gold lol-caption lol-nowrap text-right" },
            new Text("视野/眼位") { Class = "lol-mh-c-vis lol-caption lol-nowrap text-right" },
            new Text("治疗") { Class = "lol-mh-c-heal lol-caption lol-nowrap text-right" },
            new Text("装备") { Class = "lol-mh-c-items lol-caption lol-nowrap" }
        ]
    };

    private Node RenderTeamTable(
        MatchSummary m,
        string key,
        string label,
        List<MatchParticipant> rows,
        bool isRedStyle,
        int maxDmg,
        int maxTaken)
    {
        int teamKills = rows.Sum(r => r.Kills);
        int teamDmg = rows.Sum(r => r.DamageDealt);
        int teamTowers = rows.Sum(r => r.TurretKills);

        var rowNodes = new List<Node>(rows.Count + 1) { BuildHeaderRow() };
        for (int ri = 0; ri < rows.Count; ri++)
        {
            MatchParticipant p = rows[ri];
            bool isSelf = IsSubject(p.Puuid);
            bool isTarget = !isSelf && IsExtraHighlight(p.Puuid);
            string rowCls = isSelf
                ? "lol-mh-row lol-mh-row-highlight"
                : isTarget ? "lol-mh-row lol-mh-row-target" : "lol-mh-row";

            double dmgPct = Math.Clamp(p.DamageDealt / (double)maxDmg * 100.0, 0, 100);
            double takenPct = Math.Clamp(p.DamageTaken / (double)maxTaken * 100.0, 0, 100);

            var spells = (p.SummonerSpells ?? []).Take(2).ToList();
            var runes = (p.Runes ?? []).Take(2).ToList();
            var pSlots = LineupPairing.ItemsWithSlots(p.Items, 7);
            var itemNodes = new List<Node>(7);
            for (int si = 0; si < 7; si++)
            {
                ItemSummary? it = pSlots[si];
                itemNodes.Add(it is { Id: > 0 }
                    ? new AssetIcon
                    {
                        Key = $"{key}-it-{ri}-{si}-{it.Id}",
                        Backend = Backend,
                        Kind = "item",
                        AssetId = it.Id,
                        Label = it.Name,
                        Size = "item"
                    }
                    : new Div
                    {
                        Key = $"{key}-it-empty-{ri}-{si}",
                        Class = si == 6 ? "lol-item-slot lol-item-slot-trinket" : "lol-item-slot"
                    });
            }

            var nameBadges = new List<Node>(3)
            {
                new Text(p.DisplayRiotId)
                {
                    Class = isSelf ? "lol-accent text-xs lol-truncate" : isTarget ? "lol-blue text-xs lol-truncate" : "lol-h3 lol-truncate"
                }
            };
            if (isSelf)
                nameBadges.Add(new Div { Key = $"{key}-self-{ri}", Class = "lol-tag lol-tag-accent", Children = [new Text("本人")] });
            else if (isTarget)
                nameBadges.Add(new Div { Key = $"{key}-tgt-{ri}", Class = "lol-tag lol-tag-info", Children = [new Text("当前")] });
            if (p.IsBot)
                nameBadges.Add(new Div { Key = $"{key}-bot-{ri}", Class = "lol-tag lol-tag-warning", Children = [new Text("人机")] });

            rowNodes.Add(new Div
            {
                Key = $"{key}-r-{ri}-{p.Puuid}-{p.ChampionId}",
                Class = rowCls,
                Children =
                [
                    new Div
                    {
                        Class = "lol-mh-c-player lol-row-tight min-w-0",
                        Children =
                        [
                            new AssetIcon
                            {
                                Key = $"{key}-pc-{ri}-{p.ChampionId}",
                                Backend = Backend,
                                Kind = "champion",
                                AssetId = p.ChampionId,
                                Label = p.ChampionName,
                                Size = Dense ? "sm" : "md"
                            },
                            new Div
                            {
                                Class = "lol-col-tight min-w-0",
                                Children =
                                [
                                    new Div { Class = "lol-row-tight min-w-0", Children = new NodeList(nameBadges) },
                                    new Text($"{p.ChampionName} · {FormatUtils.PositionLabel(p.Position)}") { Class = "lol-caption lol-truncate" }
                                ]
                            }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-mh-c-spells lol-col-tight items-center justify-center",
                        Children = spells.Count > 0
                            ? new NodeList(spells.Select((sp, i) => (Node)new AssetIcon
                            {
                                Key = $"{key}-sp-{ri}-{i}-{sp.Id}",
                                Backend = Backend,
                                Kind = "spell",
                                AssetId = sp.Id,
                                Label = sp.Name,
                                Size = "xs"
                            }).ToList())
                            : new NodeList([new Text("—") { Class = "lol-caption" }])
                    },
                    new Div
                    {
                        Class = "lol-mh-c-runes lol-col-tight items-center justify-center",
                        Children = runes.Count > 0
                            ? new NodeList(runes.Select((rn, i) => (Node)new AssetIcon
                            {
                                Key = $"{key}-rn-{ri}-{i}-{rn.Id}",
                                Backend = Backend,
                                Kind = "perk",
                                AssetId = rn.Id,
                                Label = rn.Name,
                                Size = "xs",
                                Round = true
                            }).ToList())
                            : new NodeList([new Text("—") { Class = "lol-caption" }])
                    },
                    new Div
                    {
                        Class = "lol-mh-c-kda lol-col-tight",
                        Children =
                        [
                            new Text($"{p.Kills}/{p.Deaths}/{p.Assists}") { Class = "lol-h3 lol-mono" },
                            new Text($"参团 {FormatUtils.PercentOrDash(p.KillParticipation)}") { Class = "lol-caption lol-mono" }
                        ]
                    },
                    new Text(p.Cs.ToString(CultureInfo.InvariantCulture)) { Class = "lol-mh-c-cs lol-caption lol-mono text-right" },
                    new Div
                    {
                        Class = "lol-mh-c-bar lol-col-tight",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-row-between",
                                Children =
                                [
                                    new Text(FormatUtils.CompactNumber(p.DamageDealt)) { Class = "lol-caption lol-mono font-bold" },
                                    new Text($"{Math.Round(p.DamageShare * 100):0}%") { Class = "lol-caption lol-mono" }
                                ]
                            },
                            new Div
                            {
                                Class = "lol-p-bar-track",
                                Children =
                                [
                                    new Div
                                    {
                                        Class = isRedStyle ? "lol-p-bar-fill-red" : "lol-p-bar-fill-blue",
                                        Style = string.Create(CultureInfo.InvariantCulture, $"width:{dmgPct:F1}%;")
                                    }
                                ]
                            }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-mh-c-bar lol-col-tight",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-row-between",
                                Children =
                                [
                                    new Text(FormatUtils.CompactNumber(p.DamageTaken)) { Class = "lol-caption lol-mono" },
                                    new Text($"{Math.Round(p.DamageTakenShare * 100):0}%") { Class = "lol-caption lol-mono" }
                                ]
                            },
                            new Div
                            {
                                Class = "lol-p-bar-track",
                                Children =
                                [
                                    new Div
                                    {
                                        Class = "lol-p-bar-fill-taken",
                                        Style = string.Create(CultureInfo.InvariantCulture, $"width:{takenPct:F1}%;")
                                    }
                                ]
                            }
                        ]
                    },
                    new Text(FormatUtils.CompactGold(p.GoldEarned)) { Class = "lol-mh-c-gold lol-caption lol-mono text-right" },
                    new Div
                    {
                        Class = "lol-mh-c-vis lol-col-tight text-right",
                        Children =
                        [
                            new Text($"{p.WardsPlaced}/{p.WardsKilled}") { Class = "lol-caption lol-mono" },
                            new Text($"分 {p.VisionScore}") { Class = "lol-caption lol-mono" }
                        ]
                    },
                    new Text(FormatUtils.CompactNumber(p.Heal)) { Class = "lol-mh-c-heal lol-caption lol-mono text-right" },
                    new Div { Class = "lol-mh-c-items lol-row-tight", Children = new NodeList(itemNodes) }
                ]
            });
        }

        string tableCls = Dense ? "lol-mh-table lol-mpt-dense" : "lol-mh-table";
        return new Div
        {
            Key = key,
            Class = isRedStyle ? "lol-mh-team-group lol-mh-team-red" : "lol-mh-team-group lol-mh-team-blue",
            Children =
            [
                new Div
                {
                    Class = "lol-mh-team-head",
                    Children =
                    [
                        new Text($"{label} · {rows.Count} 人") { Class = isRedStyle ? "lol-red font-bold" : "lol-blue font-bold" },
                        new Text($"{teamKills} 击杀 · {FormatUtils.CompactNumber(teamDmg)} 伤害 · {teamTowers} 座防御塔") { Class = "lol-caption lol-mono" }
                    ]
                },
                new Div
                {
                    Class = "lol-mh-table-scroll",
                    Children = [new Div { Class = tableCls, Children = new NodeList(rowNodes) }]
                }
            ]
        };
    }

    protected override Node Build()
    {
        MatchSummary m = Match;
        var groups = GroupTeams(m);
        if (groups.Count == 0)
            return new Text("该对局暂无参与者明细。") { Class = "lol-caption" };

        int maxDmg = Math.Max(1, m.Participants.Select(p => p.DamageDealt).DefaultIfEmpty(0).Max());
        int maxTaken = Math.Max(1, m.Participants.Select(p => p.DamageTaken).DefaultIfEmpty(0).Max());

        var children = groups
            .Select(g => RenderTeamTable(m, g.Key, g.Label, g.Players, g.IsRedStyle, maxDmg, maxTaken))
            .ToList();

        return new Div
        {
            Class = "lol-col gap-2",
            Children = new NodeList(children)
        };
    }
}
