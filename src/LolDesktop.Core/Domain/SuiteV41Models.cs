namespace LolDesktop.Core.Domain;

// A1–A4 Personalization & One-Click Apply

public sealed record ChampionSkinEntry(
    int SkinId,
    int ChampionId,
    string Name,
    string SplashPath,
    bool IsBase,
    bool Owned,
    string Rarity = "");

public sealed record ChatPresenceState(
    string Availability,
    string StatusMessage,
    string? RankedTier = null,
    string? RankedDivision = null);

public sealed record ProfileCustomizeRequest(
    int? BackgroundSkinId = null,
    int? ProfileIconId = null,
    bool ClearChallengeTokens = false,
    IReadOnlyList<long>? ChallengeIds = null,
    string? TitleId = null,
    string? RankedTier = null,
    string? RankedDivision = null);

public sealed record ClientActionResult(
    bool Ok,
    string Message,
    string? Detail = null);

// B5 Loot & BE Store Optimizer

public sealed record LootItemSummary(
    string LootId,
    string LootName,
    string Asset,
    string ItemDesc,
    string LocalizedName,
    string Type,
    string DisplayCategories,
    int Count,
    int DisenchantValue,
    string DisenchantRecipeName,
    bool IsOwnedChampion,
    bool IsNoDisenchant);

public sealed record LootDisenchantPlanItem(
    string LootId,
    string LootName,
    string RecipeName,
    int RepeatCount,
    int ExpectedEssence,
    string Reason);

public sealed record LootDisenchantPlan(
    IReadOnlyList<LootDisenchantPlanItem> Items,
    int TotalUnits,
    int TotalBlueEssence,
    int TotalOrangeEssence,
    int SkippedCount);

public sealed record StoreChampionOffer(
    int ChampionId,
    string Name,
    int BlueEssenceCost,
    bool IsOwned,
    bool IsFreeOrLoyalty = false);

public sealed record BeShopPlan(
    int BudgetBe,
    int SpentBe,
    int RemainingBe,
    IReadOnlyList<StoreChampionOffer> SelectedChampions,
    string Strategy);

// B6 Inhouse 10-Player Balancer & ARAM Trade

public sealed record InhousePlayerEntry(
    string Puuid,
    string RiotId,
    double Rating,
    string RankLabel,
    string PrimaryRole = "",
    int ChampionId = 0);

public sealed record InhouseBalanceOption(
    IReadOnlyList<InhousePlayerEntry> BlueTeam,
    IReadOnlyList<InhousePlayerEntry> RedTeam,
    double BlueAvg,
    double RedAvg,
    double RatingDiff,
    int RoleConflicts,
    double BalanceScore);

public sealed record AramTradeDecision(
    string Action,
    string Reason,
    int MyChampionId,
    int OfferedChampionId);

// C8 AI Deep Coach (BYOK)

public sealed record AiCoachReport(
    long GameId,
    string SubjectPuuid,
    string Provider,
    string Model,
    string MarkdownBody,
    string CreatedAtUtc,
    int PromptChars,
    string Style = "pro");

// C9 Climb Trajectory & Heatmap

public sealed record ClimbTrendPoint(
    long TimestampMs,
    string Label,
    double RankScore,
    int? EstimatedMmr,
    int? LpDelta,
    bool Win,
    string QueueName);

public sealed record HeatmapCell(
    int DayOfWeek,
    int HourBucket,
    int Games,
    int Wins,
    double WinRate);

public sealed record ClimbTrajectoryReport(
    IReadOnlyList<ClimbTrendPoint> Points,
    IReadOnlyList<HeatmapCell> Heatmap,
    string BestWindowLabel,
    string WorstWindowLabel,
    string? TiltHint,
    double? LobbyBaselineMmr);

// C10 Composable Match Filter & Highlight Bookmarks

public sealed record MatchFilterQuery(
    int? ChampionId = null,
    string? Position = null,
    int? QueueId = null,
    string Result = "all",
    int? ItemId = null,
    int? RuneId = null,
    string? TeammateQuery = null,
    int? MinDurationMin = null,
    int? MaxDurationMin = null,
    double? MinDamageShare = null,
    bool OnlyMultiKill = false);

public sealed record MatchFilterPreset(
    string Id,
    string Name,
    MatchFilterQuery Query);

public sealed record HighlightBookmark(
    long GameId,
    double TimestampSeconds,
    string Kind,
    string Title,
    string Detail,
    int Importance);

// C11 Duo / Mid-Jungle Synergy

public sealed record DuoChampPair(
    int SelfChampionId,
    string SelfChampionName,
    int PartnerChampionId,
    string PartnerChampionName,
    int Games,
    int Wins,
    double WinRate);

public sealed record DuoSynergyHint(
    string PartnerPuuid,
    string PartnerRiotId,
    int SharedGames,
    int Wins,
    double WinRate,
    IReadOnlyList<DuoChampPair> TopPairs,
    string Summary);
