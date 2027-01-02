using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Analytics;
using LolDesktop.Core.Logic.Champions;
using LolDesktop.Core.Logic.Live;
using LolDesktop.Core.Logic.Matches;

namespace LolDesktop.Core.Fixtures;

/// <summary>
/// Deterministic preview fixture generator aligned with real LCU/SGP/Live Client Data boundaries.
/// Never uses Random — every frame, wobble, fight, and recording is reproducible for verification.
/// </summary>
public static class FixtureDataProvider
{
    public sealed record FixtureChamp(int Id, string Name, string Alias, string[] Roles, string Tier, double Wr, double Pr, double Br, double Kda);

    public static readonly IReadOnlyList<FixtureChamp> Champions =
    [
        new(266, "暗裔剑魔", "Aatrox", ["上路", "战士"], "T1", 0.521, 0.089, 0.112, 2.84),
        new(64, "盲僧", "LeeSin", ["打野", "战士"], "T1", 0.504, 0.146, 0.184, 3.31),
        new(103, "九尾妖狐", "Ahri", ["中路", "法师"], "T1", 0.526, 0.118, 0.075, 3.72),
        new(222, "暴走萝莉", "Jinx", ["下路", "射手"], "T2", 0.514, 0.132, 0.062, 3.18),
        new(412, "魂锁典狱长", "Thresh", ["辅助", "坦克"], "T1", 0.509, 0.104, 0.058, 3.45),
        new(164, "青钢影", "Camille", ["上路", "战士"], "T2", 0.512, 0.071, 0.068, 2.95),
        new(76, "狂野女猎手", "Nidalee", ["打野", "刺客"], "T2", 0.496, 0.054, 0.081, 3.09),
        new(7, "诡术妖姬", "Leblanc", ["中路", "刺客"], "T2", 0.501, 0.069, 0.104, 3.22),
        new(145, "虚空之女", "Kaisa", ["下路", "射手"], "T1", 0.518, 0.175, 0.091, 3.41),
        new(111, "深海泰坦", "Nautilus", ["辅助", "坦克"], "T1", 0.511, 0.096, 0.083, 2.98),
        new(61, "发条魔灵", "Orianna", ["中路", "法师"], "T1", 0.517, 0.082, 0.041, 3.64),
        new(163, "岩雀", "Taliyah", ["中路", "打野"], "T2", 0.519, 0.048, 0.036, 3.49),
        new(134, "暗黑元首", "Syndra", ["中路", "法师"], "T2", 0.508, 0.077, 0.053, 3.16),
        new(84, "离群之刺", "Akali", ["中路", "刺客"], "T2", 0.498, 0.093, 0.121, 3.05),
        new(54, "熔岩巨兽", "Malphite", ["上路", "坦克"], "T1", 0.516, 0.088, 0.052, 3.04),
        new(157, "疾风剑豪", "Yasuo", ["中路", "战士"], "T2", 0.499, 0.141, 0.165, 2.52),
        new(238, "影流之主", "Zed", ["中路", "刺客"], "T2", 0.502, 0.112, 0.214, 2.86),
        new(11, "无极剑圣", "MasterYi", ["打野", "战士"], "T2", 0.508, 0.094, 0.128, 2.71),
        new(122, "诺克萨斯之手", "Darius", ["上路", "战士"], "T1", 0.515, 0.107, 0.172, 2.68),
        new(81, "探险家", "Ezreal", ["下路", "射手"], "T2", 0.497, 0.186, 0.089, 3.24),
        new(12, "牛头酋长", "Alistar", ["辅助", "坦克"], "T2", 0.506, 0.068, 0.039, 3.12),
        new(53, "蒸汽机器人", "Blitzcrank", ["辅助", "坦克"], "T1", 0.513, 0.091, 0.136, 3.29),
        new(24, "武器大师", "Jax", ["上路", "战士"], "T1", 0.514, 0.085, 0.097, 2.79),
        new(86, "德玛西亚之力", "Garen", ["上路", "战士"], "T1", 0.519, 0.099, 0.061, 2.63)
    ];

    private static readonly (string Name, string Tag, string Pos, int ChampId, string Champ, string Tier, string Div, int Lp, int W, int L)[] Allies =
    [
        ("松间照", "0721", "TOP", 266, "暗裔剑魔", "DIAMOND", "IV", 42, 68, 54),
        ("野区巡视员", "JG", "JUNGLE", 64, "盲僧", "EMERALD", "I", 76, 84, 71),
        ("第七码头", "MID", "MIDDLE", 103, "九尾妖狐", "DIAMOND", "III", 64, 92, 66),
        ("今晚不空大", "AD", "BOTTOM", 222, "暴走萝莉", "EMERALD", "I", 19, 55, 49),
        ("留灯给你", "SUP", "UTILITY", 412, "魂锁典狱长", "EMERALD", "II", 88, 61, 50)
    ];

    private static readonly (string Name, string Tag, string Pos, int ChampId, string Champ, string Tier, string Div, int Lp, int W, int L)[] Enemies =
    [
        ("一剑霜寒", "TOP", "TOP", 164, "青钢影", "EMERALD", "I", 33, 52, 48),
        ("河道观察者", "233", "JUNGLE", 76, "狂野女猎手", "DIAMOND", "IV", 11, 79, 64),
        ("狐狸收藏家", "MID", "MIDDLE", 7, "诡术妖姬", "DIAMOND", "II", 58, 70, 51),
        ("四件套启动", "ADC", "BOTTOM", 145, "虚空之女", "EMERALD", "I", 54, 63, 56),
        ("灯笼点一下", "SUP", "UTILITY", 111, "深海泰坦", "EMERALD", "II", 27, 48, 46)
    ];

    private static double Wobble(int seed, int salt) => ((seed * 37 + salt * 17) % 17 - 8) / 100.0;

    public static ConnectionState CreateConnection() => new(
        ConnectionStatus.Connected,
        "ChampSelect",
        "第七码头",
        "第七码头",
        "MID",
        "fixture-ally-2",
        248,
        4568,
        "CQ100",
        "联盟三区",
        AccountPresence.ChampSelect,
        new RankQueueSummary("RANKED_SOLO_5x5", "DIAMOND", "III", 64, 92, 66),
        new RankQueueSummary("RANKED_FLEX_SR", "EMERALD", "I", 38, 29, 21),
        "单双排 · 正在英雄选择",
        "演示预览模式（确定性数据）",
        DateTimeOffset.UtcNow.ToString("O"));

    public static IReadOnlyList<ChampionOverview> CreateChampions() =>
        Champions.Select(c => new ChampionOverview(
            c.Id, c.Name, c.Alias,
            ["被动", "Q", "W", "E", "R"],
            c.Roles, c.Tier, c.Wr, c.Pr, c.Br, c.Kda,
            $"lcu://champion/{c.Id}", "fixture", "fixture",
            ChampionStatsScope.FallbackRegion, ChampionStatsScope.FallbackTier,
            DataStatus.Empty("fixture"))).ToList();

    public static ChampionAbilities CreateChampionAbilities(int championId)
    {
        FixtureChamp c = Champions.FirstOrDefault(x => x.Id == championId) ?? Champions[2];
        return new ChampionAbilities(
            c.Id, c.Alias, c.Name, "演示技能数据",
            new ChampionPassive("摄魂夺魄", "在短时间内命中敌方单位积累能量，满层后下一次技能命中回复 @HealAmount@ 生命值。", ""),
            [
                new("q", "欺诈宝珠", "放出宝珠并在返回时造成真实伤害。",
                    "放出宝珠造成 <magicDamage>@BaseDamage@ 魔法伤害</magicDamage>，返回时造成等额真实伤害。命中范围系数 @AOEModifier*100@%。",
                    [7, 6.5, 6, 5.5, 5], [55, 65, 75, 85, 95], [900, 900, 900, 900, 900], ""),
                new("w", "妖异狐火", "释放三团狐火锁定附近敌人，同时获得爆发移速。",
                    "获得 @SlowPercent*100@% 移速衰减效果，三团狐火造成 <magicDamage>@VariableRatioDamage@ 魔法伤害</magicDamage> @SpellModifierDescriptionAppend@。",
                    [9, 8, 7, 6, 5], [30, 30, 30, 30, 30], [725, 725, 725, 725, 725], ""),
                new("e", "魅惑妖术", "飞吻魅惑首个命中的敌人并提高对其伤害。",
                    "造成 <magicDamage>@CharmDamage@ 魔法伤害</magicDamage> 并魅惑目标 1.2 / 1.4 / 1.6 / 1.8 / 2 秒。@MinimumMoveSpeed@ 不随技能等级变化。",
                    [12, 12, 12, 12, 12], [60, 60, 60, 60, 60], [1000, 1000, 1000, 1000, 1000], ""),
                new("r", "灵魄突袭", "最多冲刺三次并向周围发射能量弹。",
                    "每次冲刺造成 <magicDamage>@BurstBonusTrueDamageToChamps@ 魔法伤害</magicDamage>，参与击杀延长持续时间并返还一次充能。",
                    [130, 115, 100], [100, 100, 100], [450, 450, 450], "")
            ]);
    }

    public static ChampionAbilityValues CreateChampionAbilityValues(int championId)
    {
        FixtureChamp c = Champions.FirstOrDefault(x => x.Id == championId) ?? Champions[2];
        return new ChampionAbilityValues(
            c.Alias,
            [
                new("p", new Dictionary<string, ChampionAbilityValueEntry>
                {
                    ["HealAmount"] = new([35, 50, 65, 80, 95], 0.25, null, "AP")
                }),
                new("q", new Dictionary<string, ChampionAbilityValueEntry>
                {
                    ["BaseDamage"] = new([40, 65, 90, 115, 140], 0.50, null, "AP"),
                    ["AOEModifier"] = new([0.6, 0.65, 0.7, 0.75, 0.8], Percent: true)
                }),
                new("w", new Dictionary<string, ChampionAbilityValueEntry>
                {
                    ["SlowPercent"] = new([0.4, 0.4, 0.4, 0.4, 0.4], Percent: true),
                    ["VariableRatioDamage"] = new([45, 70, 95, 120, 145], 0.30, [0.30, 0.35, 0.40, 0.45, 0.50], "AP")
                }),
                new("e", new Dictionary<string, ChampionAbilityValueEntry>
                {
                    ["CharmDamage"] = new([80, 120, 160, 200, 240], 0.75, null, "AP")
                }),
                new("r", new Dictionary<string, ChampionAbilityValueEntry>
                {
                    ["BurstBonusTrueDamageToChamps"] = new([60, 90, 120], RatioStat: "MaxHealth")
                })
            ]);
    }

    private static readonly DateTimeOffset FixtureMatchAnchor = new(2026, 12, 30, 14, 0, 0, TimeSpan.FromHours(8));

    private static readonly IReadOnlyDictionary<int, string> ItemNames = new Dictionary<int, string>
    {
        [2055] = "控制守卫",
        [3004] = "魔宗",
        [3006] = "狂战士胫甲",
        [3020] = "法师之靴",
        [3026] = "守护天使",
        [3031] = "无尽之刃",
        [3036] = "多米尼克领主的致意",
        [3047] = "铁板靴",
        [3050] = "基克的聚合",
        [3053] = "斯特拉克的挑战护手",
        [3065] = "振奋盔甲",
        [3071] = "黑色切割者",
        [3072] = "饮血剑",
        [3074] = "贪欲九头蛇",
        [3078] = "三相之力",
        [3085] = "卢安娜的飓风",
        [3089] = "灭世者的死亡之帽",
        [3094] = "疾射火炮",
        [3100] = "巫妖之祸",
        [3107] = "救赎",
        [3109] = "骑士之誓",
        [3110] = "冰霜之心",
        [3111] = "水银之靴",
        [3115] = "纳什之牙",
        [3118] = "残疫",
        [3124] = "鬼索的狂暴之刃",
        [3135] = "虚空之杖",
        [3153] = "破败王者之刃",
        [3157] = "中娅沙漏",
        [3158] = "明朗之靴",
        [3161] = "朔极之矛",
        [3190] = "钢铁烈阳之匣",
        [3340] = "监视图腾",
        [3363] = "远见改造",
        [3364] = "神谕透镜",
        [3508] = "夺萃之镰",
        [3742] = "亡者的板甲",
        [3877] = "血鸣",
        [4628] = "视界专注",
        [4645] = "影焰",
        [6333] = "死亡之舞",
        [6610] = "焚天",
        [6655] = "卢登的伙伴",
        [6672] = "海妖杀手",
        [6692] = "星蚀"
    };

    private sealed record FixturePlayerPool(
        (int Id, string Name, int Games, int Wins, int Level, int Points, string Grade, int Tokens)[] Champs);

