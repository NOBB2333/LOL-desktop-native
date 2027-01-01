using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Release update check card with try/catch/finally protection so network errors
/// never hang on "检查中…", displaying a retryable amber banner and PublishedAt date.
/// </summary>
public sealed partial class UpdateCheckCard : Component
{
    public ILolBackend Backend { get; set; } = null!;

    protected override bool PropsEqual(Component other) => other is UpdateCheckCard o && ReferenceEquals(Backend, o.Backend);

    protected override void AdoptProps(Component other) => Backend = ((UpdateCheckCard)other).Backend;

    private readonly State<bool> _checking = new(false);
    private readonly State<ReleaseUpdate?> _update = new((ReleaseUpdate?)null);
    private readonly State<bool> _checked = new(false);
    private readonly State<string?> _error = new((string?)null);
    private bool _mounted;

    protected override void OnMount()
    {
        _mounted = true;
        Check();
    }

    protected override void OnUnmount() => _mounted = false;

    private void Check()
    {
        if (_checking.Peek()) return;
        _checking.Value = true;
        _error.Value = null;
        ILolBackend backend = Backend;

        _ = Task.Run(async () =>
        {
            ReleaseUpdate? result = null;
            string? err = null;
            try
            {
                result = await backend.CheckUpdateAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                err = string.IsNullOrWhiteSpace(ex.Message) ? "网络请求失败，请检查网络连接或稍后重试。" : ex.Message;
            }
            finally
            {
                UiDispatcher.Post(() =>
                {
                    if (!_mounted) return;
                    if (err is null)
                    {
                        _update.Value = result;
                        _error.Value = null;
                    }
                    else
                    {
                        _error.Value = err;
                    }
                    _checked.Value = true;
                    _checking.Value = false;
                });
            }
        });
    }

    private static string FormatPublishedDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        if (FormatUtils.ParseTimestamp(raw) is { } dto)
            return dto.LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return raw.Trim();
    }

    protected override Node Build()
    {
        ReleaseUpdate? upd = _update.Value;
        string? err = _error.Value;
        bool checking = _checking.Value;
        bool hasChecked = _checked.Value;

        Node statusPill = checking
            ? new Div { Class = "lol-pill", Children = [new Text("检查中…")] }
            : !string.IsNullOrEmpty(err)
                ? new Div { Class = "lol-pill lol-pill-amber", Children = [new Text("检查失败")] }
                : upd is not null
                    ? new Div { Class = "lol-pill lol-pill-accent", Children = [new Text("发现新版本")] }
                    : hasChecked
                        ? new Div { Class = "lol-pill lol-pill-win", Children = [new Text("已是最新")] }
                        : new Div();

        var children = new List<Node>
        {
            new Div
            {
                Class = "lol-row-between flex-wrap",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-tight",
                        Children =
                        [
                            new Text($"当前版本：v{DomainConstants.AppVersion}") { Class = "lol-h3 lol-mono" },
                            statusPill
                        ]
                    },
                    new AwA.Arc.Button
                    {
                        Variant = ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        Disabled = checking,
                        OnClick = _ => Check(),
                        Children = [new Text(checking ? "检查中…" : !string.IsNullOrEmpty(err) ? "重试检查" : "检查更新")]
                    }
                ]
            }
        };

        if (!string.IsNullOrEmpty(err))
        {
            children.Add(new Div
            {
                Class = "lol-banner-amber",
                Children =
                [
                    new Div
                    {
                        Class = "lol-col-tight min-w-0 lol-grow",
                        Children =
                        [
                            new Text("无法获取最新版本信息") { Class = "lol-amber text-xs" },
                            new Text(err) { Class = "lol-caption" }
                        ]
                    },
                    new AwA.Arc.Button
                    {
                        Variant = ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        Disabled = checking,
                        OnClick = _ => Check(),
                        Children = [new Text("重试")]
                    }
                ]
            });
        }
        else if (upd is not null)
        {
            string pubDate = FormatPublishedDate(upd.PublishedAt);
            children.Add(new Div
            {
                Class = "lol-panel gap-2",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-between flex-wrap",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-col-tight min-w-0",
                                Children =
                                [
                                    new Text(upd.Title) { Class = "lol-h2 lol-accent" },
                                    !string.IsNullOrEmpty(pubDate)
                                        ? new Text($"发布于 {pubDate}") { Class = "lol-caption lol-mono" }
                                        : new Div()
                                ]
                            },
                            new AwA.Arc.Button
                            {
                                Variant = ButtonVariant.Primary,
                                Size = ControlSize.Small,
                                OnClick = ev => { _ = AppHost.OpenUriAsync(upd.Url); },
                                Children = [new Text("打开 Release")]
                            }
                        ]
                    },
                    !string.IsNullOrWhiteSpace(upd.Notes)
                        ? new Text(upd.Notes) { Class = "lol-text-secondary" }
                        : new Text("前往 GitHub Release 页面查看完整更新说明。") { Class = "lol-caption" }
                ]
            });
        }
        else if (hasChecked)
        {
            children.Add(new Text("当前已是最新版本，暂无需更新。") { Class = "lol-caption" });
        }

        return new Div
        {
            Class = "lol-panel-muted gap-2",
            Children = new NodeList(children)
        };
    }
}
