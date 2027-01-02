using System.Text.Json;
using System.Text.Json.Serialization;

namespace LolDesktop.Core.Domain;

public enum DataMode { Live, Fixture }

public enum ConnectionStatus { Disconnected, Connecting, Connected, Error }

public enum AccountPresence
{
    Offline,
    Online,
    Away,
    InQueue,
    CustomLobby,
    ReadyCheck,
    ChampSelect,
    InGame,
    Spectating,
    EndOfGame,
    Unknown
}

public static class DomainConstants
{
    public const string AppVersion = "4.2.0";
    public const string AppName = "桌上英雄联盟";
    public const string AppId = "com.nobb2333.lol-desktop-awaui";
    public const string DataDirName = "lol-desktop-awaui";
    public const string ProjectUrl = "https://github.com/NOBB2333/LOL-desktop-native";
    public const string UpdateCheckUrl = "https://api.github.com/repos/NOBB2333/LOL-desktop-native/releases/latest";
    public const string AnnouncementsUrl = "https://api.github.com/repos/NOBB2333/LOL-desktop-native/contents/announcements";
    public const string LiveClientDataUrl = "https://127.0.0.1:2999/liveclientdata/allgamedata";
    public const int TeamBlue = 100;
    public const int TeamRed = 200;
    public const int DefaultProfileIconId = 29;
    public const int SmiteSpellId = 11;
    public const int FlashSpellId = 4;
    public const int CurrentConfigVersion = 25;
    public const string TimelineCachePrefix = "v4:";
    public const string ChampionAbilitiesCachePrefix = "v1:";
    public const string ChampionAbilityValuesCachePrefix = "v6:";
}

/// <summary>Structured error hierarchy using C# 15 closed record for exhaustive switch matching.</summary>
public closed record DomainError(string Code, string Message)
{
    public sealed record LcuNotRunning(string Message = "未检测到正在运行的英雄联盟客户端") : DomainError("LcuNotRunning", Message);
    public sealed record LcuRequestFailed(string Message) : DomainError("LcuRequestFailed", Message);
    public sealed record SummonerLookupFailed(string Message) : DomainError("SummonerLookupFailed", Message);
    public sealed record PlatformMismatch(string Message) : DomainError("PlatformMismatch", Message);
    public sealed record AccountChanged(string Message = "客户端账号已切换，请刷新") : DomainError("AccountChanged", Message);
    public sealed record InvalidRequest(string Message) : DomainError("InvalidRequest", Message);
    public sealed record TimelineUnavailable(string Message) : DomainError("TimelineUnavailable", Message);
    public sealed record ExternalFailed(string Message) : DomainError("ExternalFailed", Message);
}

public sealed record DataStatus(
    string Source,
    string FetchedAt,
    string? ExpiresAt = null,
    bool IsStale = false,
    long? FetchMs = null,
    string? Error = null)
{
    public static DataStatus Empty(string source = "unavailable") =>
        new(source, DateTimeOffset.UtcNow.ToString("O"));
}

public sealed record RankQueueSummary(
    string QueueType,
    string Tier,
    string Division,
    int LeaguePoints,
    int Wins,
    int Losses);

public sealed record ConnectionState(
    ConnectionStatus Status,
    string? Phase,
    string? SummonerName,
    string? GameName,
    string? TagLine,
    string? Puuid,
    int? SummonerLevel,
    int? ProfileIconId,
    string? PlatformId,
    string? Region,
    AccountPresence Presence,
    RankQueueSummary? SoloRank,
    RankQueueSummary? FlexRank,
    string? QueueLabel,
    string? Message,
    string CheckedAt)
{
    public static ConnectionState Disconnected(string? message = "未检测到英雄联盟客户端") =>
        new(
            ConnectionStatus.Disconnected,
            null, null, null, null, null,
            null, null, null, null,
            AccountPresence.Offline,
            null, null, null,
            message,
            DateTimeOffset.UtcNow.ToString("O"));

    public string DisplayName =>
        !string.IsNullOrWhiteSpace(GameName) ? GameName :
        !string.IsNullOrWhiteSpace(SummonerName) ? SummonerName : "未连接账号";

    public string DisplayTag =>
        !string.IsNullOrWhiteSpace(TagLine) ? $"#{TagLine}" : "";

    public string RiotId =>
        !string.IsNullOrWhiteSpace(TagLine) ? $"{DisplayName}#{TagLine}" : DisplayName;
}

