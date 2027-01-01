use chrono::{DateTime, Utc};
use reqwest::Client;
use serde::{Deserialize, Serialize};
use std::{collections::HashMap, time::Duration};
use thiserror::Error;

const BASE_URL: &str = "https://lol-api-champion.op.gg/api/global/champions";
const USER_AGENT: &str =
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/126 Safari/537.36";

#[derive(Debug, Error)]
pub enum OpggError {
    #[error("request failed: {0}")]
    Request(#[from] reqwest::Error),
    #[error("response parse failed: {0}")]
    Parse(#[from] serde_json::Error),
    #[error("OP.GG returned no champion data")]
    Empty,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ChampionMeta {
    pub champion_id: i32,
    pub position: String,
    pub tier: i32,
    pub rank: i32,
    pub rank_prev_patch: i32,
    pub win_rate: f64,
    pub pick_rate: f64,
    pub ban_rate: f64,
    pub role_rate: f64,
    pub is_main_position: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LaneCounter {
    pub opponent_id: i32,
    pub position: String,
    pub subject_win_rate: f64,
    pub games: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OpggSnapshot {
    pub mode: String,
    pub tier: String,
    pub patch: String,
    pub fetched_at: DateTime<Utc>,
    pub champions: HashMap<i32, Vec<ChampionMeta>>,
    pub counters: HashMap<i32, Vec<LaneCounter>>,
}

#[derive(Debug, Deserialize)]
struct RawResponse {
    data: Vec<RawChampion>,
    meta: RawMeta,
}

#[derive(Debug, Deserialize)]
struct RawMeta {
    version: String,
}

#[derive(Debug, Deserialize)]
struct RawChampion {
    id: i32,
    average_stats: Option<RawStats>,
    positions: Option<Vec<RawPosition>>,
}

#[derive(Debug, Deserialize)]
struct RawStats {
    win_rate: Option<f64>,
    pick_rate: Option<f64>,
    ban_rate: Option<f64>,
    role_rate: Option<f64>,
    tier: Option<i32>,
    rank: Option<i32>,
    tier_data: Option<RawTierData>,
}

#[derive(Debug, Deserialize)]
struct RawTierData {
    tier: Option<i32>,
    rank: Option<i32>,
    rank_prev_patch: Option<i32>,
}

#[derive(Debug, Deserialize)]
struct RawPosition {
    name: String,
    stats: Option<RawStats>,
    counters: Option<Vec<RawCounter>>,
}

#[derive(Debug, Deserialize)]
struct RawCounter {
    champion_id: i32,
    play: i64,
    win: i64,
}

pub async fn fetch_ranked(tier: &str, timeout: Duration) -> Result<OpggSnapshot, OpggError> {
    let client = Client::builder()
        .user_agent(USER_AGENT)
        .timeout(timeout)
        .connect_timeout(Duration::from_secs(2))
        .pool_idle_timeout(Duration::from_secs(30))
        .build()?;
    let body = client
        .get(format!("{BASE_URL}/ranked?tier={tier}"))
        .send()
        .await?
        .error_for_status()?
        .text()
        .await?;
    parse_snapshot("ranked", tier, &body, Utc::now())
}

pub fn parse_snapshot(
    mode: &str,
    tier: &str,
    body: &str,
    fetched_at: DateTime<Utc>,
) -> Result<OpggSnapshot, OpggError> {
    let raw: RawResponse = serde_json::from_str(body)?;
    let mut champions = HashMap::new();
    let mut counters = HashMap::new();
    for champion in raw.data {
        match champion.positions {
            Some(positions) if !positions.is_empty() => {
                let main = positions
                    .iter()
                    .enumerate()
                    .max_by(|(_, left), (_, right)| {
                        let left = left
                            .stats
                            .as_ref()
                            .and_then(|stats| stats.role_rate)
                            .unwrap_or_default();
                        let right = right
                            .stats
                            .as_ref()
                            .and_then(|stats| stats.role_rate)
                            .unwrap_or_default();
                        left.total_cmp(&right)
                    })
                    .map(|(index, _)| index)
                    .unwrap_or_default();
                for (index, position) in positions.into_iter().enumerate() {
                    let Some(stats) = position.stats else {
                        continue;
                    };
                    let position_name = normalize_position(&position.name);
                    let tier_data = stats.tier_data.as_ref();
                    champions
                        .entry(champion.id)
                        .or_insert_with(Vec::new)
                        .push(ChampionMeta {
                            champion_id: champion.id,
                            position: position_name.clone(),
                            tier: tier_data
                                .and_then(|value| value.tier)
                                .or(stats.tier)
                                .unwrap_or_default(),
                            rank: tier_data
                                .and_then(|value| value.rank)
                                .or(stats.rank)
                                .unwrap_or_default(),
                            rank_prev_patch: tier_data
                                .and_then(|value| value.rank_prev_patch)
                                .unwrap_or_default(),
                            win_rate: stats.win_rate.unwrap_or_default(),
                            pick_rate: stats.pick_rate.unwrap_or_default(),
                            ban_rate: stats.ban_rate.unwrap_or_default(),
                            role_rate: stats.role_rate.unwrap_or_default(),
                            is_main_position: index == main,
                        });
                    for counter in position
                        .counters
                        .into_iter()
                        .flatten()
                        .filter(|item| item.play > 0)
                    {
                        counters
                            .entry(champion.id)
                            .or_insert_with(Vec::new)
                            .push(LaneCounter {
                                opponent_id: counter.champion_id,
                                position: position_name.clone(),
                                subject_win_rate: counter.win as f64 / counter.play as f64,
                                games: counter.play,
                            });
                    }
                }
            }
            _ => {
                let Some(stats) = champion.average_stats else {
                    continue;
                };
                champions
                    .entry(champion.id)
                    .or_insert_with(Vec::new)
                    .push(ChampionMeta {
                        champion_id: champion.id,
                        position: String::new(),
                        tier: stats.tier.unwrap_or_default(),
                        rank: stats.rank.unwrap_or_default(),
                        rank_prev_patch: stats
                            .tier_data
                            .and_then(|value| value.rank_prev_patch)
                            .unwrap_or_default(),
                        win_rate: stats.win_rate.unwrap_or_default(),
                        pick_rate: stats.pick_rate.unwrap_or_default(),
                        ban_rate: stats.ban_rate.unwrap_or_default(),
                        role_rate: 1.0,
                        is_main_position: true,
                    });
            }
        }
    }
    if champions.is_empty() {
        return Err(OpggError::Empty);
    }
    Ok(OpggSnapshot {
        mode: mode.to_string(),
        tier: tier.to_string(),
        patch: raw.meta.version,
        fetched_at,
        champions,
        counters,
    })
}

fn normalize_position(value: &str) -> String {
    match value {
        "MID" => "MIDDLE",
        "ADC" => "BOTTOM",
        "SUPPORT" => "UTILITY",
        other => other,
    }
    .to_string()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_ranked_champion_and_counter() {
        let body = r#"{"data":[{"id":103,"average_stats":null,"positions":[{"name":"MID","stats":{"win_rate":0.52,"pick_rate":0.08,"ban_rate":0.03,"role_rate":0.9,"tier":2,"rank":6,"tier_data":{"tier":2,"rank":6,"rank_prev_patch":9}},"counters":[{"champion_id":7,"play":100,"win":44}]}]}],"meta":{"version":"16.16"}}"#;
        let snapshot =
            parse_snapshot("ranked", "emerald_plus", body, Utc::now()).expect("snapshot");
        let ahri = &snapshot.champions[&103][0];
        assert_eq!(ahri.position, "MIDDLE");
        assert_eq!(ahri.rank_prev_patch, 9);
        assert_eq!(snapshot.counters[&103][0].opponent_id, 7);
    }
}
