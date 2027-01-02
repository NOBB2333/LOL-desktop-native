using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Topbar quick chat-presence switcher: availability status dot, custom status message editor,
/// and one-click preset chips persisted in AppConfig.StatusMessagePresets.
/// </summary>
public sealed partial class PresenceQuickMenu : Component
{
    public AppState State { get; set; } = null!;

    protected override bool PropsEqual(Component other) => other is PresenceQuickMenu o
        && ReferenceEquals(State, o.State);

    protected override void AdoptProps(Component other)
    {
        var o = (PresenceQuickMenu)other;
        State = o.State;
    }

    private sealed record AvailOption(string Key, string Label, StatusDotTone Tone, string Desc, bool IsMobile = false);

    private static readonly IReadOnlyList<AvailOption> _availOptions =
    [
        new("chat", "在线", StatusDotTone.Success, "对好友正常显示在线"),
        new("away", "离开", StatusDotTone.Warning, "显示为黄色离开状态"),
        new("dnd", "勿扰", StatusDotTone.Danger, "显示为红色忙碌/勿扰"),
        new("mobile", "掌盟", StatusDotTone.Neutral, "显示为掌上英雄联盟在线", IsMobile: true),
        new("offline", "隐身", StatusDotTone.Neutral, "对好友显示为离线")
    ];

    private readonly State<bool> _open = new(false);
    private readonly State<bool> _busy = new(false);
    private readonly State<string> _draftMsg = new("");
    private readonly State<string?> _error = new((string?)null);
    private ILolBackend? _loadedBackend;
    private bool _draftSynced;
    private bool _mounted;

    protected override void OnMount()
    {
        _mounted = true;
        EnsureLoaded();
    }

    protected override void OnUnmount() => _mounted = false;

    private static AvailOption ResolveOption(string? availability)
    {
        string norm = (availability ?? "chat").Trim().ToLowerInvariant();
        foreach (AvailOption opt in _availOptions)
        {
            if (string.Equals(opt.Key, norm, StringComparison.Ordinal))
                return opt;
        }
        return _availOptions[0];
    }

    private void EnsureLoaded()
    {
        if (!_mounted || State is null) return;
        ILolBackend backend = State.Backend;
        if (ReferenceEquals(_loadedBackend, backend) && State.MyPresence.Peek() is not null)
        {
            if (!_draftSynced)
            {
                _draftMsg.Value = State.MyPresence.Peek()?.StatusMessage ?? "";
                _draftSynced = true;
            }
            return;
        }
        if (ReferenceEquals(_loadedBackend, backend)) return;
        _loadedBackend = backend;
        LoadPresence(syncDraft: true);
    }

    private void LoadPresence(bool syncDraft)
    {
        if (!_mounted || State is null) return;
        ILolBackend backend = State.Backend;
        _ = Task.Run(async () =>
        {
            ChatPresenceState? res = null;
            string? err = null;
            try
            {
                res = await backend.GetMyPresenceAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                err = ex.Message;
            }

            UiDispatcher.Post(() =>
            {
                if (!_mounted || !ReferenceEquals(State.Backend, backend)) return;
                if (res is not null)
                {
                    State.MyPresence.Value = res;
                    if (syncDraft || !_draftSynced)
                    {
                        _draftMsg.Value = res.StatusMessage ?? "";
                        _draftSynced = true;
                    }
                    _error.Value = null;
                }
                else if (err is not null)
                {
                    _error.Value = err;
                }
            });
        });
    }

    private void ApplyPresence(string availability, string statusMessage, string successLabel)
    {
        if (_busy.Peek() || State is null) return;
        ChatPresenceState? current = State.MyPresence.Peek();
        var next = new ChatPresenceState(
            availability,
            statusMessage ?? "",
            current?.RankedTier,
            current?.RankedDivision);

        _busy.Value = true;
        _error.Value = null;
        ILolBackend backend = State.Backend;

        _ = Task.Run(async () =>
        {
            ClientActionResult res;
            try
            {
                res = await backend.UpdateMyPresenceAsync(next).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                res = new ClientActionResult(false, $"更新状态失败：{ex.Message}");
            }

            UiDispatcher.Post(() =>
            {
                if (!_mounted) return;
                _busy.Value = false;
                if (res.Ok)
                {
                    State.MyPresence.Value = next;
                    _draftMsg.Value = next.StatusMessage;
                    _draftSynced = true;
                    _error.Value = null;
                    AppHost.Toast(successLabel, res.Message, ToastTone.Success);
                }
                else
                {
                    _error.Value = res.Message;
                    AppHost.Toast("在线状态更新失败", res.Message, ToastTone.Warning);
                }
            });
        });
    }