    // Distinct role-appropriate champion pools, games, win rates, and mastery progressions for all 10 lobby players.
    private static readonly FixturePlayerPool[] PlayerPools =
    [
        // seed 0: 松间照#0721 (TOP)
        new([(266, "暗裔剑魔", 48, 28, 22, 312_400, "S+", 3), (122, "诺克萨斯之手", 27, 15, 14, 146_800, "S", 2), (54, "熔岩巨兽", 19, 11, 9, 78_500, "A+", 1), (86, "德玛西亚之力", 12, 7, 7, 49_200, "A", 0)]),
        // seed 1: 野区巡视员#JG (JUNGLE)
        new([(64, "盲僧", 62, 36, 26, 388_600, "S+", 2), (76, "狂野女猎手", 29, 16, 12, 118_300, "S-", 1), (11, "无极剑圣", 18, 10, 8, 62_900, "A", 0), (163, "岩雀", 11, 6, 6, 41_400, "B+", 0)]),
        // seed 2: 第七码头#MID (MIDDLE, self)
        new([(103, "九尾妖狐", 58, 37, 24, 354_200, "S+", 3), (61, "发条魔灵", 34, 21, 15, 172_500, "S", 2), (134, "暗黑元首", 22, 12, 10, 89_700, "A+", 1), (163, "岩雀", 15, 9, 7, 54_100, "A", 0)]),
        // seed 3: 今晚不空大#AD (BOTTOM)
        new([(222, "暴走萝莉", 41, 23, 19, 241_800, "S", 2), (145, "虚空之女", 30, 17, 13, 131_200, "S-", 1), (81, "探险家", 17, 8, 8, 67_400, "A", 0)]),
        // seed 4: 留灯给你#SUP (UTILITY)
        new([(412, "魂锁典狱长", 74, 42, 29, 462_900, "S+", 3), (111, "深海泰坦", 31, 17, 16, 184_300, "S", 1), (12, "牛头酋长", 20, 11, 11, 95_600, "A+", 0), (53, "蒸汽机器人", 14, 8, 8, 58_300, "A", 0)]),
        // seed 5: 一剑霜寒#TOP (TOP, enemy)
        new([(164, "青钢影", 39, 20, 17, 208_700, "S", 1), (24, "武器大师", 24, 13, 11, 104_500, "A+", 1), (122, "诺克萨斯之手", 16, 8, 7, 56_800, "A", 0), (54, "熔岩巨兽", 11, 6, 5, 34_200, "B+", 0)]),
        // seed 6: 河道观察者#233 (JUNGLE, enemy)
        new([(76, "狂野女猎手", 46, 26, 21, 286_400, "S+", 2), (64, "盲僧", 28, 16, 13, 138_900, "S", 1), (163, "岩雀", 21, 12, 9, 82_100, "A+", 0), (11, "无极剑圣", 13, 6, 6, 44_700, "B+", 0)]),
        // seed 7: 狐狸收藏家#MID (MIDDLE, enemy)
        new([(7, "诡术妖姬", 53, 31, 23, 329_100, "S+", 2), (84, "离群之刺", 26, 15, 14, 152_600, "S", 1), (238, "影流之主", 19, 10, 8, 71_300, "A", 0), (157, "疾风剑豪", 14, 6, 7, 52_400, "B+", 0)]),
        // seed 8: 四件套启动#ADC (BOTTOM, enemy)
        new([(145, "虚空之女", 44, 24, 16, 194_500, "S", 2), (81, "探险家", 33, 17, 12, 122_800, "A+", 1), (222, "暴走萝莉", 23, 13, 10, 88_200, "A", 0)]),
        // seed 9: 灯笼点一下#SUP (UTILITY, enemy)
        new([(111, "深海泰坦", 36, 19, 14, 159_300, "S-", 1), (53, "蒸汽机器人", 25, 13, 10, 96_400, "A+", 0), (12, "牛头酋长", 15, 8, 6, 47_500, "A", 0), (412, "魂锁典狱长", 10, 5, 5, 31_800, "B+", 0)])
    ];

    private static (int First, int Second) SpellsForRole(string position, bool isEnemyVariant = false, bool isAram = false) =>
        isAram
            ? position switch
            {
                "TOP" or "JUNGLE" or "UTILITY" => (32, 4),
                "BOTTOM" => (7, 4),
                _ => (14, 4)
            }
            : position switch
            {
                "TOP" => (12, 4),
                "JUNGLE" => (11, 4),
                "MIDDLE" => (14, 4),
                "BOTTOM" => (isEnemyVariant ? 7 : 21, 4),
                "UTILITY" => (isEnemyVariant ? 14 : 3, 4),
                _ => (14, 4)
            };

    private static string SpellName(int spellId) => spellId switch
    {
        1 => "Cleanse",
        3 => "Exhaust",
        4 => "Flash",
        6 => "Ghost",
        7 => "Heal",
        11 => "Smite",
        12 => "Teleport",
        13 => "Clarity",
        14 => "Ignite",
        21 => "Barrier",
        32 => "Mark",
        _ => "Flash"
    };

    private static List<RuneSummary> RunesForRole(string position) => position switch
    {
        "TOP" => [new(8010, "征服者", "8000"), new(8444, "复苏之风", "8400")],
        "JUNGLE" => [new(8010, "征服者", "8000"), new(8347, "星界洞悉", "8300")],
        "BOTTOM" => [new(8008, "致命节奏", "8000"), new(8226, "法力流系带", "8200")],
        "UTILITY" => [new(8439, "余震", "8400"), new(8345, "饼干配送", "8300")],
        _ => [new(8112, "电刑", "8100"), new(8226, "法力流系带", "8200")]
    };

    private static (int Kills, int Deaths, int Assists, int Dmg, int Taken, int Gold, int Cs, int Heal, int TowerDmg, int Turrets, int WardsPlaced, int WardsKilled, int Vision)
        RoleStats(int seat, int matchIdx, bool isWin, bool isAram, double wobble)
    {
        double factor = 1.0 + wobble;
        double durScale = isAram ? 0.72 : 1.0;
        double csScale = isAram ? 0.42 : 1.0;
        double goldScale = isWin ? 1.0 : 0.87;
        int k, d, a, dmg, taken, gold, cs, heal, towerDmg, turrets, wp, wk, vis;

        switch (seat)
        {
            case 0: // TOP
                k = Math.Max(1, (isWin ? 4 : 2) + ((matchIdx + 1) % 3));
                d = Math.Max(1, (isWin ? 2 : 4) + (matchIdx % 3));
                a = 4 + ((matchIdx * 2) % 5);
                dmg = (int)(20500 * factor * durScale * (isWin ? 1.06 : 0.94));
                taken = (int)(29500 * factor * durScale);
                gold = (int)(12600 * goldScale * (1.0 + wobble * 0.4));
                cs = Math.Max(45, (int)((196 + (matchIdx % 21) - (isWin ? 0 : 12)) * csScale));
                heal = (int)(5800 * factor * durScale);
                towerDmg = isWin ? 4600 + (matchIdx % 3) * 420 : 1900 + (matchIdx % 3) * 280;
                turrets = isWin ? (matchIdx % 2 == 0 ? 2 : 1) : 1;
                wp = 11 + (matchIdx % 4); wk = 3 + (matchIdx % 2); vis = 22 + (matchIdx % 6);
                break;
            case 1: // JUNGLE
                k = Math.Max(1, (isWin ? 5 : 3) + (matchIdx % 4));
                d = Math.Max(1, (isWin ? 2 : 4) + ((matchIdx + 1) % 3));
                a = 7 + ((matchIdx * 2 + 1) % 6);
                dmg = (int)(18200 * factor * durScale * (isWin ? 1.05 : 0.92));
                taken = (int)(27800 * factor * durScale);
                gold = (int)(12100 * goldScale * (1.0 + wobble * 0.4));
                cs = Math.Max(38, (int)((152 + (matchIdx % 16) - (isWin ? 0 : 8)) * csScale));
                heal = (int)(6900 * factor * durScale);
                towerDmg = isWin ? 2200 + (matchIdx % 3) * 320 : 950 + (matchIdx % 2) * 250;
                turrets = isWin ? 1 : 0;
                wp = 13 + (matchIdx % 4); wk = 7 + (matchIdx % 4); vis = 31 + (matchIdx % 8);
                break;
            case 2: // MIDDLE
                k = isWin ? 8 + (matchIdx % 3) : 4 + (matchIdx % 2);
                d = isWin ? 2 + (matchIdx % 2) : 5 + (matchIdx % 2);
                a = 6 + ((matchIdx * 2) % 6);
                dmg = (int)(27400 * factor * durScale * (isWin ? 1.08 : 0.94));
                taken = (int)(16400 * factor * durScale);
                gold = (int)(13700 * goldScale * (1.0 + wobble * 0.4));
                cs = Math.Max(48, (int)((208 + (matchIdx % 19) - (isWin ? 0 : 12)) * csScale));
                heal = (int)(2900 * factor * durScale);
                towerDmg = isWin ? 3300 + (matchIdx % 3) * 360 : 1400 + (matchIdx % 2) * 300;
                turrets = isWin ? (matchIdx % 3 == 0 ? 2 : 1) : 0;
                wp = 13 + (matchIdx % 4); wk = 4 + (matchIdx % 3); vis = 25 + (matchIdx % 7);
                break;
            case 3: // BOTTOM (ADC)
                k = Math.Max(1, (isWin ? 6 : 3) + ((matchIdx + 2) % 4));
                d = Math.Max(1, (isWin ? 2 : 4) + (matchIdx % 3));
                a = 5 + ((matchIdx + 3) % 6);
                dmg = (int)(28600 * factor * durScale * (isWin ? 1.07 : 0.93));
                taken = (int)(14200 * factor * durScale);
                gold = (int)(13900 * goldScale * (1.0 + wobble * 0.4));
                cs = Math.Max(50, (int)((218 + (matchIdx % 21) - (isWin ? 0 : 14)) * csScale));
                heal = (int)(2600 * factor * durScale);
                towerDmg = isWin ? 5400 + (matchIdx % 3) * 520 : 2100 + (matchIdx % 3) * 300;
                turrets = isWin ? 2 + (matchIdx % 2) : 1;
                wp = 10 + (matchIdx % 4); wk = 3 + (matchIdx % 3); vis = 20 + (matchIdx % 6);
                break;
            default: // UTILITY (Support) — low CS, low gold, low damage share, highest vision & assists
                k = isWin ? 1 + (matchIdx % 3) : matchIdx % 2;
                d = Math.Max(1, (isWin ? 2 : 5) + (matchIdx % 3));
                a = (isWin ? 13 : 8) + ((matchIdx * 2) % 6);
                dmg = (int)(9600 * factor * durScale * (isWin ? 1.05 : 0.92));
                taken = (int)(19800 * factor * durScale);
                gold = (int)(8700 * goldScale * (1.0 + wobble * 0.35));
                cs = isAram ? 18 + (matchIdx % 10) : 28 + (matchIdx % 13);
                heal = (int)(3600 * factor * durScale);
                towerDmg = isWin ? 680 + (matchIdx % 3) * 140 : 320 + (matchIdx % 2) * 110;
                turrets = 0;
                wp = 28 + (matchIdx % 9); wk = 11 + (matchIdx % 6); vis = 58 + (matchIdx % 15);
                break;
        }

        if (isAram)
        {
            wp = 0;
            wk = 0;
            vis = 0;
            gold = (int)((seat == 4 ? 10400 : 12100) * goldScale * (1.0 + wobble * 0.25));
        }
        return (k, d, a, dmg, taken, gold, cs, heal, towerDmg, turrets, wp, wk, vis);
    }

