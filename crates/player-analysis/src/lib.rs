use lol_domain::{
    ChampionUsage, CompositionScore, JunglePreference, PlayerTag, RecentMatch, ScoreBreakdown,
    ScoreComponent, TeamSummary,
};
use serde::{Deserialize, Serialize};
use std::collections::HashMap;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ScoreWeights {
    pub rank: f64,
    pub recent: f64,
    pub kda: f64,
    pub position: f64,
    pub current_champion: f64,
    pub champion_pool: f64,
}

impl Default for ScoreWeights {
    fn default() -> Self {
        Self {
            rank: 30.0,
            recent: 25.0,
            kda: 15.0,
            position: 10.0,
            current_champion: 15.0,
            champion_pool: 5.0,
        }
    }
}

#[derive(Debug, Clone)]
pub struct PlayerEvidence<'a> {
    pub rank_tier: &'a str,
    pub rank_division: &'a str,
    pub assigned_position: &'a str,
    pub current_champion_id: i32,
    pub recent_matches: &'a [RecentMatch],
}

#[derive(Debug, Clone)]
pub struct PlayerAnalysis {
    pub score: ScoreBreakdown,
    pub tags: Vec<PlayerTag>,
    pub top_champions: Vec<ChampionUsage>,
    pub jungle_preference: Option<JunglePreference>,
}

pub fn analyze_player(evidence: &PlayerEvidence<'_>, weights: &ScoreWeights) -> PlayerAnalysis {
    let sample = evidence.recent_matches.len();
    let confidence = (sample as f64 / 20.0).clamp(0.15, 1.0);
    let wins = evidence
        .recent_matches
        .iter()
        .filter(|game| game.win)
        .count();
    let win_rate = ratio(wins, sample);
    let kda = average_kda(evidence.recent_matches);
    let role_games = evidence
        .recent_matches
        .iter()
        .filter(|game| {
            normalize_position(&game.position) == normalize_position(evidence.assigned_position)
        })
        .count();
    let role_rate = ratio(role_games, sample);
    let current_games = evidence
        .recent_matches
        .iter()
        .filter(|game| game.champion_id == evidence.current_champion_id)
        .count();
    let current_wins = evidence
        .recent_matches
        .iter()
        .filter(|game| game.champion_id == evidence.current_champion_id && game.win)
        .count();
    let current_rate = ratio(current_wins, current_games);
    let top_champions = top_champions(evidence.recent_matches);
    let pool_score = pool_depth_score(&top_champions);

    let rank_ratio = rank_ratio(evidence.rank_tier, evidence.rank_division);
    let recent_ratio =
        (win_rate * 0.75 + streak_signal(evidence.recent_matches) * 0.25).clamp(0.0, 1.0);
    let kda_ratio = (kda / 5.0).clamp(0.0, 1.0);
    let current_ratio = if current_games == 0 {
        0.45
    } else {
        ((current_games as f64 / 8.0).min(1.0) * 0.45 + current_rate * 0.55).clamp(0.0, 1.0)
    };

    let components = vec![
        component(
            "rank",
            "段位",
            rank_ratio,
            weights.rank,
            format!("{} {}", evidence.rank_tier, evidence.rank_division),
        ),
        component(
            "recent",
            "近期状态",
            recent_ratio,
            weights.recent,
            format!("最近{sample}场 {wins}胜"),
        ),
        component(
            "kda",
            "KDA",
            kda_ratio,
            weights.kda,
            format!("平均 KDA {kda:.2}"),
        ),
        component(
            "position",
            "位置熟练",
            role_rate,
            weights.position,
            format!("同位置 {role_games}/{sample} 场"),
        ),
        component(
            "currentChampion",
            "当前英雄",
            current_ratio,
            weights.current_champion,
            if current_games == 0 {
                "样本中未使用".to_string()
            } else {
                format!("{current_games} 场，胜率 {:.0}%", current_rate * 100.0)
            },
        ),
        component(
            "championPool",
            "英雄池",
            pool_score,
            weights.champion_pool,
            format!("样本覆盖 {} 个英雄", top_champions.len()),
        ),
    ];
    let total = components
        .iter()
        .map(|component| component.score)
        .sum::<f64>();
    let tags = build_tags(
        evidence.recent_matches,
        role_rate,
        current_games,
        current_rate,
        &top_champions,
    );
    let jungle_preference =
        build_jungle_preference(evidence.recent_matches, evidence.current_champion_id);

    PlayerAnalysis {
        score: ScoreBreakdown {
            total: round_one(total),
            confidence: round_one(confidence * 100.0),
            components,
        },
        tags,
        top_champions,
        jungle_preference,
    }
}

