using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Live;

namespace LolDesktop.Core.Logic.Tags;

public sealed record AkariComponentScore(string Key, string Label, double Score, double MaxScore);

public sealed record AkariScoreResult(
    double Total,
    double MaxScore,
    int SampleCount,
    bool Outstanding,
    bool Extraordinary,
    IReadOnlyList<AkariComponentScore> Components);

public sealed record PlayerFacts(
    int FinishedCount,
    int Wins,
    int Losses,
    double WinRate,
    double AverageKda,
    int WinningStreak,
    int LosingStreak,
    int FlashOnD,
    int FlashOnF,
    double? AvgEarlyDeathsWithEnemyJungler,
    int EarlyDeathsSample,
    double? AvgSoloKills,
    int SoloKillsSample,
    double AvgKillDamageEfficiency,
    double AvgTeamDamageShare,
    double AvgTeamDamageTakenShare,
    double AvgTeamGoldShare,
    double AvgCsPerMinute,
    double AvgDamageGoldEfficiency,
    double? AvgEnemyMissingPings,
    double AvgVisionScore,
    AkariScoreResult Akari,
    double? SurrenderRate = null,
    int SurrenderSample = 0);

public sealed record PlayerSignal(string Id, string Label, string Tone);

public sealed record PlayerTagChipModel(
    string Id,
    string Label,
    string Tone,
    string Detail,
    string? CustomBgHex = null,
    string? CustomFgHex = null);

/// <summary>
/// SINGLE SOURCE OF TRUTH for Akari score (max=17), player facts, signals, premade A-L colors,
/// and all 21 player tag definitions (eliminates Zig player_signals.zig vs TS tags/* drift!).
/// </summary>
public static class PlayerTagEngine
{
    public const double AkariMaxScore = 17.0;
    public const int HighWinRateMinSample = 16;
    public const double HighWinRateThreshold = 0.85;
    public const int StreakThreshold = 3;
    public const double KillDamageHighThreshold = 1.35;
    public const double KillDamageLowThreshold = 0.65;
    public const int SoloKillMinSample = 3;
    public const int SurrenderRateMinSample = 5;
    public const double SurrenderRateThreshold = 0.30;
    public const int MaxTagNotes = 8;
    public const int MaxTagNoteLength = 120;

    public static readonly (string Bg, string Fg)[] PremadeColorsLight =
    [
        ("#0f6f68", "#ffffff"), ("#1f3fa6", "#ffffff"), ("#5c6000", "#ffffff"), ("#1a7a2a", "#ffffff"),
        ("#8a4400", "#ffffff"), ("#8a2a00", "#ffffff"), ("#6a0d6a", "#ffffff"), ("#a2133f", "#ffffff"),
        ("#0b3d91", "#ffffff"), ("#7f0000", "#ffffff"), ("#5a2a0b", "#ffffff"), ("#333333", "#ffffff")
    ];

    public static readonly (string Bg, string Fg)[] PremadeColorsDark =
    [
        ("#48e5db", "#000000"), ("#628aff", "#000000"), ("#d4de17", "#000000"), ("#2eda3e", "#000000"),
        ("#ff9f1c", "#000000"), ("#da4e2e", "#ffffff"), ("#bc2ebc", "#ffffff"), ("#fa4e80", "#000000"),
        ("#0b3d91", "#ffffff"), ("#7f0000", "#ffffff"), ("#8b4513", "#ffffff"), ("#555555", "#ffffff")
    ];

