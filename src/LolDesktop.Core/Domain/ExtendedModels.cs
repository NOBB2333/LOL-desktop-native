namespace LolDesktop.Core.Domain;

// #1 Champion Build / Rune / Skill / Synergy / Arena & ARAM Mayhem (海克斯大乱斗) Models

public sealed record BuildRuneSet(
    int PrimaryStyleId,
    int SubStyleId,
    IReadOnlyList<int> PrimaryPerkIds,
    IReadOnlyList<int> SubPerkIds,
    IReadOnlyList<int> StatShardIds,
    int Games,
    double WinRate,
    double PickRate);

public sealed record BuildItemPath(
    IReadOnlyList<int> ItemIds,
    int Games,
    double WinRate,
    double PickRate,
    string? Label = null);

public sealed record BuildSpellCombo(
    IReadOnlyList<int> SpellIds,
    int Games,
    double WinRate,
    double PickRate);

public sealed record BuildSkillOrder(
    IReadOnlyList<string> Sequence,
    IReadOnlyList<string> MaxPriority,
    int Games,
    double WinRate,
    double PickRate);

public sealed record ChampionPartnerEntry(
    int ChampionId,
    string ChampionName,
    string Position,
    int Games,
    double WinRate,
    double SynergyDelta);

public sealed record ChampionMatchupDetail(
    int OpponentChampionId,
    string OpponentName,
    string Position,
    int Games,
    double WinRate,
    double? LaneKillRate = null,
    double? EnemyWinRate = null,
    double? EnemyLaneKillRate = null,
    bool TwoSidedVerified = false);

public sealed record AugmentRecommendation(
    int AugmentId,
    string Name,
    string Rarity,
    string Grade,
    int Games,
    double WinRate,
    double PickRate,
    double Lift,
    double? AveragePlace = null,
    double? FirstPlaceRate = null,
    string Description = "");

public sealed record MayhemAugmentRankItem(
    int AugmentId,
    string Name,
    string Rarity,
    string Tier,
    int Games,
    double WinRate,
    double PickRate,
    IReadOnlyList<int> TopChampions);

public sealed record ChampionBuildGuide(
    int ChampionId,
    string Mode,
    string Position,
    string Source,
    string Patch,
    int SampleGames,
    double WinRate,
    double PickRate,
    double BanRate,
    bool LowSample,
    IReadOnlyList<BuildRuneSet> Runes,
    IReadOnlyList<BuildItemPath> StarterItems,
    IReadOnlyList<BuildItemPath> CoreItems,
    IReadOnlyList<BuildItemPath> Boots,
    IReadOnlyList<BuildSpellCombo> Spells,
    IReadOnlyList<BuildSkillOrder> SkillOrders,
    IReadOnlyList<ChampionPartnerEntry> Synergies,
    IReadOnlyList<ChampionMatchupDetail> Matchups,
    IReadOnlyList<AugmentRecommendation> Augments,
    double? AveragePlace = null,
    double? FirstPlaceRate = null,
    string? UpdatedAt = null);

// #2 ChampSelect Mastery, Bench & Alert Models

public sealed record ChampionMasteryEntry(
    int ChampionId,
    string ChampionName,
    int ChampionLevel,
    long ChampionPoints,
    long LastPlayTimeMs,
    string HighestGrade = "",
    int TokensEarned = 0);

public sealed record LiveBenchChampion(
    int ChampionId,
    string ChampionName,
    AramBalanceEntry? Balance = null);

public sealed record LobbyAlertBanner(
    string Kind,
    string Severity,
    string PlayerPuuid,
    string RiotId,
    int ChampionId,
    string Side,
    string Summary,
    string Detail,
    int EncounterCount = 0,
    string? LastSeenAt = null);

// #3 Dual-Token SGP GSM & ChampSelect Handoff Models

public sealed record GsmParticipantInfo(
    string Puuid,
    int TeamId,
    int ChampionId,
    int? TeamParticipantId,
    string SelectedRole,
    string AssignedPosition,
    bool IsAutofill,
    int Spell1Id,
    int Spell2Id);

public sealed record GsmMatchSnapshot(
    long GameId,
    int QueueId,
    int MapId,
    IReadOnlyList<GsmParticipantInfo> Participants,
    string Source = "sgp-gsm");

public sealed record ChampSelectHandoffSlot(
    string Puuid,
    long SummonerId,
    int ChampionId,
    string AssignedPosition,
    int Spell1Id,
    int Spell2Id,
    int TeamId,
    int? TeamParticipantId);

public sealed record ChampSelectHandoffSnapshot(
    long GameId,
    int QueueId,
    int MapId,
    string CapturedAtUtc,
    IReadOnlyList<ChampSelectHandoffSlot> Slots);

// #4 Deep Match Review Models

