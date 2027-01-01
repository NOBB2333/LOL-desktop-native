using System.Globalization;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Live;

namespace LolDesktop.App.Shell.Components;

public sealed partial class MatchupPanel : Component
{
    public LiveLobby Lobby { get; set; } = null!;

    protected override bool PropsEqual(Component other) => other is MatchupPanel o && ReferenceEquals(Lobby, o.Lobby);

    protected override void AdoptProps(Component other) => Lobby = ((MatchupPanel)other).Lobby;

    private static string BpPhaseLabel(string? phase) => (phase ?? "").Trim().ToUpperInvariant() switch
    {
        "PLANNING" => "准备阶段",
        "BAN_PICK" => "选禁阶段",
        "FINALIZATION" => "最后调整",
        "GAME_STARTING" => "即将开局",
        "" => "",
        var p => p
    };

    private static Node RenderDamageBar(string key, string sideLabel, TeamDamageSummary? dmg)
    {
        if (dmg is null || dmg.KnownCount <= 0)
        {
            return new Div
            {
                Key = key,
                Class = "lol-row-between",
                Children =
                [
                    new Text(sideLabel) { Class = "lol-caption w-10 shrink-0" },
                    new Text("伤害构成未知") { Class = "lol-caption" }
                ]
            };
        }

        double physPct = Math.Clamp(dmg.PhysicalShare * 100.0, 0, 100);
        double magicPct = Math.Clamp(dmg.MagicShare * 100.0, 0, 100);
        string tagCls = dmg.Assessment switch
        {
            "偏物理" => "lol-tag lol-tag-warning",
            "偏魔法" => "lol-tag lol-tag-info",
            "均衡" => "lol-tag lol-tag-positive",
            _ => "lol-tag"
        };

        return new Div
        {
            Key = key,
            Class = "lol-col-tight",
            Children =
            [
                new Div
                {
                    Class = "lol-row-between flex-wrap",
                    Style = "column-gap:6px;row-gap:2px;",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-tight",
                            Children =
                            [
                                new Text(sideLabel) { Class = "lol-caption font-semibold" },
                                new Div { Class = tagCls, Children = [new Text(dmg.Assessment)] }
                            ]
                        },
                        new Text($"AD {physPct:0}% / AP {magicPct:0}%{(dmg.MixedShare > 0.01 ? $" · 混 {dmg.MixedShare * 100:0}%" : "")}")
                        {
                            Class = "lol-caption lol-mono"
                        }
                    ]
                },
                new Div
                {
                    Class = "w-full h-2 rounded-full overflow-hidden flex flex-row",
                    Style = "background:var(--lol-blue);",
                    Children =
                    [
                        new Div
                        {
                            Style = string.Create(CultureInfo.InvariantCulture, $"width:{physPct:F1}%;height:100%;background:var(--lol-amber);")
                        }
                    ]
                }
            ]
        };
    }

    protected override Node Build()
    {
        var report = MatchupAnalyzer.Analyze(Lobby.Ally, Lobby.Enemy);
        double allyPct = report.AllyWinProbability * 100.0;
        double redPct = report.RedWinProbability * 100.0;

        bool hasBp = !string.IsNullOrWhiteSpace(Lobby.BpPhase) || Lobby.BpRemainingSeconds is > 0;
        bool bpActionable = BpTimerLogic.IsActionablePhase(Lobby.BpPhase);
        string bpLabel = BpPhaseLabel(Lobby.BpPhase);
        string bpBadgeText = bpActionable && Lobby.BpRemainingSeconds is > 0
            ? $"{(string.IsNullOrEmpty(bpLabel) ? "BP" : bpLabel)} · {(int)Math.Ceiling(Lobby.BpRemainingSeconds.Value)}s"
            : bpLabel;

        var laneNodes = report.Lanes.Select(l =>
        {
            string cls = l.Edge > MatchupAnalyzer.EvenBand ? "lol-blue text-xs lol-mono"
                : l.Edge < -MatchupAnalyzer.EvenBand ? "lol-red text-xs lol-mono" : "lol-caption lol-mono";
            string delta = l.Edge > MatchupAnalyzer.EvenBand ? "我优"
                : l.Edge < -MatchupAnalyzer.EvenBand ? "敌优" : "均势";
            return new Div
            {
                Key = $"ln-{l.Position}",
                Class = "lol-row-between py-0.5",
                Children =
                [
                    new Text(FormatUtils.PositionLabel(l.Position)) { Class = "lol-caption w-10" },
                    new Text($"{l.AllyScore * 100:0} vs {l.EnemyScore * 100:0}") { Class = "lol-caption lol-mono" },
                    new Text(delta) { Class = cls }
                ]
            };
        }).ToList();

        var focusNodes = report.FocusPoints.Select((fp, i) => new Div
        {
            Key = $"fp-{i}-{fp.Label}",
            Class = "lol-row-tight py-0.5",
            Children =
            [
                new Div { Class = fp.Side == "enemy" ? "lol-tag lol-tag-negative" : fp.Side == "ally" ? "lol-tag lol-tag-positive" : "lol-tag", Children = [new Text(fp.Label)] },
                new Text(fp.Detail) { Class = "lol-caption lol-truncate" }
            ]
        }).ToList();

        var children = new List<Node>
        {
            new Div
            {
                Class = "lol-row-between flex-wrap",
                Children =
                [
                    new Text("对局胜算估算") { Class = "lol-h2" },
                    new Div
                    {
                        Class = "lol-row-tight",
                        Children =
                        [
                            hasBp && !string.IsNullOrEmpty(bpBadgeText)
                                ? new Div
                                {
                                    Class = bpActionable && Lobby.BpRemainingSeconds is > 0 and <= 10
                                        ? "lol-pill lol-pill-red"
                                        : bpActionable ? "lol-pill lol-pill-accent" : "lol-pill lol-pill-amber",
                                    Children = [new Text(bpBadgeText) { Class = "lol-mono" }]
                                }
                                : new Div(),
                            new Text($"{allyPct:0}% / {redPct:0}%") { Class = "lol-h3 lol-mono" }
                        ]
                    }
                ]
            },
            new Div
            {
                Class = "w-full h-2.5 rounded-full overflow-hidden flex flex-row",
                Style = "background:var(--lol-red);",
                Children = [new Div { Style = string.Create(CultureInfo.InvariantCulture, $"width:{allyPct:F1}%;height:100%;background:var(--lol-blue);") }]
            }
        };

        if (Lobby.BlueDamage is { KnownCount: > 0 } || Lobby.RedDamage is { KnownCount: > 0 })
        {
            children.Add(new Div
            {
                Class = "lol-panel-muted gap-1.5 py-1.5 px-2.5",
                Children =
                [
                    new Text("阵容 AD / AP 伤害均衡") { Class = "lol-caption font-semibold" },
                    RenderDamageBar("dmg-blue", "我方", Lobby.BlueDamage),
                    RenderDamageBar("dmg-red", "敌方", Lobby.RedDamage)
                ]
            });
        }

        children.Add(new Div { Class = "lol-col gap-0.5", Children = new NodeList(laneNodes) });
        children.Add(new Div { Class = "lol-col gap-1 pt-1", Children = [new Text("重点关注") { Class = "lol-h3" }, ..focusNodes] });

        return new Div
        {
            Class = "lol-panel gap-2 py-2.5 px-3",
            Children = new NodeList(children)
        };
    }
}