    public static readonly IReadOnlyList<(string Key, string Label)> SettingItems =
    [
        (nameof(PlayerTagSettings.ShowSelfTag), "显示「自己」标记"),
        (nameof(PlayerTagSettings.ShowTaggedTag), "显示玩家自定义标签"),
        (nameof(PlayerTagSettings.ShowPremadeTeamTag), "显示组队小队 A–L"),
        (nameof(PlayerTagSettings.ShowWinRateTeamTag), "显示胜率/低胜率车队"),
        (nameof(PlayerTagSettings.ShowMetTag), "显示「遇到过 / 上局队友」"),
        (nameof(PlayerTagSettings.ShowPrivacyTag), "显示「生涯隐藏」"),
        (nameof(PlayerTagSettings.ShowWinningStreakTag), "显示连胜标记"),
        (nameof(PlayerTagSettings.ShowLosingStreakTag), "显示连败标记"),
        (nameof(PlayerTagSettings.ShowGreatPerformanceTag), "显示「优异 / 通天代」"),
        (nameof(PlayerTagSettings.ShowSuspiciousFlashPositionTag), "显示「闪现异位」"),
        (nameof(PlayerTagSettings.ShowEasyGankTag), "显示「好抓 / 难抓」"),
        (nameof(PlayerTagSettings.ShowSoloKillsTag), "显示场均单杀"),
        (nameof(PlayerTagSettings.ShowAverageKillDamageEfficiencyTag), "显示「K 头 / 打工」"),
        (nameof(PlayerTagSettings.ShowAverageTeamDamageTag), "显示场均伤害占比"),
        (nameof(PlayerTagSettings.ShowAverageTeamDamageTakenTag), "显示场均承伤占比"),
        (nameof(PlayerTagSettings.ShowAverageTeamGoldTag), "显示场均经济占比"),
        (nameof(PlayerTagSettings.ShowAverageCsPerMinuteTag), "显示分均补刀"),
        (nameof(PlayerTagSettings.ShowAverageDamageGoldEfficiencyTag), "显示伤转率"),
        (nameof(PlayerTagSettings.ShowAverageEnemyMissingPingsTag), "显示场均问号信号"),
        (nameof(PlayerTagSettings.ShowAverageVisionScoreTag), "显示场均视野分"),
        (nameof(PlayerTagSettings.ShowAkariScoreTag), "显示 Akari 综合评分"),
        (nameof(PlayerTagSettings.ShowSurrenderRateTag), "显示「易投降」")
    ];

    private static double ScoreLinearRange(double value, double min, double max, double maxScore) =>
        (Math.Clamp(value, min, max) - min) / (max - min) * maxScore;

    public static AkariScoreResult ComputeAkari(IReadOnlyList<RecentMatch> finished)
    {
        if (finished.Count == 0)
            return new(0, AkariMaxScore, 0, false, false, []);

        int sumK = 0, sumD = 0, sumA = 0, wins = 0;
        double dmgSum = 0, takenSum = 0, healSum = 0, csSum = 0, goldSum = 0, kpSum = 0, visSum = 0;
        int teamDataCount = 0;

        foreach (RecentMatch m in finished)
        {
            sumK += m.Kills; sumD += m.Deaths; sumA += m.Assists;
            if (m.Win) wins++;

            if (m.TeamSize is > 1 &&
                m.DamageTakenShare is not null &&
                m.GoldShare is not null &&
                m.VisionScoreShare is not null &&
                m.KillParticipation is not null)
            {
                int ts = m.TeamSize.Value;
                teamDataCount++;
                dmgSum += ScoreLinearRange(m.DamageShare * ts, 1.0, 2.0, 3.0);
                takenSum += ScoreLinearRange(m.DamageTakenShare.Value * ts, 1.0, 2.0, 2.0);
                double teamAvgTaken = Math.Max(1.0, (m.TeamDamageTaken ?? m.DamageTaken * ts) / (double)ts);
                healSum += ScoreLinearRange(m.Heal / teamAvgTaken, 0.2, 1.4, 2.0);
                csSum += ScoreLinearRange(m.DurationMinutes > 0 ? m.Cs / m.DurationMinutes : 0, 5.0, 10.0, 2.0);
                goldSum += ScoreLinearRange(m.GoldShare.Value * ts, 1.0, 1.5, 2.0);
                kpSum += ScoreLinearRange(m.KillParticipation.Value, 0.3, 1.0, 2.0);
                visSum += ScoreLinearRange(m.VisionScoreShare.Value * ts, 1.0, 2.0, 2.0);
            }
        }

        double avgKda = (sumK + sumA) / (double)Math.Max(1, sumD);
        double wr = wins / (double)finished.Count;
        double kdaScore = Math.Clamp(Math.Sqrt(Math.Max(avgKda - 2.0, 0.0)) * (3.0 / 7.0), 0.0, 1.0);
        double wrScore = ScoreLinearRange(wr, 0.5, 1.0, 1.0);

        double Avg(double s) => teamDataCount > 0 ? s / teamDataCount : 0;
        var comps = new List<AkariComponentScore>(9)
        {
            new("kda", "KDA", kdaScore, 1),
            new("win-rate", "胜率", wrScore, 1),
            new("damage", "输出占比", Avg(dmgSum), 3),
            new("damage-taken", "承伤占比", Avg(takenSum), 2),
            new("healing", "治疗效率", Avg(healSum), 2),
            new("cs", "补刀效率", Avg(csSum), 2),
            new("gold", "经济占比", Avg(goldSum), 2),
            new("participation", "参团率", Avg(kpSum), 2),
            new("vision", "视野占比", Avg(visSum), 2)
        };
        double total = comps.Sum(c => c.Score);
        bool extraordinary = total >= 8.0 && finished.Count >= 8;
        bool outstanding = total >= 6.5 && finished.Count >= 5;
        return new(total, AkariMaxScore, finished.Count, outstanding, extraordinary, comps);
    }