    protected override Node Build()
    {
        // Track backend mode switches and config preset updates cleanly without triggering I/O synchronously.
        _ = State.CurrentMode.Value;
        _ = State.StateRev.Value;
        ChatPresenceState? presence = State.MyPresence.Value;
        if (!ReferenceEquals(_loadedBackend, State.Backend))
        {
            UiDispatcher.Post(EnsureLoaded);
        }

        AvailOption active = ResolveOption(presence?.Availability);
        bool open = _open.Value;
        bool busy = _busy.Value;
        string? err = _error.Value;
        IReadOnlyList<string> presets = State.Config.StatusMessagePresets ?? [];

        var triggerChildren = new List<Node>(2)
        {
            active.IsMobile
                ? new Div { Key = "pqm-dot-m", Class = "lol-presence-dot lol-presence-dot-mobile" }
                : new StatusDot { Key = "pqm-dot", Tone = active.Tone, Size = StatusDotSize.Sm, ShowLabel = false },
            new Text(active.Label) { Class = "lol-caption font-semibold lol-nowrap" }
        };

        var trigger = new Div
        {
            Key = "pqm-trigger",
            Class = open ? "lol-presence-trigger lol-presence-trigger-open" : "lol-presence-trigger",
            OnClick = ev =>
            {
                ev.StopPropagation();
                bool nextOpen = !_open.Peek();
                _open.Value = nextOpen;
                if (nextOpen)
                {
                    _draftSynced = false;
                    LoadPresence(syncDraft: true);
                }
            },
            Children = new NodeList(triggerChildren)
        };

        if (!open)
            return trigger;

        var availButtons = new List<Node>(_availOptions.Count);
        for (int i = 0; i < _availOptions.Count; i++)
        {
            AvailOption opt = _availOptions[i];
            bool isSelected = string.Equals(opt.Key, active.Key, StringComparison.Ordinal);
            availButtons.Add(new Div
            {
                Key = $"pqm-opt-{opt.Key}",
                Class = isSelected ? "lol-presence-opt lol-presence-opt-active" : "lol-presence-opt",
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    if (!busy)
                        ApplyPresence(opt.Key, _draftMsg.Peek(), $"已切换为「{opt.Label}」");
                },
                Children =
                [
                    opt.IsMobile
                        ? new Div { Key = $"pqm-od-{opt.Key}", Class = "lol-presence-dot lol-presence-dot-mobile" }
                        : new StatusDot { Key = $"pqm-od-{opt.Key}", Tone = opt.Tone, Size = StatusDotSize.Sm, ShowLabel = false },
                    new Text(opt.Label) { Class = "lol-caption font-semibold lol-nowrap" }
                ]
            });
        }

        var presetNodes = new List<Node>(presets.Count);
        for (int i = 0; i < presets.Count; i++)
        {
            string presetText = presets[i];
            if (string.IsNullOrWhiteSpace(presetText)) continue;
            presetNodes.Add(new Div
            {
                Key = $"pqm-preset-{i}",
                Class = "lol-presence-preset",
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    if (!busy)
                    {
                        _draftMsg.Value = presetText;
                        ApplyPresence(active.Key, presetText, "已应用预设签名");
                    }
                },
                Children = [new Text(presetText) { Class = "lol-caption lol-truncate" }]
            });
        }

        var body = new List<Node>
        {
            new Div
            {
                Class = "lol-row-between",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-tight",
                        Children =
                        [
                            new Text("在线状态与签名") { Class = "lol-h3" },
                            busy ? new Text("同步中…") { Class = "lol-caption" } : new Div()
                        ]
                    },
                    new AwA.Arc.Button
                    {
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        OnClick = ev => { ev.StopPropagation(); _open.Value = false; },
                        Children = [new Icon(ArcIcons.X) { Size = "13px" }]
                    }
                ]
            },
            new Div
            {
                Class = "lol-presence-grid",
                Children = new NodeList(availButtons)
            },
            new Div
            {
                Class = "lol-col-tight",
                Children =
                [
                    new Text("个性签名（状态消息）") { Class = "lol-caption" },
                    new Div
                    {
                        Class = "lol-row-tight",
                        Children =
                        [
                            new AwA.Arc.Input
                            {
                                Value = _draftMsg.Value,
                                Placeholder = "输入好友可见的状态签名…",
                                Size = ControlSize.Small,
                                Class = "lol-grow",
                                ValueChanged = v => _draftMsg.Value = v
                            },
                            new AwA.Arc.Button
                            {
                                Variant = ButtonVariant.Primary,
                                Size = ControlSize.Small,
                                Disabled = busy,
                                OnClick = ev =>
                                {
                                    ev.StopPropagation();
                                    ApplyPresence(active.Key, _draftMsg.Peek(), "已更新签名");
                                },
                                Children = [new Text("应用签名")]
                            }
                        ]
                    }
                ]
            }
        };

        if (presetNodes.Count > 0)
        {
            body.Add(new Div
            {
                Class = "lol-col-tight",
                Children =
                [
                    new Text("快捷预设") { Class = "lol-caption" },
                    new Div
                    {
                        Class = "lol-row-wrap",
                        Style = "gap:5px;",
                        Children = new NodeList(presetNodes)
                    }
                ]
            });
        }

        if (!string.IsNullOrWhiteSpace(err))
        {
            body.Add(new Div
            {
                Class = "lol-banner-amber",
                Children = [new Text(err) { Class = "lol-caption lol-amber lol-grow" }]
            });
        }

        return new Div
        {
            Class = "lol-presence-anchor",
            Children =
            [
                trigger,
                new Div
                {
                    Style = "position:fixed;top:0;left:0;right:0;bottom:0;z-index:825;background:transparent;",
                    OnClick = ev => { ev.StopPropagation(); _open.Value = false; }
                },
                new Div
                {
                    Class = "lol-presence-dropdown",
                    OnClick = ev => ev.StopPropagation(),
                    Children = new NodeList(body)
                }
            ]
        };
    }
}
