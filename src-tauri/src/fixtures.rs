use chrono::{Duration, Utc};
use lol_domain::{
    BanSummary, ChampionOverview, ConnectionState, ConnectionStatus, DashboardSnapshot, DataStatus,
    EncounterRecord, FinalBpRecord, ItemSummary, LiveLobby, LiveTeam, MatchParticipant,
    MatchSummary, PlayerProfile, RecentMatch, RuneSummary, ScoreBreakdown, SpellSummary,
};
use player_analysis::{PlayerEvidence, ScoreWeights, analyze_player, summarize_team};

const CHAMPIONS: &[(i32, &str, &str, &str)] = &[
    (266, "暗裔剑魔", "Aatrox", "TOP"),
    (64, "盲僧", "LeeSin", "JUNGLE"),
    (103, "九尾妖狐", "Ahri", "MIDDLE"),
    (222, "暴走萝莉", "Jinx", "BOTTOM"),
    (412, "魂锁典狱长", "Thresh", "UTILITY"),
    (164, "青钢影", "Camille", "TOP"),
    (76, "狂野女猎手", "Nidalee", "JUNGLE"),
    (7, "诡术妖姬", "Leblanc", "MIDDLE"),
    (145, "虚空之女", "Kaisa", "BOTTOM"),
    (111, "深海泰坦", "Nautilus", "UTILITY"),
];

const ALLY_NAMES: &[(&str, &str)] = &[
    ("松间照", "0721"),
    ("野区巡视员", "JG"),
    ("第七码头", "MID"),
    ("今晚不空大", "AD"),
    ("留灯给你", "SUP"),
];

const ENEMY_NAMES: &[(&str, &str)] = &[
    ("一剑霜寒", "TOP"),
    ("河道观察者", "233"),
    ("狐狸收藏家", "MID"),
    ("四件套启动", "ADC"),
    ("灯笼点一下", "SUP"),
];

pub fn live_lobby() -> LiveLobby {
    let ally = (0..5)
        .map(|index| fixture_player(index, true))
        .collect::<Vec<_>>();
    let enemy = (0..5)
        .map(|index| fixture_player(index, false))
        .collect::<Vec<_>>();
    LiveLobby {
        id: "fixture-ranked-20260816".to_string(),
        queue_id: 420,
        game_mode: "单双排 · 征召模式".to_string(),
        phase: "ChampSelect".to_string(),
        ally_summary: summarize_team("ally", &ally),
        enemy_summary: summarize_team("enemy", &enemy),
        layout_kind: "classic".to_string(),
        teams: vec![
            LiveTeam {
                id: "ally".to_string(),
                label: "我方阵容".to_string(),
                side: "ally".to_string(),
                players: ally.clone(),
                summary: Some(summarize_team("ally", &ally)),
            },
            LiveTeam {
                id: "enemy".to_string(),
                label: "敌方阵容".to_string(),
                side: "enemy".to_string(),
                players: enemy.clone(),
                summary: Some(summarize_team("enemy", &enemy)),
            },
        ],
        ally,
        enemy,
        generated_at: Utc::now(),
        recent_match: None,
        is_fixture: true,
    }
}

