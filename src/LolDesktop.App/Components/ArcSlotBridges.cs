using AwA.Arc;
using AwAUI.Svg;
using AwAUI.UI;

namespace LolDesktop.App.Shell.Components;

/// <summary>Declarative trigger adapter over AwA.Arc DropdownMenu for .awaui markup.</summary>
public sealed partial class MenuDropdownButton : Component
{
    public string Label { get; set; } = "操作";
    public SvgDocument? Icon { get; set; }
    public ButtonVariant Variant { get; set; } = ButtonVariant.Secondary;
    public ControlSize Size { get; set; } = ControlSize.Small;
    public bool Disabled { get; set; }
    public IReadOnlyList<ArcMenuItem> Items { get; set; } = [];

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (MenuDropdownButton)other;
        Label = o.Label;
        Icon = o.Icon;
        Variant = o.Variant;
        Size = o.Size;
        Disabled = o.Disabled;
        Items = o.Items;
    }

    protected override Node Build()
    {
        var children = new List<Node>();
        if (Icon is not null) children.Add(new Icon(Icon) { Size = "13px" });
        children.Add(new Text(Label));
        children.Add(new Icon(ArcIcons.ChevronDown) { Size = "12px" });

        return new DropdownMenu
        {
            Items = Items,
            Trigger = new AwA.Arc.Button
            {
                Variant = Variant,
                Size = Size,
                Disabled = Disabled,
                Children = new NodeList(children)
            }
        };
    }
}

/// <summary>Simple children-forwarding scrollable container for .awaui pages.</summary>
public sealed partial class ScrollPane : Component
{
    public string? Class { get; set; }
    public NodeList Children { get; set; } = [];

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (ScrollPane)other;
        Class = o.Class;
        Children = o.Children;
    }

    protected override Node Build() => new Div
    {
        Class = string.IsNullOrWhiteSpace(Class) ? "lol-scroll" : Class,
        Children = Children
    };
}