public sealed record PlayerStatSummary(
    string Puuid,
    int? SummonerLevel,
    RankQueueSummary? SoloRank,
    RankQueueSummary? FlexRank,
    string? GameName = null,
    string? TagLine = null,
    int? ProfileIconId = null);

public sealed record ItemSummary(int Id, string Name = "", string IconUrl = "", int? Slot = null);

public sealed record SpellSummary(int Id, string Name = "", string IconUrl = "");

public sealed record RuneSummary(int Id, string Name = "", string Style = "", string IconUrl = "");

public sealed record BanSummary(
    int Id,
    string Name = "",
    string IconUrl = "",
    string? Side = null,
    int? PickTurn = null,
    string? BannedBy = null);

public sealed record RecentMatch(
    long GameId,
    int? QueueId,
    int ChampionId,
    string ChampionName,
    string QueueName,
    string Position,
    int Kills,
    int Deaths,
    int Assists,
    double DurationMinutes,
    IReadOnlyList<ItemSummary> Items,
    IReadOnlyList<SpellSummary> SummonerSpells,
    IReadOnlyList<RuneSummary> Runes,
    int DamageDealt,
    int DamageTaken,
    int Heal,
    int GoldEarned,
    int Cs,
    double DamageShare,
    double? KillParticipation,
    double? DamageTakenShare = null,
    double? GoldShare = null,
    double? CsShare = null,
    double? VisionScoreShare = null,
    int? TeamSize = null,
    int? TeamKills = null,
    int? TeamDamageTaken = null,
    int? EnemyMissingPings = null,
    int? VisionScore = null,
    int? EarlyDeathsWithEnemyJungler = null,
    int? SoloKills = null,
    int? TakedownsFirstXMinutes = null,
    int? JungleCsBefore10Minutes = null,
    int? AlliedJungleMonsterKills = null,
    int? EnemyJungleMonsterKills = null,
    int? DragonTakedowns = null,
    int? BaronTakedowns = null,
    int? RiftHeraldTakedowns = null,
    int? ScuttleCrabKills = null,
    string Performance = "solid",
    string? Mvp = null,
    bool Win = false,
    string PlayedAt = "",
    bool? GameEndedInSurrender = null,
    bool? GameEndedInEarlySurrender = null);

public sealed record MatchParticipant(
    string Puuid,
    string GameName,
    string? TagLine,
    bool IsBot,
    int ChampionId,
    string ChampionName,
    string Side,
    int? Team,
    string Position,
    int Kills,
    int Deaths,
    int Assists,
    int DamageDealt,
    int DamageTaken,
    int GoldEarned,
    int Cs,
    bool Win,
    IReadOnlyList<ItemSummary>? Items = null,
    IReadOnlyList<SpellSummary>? SummonerSpells = null,
    IReadOnlyList<RuneSummary>? Runes = null,
    int Heal = 0,
    double DamageShare = 0,
    double DamageTakenShare = 0,
    double? KillParticipation = null,
    int TowerDamage = 0,
    int TurretKills = 0,
    int WardsPlaced = 0,
    int WardsKilled = 0,
    int VisionScore = 0,
    int VisionWardsBought = 0,
    int SightWardsBought = 0)
{
    public string DisplayRiotId =>
        !string.IsNullOrWhiteSpace(TagLine) ? $"{GameName}#{TagLine}" : GameName;
}

public sealed record MatchSummary(
    long GameId,
    int ChampionId,
    string ChampionName,
    string Position,
    int QueueId,
    string QueueName,
    string Result,
    string Kda,
    int Kills,
    int Deaths,
    int Assists,
    double DurationMinutes,
    IReadOnlyList<ItemSummary> Items,
    IReadOnlyList<SpellSummary> SummonerSpells,
    IReadOnlyList<RuneSummary> Runes,
    int DamageDealt,
    int DamageTaken,
    double DamageTakenShare,
    int Heal,
    int GoldEarned,
    int Cs,
    int TowerDamage,
    int TurretKills,
    bool TowerLeader,
    double DamageShare,
    double? KillParticipation,
    string Performance,
    string? Mvp,
    int? TeamKills,
    IReadOnlyList<MatchParticipant> Participants,
    IReadOnlyList<string> Bans,
    IReadOnlyList<BanSummary>? BanDetails,
    string PlayedAt,
    DataStatus DataStatus,
    bool IsUnfinished = false,
    string? OutcomeLabel = null);

