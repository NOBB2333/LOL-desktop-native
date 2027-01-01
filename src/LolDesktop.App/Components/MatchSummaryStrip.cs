using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Matches;

namespace LolDesktop.App.Shell.Components;

public sealed partial class MatchSummaryStrip : Component
{
    public MatchTimeline Timeline { get; set; } = null!;
    public IReadOnlyList<TeamfightSummary> Fights { get; set; } = [];

    protected override bool PropsEqual(Component other) => other is MatchSummaryStrip o
        && ReferenceEquals(Timeline, o.Timeline)
        && ReferenceEquals(Fights, o.Fights);

    protected override void AdoptProps(Component other)
    {
        var o = (MatchSummaryStrip)other;
        Timeline = o.Timeline;
        Fights = o.Fights;
    }

    protected override Node Build()
    {
        MatchTimelineEvent? fb = Timeline.Events
            .Where(e => e.Type == "CHAMPION_KILL")
            .OrderBy(e => e.Seconds)
            .FirstOrDefault();
        int blueKills = Timeline.Events.Count(e => e.Type == "CHAMPION_KILL" && e.Team == DomainConstants.TeamBlue);
        int redKills = Timeline.Events.Count(e => e.Type == "CHAMPION_KILL" && e.Team == DomainConstants.TeamRed);

        var multiKills = Fights.SelectMany(f => f.MultiKills).OrderByDescending(m => m.Count).Take(3).ToList();
        string mkText = multiKills.Count > 0
            ? string.Join(" · ", multiKills.Select(m => $"{m.Label} ({FormatUtils.ClockOf(m.Seconds)})"))
            : "无";

        string fbText = fb is not null
            ? $"{FormatUtils.ClockOf(fb.Seconds)} · {FormatUtils.TeamLabel(fb.Team)}"
            : "—";

        return new Div
        {
            Class = "lol-row-wrap lol-panel-muted",
            Children =
            [
                new Div { Class = "lol-pill", Children = [new Text("首杀") { Class = "lol-caption" }, new Text(fbText) { Class = "lol-h3 lol-mono" }] },
                new Div { Class = "lol-pill", Children = [new Text("击杀") { Class = "lol-caption" }, new Text($"{blueKills} : {redKills}") { Class = "lol-h3 lol-mono" }] },
                new Div { Class = "lol-pill", Children = [new Text("团战") { Class = "lol-caption" }, new Text($"{Fights.Count} 波") { Class = "lol-h3 lol-mono" }] },
                new Div { Class = "lol-pill", Children = [new Text("多杀") { Class = "lol-caption" }, new Text(mkText) { Class = "lol-h3" }] }
            ]
        };
    }
}