pub fn summarize_team(side: &str, players: &[lol_domain::PlayerProfile]) -> TeamSummary {
    if players.is_empty() {
        return TeamSummary {
            side: side.to_string(),
            score: 0.0,
            title: "暂无队伍数据".to_string(),
            focus_player_puuid: None,
            strengths: vec![],
            risks: vec!["等待玩家信息".to_string()],
            composition: CompositionScore::default(),
        };
    }

    let score = players.iter().map(|player| player.score.total).sum::<f64>() / players.len() as f64;
    let focus = players
        .iter()
        .min_by(|a, b| a.score.total.total_cmp(&b.score.total));
    let mut strengths = Vec::new();
    let mut risks = Vec::new();
    for player in players {
        for tag in &player.tags {
            let text = format!("{}：{}", player.champion_name, tag.label);
            match tag.tone.as_str() {
                "success" | "info" if strengths.len() < 3 => strengths.push(text),
                "warning" | "danger" if risks.len() < 3 => risks.push(text),
                _ => {}
            }
        }
    }
    if strengths.is_empty() {
        strengths.push("整体状态稳定".to_string());
    }
    if risks.is_empty() {
        risks.push("暂无明显风险".to_string());
    }

    TeamSummary {
        side: side.to_string(),
        score: round_one(score),
        title: if score >= 75.0 {
            "状态占优"
        } else if score < 55.0 {
            "需要关注"
        } else {
            "整体均衡"
        }
        .to_string(),
        focus_player_puuid: focus.map(|player| player.puuid.clone()),
        strengths,
        risks,
        composition: composition_score(players),
    }
}

fn component(
    key: &str,
    label: &str,
    ratio: f64,
    max_score: f64,
    evidence: String,
) -> ScoreComponent {
    ScoreComponent {
        key: key.to_string(),
        label: label.to_string(),
        score: round_one(ratio.clamp(0.0, 1.0) * max_score),
        max_score,
        evidence,
    }
}

fn rank_ratio(tier: &str, division: &str) -> f64 {
    let base: f64 = match tier.to_ascii_uppercase().as_str() {
        "CHALLENGER" => 1.0,
        "GRANDMASTER" => 0.96,
        "MASTER" => 0.92,
        "DIAMOND" => 0.82,
        "EMERALD" => 0.72,
        "PLATINUM" => 0.62,
        "GOLD" => 0.52,
        "SILVER" => 0.42,
        "BRONZE" => 0.32,
        "IRON" => 0.22,
        _ => 0.4,
    };
    let division_bonus: f64 = match division {
        "I" => 0.06,
        "II" => 0.04,
        "III" => 0.02,
        _ => 0.0,
    };
    (base + division_bonus).min(1.0)
}

fn average_kda(matches: &[RecentMatch]) -> f64 {
    if matches.is_empty() {
        return 0.0;
    }
    matches
        .iter()
        .map(|game| {
            (f64::from(game.kills) + f64::from(game.assists)) / f64::from(game.deaths.max(1))
        })
        .sum::<f64>()
        / matches.len() as f64
}

fn streak_signal(matches: &[RecentMatch]) -> f64 {
    let Some(first) = matches.first() else {
        return 0.5;
    };
    let streak = matches
        .iter()
        .take_while(|game| game.win == first.win)
        .count()
        .min(5) as f64
        / 5.0;
    if first.win {
        0.5 + streak * 0.5
    } else {
        0.5 - streak * 0.5
    }
}

fn top_champions(matches: &[RecentMatch]) -> Vec<ChampionUsage> {
    let mut grouped: HashMap<(i32, String), (usize, usize)> = HashMap::new();
    for game in matches {
        let entry = grouped
            .entry((game.champion_id, game.champion_name.clone()))
            .or_default();
        entry.0 += 1;
        entry.1 += usize::from(game.win);
    }
    let mut usages = grouped
        .into_iter()
        .map(
            |((champion_id, champion_name), (games, wins))| ChampionUsage {
                champion_id,
                champion_name,
                games,
                wins,
                win_rate: ratio(wins, games),
            },
        )
        .collect::<Vec<_>>();
    usages.sort_by(|a, b| {
        b.games
            .cmp(&a.games)
            .then_with(|| b.win_rate.total_cmp(&a.win_rate))
    });
    usages.truncate(3);
    usages
}