    public static PlayerFacts ComputeFacts(PlayerProfile player)
    {
        var finished = player.RecentMatches.Where(m => m.DurationMinutes > 0).ToList();
        if (finished.Count == 0)
            return new(0, 0, 0, 0, 0, 0, 0, 0, 0, null, 0, null, 0, 1, 0, 0, 0, 0, 0, null, 0, ComputeAkari([]));

        int wins = finished.Count(m => m.Win);
        int losses = finished.Count - wins;
        double wr = wins / (double)finished.Count;
        double avgKda = finished.Average(m => (m.Kills + m.Assists) / (double)Math.Max(1, m.Deaths));

        int winStreak = 0, lossStreak = 0;
        bool firstWin = finished[0].Win;
        foreach (RecentMatch m in finished)
        {
            if (m.Win == firstWin) { if (firstWin) winStreak++; else lossStreak++; }
            else break;
        }

        int flashD = 0, flashF = 0;
        var gankDeaths = new List<int>();
        var soloKills = new List<int>();
        bool allHaveSolo = true;
        bool allHavePings = true;
        double killDmgEffSum = 0;
        double dmgShareSum = 0, takenShareSum = 0, goldShareSum = 0, csmSum = 0, dmgGoldSum = 0, pingSum = 0, visSum = 0;
        int takenShareCnt = 0, goldShareCnt = 0;
        int surrenderCnt = 0, surrenderSample = 0;

        foreach (RecentMatch m in finished)
        {
            if (m.SummonerSpells.Count >= 1 && m.SummonerSpells[0].Id == DomainConstants.FlashSpellId) flashD++;
            if (m.SummonerSpells.Count >= 2 && m.SummonerSpells[1].Id == DomainConstants.FlashSpellId) flashF++;
            if (m.EarlyDeathsWithEnemyJungler is { } ed) gankDeaths.Add(ed);
            if (m.SoloKills is { } sk) soloKills.Add(sk); else allHaveSolo = false;
            if (m.EnemyMissingPings is { } mp) pingSum += mp; else allHavePings = false;
            if (m.GameEndedInSurrender is { } sur)
            {
                surrenderSample++;
                if (sur && !m.Win) surrenderCnt++;
            }

            if (m.TeamKills is > 0 && m.DamageShare > 0)
                killDmgEffSum += (m.Kills / (double)m.TeamKills.Value) / m.DamageShare;
            else
                killDmgEffSum += 1.0;

            dmgShareSum += m.DamageShare;
            if (m.DamageTakenShare is { } ts) { takenShareSum += ts; takenShareCnt++; }
            if (m.GoldShare is { } gs) { goldShareSum += gs; goldShareCnt++; }
            csmSum += m.Cs / Math.Max(1.0, m.DurationMinutes);
            dmgGoldSum += m.GoldEarned > 0 ? m.DamageDealt / (double)m.GoldEarned : 0;
            visSum += m.VisionScore ?? 0;
        }

        return new PlayerFacts(
            finished.Count,
            wins,
            losses,
            wr,
            avgKda,
            winStreak,
            lossStreak,
            flashD,
            flashF,
            gankDeaths.Count > 0 ? gankDeaths.Average() : null,
            gankDeaths.Count,
            allHaveSolo && soloKills.Count > 0 ? soloKills.Average() : null,
            soloKills.Count,
            killDmgEffSum / finished.Count,
            dmgShareSum / finished.Count,
            takenShareCnt > 0 ? takenShareSum / takenShareCnt : 0,
            goldShareCnt > 0 ? goldShareSum / goldShareCnt : 0,
            csmSum / finished.Count,
            dmgGoldSum / finished.Count,
            allHavePings ? pingSum / finished.Count : null,
            visSum / finished.Count,
            ComputeAkari(finished),
            surrenderSample > 0 ? surrenderCnt / (double)surrenderSample : null,
            surrenderSample);
    }

