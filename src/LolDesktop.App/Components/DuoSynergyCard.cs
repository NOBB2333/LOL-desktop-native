using System.Runtime.CompilerServices;
using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Live;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Compact live-rail card surfacing historical duo / mid-jungle synergy hints for current allies,
/// strictly respecting Streamer / Privacy mode masking.
/// </summary>
public sealed partial class DuoSynergyCard : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public IReadOnlyList<PlayerProfile> AllyPlayers { get; set; } = [];
    public string? SelfPuuid { get; set; }
    public bool PrivacyActive { get; set; }
    public bool MaskSelfName { get; set; }

    protected override bool PropsEqual(Component other) => other is DuoSynergyCard o
        && ReferenceEquals(Backend, o.Backend)
        && SameRoster(AllyPlayers, o.AllyPlayers)
        && string.Equals(SelfPuuid, o.SelfPuuid, StringComparison.OrdinalIgnoreCase)
        && PrivacyActive == o.PrivacyActive
        && MaskSelfName == o.MaskSelfName;

    protected override void AdoptProps(Component other)
    {
        var o = (DuoSynergyCard)other;
        bool scopeChanged = !ReferenceEquals(Backend, o.Backend)
            || !SameRoster(AllyPlayers, o.AllyPlayers)
            || !string.Equals(SelfPuuid, o.SelfPuuid, StringComparison.OrdinalIgnoreCase);

        Backend = o.Backend;
        AllyPlayers = o.AllyPlayers;
        SelfPuuid = o.SelfPuuid;
        PrivacyActive = o.PrivacyActive;
        MaskSelfName = o.MaskSelfName;

        if (scopeChanged)
            TriggerLoad(force: true);
    }

    private static bool SameRoster(IReadOnlyList<PlayerProfile> a, IReadOnlyList<PlayerProfile> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].EffectiveRosterKey, b[i].EffectiveRosterKey, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private readonly State<IReadOnlyList<DuoSynergyHint>> _hints = new([]);
    private readonly State<bool> _loading = new(false);
    private string _loadedKey = "";
    private int _loadGen;
    private CancellationTokenSource? _cts;
    private bool _mounted;

    protected override void OnMount()
    {
        _mounted = true;
        TriggerLoad(force: false);
    }

    protected override void OnUnmount()
    {
        _mounted = false;
        _loadGen++;
        CancelLoad();
    }

    private void CancelLoad()
    {
        CancellationTokenSource? cts = _cts;
        _cts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void TriggerLoad(bool force)
    {
        if (!_mounted || Backend is null || AllyPlayers.Count < 2) return;
        string rosterSig = string.Join(",", AllyPlayers.Select(p => p.EffectiveRosterKey));
        string key = $"{RuntimeHelpers.GetHashCode(Backend)}:{SelfPuuid ?? ""}:{rosterSig}";
        if (!force && _loadedKey == key) return;

        _loadedKey = key;
        int gen = ++_loadGen;
        CancelLoad();
        var cts = new CancellationTokenSource();
        _cts = cts;
        CancellationToken ct = cts.Token;

        _loading.Value = true;
        ILolBackend backend = Backend;
        IReadOnlyList<PlayerProfile> allies = AllyPlayers.ToList();
        string? selfPuuid = SelfPuuid;

        _ = Task.Run(async () =>
        {
            IReadOnlyList<DuoSynergyHint> hints = [];
            try
            {
                hints = await backend.GetDuoSynergiesAsync(allies, selfPuuid, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch { }
            finally
            {
                cts.Dispose();
            }

            if (ct.IsCancellationRequested) return;
            UiDispatcher.Post(() =>
            {
                if (!_mounted || gen != _loadGen || ct.IsCancellationRequested) return;
                _hints.Value = hints;
                _loading.Value = false;
            });
        }, ct);
    }

    protected override Node Build()
    {
        IReadOnlyList<DuoSynergyHint> hints = _hints.Value;
        bool loading = _loading.Value;

        if (!loading && hints.Count == 0)
            return new Div();

        var header = new Div
        {
            Class = "lol-row-between",
            Children =
            [
                new Div
                {
                    Class = "lol-row-tight",
                    Children =
                    [
                        new Icon(ArcIcons.Sparkles) { Size = "13px", Class = "lol-accent shrink-0" },
                        new Text("双排与中野协同") { Class = "lol-h3" }
                    ]
                },
                hints.Count > 0
                    ? new Div { Class = "lol-tag lol-tag-accent", Children = [new Text($"{hints.Count} 位")] }
                    : new Text("分析中…") { Class = "lol-caption" }
            ]
        };

        if (loading && hints.Count == 0)
        {
            return new Div
            {
                Class = "lol-panel gap-1.5 py-2.5 px-3",
                Children = [header, new Text("正在分析本队历史同排协同…") { Class = "lol-caption" }]
            };
        }

        var cards = new List<Node>(hints.Count);
        for (int i = 0; i < hints.Count; i++)
        {
            DuoSynergyHint h = hints[i];
            int allyIdx = i;
            string? role = null;
            for (int ai = 0; ai < AllyPlayers.Count; ai++)
            {
                if (string.Equals(AllyPlayers[ai].Puuid, h.PartnerPuuid, StringComparison.OrdinalIgnoreCase))
                {
                    allyIdx = ai;
                    role = AllyPlayers[ai].AssignedPosition;
                    break;
                }
            }

            string displayPartner = PrivacyMasker.MaskName(
                h.PartnerRiotId,
                role,
                allyIdx,
                enabled: PrivacyActive,
                isSelf: false,
                maskSelf: MaskSelfName);

            var pairChips = new List<Node>(h.TopPairs.Count);
            for (int pi = 0; pi < Math.Min(3, h.TopPairs.Count); pi++)
            {
                DuoChampPair pair = h.TopPairs[pi];
                pairChips.Add(new Div
                {
                    Key = $"duo-pair-{i}-{pi}-{pair.SelfChampionId}-{pair.PartnerChampionId}",
                    Class = "lol-duo-pair-chip",
                    Children =
                    [
                        new AssetIcon { Key = $"dp-s-{i}-{pi}", Backend = Backend, Kind = "champion", AssetId = pair.SelfChampionId, Label = pair.SelfChampionName, Size = "2xs" },
                        new Text("+") { Class = "lol-caption" },
                        new AssetIcon { Key = $"dp-p-{i}-{pi}", Backend = Backend, Kind = "champion", AssetId = pair.PartnerChampionId, Label = pair.PartnerChampionName, Size = "2xs" },
                        new Text($"{pair.Games}局 {pair.WinRate * 100:0}%")
                        {
                            Class = pair.WinRate >= 0.5 ? "lol-caption lol-mono lol-win" : "lol-caption lol-mono lol-red"
                        }
                    ]
                });
            }

            cards.Add(new Div
            {
                Key = $"duo-item-{i}-{h.PartnerPuuid}",
                Class = "lol-duo-card",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-between gap-2",
                        Children =
                        [
                            new Text(displayPartner) { Class = "lol-caption font-semibold lol-truncate" },
                            new Div
                            {
                                Class = h.WinRate >= 0.5 ? "lol-tag lol-tag-positive" : "lol-tag lol-tag-negative",
                                Children = [new Text($"{h.SharedGames}局 · {h.WinRate * 100:0}%") { Class = "lol-mono" }]
                            }
                        ]
                    },
                    pairChips.Count > 0
                        ? new Div { Class = "lol-row-wrap", Style = "gap:4px;", Children = new NodeList(pairChips) }
                        : new Div()
                ]
            });
        }

        return new Div
        {
            Class = "lol-panel gap-2 py-2.5 px-3",
            Children =
            [
                header,
                new Div { Class = "lol-col gap-1.5", Children = new NodeList(cards) }
            ]
        };
    }
}