public sealed record ChampionUsage(
    int ChampionId,
    string ChampionName,
    int Games,
    int Wins,
    double WinRate);

public sealed record JungleZoneRatios(double Top, double Mid, double Bot);

public sealed record JungleCampCounts(int Blue = 0, int Red = 0, int Wolves = 0, int Raptors = 0)
{
    public int Total => Blue + Red + Wolves + Raptors;
    public int Get(string camp) => camp switch
    {
        "blue" => Blue,
        "red" => Red,
        "wolves" => Wolves,
        "raptors" => Raptors,
        _ => 0
    };
}

public sealed record JungleCampGroups(
    JungleCampCounts BlueOwn,
    JungleCampCounts BlueInvade,
    JungleCampCounts RedOwn,
    JungleCampCounts RedInvade);

public sealed record JunglePathPoint(double X, double Y, string Zone);

public sealed record JunglePathMap(
    int Games,
    int ChampionId,
    JungleZoneRatios Zone,
    JungleCampGroups Camps,
    int Level3,
    int Level4,
    int BlueGames,
    int RedGames,
    IReadOnlyList<JunglePathPoint> MinutePoints,
    IReadOnlyList<JunglePathPoint> GankPoints,
    IReadOnlyList<JunglePathPoint> Level3Points,
    IReadOnlyList<JunglePathPoint> Level4Points);

public sealed record JunglePreference(
    int SampleSize,
    int Wins,
    double WinRate,
    string Style,
    string Label,
    string Evidence,
    double AverageKda,
    double AverageKillParticipation,
    double AverageCsPerMinute,
    double? AverageEarlyTakedowns,
    double? AverageObjectiveTakedowns,
    double? AverageEnemyJungleMonsters,
    IReadOnlyList<ChampionUsage> MainChampions,
    int CurrentChampionGames);

public sealed record ScoreComponent(string Key, string Label, double Score, double MaxScore, string Evidence);

public sealed record ScoreBreakdown(double Total, double Confidence, IReadOnlyList<ScoreComponent> Components);

public sealed record MapPoint(double X, double Y)
{
    public bool IsKnown => X > 0 || Y > 0;
}

public sealed record MatchTimelineParticipant(int ParticipantId, int Team, int ChampionId);

public sealed record MatchTimelineFrame(
    int Minute,
    int BlueGold,
    int RedGold,
    int GoldDiff,
    int BlueCs,
    int RedCs,
    IReadOnlyList<int> Gold,
    IReadOnlyList<int> Level,
    IReadOnlyList<int> Damage,
    IReadOnlyList<int> Taken,
    IReadOnlyList<MapPoint> Positions,
    int? BlueXp = null,
    int? RedXp = null,
    IReadOnlyList<int>? Xp = null,
    IReadOnlyList<int>? Cs = null,
    long? TimestampMs = null,
    IReadOnlyList<int>? BuildingDamage = null)
{
    /// <summary>Exact sample time in seconds (real frame timestamp when known, otherwise the rounded minute mark).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public double SampleSeconds => TimestampMs is > 0 ? TimestampMs.Value / 1000.0 : Minute * 60.0;
}

