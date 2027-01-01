using AwA.Arc;
using AwAUI.Svg;
using AwAUI.UI;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Centered empty state with optional icon well, title, description, and action button.
/// </summary>
public sealed partial class EmptyStateView : Component
{
    public SvgDocument? Icon { get; set; }
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public string? ActionLabel { get; set; }
    public ButtonVariant ActionVariant { get; set; } = ButtonVariant.Secondary;
    public Action? OnAction { get; set; }

    protected override bool PropsEqual(Component other) => other is EmptyStateView o
        && ReferenceEquals(Icon, o.Icon)
        && string.Equals(Title, o.Title, StringComparison.Ordinal)
        && string.Equals(Description, o.Description, StringComparison.Ordinal)
        && string.Equals(ActionLabel, o.ActionLabel, StringComparison.Ordinal)
        && ActionVariant == o.ActionVariant
        && (OnAction is null) == (o.OnAction is null);

    protected override void AdoptProps(Component other)
    {
        var o = (EmptyStateView)other;
        Icon = o.Icon;
        Title = o.Title;
        Description = o.Description;
        ActionLabel = o.ActionLabel;
        ActionVariant = o.ActionVariant;
        OnAction = o.OnAction;
    }

    protected override Node Build()
    {
        var children = new List<Node>(4);
        if (Icon is not null)
        {
            children.Add(new Div
            {
                Class = "lol-icon-well",
                Children = [new Icon(Icon) { Size = "20px" }]
            });
        }
        if (!string.IsNullOrWhiteSpace(Title))
            children.Add(new Text(Title) { Class = "lol-h2" });
        if (!string.IsNullOrWhiteSpace(Description))
            children.Add(new Text(Description) { Class = "lol-caption" });
        if (!string.IsNullOrWhiteSpace(ActionLabel) && OnAction is { } onAction)
        {
            children.Add(new AwA.Arc.Button
            {
                Variant = ActionVariant,
                Size = ControlSize.Small,
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    onAction();
                },
                Children = [new Text(ActionLabel)]
            });
        }

        return new Div
        {
            Class = "lol-empty",
            Children = new NodeList(children)
        };
    }
}