fn pool_depth_score(top: &[ChampionUsage]) -> f64 {
    match top {
        [] => 0.35,
        [one] if one.games >= 10 => 0.3,
        [_, _] => 0.65,
        _ => 0.9,
    }
}

fn build_tags(
    matches: &[RecentMatch],
    role_rate: f64,
    current_games: usize,
    current_rate: f64,
    top: &[ChampionUsage],
) -> Vec<PlayerTag> {
    let mut tags = Vec::new();
    let completed = matches
        .iter()
        .filter(|game| game.duration_minutes > 0)
        .collect::<Vec<_>>();
    let sample = completed.len();
    let wins = completed.iter().filter(|game| game.win).count();
    let recent_rate = ratio(wins, sample);

    let solo_samples = completed
        .iter()
        .filter_map(|game| game.solo_kills)
        .collect::<Vec<_>>();
    if solo_samples.len() >= 3 {
        let average = solo_samples
            .iter()
            .map(|value| f64::from(*value))
            .sum::<f64>()
            / solo_samples.len() as f64;
        if average >= 0.4 {
            tags.push(tag(
                "soloThreat",
                if average >= 0.8 {
                    "单杀威胁"
                } else {
                    "有单杀能力"
                },
                "danger",
                format!(
                    "{}场有精确数据，场均单杀 {:.1} 次",
                    solo_samples.len(),
                    average
                ),
            ));
        }
    }

    let gank_samples = completed
        .iter()
        .filter_map(|game| game.early_deaths_with_enemy_jungler)
        .collect::<Vec<_>>();
    if gank_samples.len() >= 2 {
        let average = gank_samples
            .iter()
            .map(|value| f64::from(*value))
            .sum::<f64>()
            / gank_samples.len() as f64;
        if average >= 0.5 {
            tags.push(tag(
                "easyGank",
                if average >= 1.0 {
                    "非常容易被抓"
                } else {
                    "容易被抓"
                },
                "danger",
                format!(
                    "{}场时间线中，15分钟前场均被敌方打野参与击杀 {:.1} 次",
                    gank_samples.len(),
                    average
                ),
            ));
        } else if average == 0.0 && gank_samples.len() >= 3 {
            tags.push(tag(
                "hardGank",
                "不易被抓",
                "success",
                format!(
                    "{}场时间线中，15分钟前未被敌方打野参与击杀",
                    gank_samples.len()
                ),
            ));
        }
    }

    if sample >= 5 {
        let average_deaths = completed
            .iter()
            .map(|game| f64::from(game.deaths))
            .sum::<f64>()
            / sample as f64;
        if average_deaths >= 6.0 {
            tags.push(tag(
                "highDeaths",
                "阵亡偏多",
                "warning",
                format!("最近{sample}场场均阵亡 {average_deaths:.1} 次"),
            ));
        } else if average_deaths <= 3.0 {
            tags.push(tag(
                "survivor",
                "生存稳健",
                "success",
                format!("最近{sample}场场均阵亡 {average_deaths:.1} 次"),
            ));
        }

        let average_kp = completed
            .iter()
            .map(|game| game.kill_participation)
            .sum::<f64>()
            / sample as f64;
        if average_kp >= 0.62 {
            tags.push(tag(
                "highParticipation",
                "参团积极",
                "success",
                format!("最近{sample}场平均参团率 {:.0}%", average_kp * 100.0),
            ));
        } else if average_kp > 0.0 && average_kp <= 0.4 {
            tags.push(tag(
                "lowParticipation",
                "参团偏低",
                "warning",
                format!("最近{sample}场平均参团率 {:.0}%", average_kp * 100.0),
            ));
        }

        let average_damage_share =
            completed.iter().map(|game| game.damage_share).sum::<f64>() / sample as f64;
        if average_damage_share >= 0.27 {
            tags.push(tag(
                "damageCore",
                "输出核心",
                "success",
                format!(
                    "最近{sample}场平均团队伤害占比 {:.0}%",
                    average_damage_share * 100.0
                ),
            ));
        }

        let average_cs_per_minute = completed
            .iter()
            .map(|game| f64::from(game.cs) / f64::from(game.duration_minutes.max(1)))
            .sum::<f64>()
            / sample as f64;
        if average_cs_per_minute >= 7.2 {
            tags.push(tag(
                "strongFarm",
                "发育能力强",
                "info",
                format!("最近{sample}场分均补刀 {average_cs_per_minute:.1}"),
            ));
        }
    }

    if recent_rate >= 0.65 && sample >= 8 {
        tags.push(tag(
            "hot",
            "状态火热",
            "success",
            format!("最近{sample}场胜率 {:.0}%", recent_rate * 100.0),
        ));
    } else if recent_rate <= 0.35 && sample >= 8 {
        tags.push(tag(
            "slump",
            "近期低迷",
            "danger",
            format!("最近{sample}场胜率 {:.0}%", recent_rate * 100.0),
        ));
    }
    if role_rate < 0.35 && sample >= 8 {
        tags.push(tag(
            "autofill",
            "可能补位",
            "warning",
            format!("同位置占比 {:.0}%", role_rate * 100.0),
        ));
    }
    if current_games >= 5 && current_rate >= 0.6 {
        tags.push(tag(
            "signature",
            "当前英雄熟练",
            "success",
            format!("{current_games}场胜率 {:.0}%", current_rate * 100.0),
        ));
    } else if current_games <= 1 && sample >= 8 {
        tags.push(tag(
            "recentChampionSample",
            "近10场较少使用当前英雄",
            "info",
            format!("近期仅 {current_games} 场，不代表账号总熟练度"),
        ));
    }
    if top
        .first()
        .is_some_and(|usage| usage.games * 2 >= sample.max(1))
    {
        tags.push(tag(
            "narrowPool",
            "英雄池集中",
            "info",
            "单一英雄占样本一半以上".to_string(),
        ));
    }
    tags.truncate(5);
    tags
}