/// <summary>
/// Normalized timeline event. For <c>ITEM_PURCHASED</c>, <c>SKILL_LEVEL_UP</c>, and <c>WARD_KILL</c>,
/// <see cref="KillerId"/> carries the acting <c>participantId</c>; for <c>WARD_PLACED</c>, prefer <see cref="CreatorId"/> (falling back to <see cref="KillerId"/>).
/// <c>ITEM_SOLD</c> / <c>ITEM_DESTROYED</c> / <c>ITEM_UNDO</c> also carry the acting <c>participantId</c> in <see cref="KillerId"/>;
/// <c>ITEM_UNDO</c> keeps Riot's <c>beforeId</c> / <c>afterId</c> in <see cref="BeforeItemId"/> / <see cref="AfterItemId"/>.
/// </summary>
public sealed record MatchTimelineEvent(
    string Type,
    int Seconds,
    int Team,
    int KillerId,
    int VictimId,
    int AssistCount,
    IReadOnlyList<int> AssistIds,
    int KillerChampionId,
    int VictimChampionId,
    double PosX,
    double PosY,
    string MonsterType = "",
    string MonsterSubType = "",
    string BuildingType = "",
    string TowerType = "",
    string LaneType = "",
    int ShutdownBounty = 0,
    int? ItemId = null,
    int? SkillSlot = null,
    string? LevelUpType = null,
    string? WardType = null,
    int? CreatorId = null,
    int? BeforeItemId = null,
    int? AfterItemId = null)
{
    public bool HasPosition => PosX > 0 || PosY > 0;
}

public sealed record MatchTimeline(
    long GameId,
    int DurationSeconds,
    IReadOnlyList<MatchTimelineParticipant> Participants,
    IReadOnlyList<MatchTimelineFrame> Frames,
    IReadOnlyList<MatchTimelineEvent> Events);

public sealed record GameRecordingPlayer(
    string Puuid,
    string Rid,
    string Team,
    string Champ,
    int Cid,
    string Pos,
    int Lvl,
    int K,
    int D,
    int A,
    int Cs,
    double Ward,
    bool Dead,
    double Respawn,
    bool Bot,
    IReadOnlyList<int> Items,
    IReadOnlyList<string> Spells);

public sealed record GameRecordingSelf(
    string Rid,
    double Gold,
    int Lvl,
    double Ad,
    double Ap,
    double Armor,
    double Mr,
    double Ms,
    double Hp,
    double MaxHp);

public sealed record GameRecordingFrame(
    double T,
    long GameId,
    string SampledAt,
    IReadOnlyList<GameRecordingPlayer> Players,
    GameRecordingSelf? Me);

public sealed record GameRecording(
    long GameId,
    int IntervalSeconds,
    int RecordedGames,
    IReadOnlyList<GameRecordingFrame> Frames);

public sealed record GameRecordingMeta(
    long GameId,
    int FrameCount,
    int IntervalSeconds,
    string GameMode,
    string UpdatedAt);

public sealed record PlayerProfile(
    string? RosterKey,
    string Puuid,
    string GameName,
    string TagLine,
    bool IsBot,
    int ChampionId,
    string ChampionName,
    int ProfileIconId,
    int? SummonerLevel,
    string AssignedPosition,
    IReadOnlyList<SpellSummary> SummonerSpells,
    string RankTier,
    string RankDivision,
    int LeaguePoints,
    int Wins,
    int Losses,
    RankQueueSummary? SoloRank,
    RankQueueSummary? FlexRank,
    IReadOnlyList<RecentMatch> RecentMatches,
    IReadOnlyList<ChampionUsage> TopChampions,
    ScoreBreakdown Score,
    JunglePreference? JunglePreference,
    int EncounterCount,
    string? LastEncounteredAt,
    bool? IsPremade,
    string? PremadeGroup,
    IReadOnlyList<string> PremadeWith,
    IReadOnlyList<string> PremadePositions,
    int PositionGames,
    double PositionWinRate,
    int CurrentChampionGames,
    double CurrentChampionWinRate,
    double ChampionPoolConcentration,
    string? Privacy,
    bool DataComplete,
    IReadOnlyList<string> UnavailableSources,
    DataStatus DataStatus,
    IReadOnlyList<string>? MainPositions = null,
    IReadOnlyList<ChampionMasteryEntry>? TopMasteries = null,
    bool IsAutofill = false,
    int? OfficialTeamParticipantId = null,
    double? SurrenderRate = null,
    int SurrenderSample = 0)
{
    public string RiotId =>
        !string.IsNullOrWhiteSpace(TagLine) ? $"{GameName}#{TagLine}" : GameName;

    public string EffectiveRosterKey =>
        !string.IsNullOrWhiteSpace(RosterKey) ? RosterKey : Puuid;
}

public sealed record CompositionScore(double Early, double Mid, double Late, double Teamfight);

