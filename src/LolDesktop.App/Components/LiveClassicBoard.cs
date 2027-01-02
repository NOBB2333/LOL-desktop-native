using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Encounters;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Classic 5v5 (and Room phase) live lobby board: Ally Blue section + Enemy Red section.
/// Exposes <see cref="BuildPlayerCard"/> so Classic Ally, Classic Enemy, and Arena Teams
/// share identical <see cref="PlayerCard"/> prop wiring.
/// </summary>
public sealed partial class LiveClassicBoard : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public LiveLobby Lobby { get; set; } = null!;
    public IReadOnlyList<PlayerProfile> Ally { get; set; } = [];
    public IReadOnlyList<PlayerProfile> Enemy { get; set; } = [];
    public bool IsRoom { get; set; }
    public bool WideGrid { get; set; }
    public string? SelfPuuid { get; set; }
    public bool IsDark { get; set; }
    public bool PrivacyActive { get; set; }
    public bool MaskSelfName { get; set; }
    public PlayerTagSettings TagSettings { get; set; } = null!;
    public bool SuppressSelfPartyEncounters { get; set; }
    public int RecentLimit { get; set; } = 10;
    public int RecentColumns { get; set; } = 1;
    public TeamDamageSummary? AllyDamage { get; set; }
    public TeamDamageSummary? EnemyDamage { get; set; }
    public IReadOnlyDictionary<string, int> AllyTones { get; set; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<string, int> EnemyTones { get; set; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<string, IReadOnlyList<string>> NotesMap { get; set; } = new Dictionary<string, IReadOnlyList<string>>();
    public IReadOnlyDictionary<string, JunglePathMap> JungleMaps { get; set; } = new Dictionary<string, JunglePathMap>();
    public IReadOnlyList<EncounterRecord> Encounters { get; set; } = [];
    public Action<PlayerProfile>? OnSelect { get; set; }
    public Action<PlayerProfile, long>? OnOpenMatch { get; set; }
    public Action<PlayerProfile>? OnFocusJungle { get; set; }
    public Action<PlayerProfile>? OnEditNotes { get; set; }
    public Action<EncounterRecord>? OnInspectEncounter { get; set; }
    public Action<PlayerProfile>? OnOpenEncounters { get; set; }

    protected override bool PropsEqual(Component other) => other is LiveClassicBoard o
        && ReferenceEquals(Backend, o.Backend)
        && ReferenceEquals(Lobby, o.Lobby)
        && ReferenceEquals(Ally, o.Ally)
        && ReferenceEquals(Enemy, o.Enemy)
        && ReferenceEquals(AllyDamage, o.AllyDamage)
        && ReferenceEquals(EnemyDamage, o.EnemyDamage)
        && ReferenceEquals(TagSettings, o.TagSettings)
        && ReferenceEquals(AllyTones, o.AllyTones)
        && ReferenceEquals(EnemyTones, o.EnemyTones)
        && ReferenceEquals(NotesMap, o.NotesMap)
        && ReferenceEquals(JungleMaps, o.JungleMaps)
        && ReferenceEquals(Encounters, o.Encounters)
        && IsRoom == o.IsRoom
        && WideGrid == o.WideGrid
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
        var o = (LiveClassicBoard)other;
        Backend = o.Backend;
        Lobby = o.Lobby;
        Ally = o.Ally;
        Enemy = o.Enemy;
        IsRoom = o.IsRoom;
        WideGrid = o.WideGrid;
        SelfPuuid = o.SelfPuuid;
        IsDark = o.IsDark;
        PrivacyActive = o.PrivacyActive;
        MaskSelfName = o.MaskSelfName;
        TagSettings = o.TagSettings;
        SuppressSelfPartyEncounters = o.SuppressSelfPartyEncounters;
        RecentLimit = o.RecentLimit;
        RecentColumns = o.RecentColumns;
        AllyDamage = o.AllyDamage;
        EnemyDamage = o.EnemyDamage;
        AllyTones = o.AllyTones;
        EnemyTones = o.EnemyTones;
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

    private static readonly IReadOnlyDictionary<string, string> EmptyRelationLabels =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<EncounterRecord>> EmptyEncounterIndex =
        new Dictionary<string, IReadOnlyList<EncounterRecord>>(StringComparer.OrdinalIgnoreCase);

    internal static IReadOnlyList<EncounterRecord> NormalizePlayerEncounters(IReadOnlyList<EncounterRecord> records)
    {
        if (records.Count == 0) return [];
        var byGame = new Dictionary<long, EncounterRecord>();
        foreach (EncounterRecord e in records)
        {
            if (e.LiveSnapshot) continue;
            if (!byGame.TryGetValue(e.GameId, out EncounterRecord? existing)
                || (existing.Win is null && e.Win is not null))
            {
                byGame[e.GameId] = e;
            }
        }
        if (byGame.Count == 0) return [];
        return byGame.Values
            .OrderByDescending(r => r.EncounteredAt)
            .ThenByDescending(r => r.GameId)
            .ToList();
    }

    internal static IReadOnlyDictionary<string, IReadOnlyList<EncounterRecord>> BuildEncounterIndex(
        IReadOnlyList<EncounterRecord> encounters)
    {
        if (encounters.Count == 0) return EmptyEncounterIndex;
        var grouped = new Dictionary<string, List<EncounterRecord>>(StringComparer.OrdinalIgnoreCase);
        foreach (EncounterRecord e in encounters)
        {
            if (e.LiveSnapshot || string.IsNullOrWhiteSpace(e.Puuid)) continue;
            if (!grouped.TryGetValue(e.Puuid, out List<EncounterRecord>? list))
            {
                list = [];
                grouped[e.Puuid] = list;
            }
            list.Add(e);
        }
        if (grouped.Count == 0) return EmptyEncounterIndex;
        var index = new Dictionary<string, IReadOnlyList<EncounterRecord>>(grouped.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (puuid, list) in grouped)
        {
            var normalized = NormalizePlayerEncounters(list);
            if (normalized.Count > 0)
                index[puuid] = normalized;
        }
        return index.Count == 0 ? EmptyEncounterIndex : index;
    }

    internal static string? FormatRelationLabel(IReadOnlyList<EncounterRecord> normalizedRecords, long? latestSelfGameId = null)
    {
        if (normalizedRecords.Count == 0) return null;
        EncounterRecord latest = normalizedRecords[0];
        if (latestSelfGameId is > 0 && latest.GameId == latestSelfGameId.Value)
            return string.Equals(latest.Side, "enemy", StringComparison.OrdinalIgnoreCase) ? "上局对手" : "上局队友";
        return normalizedRecords.Count > 1 ? $"遇到过 {normalizedRecords.Count}" : "遇到过";
    }

    internal static IReadOnlyDictionary<string, string> BuildRelationLabels(
        IReadOnlyDictionary<string, IReadOnlyList<EncounterRecord>> encounterIndex,
        long? latestSelfGameId = null)
    {
        if (encounterIndex.Count == 0) return EmptyRelationLabels;
        var labels = new Dictionary<string, string>(encounterIndex.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (puuid, records) in encounterIndex)
        {
            if (FormatRelationLabel(records, latestSelfGameId) is { } label)
                labels[puuid] = label;
        }
        return labels.Count == 0 ? EmptyRelationLabels : labels;
    }

    internal static IReadOnlyDictionary<string, string> BuildRelationLabels(IReadOnlyList<EncounterRecord> encounters) =>
        BuildRelationLabels(BuildEncounterIndex(encounters));

    internal static PlayerCard BuildPlayerCard(
        ILolBackend backend,
        PlayerProfile player,
        PlayerTagSettings tagSettings,
        string? selfPuuid,
        int? selfPartyTone,
        IReadOnlyDictionary<string, int> teamTones,
        IReadOnlyDictionary<string, IReadOnlyList<string>> notesMap,
        IReadOnlyDictionary<string, JunglePathMap> jungleMaps,
        IReadOnlyList<EncounterRecord> encounters,
        int recentLimit,
        int recentColumns,
        bool isDark,
        Action<PlayerProfile>? onSelect,
        Action<PlayerProfile, long>? onOpenMatch,
        Action<PlayerProfile>? onFocusJungle,
        Action<PlayerProfile>? onEditNotes,
        bool isEnemyTeam = false,
        IReadOnlyDictionary<string, string>? relationLabels = null,
        IReadOnlyDictionary<string, IReadOnlyList<EncounterRecord>>? encounterIndex = null,
        Action<EncounterRecord>? onInspectEncounter = null,
        Action<PlayerProfile>? onOpenEncounters = null,
        long? latestSelfGameId = null,
        bool privacyActive = false,
        bool maskSelfName = false,
        int playerIndex = 0)
    {
        PlayerProfile pCap = player;
        bool isSelf = !isEnemyTeam
            && !string.IsNullOrEmpty(selfPuuid)
            && string.Equals(player.Puuid, selfPuuid, StringComparison.OrdinalIgnoreCase);
        int? tone = teamTones.TryGetValue(player.EffectiveRosterKey, out int ti) ? ti : null;
        bool suppressEnc = !tagSettings.ShowMetTag
            || isSelf
            || (!isEnemyTeam && selfPartyTone is not null && tone == selfPartyTone);
        IReadOnlyList<string>? notes = notesMap.TryGetValue(player.Puuid, out var n) ? n : null;
        JunglePathMap? jungleMap = jungleMaps.TryGetValue(player.Puuid, out var jm) ? jm : null;
        string? relLabel = null;
        IReadOnlyList<EncounterRecord>? playerEncounters = null;
        if (!suppressEnc && !string.IsNullOrWhiteSpace(player.Puuid))
        {
            if (encounterIndex is not null)
                encounterIndex.TryGetValue(player.Puuid, out playerEncounters);

            if (relationLabels is not null)
                relationLabels.TryGetValue(player.Puuid, out relLabel);
            else if (playerEncounters is { Count: > 0 })
                relLabel = FormatRelationLabel(playerEncounters, latestSelfGameId);
            else if (encounters.Count > 0)
                relLabel = EncounterEngine.RelationLabel(encounters, player.Puuid, latestSelfGameId);
        }

        return new PlayerCard
        {
            Key = player.EffectiveRosterKey,
            Backend = backend,
            Player = player,
            TagSettings = tagSettings,
            IsSelf = isSelf,
            PremadeToneIndex = tone,
            Notes = notes,
            EncounterRelationLabel = relLabel,
            PlayerEncounters = playerEncounters,
            JungleMap = jungleMap,
            RecentMatchLimit = recentLimit,
            RecentColumns = recentColumns,
            IsDark = isDark,
            PrivacyActive = privacyActive,
            MaskSelfName = maskSelfName,
            PlayerIndex = playerIndex,
            OnSelect = onSelect,
            OnOpenMatch = onOpenMatch is { } openMatch ? gid => openMatch(pCap, gid) : null,
            OnFocusJungle = onFocusJungle,
            OnEditNotes = onEditNotes,
            OnInspectEncounter = onInspectEncounter,
            OnOpenEncounters = onOpenEncounters is { } openEnc ? () => openEnc(pCap) : null,
            OnOpenPlayerProfile = onSelect is { } sel ? () => sel(pCap) : null
        };
    }

    private Node RenderPlayerCard(
        PlayerProfile player,
        int? selfPartyTone,
        IReadOnlyDictionary<string, int> teamTones,
        bool isEnemyTeam,
        IReadOnlyDictionary<string, string> relationLabels,
        IReadOnlyDictionary<string, IReadOnlyList<EncounterRecord>> encounterIndex,
        long? latestSelfGameId,
        int playerIndex) =>
        BuildPlayerCard(
            Backend,
            player,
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
            isEnemyTeam,
            relationLabels,
            encounterIndex,
            OnInspectEncounter,
            OnOpenEncounters,
            latestSelfGameId,
            PrivacyActive,
            MaskSelfName,
            playerIndex);

    private Node BuildTeamSection(
        string key,
        string sectionClass,
        string titleClass,
        string title,
        TeamSummary summary,
        string side,
        IReadOnlyList<PlayerProfile> players,
        TeamDamageSummary? damage,
        IReadOnlyDictionary<string, int> teamTones,
        int? selfPartyTone,
        bool isEnemyTeam,
        string gridClass,
        IReadOnlyDictionary<string, string> relationLabels,
        IReadOnlyDictionary<string, IReadOnlyList<EncounterRecord>> encounterIndex,
        long? latestSelfGameId)
    {
        var cards = players.Select((p, idx) => RenderPlayerCard(p, selfPartyTone, teamTones, isEnemyTeam, relationLabels, encounterIndex, latestSelfGameId, idx)).ToList();

        return new Div
        {
            Key = key,
            Class = sectionClass,
            Children =
            [
                new Div
                {
                    Class = "lol-row-between flex-wrap gap-2",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-tight",
                            Children =
                            [
                                new Text(title) { Class = titleClass },
                                new Text($"{summary.Title} · 均分 {summary.Score:0}") { Class = "lol-caption" }
                            ]
                        },
                        new TeamTagsArea
                        {
                            Backend = Backend,
                            Players = players,
                            Side = side,
                            IsDark = IsDark,
                            DamageBalance = damage,
                            PremadeTones = teamTones
                        }
                    ]
                },
                new Div
                {
                    Class = gridClass,
                    Children = new NodeList(cards)
                }
            ]
        };
    }

    protected override Node Build()
    {
        string gridClass = WideGrid ? "lol-team-grid lol-team-grid-wide" : "lol-team-grid";
        int? selfPartyTone = null;
        long? latestSelfGameId = null;
        if (!string.IsNullOrEmpty(SelfPuuid))
        {
            PlayerProfile? selfPlayer = Ally.FirstOrDefault(p => string.Equals(p.Puuid, SelfPuuid, StringComparison.OrdinalIgnoreCase));
            if (selfPlayer is not null)
            {
                if (SuppressSelfPartyEncounters && AllyTones.TryGetValue(selfPlayer.EffectiveRosterKey, out int st))
                    selfPartyTone = st;
                latestSelfGameId = selfPlayer.RecentMatches.FirstOrDefault(m => m.DurationMinutes > 0)?.GameId;
            }
        }

        IReadOnlyDictionary<string, IReadOnlyList<EncounterRecord>> encounterIndex = BuildEncounterIndex(Encounters);
        IReadOnlyDictionary<string, string> relationLabels = BuildRelationLabels(encounterIndex, latestSelfGameId);

        var sections = new List<Node>(2)
        {
            BuildTeamSection(
                key: "classic-ally",
                sectionClass: "lol-team-section lol-team-blue shrink-0",
                titleClass: "lol-blue",
                title: IsRoom ? "房间成员" : "我方阵容",
                summary: Lobby.AllySummary,
                side: "ally",
                players: Ally,
                damage: AllyDamage,
                teamTones: AllyTones,
                selfPartyTone: selfPartyTone,
                isEnemyTeam: false,
                gridClass: gridClass,
                relationLabels: relationLabels,
                encounterIndex: encounterIndex,
                latestSelfGameId: latestSelfGameId)
        };

        if (Enemy.Count > 0)
        {
            sections.Add(BuildTeamSection(
                key: "classic-enemy",
                sectionClass: "lol-team-section lol-team-red shrink-0",
                titleClass: "lol-red",
                title: "敌方阵容",
                summary: Lobby.EnemySummary,
                side: "enemy",
                players: Enemy,
                damage: EnemyDamage,
                teamTones: EnemyTones,
                selfPartyTone: null,
                isEnemyTeam: true,
                gridClass: gridClass,
                relationLabels: relationLabels,
                encounterIndex: encounterIndex,
                latestSelfGameId: latestSelfGameId));
        }

        return new Div
        {
            Class = "lol-col gap-3",
            Children = new NodeList(sections)
        };
    }
}
