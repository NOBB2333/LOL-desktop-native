using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Aligned horizontal encounter row:
/// [队友/对手 tag + queue] | 他: icon + pos/champ + KDA | vs 我: icon + pos/champ + KDA | [result badge + date/time + chevron].
/// </summary>
public sealed partial class EncounterMatchRow : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public EncounterRecord Record { get; set; } = null!;
    public bool ShowSelf { get; set; } = true;
    public Action? OnClick { get; set; }

    protected override bool PropsEqual(Component other) => other is EncounterMatchRow o
        && ReferenceEquals(Backend, o.Backend)
        && Record.GameId == o.Record.GameId
        && string.Equals(Record.Puuid, o.Record.Puuid, StringComparison.Ordinal)
        && string.Equals(Record.Side, o.Record.Side, StringComparison.Ordinal)
        && string.Equals(Record.Result, o.Record.Result, StringComparison.Ordinal)
        && string.Equals(Record.EncounteredAt, o.Record.EncounteredAt, StringComparison.Ordinal)
        && string.Equals(Record.Position, o.Record.Position, StringComparison.Ordinal)
        && string.Equals(Record.SelfPosition, o.Record.SelfPosition, StringComparison.Ordinal)
        && string.Equals(Record.QueueName, o.Record.QueueName, StringComparison.Ordinal)
        && Record.QueueId == o.Record.QueueId
        && Record.ChampionId == o.Record.ChampionId
        && Record.SelfChampionId == o.Record.SelfChampionId
        && Record.Kills == o.Record.Kills
        && Record.Deaths == o.Record.Deaths
        && Record.Assists == o.Record.Assists
        && Record.SelfKills == o.Record.SelfKills
        && Record.SelfDeaths == o.Record.SelfDeaths
        && Record.SelfAssists == o.Record.SelfAssists
        && Record.Win == o.Record.Win
        && Record.SelfWin == o.Record.SelfWin
        && Record.LiveSnapshot == o.Record.LiveSnapshot
        && ShowSelf == o.ShowSelf
        && (OnClick is null) == (o.OnClick is null);

    protected override void AdoptProps(Component other)
    {
        var o = (EncounterMatchRow)other;
        Backend = o.Backend;
        Record = o.Record;
        ShowSelf = o.ShowSelf;
        OnClick = o.OnClick;
    }

    private static string KdaOrDash(int? k, int? d, int? a) =>
        k is not null && d is not null && a is not null ? $"{k}/{d}/{a}" : "—";

    private static string ResolveResult(EncounterRecord r)
    {
        if (!string.IsNullOrWhiteSpace(r.Result)) return r.Result;
        if (r.SelfWin is true) return "胜利";
        if (r.SelfWin is false) return "失败";
        if (r.Win is true) return r.Side == "enemy" ? "失败" : "胜利";
        if (r.Win is false) return r.Side == "enemy" ? "胜利" : "失败";
        return "—";
    }

    private static string? FormatPosOrNull(string? pos)
    {
        if (string.IsNullOrWhiteSpace(pos)) return null;
        string trimmed = pos.Trim();
        if (trimmed.Equals("NONE", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("INVALID", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase))
            return null;
        string label = FormatUtils.PositionLabel(trimmed);
        return label == "未知" ? null : label;
    }

    private static string FormatTimestampText(string? iso)
    {
        string shortDt = FormatUtils.ShortDateTime(iso);
        string rel = FormatUtils.RelativeTime(iso);
        if (shortDt == "—") return rel;
        if (rel == "—" || shortDt.Contains(rel, StringComparison.Ordinal)) return shortDt;
        return $"{shortDt} · {rel}";
    }

    private static Node BuildChampTitle(string? position, string championName)
    {
        string? posLabel = FormatPosOrNull(position);
        if (posLabel is null)
            return new Text(championName) { Class = "lol-caption font-semibold lol-truncate" };
        return new Div
        {
            Class = "lol-row-tight min-w-0",
            Children =
            [
                new Text(posLabel) { Class = "lol-caption shrink-0" },
                new Text(championName) { Class = "lol-caption font-semibold lol-truncate" }
            ]
        };
    }

    protected override Node Build()
    {
        EncounterRecord r = Record;
        bool isEnemy = string.Equals(r.Side, "enemy", StringComparison.OrdinalIgnoreCase);
        string queueText = !string.IsNullOrWhiteSpace(r.QueueName)
            ? r.QueueName
            : r.QueueId is > 0 ? $"队列 {r.QueueId}" : "常规对局";

        var metaTags = new List<Node>(2)
        {
            new Div
            {
                Key = $"emr-side-{r.GameId}",
                Class = isEnemy ? "lol-tag lol-tag-negative" : "lol-tag lol-tag-info",
                Children = [new Text(isEnemy ? "对手" : "队友")]
            }
        };
        if (r.LiveSnapshot)
            metaTags.Add(new Div { Key = $"emr-live-{r.GameId}", Class = "lol-tag lol-tag-warning", Children = [new Text("实时")] });

        var colMeta = new Div
        {
            Key = "col-meta",
            Class = "lol-col-tight min-w-0",
            Children =
            [
                new Div { Class = "lol-row-tight shrink-0", Children = new NodeList(metaTags) },
                new Text(queueText) { Class = "lol-caption lol-truncate" }
            ]
        };

        string otherChampName = string.IsNullOrWhiteSpace(r.ChampionName) ? "未知英雄" : r.ChampionName;
        var colOther = new Div
        {
            Key = "col-other",
            Class = "lol-row-tight min-w-0",
            Children =
            [
                new Text("他") { Class = "lol-caption shrink-0" },
                new AssetIcon
                {
                    Key = $"emr-other-ic-{r.GameId}-{r.ChampionId}",
                    Backend = Backend,
                    Kind = "champion",
                    AssetId = r.ChampionId,
                    Label = otherChampName,
                    Size = "sm"
                },
                new Div
                {
                    Class = "lol-col-tight min-w-0",
                    Children =
                    [
                        BuildChampTitle(r.Position, otherChampName),
                        new Text(KdaOrDash(r.Kills, r.Deaths, r.Assists)) { Class = "lol-caption lol-mono" }
                    ]
                }
            ]
        };

        string resultText = ResolveResult(r);
        bool isWin = resultText == "胜利";
        bool isLoss = resultText == "失败";
        string badgeText = isWin ? "胜" : isLoss ? "负" : "—";
        string badgeCls = isWin ? "lol-recent-badge lol-recent-badge-win"
            : isLoss ? "lol-recent-badge lol-recent-badge-loss"
            : "lol-recent-badge lol-enc-badge-unknown";
        string resultCls = isWin ? "lol-win text-xs lol-nowrap"
            : isLoss ? "lol-red text-xs lol-nowrap"
            : "lol-caption lol-nowrap";

        var outcomeTopChildren = new List<Node>(3)
        {
            new Div { Class = badgeCls, Children = [new Text(badgeText)] },
            new Text(resultText) { Class = resultCls }
        };
        if (OnClick is not null)
        {
            outcomeTopChildren.Add(new Div
            {
                Class = "lol-enc-hint",
                Children =
                [
                    new Text("明细"),
                    new Icon(ArcIcons.ChevronRight) { Size = "12px" }
                ]
            });
        }

        var colOutcome = new Div
        {
            Key = "col-outcome",
            Class = "lol-col-tight items-end shrink-0",
            Children =
            [
                new Div { Class = "lol-row-tight", Children = new NodeList(outcomeTopChildren) },
                new Text(FormatTimestampText(r.EncounteredAt)) { Class = "lol-enc-time lol-mono" }
            ]
        };

        var gridChildren = new List<Node>(4) { colMeta, colOther };
        if (ShowSelf)
        {
            bool hasSelfChamp = r.SelfChampionId is > 0 || !string.IsNullOrWhiteSpace(r.SelfChampionName);
            string selfChampName = string.IsNullOrWhiteSpace(r.SelfChampionName) ? "—" : r.SelfChampionName;
            var colSelf = new Div
            {
                Key = "col-self",
                Class = "lol-row-tight min-w-0",
                Children =
                [
                    new Text("vs 我") { Class = "lol-caption shrink-0 lol-nowrap" },
                    hasSelfChamp
                        ? new AssetIcon
                        {
                            Key = $"emr-self-ic-{r.GameId}-{r.SelfChampionId ?? 0}",
                            Backend = Backend,
                            Kind = "champion",
                            AssetId = r.SelfChampionId ?? 0,
                            Label = selfChampName,
                            Size = "sm"
                        }
                        : new Div { Class = "lol-icon-frame lol-icon-sm", Children = [new Text("—") { Class = "lol-caption" }] },
                    new Div
                    {
                        Class = "lol-col-tight min-w-0",
                        Children =
                        [
                            BuildChampTitle(r.SelfPosition, selfChampName),
                            new Text(KdaOrDash(r.SelfKills, r.SelfDeaths, r.SelfAssists)) { Class = "lol-caption lol-mono" }
                        ]
                    }
                ]
            };
            gridChildren.Add(colSelf);
        }
        gridChildren.Add(colOutcome);

        string cls = ShowSelf ? "lol-enc-row-grid" : "lol-enc-row-grid lol-enc-row-grid-noself";
        if (isWin) cls += " lol-enc-row-win";
        else if (isLoss) cls += " lol-enc-row-loss";
        if (OnClick is not null) cls += " lol-enc-row-clickable";

        return new Div
        {
            Class = cls,
            OnClick = OnClick is { } click
                ? ev =>
                {
                    ev.StopPropagation();
                    click();
                }
                : null,
            Children = new NodeList(gridChildren)
        };
    }
}