    public static IReadOnlyList<MatchSummary> CreateMatches(FixturePreviewOptions? opts = null)
    {
        opts ??= new FixturePreviewOptions();
        int selfTeam = opts.SelfSideRed ? DomainConstants.TeamRed : DomainConstants.TeamBlue;
        int otherTeam = selfTeam == DomainConstants.TeamBlue ? DomainConstants.TeamRed : DomainConstants.TeamBlue;
        var list = new List<MatchSummary>(10);
        int[] selfChamps = [103, 61, 7, 163, 103, 134, 103, 84, 103, 61];
        int[] lossIdx = [2, 5, 6, 9];

        DateTimeOffset now = FixtureMatchAnchor;
        for (int i = 0; i < 10; i++)
        {
            long gameId = 880210 + i;
            bool isLoss = lossIdx.Contains(i);
            bool isAram = i == 5;
            int queueId = isAram ? 450 : 420;
            string queueName = QueueCatalog.ResolveLabel(queueId);
            int selfChampId = selfChamps[i];
            string selfChampName = Champions.FirstOrDefault(c => c.Id == selfChampId)?.Name ?? "九尾妖狐";

            var participants = new List<MatchParticipant>(10);
            for (int seat = 0; seat < 5; seat++)
            {
                var a = Allies[seat];
                var st = RoleStats(seat, i, !isLoss, isAram, Wobble(i, seat));
                int cid = seat == 2 ? selfChampId : a.ChampId;
                string cname = seat == 2 ? selfChampName : a.Champ;
                var (sp1, sp2) = SpellsForRole(a.Pos, isEnemyVariant: false, isAram: isAram);

                participants.Add(new MatchParticipant(
                    $"fixture-ally-{seat}", a.Name, a.Tag, false, cid, cname, "ally", selfTeam, a.Pos,
                    st.Kills, st.Deaths, st.Assists, st.Dmg, st.Taken, st.Gold, st.Cs, !isLoss,
                    BuildItems(cid, i + seat, fullBuild: true),
                    [new(sp1), new(sp2)],
                    RunesForRole(a.Pos),
                    Heal: st.Heal,
                    DamageShare: 0.2,
                    DamageTakenShare: 0.2,
                    TowerDamage: st.TowerDmg,
                    TurretKills: st.Turrets,
                    WardsPlaced: st.WardsPlaced,
                    WardsKilled: st.WardsKilled,
                    VisionScore: st.Vision));
            }
            for (int seat = 0; seat < 5; seat++)
            {
                var e = Enemies[seat];
                var st = RoleStats(seat, i + 5, isLoss, isAram, Wobble(i + 5, seat));
                var (sp1, sp2) = SpellsForRole(e.Pos, isEnemyVariant: true, isAram: isAram);

                participants.Add(new MatchParticipant(
                    $"fixture-enemy-{seat}", e.Name, e.Tag, false, e.ChampId, e.Champ, "enemy", otherTeam, e.Pos,
                    st.Kills, st.Deaths, st.Assists, st.Dmg, st.Taken, st.Gold, st.Cs, isLoss,
                    BuildItems(e.ChampId, i + seat + 5, fullBuild: true),
                    [new(sp1), new(sp2)],
                    RunesForRole(e.Pos),
                    Heal: st.Heal,
                    DamageShare: 0.2,
                    DamageTakenShare: 0.2,
                    TowerDamage: st.TowerDmg,
                    TurretKills: st.Turrets,
                    WardsPlaced: st.WardsPlaced,
                    WardsKilled: st.WardsKilled,
                    VisionScore: st.Vision));
            }

            // Recompute honest team shares
            int allyKills = participants.Where(x => x.Side == "ally").Sum(x => x.Kills);
            int allyDmg = participants.Where(x => x.Side == "ally").Sum(x => x.DamageDealt);
            int allyTaken = participants.Where(x => x.Side == "ally").Sum(x => x.DamageTaken);
            int enemyKills = participants.Where(x => x.Side == "enemy").Sum(x => x.Kills);
            int enemyDmg = participants.Where(x => x.Side == "enemy").Sum(x => x.DamageDealt);
            int enemyTaken = participants.Where(x => x.Side == "enemy").Sum(x => x.DamageTaken);

            participants = participants.Select(p =>
            {
                bool sameAlly = p.Side == "ally";
                int tk = sameAlly ? allyKills : enemyKills;
                int td = sameAlly ? allyDmg : enemyDmg;
                int tdt = sameAlly ? allyTaken : enemyTaken;
                return p with
                {
                    DamageShare = td > 0 ? p.DamageDealt / (double)td : 0,
                    DamageTakenShare = tdt > 0 ? p.DamageTaken / (double)tdt : 0,
                    KillParticipation = tk > 0 ? Math.Min(1.0, (p.Kills + p.Assists) / (double)tk) : null
                };
            }).ToList();

            MatchParticipant self = participants[2];
            double duration = isAram ? 19.5 : 24 + (i % 10);
            var bans = isAram
                ? new List<BanSummary>()
                : new List<BanSummary>
                {
                    new(238, "影流之主", "", "ally", 1),
                    new(157, "疾风剑豪", "", "ally", 2),
                    new(122, "诺克萨斯之手", "", "ally", 3),
                    new(53, "蒸汽机器人", "", "ally", 4),
                    new(11, "无极剑圣", "", "ally", 5),
                    new(517, "解脱者", "", "enemy", 6),
                    new(777, "封魔剑魂", "", "enemy", 7),
                    new(121, "虚空掠夺者", "", "enemy", 8),
                    new(84, "离群之刺", "", "enemy", 9),
                    new(24, "武器大师", "", "enemy", 10)
                };

            list.Add(new MatchSummary(
                gameId, self.ChampionId, self.ChampionName, self.Position, queueId, queueName,
                isLoss ? "失败" : "胜利",
                $"{self.Kills}/{self.Deaths}/{self.Assists}",
                self.Kills, self.Deaths, self.Assists,
                duration,
                self.Items ?? [],
                self.SummonerSpells ?? [],
                self.Runes ?? [],
                self.DamageDealt, self.DamageTaken, self.DamageTakenShare, self.Heal, self.GoldEarned, self.Cs,
                self.TowerDamage, self.TurretKills, i % 3 == 0,
                self.DamageShare, self.KillParticipation,
                isLoss ? (i == 6 ? "solid" : "struggling") : (i % 2 == 0 ? "carry" : "solid"),
                isLoss ? (i == 6 ? "SVP" : null) : (i % 2 == 0 ? "MVP" : null),
                allyKills,
                participants,
                bans.Select(b => b.Name).ToList(),
                bans,
                now.AddHours(-i * 3 - 1).ToString("O"),
                DataStatus.Empty("fixture")));
        }
        return list;
    }

    public static MatchTimeline CreateTimeline(long gameId, FixturePreviewOptions? opts = null)
    {
        opts ??= new FixturePreviewOptions();
        int selfTeam = opts.SelfSideRed ? DomainConstants.TeamRed : DomainConstants.TeamBlue;
        int otherTeam = selfTeam == DomainConstants.TeamBlue ? DomainConstants.TeamRed : DomainConstants.TeamBlue;
        int seed = (int)(Math.Abs(gameId) % 97);
        int minutes = 26 + (seed % 6);

        var match = CreateMatches(opts).FirstOrDefault(m => m.GameId == gameId) ?? CreateMatches(opts)[0];
        var bluePlayers = match.Participants.Where(p => p.Team == DomainConstants.TeamBlue).ToList();
        var redPlayers = match.Participants.Where(p => p.Team == DomainConstants.TeamRed).ToList();
        if (bluePlayers.Count < 5 || redPlayers.Count < 5)
        {
            bluePlayers = match.Participants.Take(5).ToList();
            redPlayers = match.Participants.Skip(5).Take(5).ToList();
        }

        var ordered = bluePlayers.Concat(redPlayers).ToList();
        var participants = ordered.Select((p, idx) =>
            new MatchTimelineParticipant(idx + 1, idx < 5 ? DomainConstants.TeamBlue : DomainConstants.TeamRed, p.ChampionId)).ToList();

        int[] laneGoldRate = [420, 410, 445, 455, 290];
        int[] laneDmgRate = [680, 620, 860, 920, 320];
        int[] laneTakenRate = [880, 940, 560, 480, 760];

        var frames = new List<MatchTimelineFrame>(minutes);
        var positions = new (double X, double Y)[]
        {
            (2200, 12100), (4800, 7600), (7200, 7200), (11800, 2600), (12400, 2100),
            (3100, 12800), (9600, 6900), (8100, 8000), (12800, 3400), (13300, 2900)
        };

        for (int m = 1; m <= minutes; m++)
        {
            int[] gold = new int[10];
            int[] lvl = new int[10];
            int[] dmg = new int[10];
            int[] taken = new int[10];
            int[] csArr = new int[10];
            var pts = new MapPoint[10];
            int bGold = 0, rGold = 0, bCs = 0, rCs = 0;

            for (int i = 0; i < 10; i++)
            {
                bool isBlue = i < 5;
                int lane = i % 5;
                double w = 1.0 + Wobble(seed + m, i);
                double lead = isBlue ? (m >= 10 && m < 19 ? 1.07 : m >= 21 ? 1.11 : 0.98) : 1.0;
                gold[i] = (int)(500 + laneGoldRate[lane] * m * w * lead);
                lvl[i] = Math.Clamp(1 + (int)Math.Floor(m * (lane == 4 ? 0.62 : 0.78)), 1, 18);
                if (opts.FrameDamage)
                {
                    int burst = (m == 11 && (i is 1 or 2 or 6 or 7)) ? 2600
                        : (m == 20 && (i is 2 or 3 or 8 or 9)) ? 3200
                        : (m == 24 && i < 5) ? 3800 : 0;
                    dmg[i] = (int)(laneDmgRate[lane] * Math.Max(0, m - 1) * w) + burst;
                    taken[i] = (int)(laneTakenRate[lane] * Math.Max(0, m - 1) * w) + (burst / 2);
                }

                int cs = (int)((lane == 4 ? 1.2 : lane == 1 ? 5.8 : 7.4) * m);
                csArr[i] = cs + (isBlue && lane == 2 && m >= 10 ? 9 : 0);
                if (isBlue) { bGold += gold[i]; bCs += csArr[i]; }
                else { rGold += gold[i]; rCs += csArr[i]; }

                // Move toward objective areas during scripted fights to demonstrate smooth eased motion
                var (bx, by) = positions[i];
                if (m is >= 10 and <= 11) { bx = 7400 + (i - 5) * 260; by = 7400 + (isBlue ? -350 : 350); }
                else if (m is >= 19 and <= 20) { bx = 10200 + (i - 5) * 220; by = 4300 + (isBlue ? -300 : 300); }
                else if (m is >= 23 and <= 25) { bx = 5000 + (i - 5) * 240; by = 9900 + (isBlue ? -300 : 300); }
                else
                {
                    bx += Math.Sin((m + i) * 0.9) * 850;
                    by += Math.Cos((m + i) * 0.7) * 850;
                }
                pts[i] = new MapPoint(Math.Clamp(bx, 600, 14200), Math.Clamp(by, 600, 14200));
            }
            frames.Add(new MatchTimelineFrame(m, bGold, rGold, bGold - rGold, bCs, rCs, gold, lvl, dmg, taken, pts, Cs: csArr));
        }

        // 3 scripted teamfights + solo kill + objectives (dragon/baron/herald/towers)
        var events = new List<MatchTimelineEvent>
        {
            // Solo kill (counterexample: NOT a teamfight)
            new("CHAMPION_KILL", 232, DomainConstants.TeamBlue, 3, 8, 0, [], participants[2].ChampionId, participants[7].ChampionId, 7420, 7380),
            // Tower & herald
            new("ELITE_MONSTER_KILL", 515, DomainConstants.TeamBlue, 2, 0, 2, [1, 3], participants[1].ChampionId, 0, 5050, 9920, "RIFTHERALD"),
            new("BUILDING_KILL", 560, DomainConstants.TeamBlue, 1, 0, 1, [2], participants[0].ChampionId, 0, 4318, 13875, BuildingType: "TOWER_BUILDING", TowerType: "OUTER_TURRET", LaneType: "TOP_LANE"),
            // Fight 1: Mid 3:1 w/ triple kill (604-619s)
            new("CHAMPION_KILL", 604, DomainConstants.TeamBlue, 3, 8, 2, [2, 5], participants[2].ChampionId, participants[7].ChampionId, 7350, 7300),
            new("CHAMPION_KILL", 609, DomainConstants.TeamRed, 7, 2, 1, [6], participants[6].ChampionId, participants[1].ChampionId, 7600, 7550),
            new("CHAMPION_KILL", 612, DomainConstants.TeamBlue, 3, 7, 2, [4, 5], participants[2].ChampionId, participants[6].ChampionId, 7480, 7450),
            new("CHAMPION_KILL", 619, DomainConstants.TeamBlue, 3, 10, 1, [4], participants[2].ChampionId, participants[9].ChampionId, 7520, 7280),
            new("ELITE_MONSTER_KILL", 650, DomainConstants.TeamBlue, 2, 0, 2, [4, 5], participants[1].ChampionId, 0, 9866, 4410, "DRAGON", "FIRE_DRAGON"),
            new("BUILDING_KILL", 890, DomainConstants.TeamBlue, 4, 0, 1, [5], participants[3].ChampionId, 0, 13866, 4505, BuildingType: "TOWER_BUILDING", TowerType: "OUTER_TURRET", LaneType: "BOT_LANE"),
            new("BUILDING_KILL", 1040, DomainConstants.TeamRed, 6, 0, 0, [], participants[5].ChampionId, 0, 981, 10441, BuildingType: "TOWER_BUILDING", TowerType: "OUTER_TURRET", LaneType: "TOP_LANE"),
            // Fight 2: Dragon pit 1:2 (1188-1204s)
            new("CHAMPION_KILL", 1188, DomainConstants.TeamRed, 9, 4, 2, [7, 10], participants[8].ChampionId, participants[3].ChampionId, 9850, 4420),
            new("CHAMPION_KILL", 1195, DomainConstants.TeamBlue, 3, 10, 2, [1, 5], participants[2].ChampionId, participants[9].ChampionId, 9910, 4350),
            new("CHAMPION_KILL", 1204, DomainConstants.TeamRed, 9, 5, 1, [7], participants[8].ChampionId, participants[4].ChampionId, 10120, 4210),
            new("ELITE_MONSTER_KILL", 1212, DomainConstants.TeamRed, 7, 0, 2, [8, 9], participants[6].ChampionId, 0, 9866, 4410, "DRAGON", "HEXTECH_DRAGON"),
            new("BUILDING_KILL", 1360, DomainConstants.TeamBlue, 3, 0, 2, [1, 2], participants[2].ChampionId, 0, 8955, 8510, BuildingType: "TOWER_BUILDING", TowerType: "OUTER_TURRET", LaneType: "MID_LANE"),
            // Fight 3: Baron 3:0 w/ double kill (1450-1458s)
            new("CHAMPION_KILL", 1450, DomainConstants.TeamBlue, 4, 6, 3, [1, 2, 5], participants[3].ChampionId, participants[5].ChampionId, 5020, 9860),
            new("CHAMPION_KILL", 1454, DomainConstants.TeamBlue, 4, 7, 3, [1, 2, 3], participants[3].ChampionId, participants[6].ChampionId, 4960, 9940),
            new("CHAMPION_KILL", 1458, DomainConstants.TeamBlue, 3, 9, 2, [2, 4], participants[2].ChampionId, participants[8].ChampionId, 5140, 9820),
            new("ELITE_MONSTER_KILL", 1468, DomainConstants.TeamBlue, 2, 0, 4, [1, 3, 4, 5], participants[1].ChampionId, 0, 5000, 9900, "BARON_NASHOR"),
            new("BUILDING_KILL", 1520, DomainConstants.TeamBlue, 1, 0, 3, [2, 3, 4], participants[0].ChampionId, 0, 11598, 11667, BuildingType: "INHIBITOR_BUILDING", LaneType: "MID_LANE"),
            // Item spike timings (ITEM_PURCHASED) across mid/lane opponents & lobby + control wards (2055)
            new("ITEM_PURCHASED", 450, DomainConstants.TeamBlue, 3, 0, 0, [], participants[2].ChampionId, 0, 0, 0, ItemId: 3020),
            new("ITEM_PURCHASED", 640, DomainConstants.TeamBlue, 3, 0, 0, [], participants[2].ChampionId, 0, 0, 0, ItemId: 6655),
            new("ITEM_PURCHASED", 1020, DomainConstants.TeamBlue, 3, 0, 0, [], participants[2].ChampionId, 0, 0, 0, ItemId: 4645),
            new("ITEM_PURCHASED", 1320, DomainConstants.TeamBlue, 3, 0, 0, [], participants[2].ChampionId, 0, 0, 0, ItemId: 3089),
            new("ITEM_PURCHASED", 780, DomainConstants.TeamRed, 8, 0, 0, [], participants[7].ChampionId, 0, 0, 0, ItemId: 6655),
            new("ITEM_PURCHASED", 710, DomainConstants.TeamBlue, 1, 0, 0, [], participants[0].ChampionId, 0, 0, 0, ItemId: 6692),
            new("ITEM_PURCHASED", 750, DomainConstants.TeamRed, 6, 0, 0, [], participants[5].ChampionId, 0, 0, 0, ItemId: 6692),
            new("ITEM_PURCHASED", 690, DomainConstants.TeamBlue, 4, 0, 0, [], participants[3].ChampionId, 0, 0, 0, ItemId: 3031),
            new("ITEM_PURCHASED", 320, DomainConstants.TeamBlue, 3, 0, 0, [], participants[2].ChampionId, 0, 0, 0, ItemId: 2055),
            new("ITEM_PURCHASED", 840, DomainConstants.TeamBlue, 3, 0, 0, [], participants[2].ChampionId, 0, 0, 0, ItemId: 2055),
            new("ITEM_PURCHASED", 1280, DomainConstants.TeamBlue, 3, 0, 0, [], participants[2].ChampionId, 0, 0, 0, ItemId: 2055),
            // Vision events (WARD_PLACED incl. one UNDEFINED to verify filtering, plus WARD_KILL)
            new("WARD_PLACED", 190, DomainConstants.TeamBlue, 3, 0, 0, [], participants[2].ChampionId, 0, 6800, 6900, WardType: "YELLOW_TRINKET", CreatorId: 3),
            new("WARD_PLACED", 340, DomainConstants.TeamBlue, 3, 0, 0, [], participants[2].ChampionId, 0, 6200, 7900, WardType: "CONTROL_WARD", CreatorId: 3),
            new("WARD_PLACED", 410, DomainConstants.TeamBlue, 3, 0, 0, [], participants[2].ChampionId, 0, 7100, 7100, WardType: "UNDEFINED", CreatorId: 3),
            new("WARD_KILL", 480, DomainConstants.TeamBlue, 3, 0, 0, [], participants[2].ChampionId, 0, 6400, 7600, WardType: "YELLOW_TRINKET"),
            new("WARD_PLACED", 860, DomainConstants.TeamBlue, 3, 0, 0, [], participants[2].ChampionId, 0, 8100, 6100, WardType: "CONTROL_WARD", CreatorId: 3),
            new("WARD_KILL", 980, DomainConstants.TeamBlue, 3, 0, 0, [], participants[2].ChampionId, 0, 9200, 4800, WardType: "CONTROL_WARD"),
            new("WARD_PLACED", 1310, DomainConstants.TeamBlue, 3, 0, 0, [], participants[2].ChampionId, 0, 5400, 9400, WardType: "SIGHT_WARD", CreatorId: 3)
        };

        // Add 18-level skill order for subject seat 3 (Main Q, Sub E, on-time R at 6/11/16)
        int[] ahriSkillOrder = [1, 3, 2, 1, 1, 4, 1, 3, 1, 3, 4, 3, 3, 2, 2, 4, 2, 2];
        for (int lv = 0; lv < ahriSkillOrder.Length; lv++)
        {
            events.Add(new MatchTimelineEvent(
                "SKILL_LEVEL_UP", 90 + lv * 75, DomainConstants.TeamBlue, 3, 0, 0, [],
                participants[2].ChampionId, 0, 0, 0,
                SkillSlot: ahriSkillOrder[lv], LevelUpType: "NORMAL"));
        }

        return new MatchTimeline(gameId, minutes * 60, participants, frames, events.OrderBy(e => e.Seconds).ToList());
    }