public sealed record LaneMatchupRow(
    string Role,
    string BluePuuid,
    string BlueName,
    int BlueChampionId,
    string BlueChampionName,
    string RedPuuid,
    string RedName,
    int RedChampionId,
    string RedChampionName,
    int? GoldAt14Blue,
    int? GoldAt14Red,
    int? GoldDiff14,
    int? CsDiff14,
    double BlueDamageShare,
    double RedDamageShare,
    string BlueKda,
    string RedKda,
    string Verdict);

public sealed record ItemCompletionEntry(
    int ItemId,
    string ItemName,
    double Minute,
    bool IsBoots,
    bool IsLegendary,
    double? OpponentMinute = null,
    double? LobbyMedianMinute = null,
    double? DeltaMinutes = null,
    bool IsLateSpike = false);

public sealed record SkillOrderAnalysis(
    IReadOnlyList<string> LevelOrder,
    IReadOnlyList<string> MaxPriority,
    string SummaryLabel,
    IReadOnlyList<int> MissedUltLevels,
    bool HasLateUlt,
    bool IsSingleRankUltChamp);

public sealed record VisionBucket(
    int StartMinute,
    int EndMinute,
    int WardsPlaced,
    int WardsKilled,
    int ControlWardsBought);

public sealed record TurnSwingWindow(
    int StartMinute,
    int EndMinute,
    int GoldSwing,
    int BlueKills,
    int RedKills,
    IReadOnlyList<string> Objectives,
    string Summary);

public sealed record RoleBenchmarkComparison(
    string Role,
    string MetricKey,
    string Label,
    double ActualValue,
    double BenchmarkLow,
    double BenchmarkHigh,
    string Status,
    string Unit);

public sealed record MatchReviewReport(
    long GameId,
    string SubjectPuuid,
    IReadOnlyList<LaneMatchupRow> LaneMatchups,
    IReadOnlyList<ItemCompletionEntry> ItemTimeline,
    SkillOrderAnalysis? SkillOrder,
    IReadOnlyList<VisionBucket> VisionBuckets,
    IReadOnlyList<TurnSwingWindow> TurnSwings,
    IReadOnlyList<RoleBenchmarkComparison> RoleBenchmarks);

// #5 Post-Game Self-Only Recap Models

public sealed record DivergingMetricBar(
    string Key,
    string Label,
    double NormalizedDelta,
    string ValueText,
    string BenchmarkText,
    string Tone);

public sealed record PostGameRecapModel(
    long GameId,
    string QueueName,
    int ChampionId,
    string ChampionName,
    string Position,
    bool Win,
    int DurationSeconds,
    int Kills,
    int Deaths,
    int Assists,
    double Kda,
    double DamageShare,
    int GoldEarned,
    int Cs,
    double CsPerMin,
    int VisionScore,
    int? LpDelta,
    string? RankText,
    int? EstimatedMmr,
    int? MmrDelta,
    double? PerformanceScore,
    IReadOnlyList<DivergingMetricBar> DivergingBars,
    IReadOnlyList<string> FactHeadlines,
    string PlayedAt,
    string PlayerRiotId);

// #7 Recent Co-Players Model

public sealed record RecentCoplayerEntry(
    string Puuid,
    string GameName,
    string TagLine,
    int ProfileIconId,
    int TotalGames,
    int AllyGames,
    int AllyWins,
    int EnemyGames,
    int EnemyWins,
    int LastChampionId,
    string LastChampionName,
    string LastPlayedAt)
{
    public string RiotId => !string.IsNullOrWhiteSpace(TagLine) ? $"{GameName}#{TagLine}" : GameName;
}

// #8 Aggregated Jungle Profile Model

public sealed record JungleAggregateReport(
    int SampleGames,
    int BlueSideGames,
    int RedSideGames,
    double BlueLv3GankRate,
    double BlueLv4GankRate,
    double RedLv3GankRate,
    double RedLv4GankRate,
    double TopGankWeight,
    double MidGankWeight,
    double BotGankWeight,
    IReadOnlyDictionary<string, int> StartCampCounts,
    IReadOnlyDictionary<string, int> InvadeCampCounts,
    double FirstDragonRate,
    double SoloDragonRate,
    double? AvgFirstDragonMin,
    double FirstGrubsRate,
    double? AvgFirstGrubsMin,
    double FirstHeraldRate,
    double? AvgFirstHeraldMin,
    double FirstBaronRate,
    double? AvgFirstBaronMin);

// #10 Live Client Respawn Status Model

public sealed record LiveRespawnStatus(
    bool IsDead,
    double RespawnRemainingSeconds,
    double TotalRespawnSeconds,
    string ChampionName,
    int Level,
    double GameTimeSeconds,
    string UpdatedAtUtc);
