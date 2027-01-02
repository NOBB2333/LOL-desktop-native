using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Displays timestamped highlight bookmarks (pentakill/quadrakill/triplekill/solokill/steal/turnswing/teamfight)
/// with color-coded pills, MM:SS markers, importance stars, seek callback, and .rofl replay directory opener.
/// </summary>
public sealed partial class HighlightBookmarksPanel : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public long GameId { get; set; }
    public string? SubjectPuuid { get; set; }
    public Action<double>? OnSeek { get; set; }

    protected override bool PropsEqual(Component other) => other is HighlightBookmarksPanel o
        && ReferenceEquals(Backend, o.Backend)
        && GameId == o.GameId
        && string.Equals(SubjectPuuid, o.SubjectPuuid, StringComparison.OrdinalIgnoreCase);

    protected override void AdoptProps(Component other)
    {
        var o = (HighlightBookmarksPanel)other;
        Backend = o.Backend;
        GameId = o.GameId;
        SubjectPuuid = o.SubjectPuuid;
        OnSeek = o.OnSeek;
        TriggerLoad();
    }

    private readonly State<bool> _loading = new(true);
    private readonly State<IReadOnlyList<HighlightBookmark>> _items = new([]);
    private readonly State<string?> _error = new((string?)null);
    private readonly State<bool> _openingDir = new(false);
    private string _loadedKey = "";
    private bool _mounted;

    private string CurrentKey() => $"{GameId}|{SubjectPuuid ?? ""}";

    protected override void OnMount()
    {
        _mounted = true;
        TriggerLoad();
    }

    protected override void OnUnmount() => _mounted = false;

    private void TriggerLoad()
    {
        string key = CurrentKey();
        if (GameId <= 0 || Backend is null)
        {
            _loadedKey = key;
            _items.Value = [];
            _loading.Value = false;
            return;
        }
        if (_loadedKey == key) return;
        _loadedKey = key;
        _loading.Value = true;
        _error.Value = null;

        long gid = GameId;
        string? subj = SubjectPuuid;
        ILolBackend backend = Backend;

        _ = Task.Run(async () =>
        {
            IReadOnlyList<HighlightBookmark> list = [];
            string? err = null;
            try
            {
                list = await backend.GetHighlightBookmarksAsync(gid, subj).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                err = ex.Message;
            }
            finally
            {
                UiDispatcher.Post(() =>
                {
                    if (!_mounted || _loadedKey != key) return;
                    _items.Value = list
                        .OrderBy(b => b.TimestampSeconds)
                        .ThenByDescending(b => b.Importance)
                        .ToList();
                    _error.Value = err;
                    _loading.Value = false;
                });
            }
        });
    }

    private void OpenReplaysFolder()
    {
        if (_openingDir.Peek() || Backend is null) return;
        _openingDir.Value = true;
        ILolBackend backend = Backend;

        _ = Task.Run(async () =>
        {
            try
            {
                string? dir = await backend.GetReplaysDirectoryAsync().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(dir))
                {
                    AppHost.Toast("未找到回放目录", "请先启动客户端或确认游戏已完成至少一场对局。", ToastTone.Warning);
                    return;
                }

                if (AppHost.Platform?.Launcher is { IsSupported: true } launcher)
                {
                    await launcher.RevealAsync(dir).ConfigureAwait(false);
                    AppHost.Toast("已打开回放目录", dir, ToastTone.Success);
                    return;
                }

                if (Uri.TryCreate(dir, UriKind.Absolute, out Uri? uri))
                {
                    await AppHost.OpenUriAsync(uri.AbsoluteUri).ConfigureAwait(false);
                    return;
                }

                AppHost.Toast("无法打开目录", $"当前平台不支持自动打开文件夹：{dir}", ToastTone.Warning);
            }
            catch (Exception ex)
            {
                AppHost.Toast("打开回放目录失败", ex.Message, ToastTone.Warning);
            }
            finally
            {
                UiDispatcher.Post(() =>
                {
                    if (_mounted) _openingDir.Value = false;
                });
            }
        });
    }

    private static (string Label, string PillClass) KindMeta(string? kind) =>
        (kind ?? "").Trim().ToLowerInvariant() switch
        {
            "pentakill" => ("五杀", "lol-pill lol-hl-pill-penta"),
            "quadrakill" => ("四杀", "lol-pill lol-pill-red"),
            "triplekill" => ("三杀", "lol-pill lol-pill-accent"),
            "solokill" => ("单杀", "lol-pill lol-pill-win"),
            "steal" => ("抢龙", "lol-pill lol-hl-pill-steal"),
            "turnswing" => ("翻盘", "lol-pill lol-pill-amber"),
            "teamfight" => ("团战", "lol-pill lol-pill-blue"),
            _ => ("高光", "lol-pill")
        };

    private static Node BuildImportanceDots(int importance)
    {
        int clamped = Math.Clamp(importance, 1, 5);
        var dots = new List<Node>(5);
        for (int i = 0; i < 5; i++)
        {
            bool lit = i < clamped;
            dots.Add(new Div
            {
                Key = $"hl-dot-{i}",
                Class = lit ? "lol-hl-star lol-hl-star-lit" : "lol-hl-star"
            });
        }
        return new Div
        {
            Class = "lol-hl-stars",
            Children = new NodeList(dots)
        };
    }

    protected override Node Build()
    {
        var items = _items.Value;
        bool loading = _loading.Value;
        string? error = _error.Value;

        var header = new Div
        {
            Class = "lol-row-between flex-wrap gap-2",
            Children =
            [
                new Div
                {
                    Class = "lol-row-wrap",
                    Children =
                    [
                        new Icon(ArcIcons.Bookmark) { Size = "14px", Class = "lol-accent shrink-0" },
                        new Text("精彩高光书签") { Class = "lol-h3" },
                        new Div
                        {
                            Class = "lol-tag lol-tag-accent",
                            Children = [new Text($"共 {items.Count} 处") { Class = "lol-mono" }]
                        },
                        OnSeek is not null
                            ? new Text("点击任意书签可跳转至小地图对应时刻") { Class = "lol-caption" }
                            : new Div()
                    ]
                },
                new AwA.Arc.Button
                {
                    Variant = ButtonVariant.Secondary,
                    Size = ControlSize.Small,
                    Disabled = _openingDir.Value,
                    OnClick = ev => OpenReplaysFolder(),
                    Children =
                    [
                        new Icon(ArcIcons.FolderOpen) { Size = "12px" },
                        new Text(_openingDir.Value ? "打开中…" : "打开 .rofl 回放目录")
                    ]
                }
            ]
        };

        if (loading)
        {
            return new Div
            {
                Class = "lol-hl-panel",
                Children =
                [
                    header,
                    new Text("正在提取多杀、单杀、抢龙与翻盘窗口书签…") { Class = "lol-caption" }
                ]
            };
        }

        if (!string.IsNullOrWhiteSpace(error))
        {
            return new Div
            {
                Class = "lol-hl-panel",
                Children =
                [
                    header,
                    new Div
                    {
                        Class = "lol-banner-amber",
                        Children = [new Text($"提取书签失败：{error}") { Class = "lol-caption lol-amber" }]
                    }
                ]
            };
        }

        if (items.Count == 0)
        {
            return new Div
            {
                Class = "lol-hl-panel",
                Children =
                [
                    header,
                    new Div
                    {
                        Class = "lol-panel-muted",
                        Children = [new Text("本局暂无可标注的多杀、抢龙、单杀或显著经济转折窗口。") { Class = "lol-caption" }]
                    }
                ]
            };
        }

        var rows = new List<Node>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            HighlightBookmark bm = items[i];
            var (label, pillClass) = KindMeta(bm.Kind);
            double ts = bm.TimestampSeconds;
            string clock = FormatUtils.ClockOf(ts);

            rows.Add(new Div
            {
                Key = $"hl-{i}-{bm.Kind}-{ts:F0}",
                Class = OnSeek is not null ? "lol-hl-row lol-hl-row-clickable" : "lol-hl-row",
                OnClick = ev => OnSeek?.Invoke(ts),
                Children =
                [
                    new Div
                    {
                        Class = "lol-hl-clock",
                        Children = [new Text(clock) { Class = "lol-mono font-bold" }]
                    },
                    new Div
                    {
                        Class = pillClass,
                        Children = [new Text(label)]
                    },
                    new Div
                    {
                        Class = "lol-col-tight min-w-0 lol-grow",
                        Children =
                        [
                            new Text(bm.Title) { Class = "lol-h3 lol-truncate" },
                            !string.IsNullOrWhiteSpace(bm.Detail)
                                ? new Text(bm.Detail) { Class = "lol-caption lol-truncate" }
                                : new Div()
                        ]
                    },
                    BuildImportanceDots(bm.Importance),
                    OnSeek is not null
                        ? new Icon(ArcIcons.ChevronRight) { Size = "13px", Class = "lol-caption shrink-0" }
                        : new Div()
                ]
            });
        }

        return new Div
        {
            Class = "lol-hl-panel",
            Children =
            [
                header,
                new Div
                {
                    Class = "lol-hl-list",
                    Children = new NodeList(rows)
                }
            ]
        };
    }
}