public sealed record TeamSummary(
    string Side,
    double Score,
    string Title,
    string? FocusPlayerPuuid,
    IReadOnlyList<string> Strengths,
    IReadOnlyList<string> Risks,
    CompositionScore? Composition);

public sealed record LiveTeam(
    string Id,
    string Label,
    string Side,
    IReadOnlyList<PlayerProfile> Players,
    TeamSummary? Summary);

public sealed record LiveLoadingProgress(
    bool Active,
    int Completed,
    int Total,
    int Queued,
    int Failed,
    long ElapsedMs,
    long? FirstPlayerMs,
    string? ErrorName = null);

public sealed record LiveLobby(
    LiveLoadingProgress? Loading,
    string Id,
    int QueueId,
    string GameMode,
    string Phase,
    IReadOnlyList<PlayerProfile> Ally,
    IReadOnlyList<PlayerProfile> Enemy,
    TeamSummary AllySummary,
    TeamSummary EnemySummary,
    string LayoutKind,
    IReadOnlyList<LiveTeam>? Teams,
    MatchSummary? RecentMatch,
    string GeneratedAt,
    bool IsFixture,
    long GameId = 0,
    bool Unchanged = false,
    long Version = 0,
    TeamDamageSummary? BlueDamage = null,
    TeamDamageSummary? RedDamage = null,
    string? BpPhase = null,
    double? BpRemainingSeconds = null,
    IReadOnlyList<LiveBenchChampion>? BenchChampions = null,
    LiveRespawnStatus? SelfRespawn = null,
    bool IsGsmEnriched = false,
    int? AramTeamSide = null);

public sealed record ChampionOverview(
    int Id,
    string Name,
    string Alias,
    IReadOnlyList<string> Abilities,
    IReadOnlyList<string> Roles,
    string Tier,
    double WinRate,
    double PickRate,
    double BanRate,
    double Kda,
    string IconUrl,
    string BaseSource,
    string StatsSource,
    string StatsRegion,
    string StatsTier,
    DataStatus DataStatus);

public sealed record ChampionPassive(
    string Name,
    string Description,
    string IconPath,
    string VideoPath = "",
    string VideoImagePath = "");

public sealed record ChampionAbility(
    string Slot,
    string Name,
    string Description,
    string DynamicDescription,
    IReadOnlyList<double> Cooldown,
    IReadOnlyList<double> Cost,
    IReadOnlyList<double> Range,
    string IconPath,
    string VideoPath = "",
    string VideoImagePath = "");

public sealed record ChampionAbilities(
    int ChampionId,
    string Alias,
    string Name,
    string Title,
    ChampionPassive? Passive,
    IReadOnlyList<ChampionAbility> Spells);

public sealed record ChampionAbilityRatioItem(
    double? Ratio = null,
    IReadOnlyList<double>? Ratios = null,
    string? Stat = null);

public sealed record ChampionAbilityValueEntry(
    IReadOnlyList<double> Values,
    double? Ratio = null,
    IReadOnlyList<double>? Ratios = null,
    string? RatioStat = null,
    IReadOnlyList<ChampionAbilityRatioItem>? RatioItems = null,
    bool Percent = false);

public sealed record ChampionAbilityValueSet(
    string Slot,
    IReadOnlyDictionary<string, ChampionAbilityValueEntry> Values);

public sealed record ChampionAbilityValues(
    string Alias,
    IReadOnlyList<ChampionAbilityValueSet> Spells);

public sealed record EncounterRecord(
    long GameId,
    string Puuid,
    string GameName,
    string TagLine,
    int ChampionId,
    string ChampionName,
    string Side,
    string? Result,
    string EncounteredAt,
    string? SelfPuuid = null,
    string? SelfGameName = null,
    string? SelfTagLine = null,
    int? SelfChampionId = null,
    string? SelfChampionName = null,
    string? SelfPosition = null,
    int? SelfKills = null,
    int? SelfDeaths = null,
    int? SelfAssists = null,
    bool? SelfWin = null,
    int? QueueId = null,
    string? QueueName = null,
    int? Kills = null,
    int? Deaths = null,
    int? Assists = null,
    bool? Win = null,
    string? Position = null,
    bool LiveSnapshot = false);

public sealed record FriendGroup(int Id, string Name, int Priority);