fn fixture_player(index: usize, ally: bool) -> PlayerProfile {
    let champion_index = if ally { index } else { index + 5 };
    let (champion_id, champion_name, _, role) = CHAMPIONS[champion_index];
    let names = if ally { ALLY_NAMES } else { ENEMY_NAMES };
    let (game_name, tag_line) = names[index];
    let tiers = [
        ("DIAMOND", "II", 67),
        ("EMERALD", "I", 82),
        ("DIAMOND", "III", 41),
        ("MASTER", "", 126),
        ("EMERALD", "II", 54),
    ];
    let tier_index = if ally { index } else { (index + 2) % 5 };
    let (rank_tier, rank_division, league_points) = tiers[tier_index];
    let recent_matches = matches_for(index, ally, champion_id, champion_name, role);
    let analysis = analyze_player(
        &PlayerEvidence {
            rank_tier,
            rank_division,
            assigned_position: role,
            current_champion_id: champion_id,
            recent_matches: &recent_matches,
        },
        &ScoreWeights::default(),
    );

    PlayerProfile {
        puuid: format!("fixture-{}-{index}", if ally { "ally" } else { "enemy" }),
        game_name: game_name.to_string(),
        tag_line: tag_line.to_string(),
        is_bot: false,
        champion_id,
        champion_name: champion_name.to_string(),
        profile_icon_id: 29 + index as i32,
        assigned_position: role.to_string(),
        rank_tier: rank_tier.to_string(),
        rank_division: rank_division.to_string(),
        league_points,
        wins: 62 + index as i32 * 7,
        losses: 49 + index as i32 * 5,
        solo_rank: Some(lol_domain::RankQueueSummary {
            queue_type: "RANKED_SOLO_5x5".to_string(),
            tier: rank_tier.to_string(),
            division: rank_division.to_string(),
            league_points,
            wins: 62 + index as i32 * 7,
            losses: 49 + index as i32 * 5,
        }),
        flex_rank: Some(lol_domain::RankQueueSummary {
            queue_type: "RANKED_FLEX_SR".to_string(),
            tier: if index % 2 == 0 { "GOLD" } else { "PLATINUM" }.to_string(),
            division: if index % 2 == 0 { "II" } else { "IV" }.to_string(),
            league_points: 31 + index as i32 * 6,
            wins: 38 + index as i32 * 4,
            losses: 34 + index as i32 * 3,
        }),
        recent_matches,
        top_champions: analysis.top_champions,
        score: analysis.score,
        tags: analysis.tags,
        jungle_preference: analysis.jungle_preference,
        encounter_count: if index == 2 { 3 } else { index as i64 % 2 },
        last_encountered_at: (index == 2).then(|| Utc::now() - Duration::days(12)),
        is_premade: match (ally, index) {
            (true, 3 | 4) | (false, 1 | 2) => Some(true),
            _ => Some(false),
        },
        premade_with: match (ally, index) {
            (true, 3) => vec![ALLY_NAMES[4].0.to_string()],
            (true, 4) => vec![ALLY_NAMES[3].0.to_string()],
            (false, 1) => vec![ENEMY_NAMES[2].0.to_string()],
            (false, 2) => vec![ENEMY_NAMES[1].0.to_string()],
            _ => vec![],
        },
        position_games: if index == 1 { 4 } else { 9 },
        position_win_rate: if index == 1 {
            0.5
        } else {
            0.6 + index as f64 * 0.01
        },
        current_champion_games: 63usize.saturating_sub(index * 5),
        current_champion_win_rate: 0.62 - index as f64 * 0.01,
        champion_pool_concentration: 0.48 + index as f64 * 0.07,
        data_complete: true,
        unavailable_sources: vec![],
        data_status: DataStatus::fixture(),
    }
}