    public static IReadOnlyList<PlayerSignal> EvaluateSignals(PlayerProfile player, PlayerFacts? cachedFacts = null)
    {
        PlayerFacts f = cachedFacts ?? ComputeFacts(player);
        var signals = new List<PlayerSignal>(12);

        if (f.FinishedCount >= HighWinRateMinSample && f.WinRate >= HighWinRateThreshold)
            signals.Add(new("high-win-rate", "极高胜率", "positive"));
        if (f.WinningStreak >= StreakThreshold)
            signals.Add(new("win-streak", $"{f.WinningStreak} 连胜", "positive"));
        if (f.LosingStreak >= StreakThreshold)
            signals.Add(new("loss-streak", $"{f.LosingStreak} 连败", "negative"));

        if (!JungleCampCatalog.IsCurrentJungler(player) && f.AvgEarlyDeathsWithEnemyJungler is { } ed)
        {
            if (ed > 2.0) signals.Add(new("easy-gank", "非常好抓", "negative"));
            else if (ed >= 1.5) signals.Add(new("easy-gank", "好抓", "negative"));
            else if (ed < 1.0) signals.Add(new("easy-gank", "难抓", "positive"));
        }

        if (f.AvgKillDamageEfficiency > KillDamageHighThreshold)
            signals.Add(new("kill-damage", "击杀伤害转化高", "positive"));
        else if (f.AvgKillDamageEfficiency < KillDamageLowThreshold)
            signals.Add(new("kill-damage", "击杀伤害转化低", "negative"));

        if (f.FlashOnD > 0 && f.FlashOnF > 0)
            signals.Add(new("flash", "闪现位置可疑", "negative"));

        if (f.SoloKillsSample >= SoloKillMinSample && f.AvgSoloKills is > 0)
            signals.Add(new("solo-kills", $"{f.AvgSoloKills:F1} 单杀", "neutral"));

        if (f.SurrenderSample >= SurrenderRateMinSample && f.SurrenderRate is { } sr && sr >= SurrenderRateThreshold)
            signals.Add(new("surrender-rate", "易投降", "negative"));

        return signals;
    }

    public static string StreakLabel(PlayerFacts f) =>
        f.WinningStreak >= StreakThreshold ? $"{f.WinningStreak} 连胜" :
        f.LosingStreak >= StreakThreshold ? $"{f.LosingStreak} 连败" :
        "状态稳定";

    public static IReadOnlyList<string> NormalizeNotes(IEnumerable<string> rawNotes)
    {
        var list = new List<string>(MaxTagNotes);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string raw in rawNotes)
        {
            foreach (string line in (raw ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                if (trimmed.Length > MaxTagNoteLength) trimmed = trimmed[..MaxTagNoteLength];
                if (!seen.Add(trimmed)) continue;
                list.Add(trimmed);
                if (list.Count >= MaxTagNotes) return list;
            }
        }
        return list;
    }