public sealed record FriendRecord(
    string Id,
    string Puuid,
    long SummonerId,
    string GameName,
    string GameTag,
    int Icon,
    int GroupId,
    string Availability,
    string GameStatus,
    bool CanSpectate,
    string? FriendsSince,
    string? LastGameAt,
    string? SpectatorKey = null,
    string? GroupName = null,
    int GroupPriority = 0,
    string? PresenceQueue = null,
    int? PresenceChampionId = null,
    string? PresenceChampionName = null,
    long? PresenceGameStartMs = null,
    string? PresenceRankTier = null,
    string? PresenceRankDivision = null,
    string? PresenceSkinName = null,
    string? PresenceSummary = null)
{
    public string RiotId => !string.IsNullOrWhiteSpace(GameTag) ? $"{GameName}#{GameTag}" : GameName;
}

public sealed record FriendToolsSnapshot(
    IReadOnlyList<FriendGroup> Groups,
    IReadOnlyList<FriendRecord> Friends);

public sealed record DeletedFriendRecord(
    string Id,
    string Puuid,
    long SummonerId,
    string GameName,
    string GameTag,
    int Icon,
    int GroupId,
    string? DeletedAt)
{
    public string RiotId => !string.IsNullOrWhiteSpace(GameTag) ? $"{GameName}#{GameTag}" : GameName;
}

public sealed record FriendDeleteResultEntry(string Id, bool Ok, string Reason);

public sealed record FriendDeleteOutcome(
    IReadOnlyList<FriendDeleteResultEntry> Results,
    int Deleted,
    int Failed);

public sealed record RestoreFriendResult(
    bool Ok,
    string Reason,
    bool Added,
    string GameName,
    string GameTag);

public sealed record SpectateResult(bool Ok, string Reason, string Route = "");

public sealed record FinalBpRecord(
    string Id,
    int QueueId,
    string GameMode,
    IReadOnlyList<int> AllyChampionIds,
    IReadOnlyList<string> AllyChampions,
    IReadOnlyList<int> EnemyChampionIds,
    IReadOnlyList<string> EnemyChampions,
    double AllyScore,
    double EnemyScore,
    string? AiSummary,
    string CreatedAt);

public sealed record DashboardSnapshot(
    ConnectionState Connection,
    IReadOnlyList<MatchSummary> RecentMatches,
    IReadOnlyList<EncounterRecord> RecentEncounters,
    string Patch,
    int CachedChampions,
    HiddenMmrEstimate? HiddenMmr = null);

public sealed record SummonerSearchCandidate(
    string GameName,
    string TagLine,
    string Puuid,
    string? SgpServerId = null,
    int? SummonerLevel = null,
    RankQueueSummary? SoloRank = null,
    RankQueueSummary? FlexRank = null)
{
    public string RiotId => !string.IsNullOrWhiteSpace(TagLine) ? $"{GameName}#{TagLine}" : GameName;
}

public sealed record RegionProbeStep(string ServerId, bool Found);

public sealed record SummonerRegionProbe(string? Located, IReadOnlyList<RegionProbeStep> Probed);

public sealed record SummonerSearchResult(
    string Query,
    bool HasTag,
    bool RequiresTag,
    string SearchType,
    SummonerRegionProbe? Regions,
    IReadOnlyList<SummonerSearchCandidate> Candidates);