fn matches_for(
    player_index: usize,
    ally: bool,
    current_champion_id: i32,
    current_champion_name: &str,
    role: &str,
) -> Vec<RecentMatch> {
    (0..10)
        .map(|match_index| {
            let hot_player = (ally && player_index == 3) || (!ally && player_index == 2);
            let slump_player = !ally && player_index == 4;
            let win = if hot_player {
                match_index < 7 || match_index == 9
            } else if slump_player {
                match_index == 2 || match_index == 7
            } else {
                !(match_index + player_index).is_multiple_of(3)
            };
            let champion_slot = if match_index < 5 {
                player_index
            } else {
                (player_index + match_index) % 5
            };
            let fallback = CHAMPIONS[champion_slot];
            let (champion_id, champion_name) = if match_index < 5 {
                (current_champion_id, current_champion_name)
            } else {
                (fallback.0, fallback.1)
            };
            let kills = if win { 7 + (match_index % 4) as u16 } else { 3 };
            let deaths = if win { 2 + (match_index % 3) as u16 } else { 7 };
            let assists = 5 + (player_index + match_index) as u16 % 9;
            let damage_share = 0.16 + (player_index as f64 * 0.018);
            let kill_participation =
                ((kills + assists) as f64 / (30 + player_index * 2) as f64).min(0.82);
            let performance = if damage_share >= 0.23
                && (kills + assists) as f64 / f64::from(deaths.max(1)) >= 3.5
            {
                "carry"
            } else if win && damage_share < 0.19 {
                "carried"
            } else if deaths >= 7 {
                "struggling"
            } else {
                "solid"
            };
            let position = if player_index == 1 && match_index > 5 {
                "MIDDLE"
            } else {
                role
            };
            let jungle = position == "JUNGLE";
            RecentMatch {
                game_id: 760_000 + (player_index * 100 + match_index) as i64,
                champion_id,
                champion_name: champion_name.to_string(),
                queue_name: if match_index == 8 {
                    "极地大乱斗"
                } else {
                    "单双排"
                }
                .to_string(),
                position: position.to_string(),
                kills,
                deaths,
                assists,
                duration_minutes: 24 + (match_index % 12) as u16,
                items: items_for(champion_name),
                summoner_spells: vec![
                    spell(4, "闪现", "SummonerFlash"),
                    if match_index % 2 == 0 {
                        spell(14, "点燃", "SummonerDot")
                    } else {
                        spell(TELEPORT, "传送", "SummonerTeleport")
                    },
                ],
                runes: vec![
                    rune(
                        8010,
                        "征服者",
                        "精密",
                        "Styles/Precision/Conqueror/Conqueror",
                    ),
                    rune(
                        8473,
                        "骸骨镀层",
                        "坚决",
                        "Styles/Resolve/BonePlating/BonePlating",
                    ),
                ],
                damage_dealt: 12_000 + (player_index * 1_400 + match_index * 430) as u32,
                damage_taken: 9_000 + (player_index * 1_100 + match_index * 300) as u32,
                heal: 1_800 + (player_index * 320 + match_index * 85) as u32,
                gold_earned: 10_800 + (player_index * 500 + match_index * 180) as u32,
                cs: 132 + (match_index * 9 + player_index * 4) as u16,
                damage_share,
                kill_participation,
                solo_kills: Some(u16::from(kills >= 7)),
                takedowns_first_x_minutes: jungle.then_some(1 + (match_index % 4) as u16),
                jungle_cs_before_10_minutes: jungle
                    .then_some(52.0 + (match_index % 4) as f64 * 3.0),
                allied_jungle_monster_kills: jungle.then_some(68.0 + match_index as f64 * 2.0),
                enemy_jungle_monster_kills: jungle.then_some(2.0 + (match_index % 5) as f64),
                dragon_takedowns: jungle.then_some((match_index % 3) as u16),
                baron_takedowns: jungle.then_some(u16::from(match_index % 4 == 0)),
                rift_herald_takedowns: jungle.then_some(u16::from(match_index % 3 == 0)),
                scuttle_crab_kills: jungle.then_some(1 + (match_index % 3) as u16),
                early_deaths_with_enemy_jungler: None,
                jungle_top_activity: None,
                jungle_mid_activity: None,
                jungle_bottom_activity: None,
                performance: performance.to_string(),
                mvp: (performance == "carry").then(|| if win { "MVP" } else { "SVP" }.to_string()),
                win,
                played_at: Utc::now() - Duration::hours((match_index * 9 + player_index) as i64),
            }
        })
        .collect()
}

