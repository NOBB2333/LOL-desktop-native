using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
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
            int allyKills = 0, allyDmg = 0;
            for (int seat = 0; seat < 5; seat++)
            {
                var a = Allies[seat];
                int k = Math.Max(1, (seat == 2 ? (isLoss ? 4 : 9) : 3 + ((i + seat) % 5)));
                int d = Math.Max(1, isLoss ? 4 + (seat % 3) : 2 + ((i + seat) % 3));
                int aCnt = 4 + ((i * 2 + seat) % 7);
                int dmg = (int)(16000 + seat * 2500 + (seat == 2 ? 9000 : 0) * (1 + Wobble(i, seat)));
                int cid = seat == 2 ? selfChampId : a.ChampId;
                string cname = seat == 2 ? selfChampName : a.Champ;
                allyKills += k;
                allyDmg += dmg;

                participants.Add(new MatchParticipant(
                    $"fixture-ally-{seat}", a.Name, a.Tag, false, cid, cname, "ally", selfTeam, a.Pos,
                    k, d, aCnt, dmg, 14000 + seat * 2200, 11200 + seat * 800, 165 + seat * 12, !isLoss,
                    BuildItems(cid, i + seat, fullBuild: true),
                    [new(seat == 1 ? 11 : 14), new(4)],
                    [new(8112, "电刑", "8100"), new(8226, "法力流系带", "8200")],
                    Heal: 2200 + seat * 600,
                    DamageShare: 0.2,
                    DamageTakenShare: 0.2,
                    TowerDamage: 1800 + seat * 650,
                    TurretKills: seat == 0 || seat == 3 ? 2 : 1,
                    WardsPlaced: 12 + seat * 3,
                    WardsKilled: 3 + seat,
                    VisionScore: 22 + seat * 5));
            }
            for (int seat = 0; seat < 5; seat++)
            {
                var e = Enemies[seat];
                int k = Math.Max(1, isLoss ? 5 + ((i + seat) % 5) : 2 + ((i + seat) % 4));
                int d = Math.Max(1, isLoss ? 2 + (seat % 2) : 5 + ((i + seat) % 3));
                int aCnt = 3 + ((i + seat * 2) % 6);
                int dmg = (int)(15000 + seat * 2100 * (1 + Wobble(i + 5, seat)));
                participants.Add(new MatchParticipant(
                    $"fixture-enemy-{seat}", e.Name, e.Tag, false, e.ChampId, e.Champ, "enemy", otherTeam, e.Pos,
                    k, d, aCnt, dmg, 16500 + seat * 1800, 10800 + seat * 700, 152 + seat * 11, isLoss,
                    BuildItems(e.ChampId, i + seat + 5, fullBuild: true),
                    [new(seat == 1 ? 11 : 4), new(seat == 1 ? 4 : 12)],
                    [new(8010, "征服者", "8000"), new(8444, "复苏之风", "8400")],
                    Heal: 1800 + seat * 450,
                    DamageShare: 0.2,
                    DamageTakenShare: 0.2,
                    TowerDamage: 1200 + seat * 500,
                    TurretKills: seat == 0 ? 1 : 0,
                    WardsPlaced: 10 + seat * 2,
                    WardsKilled: 2 + seat,
                    VisionScore: 18 + seat * 4));
            }

            // Recompute honest team shares
            participants = participants.Select(p =>
            {
                bool sameAlly = p.Side == "ally";
                int tk = sameAlly ? allyKills : participants.Where(x => x.Side == "enemy").Sum(x => x.Kills);
                int td = sameAlly ? allyDmg : participants.Where(x => x.Side == "enemy").Sum(x => x.DamageDealt);
                return p with
                {
                    DamageShare = td > 0 ? p.DamageDealt / (double)td : 0,
                    KillParticipation = tk > 0 ? Math.Min(1.0, (p.Kills + p.Assists) / (double)tk) : null
                };
            }).ToList();

            MatchParticipant self = participants[2];
            double duration = isAram ? 19.5 : 24 + (i % 10);
            var bans = new List<BanSummary>
            {
                new(238, "影流之主", "", "ally", 1),
                new(157, "疾风剑豪", "", "ally", 2),
                new(517, "解脱者", "", "enemy", 3),
                new(777, "封魔剑魂", "", "enemy", 4),
                new(121, "虚空掠夺者", "", "enemy", 5)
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
                self.DamageDealt, self.DamageTaken, 0.21, self.Heal, self.GoldEarned, self.Cs,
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
                players.Add(new GameRecordingPlayer(
                    "", p.DisplayRiotId, team, p.ChampionName, p.ChampionId, p.Position,
                    lvl, k, d, a, cs, Math.Round(p.VisionScore * progress, 1),
                    dead, Math.Round(respawn, 1), false, items, ["Flash", "Ignite"]));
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

    private static PlayerProfile BuildFixturePlayer(
        string puuid,
        (string Name, string Tag, string Pos, int ChampId, string Champ, string Tier, string Div, int Lp, int W, int L) info,
        int seed,
        bool isPremade = false,
        string? premadeGroup = null)
    {
        var recents = new List<RecentMatch>(10);
        for (int i = 0; i < 10; i++)
        {
            bool win = (i + seed) % 3 != 0;
            if (seed == 2 && i < 4) win = true; // 4-game win streak on self
            if (seed == 5 && i < 3) win = false; // 3-game loss streak on enemy top
            int k = win ? 7 + (i % 4) : 3 + (i % 3);
            int d = win ? 2 + (i % 2) : 6 + (i % 2);
            int a = 6 + ((i + seed) % 6);
            int dmg = 18000 + ((i * 1900 + seed * 700) % 14000);
            int tk = win ? 28 : 19;
            recents.Add(new RecentMatch(
                880100 + seed * 20 + i, i == 8 ? 450 : 420, info.ChampId, info.Champ,
                i == 8 ? "极地大乱斗" : "单双排", info.Pos, k, d, a, i == 8 ? 19 : 27,
                BuildItems(info.ChampId, i, fullBuild: true),
                [new(info.Pos == "JUNGLE" ? 11 : (seed == 5 && i == 2 ? 4 : 14)), new(seed == 5 && i == 2 ? 12 : 4)],
                [new(8112, "电刑", "8100")],
                dmg, 16000 + i * 900, 3200, 11800, 178 + (i % 25),
                0.22, Math.Min(1.0, (k + a) / (double)tk),
                DamageTakenShare: 0.21, GoldShare: 0.21, CsShare: 0.22, VisionScoreShare: 0.20,
                TeamSize: 5, TeamKills: tk, TeamDamageTaken: 82000,
                EnemyMissingPings: 2 + (i % 3), VisionScore: 24 + i,
                EarlyDeathsWithEnemyJungler: info.Pos == "JUNGLE" ? null : (seed == 5 ? 2 : 0),
                SoloKills: seed == 2 ? 2 : (i % 3 == 0 ? 1 : 0),
                Performance: win && k >= 7 ? "carry" : (!win ? "struggling" : "solid"),
                Mvp: win && i == 0 ? "MVP" : null,
                Win: win,
                PlayedAt: DateTimeOffset.UtcNow.AddHours(-i * 4 - 2).ToString("O"),
                GameEndedInSurrender: !win && seed == 5 ? true : (!win && i == 9)));
        }

        int surrenderSample = recents.Count(r => r.GameEndedInSurrender.HasValue);
        double? surrenderRate = surrenderSample > 0
            ? recents.Count(r => r.GameEndedInSurrender == true && !r.Win) / (double)surrenderSample
            : null;
        var masteries = new List<ChampionMasteryEntry>
        {
            new(info.ChampId, info.Champ, 18, 245_000 + seed * 12_000, FixtureMatchAnchor.AddDays(-1).ToUnixTimeMilliseconds(), "S+", 2),
            new(61, "发条魔灵", 11, 98_000 + seed * 5_000, FixtureMatchAnchor.AddDays(-4).ToUnixTimeMilliseconds(), "S", 1),
            new(103, "九尾妖狐", 9, 64_000 + seed * 3_000, FixtureMatchAnchor.AddDays(-9).ToUnixTimeMilliseconds(), "A+", 0)
        };

        double wr = info.W / (double)Math.Max(1, info.W + info.L);
        int recentWins = recents.Count(r => r.Win);
        double avgKda = recents.Average(r => (r.Kills + r.Assists) / (double)Math.Max(1, r.Deaths));
        double totalScore = 35.0 + Math.Round(recentWins / 10.0 * 450) / 10.0 + Math.Round(Math.Min(avgKda, 5.0) * 40) / 10.0;

        JunglePreference? jgPref = info.Pos == "JUNGLE"
            ? new JunglePreference(14, 9, 9 / 14.0, "tempo", "节奏带动型", "近 14 局均 3 级抓 6 次，偏好主动入侵", 3.6, 0.68, 6.2, 2.4, 2.1, 18.0,
                [new(info.ChampId, info.Champ, 8, 5, 0.625), new(64, "盲僧", 4, 3, 0.75)], 8)
            : null;

        return new PlayerProfile(
            puuid, puuid, info.Name, info.Tag, false, info.ChampId, info.Champ, 4560 + seed,
            180 + seed * 17, info.Pos,
            [new(info.Pos == "JUNGLE" ? 11 : 14), new(4)],
            info.Tier, info.Div, info.Lp, info.W, info.L,
            new RankQueueSummary("RANKED_SOLO_5x5", info.Tier, info.Div, info.Lp, info.W, info.L),
            new RankQueueSummary("RANKED_FLEX_SR", "EMERALD", "II", 45, 22, 18),
            recents,
            [new(info.ChampId, info.Champ, 32, 19, 19 / 32.0), new(61, "发条魔灵", 14, 8, 8 / 14.0), new(103, "九尾妖狐", 9, 5, 5 / 9.0)],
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
        "4.1.0",
        "LolDesktop v4.1.0 (演示预览)",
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
        var spells = normMode == "aram"
            ? new List<BuildSpellCombo> { new([32, 4], 4820, Math.Round(c.Wr + 0.01, 4), 0.61), new([14, 4], 2190, c.Wr, 0.28) }
            : normMode == "arena"
                ? new List<BuildSpellCombo> { new([2201, 2202], 3100, c.Wr, 0.88) }
                : new List<BuildSpellCombo> { new([14, 4], 7120, Math.Round(c.Wr + 0.009, 4), 0.64), new([12, 4], 3480, c.Wr, 0.31) };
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

    private static List<ItemSummary> BuildItems(int champId, int seed, bool fullBuild)
    {
        int[] pool = champId is 103 or 61 or 7 or 134 or 163 or 84
            ? [6655, 3020, 4645, 3089, 3135, 3157, 3364]
            : champId is 222 or 145
                ? [3031, 3006, 3085, 3036, 3072, 3026, 3363]
                : [6692, 3047, 3071, 6333, 3053, 3065, 3340];
        if (!fullBuild) pool = [..pool.Take(3)];
        return pool.Select((id, slot) => new ItemSummary(id, $"装备 {id}", RecordingItemImageUrlSafe(id), slot)).ToList();
    }

    private static string RecordingItemImageUrlSafe(int id) => FormatUtils.RecordingItemImageUrl(id);
}