    public static IReadOnlyList<PlayerTagChipModel> BuildTagChips(
        PlayerProfile player,
        PlayerTagSettings settings,
        bool isSelf,
        int? premadeToneIndex,
        IReadOnlyList<string>? notes,
        string? encounterRelationLabel,
        bool isDark,
        bool suppressEncounters = false)
    {
        var f = ComputeFacts(player);
        var chips = new List<PlayerTagChipModel>(12);

        if (settings.ShowSelfTag && isSelf)
            chips.Add(new("self", "自己", "accent", "当前登录账号"));
        if (settings.ShowTaggedTag && !isSelf && notes is { Count: > 0 })
            chips.Add(new("tagged", $"已标记 ({notes.Count})", "warning", string.Join(" · ", notes)));
        if (settings.ShowPremadeTeamTag)
        {
            if (premadeToneIndex is { } ti && ti >= 0)
            {
                var palette = isDark ? PremadeColorsDark : PremadeColorsLight;
                var (bg, fg) = palette[ti % palette.Length];
                chips.Add(new("premade", $"小队 {PremadeGroups.LetterForIndex(ti)}", "custom", "检测到组队或近 5+ 局同队", bg, fg));
            }
            else if (player.IsPremade == true)
            {
                chips.Add(new("premade", "组队", "info", "客户端识别到组队成员"));
            }
        }
        if (settings.ShowWinRateTeamTag && f.FinishedCount >= HighWinRateMinSample && f.WinRate >= HighWinRateThreshold)
            chips.Add(new("high-wr", "极高胜率", "positive", $"近 {f.FinishedCount} 局胜率 {f.WinRate * 100:0}%"));
        if (settings.ShowMetTag && !suppressEncounters && !isSelf && !string.IsNullOrWhiteSpace(encounterRelationLabel))
            chips.Add(new("met", encounterRelationLabel, "info", "本地历史对局记录"));
        if (settings.ShowPrivacyTag && string.Equals(player.Privacy, "PRIVATE", StringComparison.OrdinalIgnoreCase))
            chips.Add(new("privacy", "生涯隐藏", "muted", "该玩家隐藏了战绩隐私"));
        if (settings.ShowWinningStreakTag && f.WinningStreak >= StreakThreshold)
            chips.Add(new("win-streak", $"{f.WinningStreak} 连胜", "positive", "近期状态火热"));
        if (settings.ShowLosingStreakTag && f.LosingStreak >= StreakThreshold)
            chips.Add(new("loss-streak", $"{f.LosingStreak} 连败", "negative", "近期状态偏低"));
        if (settings.ShowGreatPerformanceTag && f.Akari.Outstanding)
            chips.Add(new("great", f.Akari.Extraordinary ? "通天代" : "优异", "accent", $"Akari 综合分 {f.Akari.Total:F1}"));
        if (settings.ShowSuspiciousFlashPositionTag && f.FlashOnD > 0 && f.FlashOnF > 0)
            chips.Add(new("flash", "闪现异位", "warning", $"D 位 {f.FlashOnD} 局 / F 位 {f.FlashOnF} 局"));
        if (settings.ShowEasyGankTag && !JungleCampCatalog.IsCurrentJungler(player) && f.AvgEarlyDeathsWithEnemyJungler is { } ed)
        {
            if (ed > 2.0) chips.Add(new("gank", "非常好抓", "negative", $"15 分前均死于打野 {ed:F1} 次"));
            else if (ed >= 1.5) chips.Add(new("gank", "好抓", "warning", $"15 分前均死于打野 {ed:F1} 次"));
            else if (ed < 1.0) chips.Add(new("gank", "难抓", "positive", $"15 分前均死于打野 {ed:F1} 次"));
        }
        if (settings.ShowSoloKillsTag && f.AvgSoloKills is > 0)
            chips.Add(new("solo", $"{f.AvgSoloKills:F1} 单杀", "neutral", $"采样 {f.SoloKillsSample} 局"));
        if (settings.ShowAverageTeamDamageTag && f.AvgTeamDamageShare > 0)
            chips.Add(new("dmg", $"伤害 {f.AvgTeamDamageShare * 100:0}%", "neutral", "场均对英雄伤害占比"));
        if (settings.ShowAverageTeamDamageTakenTag && f.AvgTeamDamageTakenShare > 0)
            chips.Add(new("taken", $"承伤 {f.AvgTeamDamageTakenShare * 100:0}%", "neutral", "场均承伤占比"));
        if (settings.ShowAverageTeamGoldTag && f.AvgTeamGoldShare > 0)
            chips.Add(new("gold", $"经济 {f.AvgTeamGoldShare * 100:0}%", "neutral", "场均经济占比"));
        if (settings.ShowAverageCsPerMinuteTag && f.AvgCsPerMinute > 0)
            chips.Add(new("csm", $"{f.AvgCsPerMinute:F1} 补兵/分", "neutral", "场均补刀速度"));
        if (settings.ShowAverageDamageGoldEfficiencyTag && f.AvgDamageGoldEfficiency > 0)
            chips.Add(new("dg", $"伤转率 {f.AvgDamageGoldEfficiency * 100:0}%", "neutral", "输出 / 经济"));
        if (settings.ShowAverageEnemyMissingPingsTag && f.AvgEnemyMissingPings is { } mp)
            chips.Add(new("ping", $"问号 {mp:F1} 次", "neutral", "场均敌人消失信号"));
        if (settings.ShowAverageVisionScoreTag && f.AvgVisionScore > 0)
            chips.Add(new("vis", $"视野分 {f.AvgVisionScore:F0}", "neutral", "场均视野得分"));
        if (settings.ShowAverageKillDamageEfficiencyTag)
        {
            if (f.AvgKillDamageEfficiency > KillDamageHighThreshold)
                chips.Add(new("kde", "K 头", "warning", $"击杀伤害转化比 {f.AvgKillDamageEfficiency:F2}"));
            else if (f.AvgKillDamageEfficiency < KillDamageLowThreshold)
                chips.Add(new("kde", "打工", "info", $"击杀伤害转化比 {f.AvgKillDamageEfficiency:F2}"));
        }
        if (settings.ShowAkariScoreTag && f.Akari.SampleCount > 0)
            chips.Add(new("akari", $"Akari {f.Akari.Total:F2}", "accent", $"满分 {AkariMaxScore:0}，采样 {f.Akari.SampleCount} 局"));
        if (settings.ShowSurrenderRateTag && f.SurrenderSample >= SurrenderRateMinSample && f.SurrenderRate is { } surRate && surRate >= SurrenderRateThreshold)
            chips.Add(new("surrender", "易投降", "negative", $"近 {f.SurrenderSample} 局投降 {surRate * 100:0}%"));

        return chips;
    }
}