public sealed record MatchHistoryPage(
    IReadOnlyList<MatchSummary> Matches,
    int Page,
    int PageSize,
    bool HasMore,
    string? SubjectPuuid,
    string? SubjectName,
    string? SubjectTag,
    int? SubjectLevel,
    string? SubjectPlatformId,
    RankQueueSummary? SoloRank,
    RankQueueSummary? FlexRank,
    string Source,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record ShortcutValidation(bool Valid, IReadOnlyList<string> Errors, string Preview);

public sealed record ShortcutSendResult(bool Ok, string ShortcutId, IReadOnlyList<string> Lines, string? Error = null);

public sealed record AutomationActionResult(
    string ActionType,
    int ActionId,
    int ChampionId,
    bool Executed,
    string Reason);

public sealed record AssetPayload(
    string Kind,
    long Id,
    string MimeType,
    byte[] Bytes,
    string? FallbackUrl,
    string Source)
{
    public bool HasBytes => Bytes.Length > 0;
    public bool IsLcu => string.Equals(Source, "lcu", StringComparison.OrdinalIgnoreCase);
}

public sealed record ClaimItem(
    string Key,
    string Source,
    string SourceLabel,
    string Id,
    string Title,
    string Detail,
    string? IconUrl,
    int Count,
    string? ParentId = null,
    IReadOnlyList<string>? Selections = null);

public sealed record ClaimSourceSummary(string Source, string Label, int Count);

public sealed record ClaimSnapshot(
    IReadOnlyList<ClaimItem> Items,
    IReadOnlyList<ClaimSourceSummary> Sources,
    int Total);

public sealed record ClaimResultEntry(
    string Source,
    string Id,
    string Title,
    string? Detail = null,
    string? Reason = null)
{
    public bool Ok => string.IsNullOrEmpty(Reason);
}

public sealed record ClaimOutcome(
    IReadOnlyList<ClaimResultEntry> Claimed,
    int ClaimedCount,
    int FailedCount);

public sealed record GameflowActionResult(string Action, bool Ok, string Phase, string Reason);

public sealed record ClientLaunchEntry(string Id, string Label, string Detail, string Path);

public sealed record ClientLaunchResult(bool Ok, string Reason, string Id, string Label);

public sealed record ReleaseUpdate(
    string Version,
    string Title,
    string PublishedAt,
    string Url,
    string Notes);

public sealed record AnnouncementNotice(
    string Id,
    string FileName,
    string Title,
    string Body,
    string PublishedAt,
    bool IsPreview = false);

public sealed record LocalPlayerHit(
    string Puuid,
    string GameName,
    string TagLine,
    int EncounterGames,
    bool IsFriend,
    string? LastSeenAt,
    string LastChampion)
{
    public string RiotId => !string.IsNullOrWhiteSpace(TagLine) ? $"{GameName}#{TagLine}" : GameName;
}

public sealed record LcuEventMessage(string Uri, string? EventType = null, string? DataJson = null, string? Phase = null);

public sealed record PlayerNotesEntry(IReadOnlyList<string> Notes);

public sealed record AppPaths(string AppDataPath, string ConfigPath, string DatabasePath);

public sealed record FixturePreviewOptions(
    bool SelfSideRed = false,
    bool PhaseRoom = false,
    bool FrameDamage = true,
    bool HasRecording = false,
    int RecordedGames = 0,
    int QueueId = 420);

public sealed record EncounterRelationship(
    string Puuid,
    string GameName,
    string TagLine,
    int TotalGames,
    int AllyGames,
    int EnemyGames,
    int AllyWins,
    int EnemyWins,
    string LastEncounteredAt,
    int DaysSinceLast,
    IReadOnlyList<EncounterRecord> Records,
    int DecidedGames = 0,
    int TotalWins = 0,
    int TotalLosses = 0)
{
    public string RiotId => !string.IsNullOrWhiteSpace(TagLine) ? $"{GameName}#{TagLine}" : GameName;
    public double? WinRate => DecidedGames > 0 ? TotalWins / (double)DecidedGames : null;
}

public sealed record ChampionMetaEntry(int Id, string Name, string Alias, string Title = "");
public sealed record QueueMetaEntry(int Id, string Name, string GameMode = "");

public sealed record UiPreferences(
    bool RailCollapsed = false,
    int RecentLimit = 10,
    int RecentColumns = 1,
    string MatchViewMode = "detail",
    string ChampionViewMode = "list",
    string StatsRegion = "kr",
    bool StatsRegionPinned = false,
    string StatsTier = "emerald_plus",
    string SeenAnnouncementId = "");

public sealed record ReplayStatus(
    bool Available,
    bool Watchable,
    string State,
    double DownloadProgress,
    string? PatchMismatch = null,
    string? Error = null);

public sealed record AramBalanceEntry(
    int ChampionId,
    string OverallStatus,
    double? DamageDealt = null,
    double? DamageTaken = null,
    double? AttackSpeed = null,
    double? AbilityHaste = null,
    double? Healing = null,
    double? Tenacity = null,
    double? ShieldAmount = null,
    double? EnergyRegen = null,
    double? AreaOfEffectDamage = null);

public sealed record MatchupCounterEntry(
    int OpponentChampionId,
    string OpponentName,
    double WinRate,
    double LaneKillRate,
    int Games,
    bool IsStale = false);

public sealed record CnPatchNote(
    string Version,
    long PublishedAtEpoch,
    string Summary,
    IReadOnlyList<string> Highlights,
    bool IsFresh,
    string Source);

public sealed record TeamDamageSummary(
    double PhysicalShare,
    double MagicShare,
    double MixedShare,
    int KnownCount,
    int TotalCount,
    string Assessment);

public sealed record LpSnapshotEntry(
    int RankScore,
    int TotalGames,
    long ObservedAt);

public sealed record HiddenMmrEstimate(
    int EstimatedMmr,
    int OffsetFromRank,
    string Label,
    int SampleCount,
    int DoubledGamesDetected,
    bool FallbackToLobby,
    IReadOnlyList<int> RecentLpDeltas);

public sealed record WinProbPoint(
    int Minute,
    double BlueWinProb,
    int GoldDiff,
    int XpDiff,
    int KillDiff,
    int TowerDiff,
    int DragonDiff,
    int BaronDiff);

public sealed record TurningPoint(
    int Minute,
    double DeltaBlue,
    double BeforeProb,
    double AfterProb,
    string Description,
    string Kind);

public sealed record DeathAttributionEntry(
    int TimeSeconds,
    string Kind,
    int AttackerCount,
    int AllyNearbyCount,
    double OutnumberedFactor,
    bool Traded,
    bool PartnerDuty,
    double PenaltyScore,
    string Summary);

public sealed record RoleSubScores(
    string Position,
    double Lane,
    double Teamfight,
    double DeathQuality,
    double Growth,
    double Resources,
    double Vision,
    double Duty,
    double Overall);

public sealed record TeamUpEvidenceGroup(
    int GroupIndex,
    IReadOnlyList<string> Puuids,
    int MinSharedGames,
    IReadOnlyList<long> SharedGameIds);

public sealed record TaggedPlayerExportItem(
    string TargetPuuid,
    IReadOnlyList<string> Notes,
    long UpdatedAt);

public sealed record TaggedPlayersExportFile(
    string Type,
    int DatabaseVersion,
    string ExportedAt,
    IReadOnlyList<TaggedPlayerExportItem> Entries);

public sealed record FailedRequestEntry(
    string Method,
    string Endpoint,
    int StatusCode,
    string Summary,
    long TimestampMs);

public sealed record LiveInGamePlayer(
    string RiotId,
    string Team,
    string ChampionName,
    int ChampionId,
    string Position,
    int Level,
    int Kills,
    int Deaths,
    int Assists,
    int Cs,
    double WardScore,
    bool IsDead,
    double RespawnRemaining,
    int EquippedItemGold,
    IReadOnlyList<int> ItemIds,
    bool IsSelf = false);

public sealed record LiveInGameEvent(
    string EventName,
    double EventTimeSeconds,
    string KillerName,
    string VictimName,
    string Summary,
    int Team);

public sealed record LiveInGamePoint(
    double GameTimeSeconds,
    int ItemGoldDiff,
    int KillDiff,
    int TowerDiff,
    int DragonDiff,
    int BaronDiff,
    double BlueWinProb);

public sealed record LiveInGameSnapshot(
    double GameTimeSeconds,
    int BlueKills,
    int RedKills,
    int BlueTowers,
    int RedTowers,
    int BlueDragons,
    int RedDragons,
    int BlueBarons,
    int RedBarons,
    int BlueHeralds,
    int RedHeralds,
    int BlueItemGold,
    int RedItemGold,
    double? SelfCurrentGold,
    string? SelfRiotId,
    IReadOnlyList<LiveInGamePlayer> Players,
    IReadOnlyList<LiveInGameEvent> RecentEvents,
    IReadOnlyList<LiveInGamePoint> Curve,
    string Source,
    int BlueInhibs = 0,
    int RedInhibs = 0,
    int BlueGrubs = 0,
    int RedGrubs = 0,
    int BlueElders = 0,
    int RedElders = 0);

public sealed record MatchFilterOptions(
    string ResultFilter = "all",
    int? QueueId = null,
    bool IncludeUnfinished = false);
