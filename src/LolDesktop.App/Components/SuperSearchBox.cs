using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Encounters;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Global topbar omnibox (Ctrl+K) with instant zero-network local fuzzy matching across cached
/// Friends &amp; Encounters (scored via <see cref="EncounterEngine.ScorePlayerName"/>) plus direct
/// cross-region jump to MatchesPage.
/// </summary>
public sealed partial class SuperSearchBox : Component
{
    public AppState State { get; set; } = null!;

    protected override bool PropsEqual(Component other) => other is SuperSearchBox o && ReferenceEquals(State, o.State);

    protected override void AdoptProps(Component other)
    {
        var o = (SuperSearchBox)other;
        if (!ReferenceEquals(State, o.State))
        {
            if (State is not null) State.FocusSearchRequested -= HandleFocusRequested;
            State = o.State;
            if (_mounted && State is not null) State.FocusSearchRequested += HandleFocusRequested;
            _archiveLoaded = false;
        }
    }

    private sealed record SearchCandidate(
        string Puuid,
        string GameName,
        string TagLine,
        bool IsFriend,
        int EncounterGames,
        int Score)
    {
        public string RiotId => !string.IsNullOrWhiteSpace(TagLine) ? $"{GameName}#{TagLine}" : GameName;
    }

    private readonly Ref<Element> _inputRef = new();
    private readonly State<string> _query = new("");
    private readonly State<bool> _open = new(false);
    private readonly State<int> _archiveRev = new(0);

    private IReadOnlyList<FriendRecord> _cachedFriends = [];
    private IReadOnlyList<EncounterRecord> _cachedEncounters = [];
    private bool _archiveLoaded;
    private bool _archiveLoading;
    private bool _mounted;

    protected override void OnMount()
    {
        _mounted = true;
        if (State is not null)
            State.FocusSearchRequested += HandleFocusRequested;
        EnsureArchiveLoaded();
    }

    protected override void OnUnmount()
    {
        _mounted = false;
        if (State is not null)
            State.FocusSearchRequested -= HandleFocusRequested;
    }

    private void HandleFocusRequested()
    {
        UiDispatcher.Post(() =>
        {
            if (!_mounted) return;
            _open.Value = true;
            EnsureArchiveLoaded();
            try { _inputRef.Current?.Focus(); } catch { }
        });
    }

    private void EnsureArchiveLoaded()
    {
        if (_archiveLoaded || _archiveLoading || State is null) return;
        _archiveLoading = true;
        ILolBackend backend = State.Backend;

        _ = Task.Run(async () =>
        {
            IReadOnlyList<FriendRecord> friends = [];
            IReadOnlyList<EncounterRecord> encounters = [];
            try
            {
                var fTask = backend.GetFriendsAsync();
                var eTask = backend.GetEncountersAsync(limitGames: 40);
                await Task.WhenAll(fTask, eTask).ConfigureAwait(false);
                if (fTask.IsCompletedSuccessfully) friends = fTask.Result.Friends;
                if (eTask.IsCompletedSuccessfully) encounters = eTask.Result;
            }
            catch { }
            finally
            {
                UiDispatcher.Post(() =>
                {
                    _cachedFriends = friends;
                    _cachedEncounters = encounters;
                    _archiveLoaded = true;
                    _archiveLoading = false;
                    if (_mounted) _archiveRev.Value++;
                });
            }
        });
    }

