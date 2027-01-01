using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Non-overlay in-game respawn monitor card pinned strictly inside the right tactical rail.
/// </summary>
public sealed partial class LiveRespawnCard : Component
{
    public LiveRespawnStatus? Respawn { get; set; }

    protected override bool PropsEqual(Component other) => other is LiveRespawnCard o
        && Equals(Respawn, o.Respawn);

    protected override void AdoptProps(Component other)
    {
        Respawn = ((LiveRespawnCard)other).Respawn;
    }

    protected override Node Build()
    {
        LiveRespawnStatus? r = Respawn;
        if (r is null)
            return new Div();

        string clock = FormatUtils.ClockOf(r.GameTimeSeconds);
        string champ = string.IsNullOrWhiteSpace(r.ChampionName) ? "当前英雄" : r.ChampionName;

        var header = new Div
        {
            Class = "lol-row-between",
            Children =
            [
                new Div
                {
                    Class = "lol-row-tight",
                    Children =
                    [
                        new StatusDot
                        {
                            Tone = r.IsDead ? StatusDotTone.Danger : StatusDotTone.Success,
                            Pulse = r.IsDead,
                            Size = StatusDotSize.Sm,
                            ShowLabel = false
                        },
                        new Text("局内状态 · 复活监控") { Class = "lol-h3" }
                    ]
                },
                new Text(clock) { Class = "lol-caption lol-mono" }
            ]
        };

        if (r.IsDead)
        {
            double remain = Math.Max(0, r.RespawnRemainingSeconds);
            double total = r.TotalRespawnSeconds > 0 ? r.TotalRespawnSeconds : Math.Max(1.0, remain);
            double pct = Math.Clamp(remain / total * 100.0, 0, 100);
            string timerText = string.Create(CultureInfo.InvariantCulture, $"{remain:F1}s / {total:0}s");

            return new Div
            {
                Class = "lol-respawn-card lol-respawn-card-dead",
                Children =
                [
                    header,
                    new Div
                    {
                        Class = "lol-row-between items-baseline",
                        Children =
                        [
                            new Text(timerText) { Class = "lol-respawn-timer lol-mono lol-red" },
                            new Text("等待复活") { Class = "lol-caption lol-red" }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-respawn-track",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-respawn-fill",
                                Style = string.Create(CultureInfo.InvariantCulture, $"width:{pct:F1}%;")
                            }
                        ]
                    },
                    new Text($"{champ} · Lv.{r.Level}") { Class = "lol-caption lol-mono" }
                ]
            };
        }

        return new Div
        {
            Class = "lol-respawn-card",
            Children =
            [
                header,
                new Div
                {
                    Class = "lol-row-between flex-wrap",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-pill lol-pill-win",
                            Children = [new Text($"存活中 · Lv.{r.Level} · {clock}") { Class = "lol-mono" }]
                        },
                        new Text(champ) { Class = "lol-caption lol-truncate" }
                    ]
                }
            ]
        };
    }
}
