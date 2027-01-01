using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Modal dialog showing full match participant details for an encounter record.
/// Fetches Backend.GetMatchDetailAsync strictly in OnMount/AdoptProps (never in Build),
/// highlights BOTH SelfPuuid ("本人") and Record.Puuid ("当前玩家"), and falls back cleanly
/// to a retryable EncounterMatchRow summary if full match detail fails or is unavailable.
/// </summary>
public sealed partial class EncounterMatchModal : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public EncounterRecord Record { get; set; } = null!;
    public string? SelfPuuid { get; set; }
    public bool IsDark { get; set; }
    public IReadOnlyDictionary<string, int>? EncounterCounts { get; set; }
    public Action? OnClose { get; set; }

    protected override bool PropsEqual(Component other) => other is EncounterMatchModal o
        && ReferenceEquals(Backend, o.Backend)
        && Record.GameId == o.Record.GameId
        && string.Equals(Record.Puuid, o.Record.Puuid, StringComparison.Ordinal)
        && string.Equals(SelfPuuid, o.SelfPuuid, StringComparison.Ordinal)
        && IsDark == o.IsDark
        && ReferenceEquals(EncounterCounts, o.EncounterCounts);

    protected override void AdoptProps(Component other)
    {
        var o = (EncounterMatchModal)other;
        string prevKey = CurrentLoadKey();
        Backend = o.Backend;
        Record = o.Record;
        SelfPuuid = o.SelfPuuid;
        IsDark = o.IsDark;
        EncounterCounts = o.EncounterCounts;
        OnClose = o.OnClose;
        if (!string.Equals(prevKey, CurrentLoadKey(), StringComparison.Ordinal))
            LoadDetail(force: true);
    }

    private readonly State<MatchSummary?> _detail = new((MatchSummary?)null);
    private readonly State<bool> _loading = new(false);
    private readonly State<string?> _error = new((string?)null);
    private string _loadedKey = "";
    private bool _mounted;

    private string CurrentLoadKey() =>
        $"{Record.GameId}|{SelfPuuid ?? Record.SelfPuuid ?? ""}|{Record.Puuid}";

    protected override void OnMount()
    {
        _mounted = true;
        LoadDetail(force: false);
    }

    protected override void OnUnmount() => _mounted = false;

    private void LoadDetail(bool force)
    {
        string key = CurrentLoadKey();
        if (!force && _loadedKey == key) return;
        _loadedKey = key;

        long gid = Record.GameId;
        if (gid <= 0)
        {
            _detail.Value = null;
            _loading.Value = false;
            _error.Value = "该条相遇记录缺少有效的对局 ID，仅展示摘要。";
            return;
        }

        string? subj = !string.IsNullOrWhiteSpace(SelfPuuid) ? SelfPuuid : Record.SelfPuuid;
        ILolBackend backend = Backend;
        _detail.Value = null;
        _error.Value = null;
        _loading.Value = true;

        _ = Task.Run(async () =>
        {
            MatchSummary? detail = null;
            string? err = null;
            try
            {
                detail = await backend.GetMatchDetailAsync(gid, subj).ConfigureAwait(false);
                if (detail is null)
                    err = "未能获取该对局的十人明细数据（可能已过期或客户端未连接）。";
            }
            catch (Exception ex)
            {
                err = string.IsNullOrWhiteSpace(ex.Message) ? "读取对局明细失败，请稍后重试。" : ex.Message;
            }
            finally
            {
                UiDispatcher.Post(() =>
                {
                    if (!_mounted || CurrentLoadKey() != key) return;
                    _detail.Value = detail;
                    _error.Value = err;
                    _loading.Value = false;
                });
            }
        });
    }

    protected override Node Build()
    {
        EncounterRecord r = Record;
        string? subj = !string.IsNullOrWhiteSpace(SelfPuuid) ? SelfPuuid : r.SelfPuuid;
        MatchSummary? detail = _detail.Value;
        bool loading = _loading.Value;
        string? err = _error.Value;

        string queueText = !string.IsNullOrWhiteSpace(r.QueueName)
            ? r.QueueName
            : r.QueueId is > 0 ? $"队列 {r.QueueId}" : "常规对局";
        string otherName = string.IsNullOrWhiteSpace(r.TagLine) ? r.GameName : $"{r.GameName}#{r.TagLine}";

        var bodyChildren = new List<Node>
        {
            new EncounterMatchRow
            {
                Key = $"emm-sum-{r.GameId}",
                Backend = Backend,
                Record = r,
                ShowSelf = true
            }
        };

        if (loading)
        {
            bodyChildren.Add(new Div
            {
                Key = "emm-loading",
                Class = "lol-panel-muted items-center py-6",
                Children = [new Text("正在加载十人完整对局明细…") { Class = "lol-caption" }]
            });
        }
        else if (!string.IsNullOrEmpty(err) || detail is null || detail.Participants.Count == 0)
        {
            bodyChildren.Add(new Div
            {
                Key = "emm-err",
                Class = "lol-banner-amber",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-tight min-w-0 lol-grow",
                        Children =
                        [
                            new Icon(ArcIcons.TriangleAlert) { Size = "14px", Class = "shrink-0 lol-amber" },
                            new Text(err ?? "暂无可展示的十人参与者明细。") { Class = "lol-caption lol-amber lol-grow" }
                        ]
                    },
                    new AwA.Arc.Button
                    {
                        Variant = ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        Disabled = r.GameId <= 0,
                        OnClick = ev =>
                        {
                            ev.StopPropagation();
                            LoadDetail(force: true);
                        },
                        Children = [new Icon(ArcIcons.RefreshCw) { Size = "12px" }, new Text("重试")]
                    }
                ]
            });
        }
        else
        {
            string[] highlightPuuids = string.IsNullOrWhiteSpace(r.Puuid) ? [] : [r.Puuid];
            bodyChildren.Add(new BanDetailsStrip
            {
                Key = $"emm-ban-{detail.GameId}",
                Backend = Backend,
                Match = detail,
                ShowPickTurn = true
            });
            bodyChildren.Add(new MatchParticipantTable
            {
                Key = $"emm-tbl-{detail.GameId}",
                Backend = Backend,
                Match = detail,
                SubjectPuuid = subj,
                HighlightPuuids = highlightPuuids,
                Dense = true
            });
            if (r.GameId > 0)
            {
                bodyChildren.Add(new MatchDeepDetail
                {
                    Key = $"emm-deep-{r.GameId}-{r.Puuid}",
                    Backend = Backend,
                    GameId = r.GameId,
                    SubjectPuuid = !string.IsNullOrWhiteSpace(r.Puuid) ? r.Puuid : subj,
                    EncounterCounts = EncounterCounts,
                    IsDark = IsDark
                });
            }
        }

        return new Div
        {
            Class = "lol-modal-backdrop",
            OnClick = ev =>
            {
                ev.StopPropagation();
                OnClose?.Invoke();
            },
            Children =
            [
                new Div
                {
                    Class = "lol-modal lol-enc-modal",
                    OnClick = ev => ev.StopPropagation(),
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-drawer-head",
                            Children =
                            [
                                new Div
                                {
                                    Class = "lol-col-tight min-w-0",
                                    Children =
                                    [
                                        new Div
                                        {
                                            Class = "lol-row-wrap",
                                            Children =
                                            [
                                                new Text($"相遇对局详情 · #{r.GameId}") { Class = "lol-h2 lol-mono" },
                                                new Div { Key = "lg-self", Class = "lol-tag lol-tag-accent", Children = [new Text("本人")] },
                                                new Div { Key = "lg-cur", Class = "lol-tag lol-tag-info", Children = [new Text("当前玩家")] }
                                            ]
                                        },
                                        new Text($"{otherName} · {queueText} · {FormatUtils.RelativeTime(r.EncounteredAt)}") { Class = "lol-caption lol-truncate" }
                                    ]
                                },
                                new AwA.Arc.Button
                                {
                                    Variant = ButtonVariant.Ghost,
                                    Size = ControlSize.Small,
                                    OnClick = ev =>
                                    {
                                        ev.StopPropagation();
                                        OnClose?.Invoke();
                                    },
                                    Children = [new Icon(ArcIcons.X) { Size = "15px" }]
                                }
                            ]
                        },
                        new Div
                        {
                            Class = "lol-drawer-body",
                            Children = new NodeList(bodyChildren)
                        }
                    ]
                }
            ]
        };
    }
}
