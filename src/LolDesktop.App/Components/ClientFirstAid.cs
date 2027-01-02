using AwA.Arc;
using AwAUI.Svg;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Manual client first-aid panel honoring "不可逆/对外可见必须由人按下按钮确认".
/// Layout is tuned to look intentional both in the narrow 284px Live right rail and in the
/// wide Client page: header (icon + title + 手动 pill), a one-line caption, a uniform 3-column
/// row of safe fixes, a uniform 2-column row of high-risk actions, a full-width inline
/// confirmation bar for high-risk actions (second click required, auto-disarms), and a status bar.
/// </summary>
public sealed partial class ClientFirstAid : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public Action<string>? OnStatus { get; set; }

    protected override bool PropsEqual(Component other) => other is ClientFirstAid o && ReferenceEquals(Backend, o.Backend);

    protected override void AdoptProps(Component other)
    {
        var o = (ClientFirstAid)other;
        Backend = o.Backend;
        OnStatus = o.OnStatus;
    }

    private readonly State<bool> _busy = new(false);
    private readonly State<string?> _runningKey = new((string?)null);
    private readonly State<string?> _armedKey = new((string?)null);
    private readonly State<string> _lastResult = new("");
    private readonly State<bool> _lastOk = new(true);
    private UiTimer? _disarmTimer;
    private bool _mounted;

    private const int AutoDisarmMs = 5000;

    protected override void OnMount() => _mounted = true;

    protected override void OnUnmount()
    {
        _mounted = false;
        if (_disarmTimer is not null)
        {
            _disarmTimer.Stop();
            _disarmTimer.Tick -= OnDisarmTick;
            _disarmTimer.Dispose();
            _disarmTimer = null;
        }
    }

    private sealed record FirstAidAction(string Key, string Label, string Hint, SvgDocument Icon, bool Danger);

    // Concise 4-char labels keep every button on one line even at ~80px wide (284px rail).
    private static readonly FirstAidAction[] SafeActions =
    [
        new("reconnect", "重连对局", "客户端显示等待重连时，强制发起一次重连请求", ArcIcons.RefreshCw, false),
        new("play-again", "跳过结算", "跳过结算等待动画，快速返回大厅或重新排队", ArcIcons.RotateCcw, false),
        new("ack-failed-launch", "清除报错", "确认并关闭残留的「启动失败」错误弹窗", ArcIcons.CircleAlert, false)
    ];

    private static readonly FirstAidAction[] DangerActions =
    [
        new("leave-lobby", "退出房间", "立即离开当前匹配或自定义房间；房主将按客户端规则移交或解散", ArcIcons.X, true),
        new("dodge", "秒退选人", "仅英雄选择阶段有效：立即放弃本局并返回大厅，可能触发排队惩罚", ArcIcons.TriangleAlert, true)
    ];

    private static FirstAidAction? Find(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        foreach (FirstAidAction a in SafeActions)
            if (a.Key == key) return a;
        foreach (FirstAidAction a in DangerActions)
            if (a.Key == key) return a;
        return null;
    }

    private void OnDisarmTick(object? sender, EventArgs e)
    {
        _disarmTimer?.Stop();
        if (_mounted && _armedKey.Peek() is not null)
            _armedKey.Value = null;
    }

    private void Arm(string key)
    {
        if (_busy.Peek()) return;
        _armedKey.Value = key;
        if (_disarmTimer is null)
        {
            _disarmTimer = new UiTimer { Interval = TimeSpan.FromMilliseconds(AutoDisarmMs) };
            _disarmTimer.Tick += OnDisarmTick;
        }
        else
        {
            _disarmTimer.Stop();
        }
        _disarmTimer.Start();
    }

    private void Disarm()
    {
        _disarmTimer?.Stop();
        if (_armedKey.Peek() is not null)
            _armedKey.Value = null;
    }

    private void Run(string key)
    {
        if (_busy.Peek()) return;
        Disarm();
        _busy.Value = true;
        _runningKey.Value = key;
        string label = Find(key)?.Label ?? key;
        ILolBackend backend = Backend;
        _ = Task.Run(async () =>
        {
            GameflowActionResult res;
            try
            {
                res = await backend.ExecuteGameflowActionAsync(key).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                res = new GameflowActionResult(key, false, "", ex.Message);
            }
            string reason = string.IsNullOrWhiteSpace(res.Reason) ? (res.Ok ? "已完成" : "执行失败") : res.Reason;
            string msg = $"{label}：{reason}";
            UiDispatcher.Post(() =>
            {
                if (!_mounted) return;
                _lastOk.Value = res.Ok;
                _lastResult.Value = msg;
                _busy.Value = false;
                _runningKey.Value = null;
                OnStatus?.Invoke(res.Ok ? $"✓ {msg}" : $"× {msg}");
            });
        });
    }

    private Node BuildActionButton(FirstAidAction a, bool busy, string? running, string? armed)
    {
        bool isRunning = running == a.Key;
        bool isArmed = armed == a.Key;
        string cls = "lol-firstaid-btn";
        if (a.Danger) cls += " lol-firstaid-btn-danger";
        if (isArmed) cls += " lol-firstaid-btn-armed";
        if (busy && !isRunning) cls += " lol-firstaid-btn-disabled";
        if (isRunning) cls += " lol-firstaid-btn-running";

        return new Div
        {
            Key = $"fa-btn-{a.Key}",
            Class = cls,
            OnClick = ev =>
            {
                ev.StopPropagation();
                if (_busy.Peek()) return;
                if (a.Danger)
                {
                    if (_armedKey.Peek() == a.Key) Disarm();
                    else Arm(a.Key);
                }
                else
                {
                    Run(a.Key);
                }
            },
            Children =
            [
                new Icon(isRunning ? ArcIcons.LoaderCircle : a.Icon) { Size = "13px", Class = "shrink-0" },
                new Text(isRunning ? "执行中" : a.Label) { Class = "lol-firstaid-btn-label" }
            ]
        };
    }

    protected override Node Build()
    {
        bool busy = _busy.Value;
        string? running = _runningKey.Value;
        string? armed = _armedKey.Value;
        bool isLive = Backend.Mode == DataMode.Live;

        var children = new List<Node>(7)
        {
            new Div
            {
                Key = "fa-head",
                Class = "lol-firstaid-head",
                Children =
                [
                    new Div
                    {
                        Class = "lol-firstaid-icon",
                        Children = [new Icon(ArcIcons.Activity) { Size = "14px" }]
                    },
                    new Text("客户端急救") { Class = "lol-h2 lol-nowrap" },
                    new Div { Class = "lol-firstaid-pill", Children = [new Text("手动")] },
                    new Div { Class = "lol-grow" },
                    !isLive
                        ? new Div { Key = "fa-demo", Class = "lol-firstaid-pill lol-firstaid-pill-demo", Children = [new Text("演示")] }
                        : new Div { Key = "fa-demo-none" }
                ]
            },
            new Text(isLive ? "卡顿、黑屏或界面无响应时按需点击" : "演示模式：仅模拟反馈，不会操控真实客户端")
            {
                Key = "fa-caption",
                Class = "lol-caption lol-firstaid-caption"
            },
            new Div
            {
                Key = "fa-safe",
                Class = "lol-firstaid-grid lol-firstaid-grid-3",
                Children = new NodeList(SafeActions.Select(a => BuildActionButton(a, busy, running, armed)).ToList())
            },
            new Div
            {
                Key = "fa-danger",
                Class = "lol-firstaid-grid",
                Children = new NodeList(DangerActions.Select(a => BuildActionButton(a, busy, running, armed)).ToList())
            }
        };

        if (Find(armed) is { } armedAction && !busy)
        {
            string armedKey = armedAction.Key;
            children.Add(new Div
            {
                Key = "fa-confirm",
                Class = "lol-firstaid-confirm",
                Children =
                [
                    new Div
                    {
                        Class = "lol-firstaid-confirm-text",
                        Children =
                        [
                            new Text($"确认{armedAction.Label}？") { Class = "lol-h3 lol-red" },
                            new Text(armedAction.Hint) { Class = "lol-caption" }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-firstaid-confirm-actions",
                        Children =
                        [
                            new AwA.Arc.Button
                            {
                                Key = "fa-confirm-go",
                                Variant = ButtonVariant.Danger,
                                Size = ControlSize.Small,
                                OnClick = ev =>
                                {
                                    ev.StopPropagation();
                                    Run(armedKey);
                                },
                                Children = [new Text("确认执行")]
                            },
                            new AwA.Arc.Button
                            {
                                Key = "fa-confirm-cancel",
                                Variant = ButtonVariant.Ghost,
                                Size = ControlSize.Small,
                                OnClick = ev =>
                                {
                                    ev.StopPropagation();
                                    Disarm();
                                },
                                Children = [new Text("取消")]
                            }
                        ]
                    }
                ]
            });
        }

        string last = _lastResult.Value;
        if (!string.IsNullOrEmpty(last))
        {
            bool ok = _lastOk.Value;
            children.Add(new Div
            {
                Key = "fa-status",
                Class = ok ? "lol-firstaid-status lol-firstaid-status-ok" : "lol-firstaid-status lol-firstaid-status-err",
                Children =
                [
                    new Icon(ok ? ArcIcons.CircleCheck : ArcIcons.CircleAlert) { Size = "13px", Class = "shrink-0" },
                    new Text(last) { Class = "lol-firstaid-status-text" }
                ]
            });
        }

        return new Div
        {
            Class = "lol-panel lol-firstaid",
            Children = new NodeList(children)
        };
    }
}