    public static GameRecording CreateGameRecording(long gameId, FixturePreviewOptions? opts = null)
    {
        opts ??= new FixturePreviewOptions();
        if (!opts.HasRecording)
            return new GameRecording(gameId, 5, opts.RecordedGames, []);

        var match = CreateMatches(opts).FirstOrDefault(m => m.GameId == gameId) ?? CreateMatches(opts)[0];
        var timeline = CreateTimeline(gameId, opts);
        int dur = timeline.DurationSeconds;
        var frames = new List<GameRecordingFrame>();

        for (int t = 0; t <= dur; t += 5)
        {
            double progress = dur > 0 ? t / (double)dur : 0;
            var players = new List<GameRecordingPlayer>(10);
            for (int i = 0; i < match.Participants.Count; i++)
            {
                var p = match.Participants[i];
                string team = p.Team == DomainConstants.TeamBlue ? "ORDER" : "CHAOS";
                int lvl = Math.Clamp(1 + (int)Math.Floor(progress * 16), 1, 18);
                int k = (int)Math.Floor(p.Kills * progress);
                int d = (int)Math.Floor(p.Deaths * progress);
                int a = (int)Math.Floor(p.Assists * progress);
                int cs = (int)Math.Floor(p.Cs * progress);

                // Deterministic death window around scripted fights to verify death-freeze & respawn countdown!
                bool dead = (i == 7 && t is >= 604 and <= 632)
                    || (i == 1 && t is >= 609 and <= 634)
                    || (i == 3 && t is >= 1188 and <= 1220)
                    || (i == 5 && t is >= 1450 and <= 1490);
                double respawn = dead ? Math.Max(1, 6 + lvl * 1.3 - (t % 20)) : 0;

                int itemCount = progress < 0.12 ? 0 : Math.Min(6, 1 + (int)Math.Floor(progress * 6));
                var items = (p.Items ?? []).Take(itemCount).Select(it => it.Id).ToList();

                // Note: puuid intentionally empty ("") to match REAL Live Client Data allPlayers shape!
                List<string> spellNames = p.SummonerSpells is { Count: >= 2 } ss
                    ? [SpellName(ss[0].Id), SpellName(ss[1].Id)]
                    : ["Teleport", "Flash"];
                players.Add(new GameRecordingPlayer(
                    "", p.DisplayRiotId, team, p.ChampionName, p.ChampionId, p.Position,
                    lvl, k, d, a, cs, Math.Round(p.VisionScore * progress, 1),
                    dead, Math.Round(respawn, 1), false, items, spellNames));
            }

            frames.Add(new GameRecordingFrame(
                t, gameId, DateTimeOffset.UtcNow.ToString("O"), players,
                new GameRecordingSelf("第七码头#MID", Math.Round(500 + progress * 13500), Math.Clamp(1 + (int)(progress * 16), 1, 18),
                    85 + progress * 45, 30 + progress * 520, 42 + progress * 58, 34 + progress * 20, 385, 1850, 1850)));
        }

        return new GameRecording(gameId, 5, Math.Max(1, opts.RecordedGames), frames);
    }

    public static LiveLobby CreateLobby(FixturePreviewOptions? opts = null)
    {
        opts ??= new FixturePreviewOptions();
        if (opts.PhaseRoom)
        {
            var roomPlayers = Allies.Take(3).Select((a, idx) => BuildFixturePlayer($"fixture-ally-{idx}", a, idx, isPremade: true)).ToList();
            var team = new LiveTeam("room-members", "房间成员", "ally", roomPlayers,
                new TeamSummary("ally", 74, "状态占优", null, ["开黑默契度高"], [], null));
            return new LiveLobby(
                null, "lcu-session", 420, "单双排", "Lobby",
                roomPlayers, [], team.Summary!,
                new TeamSummary("enemy", 0, "等待匹配", null, [], [], null),
                "classic", [team], CreateMatches(opts)[0],
                DateTimeOffset.UtcNow.ToString("O"), true, 0);
        }

        var ally = Allies.Select((a, idx) => BuildFixturePlayer($"fixture-ally-{idx}", a, idx, isPremade: idx is 3 or 4, premadeGroup: idx is 3 or 4 ? "A" : null)).ToList();
        var enemy = Enemies.Select((e, idx) => BuildFixturePlayer($"fixture-enemy-{idx}", e, idx + 5, isPremade: idx is 1 or 2, premadeGroup: idx is 1 or 2 ? "B" : null)).ToList();
        int queueId = opts.QueueId is 450 or 2400 ? opts.QueueId : 420;
        bool isAramLike = queueId is 450 or 2400;
        string gameMode = queueId switch
        {
            2400 => "海克斯大乱斗",
            450 => "极地大乱斗",
            _ => "单双排"
        };
        IReadOnlyList<LiveBenchChampion>? bench = isAramLike
            ? [
                new(61, "发条魔灵", new AramBalanceEntry(61, "buffed", DamageDealt: 105, DamageTaken: 95)),
                new(157, "疾风剑豪", new AramBalanceEntry(157, "nerfed", DamageDealt: 95, DamageTaken: 105, ShieldAmount: 90)),
                new(81, "探险家", new AramBalanceEntry(81, "neutral"))
              ]
            : null;
        var respawnSample = new LiveRespawnStatus(
            IsDead: false,
            RespawnRemainingSeconds: 0,
            TotalRespawnSeconds: 0,
            ChampionName: "九尾妖狐",
            Level: 12,
            GameTimeSeconds: 985,
            UpdatedAtUtc: FixtureMatchAnchor.ToString("O"));

        return new LiveLobby(
            null, isAramLike ? $"fixture-aram-{queueId}" : "fixture-ranked-20260816", queueId, gameMode, "ChampSelect",
            ally, enemy,
            new TeamSummary("ally", 74.5, "状态占优", ally[0].Puuid, ["中路状态火热", "下路双排默契"], ["注意对手打野早期抓中"], new CompositionScore(72, 78, 76, 80)),
            new TeamSummary("enemy", 68.2, "需要关注", enemy[4].Puuid, ["中野联动较强"], ["敌方上单近期连败"], new CompositionScore(75, 70, 64, 68)),
            isAramLike ? "aram" : "classic", null, CreateMatches(opts)[0],
            DateTimeOffset.UtcNow.ToString("O"), true, 880210,
            BenchChampions: bench,
            SelfRespawn: respawnSample,
            IsGsmEnriched: true);
    }

