using System.Globalization;
using System.Text;
using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Matches;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Full split/index match history detail view:
/// - Header bar with result/outcome badge, JSON &amp; CSV exports via MatchExportFormatter + AppHost.PickSaveFileAsync, and optional close button
/// - Hero loadout banner (champion, K/D/A, performance, 8 item slots, spells, runes)
/// - 6-stat strip (duration / kills / damage / gold / vision / towers)
/// - Ally / Enemy BanDetails groups
/// - Dense 11-column 10-player breakdown (horizontal scroll safe) with SubjectPuuid + HighlightPuuids highlighting
/// </summary>
public sealed partial class MatchHistoryDetail : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public MatchSummary Match { get; set; } = null!;
    public string? SubjectPuuid { get; set; }
    public IReadOnlyList<string>? HighlightPuuids { get; set; }
    public bool IsDark { get; set; }
    public Action? OnClose { get; set; }
    public Action<string>? OnExported { get; set; }
    public Action<string>? OnExportError { get; set; }

    protected override bool PropsEqual(Component other) => other is MatchHistoryDetail o
        && ReferenceEquals(Backend, o.Backend)
        && Match.GameId == o.Match.GameId
        && Match.Participants.Count == o.Match.Participants.Count
        && string.Equals(SubjectPuuid, o.SubjectPuuid, StringComparison.OrdinalIgnoreCase)
        && StringListEqual(HighlightPuuids, o.HighlightPuuids)
        && IsDark == o.IsDark;

    private static bool StringListEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        int ac = a?.Count ?? 0;
        int bc = b?.Count ?? 0;
        if (ac != bc) return false;
        for (int i = 0; i < ac; i++)
        {
            if (!string.Equals(a![i], b![i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    protected override void AdoptProps(Component other)
    {
        var o = (MatchHistoryDetail)other;
        Backend = o.Backend;
        Match = o.Match;
        SubjectPuuid = o.SubjectPuuid;
        HighlightPuuids = o.HighlightPuuids;
        IsDark = o.IsDark;
        OnClose = o.OnClose;
        OnExported = o.OnExported;
        OnExportError = o.OnExportError;
    }

    private readonly State<bool> _exporting = new(false);
    private bool _mounted;

    protected override void OnMount() => _mounted = true;
    protected override void OnUnmount() => _mounted = false;

    private static string SourceLabel(string? source) => (source ?? "") switch
    {
        "lcu" => "客户端实时",
        "sgp" => "服务器战绩",
        "fixture" => "预览数据",
        string s when s.Contains("sqlite", StringComparison.OrdinalIgnoreCase) => "本地缓存",
        _ => "来源暂不可用"
    };

    private static string ShortDate(string? iso)
    {
        if (FormatUtils.ParseTimestamp(iso) is { } dto)
            return dto.LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(iso) ? "—" : iso;
    }

    private static string PerformanceLabel(string? perf) => perf switch
    {
        "carry" => "出色",
        "carried" => "躺赢",
        "struggling" => "低迷",
        _ => "正常"
    };

    private void ExportMatch(string ext)
    {
        if (_exporting.Peek()) return;
        MatchSummary m = Match;
        _exporting.Value = true;

        _ = Task.Run(async () =>
        {
            try
            {
                string suggested = $"lol-match-{m.GameId}.{ext}";
                string? path = await AppHost.PickSaveFileAsync($"导出对局 {m.GameId} ({ext.ToUpperInvariant()})", suggested, ext).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(path)) return;

                string content = ext == "json"
                    ? MatchExportFormatter.FormatJson(m)
                    : MatchExportFormatter.FormatCsv(m);

                // MatchExportFormatter.FormatCsv already includes leading U+FEFF BOM; avoid double BOM
                await File.WriteAllTextAsync(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)).ConfigureAwait(false);

                AppHost.Toast($"已导出 {ext.ToUpperInvariant()}", path, ToastTone.Success);
                UiDispatcher.Post(() => OnExported?.Invoke(path));
            }
            catch (Exception ex)
            {
                string msg = string.IsNullOrWhiteSpace(ex.Message) ? "导出失败" : ex.Message;
                AppHost.Toast($"导出 {ext.ToUpperInvariant()} 失败", msg, ToastTone.Danger);
                UiDispatcher.Post(() => OnExportError?.Invoke(msg));
            }
            finally
            {
                UiDispatcher.Post(() =>
                {
                    if (_mounted) _exporting.Value = false;
                });
            }
        });
    }

    protected override Node Build()
    {
        MatchSummary m = Match;
        bool isUnfinished = m.IsUnfinished || m.DurationMinutes <= 0;
        bool isWin = !isUnfinished && m.Result == "胜利";
        string resultText = isUnfinished ? "未完成" : isWin ? "胜利" : "失败";
        string rootCls = isUnfinished ? "lol-mh lol-mh-unfinished" : isWin ? "lol-mh lol-mh-win" : "lol-mh lol-mh-loss";

        // 1. Header Bar
        var actionButtons = new List<Node>
        {
            new AwA.Arc.Button
            {
                Key = $"mh-exp-json-{m.GameId}",
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                Disabled = _exporting.Value,
                OnClick = ev => ExportMatch("json"),
                Children = [new Text("导出 JSON")]
            },
            new AwA.Arc.Button
            {
                Key = $"mh-exp-csv-{m.GameId}",
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                Disabled = _exporting.Value,
                OnClick = ev => ExportMatch("csv"),
                Children = [new Text("导出 CSV")]
            }
        };
        if (OnClose is { } closeCb)
        {
            actionButtons.Add(new AwA.Arc.Button
            {
                Key = $"mh-close-{m.GameId}",
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = ev => closeCb(),
                Children = [new Icon(ArcIcons.X) { Size = "15px" }]
            });
        }

        var header = new Div
        {
            Class = "lol-mh-header",
            Children =
            [
                new Div
                {
                    Class = "lol-col-tight min-w-0",
                    Children =
                    [
                        new Text($"对局详情 · #{m.GameId} · {ShortDate(m.PlayedAt)}") { Class = "lol-caption lol-mono" },
                        new Div
                        {
                            Class = "lol-row-wrap",
                            Children =
                            [
                                new Div { Class = isUnfinished ? "lol-mh-dot lol-mh-dot-amber" : isWin ? "lol-mh-dot lol-mh-dot-win" : "lol-mh-dot lol-mh-dot-loss" },
                                new Text(resultText) { Class = isUnfinished ? "lol-amber lol-h1" : isWin ? "lol-win lol-h1" : "lol-red lol-h1" },
                                !string.IsNullOrWhiteSpace(m.OutcomeLabel) && !string.Equals(m.OutcomeLabel, m.Result, StringComparison.Ordinal)
                                    ? new Div { Class = "lol-tag lol-tag-accent", Children = [new Text(m.OutcomeLabel)] }
                                    : new Div(),
                                new Text(m.QueueName) { Class = "lol-text-secondary" },
                                new Text(isUnfinished ? "训练 / 中途退出" : FormatUtils.DurationLabel(m.DurationMinutes)) { Class = "lol-caption lol-mono" }
                            ]
                        }
                    ]
                },
                new Div { Class = "lol-row-tight shrink-0", Children = new NodeList(actionButtons) }
            ]
        };

        // 2. Hero Loadout Banner
        var heroSlots = LineupPairing.ItemsWithSlots(m.Items, 8);
        var heroItemNodes = new List<Node>(8);
        for (int s = 0; s < 8; s++)
        {
            ItemSummary? it = heroSlots[s];
            heroItemNodes.Add(it is { Id: > 0 }
                ? new AssetIcon { Key = $"mh-hi-{m.GameId}-{s}", Backend = Backend, Kind = "item", AssetId = it.Id, Label = it.Name, Size = "item" }
                : new Div
                {
                    Key = $"mh-hi-{m.GameId}-{s}",
                    Class = s == 6 ? "lol-item-slot lol-item-slot-trinket" : "lol-item-slot",
                    Children = [new Text(s == 6 ? "饰" : s == 7 ? "任" : "") { Class = "lol-caption" }]
                });
        }

        var heroBanner = new Div
        {
            Class = "lol-mh-hero",
            Children =
            [
                new Div
                {
                    Class = "lol-row min-w-0",
                    Children =
                    [
                        new AssetIcon { Backend = Backend, Kind = "champion", AssetId = m.ChampionId, Label = m.ChampionName, Size = "xl" },
                        new Div
                        {
                            Class = "lol-col-tight min-w-0",
                            Children =
                            [
                                new Text(m.ChampionName) { Class = "lol-h1 lol-truncate" },
                                new Text($"{FormatUtils.PositionLabel(m.Position)} · {SourceLabel(m.DataStatus?.Source)}") { Class = "lol-caption lol-truncate" },
                                new Text(ShortDate(m.PlayedAt)) { Class = "lol-caption lol-mono" }
                            ]
                        }
                    ]
                },
                new Div
                {
                    Class = "lol-col-tight",
                    Children =
                    [
                        new Text("K / D / A") { Class = "lol-caption" },
                        new Text($"{m.Kills} / {m.Deaths} / {m.Assists}") { Class = "lol-h1 lol-mono lol-nowrap" },
                        new Text($"{FormatUtils.KdaRatioText(m.Kills, m.Deaths, m.Assists)} KDA") { Class = "lol-caption lol-accent lol-mono" }
                    ]
                },
                new Div
                {
                    Class = "lol-col-tight",
                    Children =
                    [
                        new Text(!string.IsNullOrEmpty(m.Mvp) ? m.Mvp : "本局表现") { Class = "lol-caption" },
                        new Text(PerformanceLabel(m.Performance)) { Class = "lol-h2" },
                        new Text($"参团 {FormatUtils.PercentOrDash(m.KillParticipation)}") { Class = "lol-caption lol-accent lol-mono" }
                    ]
                },
                new Div
                {
                    Class = "lol-mh-loadout",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-tight",
                            Children =
                            [
                                new Text("装备") { Class = "lol-caption w-10 shrink-0" },
                                new Div { Class = "lol-row-tight", Children = new NodeList(heroItemNodes) }
                            ]
                        },
                        new Div
                        {
                            Class = "lol-row-wrap",
                            Children =
                            [
                                new Div
                                {
                                    Class = "lol-row-tight",
                                    Children =
                                    [
                                        new Text("技能") { Class = "lol-caption" },
                                        ..m.SummonerSpells.Take(2).Select((sp, i) =>
                                            new AssetIcon { Key = $"mh-hsp-{i}-{sp.Id}", Backend = Backend, Kind = "spell", AssetId = sp.Id, Label = sp.Name, Size = "sm" })
                                    ]
                                },
                                new Div
                                {
                                    Class = "lol-row-tight",
                                    Children =
                                    [
                                        new Text("符文") { Class = "lol-caption" },
                                        ..m.Runes.Take(2).Select((rn, i) =>
                                            new AssetIcon { Key = $"mh-hrn-{i}-{rn.Id}", Backend = Backend, Kind = "perk", AssetId = rn.Id, Label = rn.Name, Size = "sm", Round = true })
                                    ]
                                },
                                m.TowerLeader ? new Div { Class = "lol-tag lol-tag-warning", Children = [new Text("推塔王")] } : new Div()
                            ]
                        }
                    ]
                }
            ]
        };

        // 3. 6-Stat Strip: duration / kills / damage / gold / vision / towers
        MatchParticipant? subjectPart = !string.IsNullOrWhiteSpace(SubjectPuuid)
            ? m.Participants.FirstOrDefault(p => string.Equals(p.Puuid, SubjectPuuid, StringComparison.OrdinalIgnoreCase))
            : m.Participants.FirstOrDefault(p => p.ChampionId == m.ChampionId && p.Side != "enemy");
        int visionScore = subjectPart?.VisionScore ?? 0;
        int wardsPlaced = subjectPart?.WardsPlaced ?? 0;
        int wardsKilled = subjectPart?.WardsKilled ?? 0;

        Node StatTile(string key, string label, string value, string sub) => new Div
        {
            Key = key,
            Class = "lol-mh-stat",
            Children =
            [
                new Text(label) { Class = "lol-kpi-label" },
                new Text(value) { Class = "lol-mh-stat-val lol-mono" },
                new Text(sub) { Class = "lol-kpi-sub lol-mono" }
            ]
        };

        var statStrip = new Div
        {
            Class = "lol-mh-stats",
            Children =
            [
                StatTile("st-dur", "时长", isUnfinished ? "未完成" : FormatUtils.DurationLabel(m.DurationMinutes), $"补刀 {m.Cs}"),
                StatTile("st-kill", "击杀", $"{m.Kills} / {m.Deaths} / {m.Assists}", $"队伍击杀 {m.TeamKills?.ToString(CultureInfo.InvariantCulture) ?? "—"}"),
                StatTile("st-dmg", "伤害", FormatUtils.CompactNumber(m.DamageDealt), $"占队 {Math.Round(m.DamageShare * 100):0}% · 疗 {FormatUtils.CompactNumber(m.Heal)}"),
                StatTile("st-gold", "经济", FormatUtils.CompactGold(m.GoldEarned), $"承伤 {FormatUtils.CompactNumber(m.DamageTaken)} ({Math.Round(m.DamageTakenShare * 100):0}%)"),
                StatTile("st-vis", "视野", visionScore.ToString(CultureInfo.InvariantCulture), $"插 {wardsPlaced} / 排 {wardsKilled}"),
                StatTile("st-twr", "推塔", $"{m.TurretKills} 座", $"塔伤 {FormatUtils.CompactNumber(m.TowerDamage)}")
            ]
        };

        // 4. Shared BanDetailsStrip + 11-column MatchParticipantTable
        var teamBody = new List<Node>
        {
            new Div
            {
                Class = "lol-row-between flex-wrap",
                Children =
                [
                    new Text("十人完整数据与禁选") { Class = "lol-h2" },
                    new Text($"队伍击杀 {m.TeamKills?.ToString(CultureInfo.InvariantCulture) ?? "—"} · 支持导出完整 JSON / 29列 CSV") { Class = "lol-caption" }
                ]
            },
            new BanDetailsStrip
            {
                Key = $"mh-bans-{m.GameId}",
                Backend = Backend,
                Match = m,
                ShowPickTurn = true
            }
        };

        if (m.Participants.Count > 0)
        {
            teamBody.Add(new MatchParticipantTable
            {
                Key = $"mh-tbl-{m.GameId}",
                Backend = Backend,
                Match = m,
                SubjectPuuid = SubjectPuuid,
                HighlightPuuids = HighlightPuuids,
                Dense = false
            });
        }
        else
        {
            teamBody.Add(new Text("该对局暂无十人参与者明细。") { Class = "lol-caption" });
        }

        return new Div
        {
            Class = rootCls,
            Children =
            [
                header,
                heroBanner,
                statStrip,
                new Div { Class = "lol-mh-teams", Children = new NodeList(teamBody) }
            ]
        };
    }
}
