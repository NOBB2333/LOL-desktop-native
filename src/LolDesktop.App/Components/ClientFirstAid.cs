using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Manual client first-aid panel honoring "不可逆/对外可见必须由人按下按钮确认":
/// Destructive actions (dodge, leave-lobby) require a second-click confirmation!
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
    private readonly State<string> _lastResult = new("");
    private bool _mounted;

    protected override void OnMount() => _mounted = true;
    protected override void OnUnmount() => _mounted = false;

    private static readonly (string Key, string Label, string Hint, bool NeedsConfirm)[] Actions =
    [
        ("dodge", "英雄选择秒退", "仅在英雄选择阶段有效，立即放弃本局并返回大厅（可能触发排队惩罚）。", true),
        ("leave-lobby", "退出当前房间", "离开当前匹配或自定义房间；若你是房主将按客户端规则移交或解散。", true),
        ("play-again", "退出结算 / 再来一局", "跳过结算等待动画，快速返回大厅或重新进入排队。", false),
        ("reconnect", "尝试重连对局", "在客户端显示等待重连时，强制向对局服务器发起一次重连请求。", false),
        ("ack-failed-launch", "清除启动失败提示", "确认并关闭客户端残留的 FailedToLaunch 错误弹窗。", false)
    ];

    private void Run(string key)
    {
        if (_busy.Peek()) return;
        _busy.Value = true;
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
            string msg = res.Ok ? $"✓ {key}: {res.Reason}" : $"× {key}: {res.Reason}";
            UiDispatcher.Post(() =>
            {
                if (!_mounted) return;
                _lastResult.Value = msg;
                _busy.Value = false;
                OnStatus?.Invoke(msg);
            });
        });
    }

    protected override Node Build()
    {
        bool busy = _busy.Value;
        bool isLive = Backend.Mode == DataMode.Live;

        var actionNodes = Actions.Select(a =>
        {
            if (a.NeedsConfirm)
            {
                return (Node)new Div
                {
                    Key = $"fa-{a.Key}",
                    Class = "lol-col-tight",
                    Children =
                    [
                        new ConfirmActionButton
                        {
                            Key = $"fa-cab-{a.Key}",
                            Label = a.Label,
                            ConfirmLabel = $"确认：{a.Label}",
                            ConfirmHint = "高风险不可逆操作：点击确认将立即执行。",
                            Variant = ButtonVariant.Secondary,
                            Size = ControlSize.Small,
                            Disabled = busy,
                            OnConfirm = () => Run(a.Key)
                        },
                        new Text(a.Hint) { Class = "lol-caption" }
                    ]
                };
            }

            return (Node)new Div
            {
                Key = $"fa-{a.Key}",
                Class = "lol-col-tight",
                Children =
                [
                    new AwA.Arc.Button
                    {
                        Key = $"fa-btn-{a.Key}",
                        Variant = ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        Disabled = busy,
                        OnClick = ev => Run(a.Key),
                        Children = [new Text(a.Label)]
                    },
                    new Text(a.Hint) { Class = "lol-caption" }
                ]
            };
        }).ToList();

        var children = new List<Node>
        {
            new Text("客户端急救（手动）") { Class = "lol-h2" }
        };

        if (!isLive)
        {
            children.Add(new Div
            {
                Class = "lol-banner-amber",
                Children =
                [
                    new Icon(ArcIcons.TriangleAlert) { Size = "14px", Class = "shrink-0 lol-amber" },
                    new Text("当前为演示预览模式，以下操作仅模拟反馈，不会操控真实客户端。") { Class = "lol-caption lol-amber lol-grow" }
                ]
            });
        }

        children.Add(new Div { Class = "lol-col gap-2", Children = new NodeList(actionNodes) });

        if (!string.IsNullOrEmpty(_lastResult.Value))
        {
            bool ok = _lastResult.Value.StartsWith('✓');
            children.Add(new Text(_lastResult.Value) { Class = ok ? "lol-caption lol-win" : "lol-caption lol-red" });
        }

        return new Div
        {
            Class = "lol-panel gap-2",
            Children = new NodeList(children)
        };
    }
}