    public static LiveInGameSnapshot CreateLiveInGameSnapshot(FixturePreviewOptions? opts = null)
    {
        _ = opts;
        IReadOnlyList<LiveInGamePlayer> players =
        [
            new("松间照#0721", "ORDER", "暗裔剑魔", 266, "TOP", 12, 3, 1, 2, 148, 12, false, 0, 6650, [6692, 3071, 3047, 1055, 3340]),
            new("野区巡视员#JG", "ORDER", "盲僧", 64, "JUNGLE", 11, 4, 2, 5, 118, 22, false, 0, 6300, [6692, 3133, 3047, 3067, 3364]),
            new("第七码头#MID", "ORDER", "九尾妖狐", 103, "MIDDLE", 13, 5, 1, 4, 162, 15, false, 0, 7450, [6655, 4645, 3020, 1056, 3363], IsSelf: true),
            new("今晚不空大#AD", "ORDER", "暴走萝莉", 222, "BOTTOM", 11, 2, 2, 4, 154, 11, false, 0, 6400, [3031, 3085, 3006, 1055, 3363]),
            new("留灯给你#SUP", "ORDER", "魂锁典狱长", 412, "UTILITY", 9, 0, 2, 9, 26, 41, false, 0, 3650, [3869, 3190, 3117, 1028, 3364]),

            new("一剑霜寒#TOP", "CHAOS", "青钢影", 164, "TOP", 11, 2, 3, 1, 136, 10, false, 0, 5850, [3078, 3074, 3047, 3340]),
            new("河道观察者#233", "CHAOS", "狂野女猎手", 76, "JUNGLE", 10, 3, 3, 3, 110, 19, true, 16.4, 5400, [6653, 3020, 3108, 3364]),
            new("狐狸收藏家#MID", "CHAOS", "诡术妖姬", 7, "MIDDLE", 12, 2, 4, 2, 144, 12, false, 0, 5950, [6655, 3020, 3916, 1052, 3364]),
            new("四件套启动#ADC", "CHAOS", "虚空之女", 145, "BOTTOM", 10, 1, 2, 3, 142, 9, false, 0, 5550, [3095, 3006, 3124, 3363]),
            new("灯笼点一下#SUP", "CHAOS", "深海泰坦", 111, "UTILITY", 8, 0, 2, 5, 22, 36, false, 0, 3250, [3869, 3190, 3047, 3364])
        ];

        int blueKills = players.Where(p => p.Team == "ORDER").Sum(p => p.Kills);
        int redKills = players.Where(p => p.Team == "CHAOS").Sum(p => p.Kills);
        int blueGold = players.Where(p => p.Team == "ORDER").Sum(p => p.EquippedItemGold);
        int redGold = players.Where(p => p.Team == "CHAOS").Sum(p => p.EquippedItemGold);

        // Deterministic minute-by-minute curve driven by the real 16-feature logistic model.
        (double Sec, int ItemGoldDiff, int XpDiff, int CsDiff, int KillDiff, int TowerDiff, int DragonDiff, int BaronDiff, int HeraldDiff, int GrubDiff)[] samples =
        [
            (60, 0, 0, 0, 0, 0, 0, 0, 0, 0),
            (180, -150, -120, -4, 0, 0, 0, 0, 0, 0),
            (300, 350, 280, 6, 1, 0, 0, 0, 0, 0),
            (420, -450, -240, 2, 0, 0, -1, 0, 0, 1),
            (540, 400, 520, 10, 1, 0, -1, 0, 0, 3),
            (660, 950, 980, 16, 2, 1, 0, 0, 0, 3),
            (780, 1400, 1250, 22, 3, 1, 0, 0, 0, 3),
            (840, 1100, 960, 18, 2, 1, 0, 0, 0, 3),
            (960, 2250, 1980, 32, 4, 2, 1, 0, 1, 3),
            (1040, 3150, 2650, 42, 5, 2, 1, 0, 1, 3),
            (1100, blueGold - redGold, 3200, 54, blueKills - redKills, 2, 1, 0, 1, 3)
        ];

        var curve = new List<LiveInGamePoint>(samples.Length);
        Span<double> f = stackalloc double[WinProbEngine.FeatureCount];
        foreach (var s in samples)
        {
            f.Clear();
            f[0] = s.ItemGoldDiff / 1000.0;
            f[1] = s.XpDiff / 1000.0;
            f[2] = s.CsDiff / 10.0;
            f[3] = s.KillDiff;
            f[4] = s.TowerDiff;
            f[7] = s.DragonDiff;
            f[9] = s.BaronDiff;
            f[10] = s.HeraldDiff;
            f[11] = s.GrubDiff;
            double p = Math.Round(WinProbEngine.PredictBlueWinProb(Math.Max(1, (int)(s.Sec / 60.0)), f), 4);
            curve.Add(new LiveInGamePoint(s.Sec, s.ItemGoldDiff, s.KillDiff, s.TowerDiff, s.DragonDiff, s.BaronDiff, p));
        }

        IReadOnlyList<LiveInGameEvent> events =
        [
            new("ChampionKill", 1084, "第七码头#MID", "河道观察者#233", "第七码头 击杀 河道观察者", 100),
            new("DragonKill", 1032, "野区巡视员#JG", "Air", "蓝方拿下云端亚龙", 100),
            new("TurretKilled", 948, "松间照#0721", "Turret_T2_L_03_A", "蓝方推掉防御塔", 100),
            new("ChampionKill", 915, "今晚不空大#AD", "四件套启动#ADC", "今晚不空大 击杀 四件套启动", 100),
            new("HeraldKill", 826, "野区巡视员#JG", "", "蓝方拿下峡谷先锋", 100),
            new("TurretKilled", 648, "野区巡视员#JG", "Turret_T2_M_03_A", "蓝方推掉防御塔", 100),
            new("DragonKill", 412, "河道观察者#233", "Fire", "红方拿下炼狱亚龙", 200),
            new("FirstBlood", 274, "第七码头#MID", "狐狸收藏家#MID", "第七码头 拿下第一滴血", 100)
        ];

        return new LiveInGameSnapshot(
            GameTimeSeconds: 1100,
            BlueKills: blueKills,
            RedKills: redKills,
            BlueTowers: 3,
            RedTowers: 1,
            BlueDragons: 2,
            RedDragons: 1,
            BlueBarons: 0,
            RedBarons: 0,
            BlueHeralds: 1,
            RedHeralds: 0,
            BlueItemGold: blueGold,
            RedItemGold: redGold,
            SelfCurrentGold: 1480,
            SelfRiotId: "第七码头#MID",
            Players: players,
            RecentEvents: events,
            Curve: curve,
            Source: "fixture",
            BlueInhibs: 0,
            RedInhibs: 0,
            BlueGrubs: 3,
            RedGrubs: 0);
    }

    private static PlayerProfile BuildFixturePlayer(
        string puuid,
        (string Name, string Tag, string Pos, int ChampId, string Champ, string Tier, string Div, int Lp, int W, int L) info,
        int seed,
        bool isPremade = false,
        string? premadeGroup = null)
    {
        FixturePlayerPool pool = PlayerPools[Math.Clamp(seed, 0, PlayerPools.Length - 1)];
        bool isEnemy = seed >= 5;
        int roleSeat = seed % 5;
        var (defaultSp1, defaultSp2) = SpellsForRole(info.Pos, isEnemyVariant: isEnemy);

        var recents = new List<RecentMatch>(10);
        for (int i = 0; i < 10; i++)
        {
            bool win = (i + seed) % 3 != 0;
            if (seed == 2 && i < 4) win = true; // 4-game win streak on self
            if (seed == 5 && i < 3) win = false; // 3-game loss streak on enemy top
            bool isAram = i == 8;
            var rcChamp = i == 0 ? pool.Champs[0] : pool.Champs[(i + seed) % pool.Champs.Length];
            var st = RoleStats(roleSeat, i + seed * 3, win, isAram, Wobble(i + seed, roleSeat));
            int tk = win ? 28 : 19;
            int teamDmg = isAram ? 105000 : 104000;
            int teamTaken = isAram ? 108000 : 107000;
            int teamGold = isAram ? 59000 : (win ? 59400 : 51800);
            int teamCs = isAram ? 240 : (win ? 802 : 736);
            int teamVision = isAram ? 0 : 154;

            var (sp1, sp2) = SpellsForRole(info.Pos, isEnemyVariant: isEnemy, isAram: isAram);
            // Preserve Flash D/F inconsistency detection on enemy top (seed == 5, i == 2)
            if (seed == 5 && i == 2)
                (sp1, sp2) = (4, 12);

            double dmgShare = Math.Clamp(st.Dmg / (double)teamDmg, 0.06, 0.36);
            double takenShare = Math.Clamp(st.Taken / (double)teamTaken, 0.09, 0.34);
            double goldShare = Math.Clamp(st.Gold / (double)teamGold, 0.12, 0.28);
            double csShare = Math.Clamp(st.Cs / (double)teamCs, 0.03, 0.33);
            double visShare = teamVision > 0 ? Math.Clamp(st.Vision / (double)teamVision, 0.08, 0.48) : 0.0;

            recents.Add(new RecentMatch(
                880100 + seed * 20 + i, isAram ? 450 : 420, rcChamp.Id, rcChamp.Name,
                isAram ? "极地大乱斗" : "单双排", info.Pos, st.Kills, st.Deaths, st.Assists, isAram ? 19 : 27,
                BuildItems(rcChamp.Id, i + seed, fullBuild: true),
                [new(sp1), new(sp2)],
                RunesForRole(info.Pos),
                st.Dmg, st.Taken, st.Heal, st.Gold, st.Cs,
                dmgShare, Math.Min(1.0, (st.Kills + st.Assists) / (double)tk),
                DamageTakenShare: takenShare, GoldShare: goldShare, CsShare: csShare, VisionScoreShare: visShare,
                TeamSize: 5, TeamKills: tk, TeamDamageTaken: teamTaken,
                EnemyMissingPings: 2 + (i % 3), VisionScore: st.Vision,
                EarlyDeathsWithEnemyJungler: info.Pos == "JUNGLE" ? null : (seed == 5 ? 2 : 0),
                SoloKills: seed == 2 ? 2 : (info.Pos == "UTILITY" ? 0 : (i % 3 == 0 ? 1 : 0)),
                Performance: win && (st.Kills >= 7 || (info.Pos == "UTILITY" && st.Assists >= 14)) ? "carry" : (!win ? "struggling" : "solid"),
                Mvp: win && i == 0 ? "MVP" : null,
                Win: win,
                PlayedAt: DateTimeOffset.UtcNow.AddHours(-i * 4 - 2).ToString("O"),
                GameEndedInSurrender: !win && seed == 5 ? true : (!win && i == 9)));
        }

        int surrenderSample = recents.Count(r => r.GameEndedInSurrender.HasValue);
        double? surrenderRate = surrenderSample > 0
            ? recents.Count(r => r.GameEndedInSurrender == true && !r.Win) / (double)surrenderSample
            : null;
        var masteries = pool.Champs
            .Take(3)
            .Select((c, idx) => new ChampionMasteryEntry(
                c.Id, c.Name, c.Level, c.Points,
                FixtureMatchAnchor.AddDays(-(idx * 3 + 1 + (seed % 3))).ToUnixTimeMilliseconds(),
                c.Grade, c.Tokens))
            .OrderByDescending(m => m.ChampionPoints)
            .ToList();
        var topChampions = pool.Champs
            .Take(3)
            .Select(c => new ChampionUsage(c.Id, c.Name, c.Games, c.Wins, c.Wins / (double)Math.Max(1, c.Games)))
            .ToList();

        double wr = info.W / (double)Math.Max(1, info.W + info.L);
        int recentWins = recents.Count(r => r.Win);
        double avgKda = recents.Average(r => (r.Kills + r.Assists) / (double)Math.Max(1, r.Deaths));
        double totalScore = 35.0 + Math.Round(recentWins / 10.0 * 450) / 10.0 + Math.Round(Math.Min(avgKda, 5.0) * 40) / 10.0;

        JunglePreference? jgPref = info.Pos == "JUNGLE"
            ? new JunglePreference(14, 9, 9 / 14.0, "tempo", "节奏带动型", "近 14 局均 3 级抓 6 次，偏好主动入侵", 3.6, 0.68, 6.2, 2.4, 2.1, 18.0,
                pool.Champs.Take(2).Select(c => new ChampionUsage(c.Id, c.Name, Math.Max(4, c.Games / 6), Math.Max(2, c.Wins / 6), c.Wins / (double)Math.Max(1, c.Games))).ToList(), 8)
            : null;

        return new PlayerProfile(
            puuid, puuid, info.Name, info.Tag, false, info.ChampId, info.Champ, 4560 + seed,
            180 + seed * 17, info.Pos,
            [new(defaultSp1), new(defaultSp2)],
            info.Tier, info.Div, info.Lp, info.W, info.L,
            new RankQueueSummary("RANKED_SOLO_5x5", info.Tier, info.Div, info.Lp, info.W, info.L),
            new RankQueueSummary("RANKED_FLEX_SR", "EMERALD", "II", 45, 22, 18),
            recents,
            topChampions,
            new ScoreBreakdown(totalScore, 100,
                [new("base", "基础分", 35, 35, "固定基线"), new("recent", "近期胜率", Math.Round(recentWins / 10.0 * 450) / 10.0, 45, $"{recentWins}/10 胜"), new("kda", "场均 KDA", Math.Round(Math.Min(avgKda, 5.0) * 40) / 10.0, 20, $"{avgKda:F2}")]),
            jgPref,
            seed == 2 ? 0 : 3,
            seed == 2 ? null : FixtureMatchAnchor.AddHours(-1).ToString("O"),
            isPremade, premadeGroup, [], [],
            26, wr, 18, wr + 0.03, 0.48,
            seed == 9 ? "PRIVATE" : "PUBLIC",
            true, [], DataStatus.Empty("fixture"),
            TopMasteries: masteries,
            IsAutofill: seed is 4 or 6,
            OfficialTeamParticipantId: (seed % 5) + 1,
            SurrenderRate: surrenderRate,
            SurrenderSample: surrenderSample);
    }