fn build_jungle_preference(
    matches: &[RecentMatch],
    current_champion_id: i32,
) -> Option<JunglePreference> {
    let jungle = matches
        .iter()
        .filter(|game| game.duration_minutes > 0 && normalize_position(&game.position) == "jungle")
        .collect::<Vec<_>>();
    let sample_size = jungle.len();
    if sample_size == 0 {
        return None;
    }

    let wins = jungle.iter().filter(|game| game.win).count();
    let average_kda = jungle
        .iter()
        .map(|game| f64::from(game.kills + game.assists) / f64::from(game.deaths.max(1)))
        .sum::<f64>()
        / sample_size as f64;
    let average_kill_participation = jungle
        .iter()
        .map(|game| game.kill_participation)
        .sum::<f64>()
        / sample_size as f64;
    let average_cs_per_minute = jungle
        .iter()
        .map(|game| f64::from(game.cs) / f64::from(game.duration_minutes.max(1)))
        .sum::<f64>()
        / sample_size as f64;
    let average_early_takedowns = average_optional(
        jungle
            .iter()
            .filter_map(|game| game.takedowns_first_x_minutes.map(f64::from)),
    );
    let average_objective_takedowns = average_optional(jungle.iter().filter_map(|game| {
        let values = [
            game.dragon_takedowns,
            game.baron_takedowns,
            game.rift_herald_takedowns,
        ];
        values
            .iter()
            .any(Option::is_some)
            .then(|| values.into_iter().flatten().map(f64::from).sum::<f64>())
    }));
    let average_enemy_jungle_monsters = average_optional(
        jungle
            .iter()
            .filter_map(|game| game.enemy_jungle_monster_kills),
    );
    let activity_samples = jungle
        .iter()
        .filter_map(|game| {
            let values = [
                game.jungle_top_activity,
                game.jungle_mid_activity,
                game.jungle_bottom_activity,
            ];
            values
                .iter()
                .any(Option::is_some)
                .then(|| values.map(|value| value.unwrap_or_default()))
        })
        .collect::<Vec<_>>();
    let activity_total = activity_samples
        .iter()
        .flat_map(|values| values.iter())
        .sum::<f64>();
    let lane_rates = (activity_total > 0.0).then(|| {
        let sum = |index: usize| {
            activity_samples
                .iter()
                .map(|values| values[index])
                .sum::<f64>()
                / activity_total
        };
        [sum(0), sum(1), sum(2)]
    });
    let preferred_lane = lane_rates.map(|rates| {
        let index = rates
            .iter()
            .enumerate()
            .max_by(|left, right| left.1.total_cmp(right.1))
            .map(|(index, _)| index)
            .unwrap_or(1);
        ["上路", "中路", "下路"][index].to_string()
    });

    let (style, label) = if average_early_takedowns.is_some_and(|value| value >= 2.0)
        || average_kill_participation >= 0.62
    {
        ("tempo", "节奏带动型")
    } else if average_cs_per_minute >= 6.5 && average_kill_participation < 0.55 {
        ("farm", "发育控图型")
    } else {
        ("balanced", "均衡型")
    };
    let mut evidence = format!(
        "近{sample_size}场打野，参团 {:.0}%，分均补刀 {average_cs_per_minute:.1}",
        average_kill_participation * 100.0
    );
    if let Some(value) = average_early_takedowns {
        evidence.push_str(&format!("，前期场均参与击杀 {value:.1}"));
    }
    if let Some(value) = average_objective_takedowns {
        evidence.push_str(&format!("，场均资源参与 {value:.1}"));
    }
    if let Some(value) = average_enemy_jungle_monsters.filter(|value| *value >= 3.0) {
        evidence.push_str(&format!("，场均反野 {value:.1}"));
    }
    if let (Some(lane), Some(rates)) = (&preferred_lane, lane_rates) {
        let rate = match lane.as_str() {
            "上路" => rates[0],
            "下路" => rates[2],
            _ => rates[1],
        };
        evidence.push_str(&format!("，活动偏向{lane} {:.0}%", rate * 100.0));
    }

    let owned = jungle.into_iter().cloned().collect::<Vec<_>>();
    Some(JunglePreference {
        sample_size,
        wins,
        win_rate: ratio(wins, sample_size),
        style: style.to_string(),
        label: label.to_string(),
        evidence,
        average_kda: round_one(average_kda),
        average_kill_participation,
        average_cs_per_minute: round_one(average_cs_per_minute),
        average_early_takedowns: average_early_takedowns.map(round_one),
        average_objective_takedowns: average_objective_takedowns.map(round_one),
        average_enemy_jungle_monsters: average_enemy_jungle_monsters.map(round_one),
        preferred_lane,
        top_lane_rate: lane_rates.map(|rates| rates[0]),
        mid_lane_rate: lane_rates.map(|rates| rates[1]),
        bottom_lane_rate: lane_rates.map(|rates| rates[2]),
        main_champions: top_champions(&owned),
        current_champion_games: owned
            .iter()
            .filter(|game| game.champion_id == current_champion_id)
            .count(),
    })
}