    private IReadOnlyList<SearchCandidate> ComputeMatches(string query)
    {
        var merged = new Dictionary<string, (string Name, string Tag, bool IsFriend, HashSet<long> Games)>(StringComparer.OrdinalIgnoreCase);

        foreach (FriendRecord f in _cachedFriends)
        {
            if (string.IsNullOrWhiteSpace(f.GameName)) continue;
            string key = !string.IsNullOrWhiteSpace(f.Puuid) ? f.Puuid : f.RiotId;
            if (!merged.TryGetValue(key, out var cur))
                cur = (f.GameName, f.GameTag, true, []);
            else
                cur.IsFriend = true;
            merged[key] = cur;
        }

        foreach (EncounterRecord e in _cachedEncounters)
        {
            if (e.LiveSnapshot || string.IsNullOrWhiteSpace(e.GameName)) continue;
            string key = !string.IsNullOrWhiteSpace(e.Puuid) ? e.Puuid : $"{e.GameName}#{e.TagLine}";
            if (!merged.TryGetValue(key, out var cur))
                cur = (e.GameName, e.TagLine ?? "", false, []);
            if (e.GameId > 0) cur.Games.Add(e.GameId);
            if (string.IsNullOrWhiteSpace(cur.Name)) cur.Name = e.GameName;
            if (string.IsNullOrWhiteSpace(cur.Tag)) cur.Tag = e.TagLine ?? "";
            merged[key] = cur;
        }

        string q = (query ?? "").Trim();
        var scored = new List<SearchCandidate>();
        foreach (var (key, v) in merged)
        {
            int score = q.Length == 0 ? 10 : EncounterEngine.ScorePlayerName(q, v.Name, v.Tag);
            if (score <= 0) continue;
            scored.Add(new SearchCandidate(key, v.Name, v.Tag, v.IsFriend, v.Games.Count, score));
        }

        return scored
            .OrderByDescending(s => s.Score)
            .ThenByDescending(s => s.IsFriend)
            .ThenByDescending(s => s.EncounterGames)
            .ThenBy(s => s.RiotId, StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();
    }

    private void CommitJump(string targetQuery)
    {
        string q = (targetQuery ?? "").Trim();
        if (q.Length == 0) return;
        _open.Value = false;
        _query.Value = q;
        State?.NavigateToSearch(q);
    }

    protected override Node Build()
    {
        _ = _archiveRev.Value;
        string q = _query.Value;
        bool open = _open.Value;
        string trimmed = q.Trim();

        var inputBarChildren = new List<Node>(3)
        {
            new Icon(ArcIcons.Search) { Size = "14px", Class = "shrink-0 lol-caption" },
            new AwAUI.UI.Input
            {
                Ref = _inputRef,
                Value = q,
                Placeholder = "搜索玩家 名字#编号 · Ctrl+K",
                Class = "lol-super-input",
                OnFocus = _ =>
                {
                    _open.Value = true;
                    EnsureArchiveLoaded();
                },
                OnInput = ev =>
                {
                    _query.Value = ev.Value ?? "";
                    _open.Value = true;
                    EnsureArchiveLoaded();
                },
                OnSubmit = ev => CommitJump(ev.Value ?? _query.Peek()),
                OnKeyDown = ev =>
                {
                    if (string.Equals(ev.Key, "Escape", StringComparison.OrdinalIgnoreCase))
                    {
                        ev.StopPropagation();
                        _open.Value = false;
                    }
                }
            }
        };

        if (trimmed.Length > 0)
        {
            inputBarChildren.Add(new Div
            {
                Class = "lol-super-clear",
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    _query.Value = "";
                    try { _inputRef.Current?.Focus(); } catch { }
                },
                Children = [new Icon(ArcIcons.X) { Size = "12px" }]
            });
        }
        else if (!open)
        {
            inputBarChildren.Add(new Div
            {
                Class = "lol-super-kbd",
                Children = [new Text("Ctrl+K")]
            });
        }

        var box = new Div
        {
            Key = "ss-box",
            Class = open ? "lol-super-search lol-super-search-open" : "lol-super-search",
            Children =
            [
                new Div
                {
                    Class = "lol-super-bar",
                    OnClick = ev =>
                    {
                        ev.StopPropagation();
                        _open.Value = true;
                        EnsureArchiveLoaded();
                        try { _inputRef.Current?.Focus(); } catch { }
                    },
                    Children = new NodeList(inputBarChildren)
                }
            ]
        };

        if (!open)
        {
            return new Div
            {
                Class = "lol-super-anchor",
                Children = [box]
            };
        }

        var matches = ComputeMatches(trimmed);
        var dropdownChildren = new List<Node>(matches.Count + 2);

        if (trimmed.Length > 0)
        {
            string jumpQ = trimmed;
            dropdownChildren.Add(new Div
            {
                Key = "ss-direct-jump",
                Class = "lol-super-item lol-super-item-primary",
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    CommitJump(jumpQ);
                },
                Children =
                [
                    new Icon(ArcIcons.Search) { Size = "13px", Class = "shrink-0 lol-accent" },
                    new Text($"跨区查询 \"{jumpQ}\"") { Class = "lol-caption font-semibold lol-accent lol-grow lol-truncate" },
                    new Text("Enter") { Class = "lol-super-kbd" }
                ]
            });
        }

        if (matches.Count > 0)
        {
            dropdownChildren.Add(new Text(trimmed.Length > 0 ? "本地好友与相遇命中" : "快速跳转 · 好友与常遇玩家")
            {
                Key = "ss-head",
                Class = "lol-caption px-2 pt-1",
                Style = "font-size:10.5px;"
            });

            for (int i = 0; i < matches.Count; i++)
            {
                SearchCandidate m = matches[i];
                string rid = m.RiotId;
                var badges = new List<Node>(2);
                if (m.IsFriend)
                    badges.Add(new Div { Key = $"bf-{i}", Class = "lol-tag lol-tag-info", Children = [new Text("好友")] });
                if (m.EncounterGames > 0)
                    badges.Add(new Div { Key = $"be-{i}", Class = "lol-tag", Children = [new Text($"相遇 {m.EncounterGames} 局") { Class = "lol-mono" }] });

                dropdownChildren.Add(new Div
                {
                    Key = $"ss-hit-{i}-{m.Puuid}",
                    Class = "lol-super-item",
                    OnClick = ev =>
                    {
                        ev.StopPropagation();
                        CommitJump(rid);
                    },
                    Children =
                    [
                        new Icon(m.IsFriend ? ArcIcons.User : ArcIcons.Clock3) { Size = "13px", Class = "shrink-0 lol-caption" },
                        new Text(rid) { Class = "lol-caption font-semibold lol-grow lol-truncate" },
                        new Div { Class = "lol-row-tight shrink-0", Children = new NodeList(badges) }
                    ]
                });
            }
        }
        else if (trimmed.Length == 0)
        {
            dropdownChildren.Add(new Text("输入昵称或 名字#编号 开始快速检索…") { Key = "ss-empty", Class = "lol-caption p-2" });
        }

        return new Div
        {
            Class = "lol-super-anchor",
            Children =
            [
                box,
                new Div
                {
                    Style = "position:fixed;top:0;left:0;right:0;bottom:0;z-index:810;background:transparent;",
                    OnClick = ev =>
                    {
                        ev.StopPropagation();
                        _open.Value = false;
                    }
                },
                new Div
                {
                    Class = "lol-super-dropdown",
                    OnClick = ev => ev.StopPropagation(),
                    Children = new NodeList(dropdownChildren)
                }
            ]
        };
    }
}