    public static JunglePathMap CreateJunglePath(int championId) => new(
        14, championId,
        new JungleZoneRatios(0.46, 0.34, 0.20),
        new JungleCampGroups(
            new JungleCampCounts(Blue: 2, Red: 4, Wolves: 1, Raptors: 1),
            new JungleCampCounts(Red: 1),
            new JungleCampCounts(Blue: 3, Red: 2, Wolves: 0, Raptors: 1),
            new JungleCampCounts(Blue: 1)),
        Level3: 6, Level4: 5, BlueGames: 8, RedGames: 6,
        MinutePoints:
        [
            new(3830, 7880, "mid"), new(4800, 9600, "top"), new(7400, 7400, "mid"),
            new(7760, 4010, "bot"), new(10990, 7000, "mid"), new(2900, 11800, "top"),
            new(9800, 4600, "bot"), new(6200, 8200, "mid"), new(4200, 10800, "top")
        ],
        GankPoints:
        [
            new(2400, 12100, "top"), new(7300, 7400, "mid"), new(12100, 2800, "bot"),
            new(3400, 11600, "top"), new(7600, 7600, "mid")
        ],
        Level3Points: [new(2400, 12100, "top"), new(7300, 7400, "mid")],
        Level4Points: [new(12100, 2800, "bot"), new(7600, 7600, "mid")]);

    public static IReadOnlyList<EncounterRecord> CreateEncounters()
    {
        var matches = CreateMatches();
        var list = new List<EncounterRecord>();
        for (int i = 0; i < 3; i++)
        {
            var m = matches[i];
            var self = m.Participants[2];
            foreach (var p in m.Participants)
            {
                if (p.Puuid == self.Puuid) continue;
                list.Add(new EncounterRecord(
                    m.GameId, p.Puuid, p.GameName, p.TagLine ?? "",
                    p.ChampionId, p.ChampionName, p.Side, m.Result, m.PlayedAt,
                    self.Puuid, self.GameName, self.TagLine, self.ChampionId, self.ChampionName, self.Position,
                    self.Kills, self.Deaths, self.Assists, m.Result == "胜利",
                    m.QueueId, m.QueueName, p.Kills, p.Deaths, p.Assists, p.Win, p.Position, false));
            }
        }
        return list;
    }

    public static FriendToolsSnapshot CreateFriends() => new(
        [new(0, "默认分组", 0), new(1, "双排好友", 1)],
        [
            new("f-1", "fixture-ally-3", 1001, "今晚不空大", "AD", 4563, 1, "chat", "outOfGame", false, "2024-03-11T00:00:00Z", DateTimeOffset.UtcNow.AddHours(-5).ToString("O"),
                PresenceRankTier: "EMERALD", PresenceRankDivision: "I", PresenceSummary: "翡翠 I"),
            new("f-2", "fixture-ally-4", 1002, "留灯给你", "SUP", 4564, 1, "dnd", "inGame", true, "2024-05-02T00:00:00Z", DateTimeOffset.UtcNow.AddMinutes(-18).ToString("O"),
                PresenceQueue: "单双排", PresenceChampionId: 412, PresenceChampionName: "魂锁典狱长",
                PresenceGameStartMs: DateTimeOffset.UtcNow.AddMinutes(-18).ToUnixTimeMilliseconds(),
                PresenceRankTier: "EMERALD", PresenceRankDivision: "II", PresenceSkinName: "死兆星 锤石",
                PresenceSummary: "单双排 · 魂锁典狱长 · 18分钟"),
            new("f-3", "fixture-friend-3", 1003, "风吹麦浪", "0109", 4569, 0, "offline", "outOfGame", false, "2023-11-18T00:00:00Z", DateTimeOffset.UtcNow.AddDays(-4).ToString("O"),
                PresenceRankTier: "DIAMOND", PresenceRankDivision: "IV", PresenceSummary: "钻石 IV")
        ]);

    public static List<DeletedFriendRecord> CreateDeletedFriends() =>
    [
        new("df-1", "fixture-del-1", 2001, "旧日同窗", "777", 29, 0, DateTimeOffset.UtcNow.AddDays(-6).ToString("O")),
        new("df-2", "fixture-del-2", 2002, "上赛季路人", "223", 4561, 0, DateTimeOffset.UtcNow.AddDays(-12).ToString("O"))
    ];

    public static ClaimSnapshot CreateClaims()
    {
        var items = new List<ClaimItem>
        {
            new("mission:m1", "mission", "任务", "m1", "每日首胜奖励", "完成一局匹配或排位 · 蓝色精萃", null, 1),
            new("mission:m2", "mission", "任务", "m2", "本周团战达人", "参与 30 次击杀 · 杰作宝箱钥匙碎片", null, 1),
            new("reward:r1", "reward", "奖励", "r1", "荣誉等级 capsule", "待领取 1 份自选表情", null, 1),
            new("event:e1", "event", "活动", "e1", "赛季通行证轨道", "3 个等级奖励待领取", null, 3)
        };
        var sources = new List<ClaimSourceSummary>
        {
            new("mission", "任务", 2),
            new("reward", "奖励", 1),
            new("event", "活动", 1)
        };
        return new ClaimSnapshot(items, sources, items.Count);
    }

    public static IReadOnlyList<ClientLaunchEntry> CreateClientInstallations() =>
    [
        new("tcls", "WeGame 英雄联盟启动器", "注册表 HKCU\\Software\\Tencent\\LOL", @"C:\WeGameApps\英雄联盟\Launcher\Client.exe"),
        new("wegame-launcher", "WeGame 无缝启动器", "扫盘探测", @"C:\WeGameApps\英雄联盟\WeGameLauncher\launcher.exe"),
        new("riot-client", "Riot Client", "RiotClientInstalls.json", @"C:\Riot Games\Riot Client\RiotClientServices.exe")
    ];

    public static IReadOnlyList<FinalBpRecord> CreateBpHistory() =>
    [
        new("bp-1", 420, "单双排", [266, 64, 103, 222, 412], ["暗裔剑魔", "盲僧", "九尾妖狐", "暴走萝莉", "魂锁典狱长"],
            [164, 76, 7, 145, 111], ["青钢影", "狂野女猎手", "诡术妖姬", "虚空之女", "深海泰坦"], 74.5, 68.2,
            "己方中后期团战更强，前期避开敌方野区入侵。", DateTimeOffset.UtcNow.AddHours(-2).ToString("O")),
        new("bp-2", 420, "单双排", [266, 76, 61, 145, 111], ["暗裔剑魔", "狂野女猎手", "发条魔灵", "虚空之女", "深海泰坦"],
            [164, 64, 84, 222, 412], ["青钢影", "盲僧", "离群之刺", "暴走萝莉", "魂锁典狱长"], 71.0, 69.5,
            null, DateTimeOffset.UtcNow.AddHours(-19).ToString("O"))
    ];

    public static SummonerSearchResult SearchSummoner(string query)
    {
        string trimmed = (query ?? "").Trim();
        bool hasTag = trimmed.Contains('#');
        string[] parts = trimmed.Split('#', 2);
        string name = parts[0].Trim();
        string tag = parts.Length > 1 ? parts[1].Trim() : "";

        string[] servers = ["TJ101", "TJ100", "CQ100", "GZ100", "NJ100", "HN1", "HN10", "BGP2"];
        if (string.Equals(trimmed, "一剑霜寒#TOP", StringComparison.OrdinalIgnoreCase))
        {
            return new SummonerSearchResult(trimmed, true, false, "exact",
                new SummonerRegionProbe(null, servers.Select(s => new RegionProbeStep(s, false)).ToList()),
                [new("一剑霜寒", "TOP", "fixture-enemy-0", null, null, null, null)]);
        }

        var probe = hasTag
            ? new SummonerRegionProbe("CQ100", [new("TJ101", false), new("TJ100", false), new("CQ100", true)])
            : null;

        var candidates = new List<SummonerSearchCandidate>
        {
            new(string.IsNullOrEmpty(name) ? "第七码头" : name, string.IsNullOrEmpty(tag) ? "MID" : tag,
                "fixture-ally-2", "CQ100", 248,
                new("RANKED_SOLO_5x5", "DIAMOND", "III", 64, 92, 66),
                new("RANKED_FLEX_SR", "EMERALD", "I", 38, 29, 21))
        };
        if (!hasTag && !string.IsNullOrEmpty(name))
        {
            candidates.Add(new(name, "7712", "fixture-elsewhere-1", "TJ101", 87, null, null));
        }

        return new SummonerSearchResult(trimmed, hasTag, false, hasTag ? "exact" : "fuzzy", probe, candidates);
    }

    public static AnnouncementNotice CreateAnnouncement() => new(
        "2026-12-awaui",
        "2026-12-30-awaui.md",
        "桌上英雄联盟 · AwAUI 原生重构预览",
        "已迁移至 .NET 11 / C# 15 / AwAUI 0.3.32 + AwA.Arc 0.3.11：\n- 零 WebView2、零 JS 桥往返，原生 GPU 绘制小地图 / 经济差 / 时间轴\n- 可在客户端页或设置页切换「红方视角 / 房间名单 / 无帧伤害 / 本机录制」演示开关",
        "2026-12-30",
        IsPreview: true);

    public static ReleaseUpdate CreateSampleUpdate() => new(
        "4.2.0",
        "LolDesktop v4.2.0 (演示预览)",
        "2026-12-30T10:00:00Z",
        DomainConstants.ProjectUrl + "/releases",
        "- 原生 GPU 渲染观战 HUD\n- 统一 Core 单一真源，修复深色模式前景色对比度");

    public static ChampionBuildGuide CreateChampionBuildGuide(int championId, string mode = "ranked")
    {
        FixtureChamp c = Champions.FirstOrDefault(x => x.Id == championId) ?? Champions[2];
        string normMode = (mode ?? "ranked").Trim().ToLowerInvariant();
        string position = normMode is "aram" or "arena" or "mayhem" ? "ALL" : c.Roles.FirstOrDefault() switch
        {
            "上路" => "TOP",
            "打野" => "JUNGLE",
            "下路" => "BOTTOM",
            "辅助" => "UTILITY",
            _ => "MIDDLE"
        };

        var runes = new List<BuildRuneSet>
        {
            new(8100, 8200, [8112, 8143, 8138, 8135], [8226, 8210], [5008, 5008, 5001], 6840, Math.Round(c.Wr + 0.012, 4), 0.56),
            new(8200, 8100, [8229, 8226, 8210, 8237], [8143, 8135], [5008, 5008, 5011], 2910, Math.Round(c.Wr - 0.004, 4), 0.24)
        };
        var starter = new List<BuildItemPath>
        {
            new(normMode == "aram" ? [3802, 2003, 2003] : [1056, 2003, 2003], 5420, Math.Round(c.Wr + 0.005, 4), 0.72, "常规出门")
        };
        var core = new List<BuildItemPath>
        {
            new([6655, 4645, 3089], 3210, Math.Round(c.Wr + 0.021, 4), 0.34, "爆发核心"),
            new([3118, 4628, 3157], 2180, Math.Round(c.Wr + 0.011, 4), 0.23, "技能急速")
        };
        var boots = new List<BuildItemPath>
        {
            new([3020], 6100, Math.Round(c.Wr + 0.008, 4), 0.68, "法师之靴"),
            new([3158], 1850, Math.Round(c.Wr + 0.002, 4), 0.21, "明朗之靴")
        };
        var (sp1, sp2) = SpellsForRole(position);
        var spells = normMode == "aram"
            ? new List<BuildSpellCombo> { new([32, 4], 4820, Math.Round(c.Wr + 0.01, 4), 0.61), new([sp1, sp2], 2190, c.Wr, 0.28) }
            : normMode == "arena"
                ? new List<BuildSpellCombo> { new([2201, 2202], 3100, c.Wr, 0.88) }
                : new List<BuildSpellCombo>
                {
                    new([sp1, sp2], 7120, Math.Round(c.Wr + 0.009, 4), 0.64),
                    new([sp1 == 12 ? 14 : 12, 4], 3480, c.Wr, 0.31)
                };
        var skills = new List<BuildSkillOrder>
        {
            new(["Q", "E", "W", "Q", "Q", "R", "Q", "W", "Q", "W", "R", "W", "W", "E", "E"], ["Q", "W", "E"], 6420, Math.Round(c.Wr + 0.014, 4), 0.67)
        };
        var synergies = new List<ChampionPartnerEntry>
        {
            new(64, "盲僧", "JUNGLE", 1420, 0.548, 0.024),
            new(111, "深海泰坦", "UTILITY", 980, 0.541, 0.019)
        };
        var matchups = new List<ChampionMatchupDetail>
        {
            new(7, "诡术妖姬", "MIDDLE", 1120, 0.514, 0.532, 0.486, 0.468, TwoSidedVerified: true),
            new(238, "影流之主", "MIDDLE", 1540, 0.489, 0.471, 0.511, 0.529, TwoSidedVerified: true)
        };

        var augments = normMode switch
        {
            "arena" => new List<AugmentRecommendation>
            {
                new(101, "珠光护手", "prismatic", "S", 2480, 0.584, 0.24, 0.068, AveragePlace: 3.12, FirstPlaceRate: 0.214, Description: "技能可以暴击并获得额外法强暴击伤害"),
                new(102, "魔法飞弹", "gold", "S", 3120, 0.562, 0.31, 0.046, AveragePlace: 3.41, FirstPlaceRate: 0.182, Description: "技能命中额外发射跟踪飞弹造成最大生命值伤害"),
                new(103, "练达巫师", "silver", "A", 1920, 0.538, 0.19, 0.022, AveragePlace: 3.85, FirstPlaceRate: 0.145, Description: "提供技能急速并在施法后短暂强化移动速度")
            },
            "mayhem" => new List<AugmentRecommendation>
            {
                new(201, "炼狱导管", "prismatic", "S", 1840, 0.592, 0.22, 0.071, Description: "技能灼烧并缩短基础技能冷却"),
                new(202, "巫术大师", "gold", "S", 2640, 0.568, 0.29, 0.049, Description: "释放技能返还部分冷却并提供法强"),
                new(203, "疾速施法", "silver", "A", 2150, 0.542, 0.25, 0.026, Description: "提升技能急速与蓝量回复"),
                new(204, "星穹秘杖", "weapon", "S", 1320, 0.605, 0.16, 0.084, Description: "海克斯专属武器强化：技能附带范围溅射")
            },
            _ => []
        };

        return new ChampionBuildGuide(
            c.Id, normMode, position, "fixture", "16.16",
            SampleGames: normMode == "mayhem" ? 4120 : 12480,
            WinRate: c.Wr, PickRate: c.Pr, BanRate: c.Br,
            LowSample: false,
            runes, starter, core, boots, spells, skills, synergies, matchups, augments,
            AveragePlace: normMode == "arena" ? 3.92 : null,
            FirstPlaceRate: normMode == "arena" ? 0.162 : null,
            UpdatedAt: FixtureMatchAnchor.ToString("O"));
    }

