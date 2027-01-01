using AwA.Arc;
using AwAUI.Svg;
using AwAUI.UI;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Two-click inline confirmation button with optional cancel button, hint text,
/// and automatic disarm timer cleaned up cleanly on unmount.
/// </summary>
public sealed partial class ConfirmActionButton : Component
{
    public string Label { get; set; } = "";
    public string ConfirmLabel { get; set; } = "确认";
    public string? ConfirmHint { get; set; }
    public SvgDocument? Icon { get; set; }
    public ButtonVariant Variant { get; set; } = ButtonVariant.Ghost;
    public ControlSize Size { get; set; } = ControlSize.Small;
    public bool Disabled { get; set; }
    public bool ShowCancel { get; set; } = true;
    public int AutoDisarmMs { get; set; } = 4000;
    public Action? OnConfirm { get; set; }

    protected override bool PropsEqual(Component other) => other is ConfirmActionButton o
        && string.Equals(Label, o.Label, StringComparison.Ordinal)
        && string.Equals(ConfirmLabel, o.ConfirmLabel, StringComparison.Ordinal)
        && string.Equals(ConfirmHint, o.ConfirmHint, StringComparison.Ordinal)
        && ReferenceEquals(Icon, o.Icon)
        && Variant == o.Variant
        && Size == o.Size
        && Disabled == o.Disabled
        && ShowCancel == o.ShowCancel
        && AutoDisarmMs == o.AutoDisarmMs;

    protected override void AdoptProps(Component other)
    {
        var o = (ConfirmActionButton)other;
        Label = o.Label;
        ConfirmLabel = o.ConfirmLabel;
        ConfirmHint = o.ConfirmHint;
        Icon = o.Icon;
        Variant = o.Variant;
        Size = o.Size;
        Disabled = o.Disabled;
        ShowCancel = o.ShowCancel;
        AutoDisarmMs = o.AutoDisarmMs;
        OnConfirm = o.OnConfirm;
        if (Disabled && _armed.Peek())
            Disarm();
    }

    private readonly State<bool> _armed = new(false);
    private UiTimer? _disarmTimer;
    private bool _mounted;

    protected override void OnMount() => _mounted = true;

    protected override void OnUnmount()
    {
        _mounted = false;
        DisposeTimer();
    }

    private void DisposeTimer()
    {
        if (_disarmTimer is not null)
        {
            _disarmTimer.Stop();
            _disarmTimer.Tick -= OnDisarmTick;
            _disarmTimer.Dispose();
            _disarmTimer = null;
        }
    }

    private void OnDisarmTick(object? sender, EventArgs e)
    {
        _disarmTimer?.Stop();
        if (_mounted && _armed.Peek())
            _armed.Value = false;
    }

    private void Arm()
    {
        if (Disabled) return;
        _armed.Value = true;
        if (AutoDisarmMs <= 0) return;

        int intervalMs = Math.Max(500, AutoDisarmMs);
        if (_disarmTimer is null)
        {
            _disarmTimer = new UiTimer { Interval = TimeSpan.FromMilliseconds(intervalMs) };
            _disarmTimer.Tick += OnDisarmTick;
        }
        else
        {
            _disarmTimer.Stop();
            _disarmTimer.Interval = TimeSpan.FromMilliseconds(intervalMs);
        }
        _disarmTimer.Start();
    }

    private void Disarm()
    {
        _disarmTimer?.Stop();
        if (_armed.Peek())
            _armed.Value = false;
    }

    private void Confirm()
    {
        _disarmTimer?.Stop();
        _armed.Value = false;
        if (!Disabled)
            OnConfirm?.Invoke();
    }

    protected override Node Build()
    {
        bool armed = _armed.Value && !Disabled;
        if (!armed)
        {
            var idleChildren = new List<Node>(2);
            if (Icon is not null)
                idleChildren.Add(new Icon(Icon) { Size = "13px" });
            if (!string.IsNullOrEmpty(Label))
                idleChildren.Add(new Text(Label));

            return new AwA.Arc.Button
            {
                Variant = Variant,
                Size = Size,
                Disabled = Disabled,
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    Arm();
                },
                Children = new NodeList(idleChildren)
            };
        }

        var rowChildren = new List<Node>(2)
        {
            new AwA.Arc.Button
            {
                Key = "cab-confirm",
                Variant = ButtonVariant.Danger,
                Size = Size,
                Disabled = Disabled,
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    Confirm();
                },
                Children = [new Text(ConfirmLabel)]
            }
        };

        if (ShowCancel)
        {
            rowChildren.Add(new AwA.Arc.Button
            {
                Key = "cab-cancel",
                Variant = ButtonVariant.Ghost,
                Size = Size,
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    Disarm();
                },
                Children = [new Text("取消")]
            });
        }

        if (string.IsNullOrWhiteSpace(ConfirmHint))
        {
            return new Div
            {
                Class = "lol-confirm-group",
                Children = new NodeList(rowChildren)
            };
        }

        return new Div
        {
            Class = "lol-col-tight",
            Children =
            [
                new Div { Class = "lol-confirm-group", Children = new NodeList(rowChildren) },
                new Text(ConfirmHint) { Class = "lol-caption lol-amber" }
            ]
        };
    }
}