fn average_optional(values: impl Iterator<Item = f64>) -> Option<f64> {
    let values = values.collect::<Vec<_>>();
    (!values.is_empty()).then(|| values.iter().sum::<f64>() / values.len() as f64)
}

fn tag(key: &str, label: &str, tone: &str, evidence: String) -> PlayerTag {
    PlayerTag {
        key: key.to_string(),
        label: label.to_string(),
        tone: tone.to_string(),
        evidence,
    }
}

fn composition_score(players: &[lol_domain::PlayerProfile]) -> CompositionScore {
    let base = (players.iter().map(|player| player.score.total).sum::<f64>() / players.len() as f64)
        .round()
        .clamp(35.0, 95.0) as u8;
    CompositionScore {
        early: base.saturating_add(3).min(100),
        mid: base.saturating_add(6).min(100),
        late: base.saturating_sub(2),
        teamfight: base.saturating_add(1).min(100),
    }
}

fn normalize_position(position: &str) -> &str {
    match position.to_ascii_lowercase().as_str() {
        "middle" | "mid" => "mid",
        "bottom" | "adc" => "bottom",
        "utility" | "support" => "support",
        "jungle" | "jug" => "jungle",
        "top" => "top",
        _ => "unknown",
    }
}

fn ratio(numerator: usize, denominator: usize) -> f64 {
    if denominator == 0 {
        0.0
    } else {
        numerator as f64 / denominator as f64
    }
}

fn round_one(value: f64) -> f64 {
    (value * 10.0).round() / 10.0
}

#[cfg(test)]
mod tests {
    use super::*;
    use chrono::{Duration, Utc};