    public static IReadOnlyList<MayhemAugmentRankItem> CreateMayhemAugmentRankings() =>
    [
        new(201, "炼狱导管", "prismatic", "S", 18420, 0.588, 0.19, [103, 61, 134]),
        new(204, "星穹秘杖", "weapon", "S", 12180, 0.579, 0.14, [103, 7, 163]),
        new(202, "巫术大师", "gold", "S", 24350, 0.561, 0.27, [61, 103, 84]),
        new(205, "全能吸血", "gold", "A", 19840, 0.544, 0.22, [266, 122, 64]),
        new(203, "疾速施法", "silver", "A", 21500, 0.532, 0.25, [81, 103, 61])
    ];

    // v4.1 Full Feature Suite Deterministic Fixtures

    public static IReadOnlyList<ChampionSkinEntry> CreateChampionSkins(int championId = 103)
    {
        FixtureChamp c = Champions.FirstOrDefault(x => x.Id == championId) ?? Champions[2];
        int b = c.Id * 1000;
        if (c.Id == 103)
        {
            // Verified real CommunityDragon Ahri skin IDs so preview splashes match their real artwork.
            return
            [
                new(103000, 103, "经典造型 九尾妖狐", "/lol-game-data/assets/v1/champion-splashes/103/103000.jpg", true, true, "kNoRarity"),
                new(103027, 103, "灵魂莲华 阿狸", "/lol-game-data/assets/v1/champion-splashes/103/103027.jpg", false, true, "kLegendary"),
                new(103014, 103, "星之守护者 阿狸", "/lol-game-data/assets/v1/champion-splashes/103/103014.jpg", false, true, "kEpic"),
                new(103003, 103, "焰尾妖狐 阿狸", "/lol-game-data/assets/v1/champion-splashes/103/103003.jpg", false, true, "kNoRarity"),
                new(103002, 103, "暗影妖狐 阿狸", "/lol-game-data/assets/v1/champion-splashes/103/103002.jpg", false, false, "kNoRarity"),
                new(103001, 103, "高丽风情 阿狸", "/lol-game-data/assets/v1/champion-splashes/103/103001.jpg", false, false, "kNoRarity")
            ];
        }

        return
        [
            new(b, c.Id, $"经典造型 {c.Name}", $"/lol-game-data/assets/v1/champion-splashes/{c.Id}/{b}.jpg", true, true, "kNoRarity"),
            new(b + 1, c.Id, $"{c.Name} 皮肤 #1", $"/lol-game-data/assets/v1/champion-splashes/{c.Id}/{b + 1}.jpg", false, true, "kEpic"),
            new(b + 2, c.Id, $"{c.Name} 皮肤 #2", $"/lol-game-data/assets/v1/champion-splashes/{c.Id}/{b + 2}.jpg", false, true, "kLegendary"),
            new(b + 3, c.Id, $"{c.Name} 皮肤 #3", $"/lol-game-data/assets/v1/champion-splashes/{c.Id}/{b + 3}.jpg", false, false, "kMythic")
        ];
    }

    public static ChatPresenceState CreateChatPresence() => new(
        "chat",
        "冲分中，欢迎组队",
        "DIAMOND",
        "III");

    public static IReadOnlyList<LootItemSummary> CreateLootItems() =>
    [
        new("CHAMPION_RENTAL_103", "CHAMPION_RENTAL_103", "champion_103", "九尾妖狐碎片", "九尾妖狐", "CHAMPION_RENTAL", "CHAMPION", 2, 630, "CHAMPION_RENTAL_disenchant", true, false),
        new("CHAMPION_RENTAL_238", "CHAMPION_RENTAL_238", "champion_238", "影流之主碎片", "影流之主", "CHAMPION_RENTAL", "CHAMPION", 2, 960, "CHAMPION_RENTAL_disenchant", false, false),
        new("CHAMPION_RENTAL_157", "CHAMPION_RENTAL_157", "champion_157", "疾风剑豪碎片", "疾风剑豪", "CHAMPION_RENTAL", "CHAMPION", 1, 630, "CHAMPION_RENTAL_disenchant", false, false),
        new("SKIN_RENTAL_103015", "SKIN_RENTAL_103015", "skin_103015", "灵魂莲华 阿狸", "灵魂莲华 阿狸", "SKIN_RENTAL", "SKIN", 1, 364, "SKIN_RENTAL_disenchant", false, false),
        new("SKIN_RENTAL_64004", "SKIN_RENTAL_64004", "skin_64004", "至高之拳 李青", "至高之拳 李青", "SKIN_RENTAL", "SKIN", 1, 270, "SKIN_RENTAL_disenchant", false, false),
        new("MATERIAL_key", "MATERIAL_key", "key", "海克斯科技符石", "海克斯科技符石", "MATERIAL", "CHEST", 3, 0, "", false, true),
        new("CHAMPION_RENTAL_LOCKED", "CHAMPION_RENTAL_LOCKED", "champion_locked", "限定不可分解碎片", "不可分解碎片", "CHAMPION_RENTAL", "CHAMPION", 1, 480, "CHAMPION_RENTAL_disenchant", true, true)
    ];

    public static IReadOnlyList<StoreChampionOffer> CreateStoreChampionOffers() =>
    [
        new(86, "德玛西亚之力", 450, false),
        new(11, "无极剑圣", 450, false),
        new(54, "熔岩巨兽", 1350, false),
        new(53, "蒸汽机器人", 1350, false),
        new(61, "发条魔灵", 3150, false),
        new(24, "武器大师", 3150, false),
        new(103, "九尾妖狐", 3150, true),
        new(238, "影流之主", 4800, false),
        new(163, "岩雀", 4800, false),
        new(145, "虚空之女", 6300, false),
        new(164, "青钢影", 4800, false, IsFreeOrLoyalty: true)
    ];

    public static IReadOnlyList<InhousePlayerEntry> CreateInhouseRoster() =>
    [
        new("ih-1", "北风起#TOP", 2450, "钻石 IV", "TOP", 266),
        new("ih-2", "山河远#TOP", 2180, "翡翠 III", "TOP", 164),
        new("ih-3", "野区巡查#JG", 2360, "翡翠 I", "JUNGLE", 64),
        new("ih-4", "河道蟹王#JG", 2520, "钻石 III", "JUNGLE", 76),
        new("ih-5", "第七码头#MID", 2610, "钻石 II", "MIDDLE", 103),
        new("ih-6", "发条学徒#MID", 2240, "翡翠 II", "MIDDLE", 61),
        new("ih-7", "四件套启动#AD", 2410, "钻石 IV", "BOTTOM", 145),
        new("ih-8", "暴击艺术家#AD", 2120, "翡翠 III", "BOTTOM", 222),
        new("ih-9", "留灯给你#SUP", 2390, "翡翠 I", "UTILITY", 412),
        new("ih-10", "深海锚点#SUP", 2270, "翡翠 II", "UTILITY", 111)
    ];

