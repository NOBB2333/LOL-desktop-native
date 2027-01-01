using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Frequent co-players panel splitting recent match history into frequent allies vs opponents
/// with W/L record, win rate chip, last champion icon, and click-to-search action.
/// </summary>
public sealed partial class RecentCoplayersPanel : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public string Puuid { get; set; } = "";
    public bool Compact { get; set; }
    public bool InitiallyExpanded { get; set; } = true;
    public Action<string>? OnSearchPlayer { get; set; }

    protected override bool PropsEqual(Component other) => other is RecentCoplayersPanel o
        && ReferenceEquals(Backend, o.Backend)
        && string.Equals(Puuid, o.Puuid, StringComparison.OrdinalIgnoreCase)
        && Compact == o.Compact
        && InitiallyExpanded == o.InitiallyExpanded;

    protected override void AdoptProps(Component other)
    {
        var o = (RecentCoplayersPanel)other;
        Backend = o.Backend;
        Puuid = o.Puuid;
        Compact = o.Compact;
        InitiallyExpanded = o.InitiallyExpanded;
        OnSearchPlayer = o.OnSearchPlayer;
        TriggerLoad();
    }

    private readonly State<bool> _loading = new(false);
    private readonly State<IReadOnlyList<RecentCoplayerEntry>> _entries = new([]);
    private readonly State<bool> _expanded = new(true);
    private string _loadedPuuid = "";
    private bool _mounted;

    protected override void OnMount()
    {
        _mounted = true;
        _expanded.Value = InitiallyExpanded;
        TriggerLoad();
    }

    protected override void OnUnmount() => _mounted = false;

    private void TriggerLoad()
    {
        string target = (Puuid ?? "").Trim();
        if (string.IsNullOrEmpty(target))
        {
            _loadedPuuid = "";
            _entries.Value = [];
            return;
        }
        if (string.Equals(_loadedPuuid, target, StringComparison.OrdinalIgnoreCase)) return;
        _loadedPuuid = target;
        _loading.Value = true;
        ILolBackend backend = Backend;

        _ = Task.Run(async () =>
        {
            IReadOnlyList<RecentCoplayerEntry> list = [];
            try
            {
                list = await backend.GetRecentCoplayersAsync(target, 20).ConfigureAwait(false);
            }
            catch { }

            UiDispatcher.Post(() =>
            {
                if (!_mounted || !string.Equals(_loadedPuuid, target, StringComparison.OrdinalIgnoreCase)) return;
                _entries.Value = list;
                _loading.Value = false;
            });
        });
    }

    private Node RenderGroup(string key, string title, IReadOnlyList<RecentCoplayerEntry> list, bool isAlly)
    {
        if (list.Count == 0)
        {
            return new Div
            {
                Key = key,
                Class = "lol-col gap-1",
                Children =
                [
                    new Text(title) { Class = isAlly ? "lol-blue text-xs font-bold" : "lol-red text-xs font-bold" },
                    new Text(isAlly ? "近 20 局无重复同排队友" : "近 20 局无重复相遇对手") { Class = "lol-caption" }
                ]
            };
        }

        int takeCount = Compact ? 4 : 8;
        var rows = new List<Node>(Math.Min(takeCount, list.Count));
        for (int i = 0; i < Math.Min(takeCount, list.Count); i++)
        {
            RecentCoplayerEntry e = list[i];
            int games = isAlly ? e.AllyGames : e.EnemyGames;
            int wins = isAlly ? e.AllyWins : e.EnemyWins;
            int losses = Math.Max(0, games - wins);
            double wr = games > 0 ? wins / (double)games : 0;
            string riotId = e.RiotId;

            rows.Add(new Div
            {
                Key = $"{key}-{i}-{e.Puuid}",
                Class = OnSearchPlayer is not null ? "lol-coplayer-row cursor-pointer" : "lol-coplayer-row",
                OnClick = _ => OnSearchPlayer?.Invoke(riotId),
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-tight min-w-0 lol-grow",
                        Children =
                        [
                            new AssetIcon
                            {
                                Key = $"{key}-ic-{i}-{e.LastChampionId}",
                                Backend = Backend,
                                Kind = "champion",
                                AssetId = e.LastChampionId,
                                Label = e.LastChampionName,
                                Size = "sm"
                            },
                            new Div
                            {
                                Class = "lol-col-tight min-w-0 lol-grow",
                                Children =
                                [
                                    new Text(riotId) { Class = "lol-caption font-semibold lol-truncate" },
                                    new Text($"{games} 局 · {wins}胜 {losses}负") { Class = "lol-caption lol-mono" }
                                ]
                            }
                        ]
                    },
                    new Div
                    {
                        Class = wr >= 0.5 ? "lol-tag lol-tag-positive" : "lol-tag lol-tag-negative",
                        Children = [new Text($"{wr * 100:0}%") { Class = "lol-mono" }]
                    }
                ]
            });
        }

        return new Div
        {
            Key = key,
            Class = "lol-col gap-1.5",
            Children =
            [
                new Div
                {
                    Class = "lol-row-between",
                    Children =
                    [
                        new Text(title) { Class = isAlly ? "lol-blue text-xs font-bold" : "lol-red text-xs font-bold" },
                        new Text($"{list.Count} 人") { Class = "lol-caption lol-mono" }
                    ]
                },
                new Div { Class = "lol-col gap-1", Children = new NodeList(rows) }
            ]
        };
    }

    protected override Node Build()
    {
        if (string.IsNullOrWhiteSpace(Puuid)) return new Div();

        var all = _entries.Value;
        var allies = all.Where(e => e.AllyGames > 0).OrderByDescending(e => e.AllyGames).ThenByDescending(e => e.LastPlayedAt, StringComparer.Ordinal).ToList();
        var enemies = all.Where(e => e.EnemyGames > 0).OrderByDescending(e => e.EnemyGames).ThenByDescending(e => e.LastPlayedAt, StringComparer.Ordinal).ToList();
        bool expanded = _expanded.Value;

        if (!_loading.Value && all.Count == 0 && Compact)
            return new Div();

        var header = new Div
        {
            Class = "lol-row-between cursor-pointer",
            OnClick = _ => _expanded.Value = !_expanded.Peek(),
            Children =
            [
                new Div
                {
                    Class = "lol-row-tight",
                    Children =
                    [
                        new Icon(ArcIcons.Users) { Size = "14px" },
                        new Text("近 20 局常排队友与常遇对手") { Class = Compact ? "lol-h3" : "lol-h2" },
                        new Div { Class = "lol-tag lol-tag-info", Children = [new Text($"队友 {allies.Count}") { Class = "lol-mono" }] },
                        new Div { Class = "lol-tag lol-tag-negative", Children = [new Text($"对手 {enemies.Count}") { Class = "lol-mono" }] }
                    ]
                },
                new Icon(expanded ? ArcIcons.ChevronUp : ArcIcons.ChevronDown) { Size = "14px" }
            ]
        };

        if (!expanded)
        {
            return new Div
            {
                Class = Compact ? "lol-panel-muted py-1.5 px-3" : "lol-panel py-2 px-3",
                Children = [header]
            };
        }

        Node body;
        if (_loading.Value && all.Count == 0)
        {
            body = new Text("正在分析近 20 局共同出场玩家…") { Class = "lol-caption" };
        }
        else if (all.Count == 0)
        {
            body = new Text("近 20 局暂无出现 ≥2 次的队友或对手。") { Class = "lol-caption" };
        }
        else
        {
            body = new Div
            {
                Class = "lol-coplayer-grid",
                Children =
                [
                    RenderGroup("cp-ally", "常排队友", allies, isAlly: true),
                    RenderGroup("cp-enemy", "常遇对手", enemies, isAlly: false)
                ]
            };
        }

        return new Div
        {
            Class = Compact ? "lol-panel-muted gap-2" : "lol-panel gap-2",
            Children = [header, body]
        };
    }
}