pub fn match_history() -> Vec<MatchSummary> {
    let champion_names = [
        "九尾妖狐",
        "发条魔灵",
        "诡术妖姬",
        "岩雀",
        "九尾妖狐",
        "辛德拉",
        "九尾妖狐",
        "阿卡丽",
        "九尾妖狐",
        "发条魔灵",
    ];
    champion_names
        .iter()
        .enumerate()
        .map(|(index, champion_name)| {
            let win = !matches!(index, 2 | 5 | 6 | 9);
            let champion_id = match *champion_name {
                "九尾妖狐" => 103,
                "发条魔灵" => 61,
                "诡术妖姬" => 7,
                "岩雀" => 163,
                "辛德拉" => SYNDRA,
                "阿卡丽" => 84,
                _ => 103,
            };
            let kills = match index {
                0 => 9,
                1 => 4,
                2 => 7,
                _ => 6,
            };
            let deaths = match index {
                0 => 2,
                1 => 3,
                2 => 8,
                _ => 4,
            };
            let assists = match index {
                0 => 11,
                1 => 16,
                2 => 5,
                _ => 9,
            };
            MatchSummary {
                game_id: 880_210 + index as i64,
                champion_id,
                champion_name: (*champion_name).to_string(),
                position: if index % 3 == 0 { "MIDDLE" } else { "UTILITY" }.to_string(),
                queue_id: if index == 5 { 450 } else { 420 },
                queue_name: if index == 5 {
                    "极地大乱斗"
                } else {
                    "单双排"
                }
                .to_string(),
                result: if win { "胜利" } else { "失败" }.to_string(),
                kda: format!("{kills} / {deaths} / {assists}"),
                kills,
                deaths,
                assists,
                duration_minutes: 27 + (index * 3) as u16,
                items: items_for(champion_name),
                summoner_spells: vec![
                    spell(4, "闪现", "SummonerFlash"),
                    if index % 2 == 0 {
                        spell(14, "点燃", "SummonerDot")
                    } else {
                        spell(TELEPORT, "传送", "SummonerTeleport")
                    },
                ],
                runes: vec![
                    if index % 2 == 0 {
                        rune(
                            8112,
                            "电刑",
                            "主宰",
                            "Styles/Domination/Electrocute/Electrocute",
                        )
                    } else {
                        rune(
                            8230,
                            "相位猛冲",
                            "巫术",
                            "Styles/Sorcery/PhaseRush/PhaseRush",
                        )
                    },
                    rune(
                        8226,
                        "法力流系带",
                        "巫术",
                        "Styles/Sorcery/ManaflowBand/ManaflowBand",
                    ),
                ],
                damage_dealt: 18_400 + (index * 1_700) as u32,
                damage_taken: 10_800 + (index * 700) as u32,
                damage_taken_share: 0.18 + (index % 3) as f64 * 0.035,
                heal: 1_900 + (index * 260) as u32,
                gold_earned: 13_200 + (index * 260) as u32,
                cs: 182 + (index * 11) as u16,
                tower_damage: 1_200 + (index * 430) as u32,
                turret_kills: (index % 3) as u16,
                tower_leader: matches!(index, 0 | 4),
                damage_share: 0.22 + (index % 4) as f64 * 0.025,
                kill_participation: ((kills + assists) as f64 / (38 + index % 4) as f64).min(0.88),
                performance: if matches!(index, 0 | 4) {
                    "carry"
                } else if win && index == 1 {
                    "carried"
                } else if !win && deaths >= 7 {
                    "struggling"
                } else {
                    "solid"
                }
                .to_string(),
                mvp: if matches!(index, 0 | 4) {
                    Some("MVP".to_string())
                } else if index == 2 {
                    Some("SVP".to_string())
                } else {
                    None
                },
                team_kills: 38 + (index % 4) as u16,
                participants: match_participants(index, win),
                bans: vec![
                    "青钢影".to_string(),
                    "盲僧".to_string(),
                    "亚索".to_string(),
                    "阿卡丽".to_string(),
                    "锤石".to_string(),
                ],
                ban_details: fixture_bans(),
                played_at: Utc::now() - Duration::hours((index * 11 + 2) as i64),
                data_status: DataStatus::fixture(),
            }
        })
        .collect()
}

const TELEPORT: i32 = 12;
const SYNDRA: i32 = 134;

fn items_for(champion_name: &str) -> Vec<ItemSummary> {
    let names = match champion_name {
        "九尾妖狐" => [("卢登的伙伴", 6655), ("影焰", 4645), ("法师之靴", 3020)],
        "发条魔灵" => [
            ("大天使之杖", 3003),
            ("灭世者的死亡之帽", 3089),
            ("法师之靴", 3020),
        ],
        "诡术妖姬" => [("火箭腰带", 3152), ("暗影烈焰", 4645), ("法师之靴", 3020)],
        _ => [
            ("海克斯科技火箭包", 3152),
            ("中娅沙漏", 3157),
            ("明朗之靴", 3158),
        ],
    };
    names
        .into_iter()
        .map(|(name, id)| ItemSummary {
            id,
            name: name.to_string(),
            icon_url: format!("https://ddragon.leagueoflegends.com/cdn/16.16.1/img/item/{id}.png"),
        })
        .collect()
}

fn spells_for(index: usize) -> Vec<SpellSummary> {
    vec![
        spell(4, "闪现", "SummonerFlash"),
        if index % 2 == 0 {
            spell(12, "传送", "SummonerTeleport")
        } else {
            spell(14, "点燃", "SummonerDot")
        },
    ]
}

