using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Live;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Arena (CHERRY) multi-team live lobby board. Reuses
/// <see cref="LiveClassicBoard.BuildPlayerCard"/> so card wiring stays unified.
/// </summary>
public sealed partial class LiveArenaBoard : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public LiveLobby Lobby { get; set; } = null!;
    public string? SelfPuuid { get; set; }
    public bool IsDark { get; set; }
    public bool PrivacyActive { get; set; }
    public bool MaskSelfName { get; set; }
    public PlayerTagSettings TagSettings { get; set; } = null!;
    public bool SuppressSelfPartyEncounters { get; set; }
    public int RecentLimit { get; set; } = 10;
    public int RecentColumns { get; set; } = 1;
    public IReadOnlyDictionary<string, IReadOnlyList<string>> NotesMap { get; set; } = new Dictionary<string, IReadOnlyList<string>>();
    public IReadOnlyDictionary<string, JunglePathMap> JungleMaps { get; set; } = new Dictionary<string, JunglePathMap>();
    public IReadOnlyList<EncounterRecord> Encounters { get; set; } = [];
    public Action<PlayerProfile>? OnSelect { get; set; }
    public Action<PlayerProfile, long>? OnOpenMatch { get; set; }
    public Action<PlayerProfile>? OnFocusJungle { get; set; }
    public Action<PlayerProfile>? OnEditNotes { get; set; }
    public Action<EncounterRecord>? OnInspectEncounter { get; set; }
    public Action<PlayerProfile>? OnOpenEncounters { get; set; }

    protected override bool PropsEqual(Component other) => other is LiveArenaBoard o
        && ReferenceEquals(Backend, o.Backend)
        && ReferenceEquals(Lobby, o.Lobby)
        && ReferenceEquals(TagSettings, o.TagSettings)
        && ReferenceEquals(NotesMap, o.NotesMap)
        && ReferenceEquals(JungleMaps, o.JungleMaps)
        && ReferenceEquals(Encounters, o.Encounters)
        && string.Equals(SelfPuuid, o.SelfPuuid, StringComparison.Ordinal)
        && IsDark == o.IsDark
        && PrivacyActive == o.PrivacyActive
        && MaskSelfName == o.MaskSelfName
        && SuppressSelfPartyEncounters == o.SuppressSelfPartyEncounters
        && RecentLimit == o.RecentLimit
        && RecentColumns == o.RecentColumns
        && (OnInspectEncounter is null) == (o.OnInspectEncounter is null)
        && (OnOpenEncounters is null) == (o.OnOpenEncounters is null);

    protected override void AdoptProps(Component other)
    {
        var o = (LiveArenaBoard)other;
        Backend = o.Backend;
        Lobby = o.Lobby;
        SelfPuuid = o.SelfPuuid;
        IsDark = o.IsDark;
        PrivacyActive = o.PrivacyActive;
        MaskSelfName = o.MaskSelfName;
        TagSettings = o.TagSettings;
        SuppressSelfPartyEncounters = o.SuppressSelfPartyEncounters;
        RecentLimit = o.RecentLimit;
        RecentColumns = o.RecentColumns;
        NotesMap = o.NotesMap;
        JungleMaps = o.JungleMaps;
        Encounters = o.Encounters;
        OnSelect = o.OnSelect;
        OnOpenMatch = o.OnOpenMatch;
        OnFocusJungle = o.OnFocusJungle;
        OnEditNotes = o.OnEditNotes;
        OnInspectEncounter = o.OnInspectEncounter;
        OnOpenEncounters = o.OnOpenEncounters;
    }

    protected override Node Build()
    {
        IReadOnlyList<LiveTeam> teams = Lobby.Teams ?? [];
        long? latestSelfGameId = null;
        if (!string.IsNullOrEmpty(SelfPuuid))
        {
            foreach (LiveTeam t in teams)
            {
                PlayerProfile? selfPlayer = t.Players.FirstOrDefault(p => string.Equals(p.Puuid, SelfPuuid, StringComparison.OrdinalIgnoreCase));
                if (selfPlayer is not null)
                {
                    latestSelfGameId = selfPlayer.RecentMatches.FirstOrDefault(m => m.DurationMinutes > 0)?.GameId;
                    break;
                }
            }
        }
        IReadOnlyDictionary<string, IReadOnlyList<EncounterRecord>> encounterIndex = LiveClassicBoard.BuildEncounterIndex(Encounters);
        IReadOnlyDictionary<string, string> relationLabels = LiveClassicBoard.BuildRelationLabels(encounterIndex, latestSelfGameId);
        var teamNodes = new List<Node>(teams.Count);

        foreach (LiveTeam team in teams)
        {
            bool isEnemy = string.Equals(team.Side, "enemy", StringComparison.OrdinalIgnoreCase);
            string sideCls = isEnemy ? "lol-team-section lol-team-red shrink-0" : "lol-team-section lol-team-blue shrink-0";
            var teamPlayers = LivePanelLogic.SortByRoleOrder(team.Players, Lobby.Phase);
            var teamTones = PremadeGroups.AssignPremadeTones(teamPlayers);

            int? selfPartyTone = null;
            if (SuppressSelfPartyEncounters && !string.IsNullOrEmpty(SelfPuuid))
            {
                PlayerProfile? selfInTeam = teamPlayers.FirstOrDefault(p => string.Equals(p.Puuid, SelfPuuid, StringComparison.OrdinalIgnoreCase));
                if (selfInTeam is not null && teamTones.TryGetValue(selfInTeam.EffectiveRosterKey, out int st))
                    selfPartyTone = st;
            }

            var headerLeftChildren = new List<Node>
            {
                new Text(team.Label) { Class = isEnemy ? "lol-red" : "lol-blue" }
            };
            if (team.Summary is { } ts)
            {
                headerLeftChildren.Add(new Text($"{ts.Title} · 均分 {ts.Score:0}") { Class = "lol-caption" });
            }

            var cards = teamPlayers.Select((p, idx) => (Node)LiveClassicBoard.BuildPlayerCard(
                Backend,
                p,
                TagSettings,
                SelfPuuid,
                selfPartyTone,
                teamTones,
                NotesMap,
                JungleMaps,
                Encounters,
                RecentLimit,
                RecentColumns,
                IsDark,
                OnSelect,
                OnOpenMatch,
                OnFocusJungle,
                OnEditNotes,
                relationLabels: relationLabels,
                encounterIndex: encounterIndex,
                onInspectEncounter: OnInspectEncounter,
                onOpenEncounters: OnOpenEncounters,
                latestSelfGameId: latestSelfGameId,
                privacyActive: PrivacyActive,
                maskSelfName: MaskSelfName,
                playerIndex: idx)).ToList();

            teamNodes.Add(new Div
            {
                Key = $"arena-team-{team.Id}",
                Class = sideCls,
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-between flex-wrap gap-2",
                        Children =
                        [
                            new Div { Class = "lol-row-tight", Children = new NodeList(headerLeftChildren) },
                            new TeamTagsArea
                            {
                                Key = $"arena-tags-{team.Id}",
                                Backend = Backend,
                                Players = teamPlayers,
                                Side = team.Side,
                                IsDark = IsDark,
                                PremadeTones = teamTones
                            }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-team-grid-arena",
                        Children = new NodeList(cards)
                    }
                ]
            });
        }

        return new Div
        {
            Class = "lol-col gap-3",
            Children = new NodeList(teamNodes)
        };
    }
}