    public static AiCoachReport CreateSampleAiCoachReport(long gameId = 880210, string style = "report", IReadOnlyList<DeskPersona>? deskTrio = null)
    {
        string norm = AiCoachPromptBuilder.NormalizeStyle(style);
        IReadOnlyList<DeskPersona> trio = deskTrio is { Count: >= 3 } ? deskTrio : AiCoachPromptBuilder.PickRandomDeskTrio(seed: (int)(gameId & 0x7FFF));
        string body = norm switch
        {
            "desk" => $"""
                # 赛后解说席 · 本场复盘
                > 本场为 AI 风格模拟，非嘉宾本人发言 · 阵容：{trio[0].Name}（{trio[0].RoleTag}） / {trio[1].Name}（{trio[1].RoleTag}） / {trio[2].Name}（{trio[2].RoleTag}）

                ## 开场定调
                **{trio[0].Name}：** 欢迎回到赛后解说席！这把单双排打得非常干脆，24 分钟左右就分出胜负了，中路九尾妖狐的节奏可以说是贯穿全场。先听听两位怎么看这局的大基调？

                **{trio[1].Name}：** 我直观感受就一个字——顺！蓝方前面 14 分钟没有给到红方太多翻身的机会，中路能先推线先动，河道视野就一直是亮的，这就是赢游戏的底层逻辑。

                **{trio[2].Name}：** 对，而且你看经济曲线，10 分钟推掉外塔起势之后，中间虽然 19 分钟附近有一点点拉扯波动，但到 21 分钟大龙团那一波直接就把比赛定死了。

                ## 关键团战回放拆解

                ### 10:00 河道碰撞与外塔节点 · 蓝方起势
                **{trio[0].Name}：** 导播把画面切回到 10 分钟这一波！蓝方先推掉防御塔，直接把第一波经济主动权拿在了手里。

                **{trio[2].Name}：** 重点在于这波之前红方的防守视野没续上，我方中单九尾妖狐和打野盲僧衔接得很紧，提前占住了河道草丛，红方根本不敢出来接正面。

                **{trio[1].Name}：** 没错，很多路人局 10 分钟拿到线权就光顾着吃塔皮，这把蓝方知道转视野、转目标物，后续节奏一下就顺起来了。

                ### 19:00 野区拉扯窗口 · 局势分水岭
                **{trio[0].Name}：** 来到 19 分钟这个转折点，经济差本来还有点拉扯，但这一波打完天平彻底倒向蓝方了。

                **{trio[1].Name}：** 红方这边有点想找机会抓边，但正面站位和边线脱节了——一旦先掉一个人，剩下的队友就只能被迫退让地图资源。

                **{trio[2].Name}：** 关键还是视野落位慢了半拍，中后期这种节点谁先排空河道、谁先蹲到第一手技能，胜率直接翻倍。

                ### 21:00 大龙坑决战 · 锁定胜局
                **{trio[0].Name}：** 最后看 21 分钟这波大龙团！这波打完几乎就可以宣布比赛结束了。

                **{trio[2].Name}：** 蓝方双 C 这时候成装都已经到位，输出环境非常舒服；红方缺少足够的前排保护，关键位置被先手击杀后正面直接瓦解。

                **{trio[1].Name}：** 辅助魂锁典狱长的灯笼和视野做得确实稳，把蓝方的容错拉得很高，这种团只要不犯大错，赢下来是很自然的事。

                ## 分路与本局亮点总结
                **{trio[0].Name}：** 总体来看，蓝方五个人分工很清楚——双 C 打输出、上单扛正面、野辅抓视野和节奏。如果非要给本人九尾妖狐挑个小细节，就是 14 分钟后的真眼可以再补勤快一点。

                ## 一句话收尾
                - **{trio[0].Name}：** 线权带动视野，视野创造团战优势，这把赢得干净利落。
                - **{trio[1].Name}：** 记住一点，顺风局千万别给对手偷抓单的机会，控好龙坑稳稳收割就行。
                - **{trio[2].Name}：** 保持这个成装和参团节奏，再把中期真眼续上，上分非常稳。
                """,

            "gentle" => """
                ## 本局总评
                本局你使用九尾妖狐在中路保持了稳定的伤害占比与游走节奏，中期围绕小龙团战的技能衔接尤为关键。补刀与真眼投入仍有小幅提升空间。

                ## 关键节点复盘
                - **11:00 左右**：首轮河道碰撞后成功拉开经济差，继续保持先推线再靠拢的节奏。
                - **14:00 对线节点**：经济与补刀处于主动位置，但第二件成装节奏可再提早约 1 分钟。
                - **20:00 团战窗口**：抓机会能力不错，注意进场前留好灵魄突袭最后一段用于撤离或收割。

                ## 下局可执行改进
                1. 前 14 分钟每次回家尽量携带 1 枚控制守卫，确保下半河道视野连续覆盖。
                2. 推线后 8 秒内优先观察打野动向再决定游走，减少无收益蹭线损耗。
                3. 20 分钟后团战前先等前排控住关键目标再交魅惑妖术，提高爆发命中率。
                """,

            _ => """
                # 对局深度分析报告
                > 单双排 · 24分00秒 · 胜利 · 中单 · 九尾妖狐（本人）

                ## 1. 对局综述
                本局属于**前期建立主动权、中期通过关键资源团扩大领先、随后稳步终结**的节奏型胜局。决定比赛走向的核心因素在于我方中路与野辅对河道节奏的连续把控；本人在输出转化、团战参与和游走支援上承担了核心引擎职责。

                ## 2. 对线与前期格局
                | 位置 | 我方 / 敌方英雄 | 14m 经济差 | 补刀差 | 对位评价 |
                |---|---|---:|---:|---|
                | 上路 | 暗裔剑魔 / 青钢影 | — | — | 均势抗压，正面跟团较及时 |
                | 打野 | 盲僧 / 狂野女猎手 | — | — | 控图与河道联动较积极 |
                | 中路 | 九尾妖狐 / 诡术妖姬 | 优势 | 领先 | 把握清线与支援节奏（本人） |
                | 下路 | 暴走萝莉 / 虚空之女 | — | — | 发育平滑，后期接管输出 |
                | 辅助 | 魂锁典狱长 / 深海泰坦 | — | — | 视野领先，保护与反开稳定 |

                *注：本演示样本中未细分全部五路 14m 原始帧差值，缺失项按规范标注为 `—`，实机有完整时间轴数据时会自动填入精确数值。*

                ## 3. 比赛走势与关键胜负手
                ### 经济转折
                | 时间窗口 | 经济差变化 | 局势变化与影响 |
                |---|---:|---|
                | 10:00 左右 | 正向扩大 | 先推外塔确立前期经济主动权 |
                | 19:00 左右 | 明显拉开 | 中期野区与资源碰撞后掌控节奏 |
                | 21:00 左右 | 锁定优势 | 大龙区域团战获胜并转化为推进收益 |

                ### 关键团战
                | 时间 | 地点 | 局势走向 | 战术影响 |
                |---|---|---|---|
                | 10:00 | 河道 / 外塔 | 我方占优 | 获得前期地图与视野先手 |
                | 19:00 | 中部野区 | 我方占优 | 打破拉锯并压缩对手活动空间 |
                | 21:00 | 大龙坑 | 我方决定性获胜 | 取得大龙与后续推进控制权 |

                19:00–21:00 连续两波资源窗口是本局最关键的胜负手。若需复核具体站位与首死原因，建议结合「小地图」页签与 `.rofl` 回放帧逐秒确认。

                ## 4. 团队表现评估
                | 维度 | 核心发现 |
                |---|---|
                | 输出分布 | 中下双核承担主要伤害占比，输出结构健康 |
                | 团战参与 | 中野辅联动频率高，团战集结较一致 |
                | 承伤与分工 | 上辅稳定承伤与提供保护，双 C 拥有安全输出空间 |
                | 经济与资源转化 | 拿到关键外塔与中立资源后能快速兑现为胜势 |
                | 视野与推塔 | 辅助视野分突出，中下推进效率稳定 |

                ## 5. 个人专项复盘
                ### 综合表现
                | 评估维度 | 数据依据 | 表现评价 |
                |---|---|---|
                | 团战输出 | 伤害占比约 27% | 稳定领先 |
                | 击杀参与 | 参团率 52%+，KDA 7.00 | 良好 |
                | 补刀发育 | 208 刀（~8.7/分） | 优秀 |
                | 生存控制 | 仅阵亡 2 次 | 稳健 |

                ### 成装节奏
                | 装备阶段 | 节奏评价 |
                |---|---|
                | 首件成装 | 节奏顺畅，支撑前期河道碰撞 |
                | 第二件成装 | 仍可结合回城时机提前约 45–60 秒成型 |

                ### 视野管理
                - **值得延续**：高补刀与低阵亡率并存，中期伤害转化效率优秀。
                - **提升空间**：中期团战高发期（14–22 分钟）的控制守卫与河道视野频率仍有提升空间。

                ## 6. 下一局行动建议
                1. **巩固前期控线与游走效率**：推完线后先看小地图打野动向再靠边，延续高质量的发育节奏。
                2. **加强 14–22 分钟视野准备**：关键资源刷新前约 45 秒预留经济购入真眼，配合野辅布好河道与侧翼视野。
                3. **回看 20 分钟前后团战站位**：保持“先观察关键控制再交收割位移”的习惯，提高顺风终结稳定性。
                """
        };

        return new AiCoachReport(
            gameId,
            "fixture-ally-2",
            "deepseek",
            "deepseek-flash",
            body,
            FixtureMatchAnchor.ToString("O"),
            norm == "gentle" ? 1184 : 2640,
            norm);
    }

    public static IReadOnlyList<MatchSummary> CreateClimbTrajectoryMatches()
    {
        var rankedBase = CreateMatches().Where(m => m.QueueId == 420).ToList();
        // 20 deterministic ranked games across 2 weeks, all 7 days, and 5 time buckets (UTC+8).
        // Strong window: 周一 18-21 (3W/1L = 75% WR). Weak late-night window: 周五 21-24 (1W/3L = 25% WR).
        (DateTimeOffset PlayedAt, bool Win)[] schedule =
        [
            (new(2026, 12, 14, 18, 25, 0, TimeSpan.FromHours(8)), true),  // Mon 18-21 (W 1/1)
            (new(2026, 12, 14, 19, 30, 0, TimeSpan.FromHours(8)), true),  // Mon 18-21 (W 2/2)
            (new(2026, 12, 15, 19, 10, 0, TimeSpan.FromHours(8)), false), // Tue 18-21 (L 0/1)
            (new(2026, 12, 16, 15, 40, 0, TimeSpan.FromHours(8)), true),  // Wed 15-18 (W 1/1)
            (new(2026, 12, 17, 19, 20, 0, TimeSpan.FromHours(8)), true),  // Thu 18-21 (W 1/1)
            (new(2026, 12, 18, 21, 35, 0, TimeSpan.FromHours(8)), false), // Fri 21-24 (L 0/1)
            (new(2026, 12, 18, 22, 45, 0, TimeSpan.FromHours(8)), false), // Fri 21-24 (L 0/2)
            (new(2026, 12, 19, 13, 15, 0, TimeSpan.FromHours(8)), true),  // Sat 12-15 (W 1/1)
            (new(2026, 12, 19, 19, 50, 0, TimeSpan.FromHours(8)), false), // Sat 18-21 (L 0/1)
            (new(2026, 12, 20, 0, 40, 0, TimeSpan.FromHours(8)), false),  // Sun 00-03 (L 0/1)
            (new(2026, 12, 21, 18, 50, 0, TimeSpan.FromHours(8)), false), // Mon 18-21 (L 2/3)
            (new(2026, 12, 21, 19, 55, 0, TimeSpan.FromHours(8)), true),  // Mon 18-21 (W 3/4 = 75%)
            (new(2026, 12, 22, 20, 05, 0, TimeSpan.FromHours(8)), true),  // Tue 18-21 (W 1/2 = 50%)
            (new(2026, 12, 23, 16, 20, 0, TimeSpan.FromHours(8)), false), // Wed 15-18 (L 1/2 = 50%)
            (new(2026, 12, 24, 19, 45, 0, TimeSpan.FromHours(8)), false), // Thu 18-21 (L 1/2 = 50%)
            (new(2026, 12, 25, 21, 20, 0, TimeSpan.FromHours(8)), true),  // Fri 21-24 (W 1/3)
            (new(2026, 12, 25, 22, 50, 0, TimeSpan.FromHours(8)), false), // Fri 21-24 (L 1/4 = 25%)
            (new(2026, 12, 26, 14, 10, 0, TimeSpan.FromHours(8)), false), // Sat 12-15 (L 1/2 = 50%)
            (new(2026, 12, 26, 19, 15, 0, TimeSpan.FromHours(8)), true),  // Sat 18-21 (W 1/2 = 50%)
            (new(2026, 12, 27, 16, 10, 0, TimeSpan.FromHours(8)), true)   // Sun 15-18 (W 1/1)
        ];

        var list = new List<MatchSummary>(schedule.Length);
        for (int i = 0; i < schedule.Length; i++)
        {
            MatchSummary m = rankedBase[i % rankedBase.Count];
            var (playedAt, win) = schedule[i];
            list.Add(m with
            {
                GameId = 881000 + i,
                Result = win ? "胜利" : "失败",
                PlayedAt = playedAt.ToString("O"),
                Participants = m.Participants
                    .Select(p => p with { Win = string.Equals(p.Side, "ally", StringComparison.OrdinalIgnoreCase) ? win : !win })
                    .ToList()
            });
        }
        return list;
    }

    public static IReadOnlyList<HighlightBookmark> CreateHighlightBookmarks(long gameId = 880210) =>
    [
        new(gameId, 245, "solokill", "九尾妖狐 单杀 诡术妖姬", "04:05 无助攻独立击杀", 2),
        new(gameId, 660, "teamfight", "小龙坑团战（蓝3:1红）", "11:00–11:18 持续 18 秒", 3),
        new(gameId, 1140, "turnswing", "转折窗口 19:00–21:00", "19:00-21:00 蓝方 +2400 经济", 3),
        new(gameId, 1208, "triplekill", "九尾妖狐 三杀", "20:08 达成连续击杀", 3)
    ];

    public static IReadOnlyList<DuoSynergyHint> CreateDuoSynergies() =>
    [
        new("fixture-ally-1", "野区巡视员#JG", 6, 5, 0.8333,
            [new(103, "九尾妖狐", 64, "盲僧", 4, 4, 1.0), new(61, "发条魔灵", 64, "盲僧", 2, 1, 0.5)],
            "与 野区巡视员#JG 同队 6 局，5 胜（胜率 83%） · 常见组合：九尾妖狐+盲僧（4局）"),
        new("fixture-ally-4", "留灯给你#SUP", 4, 3, 0.75,
            [new(103, "九尾妖狐", 412, "魂锁典狱长", 3, 2, 0.6667)],
            "与 留灯给你#SUP 同队 4 局，3 胜（胜率 75%） · 常见组合：九尾妖狐+魂锁典狱长（3局）")
    ];

    private static List<ItemSummary> BuildItems(int champId, int seed, bool fullBuild)
    {
        int[] pool = champId switch
        {
            103 => [6655, 3020, 4645, 3089, 3135, 3157, 3364],
            61 or 134 => seed % 2 == 0 ? [3118, 3020, 4628, 3089, 3135, 3157, 3364] : [6655, 3020, 4645, 3089, 3157, 3135, 3364],
            7 or 84 or 163 => [3100, 3020, 4645, 3157, 3089, 3135, 3364],
            76 => [3100, 3020, 4645, 3157, 3089, 3135, 3364],
            266 => [6692, 3047, 6610, 6333, 3053, 3065, 3340],
            164 => [3078, 3047, 3074, 3053, 6333, 3026, 3340],
            122 => [6610, 3047, 3071, 3053, 3742, 3065, 3340],
            24 => [3078, 3111, 6610, 3161, 6333, 3053, 3340],
            54 => [3110, 3047, 3065, 3742, 3190, 3026, 3340],
            86 => [3078, 3047, 3071, 3742, 3053, 3065, 3340],
            64 => [6692, 3111, 6610, 3071, 6333, 3026, 3364],
            11 => [3153, 3006, 3124, 6672, 6333, 3026, 3364],
            157 or 238 => [6692, 3111, 3071, 6333, 3026, 3053, 3340],
            222 => [3031, 3006, 3085, 3036, 3072, 3026, 3363],
            145 => [6672, 3006, 3124, 3115, 3157, 3089, 3363],
            81 => [3078, 3004, 3158, 3508, 3036, 3026, 3363],
            412 => [3877, 3111, 3190, 3109, 3050, 2055, 3364],
            111 => [3877, 3047, 3190, 3109, 3050, 3110, 3364],
            12 or 53 => [3877, 3111, 3190, 3109, 3050, 3107, 3364],
            _ => [6692, 3047, 3071, 6333, 3053, 3065, 3340]
        };
        if (!fullBuild) pool = [..pool.Take(3)];
        return pool.Select((id, slot) => new ItemSummary(id, ItemNames.GetValueOrDefault(id, $"装备 {id}"), RecordingItemImageUrlSafe(id), slot)).ToList();
    }

    private static string RecordingItemImageUrlSafe(int id) => FormatUtils.RecordingItemImageUrl(id);
}