fn runes_for(index: usize) -> Vec<RuneSummary> {
    vec![
        rune(
            8005,
            "致命节奏",
            "主系",
            "Precision/PressTheAttack/PressTheAttack",
        ),
        rune(
            if index % 2 == 0 { 8347 } else { 8345 },
            "寻宝猎人",
            "副系",
            "Domination/TreasureHunter/TreasureHunter",
        ),
    ]
}

fn spell(id: i32, name: &str, alias: &str) -> SpellSummary {
    SpellSummary {
        id,
        name: name.to_string(),
        icon_url: format!("https://ddragon.leagueoflegends.com/cdn/16.16.1/img/spell/{alias}.png"),
    }
}

fn rune(id: i32, name: &str, style: &str, path: &str) -> RuneSummary {
    RuneSummary {
        id,
        name: name.to_string(),
        style: style.to_string(),
        icon_url: format!("https://ddragon.leagueoflegends.com/cdn/img/perk-images/{path}.png"),
    }
}

fn match_participants(index: usize, win: bool) -> Vec<MatchParticipant> {
    CHAMPIONS
        .iter()
        .enumerate()
        .map(
            |(slot, (champion_id, champion_name, _, role))| MatchParticipant {
                puuid: format!("match-{index}-player-{slot}"),
                game_name: if slot < 5 {
                    format!("我方玩家{}", slot + 1)
                } else {
                    format!("敌方玩家{}", slot - 4)
                },
                is_bot: false,
                champion_id: *champion_id,
                champion_name: (*champion_name).to_string(),
                side: if slot < 5 { "ally" } else { "enemy" }.to_string(),
                position: (*role).to_string(),
                kills: if slot == 2 {
                    9
                } else {
                    3 + ((slot + index) % 5) as u16
                },
                deaths: if slot == 2 {
                    2
                } else {
                    4 + ((slot + index) % 4) as u16
                },
                assists: 5 + ((slot * 2 + index) % 9) as u16,
                damage_dealt: 10_500 + (slot * 1_100 + index * 200) as u32,
                damage_taken: 8_500 + (slot * 900 + index * 150) as u32,
                gold_earned: 10_800 + (slot * 420 + index * 190) as u32,
                cs: 125 + (slot * 12 + index * 3) as u16,
                win: if slot < 5 { win } else { !win },
                items: items_for(champion_name),
                summoner_spells: spells_for(slot + index),
                runes: runes_for(slot + index),
                heal: 1_200 + (slot * 90 + index * 20) as u32,
                damage_share: 0.12 + (slot % 5) as f64 * 0.035,
                damage_taken_share: 0.12 + ((slot + 2) % 5) as f64 * 0.03,
                kill_participation: 0.28 + ((slot + index) % 5) as f64 * 0.08,
                tower_damage: 700 + (slot * 180 + index * 40) as u32,
                turret_kills: (slot % 3) as u16,
                wards_placed: (8 + slot * 2 + index) as u16,
                wards_killed: (2 + slot % 4) as u16,
                vision_score: (18 + slot * 4 + index) as u16,
                vision_wards_bought: (slot % 3) as u16,
                sight_wards_bought: (slot % 2) as u16,
            },
        )
        .collect()
}

fn fixture_bans() -> Vec<BanSummary> {
    [
        (164, "青钢影", "Camille"),
        (64, "盲僧", "LeeSin"),
        (157, "疾风剑豪", "Yasuo"),
        (84, "离群之刺", "Akali"),
        (412, "魂锁典狱长", "Thresh"),
    ]
    .into_iter()
    .enumerate()
    .map(|(index, (id, name, alias))| BanSummary {
        id,
        name: name.to_string(),
        icon_url: format!("/fixtures/champions/{alias}.png"),
        side: if index < 3 { "ally" } else { "enemy" }.to_string(),
        pick_turn: Some((index + 1) as u8),
        banned_by: None,
    })
    .collect()
}

