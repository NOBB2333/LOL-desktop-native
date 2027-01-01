using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

public sealed partial class AnnouncementBell : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public UiPreferences? Preferences { get; set; }
    public Action<string>? OnMarkSeen { get; set; }

    protected override bool PropsEqual(Component other) => other is AnnouncementBell o
        && ReferenceEquals(Backend, o.Backend)
        && Equals(Preferences?.SeenAnnouncementId, o.Preferences?.SeenAnnouncementId);

    protected override void AdoptProps(Component other)
    {
        var o = (AnnouncementBell)other;
        Backend = o.Backend;
        Preferences = o.Preferences;
        OnMarkSeen = o.OnMarkSeen;
    }

    private readonly State<AnnouncementNotice?> _notice = new((AnnouncementNotice?)null);
    private readonly State<bool> _open = new(false);
    private readonly State<bool> _loading = new(false);
    private readonly State<string?> _error = new((string?)null);
    private readonly State<string?> _localSeenId = new((string?)null);
    private bool _mounted;

    protected override void OnMount()
    {
        _mounted = true;
        Load(force: false);
    }

    protected override void OnUnmount() => _mounted = false;

    private void Load(bool force)
    {
        if (_loading.Peek()) return;
        _loading.Value = true;
        _error.Value = null;
        ILolBackend backend = Backend;
        _ = Task.Run(async () =>
        {
            AnnouncementNotice? n = null;
            string? err = null;
            try
            {
                n = await backend.GetAnnouncementAsync(force).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                err = string.IsNullOrWhiteSpace(ex.Message) ? "读取公告失败，请稍后重试。" : ex.Message;
            }
            finally
            {
                UiDispatcher.Post(() =>
                {
                    if (!_mounted) return;
                    if (err is null)
                    {
                        _notice.Value = n;
                        _error.Value = null;
                    }
                    else
                    {
                        _error.Value = err;
                    }
                    _loading.Value = false;
                });
            }
        });
    }

    private void MarkSeen(AnnouncementNotice? notice)
    {
        if (notice is null || string.IsNullOrWhiteSpace(notice.Id)) return;
        _localSeenId.Value = notice.Id;
        if (OnMarkSeen is { } cb)
        {
            cb(notice.Id);
            return;
        }
        ILolBackend backend = Backend;
        string id = notice.Id;
        _ = Task.Run(() =>
        {
            try
            {
                UiPreferences prefs = backend.GetUiPreferences();
                if (!string.Equals(prefs.SeenAnnouncementId, id, StringComparison.Ordinal))
                    backend.SaveUiPreferences(prefs with { SeenAnnouncementId = id });
            }
            catch { }
        });
    }

    private static string FormatPublishedDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        if (FormatUtils.ParseTimestamp(raw) is { } dto)
            return dto.LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return raw.Trim();
    }

    private static string StripDuplicateLeadingHeading(string body, string? title)
    {
        string normalizedTitle = (title ?? "").Trim();
        if (normalizedTitle.Length == 0 || string.IsNullOrWhiteSpace(body)) return body;

        string[] lines = body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        int idx = 0;
        while (idx < lines.Length && string.IsNullOrWhiteSpace(lines[idx])) idx++;
        if (idx >= lines.Length) return body;

        string first = lines[idx].Trim();
        if (!first.StartsWith("# ", StringComparison.Ordinal)) return body;
        string headingText = first[2..].Trim();
        if (!string.Equals(headingText, normalizedTitle, StringComparison.OrdinalIgnoreCase)) return body;

        idx++;
        while (idx < lines.Length && string.IsNullOrWhiteSpace(lines[idx])) idx++;
        string rest = string.Join('\n', lines, idx, lines.Length - idx).Trim();
        return rest.Length > 0 ? rest : body;
    }

    protected override Node Build()
    {
        AnnouncementNotice? n = _notice.Value;
        string? seenPref = Preferences?.SeenAnnouncementId;
        string? seenLocal = _localSeenId.Value;
        bool hasUnread = n is not null
            && !string.IsNullOrWhiteSpace(n.Id)
            && !string.Equals(n.Id, seenPref, StringComparison.Ordinal)
            && !string.Equals(n.Id, seenLocal, StringComparison.Ordinal);

        var trigger = new AwA.Arc.Button
        {
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
            OnClick = e =>
            {
                e.StopPropagation();
                bool nextOpen = !_open.Peek();
                _open.Value = nextOpen;
                if (nextOpen) MarkSeen(_notice.Peek());
            },
            Children =
            [
                new Icon(ArcIcons.Bell) { Size = "15px" },
                hasUnread ? new StatusDot { Tone = StatusDotTone.Danger, Size = StatusDotSize.Sm, ShowLabel = false } : new Div()
            ]
        };

        if (!_open.Value) return trigger;

        string published = FormatPublishedDate(n?.PublishedAt);
        var bodyChildren = new List<Node>();

        if (_loading.Value && n is null)
        {
            bodyChildren.Add(new Text("正在加载公告…") { Class = "lol-caption" });
        }
        else if (!string.IsNullOrEmpty(_error.Value))
        {
            bodyChildren.Add(new Div
            {
                Class = "lol-banner-amber",
                Children =
                [
                    new Text($"公告拉取失败：{_error.Value}") { Class = "lol-caption lol-amber lol-grow" },
                    new AwA.Arc.Button
                    {
                        Variant = ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        Disabled = _loading.Value,
                        OnClick = e => { e.StopPropagation(); Load(force: true); },
                        Children = [new Text("重试")]
                    }
                ]
            });
        }
        else if (n is null || string.IsNullOrWhiteSpace(n.Body))
        {
            bodyChildren.Add(new Text("暂无最新公告。") { Class = "lol-caption" });
        }
        else
        {
            string displayBody = StripDuplicateLeadingHeading(n.Body, n.Title);
            // Omit LineHeight so MarkdownArcStyle auto-computes px line height from FontSize (leading = 1.6 -> ~21px).
            bodyChildren.Add(new AwA.Arc.Markdown
            {
                Text = displayBody,
                FontSize = 13,
                BlockSpacing = 8,
                OpensLinks = true
            });
        }

        return new Div
        {
            Class = "lol-team-popover-anchor",
            Children =
            [
                trigger,
                new Div
                {
                    Style = "position:fixed;top:0;left:0;right:0;bottom:0;z-index:810;background:transparent;",
                    OnClick = e => { e.StopPropagation(); _open.Value = false; }
                },
                new Div
                {
                    Style = "position:absolute;top:100%;right:0;margin-top:6px;z-index:820;width:440px;max-width:92vw;max-height:520px;overflow:hidden;border-radius:var(--lol-r-lg);background:var(--lol-surface-3);border:1px solid var(--lol-border-strong);box-shadow:var(--lol-shadow-float);display:flex;flex-direction:column;",
                    OnClick = e => e.StopPropagation(),
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-between",
                            Style = "padding:10px 14px;border-bottom:1px solid var(--lol-border-subtle);background:var(--lol-surface-1);flex-shrink:0;",
                            Children =
                            [
                                new Div
                                {
                                    Class = "lol-col-tight min-w-0 lol-grow",
                                    Children =
                                    [
                                        new Div
                                        {
                                            Class = "lol-row-tight",
                                            Children =
                                            [
                                                new Text(n?.Title ?? "公告") { Class = "lol-h2 lol-truncate" },
                                                n?.IsPreview == true
                                                    ? new Div { Class = "lol-tag lol-tag-warning", Children = [new Text("预览")] }
                                                    : new Div()
                                            ]
                                        },
                                        !string.IsNullOrEmpty(published)
                                            ? new Text($"发布于 {published}") { Class = "lol-caption lol-mono" }
                                            : new Div()
                                    ]
                                },
                                new AwA.Arc.Button
                                {
                                    Variant = ButtonVariant.Ghost,
                                    Size = ControlSize.Small,
                                    OnClick = e => { e.StopPropagation(); _open.Value = false; },
                                    Children = [new Icon(ArcIcons.X) { Size = "14px" }]
                                }
                            ]
                        },
                        new Div
                        {
                            Style = "flex:1;min-height:0;max-height:384px;overflow-y:auto;padding:12px 14px;display:flex;flex-direction:column;gap:8px;",
                            Children = new NodeList(bodyChildren)
                        },
                        new Div
                        {
                            Class = "lol-row-between",
                            Style = "padding:8px 14px;border-top:1px solid var(--lol-border-subtle);background:var(--lol-surface-1);flex-shrink:0;",
                            Children =
                            [
                                new Text(_loading.Value ? "正在刷新…" : hasUnread ? "有未读更新" : "已阅读") { Class = "lol-caption" },
                                new AwA.Arc.Button
                                {
                                    Variant = ButtonVariant.Secondary,
                                    Size = ControlSize.Small,
                                    Disabled = _loading.Value,
                                    OnClick = e => { e.StopPropagation(); Load(force: true); },
                                    Children = [new Icon(ArcIcons.RefreshCw) { Size = "12px" }, new Text("刷新公告")]
                                }
                            ]
                        }
                    ]
                }
            ]
        };
    }
}
