using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Live;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// High-signal pre-game / in-game alert strip above the team boards for blacklisted players,
/// custom notes, and frequent encounter warnings. Collapses overflow beyond 3 alerts.
/// </summary>
public sealed partial class LobbyAlertsBar : Component
{
    public IReadOnlyList<LobbyAlertBanner> Alerts { get; set; } = [];
    public bool PrivacyActive { get; set; }
    public Action<string>? OnInspectPlayer { get; set; }
    public Action<string>? OnOpenEncounters { get; set; }

    protected override bool PropsEqual(Component other) => other is LobbyAlertsBar o
        && ReferenceEquals(Alerts, o.Alerts)
        && Alerts.Count == o.Alerts.Count
        && PrivacyActive == o.PrivacyActive
        && (OnInspectPlayer is null) == (o.OnInspectPlayer is null)
        && (OnOpenEncounters is null) == (o.OnOpenEncounters is null);

    protected override void AdoptProps(Component other)
    {
        var o = (LobbyAlertsBar)other;
        Alerts = o.Alerts;
        PrivacyActive = o.PrivacyActive;
        OnInspectPlayer = o.OnInspectPlayer;
        OnOpenEncounters = o.OnOpenEncounters;
    }

    private const int DefaultChipCount = 3;
    private readonly State<bool> _expanded = new(false);

    private static string RowClassFor(LobbyAlertBanner alert) => (alert.Severity, alert.Kind) switch
    {
        ("danger", _) or (_, "blacklist") => "lol-alert-row lol-alert-row-danger",
        ("warning", _) or (_, "marked") => "lol-alert-row lol-alert-row-warning",
        _ => "lol-alert-row lol-alert-row-info"
    };

    private static string KindBadgeText(LobbyAlertBanner alert) => alert.Kind switch
    {
        "blacklist" => "黑名单",
        "marked" => "已备注",
        "encounter" => "高频相遇",
        _ => "提醒"
    };

    private static string KindBadgeClass(LobbyAlertBanner alert) => (alert.Severity, alert.Kind) switch
    {
        ("danger", _) or (_, "blacklist") => "lol-tag lol-tag-negative",
        ("warning", _) or (_, "marked") => "lol-tag lol-tag-warning",
        _ => "lol-tag lol-tag-info"
    };

    private static string IconColorClass(LobbyAlertBanner alert) => (alert.Severity, alert.Kind) switch
    {
        ("danger", _) or (_, "blacklist") => "shrink-0 lol-red",
        ("warning", _) or (_, "marked") => "shrink-0 lol-amber",
        _ => "shrink-0 lol-blue"
    };

    private string DisplayName(LobbyAlertBanner alert, int index) =>
        PrivacyMasker.MaskName(alert.RiotId, null, index, PrivacyActive, isSelf: false, maskSelf: false);

    private string MaskRawName(string text, LobbyAlertBanner alert, string displayName)
    {
        if (!PrivacyActive || string.IsNullOrEmpty(text) || string.IsNullOrEmpty(alert.RiotId))
            return text;
        return text.Replace(alert.RiotId, displayName, StringComparison.OrdinalIgnoreCase);
    }