    fn match_row(index: i64, win: bool, champion_id: i32, position: &str) -> RecentMatch {
        RecentMatch {
            game_id: 1000 + index,
            champion_id,
            champion_name: if champion_id == 103 {
                "阿狸"
            } else {
                "发条魔灵"
            }
            .to_string(),
            queue_name: "单双排".to_string(),
            position: position.to_string(),
            kills: if win { 8 } else { 3 },
            deaths: if win { 2 } else { 7 },
            assists: 9,
            duration_minutes: 28,
            items: vec![],
            summoner_spells: vec![],
            runes: vec![],
            damage_dealt: 18_000,
            damage_taken: 12_000,
            heal: 1_200,
            gold_earned: 12_000,
            cs: 180,
            damage_share: 0.24,
            kill_participation: 0.55,
            solo_kills: Some(if win { 1 } else { 0 }),
            takedowns_first_x_minutes: (position == "jungle").then_some(if win { 3 } else { 1 }),
            jungle_cs_before_10_minutes: (position == "jungle").then_some(58.0),
            allied_jungle_monster_kills: (position == "jungle").then_some(82.0),
            enemy_jungle_monster_kills: (position == "jungle").then_some(4.0),
            dragon_takedowns: (position == "jungle").then_some(2),
            baron_takedowns: (position == "jungle").then_some(1),
            rift_herald_takedowns: (position == "jungle").then_some(1),
            scuttle_crab_kills: (position == "jungle").then_some(2),
            early_deaths_with_enemy_jungler: (position != "jungle").then_some(0),
            jungle_top_activity: (position == "jungle").then_some(2.0),
            jungle_mid_activity: (position == "jungle").then_some(3.0),
            jungle_bottom_activity: (position == "jungle").then_some(5.0),
            performance: "solid".to_string(),
            mvp: None,
            win,
            played_at: Utc::now() - Duration::hours(index),
        }
    }

    #[test]
    fn strong_recent_form_produces_explainable_score() {
        let matches = (0..20)
            .map(|i| match_row(i, i < 15, 103, "middle"))
            .collect::<Vec<_>>();
        let result = analyze_player(
            &PlayerEvidence {
                rank_tier: "DIAMOND",
                rank_division: "II",
                assigned_position: "middle",
                current_champion_id: 103,
                recent_matches: &matches,
            },
            &ScoreWeights::default(),
        );
        assert!(result.score.total >= 75.0);
        assert_eq!(result.score.components.len(), 6);
        assert!(result.tags.iter().any(|tag| tag.key == "hot"));
        assert_eq!(result.top_champions[0].games, 20);
    }

    #[test]
    fn low_sample_reduces_confidence_without_forcing_zero_score() {
        let matches = vec![match_row(0, true, 103, "middle")];
        let result = analyze_player(
            &PlayerEvidence {
                rank_tier: "GOLD",
                rank_division: "IV",
                assigned_position: "middle",
                current_champion_id: 103,
                recent_matches: &matches,
            },
            &ScoreWeights::default(),
        );
        assert_eq!(result.score.confidence, 15.0);
        assert!(result.score.total > 0.0);
    }

    #[test]
    fn exact_challenge_metrics_produce_solo_and_jungle_signals() {
        let matches = (0..8)
            .map(|i| match_row(i, i < 5, 64, "jungle"))
            .collect::<Vec<_>>();
        let result = analyze_player(
            &PlayerEvidence {
                rank_tier: "EMERALD",
                rank_division: "II",
                assigned_position: "jungle",
                current_champion_id: 64,
                recent_matches: &matches,
            },
            &ScoreWeights::default(),
        );

        assert!(result.tags.iter().any(|tag| tag.key == "soloThreat"));
        let jungle = result.jungle_preference.expect("jungle preference");
        assert_eq!(jungle.sample_size, 8);
        assert_eq!(jungle.style, "tempo");
        assert_eq!(jungle.current_champion_games, 8);
        assert_eq!(jungle.average_early_takedowns, Some(2.3));
        assert_eq!(jungle.average_objective_takedowns, Some(4.0));
        assert_eq!(jungle.preferred_lane.as_deref(), Some("下路"));
        assert_eq!(jungle.bottom_lane_rate, Some(0.5));
    }

    #[test]
    fn exact_timeline_deaths_are_required_for_the_easy_gank_tag() {
        let mut matches = (0..5)
            .map(|i| match_row(i, false, 103, "middle"))
            .collect::<Vec<_>>();
        for (index, game) in matches.iter_mut().enumerate() {
            game.early_deaths_with_enemy_jungler = Some(u16::from(index < 3));
        }
        let result = analyze_player(
            &PlayerEvidence {
                rank_tier: "GOLD",
                rank_division: "II",
                assigned_position: "middle",
                current_champion_id: 103,
                recent_matches: &matches,
            },
            &ScoreWeights::default(),
        );

        let tag = result
            .tags
            .iter()
            .find(|tag| tag.key == "easyGank")
            .expect("easy gank tag");
        assert_eq!(tag.label, "容易被抓");
        assert!(tag.evidence.contains("15分钟前"));
    }
}
