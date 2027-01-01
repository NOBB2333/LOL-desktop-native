using AwAUI.UI;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Shared page header with title, optional badge strip, subtitle, and right-aligned action slot.
/// </summary>
public sealed partial class PageHeroHeader : Component
{
    public string Title { get; set; } = "";
    public string? Subtitle { get; set; }
    public NodeList? Badges { get; set; }
    public NodeList? Actions { get; set; }
    public bool Framed { get; set; }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (PageHeroHeader)other;
        Title = o.Title;
        Subtitle = o.Subtitle;
        Badges = o.Badges;
        Actions = o.Actions;
        Framed = o.Framed;
    }

    protected override Node Build()
    {
        var titleRowChildren = new List<Node>(2);
        if (!string.IsNullOrEmpty(Title))
            titleRowChildren.Add(new Text(Title) { Class = "lol-h1" });
        if (Badges is { Count: > 0 } badges)
        {
            titleRowChildren.Add(new Div
            {
                Class = "lol-row-wrap",
                Children = badges
            });
        }

        var leftChildren = new List<Node>(2)
        {
            new Div { Class = "lol-row-wrap", Children = new NodeList(titleRowChildren) }
        };
        if (!string.IsNullOrWhiteSpace(Subtitle))
            leftChildren.Add(new Text(Subtitle) { Class = "lol-caption" });

        var rootChildren = new List<Node>(2)
        {
            new Div
            {
                Class = "lol-col-tight min-w-0 lol-grow",
                Children = new NodeList(leftChildren)
            }
        };
        if (Actions is { Count: > 0 } actions)
        {
            rootChildren.Add(new Div
            {
                Class = "lol-row-wrap shrink-0",
                Children = actions
            });
        }

        return new Div
        {
            Class = Framed ? "lol-page-hero lol-page-hero-framed" : "lol-page-hero",
            Children = new NodeList(rootChildren)
        };
    }
}