    private Node RenderAlertRow(LobbyAlertBanner a, string key, int index)
    {
        string puuid = a.PlayerPuuid;
        bool isEnemy = string.Equals(a.Side, "enemy", StringComparison.OrdinalIgnoreCase);
        string displayName = DisplayName(a, index);

        var actionButtons = new List<Node>(2);
        if (OnOpenEncounters is { } openEnc && (a.Kind == "encounter" || a.EncounterCount > 0))
        {
            actionButtons.Add(new AwA.Arc.Button
            {
                Key = $"{key}-enc-btn",
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    openEnc(puuid);
                },
                Children = [new Text(a.EncounterCount > 0 ? $"相遇({a.EncounterCount})" : "相遇明细")]
            });
        }
        if (OnInspectPlayer is { } inspect)
        {
            actionButtons.Add(new AwA.Arc.Button
            {
                Key = $"{key}-view-btn",
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    inspect(puuid);
                },
                Children = [new Text("查看")]
            });
        }

        var detailParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(a.Detail))
            detailParts.Add(MaskRawName(a.Detail, a, displayName));
        if (!string.IsNullOrWhiteSpace(a.LastSeenAt))
        {
            string rel = FormatUtils.RelativeTime(a.LastSeenAt);
            if (rel != "—")
                detailParts.Add($"最近 {rel}");
        }

        string summarySuffix = $"：{a.RiotId}";
        string summaryText = a.Summary.EndsWith(summarySuffix, StringComparison.Ordinal)
            ? a.Summary[..^summarySuffix.Length]
            : a.Summary;
        summaryText = MaskRawName(summaryText, a, displayName);

        return new Div
        {
            Key = key,
            Class = RowClassFor(a),
            OnClick = _ =>
            {
                if (OnInspectPlayer is { } ins) ins(puuid);
                else OnOpenEncounters?.Invoke(puuid);
            },
            Children =
            [
                new Div
                {
                    Class = "lol-row-tight min-w-0 lol-grow",
                    Children =
                    [
                        new Icon(a.Kind == "encounter" ? ArcIcons.Users : ArcIcons.TriangleAlert)
                        {
                            Key = $"{key}-ic",
                            Size = "14px",
                            Class = IconColorClass(a)
                        },
                        new Div
                        {
                            Class = isEnemy ? "lol-tag lol-tag-negative" : "lol-tag lol-tag-info",
                            Children = [new Text(isEnemy ? "敌方" : "我方")]
                        },
                        new Div
                        {
                            Class = KindBadgeClass(a),
                            Children = [new Text(KindBadgeText(a))]
                        },
                        new Div
                        {
                            Class = "lol-col-tight min-w-0 lol-grow",
                            Children =
                            [
                                new Div
                                {
                                    Class = "lol-row-tight min-w-0 flex-wrap",
                                    Children =
                                    [
                                        new Text(displayName) { Class = "lol-caption font-semibold lol-truncate" },
                                        new Text(summaryText) { Class = "lol-caption lol-truncate" }
                                    ]
                                },
                                detailParts.Count > 0
                                    ? new Text(string.Join(" · ", detailParts)) { Class = "lol-caption lol-truncate" }
                                    : new Div()
                            ]
                        }
                    ]
                },
                new Div { Class = "lol-row-tight shrink-0", Children = new NodeList(actionButtons) }
            ]
        };
    }

    protected override Node Build()
    {
        IReadOnlyList<LobbyAlertBanner> alerts = Alerts;
        if (alerts.Count == 0)
            return new Div();

        var priorityAlerts = new List<LobbyAlertBanner>();
        var encounterAlerts = new List<LobbyAlertBanner>();
        for (int i = 0; i < alerts.Count; i++)
        {
            LobbyAlertBanner a = alerts[i];
            if (string.Equals(a.Kind, "encounter", StringComparison.OrdinalIgnoreCase))
                encounterAlerts.Add(a);
            else
                priorityAlerts.Add(a);
        }

        bool expanded = _expanded.Value;
        var rows = new List<Node>(priorityAlerts.Count + (encounterAlerts.Count > 0 ? 1 + (expanded ? encounterAlerts.Count : 0) : 0));

        // High-severity blacklist / marked alerts stay prominent at the top.
        for (int i = 0; i < priorityAlerts.Count; i++)
        {
            LobbyAlertBanner a = priorityAlerts[i];
            rows.Add(RenderAlertRow(a, $"la-p-{i}-{a.Kind}-{a.PlayerPuuid}", i));
        }

        // Encounter alerts collapse into one sleek 1-line summary bar by default.
        if (encounterAlerts.Count > 0)
        {
            int chipCount = Math.Min(DefaultChipCount, encounterAlerts.Count);
            int overflow = encounterAlerts.Count - chipCount;

            var summaryChildren = new List<Node>(chipCount + 3)
            {
                new Icon(ArcIcons.Users) { Key = "la-enc-sum-ic", Size = "13px", Class = "shrink-0 lol-blue" },
                new Text($"本局遇到过 {encounterAlerts.Count} 位玩家：") { Class = "lol-caption font-semibold lol-nowrap shrink-0" }
            };

            for (int i = 0; i < chipCount; i++)
            {
                LobbyAlertBanner ea = encounterAlerts[i];
                string puuid = ea.PlayerPuuid;
                bool isEnemy = string.Equals(ea.Side, "enemy", StringComparison.OrdinalIgnoreCase);
                string eaName = DisplayName(ea, i);
                string chipLabel = ea.EncounterCount > 0 ? $"{eaName} · {ea.EncounterCount}局" : eaName;

                summaryChildren.Add(new Div
                {
                    Key = $"la-chip-{i}-{puuid}",
                    Class = isEnemy ? "lol-alert-enc-chip lol-alert-enc-chip-enemy" : "lol-alert-enc-chip lol-alert-enc-chip-ally",
                    OnClick = ev =>
                    {
                        ev.StopPropagation();
                        if (OnInspectPlayer is { } ins) ins(puuid);
                        else OnOpenEncounters?.Invoke(puuid);
                    },
                    Children = [new Text(chipLabel) { Class = "lol-truncate" }]
                });
            }

            if (overflow > 0)
            {
                summaryChildren.Add(new Div
                {
                    Key = "la-enc-overflow",
                    Class = "lol-tag lol-mono shrink-0 cursor-pointer",
                    OnClick = ev =>
                    {
                        ev.StopPropagation();
                        _expanded.Value = !_expanded.Peek();
                    },
                    Children = [new Text($"+{overflow}")]
                });
            }

            rows.Add(new Div
            {
                Key = "la-enc-summary",
                Class = "lol-alert-summary-bar",
                OnClick = _ => _expanded.Value = !_expanded.Peek(),
                Children =
                [
                    new Div { Class = "lol-row-tight min-w-0 lol-grow lol-alert-summary-chips", Children = new NodeList(summaryChildren) },
                    new AwA.Arc.Button
                    {
                        Key = "la-enc-toggle",
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        OnClick = ev =>
                        {
                            ev.StopPropagation();
                            _expanded.Value = !_expanded.Peek();
                        },
                        Children = [new Text(expanded ? "收起详情" : "展开详情")]
                    }
                ]
            });

            if (expanded)
            {
                for (int i = 0; i < encounterAlerts.Count; i++)
                {
                    LobbyAlertBanner ea = encounterAlerts[i];
                    rows.Add(RenderAlertRow(ea, $"la-e-{i}-{ea.PlayerPuuid}", i));
                }
            }
        }

        return new Div
        {
            Class = "lol-lobby-alerts",
            Children = new NodeList(rows)
        };
    }
}