pub fn champions() -> Vec<ChampionOverview> {
    CHAMPIONS
        .iter()
        .enumerate()
        .map(|(index, (id, name, alias, role))| ChampionOverview {
            id: *id,
            name: (*name).to_string(),
            alias: (*alias).to_string(),
            abilities: vec![
                "被动技能".to_string(),
                "技能 Q".to_string(),
                "技能 W".to_string(),
                "技能 E".to_string(),
                "技能 R".to_string(),
            ],
            roles: vec![role.to_string()],
            tier: if index < 3 {
                "S"
            } else if index < 7 {
                "A"
            } else {
                "B"
            }
            .to_string(),
            win_rate: 0.485 + (index % 6) as f64 * 0.009,
            pick_rate: 0.032 + (10 - index) as f64 * 0.004,
            ban_rate: 0.018 + index as f64 * 0.006,
            kda: 2.1 + index as f64 * 0.17,
            icon_url: format!("/fixtures/champions/{alias}.png"),
            base_source: "fixture".to_string(),
            stats_source: "fixture".to_string(),
            data_status: DataStatus::fixture(),
        })
        .collect()
}

pub fn encounters() -> Vec<EncounterRecord> {
    [
        ("第七码头", 103, "九尾妖狐", "ally", "胜利"),
        ("狐狸收藏家", 7, "诡术妖姬", "enemy", "失败"),
        ("灯笼点一下", 412, "魂锁典狱长", "enemy", "胜利"),
        ("一剑霜寒", 266, "暗裔剑魔", "ally", "胜利"),
    ]
    .iter()
    .enumerate()
    .map(
        |(index, (name, champion_id, champion, side, result))| EncounterRecord {
            game_id: 910_000 + index as i64,
            puuid: format!("encounter-{index}"),
            game_name: (*name).to_string(),
            champion_id: *champion_id,
            champion_name: (*champion).to_string(),
            side: (*side).to_string(),
            result: Some((*result).to_string()),
            encountered_at: Utc::now() - Duration::days((index * 4 + 1) as i64),
        },
    )
    .collect()
}

pub fn bp_history() -> Vec<FinalBpRecord> {
    (0..4)
        .map(|index| FinalBpRecord {
            id: format!("fixture-bp-{index}"),
            queue_id: 420,
            game_mode: "单双排".to_string(),
            ally_champion_ids: CHAMPIONS[..5].iter().map(|item| item.0).collect(),
            ally_champions: CHAMPIONS[..5]
                .iter()
                .map(|item| item.1.to_string())
                .collect(),
            enemy_champion_ids: CHAMPIONS[5..].iter().map(|item| item.0).collect(),
            enemy_champions: CHAMPIONS[5..]
                .iter()
                .map(|item| item.1.to_string())
                .collect(),
            ally_score: 78.4 - index as f64,
            enemy_score: 73.2 + index as f64,
            ai_summary: None,
            created_at: Utc::now() - Duration::days((index * 2) as i64),
        })
        .collect()
}

pub fn dashboard() -> DashboardSnapshot {
    DashboardSnapshot {
        connection: ConnectionState {
            status: ConnectionStatus::Disconnected,
            phase: Some("Fixture".to_string()),
            summoner_name: Some("测试召唤师".to_string()),
            game_name: Some("测试召唤师".to_string()),
            tag_line: Some("HN1".to_string()),
            summoner_level: Some(416),
            profile_icon_id: Some(3494),
            platform_id: Some("HN1".to_string()),
            region: Some("峡谷之巅 / HN1".to_string()),
            presence: "online".to_string(),
            solo_rank: Some(lol_domain::RankQueueSummary {
                queue_type: "RANKED_SOLO_5x5".to_string(),
                tier: "SILVER".to_string(),
                division: "IV".to_string(),
                league_points: 26,
                wins: 10,
                losses: 16,
            }),
            flex_rank: Some(lol_domain::RankQueueSummary {
                queue_type: "RANKED_FLEX_SR".to_string(),
                tier: "GOLD".to_string(),
                division: "II".to_string(),
                league_points: 43,
                wins: 193,
                losses: 169,
            }),
            queue_label: Some("单双排".to_string()),
            message: Some("正在使用内置测试数据".to_string()),
            checked_at: Utc::now(),
        },
        recent_matches: match_history().into_iter().take(5).collect(),
        recent_encounters: encounters().into_iter().take(3).collect(),
        patch: "26.16".to_string(),
        cached_champions: CHAMPIONS.len(),
    }
}

pub fn empty_score() -> ScoreBreakdown {
    ScoreBreakdown {
        total: 0.0,
        confidence: 0.0,
        components: vec![],
    }
}
