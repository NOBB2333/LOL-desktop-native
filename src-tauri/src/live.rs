use crate::{
    config::{AppConfig, identity_path},
    fixtures,
};
use chrono::{DateTime, TimeZone, Utc};
use futures_util::future::join_all;
use lcu_client::{
    LcuClient, discover_local_process, discover_lockfile, discover_lockfile_candidates,
    discover_remote_process,
};
use lol_domain::{
    BanSummary, ChampionOverview, ConnectionState, ConnectionStatus, DataStatus, ItemSummary,
    LiveLobby, LiveTeam, MatchParticipant, MatchSummary, PlayerProfile, PlayerTag,
    RankQueueSummary, RuneSummary, SpellSummary,
};
use player_analysis::{PlayerEvidence, analyze_player, summarize_team};
use serde::Serialize;
use serde_json::Value;
use std::{
    collections::HashMap,
    path::PathBuf,
    sync::{
        LazyLock,
        atomic::{AtomicU64, Ordering},
    },
    time::{Duration, Instant},
};
use tokio::net::TcpStream;
use tokio::sync::{OnceCell, RwLock, Semaphore};

static ASSET_PATHS: LazyLock<OnceCell<HashMap<String, String>>> = LazyLock::new(OnceCell::new);

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AutomationAction {
    pub action_type: String,
    pub action_id: i64,
    pub champion_id: i32,
    pub executed: bool,
    pub reason: String,
}

/// 缓存的 LCU 客户端。
///
/// discover 会枚举本机进程或启动远程 SSH，高频调用没有必要且会增加系统开销。
/// 这里做两级优化：
/// 1. 30 秒 TTL：窗口期内直接复用上次成功建立的 client，不再重复 discover；
/// 2. 失败也缓存 30 秒：LCU 不在线时避免每个请求都去 spawn 一次 discover。
struct ClientCacheEntry {
    fingerprint: String,
    expires_at: Instant,
    client: Option<LcuClient>,
    error: Option<String>,
}

static CLIENT_CACHE: LazyLock<tokio::sync::Mutex<Option<ClientCacheEntry>>> =
    LazyLock::new(|| tokio::sync::Mutex::new(None));

// Keep the most recent champion-select roster available after the client enters the game.
// LCU removes the champion-select session at that point, but the roster is still useful for
// rendering the in-game quick-message templates and is refreshed on every lobby poll.
static LAST_CHAMP_SELECT_LOBBY: LazyLock<tokio::sync::RwLock<Option<LiveLobby>>> =
    LazyLock::new(|| tokio::sync::RwLock::new(None));
static LAST_ACTIVE_GAME_LOBBY: LazyLock<tokio::sync::RwLock<Option<LiveLobby>>> =
    LazyLock::new(|| tokio::sync::RwLock::new(None));
static LIVE_LOBBY_OWNER_PUUID: LazyLock<tokio::sync::RwLock<Option<String>>> =
    LazyLock::new(|| tokio::sync::RwLock::new(None));
static AUTOMATION_RUN_LOCK: LazyLock<tokio::sync::Mutex<()>> =
    LazyLock::new(|| tokio::sync::Mutex::new(()));
// A refresh can be triggered by several LCU events in the same tick.  Keep a
// monotonically increasing generation so a slower, older request never writes
// its stale roster back into the process cache after a newer pick arrived.
static LOBBY_REQUEST_SEQ: AtomicU64 = AtomicU64::new(0);
struct CachedPlayerProfile {
    profile: PlayerProfile,
    expires_at: Instant,
}

static PLAYER_PROFILE_CACHE: LazyLock<RwLock<HashMap<String, CachedPlayerProfile>>> =
    LazyLock::new(|| RwLock::new(HashMap::new()));

struct CachedMatchHistory {
    games: Vec<Value>,
    expires_at: Instant,
}

static MATCH_HISTORY_CACHE: LazyLock<RwLock<HashMap<String, CachedMatchHistory>>> =
    LazyLock::new(|| RwLock::new(HashMap::new()));
static LIVE_CLIENT_HTTP: LazyLock<reqwest::Client> = LazyLock::new(|| {
    reqwest::Client::builder()
        .danger_accept_invalid_certs(true)
        .no_proxy()
        .timeout(Duration::from_millis(900))
        .build()
        .expect("build Live Client Data HTTP client")
});
static SGP_HTTP: LazyLock<reqwest::Client> = LazyLock::new(|| {
    reqwest::Client::builder()
        .connect_timeout(Duration::from_secs(2))
        .timeout(Duration::from_secs(5))
        .build()
        .expect("build SGP HTTP client")
});

#[derive(Clone)]
struct SgpContext {
    platform_id: String,
    access_token: String,
}

const CLIENT_CACHE_TTL: Duration = Duration::from_secs(30);
const CLIENT_FAILURE_CACHE_TTL: Duration = Duration::from_secs(5);
// LCU 会按 PUUID 缓存首次请求的历史窗口；固定拉满窗口后再由本地分页，
// 避免其它路径先请求最近一局导致后续页面永远只能看到一条记录。
const MATCH_HISTORY_WINDOW_END: u16 = 49;
// 对局页每个玩家的战绩只需要支撑前 20 条 UI；非本人使用短窗口，接近 Seraphine
// 的请求体量，避免十人同时拉满 50 场把 LCU 拖慢。
const PLAYER_RECENT_MATCH_END: u16 = 19;
const PLAYER_RECENT_MATCH_LIMIT: usize = 20;
const SGP_MATCH_HISTORY_PAGE_SIZE: usize = 50;
const SGP_MATCH_HISTORY_SCAN_LIMIT: usize = 500;
const SGP_USER_AGENT: &str = "LeagueOfLegendsClient/15.0.0.0 (rcp-be-lol-match-history)";
const PLAYER_PROFILE_CACHE_TTL: Duration = Duration::from_secs(20);
const MATCH_HISTORY_CACHE_TTL: Duration = Duration::from_secs(60);
const LIVE_CLIENT_DATA_URL: &str = "https://127.0.0.1:2999/liveclientdata/allgamedata";

/// 连接指纹：配置里会影响连接结果的字段。任一变化都强制重新 discover。
fn connection_fingerprint(config: &AppConfig) -> String {
    let connection = &config.connection;
    match connection.kind.as_str() {
        "ssh" => format!(
            "ssh:{}:{}:{}",
            connection.ssh_target.trim(),
            connection.identity_file.trim(),
            connection.forwarded_port
        ),
        _ => "local".to_string(),
    }
}

pub async fn client(config: &AppConfig) -> anyhow::Result<LcuClient> {
    let fingerprint = connection_fingerprint(config);
    let now = Instant::now();
    let mut guard = CLIENT_CACHE.lock().await;
    if let Some(entry) = guard.as_ref() {
        if entry.fingerprint == fingerprint && now < entry.expires_at {
            if let Some(client) = &entry.client {
                return Ok(client.clone());
            }
            return Err(anyhow::anyhow!(
                entry
                    .error
                    .clone()
                    .unwrap_or_else(|| "LCU 尚未就绪，稍后自动重试".to_string())
            ));
        }
    }

    let result = build_client(config).await;
    let client = if result.is_ok() {
        result.as_ref().ok().cloned()
    } else {
        None
    };
    let error = result.as_ref().err().map(ToString::to_string);
    *guard = Some(ClientCacheEntry {
        fingerprint,
        expires_at: now
            + if client.is_some() {
                CLIENT_CACHE_TTL
            } else {
                CLIENT_FAILURE_CACHE_TTL
            },
        client,
        error,
    });
    result
}

async fn build_client(config: &AppConfig) -> anyhow::Result<LcuClient> {
    if config.connection.kind == "ssh" {
        if config.connection.ssh_target.trim().is_empty() {
            anyhow::bail!("SSH 目标尚未配置");
        }
        let identity = identity_path(&config.connection);
        let credentials =
            match discover_remote_process(&config.connection.ssh_target, identity.as_deref()).await
            {
                Ok(credentials) => credentials,
                Err(remote_error) => {
                    #[cfg(target_os = "windows")]
                    {
                        // Windows 安装包可能携带了另一台机器的 SSH 配置；本机有客户端时优先恢复本机发现。
                        let local = discover_local_process().await.map_err(|local_error| {
                            anyhow::anyhow!(
                            "SSH LCU 发现失败：{remote_error}；本机 LCU 发现也失败：{local_error}"
                        )
                        })?;
                        // 本机发现出的端口优先级最高，不能继续套用另一台机器的 forwardedPort。
                        return Ok(LcuClient::new(local)?);
                    }
                    #[cfg(not(target_os = "windows"))]
                    {
                        return Err(remote_error.into());
                    }
                }
            };
        if config.connection.forwarded_port > 0 {
            return Ok(LcuClient::new(
                credentials.with_port(config.connection.forwarded_port),
            )?);
        }
        for local_port in 29_999..=30_049 {
            let reachable = tokio::time::timeout(
                Duration::from_millis(180),
                TcpStream::connect(("127.0.0.1", local_port)),
            )
            .await
            .is_ok_and(|result| result.is_ok());
            if !reachable {
                continue;
            }
            let candidate = LcuClient::new(credentials.clone().with_port(local_port))?;
            if tokio::time::timeout(Duration::from_millis(700), candidate.gameflow_phase())
                .await
                .is_ok_and(|result| result.is_ok())
            {
                return Ok(candidate);
            }
        }
        anyhow::bail!("没有找到可用的 SSH LCU 转发端口（已探测 29999-30049）");
    }

    match discover_local_process().await {
        Ok(credentials) => Ok(LcuClient::new(credentials)?),
        Err(process_error) => {
            let paths = lockfile_paths();
            let candidates = discover_lockfile_candidates(&paths).await;
            let mut candidate_errors = Vec::new();
            for credentials in candidates {
                let candidate = LcuClient::new(credentials.clone())?;
                match tokio::time::timeout(Duration::from_millis(900), candidate.gameflow_phase())
                    .await
                {
                    Ok(Ok(phase)) if !phase.trim().is_empty() => return Ok(candidate),
                    Ok(Ok(_phase)) => {
                        candidate_errors.push(format!("端口 {} 返回空阶段", credentials.port))
                    }
                    Ok(Err(error)) => {
                        candidate_errors.push(format!("端口 {}：{error}", credentials.port))
                    }
                    Err(_) => candidate_errors.push(format!("端口 {} 连接超时", credentials.port)),
                }
            }
            let lockfile_error = discover_lockfile(&paths)
                .await
                .err()
                .map(|error| error.to_string())
                .unwrap_or_else(|| "没有可用的 lockfile".to_string());
            let checked_paths = paths
                .iter()
                .map(|path| path.display().to_string())
                .collect::<Vec<_>>()
                .join("、");
            anyhow::bail!(
                "LCU 本机自动发现失败。进程发现：{process_error}；锁文件发现：{lockfile_error}；候选验证：{}。已检查：{checked_paths}。请确认 League Client 已启动、与本程序运行在同一 Windows 用户下，并在设置中选择“Windows 本机”。",
                if candidate_errors.is_empty() {
                    "无".to_string()
                } else {
                    candidate_errors.join("；")
                }
            );
        }
    }
}

pub async fn connection_state(config: &AppConfig) -> ConnectionState {
    let checked_at = Utc::now();
    let client = match client(config).await {
        Ok(client) => client,
        Err(error) => {
            return ConnectionState {
                status: ConnectionStatus::Disconnected,
                phase: None,
                summoner_name: None,
                game_name: None,
                tag_line: None,
                summoner_level: None,
                profile_icon_id: None,
                platform_id: None,
                region: None,
                presence: "offline".to_string(),
                solo_rank: None,
                flex_rank: None,
                queue_label: None,
                message: Some(error.to_string()),
                checked_at,
            };
        }
    };
    let summoner =
        match tokio::time::timeout(Duration::from_millis(1200), client.current_summoner()).await {
            Ok(Ok(value)) => first_value(value),
            Ok(Err(error)) => return connection_error(checked_at, error.to_string()),
            Err(_) => return connection_error(checked_at, "LCU 当前账号接口超时".to_string()),
        };
    let phase =
        match tokio::time::timeout(Duration::from_millis(1200), client.gameflow_phase()).await {
            Ok(Ok(value)) => value,
            Ok(Err(error)) => return connection_error(checked_at, error.to_string()),
            Err(_) => return connection_error(checked_at, "LCU 游戏阶段接口超时".to_string()),
        };
    let summoner_puuid = summoner
        .get("puuid")
        .and_then(Value::as_str)
        .filter(|value| !value.trim().is_empty())
        .map(ToString::to_string);
    let platform_from_summoner = platform_id_from_value(&summoner);
    let (chat, ranked, lobby, history) = tokio::join!(
        async {
            tokio::time::timeout(
                Duration::from_millis(700),
                client.get::<Value>("/lol-chat/v1/me"),
            )
            .await
            .ok()
            .and_then(Result::ok)
            .unwrap_or_default()
        },
        async {
            tokio::time::timeout(
                Duration::from_millis(900),
                client.get::<Value>("/lol-ranked/v1/current-ranked-stats"),
            )
            .await
            .ok()
            .and_then(Result::ok)
            .unwrap_or_default()
        },
        async {
            if phase == "Lobby" {
                tokio::time::timeout(
                    Duration::from_millis(700),
                    client.get::<Value>("/lol-lobby/v2/lobby"),
                )
                .await
                .ok()
                .and_then(Result::ok)
                .unwrap_or_default()
            } else {
                Value::Null
            }
        },
        async {
            if platform_from_summoner.is_none() {
                if let Some(puuid) = summoner_puuid.as_deref() {
                    return tokio::time::timeout(
                        Duration::from_millis(900),
                        client.match_history(puuid, 0, 0),
                    )
                    .await
                    .ok()
                    .and_then(Result::ok)
                    .unwrap_or_default();
                }
            }
            Value::Null
        },
    );
    let custom_lobby = phase == "Lobby" && is_custom_lobby(&lobby);
    let presence = if custom_lobby {
        "customLobby".to_string()
    } else {
        presence_for(&phase, chat.get("availability").and_then(Value::as_str))
    };
    let ranks = ranked
        .get("queues")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    let platform_id = platform_from_summoner.or_else(|| platform_id_from_value(&ranked));
    let platform_id = platform_id.or_else(|| platform_id_from_value(&history));
    ConnectionState {
        status: ConnectionStatus::Connected,
        phase: Some(phase),
        summoner_name: summoner
            .get("gameName")
            .or_else(|| summoner.get("displayName"))
            .and_then(Value::as_str)
            .map(ToString::to_string),
        game_name: summoner
            .get("gameName")
            .and_then(Value::as_str)
            .map(ToString::to_string),
        tag_line: summoner
            .get("tagLine")
            .and_then(Value::as_str)
            .map(ToString::to_string),
        summoner_level: summoner
            .get("summonerLevel")
            .and_then(Value::as_u64)
            .map(|value| value as u32),
        profile_icon_id: summoner
            .get("profileIconId")
            .and_then(Value::as_i64)
            .map(|value| value as i32),
        platform_id: platform_id.clone(),
        // Keep the raw platform ID here; the frontend maps it to the Chinese
        // region name and exposes the complete server list in the tooltip.
        region: platform_id,
        presence,
        solo_rank: rank_for(&ranks, "RANKED_SOLO_5x5"),
        flex_rank: rank_for(&ranks, "RANKED_FLEX_SR"),
        queue_label: if custom_lobby {
            Some("自定义房间".to_string())
        } else {
            chat.pointer("/lol/gameQueueType")
                .and_then(Value::as_str)
                .filter(|value| !value.is_empty())
                .map(ToString::to_string)
        },
        message: Some("League Client 已连接".to_string()),
        checked_at,
    }
}

fn connection_error(checked_at: DateTime<Utc>, message: String) -> ConnectionState {
    ConnectionState {
        status: ConnectionStatus::Error,
        phase: None,
        summoner_name: None,
        game_name: None,
        tag_line: None,
        summoner_level: None,
        profile_icon_id: None,
        platform_id: None,
        region: None,
        presence: "unknown".to_string(),
        solo_rank: None,
        flex_rank: None,
        queue_label: None,
        message: Some(message),
        checked_at,
    }
}

fn presence_for(phase: &str, availability: Option<&str>) -> String {
    match phase {
        "WatchInProgress" | "Spectating" | "Watching" => "spectating",
        "ChampSelect" => "champSelect",
        "ReadyCheck" => "readyCheck",
        "InProgress" | "GameStart" => "inGame",
        "EndOfGame" | "PreEndOfGame" => "endOfGame",
        "Lobby" | "Matchmaking" => "inQueue",
        _ if availability == Some("away") => "away",
        _ if availability == Some("chat") => "online",
        _ => "unknown",
    }
    .to_string()
}

fn is_spectator_phase(phase: &str) -> bool {
    matches!(phase, "WatchInProgress" | "Spectating" | "Watching")
}

fn is_custom_lobby(lobby: &Value) -> bool {
    let game_config = lobby.get("gameConfig").unwrap_or(lobby);
    game_config
        .get("isCustomGame")
        .or_else(|| game_config.get("isCustom"))
        .or_else(|| lobby.get("isCustomGame"))
        .and_then(Value::as_bool)
        .unwrap_or(false)
        || ["customLobbyName", "lobbyName", "customGameName"]
            .iter()
            .any(|key| {
                game_config
                    .get(*key)
                    .and_then(Value::as_str)
                    .is_some_and(|name| !name.trim().is_empty())
            })
        || game_config
            .get("queueId")
            .or_else(|| lobby.get("queueId"))
            .and_then(value_as_i64)
            .is_some_and(|queue_id| queue_id == 0)
        || game_config
            .get("gameMode")
            .and_then(Value::as_str)
            .is_some_and(|mode| is_custom_mode_label(mode))
        || game_config
            .get("queueId")
            .or_else(|| lobby.get("queueId"))
            .and_then(value_as_i64)
            .is_some_and(|queue_id| is_custom_queue_id(queue_id))
        || game_config
            .get("customTeam100")
            .or_else(|| game_config.get("team100"))
            .and_then(value_array_like)
            .is_some_and(|members| members.iter().any(is_bot_value))
        || game_config
            .get("customTeam200")
            .or_else(|| game_config.get("team200"))
            .and_then(value_array_like)
            .is_some_and(|members| members.iter().any(is_bot_value))
}

fn value_as_i64(value: &Value) -> Option<i64> {
    value
        .as_i64()
        .or_else(|| value.as_str().and_then(|text| text.parse::<i64>().ok()))
}

/// Extract the concrete Tencent platform ID (for example `HN1` or `TJ100`)
/// from LCU payloads. The current-summoner endpoint often omits it, while the
/// match-history wrapper exposes it at the top level; a shallow recursive walk
/// keeps this compatible with both response shapes without guessing a region.
fn platform_id_from_value(value: &Value) -> Option<String> {
    fn visit(value: &Value) -> Option<String> {
        if let Some(object) = value.as_object() {
            for key in ["platformId", "platformID", "platform_id"] {
                if let Some(id) = object
                    .get(key)
                    .and_then(Value::as_str)
                    .map(str::trim)
                    .filter(|id| !id.is_empty())
                {
                    return Some(id.to_string());
                }
            }
            for child in object.values() {
                if let Some(id) = visit(child) {
                    return Some(id);
                }
            }
        } else if let Some(values) = value.as_array() {
            for child in values {
                if let Some(id) = visit(child) {
                    return Some(id);
                }
            }
        }
        None
    }
    visit(value)
}

fn rank_for(values: &[Value], queue_type: &str) -> Option<RankQueueSummary> {
    let value = values
        .iter()
        .find(|value| value.get("queueType").and_then(Value::as_str) == Some(queue_type))?;
    let tier = value
        .get("tier")
        .and_then(Value::as_str)
        .unwrap_or_default();
    if tier.is_empty() {
        return None;
    }
    Some(RankQueueSummary {
        queue_type: queue_type.to_string(),
        tier: tier.to_string(),
        division: value
            .get("division")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string(),
        league_points: value
            .get("leaguePoints")
            .and_then(Value::as_i64)
            .unwrap_or_default() as i32,
        wins: value
            .get("wins")
            .and_then(Value::as_i64)
            .unwrap_or_default() as i32,
        losses: value
            .get("losses")
            .and_then(Value::as_i64)
            .unwrap_or_default() as i32,
    })
}

fn player_rank_for(stats: &Value, queue_type: &str) -> Option<RankQueueSummary> {
    let value = stats
        .get("queueMap")
        .and_then(|queue_map| queue_map.get(queue_type))
        .or_else(|| {
            stats
                .as_array()?
                .iter()
                .find(|entry| entry.get("queueType").and_then(Value::as_str) == Some(queue_type))
        })
        .or_else(|| {
            (stats.get("queueType").and_then(Value::as_str) == Some(queue_type)).then_some(stats)
        })?;
    let tier = value
        .get("tier")
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|tier| {
            !tier.is_empty()
                && !tier.eq_ignore_ascii_case("UNRANKED")
                && !tier.eq_ignore_ascii_case("NA")
        })?;
    Some(RankQueueSummary {
        queue_type: queue_type.to_string(),
        tier: tier.to_string(),
        division: value
            .get("division")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string(),
        league_points: value
            .get("leaguePoints")
            .and_then(Value::as_i64)
            .unwrap_or_default() as i32,
        wins: value
            .get("wins")
            .and_then(Value::as_i64)
            .unwrap_or_default() as i32,
        losses: value
            .get("losses")
            .and_then(Value::as_i64)
            .unwrap_or_default() as i32,
    })
}

pub async fn champion_catalog(config: &AppConfig) -> anyhow::Result<Vec<ChampionOverview>> {
    let values: Vec<Value> = client(config)
        .await?
        .get("/lol-game-data/assets/v1/champion-summary.json")
        .await?;
    Ok(values
        .into_iter()
        .filter_map(|value| {
            let id = value.get("id")?.as_i64()? as i32;
            if !is_standard_champion_id(id) {
                return None;
            }
            let name = value.get("name").and_then(Value::as_str)?.to_string();
            let alias = value
                .get("alias")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string();
            let roles = value
                .get("roles")
                .and_then(Value::as_array)
                .into_iter()
                .flatten()
                .filter_map(Value::as_str)
                .map(|role| match role {
                    "fighter" => "战士",
                    "assassin" => "刺客",
                    "mage" => "法师",
                    "marksman" => "射手",
                    "support" => "辅助",
                    "tank" => "坦克",
                    _ => role,
                })
                .map(ToString::to_string)
                .collect();
            Some(ChampionOverview {
                id,
                name,
                alias,
                abilities: Vec::new(),
                roles,
                tier: "-".to_string(),
                win_rate: 0.0,
                pick_rate: 0.0,
                ban_rate: 0.0,
                kda: 0.0,
                icon_url: format!("lcu://champion/{id}"),
                base_source: "lcu".to_string(),
                stats_source: "unavailable".to_string(),
                data_status: DataStatus::lcu(),
            })
        })
        .collect())
}

async fn queue_catalog(config: &AppConfig) -> anyhow::Result<HashMap<i64, String>> {
    let values: Vec<Value> = client(config)
        .await?
        .get("/lol-game-data/assets/v1/queues.json")
        .await?;
    Ok(values
        .into_iter()
        .filter_map(|value| {
            let id = value.get("id")?.as_i64()?;
            let catalog_name = ["name", "shortName", "description"]
                .into_iter()
                .filter_map(|key| value.get(key).and_then(Value::as_str))
                .map(str::trim)
                .find(|name| !name.is_empty());
            let name = known_queue_name(id)
                .map(ToString::to_string)
                .or_else(|| catalog_name.map(ToString::to_string))?;
            Some((id, name))
        })
        .collect())
}

fn is_standard_champion_id(id: i32) -> bool {
    id > 0 && id < 10_000
}

fn history_games(history: &Value) -> Vec<Value> {
    history
        .pointer("/games/games")
        .or_else(|| history.get("games"))
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default()
}

fn normalize_sgp_platform_id(platform_id: &str) -> Option<String> {
    let platform_id = platform_id.trim().to_ascii_uppercase();
    let platform_id = platform_id.strip_prefix("TENCENT_").unwrap_or(&platform_id);
    (!platform_id.is_empty()).then(|| platform_id.to_string())
}

fn sgp_host(platform_id: &str) -> Option<&'static str> {
    match normalize_sgp_platform_id(platform_id)?.as_str() {
        "HN1" => Some("hn1-k8s-sgp.lol.qq.com:21019"),
        "HN10" => Some("hn10-k8s-sgp.lol.qq.com:21019"),
        "NJ100" => Some("nj100-sgp.lol.qq.com:21019"),
        "GZ100" => Some("gz100-sgp.lol.qq.com:21019"),
        "CQ100" => Some("cq100-sgp.lol.qq.com:21019"),
        "TJ100" => Some("tj100-sgp.lol.qq.com:21019"),
        "TJ101" => Some("tj101-sgp.lol.qq.com:21019"),
        "BGP2" => Some("bgp2-k8s-sgp.lol.qq.com:21019"),
        _ => None,
    }
}

fn sgp_history_games(history: &Value) -> Vec<Value> {
    history
        .get("games")
        .and_then(Value::as_array)
        .into_iter()
        .flatten()
        .filter_map(|entry| match entry.get("json") {
            Some(Value::String(json)) => serde_json::from_str(json).ok(),
            Some(game) if game.is_object() => Some(game.clone()),
            _ if entry.is_object() => Some(entry.clone()),
            _ => None,
        })
        .collect()
}

async fn sgp_context(client: &LcuClient, current: Option<&Value>) -> Option<SgpContext> {
    let current = current?;
    let current_puuid = current
        .get("puuid")
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .map(ToString::to_string);
    let platform_hint = platform_id_from_value(current);
    let platform_lookup = async {
        if platform_hint.is_some() {
            return platform_hint;
        }
        let puuid = current_puuid.as_deref()?;
        let history = tokio::time::timeout(
            Duration::from_millis(900),
            client.match_history(puuid, 0, 0),
        )
        .await
        .ok()?
        .ok()?;
        platform_id_from_value(&history)
    };
    let token_lookup = async {
        tokio::time::timeout(
            Duration::from_millis(900),
            client.get::<Value>("/entitlements/v1/token"),
        )
        .await
        .ok()?
        .ok()?
        .get("accessToken")
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .map(ToString::to_string)
    };
    let (platform_id, access_token) = tokio::join!(platform_lookup, token_lookup);
    let platform_id = normalize_sgp_platform_id(platform_id?.as_str())?;
    sgp_host(&platform_id)?;
    Some(SgpContext {
        platform_id,
        access_token: access_token?,
    })
}

async fn sgp_match_history_page(
    context: &SgpContext,
    puuid: &str,
    start: usize,
    count: usize,
) -> anyhow::Result<Vec<Value>> {
    let host = sgp_host(&context.platform_id)
        .ok_or_else(|| anyhow::anyhow!("不支持的 SGP 大区：{}", context.platform_id))?;
    let url = format!(
        "https://{host}/match-history-query/v1/products/lol/player/{puuid}/SUMMARY?startIndex={start}&count={count}"
    );
    let response = SGP_HTTP
        .get(url)
        .bearer_auth(&context.access_token)
        .header(reqwest::header::USER_AGENT, SGP_USER_AGENT)
        .send()
        .await?;
    let status = response.status();
    let body = response.text().await?;
    if !status.is_success() {
        let snippet = body.chars().take(200).collect::<String>();
        anyhow::bail!("SGP 返回 {status}：{snippet}");
    }
    let history = serde_json::from_str::<Value>(&body)?;
    Ok(sgp_history_games(&history))
}

async fn sgp_match_history_games_until(
    context: &SgpContext,
    puuid: &str,
    queue_names: &HashMap<i64, String>,
    hide_unfinished: bool,
    required_visible: usize,
) -> anyhow::Result<Vec<Value>> {
    let cache_key = format!("sgp:{}:{puuid}:{hide_unfinished}", context.platform_id);
    let now = Instant::now();
    let mut games = MATCH_HISTORY_CACHE
        .read()
        .await
        .get(&cache_key)
        .and_then(|entry| (now < entry.expires_at).then(|| entry.games.clone()))
        .unwrap_or_default();
    let required_visible = required_visible.max(1);

    loop {
        let visible_count = games
            .iter()
            .filter(|game| !hide_unfinished || !is_hidden_history_game(game, queue_names))
            .count();
        if visible_count >= required_visible || games.len() >= SGP_MATCH_HISTORY_SCAN_LIMIT {
            break;
        }

        let start = games.len();
        let count =
            SGP_MATCH_HISTORY_PAGE_SIZE.min(SGP_MATCH_HISTORY_SCAN_LIMIT.saturating_sub(start));
        if count == 0 {
            break;
        }
        let page = match sgp_match_history_page(context, puuid, start, count).await {
            Ok(page) => page,
            Err(error) if !games.is_empty() => {
                tracing::debug!(%error, %puuid, "later SGP history page unavailable; using partial online history");
                break;
            }
            Err(error) => return Err(error),
        };
        let page_len = page.len();
        games.extend(page);
        if page_len < count {
            break;
        }
    }

    let mut cache = MATCH_HISTORY_CACHE.write().await;
    cache.retain(|_, entry| now < entry.expires_at);
    cache.insert(
        cache_key,
        CachedMatchHistory {
            games: games.clone(),
            expires_at: now + MATCH_HISTORY_CACHE_TTL,
        },
    );
    Ok(games)
}

async fn sgp_recent_match_games(
    context: &SgpContext,
    puuid: &str,
    queue_names: &HashMap<i64, String>,
    hide_unfinished: bool,
) -> anyhow::Result<Vec<Value>> {
    sgp_match_history_games_until(
        context,
        puuid,
        queue_names,
        hide_unfinished,
        PLAYER_RECENT_MATCH_LIMIT,
    )
    .await
}

async fn live_recent_match_games(
    client: &LcuClient,
    sgp: Option<&SgpContext>,
    puuid: &str,
    history_end: u16,
    queue_names: &HashMap<i64, String>,
    hide_unfinished: bool,
) -> anyhow::Result<Vec<Value>> {
    if let Some(context) = sgp {
        // Keep the local LCU response as a concurrent fallback. SGP remains
        // authoritative, while a slow/expired gateway token no longer makes
        // the full lobby wait for an additional sequential timeout.
        let (sgp_result, lcu_result) = tokio::join!(
            tokio::time::timeout(
                Duration::from_millis(4500),
                sgp_recent_match_games(context, puuid, queue_names, hide_unfinished),
            ),
            tokio::time::timeout(
                Duration::from_millis(1800),
                match_history_games(client, puuid, history_end, hide_unfinished),
            ),
        );
        match sgp_result {
            Ok(Ok(games)) => return Ok(games),
            Ok(Err(error)) => {
                tracing::debug!(%error, %puuid, "SGP history unavailable; falling back to LCU")
            }
            Err(_) => tracing::debug!(%puuid, "SGP history timed out; falling back to LCU"),
        }
        return match lcu_result {
            Ok(result) => result,
            Err(_) => anyhow::bail!("LCU 玩家战绩请求超时"),
        };
    }
    match tokio::time::timeout(
        Duration::from_millis(1800),
        match_history_games(client, puuid, history_end, hide_unfinished),
    )
    .await
    {
        Ok(result) => result,
        Err(_) => anyhow::bail!("LCU 玩家战绩请求超时"),
    }
}

async fn match_history_games(
    client: &LcuClient,
    puuid: &str,
    end: u16,
    hide_unfinished: bool,
) -> anyhow::Result<Vec<Value>> {
    let cache_key = format!("{puuid}:{end}:{hide_unfinished}");
    let now = Instant::now();
    if let Some(entry) = MATCH_HISTORY_CACHE.read().await.get(&cache_key) {
        if now < entry.expires_at {
            return Ok(entry.games.clone());
        }
    }

    let history = client.match_history(puuid, 0, end).await?;
    let games = history_games(&history);
    let mut cache = MATCH_HISTORY_CACHE.write().await;
    cache.retain(|_, entry| now < entry.expires_at);
    cache.insert(
        cache_key,
        CachedMatchHistory {
            games: games.clone(),
            expires_at: now + MATCH_HISTORY_CACHE_TTL,
        },
    );
    Ok(games)
}

fn history_page_candidates(
    games: Vec<Value>,
    queue_names: &HashMap<i64, String>,
    hide_unfinished: bool,
    page_start: usize,
    candidate_limit: usize,
) -> Vec<Value> {
    games
        .into_iter()
        .filter(|game| !hide_unfinished || !is_hidden_history_game(game, queue_names))
        .skip(page_start)
        .take(candidate_limit)
        .collect()
}

async fn main_history_games(
    client: &LcuClient,
    current: &Value,
    puuid: &str,
    hide_unfinished: bool,
    required_visible: usize,
) -> anyhow::Result<(Vec<Value>, bool)> {
    // SGP game payloads carry queue IDs and mode labels, so the bounded scan
    // can identify custom/training records without waiting for the optional
    // queue catalog. The complete catalog is still used for final pagination.
    let queue_names = HashMap::new();
    let (sgp_result, lcu_result) = tokio::join!(
        tokio::time::timeout(Duration::from_millis(4500), async {
            let context = sgp_context(client, Some(current))
                .await
                .ok_or_else(|| anyhow::anyhow!("当前大区没有可用的 SGP 上下文"))?;
            sgp_match_history_games_until(
                &context,
                puuid,
                &queue_names,
                hide_unfinished,
                required_visible,
            )
            .await
        }),
        tokio::time::timeout(
            Duration::from_millis(2200),
            match_history_games(client, puuid, MATCH_HISTORY_WINDOW_END, hide_unfinished,),
        ),
    );
    match sgp_result {
        Ok(Ok(games)) => Ok((games, true)),
        Ok(Err(error)) => {
            tracing::debug!(%error, %puuid, "SGP main history unavailable; falling back to LCU");
            match lcu_result {
                Ok(result) => result.map(|games| (games, false)),
                Err(_) => anyhow::bail!("LCU 主战绩请求超时"),
            }
        }
        Err(_) => {
            tracing::debug!(%puuid, "SGP main history timed out; falling back to LCU");
            match lcu_result {
                Ok(result) => result.map(|games| (games, false)),
                Err(_) => anyhow::bail!("LCU 主战绩请求超时"),
            }
        }
    }
}

pub async fn match_history(
    config: &AppConfig,
    summoner_name: Option<&str>,
    page: u32,
    page_size: u32,
) -> anyhow::Result<(String, Vec<MatchSummary>)> {
    let lcu = client(config).await?;
    let current = first_value(lcu.current_summoner().await?);
    let summoner = match summoner_name.map(str::trim).filter(|name| !name.is_empty()) {
        Some(name) => {
            if !name.contains('#') {
                anyhow::bail!("查询其他玩家时请输入完整 Riot ID，格式为 名称#标签");
            }
            lcu.summoner_by_name(name).await?
        }
        None => current.clone(),
    };
    let summoner = first_value(summoner);
    let puuid = summoner
        .get("puuid")
        .and_then(Value::as_str)
        .filter(|value| !value.is_empty())
        .ok_or_else(|| anyhow::anyhow!("当前召唤师没有 PUUID"))?
        .to_string();
    let page_size = page_size.clamp(1, 50);
    let page_start = (page as usize).saturating_mul(page_size as usize);
    // Leave a small reserve for malformed summaries. SGP normally carries all
    // ten flat participants, while the LCU fallback may still need detail data.
    let candidate_limit = if page_size <= 1 {
        3
    } else {
        (page_size as usize).saturating_mul(2).max(20)
    };
    let required_visible = page_start.saturating_add(candidate_limit);

    // When filtering is enabled, custom, training and prematurely terminated
    // games are removed before pagination so every page is filled from eligible
    // online records. Keep the setting effective for users who want raw history.
    let hide_unfinished = config.providers.hide_unfinished_matches;
    let (champion_result, queue_result, history_result) = tokio::join!(
        tokio::time::timeout(Duration::from_secs(3), champion_catalog(config)),
        tokio::time::timeout(Duration::from_secs(2), queue_catalog(config)),
        main_history_games(&lcu, &current, &puuid, hide_unfinished, required_visible,),
    );
    let champion_names = champion_result
        .ok()
        .and_then(Result::ok)
        .unwrap_or_default()
        .into_iter()
        .map(|champion| (champion.id, champion.name))
        .collect::<HashMap<_, _>>();
    let queue_names = queue_result.ok().and_then(Result::ok).unwrap_or_default();
    let (games, from_sgp) = history_result?;

    // 历史摘要通常只保证当前玩家字段；仅在摘要缺少十人装备/技能字段时补齐详情，
    // 详情端点超时则回退摘要，首页仍可先展示。
    let detail_limiter = std::sync::Arc::new(Semaphore::new(6));
    let page_games = history_page_candidates(
        games,
        &queue_names,
        hide_unfinished,
        page_start,
        candidate_limit,
    );
    let matches = join_all(page_games.into_iter().filter_map(|game| {
        let lcu = lcu.clone();
        let champion_names = champion_names.clone();
        let queue_names = queue_names.clone();
        let puuid = puuid.clone();
        let detail_limiter = detail_limiter.clone();
        Some(async move {
            let _permit = detail_limiter.acquire_owned().await.ok();
            let game_id = game
                .get("gameId")
                .and_then(Value::as_i64)
                .unwrap_or_default();
            let detail = if !from_sgp && game_id > 0 && !has_full_match_details(&game) {
                tokio::time::timeout(
                    Duration::from_millis(1500),
                    lcu.get::<Value>(&format!("/lol-match-history/v1/games/{game_id}")),
                )
                .await
                .ok()
                .and_then(Result::ok)
                .map(|value| match_detail_payload(&value).clone())
                .unwrap_or(game.clone())
            } else {
                game.clone()
            };
            parse_match(
                &detail,
                &puuid,
                &champion_names,
                &queue_names,
                hide_unfinished,
            )
        })
    }))
    .await
    .into_iter()
    .flatten()
    .collect::<Vec<_>>();
    let matches = matches.into_iter().take(page_size as usize).collect();
    Ok((puuid, matches))
}

pub async fn latest_match(config: &AppConfig) -> anyhow::Result<Option<MatchSummary>> {
    let (_, mut matches) = match_history(config, None, 0, 1).await?;
    Ok(matches.pop())
}

fn parse_match(
    game: &Value,
    puuid: &str,
    champion_names: &HashMap<i32, String>,
    queue_names: &HashMap<i64, String>,
    hide_unfinished: bool,
) -> Option<MatchSummary> {
    let duration_seconds = game
        .get("gameDuration")
        .and_then(value_as_i64)
        .unwrap_or_default();
    if hide_unfinished && is_hidden_history_game(game, queue_names) {
        return None;
    }
    let participants = game.get("participants")?.as_array()?;
    let identities = game
        .get("participantIdentities")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    let identity_by_id = identities
        .iter()
        .filter_map(|identity| Some((identity.get("participantId")?.as_i64()?, identity)))
        .collect::<HashMap<_, _>>();
    let me = history_participant(game, puuid).or_else(|| participants.first())?;
    let stats = me.get("stats").unwrap_or(me);
    let my_team = me.get("teamId").and_then(Value::as_i64).unwrap_or(100);
    let team_players = participants
        .iter()
        .filter(|participant| participant.get("teamId").and_then(Value::as_i64) == Some(my_team))
        .collect::<Vec<_>>();
    let team_damage = team_players
        .iter()
        .map(|participant| stat(participant, "totalDamageDealtToChampions"))
        .sum::<u32>();
    let team_damage_taken = team_players
        .iter()
        .map(|participant| stat(participant, "totalDamageTaken"))
        .sum::<u32>();
    let team_kills = team_players
        .iter()
        .map(|participant| stat(participant, "kills"))
        .sum::<u32>();
    let kills = stat_value(stats, "kills") as u16;
    let deaths = stat_value(stats, "deaths") as u16;
    let assists = stat_value(stats, "assists") as u16;
    let damage_dealt = stat_value(stats, "totalDamageDealtToChampions");
    let damage_taken = stat_value(stats, "totalDamageTaken");
    let damage_share = f64::from(damage_dealt) / f64::from(team_damage.max(1));
    let damage_taken_share = f64::from(damage_taken) / f64::from(team_damage_taken.max(1));
    let kill_participation = f64::from(u32::from(kills + assists)) / f64::from(team_kills.max(1));
    let tower_damage = stat_value(stats, "damageDealtToTurrets");
    let turret_kills = stat_value(stats, "turretKills") as u16;
    let tower_leader = tower_damage > 0
        && participants
            .iter()
            .map(|participant| stat(participant, "damageDealtToTurrets"))
            .max()
            == Some(tower_damage);
    let win = stats.get("win").and_then(Value::as_bool).unwrap_or(false);
    let performance = classify_performance(win, kills, deaths, assists, damage_share);
    let my_score = participant_score(me, team_damage);
    let best_score = team_players
        .iter()
        .map(|participant| participant_score(participant, team_damage))
        .fold(0.0, f64::max);
    let champion_id = me
        .get("championId")
        .and_then(Value::as_i64)
        .unwrap_or_default() as i32;
    let item_ids = (0..=6)
        .filter_map(|index| stats.get(format!("item{index}")).and_then(Value::as_i64))
        .filter(|id| *id > 0)
        .map(|id| ItemSummary {
            id: id as i32,
            name: format!("物品 #{id}"),
            icon_url: format!("lcu://item/{id}"),
        })
        .collect();
    let spell_ids = [
        me.get("spell1Id")
            .and_then(Value::as_i64)
            .unwrap_or_default() as i32,
        me.get("spell2Id")
            .and_then(Value::as_i64)
            .unwrap_or_default() as i32,
    ];
    let summoner_spells = spell_ids
        .into_iter()
        .filter(|id| *id > 0)
        .map(|id| SpellSummary {
            id,
            name: spell_name(id).to_string(),
            icon_url: format!("lcu://spell/{id}"),
        })
        .collect();
    let runes = [
        stats
            .get("perk0")
            .or_else(|| stats.pointer("/perks/styles/0/selections/0/perk"))
            .and_then(Value::as_i64),
        stats
            .get("perkSubStyle")
            .or_else(|| stats.pointer("/perks/styles/1/style"))
            .and_then(Value::as_i64),
    ]
    .into_iter()
    .flatten()
    .filter(|id| *id > 0)
    .map(|id| RuneSummary {
        id: id as i32,
        name: format!("符文 #{id}"),
        style: String::new(),
        icon_url: format!("lcu://perk/{id}"),
    })
    .collect();
    let participant_rows = participants
        .iter()
        .map(|participant| {
            let participant_id = participant
                .get("participantId")
                .and_then(Value::as_i64)
                .unwrap_or_default();
            let identity = identity_by_id.get(&participant_id).copied();
            let player_puuid = identity
                .and_then(|value| value.pointer("/player/puuid"))
                .and_then(Value::as_str)
                .or_else(|| {
                    participant
                        .get("puuid")
                        .or_else(|| participant.get("playerPuuid"))
                        .and_then(Value::as_str)
                })
                .unwrap_or_default();
            let game_name = identity
                .and_then(|value| {
                    value
                        .pointer("/player/gameName")
                        .or_else(|| value.pointer("/player/summonerName"))
                })
                .and_then(Value::as_str)
                .or_else(|| {
                    ["riotIdGameName", "gameName", "summonerName"]
                        .into_iter()
                        .find_map(|key| participant.get(key).and_then(Value::as_str))
                })
                .unwrap_or("未知玩家");
            let champion_id = participant
                .get("championId")
                .and_then(Value::as_i64)
                .unwrap_or_default() as i32;
            let participant_team = participant
                .get("teamId")
                .and_then(Value::as_i64)
                .unwrap_or_default();
            let participant_team_players = participants
                .iter()
                .filter(|candidate| {
                    candidate.get("teamId").and_then(Value::as_i64) == Some(participant_team)
                })
                .collect::<Vec<_>>();
            let participant_team_damage = participant_team_players
                .iter()
                .map(|candidate| stat(candidate, "totalDamageDealtToChampions"))
                .sum::<u32>();
            let participant_team_damage_taken = participant_team_players
                .iter()
                .map(|candidate| stat(candidate, "totalDamageTaken"))
                .sum::<u32>();
            let participant_team_kills = participant_team_players
                .iter()
                .map(|candidate| stat(candidate, "kills"))
                .sum::<u32>();
            let participant_damage = stat(participant, "totalDamageDealtToChampions");
            let participant_damage_taken = stat(participant, "totalDamageTaken");
            let participant_kills = stat(participant, "kills");
            let participant_assists = stat(participant, "assists");
            MatchParticipant {
                puuid: player_puuid.to_string(),
                game_name: game_name.to_string(),
                is_bot: is_bot_value(participant)
                    || identity
                        .map(|value| is_bot_value(value.get("player").unwrap_or(value)))
                        .unwrap_or(false),
                champion_id,
                champion_name: champion_names
                    .get(&champion_id)
                    .cloned()
                    .unwrap_or_else(|| format!("英雄 #{champion_id}")),
                side: if participant.get("teamId").and_then(Value::as_i64) == Some(my_team) {
                    "ally"
                } else {
                    "enemy"
                }
                .to_string(),
                position: history_position(participant),
                kills: stat(participant, "kills") as u16,
                deaths: stat(participant, "deaths") as u16,
                assists: stat(participant, "assists") as u16,
                damage_dealt: participant_damage,
                damage_taken: participant_damage_taken,
                gold_earned: stat(participant, "goldEarned"),
                cs: (stat(participant, "totalMinionsKilled")
                    + stat(participant, "neutralMinionsKilled")) as u16,
                win: participant
                    .get("stats")
                    .unwrap_or(participant)
                    .get("win")
                    .and_then(Value::as_bool)
                    .unwrap_or(false),
                items: participant_items(participant),
                summoner_spells: participant_spells(participant),
                runes: participant_runes(participant),
                heal: stat(participant, "totalHeal"),
                damage_share: f64::from(participant_damage)
                    / f64::from(participant_team_damage.max(1)),
                damage_taken_share: f64::from(participant_damage_taken)
                    / f64::from(participant_team_damage_taken.max(1)),
                kill_participation: f64::from(participant_kills + participant_assists)
                    / f64::from(participant_team_kills.max(1)),
                tower_damage: stat(participant, "damageDealtToTurrets"),
                turret_kills: stat(participant, "turretKills") as u16,
                wards_placed: stat(participant, "wardsPlaced") as u16,
                wards_killed: stat(participant, "wardsKilled") as u16,
                vision_score: stat(participant, "visionScore") as u16,
                vision_wards_bought: stat(participant, "visionWardsBoughtInGame") as u16,
                sight_wards_bought: stat(participant, "sightWardsBoughtInGame") as u16,
            }
        })
        .collect();
    let game_id = game
        .get("gameId")
        .and_then(Value::as_i64)
        .unwrap_or_default();
    let queue_id = game
        .get("queueId")
        .and_then(value_as_i64)
        .unwrap_or_default() as i32;
    let played_at = parse_game_time(game);
    let ban_details: Vec<BanSummary> = game
        .get("teams")
        .and_then(Value::as_array)
        .into_iter()
        .flatten()
        .flat_map(|team| {
            let side = if team.get("teamId").and_then(Value::as_i64) == Some(my_team) {
                "ally"
            } else {
                "enemy"
            };
            team.get("bans")
                .and_then(Value::as_array)
                .into_iter()
                .flatten()
                .map(move |ban| (ban, side))
        })
        .filter_map(|(ban, side)| {
            let id = ban.get("championId").and_then(Value::as_i64)?;
            let pick_turn = ban
                .get("pickTurn")
                .and_then(Value::as_u64)
                .map(|value| value as u8);
            let banned_by = ban
                .get("bannedBy")
                .or_else(|| ban.get("summonerName"))
                .and_then(Value::as_str)
                .map(ToString::to_string);
            Some((id, side, pick_turn, banned_by))
        })
        .filter(|(id, _, _, _)| *id > 0)
        .map(|(id, side, pick_turn, banned_by)| BanSummary {
            id: id as i32,
            name: champion_names
                .get(&(id as i32))
                .cloned()
                .unwrap_or_else(|| format!("英雄 #{id}")),
            icon_url: format!("lcu://champion/{id}"),
            side: side.to_string(),
            pick_turn,
            banned_by,
        })
        .collect();
    let bans = ban_details.iter().map(|ban| ban.name.clone()).collect();
    Some(MatchSummary {
        game_id,
        champion_id,
        champion_name: champion_names
            .get(&champion_id)
            .cloned()
            .unwrap_or_else(|| format!("英雄 #{champion_id}")),
        position: history_position(me),
        queue_id,
        queue_name: queue_name_for_game(game, queue_names),
        result: if duration_seconds < 60 {
            "未完成"
        } else if win {
            "胜利"
        } else {
            "失败"
        }
        .to_string(),
        kda: format!("{kills} / {deaths} / {assists}"),
        kills,
        deaths,
        assists,
        duration_minutes: (duration_seconds.max(0) / 60) as u16,
        items: item_ids,
        summoner_spells,
        runes,
        damage_dealt,
        damage_taken,
        damage_taken_share,
        heal: stat_value(stats, "totalHeal"),
        gold_earned: stat_value(stats, "goldEarned"),
        cs: (stat_value(stats, "totalMinionsKilled") + stat_value(stats, "neutralMinionsKilled"))
            as u16,
        tower_damage,
        turret_kills,
        tower_leader,
        damage_share,
        kill_participation,
        performance: performance.to_string(),
        mvp: (my_score + f64::EPSILON >= best_score)
            .then(|| if win { "MVP" } else { "SVP" }.to_string()),
        team_kills: team_kills as u16,
        participants: participant_rows,
        bans,
        ban_details,
        played_at,
        data_status: DataStatus::lcu(),
    })
}

fn has_full_match_details(game: &Value) -> bool {
    let Some(participants) = game.get("participants").and_then(Value::as_array) else {
        return false;
    };
    participants.len() >= 10
        && participants
            .iter()
            .all(|participant| participant.get("stats").is_some())
        && participants.iter().any(|participant| {
            let stats = participant.get("stats").unwrap_or(participant);
            participant.get("spell1Id").is_some()
                && (stats.get("item0").is_some() || stats.get("roleBoundItem").is_some())
                && stats.get("perk0").is_some()
        })
}

fn match_detail_payload(value: &Value) -> &Value {
    value
        .get("game")
        .or_else(|| value.get("gameData"))
        .or_else(|| value.pointer("/games/0"))
        .unwrap_or(value)
}

fn stat(participant: &Value, key: &str) -> u32 {
    stat_value(participant.get("stats").unwrap_or(participant), key)
}

fn stat_value(stats: &Value, key: &str) -> u32 {
    stats
        .get(key)
        .and_then(Value::as_i64)
        .unwrap_or_default()
        .max(0) as u32
}

fn participant_items(participant: &Value) -> Vec<ItemSummary> {
    let stats = participant.get("stats").unwrap_or(participant);
    let mut ids = (0..=6)
        .filter_map(|index| stats.get(format!("item{index}")).and_then(Value::as_i64))
        .filter(|id| *id > 0)
        .collect::<Vec<_>>();
    if let Some(role_bound_item) = stats
        .get("roleBoundItem")
        .and_then(Value::as_i64)
        .filter(|id| *id > 0)
    {
        ids.push(role_bound_item);
    }
    ids.into_iter()
        .map(|id| ItemSummary {
            id: id as i32,
            name: format!("物品 #{id}"),
            icon_url: format!("lcu://item/{id}"),
        })
        .collect()
}

fn participant_spells(participant: &Value) -> Vec<SpellSummary> {
    [
        participant.get("spell1Id").and_then(Value::as_i64),
        participant.get("spell2Id").and_then(Value::as_i64),
    ]
    .into_iter()
    .flatten()
    .filter(|id| *id > 0)
    .map(|id| SpellSummary {
        id: id as i32,
        name: spell_name(id as i32).to_string(),
        icon_url: format!("lcu://spell/{id}"),
    })
    .collect()
}

fn participant_runes(participant: &Value) -> Vec<RuneSummary> {
    let stats = participant.get("stats").unwrap_or(participant);
    let mut runes = [
        ("perk0", "主系"),
        ("perk1", "主系"),
        ("perk2", "主系"),
        ("perk3", "主系"),
        ("perk4", "副系"),
        ("perk5", "副系"),
    ]
    .into_iter()
    .filter_map(|(key, style)| {
        let id = stats
            .get(key)
            .and_then(Value::as_i64)
            .filter(|id| *id > 0)?;
        Some(RuneSummary {
            id: id as i32,
            name: format!("符文 #{id}"),
            style: style.to_string(),
            icon_url: format!("lcu://perk/{id}"),
        })
    })
    .collect::<Vec<_>>();
    if runes.is_empty() {
        runes.extend(
            [
                (stats.pointer("/perks/styles/0/selections/0/perk"), "主系"),
                (stats.pointer("/perks/styles/1/style"), "副系"),
            ]
            .into_iter()
            .filter_map(|(value, style)| {
                let id = value.and_then(Value::as_i64).filter(|id| *id > 0)?;
                Some(RuneSummary {
                    id: id as i32,
                    name: format!("符文 #{id}"),
                    style: style.to_string(),
                    icon_url: format!("lcu://perk/{id}"),
                })
            }),
        );
    }
    runes
}

fn participant_score(participant: &Value, team_damage: u32) -> f64 {
    let kills = stat(participant, "kills");
    let deaths = stat(participant, "deaths").max(1);
    let assists = stat(participant, "assists");
    let damage = stat(participant, "totalDamageDealtToChampions");
    (kills + assists) as f64 / deaths as f64 * 0.65
        + damage as f64 / team_damage.max(1) as f64 * 10.0 * 0.35
}

fn classify_performance(
    win: bool,
    kills: u16,
    deaths: u16,
    assists: u16,
    damage_share: f64,
) -> &'static str {
    let kda = f64::from(kills + assists) / f64::from(deaths.max(1));
    if damage_share >= 0.25 && kda >= 3.5 {
        "carry"
    } else if win && damage_share < 0.18 && kda < 2.5 {
        "carried"
    } else if !win && deaths >= 7 && kda < 1.8 {
        "struggling"
    } else {
        "solid"
    }
}

fn parse_game_time(game: &Value) -> DateTime<Utc> {
    if let Some(timestamp) = game.get("gameCreation").and_then(Value::as_i64) {
        return Utc
            .timestamp_millis_opt(timestamp)
            .single()
            .unwrap_or_else(Utc::now);
    }
    game.get("gameCreationDate")
        .and_then(Value::as_str)
        .and_then(|value| DateTime::parse_from_rfc3339(value).ok())
        .map(|value| value.with_timezone(&Utc))
        .unwrap_or_else(Utc::now)
}

fn queue_name_for_game(game: &Value, queue_names: &HashMap<i64, String>) -> String {
    let queue_id = game
        .get("queueId")
        .and_then(value_as_i64)
        .unwrap_or_default();
    if let Some(name) = known_queue_name(queue_id) {
        return name.to_string();
    }
    for key in ["queueName", "queueDescription", "gameModeName"] {
        if let Some(name) = game
            .get(key)
            .and_then(Value::as_str)
            .map(str::trim)
            .filter(|name| !name.is_empty())
        {
            return name.to_string();
        }
    }
    if let Some(name) = queue_names
        .get(&queue_id)
        .filter(|name| !name.trim().is_empty())
    {
        return name.clone();
    }
    queue_name(
        queue_id,
        game.get("gameMode")
            .and_then(Value::as_str)
            .unwrap_or_default(),
    )
}

fn known_queue_name(queue_id: i64) -> Option<&'static str> {
    match queue_id {
        0 => Some("自定义房间"),
        2 | 14 | 31 | 32 | 33 | 41 | 42 | 52 | 400 | 410 | 430 => Some("召唤师峡谷匹配"),
        4 | 6 | 420 => Some("单双排"),
        440 => Some("灵活排位"),
        65 | 67 | 70 | 72 | 450 => Some("极地大乱斗"),
        490 => Some("快速模式"),
        700 | 7000 => Some("冠军杯赛"),
        830 => Some("入门人机"),
        840 => Some("新手人机"),
        850 => Some("一般人机"),
        900 | 1900 => Some("无限火力"),
        1020 => Some("克隆大作战"),
        1300 => Some("极限闪击"),
        1400 => Some("终极魔典"),
        1700 | 1710 => Some("斗魂竞技场"),
        1810 | 1820 | 1830 | 1840 => Some("无尽狂潮"),
        2000 | 2010 | 2020 => Some("新手教程"),
        3000 => Some("魄罗王大乱斗"),
        3140 => Some("多人训练模式"),
        4310 => Some("经典模式"),
        _ => None,
    }
}

pub(crate) fn canonical_queue_label(queue_id: i64, fallback: &str) -> String {
    known_queue_name(queue_id)
        .map(ToString::to_string)
        .unwrap_or_else(|| {
            let fallback = fallback.trim();
            if fallback.is_empty() {
                queue_name(queue_id, "")
            } else {
                fallback.to_string()
            }
        })
}

pub(crate) fn normalize_match_queue_label(summary: &mut MatchSummary) {
    if summary.queue_id > 0 {
        summary.queue_name =
            canonical_queue_label(i64::from(summary.queue_id), &summary.queue_name);
    }
}

fn queue_name(queue_id: i64, mode: &str) -> String {
    if let Some(name) = known_queue_name(queue_id) {
        return name.to_string();
    }
    let mode_name = match mode.to_ascii_uppercase().as_str() {
        "CLASSIC" => Some("召唤师峡谷"),
        "ARAM" => Some("极地大乱斗"),
        "CHERRY" => Some("斗魂竞技场"),
        "URF" => Some("无限火力"),
        "ONEFORALL" => Some("克隆大作战"),
        "NEXUSBLITZ" => Some("极限闪击"),
        "ULTBOOK" => Some("终极魔典"),
        "KINGPORO" => Some("魄罗王大乱斗"),
        "PRACTICETOOL" => Some("训练模式"),
        "TUTORIAL" => Some("新手教程"),
        "SWARM" | "STRAWBERRY" => Some("无尽狂潮"),
        "DOOMBOTS" => Some("末日人机"),
        "ODYSSEY" => Some("奥德赛"),
        _ => None,
    };
    mode_name.map(ToString::to_string).unwrap_or_else(|| {
        let raw = mode.trim();
        if !raw.is_empty() {
            format!("LCU 模式 {raw}")
        } else if queue_id > 0 {
            format!("LCU 队列 {queue_id}")
        } else {
            "自定义房间".to_string()
        }
    })
}

fn spell_name(id: i32) -> &'static str {
    match id {
        4 => "闪现",
        3 => "虚弱",
        6 => "疾跑",
        7 => "治疗",
        11 => "惩戒",
        12 => "传送",
        13 => "清晰术",
        14 => "点燃",
        21 => "屏障",
        _ => "召唤师技能",
    }
}

pub async fn asset_binary(
    config: &AppConfig,
    kind: &str,
    id: i64,
) -> anyhow::Result<(Vec<u8>, String)> {
    let key = format!("{kind}:{id}");
    let path = if kind == "profile" {
        format!("/lol-game-data/assets/v1/profile-icons/{id}.jpg")
    } else {
        asset_paths(config)
            .await?
            .get(&key)
            .cloned()
            .ok_or_else(|| anyhow::anyhow!("没有找到资源 {key}"))?
    };
    let (bytes, mime_type) = client(config).await?.get_binary(&path).await?;
    Ok((bytes.to_vec(), mime_type))
}

async fn asset_paths(config: &AppConfig) -> anyhow::Result<&'static HashMap<String, String>> {
    ASSET_PATHS
        .get_or_try_init(|| load_asset_paths(config))
        .await
}

async fn load_asset_paths(config: &AppConfig) -> anyhow::Result<HashMap<String, String>> {
    let lcu = client(config).await?;
    let (champions, items, spells, perks): (Vec<Value>, Vec<Value>, Vec<Value>, Vec<Value>) = tokio::try_join!(
        lcu.get("/lol-game-data/assets/v1/champion-summary.json"),
        lcu.get("/lol-game-data/assets/v1/items.json"),
        lcu.get("/lol-game-data/assets/v1/summoner-spells.json"),
        lcu.get("/lol-game-data/assets/v1/perks.json"),
    )?;
    let sources = [
        ("champion", champions, "squarePortraitPath"),
        ("item", items, "iconPath"),
        ("spell", spells, "iconPath"),
        ("perk", perks, "iconPath"),
    ];
    let mut next = HashMap::new();
    for (kind, values, path_field) in sources {
        for value in values {
            let Some(id) = value.get("id").and_then(Value::as_i64) else {
                continue;
            };
            let Some(path) = value.get(path_field).and_then(Value::as_str) else {
                continue;
            };
            next.insert(format!("{kind}:{id}"), path.to_string());
        }
    }
    if next.is_empty() {
        anyhow::bail!("LCU 没有返回资源目录");
    }
    Ok(next)
}

async fn gameflow_phase_with_retry(client: &LcuClient) -> anyhow::Result<String> {
    let mut last_error = None;
    let mut saw_idle_phase = false;
    for attempt in 0..4 {
        match client.gameflow_phase().await {
            Ok(phase) => {
                let phase = phase.trim().to_string();
                if phase.eq_ignore_ascii_case("none") {
                    saw_idle_phase = true;
                    last_error = Some("LCU 游戏阶段尚未就绪".to_string());
                } else if !phase.is_empty() {
                    return Ok(phase);
                } else {
                    last_error = Some("LCU 游戏阶段尚未就绪".to_string());
                }
            }
            Err(error) => last_error = Some(error.to_string()),
        }
        tokio::time::sleep(Duration::from_millis(200 * (attempt + 1))).await;
    }
    if saw_idle_phase {
        return Ok("None".to_string());
    }
    Err(anyhow::anyhow!(
        "{}",
        last_error.unwrap_or_else(|| "LCU 游戏阶段读取失败".to_string())
    ))
}

async fn champ_select_session_with_retry(client: &LcuClient) -> anyhow::Result<Value> {
    let mut last_error = None;
    for attempt in 0..6 {
        match client.champ_select_session().await {
            Ok(session) => {
                if session.pointer("/myTeam").is_some() || session.pointer("/theirTeam").is_some() {
                    return Ok(session);
                }
                last_error = Some("英雄选择会话尚未就绪".to_string());
            }
            Err(error) => last_error = Some(error.to_string()),
        }
        tokio::time::sleep(Duration::from_millis(200 * (attempt + 1))).await;
    }
    Err(anyhow::anyhow!(
        "{}",
        last_error.unwrap_or_else(|| "英雄选择会话读取失败".to_string())
    ))
}

async fn active_game_lobby_with_retry(
    config: &AppConfig,
    client: &LcuClient,
    phase: &str,
) -> anyhow::Result<LiveLobby> {
    let mut last_lobby = None;
    for attempt in 0..6 {
        match active_game_lobby(config, client, phase).await {
            Ok(lobby) => {
                if !lobby.ally.is_empty()
                    || !lobby.enemy.is_empty()
                    || is_spectator_phase(&lobby.phase)
                {
                    return Ok(lobby);
                }
                last_lobby = Some(lobby);
            }
            Err(error) => {
                if attempt == 5 {
                    return Err(error);
                }
            }
        }
        tokio::time::sleep(Duration::from_millis(250)).await;
    }
    Ok(last_lobby.unwrap_or_else(|| empty_live_lobby(phase)))
}

fn current_identity_puuid(value: &Value) -> Option<&str> {
    let value = value
        .as_array()
        .and_then(|values| values.first())
        .unwrap_or(value);
    value
        .get("puuid")
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|puuid| !puuid.is_empty())
}

async fn synchronize_live_lobby_owner(client: &LcuClient) -> Option<String> {
    let Some(current_puuid) =
        tokio::time::timeout(Duration::from_millis(900), client.current_summoner())
            .await
            .ok()
            .and_then(Result::ok)
            .as_ref()
            .and_then(current_identity_puuid)
            .map(ToString::to_string)
    else {
        return None;
    };
    let mut owner = LIVE_LOBBY_OWNER_PUUID.write().await;
    let account_changed = owner
        .as_deref()
        .is_some_and(|previous| previous != current_puuid);
    *owner = Some(current_puuid.clone());
    drop(owner);
    if account_changed {
        *LAST_CHAMP_SELECT_LOBBY.write().await = None;
        *LAST_ACTIVE_GAME_LOBBY.write().await = None;
    }
    Some(current_puuid)
}

async fn live_lobby_owner_puuid_matches(current_puuid: Option<&str>) -> bool {
    let owner = LIVE_LOBBY_OWNER_PUUID.read().await;
    match (owner.as_deref(), current_puuid) {
        (Some(owner), Some(current)) => owner == current,
        _ => true,
    }
}

async fn live_lobby_owner_matches(current: Option<&Value>) -> bool {
    let current_puuid = current.and_then(current_identity_puuid);
    live_lobby_owner_puuid_matches(current_puuid).await
}

pub async fn lobby(config: &AppConfig) -> anyhow::Result<LiveLobby> {
    let request_seq = LOBBY_REQUEST_SEQ.fetch_add(1, Ordering::SeqCst) + 1;
    let client = client(config).await?;
    let request_owner = synchronize_live_lobby_owner(&client).await;
    let phase = gameflow_phase_with_retry(&client).await?;
    if is_spectator_phase(&phase)
        || matches!(
            phase.as_str(),
            "InProgress" | "GameStart" | "EndOfGame" | "PreEndOfGame"
        )
    {
        return match active_game_lobby_with_retry(config, &client, &phase).await {
            Ok(lobby) => Ok(lobby),
            Err(error) => cached_lobby_for_phase(&phase, None).await.ok_or(error),
        };
    }
    // A spectator client can briefly report Lobby/None while the spectator
    // service already exposes the live roster. rank-analysis keeps reading the
    // session during this window; do the same before declaring the client idle.
    if phase != "ChampSelect"
        && let Ok(lobby) = active_game_lobby(config, &client, &phase).await
        && ((!lobby.ally.is_empty() || !lobby.enemy.is_empty()) || is_spectator_phase(&lobby.phase))
    {
        return Ok(lobby);
    }
    if phase != "ChampSelect" {
        *LAST_ACTIVE_GAME_LOBBY.write().await = None;
        *LAST_CHAMP_SELECT_LOBBY.write().await = None;
        anyhow::bail!("当前客户端阶段为 {phase}，尚未进入英雄选择");
    }
    *LAST_ACTIVE_GAME_LOBBY.write().await = None;
    let session = match champ_select_session_with_retry(&client).await {
        Ok(session) => session,
        Err(error) => {
            if let Some(mut cached) = LAST_CHAMP_SELECT_LOBBY.read().await.clone()
                && live_lobby_owner_puuid_matches(request_owner.as_deref()).await
            {
                cached.phase = phase.clone();
                cached.generated_at = Utc::now();
                *LAST_ACTIVE_GAME_LOBBY.write().await = Some(cached.clone());
                return Ok(cached);
            }
            return Err(error);
        }
    };
    let (champion_result, queue_result, current_result) = tokio::join!(
        tokio::time::timeout(Duration::from_secs(2), champion_catalog(config)),
        tokio::time::timeout(Duration::from_secs(2), queue_catalog(config)),
        tokio::time::timeout(Duration::from_secs(2), client.current_summoner()),
    );
    let champion_names = champion_result
        .ok()
        .and_then(Result::ok)
        .unwrap_or_default()
        .into_iter()
        .map(|champion| (champion.id, champion.name))
        .collect::<HashMap<_, _>>();
    let queue_names = queue_result.ok().and_then(Result::ok).unwrap_or_default();
    let current = current_result.ok().and_then(Result::ok).map(|value| {
        value
            .as_array()
            .and_then(|values| values.first())
            .cloned()
            .unwrap_or(value)
    });
    let queue_id = session
        .pointer("/gameData/queueId")
        .or_else(|| session.pointer("/gameData/queue/id"))
        .and_then(value_as_i64)
        .unwrap_or_default() as i32;
    let raw_mode = session
        .pointer("/gameData/queue/gameMode")
        .or_else(|| session.pointer("/gameData/gameMode"))
        .and_then(Value::as_str)
        .unwrap_or_default();
    let champ_select_ally = champ_select_team_members(&session, "myTeam");
    let champ_select_enemy = champ_select_team_members(&session, "theirTeam");
    let mut ally = champ_select_ally
        .iter()
        .enumerate()
        .map(|(index, member)| participant(member, "ally", index, &champion_names))
        .collect::<Vec<_>>();
    let mut enemy = champ_select_enemy
        .iter()
        .enumerate()
        .map(|(index, member)| participant(member, "enemy", index, &champion_names))
        .collect::<Vec<_>>();
    let is_custom_game = is_custom_session(
        &session,
        queue_id as i64,
        raw_mode,
        queue_names
            .get(&(queue_id as i64))
            .map(String::as_str)
            .unwrap_or_default(),
    );
    let mut custom_members: Option<(Vec<Value>, Vec<Value>)> = None;
    if is_custom_game {
        if let Some(custom_lobby) = client.lobby().await.ok() {
            let custom = custom_lobby_rosters(&custom_lobby);
            let current_count = ally.len() + enemy.len();
            let custom_count = custom.first.len() + custom.second.len();
            let current_bots = ally
                .iter()
                .chain(&enemy)
                .filter(|player| player.is_bot)
                .count();
            let custom_bots = custom
                .first
                .iter()
                .chain(&custom.second)
                .filter(|player| is_bot_value(player))
                .count();
            if candidate_roster_is_better(custom_count, custom_bots, current_count, current_bots) {
                let mut custom = orient_rosters(custom, current.as_ref());
                custom.first = merge_roster_topology_team(custom.first, &champ_select_ally);
                custom.second = merge_roster_topology_team(custom.second, &champ_select_enemy);
                custom_members = Some((custom.first, custom.second));
            }
        }
    }
    if let Some((custom_ally, custom_enemy)) = custom_members.as_ref() {
        ally = custom_ally
            .iter()
            .enumerate()
            .map(|(index, member)| participant(member, "ally", index, &champion_names))
            .collect();
        enemy = custom_enemy
            .iter()
            .enumerate()
            .map(|(index, member)| participant(member, "enemy", index, &champion_names))
            .collect();
    }
    apply_premade_groups(&mut ally, &champ_select_ally);
    apply_premade_groups(&mut enemy, &champ_select_enemy);
    // 两边共用一个并发闸门，避免先查完我方再查敌方把首屏拖到超时。
    let ally_count = ally.len();
    let mut all_players = ally;
    all_players.extend(enemy);
    let mut enriched = enrich_players(
        &client,
        all_players,
        &champion_names,
        &queue_names,
        // Live scouting always excludes training/custom/unfinished records;
        // the history-page toggle must not contaminate the current game.
        true,
        current.as_ref(),
    )
    .await;
    let mut enemy = enriched.split_off(ally_count);
    let mut ally = enriched;

    if let Some((custom_ally, custom_enemy)) = custom_members.as_ref() {
        apply_premade_groups(&mut ally, custom_ally);
        apply_premade_groups(&mut enemy, custom_enemy);
    }
    let game_mode = queue_names
        .get(&(queue_id as i64))
        .cloned()
        .unwrap_or_else(|| queue_name(queue_id as i64, raw_mode));
    let mut lobby = LiveLobby {
        id: session
            .get("gameId")
            .and_then(Value::as_i64)
            .map(|value| value.to_string())
            .unwrap_or_else(|| format!("champ-select-{}", Utc::now().timestamp())),
        queue_id,
        game_mode,
        phase,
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
        is_fixture: false,
    };
    inject_current_player(&mut lobby, current.as_ref(), &champion_names, false);
    if LOBBY_REQUEST_SEQ.load(Ordering::SeqCst) == request_seq
        && live_lobby_owner_matches(current.as_ref()).await
    {
        *LAST_CHAMP_SELECT_LOBBY.write().await = Some(lobby.clone());
    }
    Ok(lobby)
}

/// Return only the roster-facing part of the live session.
///
/// LCU emits a champ-select event as soon as a player changes intent, but
/// resolving ten identities, ranks, and histories can take seconds.  The
/// normal `lobby` call still performs that enrichment; this fast path is used
/// by the event handler to update portraits/positions immediately and merge
/// them into the last enriched snapshot on the client side.
pub async fn roster(config: &AppConfig) -> anyhow::Result<LiveLobby> {
    let request_seq = LOBBY_REQUEST_SEQ.fetch_add(1, Ordering::SeqCst) + 1;
    let client = client(config).await?;
    synchronize_live_lobby_owner(&client).await;
    let phase = tokio::time::timeout(Duration::from_millis(700), client.gameflow_phase())
        .await
        .map_err(|_| anyhow::anyhow!("LCU 游戏阶段读取超时"))??
        .trim()
        .to_string();
    let cached = if let Some(active) = LAST_ACTIVE_GAME_LOBBY.read().await.clone() {
        Some(active)
    } else {
        LAST_CHAMP_SELECT_LOBBY.read().await.clone()
    };

    let result = if phase == "ChampSelect" {
        fast_champ_select_lobby(config, &client, &phase, cached.as_ref()).await
    } else if is_spectator_phase(&phase)
        || matches!(
            phase.as_str(),
            "InProgress" | "GameStart" | "EndOfGame" | "PreEndOfGame"
        )
    {
        fast_active_game_lobby(config, &client, &phase, cached.as_ref()).await
    } else {
        cached
            .map(|mut lobby| {
                lobby.phase = phase.clone();
                lobby.generated_at = Utc::now();
                Ok(lobby)
            })
            .unwrap_or_else(|| anyhow::bail!("当前客户端阶段为 {phase}，尚未进入对局"))
    }?;

    if LOBBY_REQUEST_SEQ.load(Ordering::SeqCst) == request_seq {
        if result.phase == "ChampSelect" {
            *LAST_CHAMP_SELECT_LOBBY.write().await = Some(result.clone());
        } else if !result.ally.is_empty() || !result.enemy.is_empty() {
            *LAST_ACTIVE_GAME_LOBBY.write().await = Some(result.clone());
        }
    }
    Ok(result)
}

// Fast roster helpers are kept separate from the enriched lobby path.  They
// intentionally do not call rank/history endpoints; the front end can merge
// this snapshot with the last enriched profile while a normal refresh fills
// any missing statistics in the background.
async fn fast_champ_select_lobby(
    config: &AppConfig,
    client: &LcuClient,
    phase: &str,
    cached: Option<&LiveLobby>,
) -> anyhow::Result<LiveLobby> {
    let (session_result, current_result, champion_result) = tokio::join!(
        client.champ_select_session(),
        tokio::time::timeout(Duration::from_millis(700), client.current_summoner()),
        tokio::time::timeout(Duration::from_millis(700), champion_catalog(config)),
    );
    let session = session_result?;
    let current = current_result.ok().and_then(Result::ok).map(first_value);
    let champion_names = champion_result
        .ok()
        .and_then(Result::ok)
        .map(|values| {
            values
                .into_iter()
                .map(|item| (item.id, item.name))
                .collect()
        })
        .unwrap_or_else(|| cached_champion_names(cached));
    let queue_id = session
        .pointer("/gameData/queueId")
        .or_else(|| session.pointer("/gameData/queue/id"))
        .and_then(value_as_i64)
        .unwrap_or_default() as i32;
    let raw_mode = session
        .pointer("/gameData/queue/gameMode")
        .or_else(|| session.pointer("/gameData/gameMode"))
        .and_then(Value::as_str)
        .unwrap_or_default();
    let mut first = champ_select_team_members(&session, "myTeam");
    let mut second = champ_select_team_members(&session, "theirTeam");
    let custom = is_custom_session(&session, queue_id as i64, raw_mode, "");
    if custom
        && let Ok(Ok(custom_lobby)) =
            tokio::time::timeout(Duration::from_millis(500), client.lobby()).await
    {
        let custom_rosters = orient_rosters(custom_lobby_rosters(&custom_lobby), current.as_ref());
        let current_rosters = GameflowRosters {
            first: first.clone(),
            second: second.clone(),
            current_player_found: false,
        };
        if custom_roster_is_authoritative(&custom_rosters, &current_rosters, current.as_ref()) {
            first = merge_roster_topology_team(custom_rosters.first, &first);
            second = merge_roster_topology_team(custom_rosters.second, &second);
        }
    }
    let id = session
        .get("gameId")
        .and_then(value_as_i64)
        .map(|value| value.to_string())
        .or_else(|| {
            cached
                .filter(|lobby| lobby.phase == "ChampSelect")
                .map(|lobby| lobby.id.clone())
        })
        .unwrap_or_else(|| format!("champ-select-{}", Utc::now().timestamp_millis()));
    Ok(build_roster_lobby(
        id,
        queue_id,
        queue_name(queue_id as i64, raw_mode),
        phase,
        first,
        second,
        &champion_names,
        cached,
        false,
    ))
}

async fn fast_active_game_lobby(
    config: &AppConfig,
    client: &LcuClient,
    phase: &str,
    cached: Option<&LiveLobby>,
) -> anyhow::Result<LiveLobby> {
    let (session_result, current_result, champion_result, live_client_data) = tokio::join!(
        tokio::time::timeout(
            Duration::from_millis(700),
            client.get::<Value>("/lol-gameflow/v1/session")
        ),
        tokio::time::timeout(Duration::from_millis(700), client.current_summoner()),
        tokio::time::timeout(Duration::from_millis(700), champion_catalog(config)),
        live_client_all_game_data(config),
    );
    let session = session_result
        .ok()
        .and_then(Result::ok)
        .unwrap_or_else(|| Value::Object(Default::default()));
    let current = current_result.ok().and_then(Result::ok).map(first_value);
    let champions = champion_result
        .ok()
        .and_then(Result::ok)
        .unwrap_or_default();
    let champion_names = if champions.is_empty() {
        cached_champion_names(cached)
    } else {
        champions
            .iter()
            .map(|item| (item.id, item.name.clone()))
            .collect()
    };
    let champion_lookup = champion_live_lookup(&champions, &champion_names);
    let queue_id = session
        .pointer("/gameData/queue/id")
        .or_else(|| session.pointer("/gameData/queueId"))
        .and_then(value_as_i64)
        .unwrap_or_default() as i32;
    let live_mode = live_client_data
        .as_ref()
        .and_then(|data| data.pointer("/gameData/gameMode"))
        .and_then(Value::as_str)
        .unwrap_or_default();
    let raw_mode = session
        .pointer("/gameData/queue/gameMode")
        .or_else(|| session.pointer("/gameData/gameMode"))
        .and_then(Value::as_str)
        .filter(|mode| !mode.trim().is_empty())
        .unwrap_or(live_mode);
    let custom = is_custom_session(&session, queue_id as i64, raw_mode, "");
    let mut rosters = gameflow_rosters(&session, current.as_ref(), custom);
    if custom
        && let Ok(Ok(custom_lobby)) =
            tokio::time::timeout(Duration::from_millis(500), client.lobby()).await
    {
        let mut custom_rosters =
            orient_rosters(custom_lobby_rosters(&custom_lobby), current.as_ref());
        if custom_roster_is_authoritative(&custom_rosters, &rosters, current.as_ref()) {
            custom_rosters.first = merge_roster_topology_team(custom_rosters.first, &rosters.first);
            custom_rosters.second =
                merge_roster_topology_team(custom_rosters.second, &rosters.second);
            rosters = custom_rosters;
        }
    }
    if let Some(data) = live_client_data.as_ref()
        && let Some(live_rosters) = live_client_rosters(
            data,
            current.as_ref(),
            &champion_lookup,
            &rosters,
            is_spectator_phase(phase),
            custom,
        )
    {
        rosters = live_rosters;
    }
    let mut game_id = session
        .pointer("/gameData/gameId")
        .and_then(value_as_i64)
        .filter(|id| *id > 0);
    let mut spectator_view = is_spectator_phase(phase);
    if (is_spectator_phase(phase) || !custom)
        && (rosters.first.len() + rosters.second.len() < 10 || !rosters.current_player_found)
        && let Ok(Some(metadata)) =
            tokio::time::timeout(Duration::from_millis(650), spectator_metadata(client)).await
    {
        game_id = game_id.or_else(|| {
            metadata
                .get("gameId")
                .or_else(|| metadata.pointer("/gameData/gameId"))
                .and_then(value_as_i64)
        });
        let spectator = spectator_rosters(&metadata);
        if spectator.first.len() + spectator.second.len()
            > rosters.first.len() + rosters.second.len()
        {
            rosters = spectator;
            spectator_view = true;
        }
    }
    if rosters.first.is_empty() && rosters.second.is_empty() {
        return cached
            .filter(|value| cached_lobby_matches_active_context(value, game_id, current.as_ref()))
            .cloned()
            .map(|mut value| {
                value.phase = phase.to_string();
                value.generated_at = Utc::now();
                value
            })
            .ok_or_else(|| anyhow::anyhow!("LCU 尚未返回对局阵容"));
    }
    let id = game_id
        .map(|value| value.to_string())
        .unwrap_or_else(|| format!("live-{phase}-{}", Utc::now().timestamp_millis()));
    let mut lobby = build_roster_lobby(
        id,
        queue_id,
        queue_name(queue_id as i64, raw_mode),
        phase,
        rosters.first,
        rosters.second,
        &champion_names,
        cached,
        spectator_view,
    );
    if let Some(previous) = cached {
        preserve_same_game_roster_order_at_end(&mut lobby, previous);
    }
    inject_current_player(
        &mut lobby,
        current.as_ref(),
        &champion_names,
        spectator_view,
    );
    Ok(lobby)
}

fn first_value(value: Value) -> Value {
    value
        .as_array()
        .and_then(|values| values.first())
        .cloned()
        .unwrap_or(value)
}

fn cached_champion_names(cached: Option<&LiveLobby>) -> HashMap<i32, String> {
    cached
        .into_iter()
        .flat_map(|lobby| lobby.ally.iter().chain(&lobby.enemy))
        .filter(|player| player.champion_id > 0 && !player.champion_name.is_empty())
        .map(|player| (player.champion_id, player.champion_name.clone()))
        .collect()
}

/// Some gameflow snapshots briefly omit the local player while still exposing
/// the rest of the roster. Keep the local player available to shortcuts that
/// target our own team; spectator views must never inject the spectator as a
/// participant.
fn inject_current_player(
    lobby: &mut LiveLobby,
    current: Option<&Value>,
    champion_names: &HashMap<i32, String>,
    spectator_view: bool,
) {
    let Some(current) = current else { return };
    if spectator_view
        || lobby
            .ally
            .iter()
            .chain(&lobby.enemy)
            .any(|player| player_matches_current(player, current))
    {
        return;
    }

    let current_player = participant(current, "ally", 0, champion_names);
    if lobby.ally.len() < 5 {
        lobby.ally.insert(0, current_player);
    } else if let Some(index) = lobby.ally.iter().position(|player| {
        player.puuid.starts_with("ally-slot-")
            && (player.game_name == "未知玩家" || player.game_name.starts_with("蓝方玩家"))
    }) {
        lobby.ally[index] = current_player;
    } else {
        return;
    }
    lobby.ally_summary = summarize_team("ally", &lobby.ally);
    if let Some(team) = lobby.teams.iter_mut().find(|team| team.side == "ally") {
        team.players = lobby.ally.clone();
        team.summary = Some(lobby.ally_summary.clone());
    }
}

fn cached_lobby_matches_active_context(
    cached: &LiveLobby,
    game_id: Option<i64>,
    current: Option<&Value>,
) -> bool {
    if let Some(game_id) = game_id {
        return cached.id == game_id.to_string();
    }
    current.is_some_and(|identity| {
        cached
            .ally
            .iter()
            .chain(&cached.enemy)
            .any(|player| player_matches_current(player, identity))
    })
}

fn build_roster_lobby(
    id: String,
    queue_id: i32,
    game_mode: String,
    phase: &str,
    first_members: Vec<Value>,
    second_members: Vec<Value>,
    champion_names: &HashMap<i32, String>,
    cached: Option<&LiveLobby>,
    spectator_view: bool,
) -> LiveLobby {
    let mut first = first_members
        .iter()
        .enumerate()
        .map(|(index, member)| participant(member, "ally", index, champion_names))
        .collect::<Vec<_>>();
    let mut second = second_members
        .iter()
        .enumerate()
        .map(|(index, member)| participant(member, "enemy", index, champion_names))
        .collect::<Vec<_>>();
    apply_premade_groups(&mut first, &first_members);
    apply_premade_groups(&mut second, &second_members);
    if let Some(snapshot) =
        cached.filter(|snapshot| cached_roster_context_matches(snapshot, &id, phase))
    {
        let allow_index_fallback = snapshot.id == id;
        first = merge_fast_players(first, &snapshot.ally, allow_index_fallback);
        second = merge_fast_players(second, &snapshot.enemy, allow_index_fallback);
    }
    let ally_summary = summarize_team("ally", &first);
    let enemy_summary = summarize_team("enemy", &second);
    LiveLobby {
        id,
        queue_id,
        game_mode,
        phase: if spectator_view {
            "WatchInProgress"
        } else {
            phase
        }
        .to_string(),
        ally_summary: ally_summary.clone(),
        enemy_summary: enemy_summary.clone(),
        layout_kind: "classic".to_string(),
        teams: vec![
            LiveTeam {
                id: "ally".to_string(),
                label: if spectator_view {
                    "蓝方阵容"
                } else {
                    "我方阵容"
                }
                .to_string(),
                side: "ally".to_string(),
                players: first.clone(),
                summary: Some(ally_summary),
            },
            LiveTeam {
                id: "enemy".to_string(),
                label: if spectator_view {
                    "红方阵容"
                } else {
                    "敌方阵容"
                }
                .to_string(),
                side: "enemy".to_string(),
                players: second.clone(),
                summary: Some(enemy_summary),
            },
        ],
        ally: first,
        enemy: second,
        generated_at: Utc::now(),
        recent_match: None,
        is_fixture: false,
    }
}

fn cached_roster_context_matches(cached: &LiveLobby, id: &str, phase: &str) -> bool {
    if phase == "ChampSelect" && cached.phase != "ChampSelect" {
        return false;
    }
    let current_id = id.parse::<i64>().ok().filter(|id| *id > 0);
    let cached_id = cached.id.parse::<i64>().ok().filter(|id| *id > 0);
    !current_id
        .zip(cached_id)
        .is_some_and(|(current, cached)| current != cached)
}

fn exact_same_numeric_lobby(left: &LiveLobby, right: &LiveLobby) -> bool {
    left.id
        .parse::<i64>()
        .ok()
        .filter(|id| *id > 0)
        .zip(right.id.parse::<i64>().ok().filter(|id| *id > 0))
        .is_some_and(|(left, right)| left == right)
}

fn merge_premade_evidence(target: &mut PlayerProfile, source: &PlayerProfile) {
    if source.is_premade == Some(true) {
        target.is_premade = Some(true);
    } else if target.is_premade.is_none() {
        target.is_premade = source.is_premade;
    }
    for teammate in &source.premade_with {
        if !target
            .premade_with
            .iter()
            .any(|name| name.eq_ignore_ascii_case(teammate))
        {
            target.premade_with.push(teammate.clone());
        }
    }
}

fn preserve_same_game_premades(current: &mut LiveLobby, cached: &LiveLobby) {
    if !exact_same_numeric_lobby(current, cached) {
        return;
    }
    for (current_team, cached_team) in [
        (&mut current.ally, &cached.ally),
        (&mut current.enemy, &cached.enemy),
    ] {
        for player in current_team {
            if let Some(previous) = cached_team
                .iter()
                .find(|candidate| same_player_key(player, candidate))
            {
                merge_premade_evidence(player, previous);
            }
        }
    }
    for team in &mut current.teams {
        match team.side.as_str() {
            "ally" => team.players = current.ally.clone(),
            "enemy" => team.players = current.enemy.clone(),
            _ => {}
        }
    }
}

fn preserve_same_game_roster_order_at_end(current: &mut LiveLobby, cached: &LiveLobby) {
    let terminal_phase = matches!(current.phase.as_str(), "EndOfGame" | "PreEndOfGame");
    let cached_has_game_order = matches!(
        cached.phase.as_str(),
        "GameStart" | "InProgress" | "WatchInProgress" | "EndOfGame" | "PreEndOfGame"
    );
    if !terminal_phase
        || !cached_has_game_order
        || !exact_same_numeric_lobby(current, cached)
        || cached.ally.is_empty()
        || cached.enemy.is_empty()
        || cached.ally.len() < current.ally.len()
        || cached.enemy.len() < current.enemy.len()
    {
        return;
    }

    current.ally = merge_players_in_cached_order(&cached.ally, &current.ally);
    current.enemy = merge_players_in_cached_order(&cached.enemy, &current.enemy);
    current.ally_summary = summarize_team("ally", &current.ally);
    current.enemy_summary = summarize_team("enemy", &current.enemy);
    for team in &mut current.teams {
        match team.side.as_str() {
            "ally" => {
                team.players = current.ally.clone();
                team.summary = Some(current.ally_summary.clone());
            }
            "enemy" => {
                team.players = current.enemy.clone();
                team.summary = Some(current.enemy_summary.clone());
            }
            _ => {}
        }
    }
}

fn merge_players_in_cached_order(
    cached: &[PlayerProfile],
    current: &[PlayerProfile],
) -> Vec<PlayerProfile> {
    let mut used = vec![false; current.len()];
    cached
        .iter()
        .map(|previous| {
            let matched = current.iter().enumerate().find_map(|(index, player)| {
                (!used[index] && same_player_key(previous, player)).then_some(index)
            });
            let matched = matched.or_else(|| {
                current.iter().enumerate().find_map(|(index, player)| {
                    (!used[index]
                        && previous.champion_id > 0
                        && previous.champion_id == player.champion_id)
                        .then_some(index)
                })
            });
            let Some(index) = matched else {
                return previous.clone();
            };
            used[index] = true;
            merge_cached_player(previous.clone(), current[index].clone())
        })
        .collect()
}

fn merge_fast_players(
    current: Vec<PlayerProfile>,
    cached: &[PlayerProfile],
    allow_index_fallback: bool,
) -> Vec<PlayerProfile> {
    let mut used = vec![false; cached.len()];
    current
        .into_iter()
        .enumerate()
        .map(|(index, player)| {
            let matched = cached
                .iter()
                .enumerate()
                .find_map(|(candidate_index, candidate)| {
                    (!used[candidate_index] && same_player_key(candidate, &player))
                        .then_some(candidate_index)
                });
            let matched = matched.or_else(|| {
                let candidate = cached.get(index)?;
                (allow_index_fallback
                    && !used[index]
                    && (!known_player_name(&player.game_name)
                        || player_id_quality(&player.puuid) < player_id_quality(&candidate.puuid)))
                .then_some(index)
            });
            let Some(candidate_index) = matched else {
                return player;
            };
            used[candidate_index] = true;
            merge_cached_player(cached[candidate_index].clone(), player)
        })
        .collect()
}

struct GameflowRosters {
    first: Vec<Value>,
    second: Vec<Value>,
    current_player_found: bool,
}

fn candidate_roster_is_better(
    candidate_count: usize,
    candidate_bot_count: usize,
    current_count: usize,
    current_bot_count: usize,
) -> bool {
    candidate_count > current_count
        || (candidate_count == current_count && candidate_bot_count > current_bot_count)
}

async fn live_client_all_game_data(config: &AppConfig) -> Option<Value> {
    if config.connection.kind == "ssh" {
        return None;
    }
    LIVE_CLIENT_HTTP
        .get(LIVE_CLIENT_DATA_URL)
        .send()
        .await
        .ok()?
        .error_for_status()
        .ok()?
        .json::<Value>()
        .await
        .ok()
}

fn champion_live_lookup(
    champions: &[ChampionOverview],
    champion_names: &HashMap<i32, String>,
) -> HashMap<String, i32> {
    let mut lookup = HashMap::new();
    for (id, name) in champion_names {
        lookup.insert(name.trim().to_lowercase(), *id);
    }
    for champion in champions {
        lookup.insert(champion.name.trim().to_lowercase(), champion.id);
        if !champion.alias.trim().is_empty() {
            let alias = champion.alias.trim().to_lowercase();
            lookup.insert(alias.clone(), champion.id);
            lookup.insert(format!("game_character_displayname_{alias}"), champion.id);
        }
    }
    lookup
}

fn live_champion_id(player: &Value, lookup: &HashMap<String, i32>) -> i32 {
    ["championName", "rawChampionName"]
        .into_iter()
        .filter_map(|key| player.get(key).and_then(Value::as_str))
        .map(|value| value.trim().to_lowercase())
        .find_map(|key| lookup.get(&key).copied())
        .unwrap_or_default()
}

fn split_riot_id(value: &str) -> (&str, &str) {
    value
        .rsplit_once('#')
        .map(|(name, tag)| (name.trim(), tag.trim()))
        .unwrap_or((value.trim(), ""))
}

fn normalize_live_client_player(
    player: &Value,
    side: &str,
    index: usize,
    champion_lookup: &HashMap<String, i32>,
) -> Value {
    let mut normalized = player.clone();
    let Some(object) = normalized.as_object_mut() else {
        return normalized;
    };
    let is_bot = player
        .get("isBot")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let riot_id = player
        .get("riotId")
        .or_else(|| player.get("summonerName"))
        .and_then(Value::as_str)
        .unwrap_or_default();
    let (riot_name, riot_tag) = split_riot_id(riot_id);
    let game_name = if is_bot {
        player
            .get("summonerName")
            .and_then(Value::as_str)
            .map(str::trim)
            .filter(|value| !value.is_empty())
            .unwrap_or(riot_name)
    } else {
        player
            .get("riotIdGameName")
            .and_then(Value::as_str)
            .map(str::trim)
            .filter(|value| !value.is_empty())
            .unwrap_or(riot_name)
    };
    let tag_line = player
        .get("riotIdTagLine")
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .unwrap_or(riot_tag);
    let champion_id = live_champion_id(player, champion_lookup);
    object.insert("gameName".to_string(), Value::String(game_name.to_string()));
    object.insert("tagLine".to_string(), Value::String(tag_line.to_string()));
    object.insert("championId".to_string(), Value::from(champion_id));
    object.insert(
        "assignedPosition".to_string(),
        player
            .get("position")
            .cloned()
            .unwrap_or_else(|| Value::String("unknown".to_string())),
    );
    object.insert(
        "teamId".to_string(),
        Value::from(if side == "ally" { 100 } else { 200 }),
    );
    if is_bot {
        let stable_bot_id = player
            .get("rawChampionName")
            .or_else(|| player.get("riotId"))
            .and_then(Value::as_str)
            .filter(|value| !value.trim().is_empty())
            .map(str::trim)
            .unwrap_or("bot");
        object.insert("isBot".to_string(), Value::Bool(true));
        object.insert(
            "botUuid".to_string(),
            Value::String(format!("{stable_bot_id}:{side}:{index}")),
        );
    }
    normalized
}

fn champ_select_team_members(session: &Value, key: &str) -> Vec<Value> {
    let mut members = session
        .get(key)
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    let actions = session
        .get("actions")
        .and_then(Value::as_array)
        .into_iter()
        .flatten()
        .flat_map(|turn| turn.as_array().into_iter().flatten())
        .collect::<Vec<_>>();

    for member in &mut members {
        let Some(cell_id) = member_field(member, "cellId").and_then(value_as_i64) else {
            continue;
        };
        let mut locked = None;
        let mut intent = None;
        for action in actions.iter().copied().filter(|action| {
            action.get("type").and_then(Value::as_str) == Some("pick")
                && action.get("actorCellId").and_then(value_as_i64) == Some(cell_id)
        }) {
            let champion_id = action
                .get("championId")
                .and_then(value_as_i64)
                .filter(|value| *value > 0);
            if action
                .get("completed")
                .and_then(Value::as_bool)
                .unwrap_or(false)
            {
                locked = champion_id.or(locked);
            } else if action
                .get("isInProgress")
                .and_then(Value::as_bool)
                .unwrap_or(false)
            {
                intent = champion_id.or(intent);
            } else if intent.is_none() {
                intent = champion_id;
            }
        }
        let current_champion = member_field(member, "championId")
            .and_then(value_as_i64)
            .unwrap_or_default();
        let current_intent = member_field(member, "championPickIntent")
            .and_then(value_as_i64)
            .unwrap_or_default();
        let Some(object) = member.as_object_mut() else {
            continue;
        };
        if current_champion <= 0 {
            if let Some(champion_id) = locked {
                object.insert("championId".to_string(), Value::from(champion_id));
            } else if current_intent <= 0
                && let Some(champion_id) = intent
            {
                object.insert("championPickIntent".to_string(), Value::from(champion_id));
            }
        }
    }
    members
}

fn stable_member_identity(member: &Value) -> bool {
    ["puuid", "obfuscatedPuuid", "summonerId"]
        .into_iter()
        .any(|key| {
            member_field(member, key)
                .and_then(normalized_lcu_id)
                .is_some()
        })
        || member_riot_identity(member).is_some()
}

fn merge_roster_topology_team(mut topology: Vec<Value>, dynamic: &[Value]) -> Vec<Value> {
    let mut used = vec![false; dynamic.len()];
    for (topology_index, member) in topology.iter_mut().enumerate() {
        let matched = dynamic.iter().enumerate().find_map(|(index, candidate)| {
            if used[index] {
                return None;
            }
            (same_lcu_identity(member, candidate) || same_roster_slot(member, candidate))
                .then_some(index)
        });
        let matched = matched.or_else(|| {
            let candidate = dynamic.get(topology_index)?;
            (!used[topology_index]
                && (!stable_member_identity(member) || !stable_member_identity(candidate)))
            .then_some(topology_index)
        });
        if let Some(index) = matched {
            used[index] = true;
            *member = merge_live_member(member, &dynamic[index]);
        }
    }
    topology
}

fn useful_member_value(key: &str, value: &Value) -> bool {
    if value.is_null() {
        return false;
    }
    if let Some(value) = value.as_str() {
        let value = value.trim();
        if value.is_empty() || value == "0" {
            return false;
        }
        if matches!(key, "gameName" | "displayName" | "summonerName" | "name")
            && value.eq_ignore_ascii_case("未知玩家")
        {
            return false;
        }
        if matches!(key, "assignedPosition" | "selectedPosition" | "position")
            && matches!(
                value.to_ascii_uppercase().as_str(),
                "UNKNOWN" | "NONE" | "INVALID"
            )
        {
            return false;
        }
    }
    if matches!(
        key,
        "championId" | "championPickIntent" | "profileIconId" | "summonerId" | "accountId"
    ) && value_as_i64(value).is_some_and(|value| value <= 0)
    {
        return false;
    }
    true
}

fn merge_live_member(base: &Value, live: &Value) -> Value {
    let mut merged = base.clone();
    let (Some(target), Some(source)) = (merged.as_object_mut(), live.as_object()) else {
        return live.clone();
    };
    for (key, value) in source {
        if useful_member_value(key, value) {
            target.insert(key.clone(), value.clone());
        }
    }
    merged
}

fn merge_live_team(base: &[Value], live: Vec<Value>) -> Vec<Value> {
    let live_is_topology = live.len() >= base.len();
    let primary = if live_is_topology { &live } else { base };
    let fallback = if live_is_topology { base } else { &live };
    let mut used = vec![false; fallback.len()];
    primary
        .iter()
        .map(|member| {
            let match_index = fallback.iter().enumerate().find_map(|(index, candidate)| {
                if used[index] {
                    return None;
                }
                (same_lcu_identity(member, candidate) || same_roster_slot(member, candidate))
                    .then_some(index)
            });
            let Some(index) = match_index else {
                return member.clone();
            };
            used[index] = true;
            if live_is_topology {
                merge_live_member(&fallback[index], member)
            } else {
                merge_live_member(member, &fallback[index])
            }
        })
        .collect()
}

fn live_client_rosters(
    data: &Value,
    current: Option<&Value>,
    champion_lookup: &HashMap<String, i32>,
    base: &GameflowRosters,
    allow_missing_current: bool,
    preserve_base_topology: bool,
) -> Option<GameflowRosters> {
    let players = data.get("allPlayers")?.as_array()?;
    let mut first = Vec::new();
    let mut second = Vec::new();
    for player in players {
        match player
            .get("team")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_ascii_uppercase()
            .as_str()
        {
            "ORDER" | "BLUE" => {
                let index = first.len();
                first.push(normalize_live_client_player(
                    player,
                    "ally",
                    index,
                    champion_lookup,
                ));
            }
            "CHAOS" | "RED" => {
                let index = second.len();
                second.push(normalize_live_client_player(
                    player,
                    "enemy",
                    index,
                    champion_lookup,
                ));
            }
            _ => {}
        }
    }
    if first.is_empty() && second.is_empty() {
        return None;
    }
    let identity = current.or_else(|| data.get("activePlayer"));
    let live = orient_rosters(
        GameflowRosters {
            first,
            second,
            current_player_found: false,
        },
        identity,
    );
    if current.is_some() && !allow_missing_current && !live.current_player_found {
        return None;
    }
    Some(GameflowRosters {
        first: if preserve_base_topology && !base.first.is_empty() {
            merge_roster_topology_team(base.first.clone(), &live.first)
        } else {
            merge_live_team(&base.first, live.first)
        },
        second: if preserve_base_topology && !base.second.is_empty() {
            merge_roster_topology_team(base.second.clone(), &live.second)
        } else {
            merge_live_team(&base.second, live.second)
        },
        current_player_found: live.current_player_found || base.current_player_found,
    })
}

async fn active_game_lobby(
    config: &AppConfig,
    client: &LcuClient,
    phase: &str,
) -> anyhow::Result<LiveLobby> {
    let (session_result, current_result, champion_result, queue_result, live_client_data) = tokio::join!(
        client.get::<Value>("/lol-gameflow/v1/session"),
        client.current_summoner(),
        tokio::time::timeout(Duration::from_secs(2), champion_catalog(config)),
        tokio::time::timeout(Duration::from_secs(2), queue_catalog(config)),
        live_client_all_game_data(config),
    );
    // During spectating the gameflow session can briefly return an error or an
    // empty shell while the spectator service already has the live roster.
    // Keep the metadata path available instead of failing the whole live view.
    let session = session_result.unwrap_or_else(|error| {
        tracing::debug!(%error, "gameflow session unavailable; trying spectator metadata");
        Value::Object(Default::default())
    });
    let current = current_result.ok().map(|value| {
        value
            .as_array()
            .and_then(|values| values.first())
            .cloned()
            .unwrap_or(value)
    });
    let queue_names = queue_result.ok().and_then(Result::ok).unwrap_or_default();
    let champions = champion_result
        .ok()
        .and_then(Result::ok)
        .unwrap_or_default();
    let champion_names = champions
        .iter()
        .map(|champion| (champion.id, champion.name.clone()))
        .collect::<HashMap<_, _>>();
    let champion_lookup = champion_live_lookup(&champions, &champion_names);
    let session_queue_id = session
        .pointer("/gameData/queue/id")
        .or_else(|| session.pointer("/gameData/queueId"))
        .and_then(value_as_i64)
        .unwrap_or_default();
    let live_mode = live_client_data
        .as_ref()
        .and_then(|data| data.pointer("/gameData/gameMode"))
        .and_then(Value::as_str)
        .unwrap_or_default();
    let session_raw_mode = session
        .pointer("/gameData/queue/gameMode")
        .or_else(|| session.pointer("/gameData/gameMode"))
        .and_then(Value::as_str)
        .filter(|mode| !mode.trim().is_empty())
        .unwrap_or(live_mode);
    let is_custom_game = is_custom_session(
        &session,
        session_queue_id,
        session_raw_mode,
        queue_names
            .get(&session_queue_id)
            .map(String::as_str)
            .unwrap_or_default(),
    );
    let custom_lobby = if is_custom_game {
        client.lobby().await.ok()
    } else {
        None
    };
    let mut game_id = session
        .pointer("/gameData/gameId")
        .and_then(value_as_i64)
        .filter(|id| *id > 0);
    let mut rosters = gameflow_rosters(&session, current.as_ref(), is_custom_game);
    if let Some(custom_lobby) = custom_lobby.as_ref() {
        let mut custom_rosters =
            orient_rosters(custom_lobby_rosters(custom_lobby), current.as_ref());
        if custom_roster_is_authoritative(&custom_rosters, &rosters, current.as_ref()) {
            custom_rosters.first = merge_roster_topology_team(custom_rosters.first, &rosters.first);
            custom_rosters.second =
                merge_roster_topology_team(custom_rosters.second, &rosters.second);
            rosters = custom_rosters;
        }
    }
    if let Some(data) = live_client_data.as_ref()
        && let Some(live_rosters) = live_client_rosters(
            data,
            current.as_ref(),
            &champion_lookup,
            &rosters,
            is_spectator_phase(phase),
            is_custom_game,
        )
    {
        rosters = live_rosters;
    }

    // The lobby endpoint disappears as soon as a custom game starts. Keep the
    // complete ChampSelect snapshot (including bot seats) as the authoritative
    // fallback when gameflow exposes only the human participant for a moment.
    if !is_spectator_phase(phase) && rosters.first.len() + rosters.second.len() < 10 {
        if let Some(mut cached) = LAST_CHAMP_SELECT_LOBBY.read().await.clone() {
            let cached_count = cached.ally.len() + cached.enemy.len();
            let cached_is_custom = cached.queue_id == 0 || is_custom_mode_label(&cached.game_mode);
            let cache_matches_game = game_id
                .map(|id| cached.id == id.to_string())
                .unwrap_or(false);
            if cached_count > rosters.first.len() + rosters.second.len()
                && (is_custom_game || cached_is_custom)
                && cached
                    .ally
                    .iter()
                    .chain(&cached.enemy)
                    .any(|player| player.is_bot)
                && cache_matches_game
                && live_lobby_owner_matches(current.as_ref()).await
            {
                cached.phase = phase.to_string();
                cached.generated_at = Utc::now();
                cached.is_fixture = false;
                *LAST_ACTIVE_GAME_LOBBY.write().await = Some(cached.clone());
                return Ok(cached);
            }
        }
    }

    let mut spectator_data = None;
    // During spectating, gameflow/session can be an empty shell or retain a stale
    // partial roster while the spectator service already has the authoritative players.
    let roster_count = rosters.first.len() + rosters.second.len();
    if (is_spectator_phase(phase) || !is_custom_game)
        && (is_spectator_phase(phase) || !rosters.current_player_found || roster_count < 10)
        && let Some(metadata) = spectator_metadata(client).await
    {
        spectator_data = Some(metadata.clone());
        game_id = game_id.or_else(|| {
            metadata
                .get("gameId")
                .or_else(|| metadata.pointer("/gameData/gameId"))
                .and_then(value_as_i64)
                .filter(|id| *id > 0)
        });
        let spectator = spectator_rosters(&metadata);
        let spectator_count = spectator.first.len() + spectator.second.len();
        if spectator_count > 0
            && (spectator_count >= 10
                || spectator_count > roster_count
                || (spectator_count == roster_count && spectator_count >= 2))
        {
            rosters = spectator;
        }
    }
    let spectator_roster_available = spectator_data.as_ref().is_some_and(|metadata| {
        let spectator = spectator_rosters(metadata);
        !spectator.first.is_empty() || !spectator.second.is_empty()
    });
    let spectator_view =
        is_spectator_phase(phase) || (spectator_roster_available && !rosters.current_player_found);
    let display_phase = if spectator_view {
        "WatchInProgress"
    } else {
        phase
    };
    if rosters.first.is_empty() && rosters.second.is_empty() {
        return Ok(cached_lobby_for_phase(display_phase, game_id)
            .await
            .unwrap_or_else(|| {
                let mut lobby = empty_live_lobby(display_phase);
                if let Some(game_id) = game_id {
                    lobby.id = game_id.to_string();
                }
                lobby
            }));
    }

    let mut first = rosters
        .first
        .iter()
        .enumerate()
        .map(|(index, member)| participant(member, "ally", index, &champion_names))
        .collect::<Vec<_>>();
    let mut second = rosters
        .second
        .iter()
        .enumerate()
        .map(|(index, member)| participant(member, "enemy", index, &champion_names))
        .collect::<Vec<_>>();
    apply_premade_groups(&mut first, &rosters.first);
    apply_premade_groups(&mut second, &rosters.second);
    let first_count = first.len();
    let mut all_players = first;
    all_players.extend(second);
    let mut enriched = enrich_players(
        client,
        all_players,
        &champion_names,
        &queue_names,
        true,
        current.as_ref(),
    )
    .await;
    let enemy = enriched.split_off(first_count);
    let ally = enriched;

    let queue_id = session
        .pointer("/gameData/queue/id")
        .or_else(|| session.pointer("/gameData/queueId"))
        .and_then(value_as_i64)
        .or_else(|| {
            spectator_data.as_ref().and_then(|metadata| {
                metadata
                    .get("queueId")
                    .or_else(|| metadata.get("gameQueueConfigId"))
                    .or_else(|| metadata.pointer("/gameData/queueId"))
                    .or_else(|| metadata.pointer("/gameData/queue/id"))
                    .and_then(value_as_i64)
            })
        })
        .unwrap_or_default() as i32;
    let raw_mode = session
        .pointer("/gameData/queue/gameMode")
        .or_else(|| session.pointer("/gameData/gameMode"))
        .and_then(Value::as_str)
        .or_else(|| {
            spectator_data.as_ref().and_then(|metadata| {
                metadata
                    .get("gameMode")
                    .or_else(|| metadata.pointer("/gameData/gameMode"))
                    .and_then(Value::as_str)
            })
        })
        .unwrap_or_default();
    let game_mode = queue_names
        .get(&(queue_id as i64))
        .cloned()
        .unwrap_or_else(|| queue_name(queue_id as i64, raw_mode));
    let ally_label = if spectator_view {
        "蓝方阵容"
    } else {
        "我方阵容"
    };
    let enemy_label = if spectator_view {
        "红方阵容"
    } else {
        "敌方阵容"
    };
    let ally_summary = summarize_team("ally", &ally);
    let enemy_summary = summarize_team("enemy", &enemy);
    let mut lobby = LiveLobby {
        id: game_id
            .map(|id| id.to_string())
            .unwrap_or_else(|| format!("live-{phase}-{}", Utc::now().timestamp())),
        queue_id,
        game_mode,
        phase: display_phase.to_string(),
        ally_summary: ally_summary.clone(),
        enemy_summary: enemy_summary.clone(),
        layout_kind: "classic".to_string(),
        teams: vec![
            LiveTeam {
                id: "ally".to_string(),
                label: ally_label.to_string(),
                side: "ally".to_string(),
                players: ally.clone(),
                summary: Some(ally_summary),
            },
            LiveTeam {
                id: "enemy".to_string(),
                label: enemy_label.to_string(),
                side: "enemy".to_string(),
                players: enemy.clone(),
                summary: Some(enemy_summary),
            },
        ],
        ally,
        enemy,
        generated_at: Utc::now(),
        recent_match: None,
        is_fixture: false,
    };
    inject_current_player(
        &mut lobby,
        current.as_ref(),
        &champion_names,
        spectator_view,
    );
    if live_lobby_owner_matches(current.as_ref()).await {
        let previous = LAST_ACTIVE_GAME_LOBBY
            .read()
            .await
            .clone()
            .filter(|cached| exact_same_numeric_lobby(&lobby, cached))
            .or_else(|| {
                LAST_CHAMP_SELECT_LOBBY
                    .try_read()
                    .ok()
                    .and_then(|cached| cached.clone())
                    .filter(|cached| exact_same_numeric_lobby(&lobby, cached))
            });
        if let Some(previous) = previous.as_ref() {
            preserve_same_game_roster_order_at_end(&mut lobby, previous);
            preserve_same_game_premades(&mut lobby, previous);
        }
        *LAST_ACTIVE_GAME_LOBBY.write().await = Some(lobby.clone());
    }
    Ok(lobby)
}

fn gameflow_rosters(session: &Value, current: Option<&Value>, custom: bool) -> GameflowRosters {
    let mut first = roster_array(session, "teamOne")
        .into_iter()
        .enumerate()
        .map(|(index, member)| normalize_gameflow_member(&member, "ally", index))
        .collect::<Vec<_>>();
    let mut second = roster_array(session, "teamTwo")
        .into_iter()
        .enumerate()
        .map(|(index, member)| normalize_gameflow_member(&member, "enemy", index))
        .collect::<Vec<_>>();
    let selections = session
        .pointer("/gameData/playerChampionSelections")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default()
        .into_iter()
        .enumerate()
        .map(|(index, selection)| {
            let side = if index < 5 { "ally" } else { "enemy" };
            normalize_gameflow_member(&selection, side, index % 5)
        })
        .collect::<Vec<_>>();
    // Gameflow fills teamOne/teamTwo asynchronously at game start. Keep the
    // real entries, but use the ten champion selections to fill a missing side
    // instead of showing an empty opponent until the next event.
    if !custom && selections.len() == 10 {
        first = fill_roster_side(first, &selections[..5], 5);
        second = fill_roster_side(second, &selections[5..], 5);
    }

    orient_rosters(
        GameflowRosters {
            first,
            second,
            current_player_found: false,
        },
        current,
    )
}

/// Custom lobbies expose the actual seat topology through `/lol-lobby/v2/lobby`.
/// Gameflow's ten `playerChampionSelections` entries are stale/fixed-size data
/// and must never manufacture players for asymmetric rooms such as 4v2.
fn custom_roster_is_authoritative(
    candidate: &GameflowRosters,
    fallback: &GameflowRosters,
    current: Option<&Value>,
) -> bool {
    let candidate_count = candidate.first.len() + candidate.second.len();
    if candidate_count == 0 {
        return false;
    }
    let candidate_has_current = current.is_some_and(|identity| {
        candidate
            .first
            .iter()
            .chain(&candidate.second)
            .any(|member| same_lcu_identity(member, identity))
    });
    let candidate_bots = candidate
        .first
        .iter()
        .chain(&candidate.second)
        .filter(|member| is_bot_value(member))
        .count();
    let fallback_count = fallback.first.len() + fallback.second.len();
    (candidate_has_current && candidate_count > 1)
        || candidate_bots > 0
        || candidate_count >= fallback_count
}

fn normalize_gameflow_member(member: &Value, side: &str, index: usize) -> Value {
    let mut normalized = member.clone();
    let is_bot = is_bot_value(&normalized);
    let Some(object) = normalized.as_object_mut() else {
        return normalized;
    };
    if !object.contains_key("championId") {
        if let Some(champion_id) = member.get("botChampionId").cloned() {
            object.insert("championId".to_string(), champion_id);
        } else if let Some(champion_id) = member.pointer("/playerSlots/0/championId").cloned() {
            object.insert("championId".to_string(), champion_id);
        }
    }
    if !object.contains_key("assignedPosition") {
        if let Some(position) = member.get("botPosition").cloned() {
            object.insert("assignedPosition".to_string(), position);
        }
    }
    if is_bot && object.get("isBot").and_then(Value::as_bool) != Some(true) {
        object.insert("isBot".to_string(), Value::Bool(true));
    }
    if is_bot && !object.contains_key("puuid") {
        object.insert(
            "puuid".to_string(),
            Value::String(format!("{side}-bot-{index}")),
        );
    }
    normalized
}

fn fill_roster_side(real: Vec<Value>, selections: &[Value], max_len: usize) -> Vec<Value> {
    let mut merged = real;
    for selection in selections {
        if merged.len() >= max_len {
            break;
        }
        if merged.iter().any(|member| {
            same_lcu_identity(member, selection) || same_roster_slot(member, selection)
        }) {
            continue;
        }
        merged.push(selection.clone());
    }
    merged
}

fn same_roster_slot(member: &Value, current: &Value) -> bool {
    let member_cell = member_field(member, "cellId").and_then(value_as_i64);
    let current_cell = member_field(current, "cellId").and_then(value_as_i64);
    if member_cell
        .zip(current_cell)
        .is_some_and(|(member, current)| member >= 0 && member == current)
    {
        return true;
    }
    let member_champion = member_field(member, "championId").and_then(value_as_i64);
    let current_champion = member_field(current, "championId").and_then(value_as_i64);
    member_champion
        .zip(current_champion)
        .is_some_and(|(member, current)| member > 0 && member == current)
}

fn orient_rosters(mut rosters: GameflowRosters, current: Option<&Value>) -> GameflowRosters {
    let current_in_first = current.is_some_and(|identity| {
        rosters
            .first
            .iter()
            .any(|member| same_lcu_identity(member, identity))
    });
    let current_in_second = current.is_some_and(|identity| {
        rosters
            .second
            .iter()
            .any(|member| same_lcu_identity(member, identity))
    });
    if current_in_second && !current_in_first {
        std::mem::swap(&mut rosters.first, &mut rosters.second);
    }
    rosters.current_player_found = current_in_first || current_in_second;
    rosters
}

fn custom_lobby_rosters(lobby: &Value) -> GameflowRosters {
    let game_config = lobby.get("gameConfig").unwrap_or(lobby);
    let first = custom_team_array(game_config, &["customTeam100", "team100", "blueTeam"])
        .into_iter()
        .enumerate()
        .map(|(index, member)| normalize_custom_member(&member, "ally", index, 100))
        .collect();
    let second = custom_team_array(game_config, &["customTeam200", "team200", "redTeam"])
        .into_iter()
        .enumerate()
        .map(|(index, member)| normalize_custom_member(&member, "enemy", index, 200))
        .collect();
    GameflowRosters {
        first,
        second,
        current_player_found: false,
    }
}

fn custom_team_array(value: &Value, keys: &[&str]) -> Vec<Value> {
    keys.iter()
        .find_map(|key| value.get(*key).and_then(value_array_like))
        .unwrap_or_default()
}

fn normalize_custom_member(member: &Value, side: &str, index: usize, team_id: i64) -> Value {
    let mut normalized = member.clone();
    let is_bot = is_bot_value(&normalized);
    let Some(object) = normalized.as_object_mut() else {
        return normalized;
    };
    if !object.contains_key("teamId") {
        object.insert("teamId".to_string(), Value::from(team_id));
    }
    if !object.contains_key("championId") {
        if let Some(champion_id) = member.get("botChampionId").cloned() {
            object.insert("championId".to_string(), champion_id);
        } else if let Some(champion_id) = member.pointer("/playerSlots/0/championId").cloned() {
            object.insert("championId".to_string(), champion_id);
        }
    }
    if !object.contains_key("assignedPosition") {
        if let Some(position) = member.get("botPosition").cloned() {
            object.insert("assignedPosition".to_string(), position);
        }
    }
    if !object.contains_key("profileIconId") {
        if let Some(icon_id) = member.get("summonerIconId").cloned() {
            object.insert("profileIconId".to_string(), icon_id);
        }
    }
    if is_bot && object.get("isBot").and_then(Value::as_bool) != Some(true) {
        object.insert("isBot".to_string(), Value::Bool(true));
    }
    if is_bot && !object.contains_key("puuid") {
        object.insert(
            "puuid".to_string(),
            Value::String(format!("{side}-bot-{index}")),
        );
    }
    normalized
}

fn contains_hidden_match_label(value: &str) -> bool {
    let value = value.trim().to_lowercase();
    ["训练", "自定义", "practice", "tutorial", "custom"]
        .iter()
        .any(|marker| value.contains(marker))
}

fn is_custom_mode_label(value: &str) -> bool {
    contains_hidden_match_label(value)
        || value.trim().eq_ignore_ascii_case("custom")
        || value.trim().eq_ignore_ascii_case("customgame")
}

/// 国服自定义/训练队列的 ID 会随客户端版本变化；0 和 3140 是目前
/// LCU 在自定义人机中常见的值，模式字符串仍是主要判据。
fn is_custom_queue_id(queue_id: i64) -> bool {
    matches!(queue_id, 0 | 3140)
}

fn is_custom_session(session: &Value, queue_id: i64, raw_mode: &str, queue_name: &str) -> bool {
    session
        .pointer("/gameData/isCustomGame")
        .and_then(Value::as_bool)
        .unwrap_or(false)
        || is_custom_queue_id(queue_id)
        || is_custom_mode_label(raw_mode)
        || is_custom_mode_label(queue_name)
        || session
            .pointer("/gameData/queue/isCustom")
            .and_then(Value::as_bool)
            .unwrap_or(false)
}

fn is_hidden_history_game(game: &Value, queue_names: &HashMap<i64, String>) -> bool {
    let duration_seconds = game
        .get("gameDuration")
        .and_then(value_as_i64)
        .unwrap_or_default();
    if duration_seconds < 60 {
        return true;
    }
    let ended_early = game
        .get("gameEndedInEarlySurrender")
        .and_then(Value::as_bool)
        .unwrap_or(false)
        || game
            .get("participants")
            .and_then(Value::as_array)
            .is_some_and(|participants| {
                participants.iter().any(|participant| {
                    participant
                        .get("gameEndedInEarlySurrender")
                        .and_then(Value::as_bool)
                        .unwrap_or(false)
                })
            });
    if ended_early {
        return true;
    }
    if ["endOfGameResult", "gameEndReason", "terminationReason"]
        .iter()
        .filter_map(|key| game.get(key).and_then(Value::as_str))
        .map(|value| value.to_ascii_uppercase())
        .any(|value| {
            value.contains("ABORT")
                || value.contains("TOOFEWPLAYERS")
                || value.contains("EARLYEXIT")
        })
    {
        return true;
    }
    let queue_id = game
        .get("queueId")
        .and_then(value_as_i64)
        .unwrap_or_default();
    if matches!(queue_id, 0 | 2000 | 2010 | 2020 | 3140) {
        return true;
    }
    let queue_name = queue_name_for_game(game, queue_names);
    if contains_hidden_match_label(&queue_name) {
        return true;
    }
    [
        "queueName",
        "queueDescription",
        "gameModeName",
        "gameMode",
        "gameType",
        "mapName",
        "status",
        "result",
    ]
    .iter()
    .filter_map(|key| game.get(key).and_then(Value::as_str))
    .any(contains_hidden_match_label)
}

/// Whether a parsed match belongs to the records hidden by the user setting.
/// Keep this predicate in the backend so live, cached, and fixture responses agree.
pub fn is_hidden_match(summary: &MatchSummary) -> bool {
    summary.duration_minutes == 0
        || matches!(summary.result.as_str(), "未完成" | "待定")
        || contains_hidden_match_label(&summary.queue_name)
}

fn roster_array(session: &Value, name: &str) -> Vec<Value> {
    [
        session.pointer(&format!("/gameData/{name}")),
        session.get(name),
    ]
    .into_iter()
    .flatten()
    .find_map(value_array_like)
    .unwrap_or_default()
}

fn spectator_rosters(metadata: &Value) -> GameflowRosters {
    let team_one = spectator_array_at(
        metadata,
        &[
            "/teamOne",
            "/gameData/teamOne",
            "/gameData/playerRoster/teamOne",
            "/gameData/playerRoster/blueTeam",
            "/gameData/playerRoster/blue",
            "/gameData/teams/blue",
            "/blueTeam",
            "/bluePlayers",
            "/playerRoster/blue",
            "/teams/blue",
        ],
    );
    let team_two = spectator_array_at(
        metadata,
        &[
            "/teamTwo",
            "/gameData/teamTwo",
            "/gameData/playerRoster/teamTwo",
            "/gameData/playerRoster/redTeam",
            "/gameData/playerRoster/red",
            "/gameData/teams/red",
            "/redTeam",
            "/redPlayers",
            "/playerRoster/red",
            "/teams/red",
        ],
    );
    let participants = spectator_array_at(
        metadata,
        &[
            "/participants",
            "/players",
            "/playerRoster",
            "/playerRoster/players",
            "/playerRoster/participants",
            "/gameData/participants",
            "/gameData/players",
            "/gameData/playerRoster",
            "/gameData/playerRoster/players",
            "/gameData/playerRoster/participants",
        ],
    );
    // Some client versions expose one complete team plus a participant list,
    // while others expose two team arrays directly. Seed both forms and fill
    // missing/partial sides from participants without duplicating identities.
    let mut first = team_one;
    let mut second = team_two;
    for participant in participants {
        let team_id = spectator_team_id(&participant);
        if matches!(team_id, 100 | 1) {
            if !first
                .iter()
                .any(|member| same_lcu_identity(member, &participant) || member == &participant)
            {
                first.push(participant);
            }
        } else if matches!(team_id, 200 | 2) {
            if !second
                .iter()
                .any(|member| same_lcu_identity(member, &participant) || member == &participant)
            {
                second.push(participant);
            }
        }
    }
    GameflowRosters {
        first,
        second,
        current_player_found: false,
    }
}

async fn spectator_metadata(client: &LcuClient) -> Option<Value> {
    // The current client has used both metadata paths across patches. Try the
    // authoritative spectator endpoint first, then the game wrapper used by
    // older clients; malformed/empty responses are ignored.
    let mut fallback = None;
    for endpoint in [
        "/lol-spectator/v1/spectator/metadata",
        "/lol-spectator/v1/spectator/game",
    ] {
        if let Ok(value) = client.get::<Value>(endpoint).await {
            if value.is_null() {
                continue;
            }
            let rosters = spectator_rosters(&value);
            if !rosters.first.is_empty() || !rosters.second.is_empty() {
                return Some(value);
            }
            // Preserve a non-empty metadata shell (for example one containing
            // only gameId) if every endpoint lacks a usable roster.
            if fallback.is_none() && value.as_object().is_some_and(|object| !object.is_empty()) {
                fallback = Some(value);
            }
        }
    }
    fallback
}

fn spectator_array_at(metadata: &Value, paths: &[&str]) -> Vec<Value> {
    paths
        .iter()
        .filter_map(|path| metadata.pointer(path))
        .find_map(|value| value_array_like(value).filter(|values| !values.is_empty()))
        .unwrap_or_default()
}

fn value_array_like(value: &Value) -> Option<Vec<Value>> {
    if let Some(values) = value.as_array() {
        return Some(values.clone());
    }
    ["players", "members", "participants", "entries", "summoners"]
        .into_iter()
        .find_map(|key| value.get(key).and_then(Value::as_array).cloned())
}

fn spectator_team_id(participant: &Value) -> i64 {
    let team = participant
        .get("teamId")
        .or_else(|| participant.get("teamID"))
        .or_else(|| participant.get("team_id"))
        .or_else(|| participant.pointer("/team/id"))
        .or_else(|| participant.pointer("/team/teamId"))
        .or_else(|| participant.pointer("/team/idValue"))
        .or_else(|| participant.get("team"))
        .or_else(|| participant.pointer("/summoner/teamId"))
        .or_else(|| participant.pointer("/player/teamId"));
    let numeric = team.and_then(value_as_i64).unwrap_or_default();
    if numeric != 0 {
        return numeric;
    }
    team.and_then(Value::as_str)
        .map(|value| match value.to_ascii_lowercase().as_str() {
            "blue" | "teamone" | "ally" | "100" | "1" => 100,
            "red" | "teamtwo" | "enemy" | "200" | "2" => 200,
            _ => 0,
        })
        .unwrap_or_default()
}

fn same_lcu_identity(member: &Value, current: &Value) -> bool {
    ["puuid", "summonerId"].into_iter().any(|key| {
        match (member_field(member, key), member_field(current, key)) {
            (Some(member), Some(current)) => normalized_lcu_id(member)
                .zip(normalized_lcu_id(current))
                .is_some_and(|(member, current)| member == current),
            _ => false,
        }
    }) || match (
        member_field(member, "obfuscatedPuuid"),
        member_field(current, "obfuscatedPuuid"),
    ) {
        (Some(member), Some(current)) => deobfuscate_puuid(member)
            .zip(deobfuscate_puuid(current))
            .is_some_and(|(member, current)| member == current),
        _ => false,
    } || member_riot_identity(member)
        .zip(member_riot_identity(current))
        .is_some_and(|((member_name, member_tag), (current_name, current_tag))| {
            member_name.eq_ignore_ascii_case(&current_name)
                && (member_tag.is_empty()
                    || current_tag.is_empty()
                    || member_tag.eq_ignore_ascii_case(&current_tag))
        })
}

fn member_riot_identity(member: &Value) -> Option<(String, String)> {
    let raw_name = [
        "gameName",
        "riotIdGameName",
        "displayName",
        "summonerName",
        "name",
        "riotId",
    ]
    .into_iter()
    .find_map(|key| member_field(member, key).and_then(Value::as_str))?
    .trim();
    let (parsed_name, parsed_tag) = split_riot_id(raw_name);
    if parsed_name.is_empty() || parsed_name.eq_ignore_ascii_case("未知玩家") {
        return None;
    }
    let tag = ["tagLine", "riotIdTagLine"]
        .into_iter()
        .find_map(|key| member_field(member, key).and_then(Value::as_str))
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .unwrap_or(parsed_tag);
    Some((parsed_name.to_string(), tag.to_string()))
}

fn normalized_lcu_id(value: &Value) -> Option<String> {
    value
        .as_str()
        .map(ToString::to_string)
        .or_else(|| value.as_i64().map(|value| value.to_string()))
        .filter(|value| !value.is_empty() && value != "0")
}

fn is_numeric_lcu_id(value: &str) -> bool {
    !value.is_empty() && value.chars().all(|character| character.is_ascii_digit())
}

const PUUID_OBFUSCATION_KEY: [u8; 16] =
    *b"\x81\x70\x76\xa9\xf4\x51\x50\x9b\x95\x98\x68\x13\xce\x91\x17\xe7";

fn deobfuscate_puuid(value: &Value) -> Option<String> {
    let raw = parse_uuid_bytes(value.as_str()?)?;
    let decrypted: [u8; 16] =
        std::array::from_fn(|index| raw[index] ^ PUUID_OBFUSCATION_KEY[index]);
    if decrypted[6] >> 4 != 5 || decrypted[8] >> 6 != 0b10 {
        return None;
    }
    Some(format_uuid_bytes(&decrypted))
}

fn parse_uuid_bytes(value: &str) -> Option<[u8; 16]> {
    let hex = value
        .trim()
        .chars()
        .filter(|character| *character != '-')
        .collect::<String>();
    if hex.len() != 32 {
        return None;
    }
    let mut output = [0u8; 16];
    for index in 0..16 {
        output[index] = u8::from_str_radix(&hex[index * 2..index * 2 + 2], 16).ok()?;
    }
    Some(output)
}

fn format_uuid_bytes(bytes: &[u8; 16]) -> String {
    let mut output = String::with_capacity(36);
    for (index, byte) in bytes.iter().enumerate() {
        if matches!(index, 4 | 6 | 8 | 10) {
            output.push('-');
        }
        output.push_str(&format!("{byte:02x}"));
    }
    output
}

async fn cached_lobby_for_phase(phase: &str, game_id: Option<i64>) -> Option<LiveLobby> {
    let active = LAST_ACTIVE_GAME_LOBBY.read().await.clone();
    let mut cached =
        active.filter(|lobby| game_id.is_none_or(|game_id| lobby.id == game_id.to_string()));
    if cached.is_none() && !is_spectator_phase(phase) {
        cached = LAST_CHAMP_SELECT_LOBBY
            .read()
            .await
            .clone()
            .filter(|lobby| game_id.is_none_or(|game_id| lobby.id == game_id.to_string()));
    }
    cached.map(|mut lobby| {
        lobby.phase = phase.to_string();
        lobby.generated_at = Utc::now();
        lobby
    })
}

pub async fn cached_champ_select_lobby() -> Option<LiveLobby> {
    LAST_CHAMP_SELECT_LOBBY.read().await.clone()
}

pub async fn send_in_game_chat(lines: &[String], interval_ms: u64) -> anyhow::Result<()> {
    crate::game_input::send_in_game_chat(lines, interval_ms).await
}

fn empty_live_lobby(phase: &str) -> LiveLobby {
    let ally = Vec::new();
    let enemy = Vec::new();
    LiveLobby {
        id: format!("live-{phase}-{}", Utc::now().timestamp()),
        queue_id: 0,
        game_mode: match phase {
            "WatchInProgress" | "Spectating" | "Watching" => "观战 · LCU 状态".to_string(),
            "InProgress" | "GameStart" => "游戏进行中 · LCU 状态".to_string(),
            _ => "结算中 · LCU 状态".to_string(),
        },
        phase: phase.to_string(),
        ally_summary: summarize_team("ally", &ally),
        enemy_summary: summarize_team("enemy", &enemy),
        layout_kind: "generic".to_string(),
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
        is_fixture: false,
    }
}

/// Performs at most one ready-check/action transition. Repeated calls are safe because
/// completed actions are ignored and a candidate is never selected twice in one session.
pub async fn automation_once(config: &AppConfig) -> anyhow::Result<Vec<AutomationAction>> {
    let _guard = AUTOMATION_RUN_LOCK.lock().await;
    automation_once_inner(config).await
}

async fn automation_once_inner(config: &AppConfig) -> anyhow::Result<Vec<AutomationAction>> {
    let client = client(config).await?;
    let phase = client.gameflow_phase().await?.trim().to_string();
    if phase == "ReadyCheck" {
        if !config.automation.auto_accept {
            return Ok(vec![AutomationAction {
                action_type: "accept".to_string(),
                action_id: 0,
                champion_id: 0,
                executed: false,
                reason: "自动接受未开启".to_string(),
            }]);
        }
        if config.automation.advisory_mode {
            return Ok(vec![AutomationAction {
                action_type: "accept".to_string(),
                action_id: 0,
                champion_id: 0,
                executed: false,
                reason: "建议模式：不会接受队列".to_string(),
            }]);
        }
        let delay_seconds = config.automation.auto_accept_delay_seconds.min(5);
        if delay_seconds > 0 {
            tokio::time::sleep(Duration::from_secs(delay_seconds)).await;
            if client.gameflow_phase().await?.trim() != "ReadyCheck" {
                return Ok(vec![AutomationAction {
                    action_type: "accept".to_string(),
                    action_id: 0,
                    champion_id: 0,
                    executed: false,
                    reason: format!("等待 {delay_seconds} 秒后队列确认已结束，未执行接受"),
                }]);
            }
        }
        let ready_check = client.ready_check().await?;
        match ready_check
            .get("playerResponse")
            .and_then(Value::as_str)
            .unwrap_or_default()
        {
            "Declined" => {
                return Ok(vec![AutomationAction {
                    action_type: "accept".to_string(),
                    action_id: 0,
                    champion_id: 0,
                    executed: false,
                    reason: "已手动拒绝本次对局，不执行自动接受".to_string(),
                }]);
            }
            "Accepted" => {
                return Ok(vec![AutomationAction {
                    action_type: "accept".to_string(),
                    action_id: 0,
                    champion_id: 0,
                    executed: false,
                    reason: "本次对局已经接受，无需重复操作".to_string(),
                }]);
            }
            _ => {}
        }
        client.accept_ready_check().await?;
        return Ok(vec![AutomationAction {
            action_type: "accept".to_string(),
            action_id: 0,
            champion_id: 0,
            executed: true,
            reason: if delay_seconds > 0 {
                format!("等待 {delay_seconds} 秒后已接受队列")
            } else {
                "已接受队列".to_string()
            },
        }]);
    }
    if phase != "ChampSelect" {
        return Ok(Vec::new());
    }

    let session = client.champ_select_session().await?;
    let local_cell = session
        .get("localPlayerCellId")
        .and_then(Value::as_i64)
        .unwrap_or(-1);
    if local_cell < 0 {
        return Ok(Vec::new());
    }
    let occupied = occupied_champions(&session);
    let action_values = session
        .get("actions")
        .and_then(Value::as_array)
        .into_iter()
        .flatten()
        .flat_map(Value::as_array)
        .flatten()
        .cloned()
        .collect::<Vec<_>>();
    for action in action_values {
        if action.get("actorCellId").and_then(Value::as_i64) != Some(local_cell)
            || action
                .get("completed")
                .and_then(Value::as_bool)
                .unwrap_or(false)
        {
            continue;
        }
        let action_type = action
            .get("type")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string();
        let candidates = match action_type.as_str() {
            "pick" if config.automation.auto_pick => config.automation.pick_champion_ids.clone(),
            "ban" if config.automation.auto_ban => config.automation.ban_champion_ids.clone(),
            _ => continue,
        };
        let Some(champion_id) = candidates
            .iter()
            .copied()
            .find(|id| *id > 0 && !occupied.contains(id))
        else {
            return Ok(vec![AutomationAction {
                action_type,
                action_id: action_id(&action),
                champion_id: 0,
                executed: false,
                reason: "候选列表为空，或候选英雄已被占用".to_string(),
            }]);
        };
        let id = action_id(&action);
        if config.automation.advisory_mode {
            return Ok(vec![AutomationAction {
                action_type,
                action_id: id,
                champion_id,
                executed: false,
                reason: "建议模式：已生成动作，不会写入客户端".to_string(),
            }]);
        }
        client.complete_champ_select_action(id, champion_id).await?;
        return Ok(vec![AutomationAction {
            action_type,
            action_id: id,
            champion_id,
            executed: true,
            reason: "已提交 LCU action".to_string(),
        }]);
    }
    Ok(Vec::new())
}

fn action_id(action: &Value) -> i64 {
    action
        .get("id")
        .and_then(Value::as_i64)
        .or_else(|| {
            action
                .get("id")
                .and_then(Value::as_str)
                .and_then(|value| value.parse().ok())
        })
        .unwrap_or_default()
}

fn occupied_champions(session: &Value) -> std::collections::HashSet<i32> {
    let mut occupied = std::collections::HashSet::new();
    for key in ["myTeam", "theirTeam"] {
        if let Some(members) = session.get(key).and_then(Value::as_array) {
            occupied.extend(
                members
                    .iter()
                    .filter_map(|member| member.get("championId").and_then(Value::as_i64))
                    .filter(|id| *id > 0)
                    .map(|id| id as i32),
            );
        }
    }
    if let Some(bans) = session.pointer("/bans/champions").and_then(Value::as_array) {
        occupied.extend(
            bans.iter()
                .filter_map(Value::as_i64)
                .filter(|id| *id > 0)
                .map(|id| id as i32),
        );
    }
    occupied
}

fn is_bot_value(value: &Value) -> bool {
    value.get("isBot").and_then(Value::as_bool).unwrap_or(false)
        || value.get("bot").and_then(Value::as_bool).unwrap_or(false)
        || value
            .get("botId")
            .is_some_and(|bot_id| normalized_lcu_id(bot_id).is_some())
        || value
            .get("botUuid")
            .is_some_and(|bot_id| normalized_lcu_id(bot_id).is_some())
        || value
            .get("botDifficulty")
            .is_some_and(|difficulty| match difficulty {
                Value::Null => false,
                Value::String(value) => {
                    let value = value.trim();
                    !value.is_empty() && !value.eq_ignore_ascii_case("none")
                }
                _ => true,
            })
        || value
            .get("botSkillLevel")
            .map(|skill| match skill {
                Value::Null => false,
                Value::String(value) => !value.trim().is_empty(),
                Value::Number(value) => value.as_i64().unwrap_or_default() > 0,
                Value::Bool(value) => *value,
                _ => true,
            })
            .unwrap_or(false)
}

fn member_field<'a>(member: &'a Value, key: &str) -> Option<&'a Value> {
    member
        .get(key)
        .filter(|value| !value.is_null())
        .or_else(|| member.pointer(&format!("/summoner/{key}")))
        .filter(|value| !value.is_null())
        .or_else(|| member.pointer(&format!("/player/{key}")))
        .filter(|value| !value.is_null())
}

fn premade_group_key(member: &Value) -> Option<String> {
    [
        "teamParticipantId",
        "partyId",
        "partyID",
        "premadeGroupId",
        "premadeId",
    ]
    .into_iter()
    .find_map(|key| member_field(member, key).and_then(normalized_lcu_id))
}

fn premade_flag(member: &Value) -> bool {
    ["isPremade", "premade"].into_iter().any(|key| {
        member_field(member, key)
            .and_then(Value::as_bool)
            .unwrap_or(false)
    })
}

fn member_display_name(member: &Value) -> String {
    ["gameName", "displayName", "summonerName", "name"]
        .into_iter()
        .find_map(|key| {
            member_field(member, key)
                .and_then(Value::as_str)
                .map(str::trim)
                .filter(|value| !value.is_empty())
                .map(ToString::to_string)
        })
        .unwrap_or_else(|| "未知玩家".to_string())
}

fn apply_premade_groups(players: &mut [PlayerProfile], members: &[Value]) {
    let mut groups: HashMap<String, Vec<usize>> = HashMap::new();
    for (index, member) in members.iter().enumerate() {
        if let Some(key) = premade_group_key(member) {
            groups.entry(key).or_default().push(index);
        }
    }
    for (index, member) in members.iter().enumerate() {
        let Some(player) = players.get_mut(index) else {
            continue;
        };
        let group = premade_group_key(member)
            .and_then(|key| groups.get(&key))
            .filter(|members| members.len() > 1);
        let explicit = premade_flag(member);
        if group.is_none() && !explicit {
            continue;
        }
        player.is_premade = Some(true);
        player.premade_with = group
            .into_iter()
            .flatten()
            .filter(|other| **other != index)
            .filter_map(|other| members.get(*other))
            .map(member_display_name)
            .filter(|name| name != "未知玩家")
            .collect();
    }
}

fn participant(
    member: &Value,
    side: &str,
    index: usize,
    champion_names: &HashMap<i32, String>,
) -> PlayerProfile {
    // In ChampSelect the client publishes a hovered/picked champion through
    // championPickIntent before championId is committed.  Showing that field
    // is what keeps the avatar in sync with the client instead of waiting for
    // the next gameflow snapshot.
    let champion_id = member_field(member, "championId")
        .and_then(value_as_i64)
        .filter(|value| *value > 0)
        .or_else(|| member_field(member, "championPickIntent").and_then(value_as_i64))
        .unwrap_or_default() as i32;
    let is_bot = is_bot_value(member);
    let puuid = if is_bot {
        ["botUuid", "botId", "puuid", "riotId"]
            .into_iter()
            .find_map(|key| member_field(member, key).and_then(normalized_lcu_id))
            .map(|id| format!("{side}-bot-{id}"))
            .unwrap_or_else(|| format!("{side}-bot-{index}"))
    } else {
        member_field(member, "puuid")
            .and_then(Value::as_str)
            .filter(|value| !value.is_empty())
            .map(ToString::to_string)
            .or_else(|| member_field(member, "obfuscatedPuuid").and_then(deobfuscate_puuid))
            .or_else(|| member_field(member, "summonerId").and_then(normalized_lcu_id))
            .unwrap_or_else(|| format!("{side}-slot-{index}"))
    };
    let game_name = ["gameName", "displayName", "summonerName", "name", "riotId"]
        .into_iter()
        .find_map(|key| member_field(member, key))
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|value| !value.is_empty() && !value.eq_ignore_ascii_case("未知玩家"))
        .map(|value| split_riot_id(value).0.to_string())
        .unwrap_or_else(|| "未知玩家".to_string());
    PlayerProfile {
        puuid,
        game_name,
        tag_line: member_field(member, "tagLine")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string(),
        champion_id,
        champion_name: if champion_id == 0 {
            "等待选择".to_string()
        } else {
            champion_names
                .get(&champion_id)
                .cloned()
                .unwrap_or_else(|| format!("英雄 #{champion_id}"))
        },
        profile_icon_id: member_field(member, "profileIconId")
            .and_then(Value::as_i64)
            .unwrap_or_default() as i32,
        is_bot,
        assigned_position: [
            "assignedPosition",
            "selectedPosition",
            "position",
            "botPosition",
        ]
        .into_iter()
        .filter_map(|key| member_field(member, key).and_then(Value::as_str))
        .map(str::trim)
        .find(|value| {
            !value.is_empty()
                && !matches!(
                    value.to_ascii_uppercase().as_str(),
                    "UNKNOWN" | "NONE" | "INVALID"
                )
        })
        .unwrap_or("unknown")
        .to_string(),
        rank_tier: "UNRANKED".to_string(),
        rank_division: String::new(),
        league_points: 0,
        wins: 0,
        losses: 0,
        solo_rank: None,
        flex_rank: None,
        recent_matches: vec![],
        top_champions: vec![],
        score: fixtures::empty_score(),
        tags: vec![if is_bot {
            PlayerTag {
                key: "bot".to_string(),
                label: "人机无线上战绩".to_string(),
                tone: "info".to_string(),
                evidence: "人机席位不查询召唤师线上战绩".to_string(),
            }
        } else {
            PlayerTag {
                key: "loading".to_string(),
                label: "等待数据补全".to_string(),
                tone: "info".to_string(),
                evidence: "LCU 已返回英雄选择席位".to_string(),
            }
        }],
        jungle_preference: None,
        encounter_count: 0,
        last_encountered_at: None,
        is_premade: None,
        premade_with: vec![],
        position_games: 0,
        position_win_rate: 0.0,
        current_champion_games: 0,
        current_champion_win_rate: 0.0,
        champion_pool_concentration: 0.0,
        data_complete: is_bot,
        unavailable_sources: if is_bot {
            vec![]
        } else {
            vec!["rank".to_string(), "recentMatches".to_string()]
        },
        data_status: DataStatus::lcu(),
    }
}

fn player_matches_current(player: &PlayerProfile, current: &Value) -> bool {
    ["puuid", "summonerId", "accountId", "id"]
        .into_iter()
        .any(|key| {
            current
                .get(key)
                .and_then(normalized_lcu_id)
                .is_some_and(|current_id| current_id == player.puuid)
        })
        || member_riot_identity(current).is_some_and(|(name, tag)| {
            name.eq_ignore_ascii_case(&player.game_name)
                && (player.tag_line.trim().is_empty()
                    || tag.trim().is_empty()
                    || tag.eq_ignore_ascii_case(&player.tag_line))
        })
}

async fn enrich_players(
    client: &LcuClient,
    players: Vec<PlayerProfile>,
    champion_names: &HashMap<i32, String>,
    queue_names: &HashMap<i64, String>,
    hide_unfinished: bool,
    current: Option<&Value>,
) -> Vec<PlayerProfile> {
    let limiter = std::sync::Arc::new(Semaphore::new(10));
    let current = current.cloned();
    let sgp = sgp_context(client, current.as_ref()).await;
    join_all(players.into_iter().map(|player| {
        let client = client.clone();
        let champion_names = champion_names.clone();
        let queue_names = queue_names.clone();
        let limiter = limiter.clone();
        let current = current.clone();
        let sgp = sgp.clone();
        async move {
            let _permit = limiter.acquire_owned().await.ok();
            enrich_player(
                &client,
                player,
                &champion_names,
                &queue_names,
                hide_unfinished,
                sgp.as_ref(),
                current.as_ref(),
            )
            .await
        }
    }))
    .await
}

fn initial_player_profile_cache_key(
    puuid: &str,
    unresolved_slot: bool,
    hide_unfinished: bool,
) -> Option<String> {
    (!unresolved_slot && !is_numeric_lcu_id(puuid)).then(|| format!("{puuid}:{hide_unfinished}"))
}

async fn enrich_player(
    client: &LcuClient,
    mut player: PlayerProfile,
    champion_names: &HashMap<i32, String>,
    queue_names: &HashMap<i64, String>,
    hide_unfinished: bool,
    sgp: Option<&SgpContext>,
    current: Option<&Value>,
) -> PlayerProfile {
    let is_self = current.is_some_and(|identity| player_matches_current(&player, identity));
    if player.is_bot {
        return player;
    }
    let unresolved_slot =
        player.puuid.starts_with("ally-slot-") || player.puuid.starts_with("enemy-slot-");
    let lookupable_name = !player.game_name.trim().is_empty()
        && !player.game_name.eq_ignore_ascii_case("未知玩家")
        && !player.game_name.starts_with("蓝方玩家")
        && !player.game_name.starts_with("红方玩家");
    if unresolved_slot && !is_self && !lookupable_name {
        return player;
    }
    if is_self {
        if let Some(identity) = current {
            if let Some(puuid) = identity.get("puuid").and_then(Value::as_str) {
                player.puuid = puuid.to_string();
            }
            if let Some(name) = identity
                .get("gameName")
                .or_else(|| identity.get("displayName"))
                .and_then(Value::as_str)
                .filter(|value| !value.trim().is_empty())
            {
                player.game_name = name.to_string();
            }
            if let Some(tag) = identity.get("tagLine").and_then(Value::as_str) {
                player.tag_line = tag.to_string();
            }
            if let Some(icon) = identity.get("profileIconId").and_then(Value::as_i64) {
                player.profile_icon_id = icon as i32;
            }
        }
    }
    let puuid = player.puuid.clone();
    if let Some(cache_key) =
        initial_player_profile_cache_key(&puuid, unresolved_slot, hide_unfinished)
    {
        if let Some(cached) = PLAYER_PROFILE_CACHE
            .read()
            .await
            .get(&cache_key)
            .and_then(|entry| (Instant::now() < entry.expires_at).then_some(entry.profile.clone()))
        {
            return merge_cached_player(cached, player);
        }
    }
    let request_timeout = Duration::from_millis(1800);
    let identity_value = if is_self {
        current.cloned()
    } else if is_numeric_lcu_id(&puuid) {
        tokio::time::timeout(request_timeout, client.summoner_by_id(&puuid))
            .await
            .ok()
            .and_then(Result::ok)
    } else if unresolved_slot {
        let riot_id = if player.tag_line.trim().is_empty() {
            player.game_name.clone()
        } else {
            format!("{}#{}", player.game_name, player.tag_line)
        };
        tokio::time::timeout(request_timeout, client.summoner_by_name(&riot_id))
            .await
            .ok()
            .and_then(Result::ok)
    } else {
        let identity_path = format!("/lol-summoner/v2/summoners/puuid/{puuid}");
        tokio::time::timeout(request_timeout, client.get::<Value>(&identity_path))
            .await
            .ok()
            .and_then(Result::ok)
    }
    .map(|value| {
        value
            .as_array()
            .and_then(|values| values.first())
            .cloned()
            .unwrap_or(value)
    });
    if unresolved_slot && identity_value.is_none() {
        return player;
    }
    let resolved_puuid = identity_value
        .as_ref()
        .and_then(|value| value.get("puuid"))
        .and_then(Value::as_str)
        .filter(|value| !value.trim().is_empty())
        .unwrap_or(&puuid)
        .to_string();
    if resolved_puuid != puuid {
        player.puuid = resolved_puuid.clone();
    }
    if let Some(identity) = identity_value.as_ref() {
        if let Some(game_name) = identity
            .get("gameName")
            .or_else(|| identity.get("displayName"))
            .and_then(Value::as_str)
            .filter(|value| !value.trim().is_empty())
        {
            player.game_name = game_name.to_string();
        }
        if let Some(tag_line) = identity.get("tagLine").and_then(Value::as_str) {
            player.tag_line = tag_line.to_string();
        }
        if let Some(profile_icon_id) = identity.get("profileIconId").and_then(Value::as_i64) {
            player.profile_icon_id = profile_icon_id as i32;
        }
    }
    let cache_key = format!("{resolved_puuid}:{hide_unfinished}");
    if let Some(cached) = PLAYER_PROFILE_CACHE
        .read()
        .await
        .get(&cache_key)
        .and_then(|entry| (Instant::now() < entry.expires_at).then_some(entry.profile.clone()))
    {
        return merge_cached_player(cached, player);
    }
    let history_end = if current.is_none() || is_self {
        MATCH_HISTORY_WINDOW_END
    } else {
        PLAYER_RECENT_MATCH_END
    };
    let (rank, history) = tokio::join!(
        tokio::time::timeout(request_timeout, client.ranked_stats(&resolved_puuid)),
        live_recent_match_games(
            client,
            sgp,
            &resolved_puuid,
            history_end,
            queue_names,
            hide_unfinished,
        ),
    );
    if let Ok(Ok(rank)) = rank {
        player.solo_rank = player_rank_for(&rank, "RANKED_SOLO_5x5");
        player.flex_rank = player_rank_for(&rank, "RANKED_FLEX_SR");
        if let Some(solo) = &player.solo_rank {
            player.rank_tier = solo.tier.clone();
            player.rank_division = solo.division.clone();
            player.league_points = solo.league_points;
            player.wins = solo.wins;
            player.losses = solo.losses;
        } else {
            player.rank_tier = "UNRANKED".to_string();
            player.rank_division.clear();
            player.league_points = 0;
            player.wins = 0;
            player.losses = 0;
        }
    } else {
        player.unavailable_sources.push("rank".to_string());
    }
    if let Ok(games) = history {
        player.recent_matches = parse_recent_matches_games(
            &games,
            champion_names,
            queue_names,
            hide_unfinished,
            &resolved_puuid,
        );
        let analysis = analyze_player(
            &PlayerEvidence {
                rank_tier: &player.rank_tier,
                rank_division: &player.rank_division,
                assigned_position: &player.assigned_position,
                current_champion_id: player.champion_id,
                recent_matches: &player.recent_matches,
            },
            &Default::default(),
        );
        player.score = analysis.score;
        player.tags = analysis.tags;
        player.top_champions = analysis.top_champions;
        player.jungle_preference = analysis.jungle_preference;
        let position_games = player
            .recent_matches
            .iter()
            .filter(|game| {
                game.position
                    .eq_ignore_ascii_case(&player.assigned_position)
            })
            .collect::<Vec<_>>();
        player.position_games = position_games.len();
        player.position_win_rate = position_games.iter().filter(|game| game.win).count() as f64
            / position_games.len().max(1) as f64;
        let current_games = player
            .recent_matches
            .iter()
            .filter(|game| game.champion_id == player.champion_id)
            .collect::<Vec<_>>();
        player.current_champion_games = current_games.len();
        player.current_champion_win_rate = current_games.iter().filter(|game| game.win).count()
            as f64
            / current_games.len().max(1) as f64;
        player.champion_pool_concentration = player
            .top_champions
            .first()
            .map(|champion| champion.games as f64 / player.recent_matches.len().max(1) as f64)
            .unwrap_or_default();
        player.data_complete = !player.recent_matches.is_empty();
        player
            .unavailable_sources
            .retain(|source| source != "recentMatches");
    }
    player.data_status = DataStatus::lcu();
    let expires_at = Instant::now() + PLAYER_PROFILE_CACHE_TTL;
    let mut cache = PLAYER_PROFILE_CACHE.write().await;
    cache.retain(|_, entry| Instant::now() < entry.expires_at);
    cache.insert(
        cache_key,
        CachedPlayerProfile {
            profile: player.clone(),
            expires_at,
        },
    );
    player
}

fn player_id_quality(value: &str) -> u8 {
    let value = value.trim();
    if value.is_empty() || value.contains("-slot-") {
        0
    } else if is_numeric_lcu_id(value) {
        1
    } else {
        2
    }
}

fn known_player_name(value: &str) -> bool {
    let value = value.trim();
    !value.is_empty()
        && !value.eq_ignore_ascii_case("未知玩家")
        && !value.starts_with("蓝方玩家")
        && !value.starts_with("红方玩家")
}

fn known_player_position(value: &str) -> bool {
    let value = value.trim();
    !value.is_empty()
        && !matches!(
            value.to_ascii_uppercase().as_str(),
            "UNKNOWN" | "NONE" | "INVALID"
        )
}

fn merge_cached_player(mut cached: PlayerProfile, current: PlayerProfile) -> PlayerProfile {
    merge_premade_evidence(&mut cached, &current);
    if player_id_quality(&current.puuid) >= player_id_quality(&cached.puuid) {
        cached.puuid = current.puuid;
    }
    if known_player_name(&current.game_name) {
        cached.game_name = current.game_name;
    }
    if !current.tag_line.trim().is_empty() {
        cached.tag_line = current.tag_line;
    }
    if current.champion_id > 0 {
        cached.champion_id = current.champion_id;
        cached.champion_name = current.champion_name;
    }
    if current.profile_icon_id > 0 {
        cached.profile_icon_id = current.profile_icon_id;
    }
    cached.is_bot |= current.is_bot;
    if known_player_position(&current.assigned_position) {
        cached.assigned_position = current.assigned_position;
    }
    let position_games = cached
        .recent_matches
        .iter()
        .filter(|game| {
            game.position
                .eq_ignore_ascii_case(&cached.assigned_position)
        })
        .collect::<Vec<_>>();
    cached.position_games = position_games.len();
    cached.position_win_rate = position_games.iter().filter(|game| game.win).count() as f64
        / position_games.len().max(1) as f64;
    let current_games = cached
        .recent_matches
        .iter()
        .filter(|game| game.champion_id == cached.champion_id)
        .collect::<Vec<_>>();
    cached.current_champion_games = current_games.len();
    cached.current_champion_win_rate = current_games.iter().filter(|game| game.win).count() as f64
        / current_games.len().max(1) as f64;
    let analysis = analyze_player(
        &PlayerEvidence {
            rank_tier: &cached.rank_tier,
            rank_division: &cached.rank_division,
            assigned_position: &cached.assigned_position,
            current_champion_id: cached.champion_id,
            recent_matches: &cached.recent_matches,
        },
        &Default::default(),
    );
    cached.score = analysis.score;
    cached.tags = analysis.tags;
    cached.top_champions = analysis.top_champions;
    cached.champion_pool_concentration = cached
        .top_champions
        .first()
        .map(|champion| champion.games as f64 / cached.recent_matches.len().max(1) as f64)
        .unwrap_or_default();
    cached.data_status = DataStatus::lcu();
    cached
}

#[cfg_attr(not(test), allow(dead_code))]
fn parse_recent_matches(
    history: &Value,
    champion_names: &HashMap<i32, String>,
    queue_names: &HashMap<i64, String>,
    hide_unfinished: bool,
    puuid: &str,
) -> Vec<lol_domain::RecentMatch> {
    let games = history_games(history);
    parse_recent_matches_games(&games, champion_names, queue_names, hide_unfinished, puuid)
}

fn history_position(participant: &Value) -> String {
    for key in ["teamPosition", "individualPosition", "position", "lane"] {
        if let Some(position) = participant
            .get(key)
            .and_then(Value::as_str)
            .map(str::trim)
            .filter(|value| !value.is_empty() && !value.eq_ignore_ascii_case("INVALID"))
        {
            return position.to_string();
        }
    }
    let timeline = participant.get("timeline");
    let lane = timeline
        .and_then(|value| value.get("lane"))
        .and_then(Value::as_str)
        .unwrap_or("UNKNOWN");
    let role = timeline
        .and_then(|value| value.get("role"))
        .and_then(Value::as_str)
        .unwrap_or_default();
    if lane.eq_ignore_ascii_case("BOTTOM") && role.eq_ignore_ascii_case("DUO_SUPPORT") {
        "UTILITY".to_string()
    } else {
        lane.to_string()
    }
}

fn challenge_number(participant: &Value, stats: &Value, key: &str) -> Option<f64> {
    participant
        .get("challenges")
        .or_else(|| stats.get("challenges"))
        .and_then(|challenges| challenges.get(key))
        .and_then(|value| {
            value
                .as_f64()
                .or_else(|| value.as_i64().map(|number| number as f64))
                .or_else(|| value.as_str().and_then(|text| text.parse::<f64>().ok()))
        })
        .filter(|value| value.is_finite() && *value >= 0.0)
}

fn challenge_u16(participant: &Value, stats: &Value, key: &str) -> Option<u16> {
    challenge_number(participant, stats, key)
        .map(|value| value.round().clamp(0.0, f64::from(u16::MAX)) as u16)
}

fn parse_recent_matches_games(
    games: &[Value],
    champion_names: &HashMap<i32, String>,
    queue_names: &HashMap<i64, String>,
    hide_unfinished: bool,
    puuid: &str,
) -> Vec<lol_domain::RecentMatch> {
    games
        .iter()
        .filter_map(|game| {
            let duration_seconds = game
                .get("gameDuration")
                .and_then(value_as_i64)
                .unwrap_or_default();
            if hide_unfinished && is_hidden_history_game(game, queue_names) {
                return None;
            }
            // 历史接口会返回整局参与者，不能无条件取第一位，否则十名玩家会共享同一份战绩。
            let participant = history_participant(game, puuid)?;
            let stats = participant.get("stats").unwrap_or(participant);
            let champion_id = participant
                .get("championId")
                .and_then(Value::as_i64)
                .unwrap_or_default() as i32;
            let kills = stat_value(stats, "kills") as u16;
            let deaths = stat_value(stats, "deaths") as u16;
            let assists = stat_value(stats, "assists") as u16;
            let win = stats.get("win").and_then(Value::as_bool).unwrap_or(false);
            let damage_dealt = stat_value(stats, "totalDamageDealtToChampions");
            let team_damage = game
                .get("participants")
                .and_then(Value::as_array)
                .into_iter()
                .flatten()
                .filter(|candidate| {
                    candidate.get("teamId").and_then(Value::as_i64)
                        == participant.get("teamId").and_then(Value::as_i64)
                })
                .map(|candidate| stat(candidate, "totalDamageDealtToChampions"))
                .sum::<u32>();
            let damage_share = stats
                .get("damageDealtToChampionsRate")
                .and_then(Value::as_f64)
                .map(|value| if value > 1.0 { value / 100.0 } else { value })
                .unwrap_or_else(|| f64::from(damage_dealt) / f64::from(team_damage.max(1)));
            let team_kills = game
                .get("participants")
                .and_then(Value::as_array)
                .into_iter()
                .flatten()
                .filter(|candidate| {
                    candidate.get("teamId").and_then(Value::as_i64)
                        == participant.get("teamId").and_then(Value::as_i64)
                })
                .map(|candidate| stat(candidate, "kills"))
                .sum::<u32>();
            let kill_participation = if team_kills > 0 {
                f64::from(u32::from(kills + assists)) / f64::from(team_kills)
            } else {
                0.0
            };
            Some(lol_domain::RecentMatch {
                game_id: game
                    .get("gameId")
                    .and_then(Value::as_i64)
                    .unwrap_or_default(),
                champion_id,
                champion_name: champion_names
                    .get(&champion_id)
                    .cloned()
                    .unwrap_or_else(|| format!("英雄 #{champion_id}")),
                queue_name: queue_name_for_game(game, queue_names),
                position: history_position(participant),
                kills,
                deaths,
                assists,
                duration_minutes: (duration_seconds / 60) as u16,
                items: (0..=6)
                    .filter_map(|index| stats.get(format!("item{index}")).and_then(Value::as_i64))
                    .filter(|id| *id > 0)
                    .map(|id| ItemSummary {
                        id: id as i32,
                        name: format!("物品 #{id}"),
                        icon_url: format!("lcu://item/{id}"),
                    })
                    .collect(),
                summoner_spells: [participant.get("spell1Id"), participant.get("spell2Id")]
                    .into_iter()
                    .flatten()
                    .filter_map(Value::as_i64)
                    .filter(|id| *id > 0)
                    .map(|id| SpellSummary {
                        id: id as i32,
                        name: spell_name(id as i32).to_string(),
                        icon_url: format!("lcu://spell/{id}"),
                    })
                    .collect(),
                runes: [
                    stats
                        .get("perk0")
                        .or_else(|| stats.pointer("/perks/styles/0/selections/0/perk")),
                    stats
                        .get("perkSubStyle")
                        .or_else(|| stats.pointer("/perks/styles/1/style")),
                ]
                .into_iter()
                .flatten()
                .filter_map(Value::as_i64)
                .filter(|id| *id > 0)
                .map(|id| RuneSummary {
                    id: id as i32,
                    name: format!("符文 #{id}"),
                    style: String::new(),
                    icon_url: format!("lcu://perk/{id}"),
                })
                .collect(),
                damage_dealt,
                damage_taken: stat_value(stats, "totalDamageTaken"),
                heal: stat_value(stats, "totalHeal"),
                gold_earned: stat_value(stats, "goldEarned"),
                cs: (stat_value(stats, "totalMinionsKilled")
                    + stat_value(stats, "neutralMinionsKilled")) as u16,
                damage_share,
                kill_participation,
                solo_kills: challenge_u16(participant, stats, "soloKills"),
                takedowns_first_x_minutes: challenge_u16(
                    participant,
                    stats,
                    "takedownsFirstXMinutes",
                ),
                jungle_cs_before_10_minutes: challenge_number(
                    participant,
                    stats,
                    "jungleCsBefore10Minutes",
                ),
                allied_jungle_monster_kills: challenge_number(
                    participant,
                    stats,
                    "alliedJungleMonsterKills",
                ),
                enemy_jungle_monster_kills: challenge_number(
                    participant,
                    stats,
                    "enemyJungleMonsterKills",
                ),
                dragon_takedowns: challenge_u16(participant, stats, "dragonTakedowns"),
                baron_takedowns: challenge_u16(participant, stats, "baronTakedowns"),
                rift_herald_takedowns: challenge_u16(participant, stats, "riftHeraldTakedowns"),
                scuttle_crab_kills: challenge_u16(participant, stats, "scuttleCrabKills"),
                early_deaths_with_enemy_jungler: None,
                jungle_top_activity: None,
                jungle_mid_activity: None,
                jungle_bottom_activity: None,
                performance: classify_performance(win, kills, deaths, assists, damage_share)
                    .to_string(),
                mvp: None,
                win,
                played_at: parse_game_time(game),
            })
        })
        .take(PLAYER_RECENT_MATCH_LIMIT)
        .collect()
}

fn same_player_key(left: &PlayerProfile, right: &PlayerProfile) -> bool {
    (!left.puuid.is_empty() && !right.puuid.is_empty() && left.puuid == right.puuid)
        || (left.game_name != "未知玩家"
            && right.game_name != "未知玩家"
            && !left.game_name.is_empty()
            && left.game_name.eq_ignore_ascii_case(&right.game_name)
            && (left.tag_line.is_empty()
                || right.tag_line.is_empty()
                || left.tag_line.eq_ignore_ascii_case(&right.tag_line)))
}

fn history_participant<'a>(game: &'a Value, puuid: &str) -> Option<&'a Value> {
    let participants = game.get("participants")?.as_array()?;
    let identities = game
        .get("participantIdentities")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    let target_id = identities
        .iter()
        .find(|identity| identity.pointer("/player/puuid").and_then(Value::as_str) == Some(puuid))
        .and_then(|identity| identity.get("participantId"))
        .and_then(Value::as_i64)
        .or_else(|| game.get("participantId").and_then(Value::as_i64));
    if let Some(target_id) = target_id {
        if let Some(participant) = participants.iter().find(|participant| {
            participant.get("participantId").and_then(Value::as_i64) == Some(target_id)
        }) {
            return Some(participant);
        }
    }
    participants
        .iter()
        .find(|participant| {
            participant
                .get("puuid")
                .or_else(|| participant.get("playerPuuid"))
                .and_then(Value::as_str)
                == Some(puuid)
        })
        .or_else(|| (participants.len() == 1).then(|| &participants[0]))
}

fn lockfile_paths() -> Vec<PathBuf> {
    let mut paths = Vec::new();
    if let Ok(program_data) = std::env::var("PROGRAMDATA") {
        paths.push(
            PathBuf::from(program_data).join("Riot Games/Metadata/league_of_legends.live/lockfile"),
        );
    }
    if let Ok(local_app_data) = std::env::var("LOCALAPPDATA") {
        paths.push(PathBuf::from(local_app_data).join("Riot Games/League of Legends/lockfile"));
    }
    for variable in ["PROGRAMFILES", "PROGRAMFILES(X86)"] {
        if let Ok(program_files) = std::env::var(variable) {
            paths.push(PathBuf::from(program_files).join("Riot Games/League of Legends/lockfile"));
        }
    }
    paths.push(PathBuf::from(r"C:\Riot Games\League of Legends\lockfile"));
    paths
}

#[cfg(test)]
mod automation_tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn collects_picked_and_banned_champions() {
        let session = json!({
            "myTeam": [{ "championId": 103 }, { "championId": 0 }],
            "theirTeam": [{ "championId": 7 }],
            "bans": { "champions": [64, 0] }
        });
        let occupied = occupied_champions(&session);
        assert!(occupied.contains(&103));
        assert!(occupied.contains(&7));
        assert!(occupied.contains(&64));
        assert!(!occupied.contains(&0));
    }

    #[test]
    fn parses_numeric_and_string_action_ids() {
        assert_eq!(action_id(&json!({ "id": 42 })), 42);
        assert_eq!(action_id(&json!({ "id": "43" })), 43);
    }

    #[test]
    fn filters_non_standard_champion_entries() {
        assert!(is_standard_champion_id(103));
        assert!(!is_standard_champion_id(-1));
        assert!(!is_standard_champion_id(60_103));
    }

    #[test]
    fn keeps_unfinished_match_history_entries_by_default() {
        let game = json!({
            "gameDuration": 42,
            "participants": [{ "participantId": 1, "championId": 103, "stats": {} }],
            "participantIdentities": [{ "participantId": 1, "player": { "puuid": "puuid" } }]
        });
        let match_summary =
            parse_match(&game, "puuid", &HashMap::new(), &HashMap::new(), false).expect("match");
        assert_eq!(match_summary.duration_minutes, 0);
        assert_eq!(match_summary.result, "未完成");
        assert!(parse_match(&game, "puuid", &HashMap::new(), &HashMap::new(), true).is_none());

        let history = json!({
            "games": { "games": [{
                "gameDuration": 42,
                "participants": [{ "stats": {} }]
            }] }
        });
        assert_eq!(
            parse_recent_matches(&history, &HashMap::new(), &HashMap::new(), false, "puuid",).len(),
            1
        );
        assert!(
            parse_recent_matches(&history, &HashMap::new(), &HashMap::new(), true, "puuid",)
                .is_empty()
        );
    }

    #[test]
    fn hides_training_and_custom_history_entries_when_enabled() {
        let training = json!({
            "gameDuration": 120,
            "queueId": 0,
            "participants": [{ "participantId": 1, "championId": 103, "stats": {} }],
            "participantIdentities": [{ "participantId": 1, "player": { "puuid": "puuid" } }]
        });
        let practice = json!({
            "gameDuration": 120,
            "gameMode": "PRACTICETOOL",
            "participants": [{ "participantId": 1, "championId": 103, "stats": {} }],
            "participantIdentities": [{ "participantId": 1, "player": { "puuid": "puuid" } }]
        });
        assert!(is_hidden_history_game(&training, &HashMap::new()));
        assert!(is_hidden_history_game(&practice, &HashMap::new()));
    }

    #[test]
    fn recent_history_selects_the_requested_player() {
        let history = json!({
            "games": { "games": [{
                "gameId": 7,
                "gameDuration": 1200,
                "queueId": 420,
                "participants": [
                    { "participantId": 1, "teamId": 100, "championId": 103, "stats": { "kills": 1, "deaths": 9, "assists": 2, "win": false } },
                    { "participantId": 2, "teamId": 200, "championId": 41, "stats": { "kills": 8, "deaths": 2, "assists": 6, "win": true } }
                ],
                "participantIdentities": [
                    { "participantId": 1, "player": { "puuid": "first" } },
                    { "participantId": 2, "player": { "puuid": "target" } }
                ]
            }] }
        });
        let matches =
            parse_recent_matches(&history, &HashMap::new(), &HashMap::new(), false, "target");
        assert_eq!(matches.len(), 1);
        assert_eq!(matches[0].champion_id, 41);
        assert_eq!(matches[0].kills, 8);
        assert!(matches[0].win);
    }

    #[test]
    fn parses_flat_sgp_history_and_online_position() {
        let history = json!({
            "games": [
                { "json": {
                    "gameId": 8,
                    "gameCreation": 1_700_000_000_000_i64,
                    "gameDuration": 1500,
                    "queueId": 420,
                    "gameMode": "CLASSIC",
                    "participants": [
                        {
                            "puuid": "target",
                            "teamId": 100,
                            "championId": 112,
                            "teamPosition": "MIDDLE",
                            "kills": 7,
                            "deaths": 2,
                            "assists": 9,
                            "win": true,
                            "totalDamageDealtToChampions": 22000,
                            "challenges": {
                                "soloKills": 2,
                                "takedownsFirstXMinutes": 3,
                                "jungleCsBefore10Minutes": 61.5,
                                "enemyJungleMonsterKills": 7.5,
                                "dragonTakedowns": 2,
                                "baronTakedowns": 1,
                                "riftHeraldTakedowns": 1,
                                "scuttleCrabKills": 3
                            },
                            "perks": { "styles": [
                                { "style": 8100, "selections": [{ "perk": 8112 }] },
                                { "style": 8000 }
                            ] }
                        },
                        {
                            "puuid": "teammate",
                            "teamId": 100,
                            "championId": 1,
                            "teamPosition": "TOP",
                            "kills": 13,
                            "totalDamageDealtToChampions": 18000
                        }
                    ]
                }},
                { "json": {
                    "gameId": 7,
                    "gameDuration": 1200,
                    "queueId": 3140,
                    "gameMode": "PRACTICETOOL",
                    "participants": [{ "puuid": "target", "championId": 1 }]
                }}
            ]
        });
        let games = sgp_history_games(&history);
        let matches =
            parse_recent_matches_games(&games, &HashMap::new(), &HashMap::new(), true, "target");
        assert_eq!(matches.len(), 1);
        assert_eq!(matches[0].game_id, 8);
        assert_eq!(matches[0].position, "MIDDLE");
        assert_eq!(matches[0].kills, 7);
        assert!((matches[0].damage_share - 0.55).abs() < 0.001);
        assert!((matches[0].kill_participation - 0.8).abs() < 0.001);
        assert_eq!(matches[0].solo_kills, Some(2));
        assert_eq!(matches[0].takedowns_first_x_minutes, Some(3));
        assert_eq!(matches[0].jungle_cs_before_10_minutes, Some(61.5));
        assert_eq!(matches[0].enemy_jungle_monster_kills, Some(7.5));
        assert_eq!(matches[0].dragon_takedowns, Some(2));
        assert_eq!(matches[0].baron_takedowns, Some(1));
        assert_eq!(matches[0].rift_herald_takedowns, Some(1));
        assert_eq!(matches[0].scuttle_crab_kills, Some(3));
        assert_eq!(
            matches[0]
                .runes
                .iter()
                .map(|rune| rune.id)
                .collect::<Vec<_>>(),
            vec![8112, 8000]
        );
        assert!(matches[0].win);
    }

    #[test]
    fn hides_aborted_online_matches() {
        let aborted = json!({
            "gameDuration": 600,
            "queueId": 420,
            "gameMode": "CLASSIC",
            "endOfGameResult": "Abort_TooFewPlayers",
            "participants": [{ "puuid": "target", "championId": 1 }]
        });
        assert!(is_hidden_history_game(&aborted, &HashMap::new()));

        let early_surrender = json!({
            "gameDuration": 79,
            "queueId": 440,
            "gameMode": "CLASSIC",
            "endOfGameResult": "GameComplete",
            "participants": [{
                "puuid": "target",
                "championId": 1,
                "gameEndedInEarlySurrender": true
            }]
        });
        assert!(is_hidden_history_game(&early_surrender, &HashMap::new()));
    }

    #[test]
    fn history_pagination_filters_before_applying_page_offset() {
        let normal = |game_id| {
            json!({
                "gameId": game_id,
                "gameDuration": 1200,
                "queueId": 420,
                "gameMode": "CLASSIC"
            })
        };
        let games = vec![
            normal(1),
            json!({
                "gameId": 2,
                "gameDuration": 1200,
                "queueId": 3140,
                "gameMode": "PRACTICETOOL"
            }),
            json!({
                "gameId": 3,
                "gameDuration": 79,
                "queueId": 440,
                "gameMode": "CLASSIC",
                "participants": [{ "gameEndedInEarlySurrender": true }]
            }),
            normal(4),
            normal(5),
            normal(6),
        ];

        let first = history_page_candidates(games.clone(), &HashMap::new(), true, 0, 2);
        let second = history_page_candidates(games.clone(), &HashMap::new(), true, 2, 2);
        assert_eq!(
            first
                .iter()
                .filter_map(|game| game.get("gameId").and_then(Value::as_i64))
                .collect::<Vec<_>>(),
            vec![1, 4]
        );
        assert_eq!(
            second
                .iter()
                .filter_map(|game| game.get("gameId").and_then(Value::as_i64))
                .collect::<Vec<_>>(),
            vec![5, 6]
        );

        let unfiltered = history_page_candidates(games, &HashMap::new(), false, 1, 2);
        assert_eq!(
            unfiltered
                .iter()
                .filter_map(|game| game.get("gameId").and_then(Value::as_i64))
                .collect::<Vec<_>>(),
            vec![2, 3]
        );
    }

    #[test]
    fn main_history_parses_flat_sgp_players_without_lcu_detail() {
        let game = json!({
            "gameId": 99,
            "gameCreation": 1_700_000_000_000_i64,
            "gameDuration": 1500,
            "queueId": 420,
            "gameMode": "CLASSIC",
            "participants": [
                {
                    "participantId": 1,
                    "puuid": "target",
                    "riotIdGameName": "目标玩家",
                    "teamId": 100,
                    "championId": 112,
                    "teamPosition": "MIDDLE",
                    "spell1Id": 4,
                    "spell2Id": 14,
                    "kills": 7,
                    "deaths": 2,
                    "assists": 9,
                    "win": true,
                    "item0": 6655,
                    "totalDamageDealtToChampions": 22000,
                    "totalDamageTaken": 10000,
                    "perks": { "styles": [
                        { "style": 8100, "selections": [{ "perk": 8112 }] },
                        { "style": 8000 }
                    ] }
                },
                {
                    "participantId": 2,
                    "puuid": "enemy",
                    "riotIdGameName": "敌方玩家",
                    "teamId": 200,
                    "championId": 1,
                    "teamPosition": "TOP",
                    "kills": 1,
                    "deaths": 7,
                    "assists": 2,
                    "win": false,
                    "totalDamageDealtToChampions": 8000,
                    "totalDamageTaken": 20000
                }
            ]
        });

        let summary = parse_match(&game, "target", &HashMap::new(), &HashMap::new(), true)
            .expect("flat SGP match");
        assert_eq!(summary.game_id, 99);
        assert_eq!(summary.queue_id, 420);
        assert_eq!(summary.position, "MIDDLE");
        assert_eq!(summary.result, "胜利");
        assert_eq!(
            summary.runes.iter().map(|rune| rune.id).collect::<Vec<_>>(),
            vec![8112, 8000]
        );
        assert_eq!(summary.participants[0].puuid, "target");
        assert_eq!(summary.participants[0].game_name, "目标玩家");
        assert_eq!(summary.participants[0].position, "MIDDLE");
        assert!(summary.participants[0].win);
        assert_eq!(summary.participants[1].game_name, "敌方玩家");
        assert!(!summary.participants[1].win);
    }

    #[test]
    fn maps_tencent_platform_ids_to_verified_sgp_hosts() {
        assert_eq!(sgp_host("HN1"), Some("hn1-k8s-sgp.lol.qq.com:21019"));
        assert_eq!(
            sgp_host("tencent_nj100"),
            Some("nj100-sgp.lol.qq.com:21019")
        );
        assert_eq!(sgp_host("unknown"), None);
    }

    #[test]
    fn reads_solo_and_flex_ranks_from_player_ranked_stats() {
        let stats = json!({
            "queueMap": {
                "RANKED_SOLO_5x5": {
                    "tier": "SILVER", "division": "IV", "leaguePoints": 26,
                    "wins": 10, "losses": 16
                },
                "RANKED_FLEX_SR": {
                    "tier": "GOLD", "division": "II", "leaguePoints": 43,
                    "wins": 193, "losses": 169
                }
            }
        });
        let solo = player_rank_for(&stats, "RANKED_SOLO_5x5").expect("solo rank");
        let flex = player_rank_for(&stats, "RANKED_FLEX_SR").expect("flex rank");
        assert_eq!(solo.tier, "SILVER");
        assert_eq!(solo.league_points, 26);
        assert_eq!(flex.tier, "GOLD");
        assert_eq!(flex.division, "II");
        assert!(player_rank_for(&stats, "RANKED_TFT").is_none());
    }

    #[test]
    fn queue_labels_never_fall_back_to_other_mode() {
        assert_eq!(queue_name(490, "CLASSIC"), "快速模式");
        assert_eq!(queue_name(440, "URF"), "灵活排位");
        assert_eq!(canonical_queue_label(440, "无限乱斗 5v5"), "灵活排位");
        assert_eq!(queue_name(9999, "SWARM"), "无尽狂潮");
        assert_eq!(queue_name(9999, "NEW_MODE"), "LCU 模式 NEW_MODE");
    }

    #[test]
    fn history_queue_id_overrides_a_conflicting_embedded_mode_label() {
        let game = json!({
            "queueId": 440,
            "queueName": "无限乱斗 5v5",
            "queueDescription": "URF"
        });
        let queue_names = HashMap::from([(440, "无限乱斗 5v5".to_string())]);

        assert_eq!(queue_name_for_game(&game, &queue_names), "灵活排位");
    }

    #[test]
    fn detects_bot_flags_without_guessing_from_names() {
        assert!(is_bot_value(&json!({ "isBot": true })));
        assert!(is_bot_value(&json!({ "botUuid": "stable-bot" })));
        assert!(is_bot_value(&json!({ "botSkillLevel": "INTRO" })));
        assert!(is_bot_value(&json!({ "botDifficulty": "INTRO" })));
        assert!(!is_bot_value(&json!({ "botDifficulty": "NONE" })));
        assert!(!is_bot_value(&json!({ "gameName": "机器人" })));
    }

    #[test]
    fn bot_participants_report_that_online_stats_do_not_apply() {
        let bot = participant(
            &json!({ "isBot": true, "botUuid": "stable-bot", "gameName": "训练人机" }),
            "ally",
            0,
            &HashMap::new(),
        );

        assert!(bot.is_bot);
        assert!(bot.data_complete);
        assert!(bot.unavailable_sources.is_empty());
        assert_eq!(bot.tags[0].key, "bot");
        assert_eq!(bot.tags[0].label, "人机无线上战绩");
    }

    #[test]
    fn injects_a_missing_current_player_into_our_team_only() {
        let mut lobby = empty_live_lobby("InProgress");
        let current = json!({ "puuid": "me", "gameName": "我的账号", "tagLine": "CN1" });

        inject_current_player(&mut lobby, Some(&current), &HashMap::new(), false);

        assert_eq!(
            lobby.ally.first().map(|player| player.puuid.as_str()),
            Some("me")
        );
        assert_eq!(
            lobby.ally.first().map(|player| player.game_name.as_str()),
            Some("我的账号")
        );
        assert!(lobby.enemy.is_empty());
        assert_eq!(lobby.teams[0].players[0].puuid, "me");
    }

    #[test]
    fn replaces_an_unknown_full_team_slot_with_the_current_player() {
        let mut lobby = empty_live_lobby("InProgress");
        lobby.ally = (0..5)
            .map(|index| participant(&json!({}), "ally", index, &HashMap::new()))
            .collect();
        lobby.teams[0].players = lobby.ally.clone();
        let current = json!({ "puuid": "me", "gameName": "我的账号", "tagLine": "CN1" });

        inject_current_player(&mut lobby, Some(&current), &HashMap::new(), false);

        assert_eq!(lobby.ally.len(), 5);
        assert!(lobby.ally.iter().any(|player| player.puuid == "me"));
        assert!(
            lobby.teams[0]
                .players
                .iter()
                .any(|player| player.puuid == "me")
        );
    }

    #[test]
    fn current_player_matching_accepts_a_combined_riot_id() {
        let player = participant(
            &json!({ "puuid": "roster-id", "gameName": "我的账号", "tagLine": "CN1" }),
            "ally",
            0,
            &HashMap::new(),
        );
        let current = json!({ "puuid": "different-id", "displayName": "我的账号#CN1" });

        assert!(player_matches_current(&player, &current));
    }

    #[test]
    fn never_injects_the_local_account_into_a_spectator_roster() {
        let mut lobby = empty_live_lobby("WatchInProgress");
        let current = json!({ "puuid": "spectator", "gameName": "观战者" });

        inject_current_player(&mut lobby, Some(&current), &HashMap::new(), true);

        assert!(lobby.ally.is_empty());
        assert!(lobby.enemy.is_empty());
    }

    #[test]
    fn gameflow_rosters_put_the_current_player_first() {
        let session = json!({
            "gameData": {
                "teamOne": [{ "puuid": "blue", "championId": 1 }],
                "teamTwo": [{ "puuid": "me", "championId": 2 }]
            }
        });
        let current = json!({ "puuid": "me" });
        let rosters = gameflow_rosters(&session, Some(&current), false);
        assert!(rosters.current_player_found);
        assert_eq!(rosters.first[0]["puuid"], "me");
        assert_eq!(rosters.second[0]["puuid"], "blue");
    }

    #[test]
    fn gameflow_rosters_keep_blue_and_red_order_for_spectators() {
        let session = json!({
            "gameData": {
                "teamOne": [{ "puuid": "blue" }],
                "teamTwo": [{ "puuid": "red" }]
            }
        });
        let current = json!({ "puuid": "spectator" });
        let rosters = gameflow_rosters(&session, Some(&current), false);
        assert!(!rosters.current_player_found);
        assert_eq!(rosters.first[0]["puuid"], "blue");
        assert_eq!(rosters.second[0]["puuid"], "red");
        assert!(!same_lcu_identity(
            &json!({ "puuid": null }),
            &json!({ "puuid": null })
        ));
    }

    #[test]
    fn gameflow_rosters_match_nested_current_identity() {
        assert!(same_lcu_identity(
            &json!({ "player": { "puuid": "nested-puuid" } }),
            &json!({ "summoner": { "puuid": "nested-puuid" } })
        ));
        assert!(same_lcu_identity(
            &json!({ "riotIdGameName": "测试玩家", "riotIdTagLine": "12345" }),
            &json!({ "gameName": "测试玩家", "tagLine": "12345" })
        ));
    }

    #[test]
    fn partial_custom_lobby_never_replaces_a_larger_roster() {
        assert!(!candidate_roster_is_better(3, 1, 10, 0));
        assert!(candidate_roster_is_better(10, 8, 10, 0));
        assert!(candidate_roster_is_better(10, 8, 3, 1));
    }

    #[test]
    fn champ_select_actions_fill_a_lagging_team_champion() {
        let session = json!({
            "myTeam": [{ "cellId": 0, "puuid": "me", "championId": 0 }],
            "theirTeam": [],
            "actions": [[{
                "actorCellId": 0,
                "championId": 112,
                "completed": true,
                "isInProgress": false,
                "type": "pick"
            }]]
        });
        let members = champ_select_team_members(&session, "myTeam");
        assert_eq!(members[0]["championId"], 112);
        let player = participant(
            &members[0],
            "ally",
            0,
            &HashMap::from([(112, "奥术先驱".to_string())]),
        );
        assert_eq!(player.champion_id, 112);
        assert_eq!(player.champion_name, "奥术先驱");
    }

    #[test]
    fn champ_select_hover_is_available_before_pick_confirmation() {
        let session = json!({
            "myTeam": [{ "cellId": 0, "puuid": "me", "championId": 0 }],
            "theirTeam": [],
            "actions": [[{
                "actorCellId": 0,
                "championId": 18,
                "completed": false,
                "isInProgress": true,
                "type": "pick"
            }]]
        });
        let members = champ_select_team_members(&session, "myTeam");
        assert_eq!(members[0]["championPickIntent"], 18);
        let player = participant(
            &members[0],
            "ally",
            0,
            &HashMap::from([(18, "麦林炮手".to_string())]),
        );
        assert_eq!(player.champion_id, 18);
        assert_eq!(player.champion_name, "麦林炮手");
    }

    #[test]
    fn custom_topology_keeps_ten_seats_and_applies_live_dynamic_fields() {
        let custom_side = |side: &str, human: &str| {
            let mut members = vec![json!({
                "puuid": human,
                "gameName": format!("{side}真人"),
                "championId": 0,
                "assignedPosition": "MIDDLE"
            })];
            members.extend((0..4).map(|index| {
                json!({
                    "botUuid": format!("{side}-bot-{index}"),
                    "isBot": true,
                    "championId": 10 + index
                })
            }));
            members
        };
        let first = custom_side("ally", "ally-human");
        let second = custom_side("enemy", "enemy-human");
        let dynamic_first = vec![json!({
            "puuid": "ally-human",
            "gameName": "",
            "championId": 112,
            "assignedPosition": "NONE"
        })];
        let dynamic_second = vec![json!({
            "puuid": "enemy-human",
            "championId": 18,
            "selectedPosition": "BOTTOM"
        })];

        let first = merge_roster_topology_team(first, &dynamic_first);
        let second = merge_roster_topology_team(second, &dynamic_second);
        assert_eq!(first.len() + second.len(), 10);
        assert_eq!(
            first
                .iter()
                .chain(&second)
                .filter(|member| is_bot_value(member))
                .count(),
            8
        );
        assert_eq!(first[0]["championId"], 112);
        assert_eq!(first[0]["gameName"], "ally真人");
        assert_eq!(first[0]["assignedPosition"], "MIDDLE");
        assert_eq!(second[0]["championId"], 18);
        assert_eq!(second[0]["selectedPosition"], "BOTTOM");
    }

    #[test]
    fn degraded_refresh_does_not_erase_resolved_player_fields() {
        let mut cached = fixtures::live_lobby().ally[0].clone();
        cached.puuid = "resolved-puuid".to_string();
        cached.game_name = "已解析玩家".to_string();
        cached.tag_line = "12345".to_string();
        cached.champion_id = 112;
        cached.champion_name = "奥术先驱".to_string();
        cached.profile_icon_id = 29;
        cached.assigned_position = "MIDDLE".to_string();
        let mut degraded = cached.clone();
        degraded.puuid = "123456".to_string();
        degraded.game_name = "未知玩家".to_string();
        degraded.tag_line.clear();
        degraded.champion_id = 0;
        degraded.champion_name = "等待选择".to_string();
        degraded.profile_icon_id = 0;
        degraded.assigned_position = "NONE".to_string();

        let merged = merge_cached_player(cached, degraded);
        assert_eq!(merged.puuid, "resolved-puuid");
        assert_eq!(merged.game_name, "已解析玩家");
        assert_eq!(merged.tag_line, "12345");
        assert_eq!(merged.champion_id, 112);
        assert_eq!(merged.champion_name, "奥术先驱");
        assert_eq!(merged.profile_icon_id, 29);
        assert_eq!(merged.assigned_position, "MIDDLE");
    }

    #[test]
    fn end_of_game_false_does_not_erase_live_premade_evidence() {
        let mut cached = fixtures::live_lobby().ally[0].clone();
        cached.is_premade = Some(true);
        cached.premade_with = vec!["同局队友".to_string()];
        let mut end_of_game = cached.clone();
        end_of_game.is_premade = Some(false);
        end_of_game.premade_with.clear();

        let merged = merge_cached_player(cached, end_of_game);
        assert_eq!(merged.is_premade, Some(true));
        assert_eq!(merged.premade_with, vec!["同局队友"]);
    }

    #[test]
    fn active_premade_snapshot_is_never_reused_for_another_game() {
        let mut cached = fixtures::live_lobby();
        cached.id = "1001".to_string();
        cached.ally[0].is_premade = Some(true);
        cached.ally[0].premade_with = vec![cached.ally[1].game_name.clone()];
        let mut current = cached.clone();
        current.id = "1002".to_string();
        current.ally[0].is_premade = Some(false);
        current.ally[0].premade_with.clear();

        preserve_same_game_premades(&mut current, &cached);
        assert_eq!(current.ally[0].is_premade, Some(false));
        assert!(current.ally[0].premade_with.is_empty());
    }

    #[test]
    fn end_of_game_keeps_the_same_games_in_progress_roster_order() {
        let mut cached = fixtures::live_lobby();
        cached.id = "1001".to_string();
        cached.phase = "InProgress".to_string();
        cached.ally.rotate_left(2);
        cached.enemy.reverse();
        let expected_ally = cached
            .ally
            .iter()
            .map(|player| player.puuid.clone())
            .collect::<Vec<_>>();
        let expected_enemy = cached
            .enemy
            .iter()
            .map(|player| player.puuid.clone())
            .collect::<Vec<_>>();
        let mut current = fixtures::live_lobby();
        current.id = "1001".to_string();
        current.phase = "EndOfGame".to_string();

        preserve_same_game_roster_order_at_end(&mut current, &cached);

        assert_eq!(
            current
                .ally
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            expected_ally
        );
        assert_eq!(
            current
                .enemy
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            expected_enemy
        );
        assert_eq!(
            current.teams[0]
                .players
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            expected_ally
        );
    }

    #[test]
    fn end_of_game_roster_order_is_strictly_scoped_to_numeric_game_id() {
        let mut cached = fixtures::live_lobby();
        cached.id = "1001".to_string();
        cached.phase = "InProgress".to_string();
        cached.ally.reverse();
        let mut current = fixtures::live_lobby();
        current.id = "1002".to_string();
        current.phase = "EndOfGame".to_string();
        let original = current
            .ally
            .iter()
            .map(|player| player.puuid.clone())
            .collect::<Vec<_>>();

        preserve_same_game_roster_order_at_end(&mut current, &cached);

        assert_eq!(
            current
                .ally
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            original
        );
    }

    #[test]
    fn temporary_roster_ids_are_never_reused_as_profile_cache_keys() {
        assert_eq!(
            initial_player_profile_cache_key("ally-slot-0", true, true),
            None
        );
        assert_eq!(
            initial_player_profile_cache_key("123456", false, true),
            None
        );
        assert_eq!(
            initial_player_profile_cache_key("resolved-puuid", false, true),
            Some("resolved-puuid:true".to_string())
        );
    }

    #[test]
    fn live_client_data_restores_bots_and_preserves_lcu_identity() {
        let base = GameflowRosters {
            first: vec![json!({
                "puuid": "human-puuid",
                "gameName": "当前玩家",
                "tagLine": "10001",
                "championId": 1
            })],
            second: vec![],
            current_player_found: true,
        };
        let data = json!({
            "activePlayer": {
                "riotIdGameName": "当前玩家",
                "riotIdTagLine": "10001"
            },
            "allPlayers": [
                {
                    "riotId": "当前玩家#10001",
                    "riotIdGameName": "当前玩家",
                    "riotIdTagLine": "10001",
                    "championName": "德玛西亚皇子",
                    "team": "ORDER",
                    "position": "NONE",
                    "isBot": false
                },
                {
                    "summonerName": "机械先驱（电脑）",
                    "riotId": "Viktor#BOT",
                    "championName": "奥术先驱",
                    "rawChampionName": "game_character_displayname_viktor",
                    "team": "ORDER",
                    "position": "BOTTOM",
                    "isBot": true
                },
                {
                    "summonerName": "圣锤之毅（电脑）",
                    "riotId": "Poppy#BOT",
                    "championName": "圣锤之毅",
                    "team": "CHAOS",
                    "position": "JUNGLE",
                    "isBot": true
                }
            ]
        });
        let names = HashMap::from([
            (59, "德玛西亚皇子".to_string()),
            (112, "奥术先驱".to_string()),
            (78, "圣锤之毅".to_string()),
        ]);
        let lookup = champion_live_lookup(&[], &names);
        let rosters =
            live_client_rosters(&data, None, &lookup, &base, false, false).expect("live roster");
        assert_eq!(rosters.first.len(), 2);
        assert_eq!(rosters.second.len(), 1);
        assert_eq!(rosters.first[0]["puuid"], "human-puuid");
        assert_eq!(rosters.first[0]["championId"], 59);
        assert!(is_bot_value(&rosters.first[1]));
        assert!(is_bot_value(&rosters.second[0]));
        assert!(rosters.current_player_found);
    }

    #[test]
    fn custom_live_client_data_keeps_asymmetric_cached_topology() {
        let base = GameflowRosters {
            first: (0..4)
                .map(|index| json!({ "puuid": format!("blue-{index}"), "isBot": index > 0 }))
                .collect(),
            second: (0..2)
                .map(|index| json!({ "puuid": format!("red-{index}"), "isBot": index > 0 }))
                .collect(),
            current_player_found: true,
        };
        let players = (0..5)
            .map(|index| {
                json!({
                    "riotIdGameName": format!("蓝方-{index}"),
                    "riotIdTagLine": "BOT",
                    "team": "ORDER",
                    "championName": "奥术先驱",
                    "isBot": index > 0
                })
            })
            .chain((0..5).map(|index| {
                json!({
                    "riotIdGameName": format!("红方-{index}"),
                    "riotIdTagLine": "BOT",
                    "team": "CHAOS",
                    "championName": "曙光女神",
                    "isBot": index > 0
                })
            }))
            .collect::<Vec<_>>();
        let data = json!({ "allPlayers": players });
        let rosters = live_client_rosters(&data, None, &HashMap::new(), &base, true, true)
            .expect("custom live roster");
        assert_eq!(rosters.first.len(), 4);
        assert_eq!(rosters.second.len(), 2);
    }

    #[test]
    fn live_client_data_rejects_a_different_active_account() {
        let base = GameflowRosters {
            first: vec![json!({ "puuid": "new-account", "gameName": "新账号" })],
            second: vec![],
            current_player_found: true,
        };
        let data = json!({
            "allPlayers": [{
                "riotIdGameName": "旧账号",
                "riotIdTagLine": "10001",
                "team": "ORDER",
                "championName": "黑暗之女",
                "isBot": false
            }]
        });
        let current = json!({
            "puuid": "new-account",
            "gameName": "新账号",
            "tagLine": "20002"
        });
        assert!(
            live_client_rosters(&data, Some(&current), &HashMap::new(), &base, false, false)
                .is_none()
        );
        assert!(
            live_client_rosters(&data, Some(&current), &HashMap::new(), &base, true, false)
                .is_some()
        );
    }

    #[test]
    fn cached_active_roster_rejects_a_different_numeric_game() {
        let mut cached = fixtures::live_lobby();
        cached.id = "1001".to_string();
        assert!(!cached_lobby_matches_active_context(
            &cached,
            Some(1002),
            None
        ));
        assert!(cached_lobby_matches_active_context(
            &cached,
            Some(1001),
            None
        ));
    }

    #[test]
    fn gameflow_rosters_fill_a_missing_side_from_game_start_selections() {
        let session = json!({
            "gameData": {
                "teamOne": [{ "puuid": "blue" }],
                "teamTwo": [],
                "playerChampionSelections": [
                    { "puuid": "blue-1", "championId": 1 },
                    { "puuid": "blue-2", "championId": 2 },
                    { "puuid": "blue-3", "championId": 3 },
                    { "puuid": "blue-4", "championId": 4 },
                    { "puuid": "blue-5", "championId": 5 },
                    { "puuid": "red-1", "championId": 6 },
                    { "puuid": "red-2", "championId": 7 },
                    { "puuid": "red-3", "championId": 8 },
                    { "puuid": "red-4", "championId": 9 },
                    { "puuid": "red-5", "championId": 10 }
                ]
            }
        });
        let rosters = gameflow_rosters(&session, None, false);
        assert_eq!(rosters.first.len(), 5);
        assert_eq!(rosters.second.len(), 5);
        assert_eq!(rosters.second[4]["puuid"], "red-5");
    }

    #[test]
    fn custom_gameflow_does_not_invent_ten_seats_from_fixed_selections() {
        let session = json!({
            "gameData": {
                "teamOne": [{ "puuid": "blue" }],
                "teamTwo": [{ "puuid": "red" }],
                "playerChampionSelections": [
                    { "puuid": "blue", "championId": 1 },
                    { "puuid": "blue-bot-1", "championId": 2 },
                    { "puuid": "blue-bot-2", "championId": 3 },
                    { "puuid": "blue-bot-3", "championId": 4 },
                    { "puuid": "red", "championId": 5 },
                    { "puuid": "red-bot-1", "championId": 6 },
                    { "puuid": "red-bot-2", "championId": 7 },
                    { "puuid": "red-bot-3", "championId": 8 },
                    { "puuid": "stale-red-4", "championId": 9 },
                    { "puuid": "stale-red-5", "championId": 10 }
                ]
            }
        });
        let rosters = gameflow_rosters(&session, None, true);
        assert_eq!(rosters.first.len(), 1);
        assert_eq!(rosters.second.len(), 1);
    }

    #[test]
    fn spectator_metadata_is_split_by_team_id() {
        let metadata = json!({
            "participants": [
                { "teamId": 100, "puuid": "blue" },
                { "teamId": 200, "puuid": "red" }
            ]
        });
        let rosters = spectator_rosters(&metadata);
        assert_eq!(rosters.first[0]["puuid"], "blue");
        assert_eq!(rosters.second[0]["puuid"], "red");
        assert!(!rosters.current_player_found);
    }

    #[test]
    fn spectator_metadata_accepts_player_roster_and_team_names() {
        let metadata = json!({
            "gameData": {
                "playerRoster": [
                    { "team": "BLUE", "puuid": "blue" },
                    { "team": "RED", "puuid": "red" }
                ]
            }
        });
        let rosters = spectator_rosters(&metadata);
        assert_eq!(rosters.first[0]["puuid"], "blue");
        assert_eq!(rosters.second[0]["puuid"], "red");
    }

    #[test]
    fn spectator_metadata_accepts_nested_blue_and_red_rosters() {
        let metadata = json!({
            "gameData": {
                "playerRoster": {
                    "blue": [{ "puuid": "blue" }],
                    "red": [{ "puuid": "red" }]
                }
            }
        });
        let rosters = spectator_rosters(&metadata);
        assert_eq!(rosters.first[0]["puuid"], "blue");
        assert_eq!(rosters.second[0]["puuid"], "red");
    }

    #[test]
    fn spectator_metadata_merges_partial_team_arrays_with_participants() {
        let metadata = json!({
            "teamOne": [{ "puuid": "blue-1" }],
            "teamTwo": [],
            "participants": [
                { "teamId": 100, "puuid": "blue-1" },
                { "teamId": 100, "puuid": "blue-2" },
                { "teamId": 200, "puuid": "red-1" }
            ]
        });
        let rosters = spectator_rosters(&metadata);
        assert_eq!(rosters.first.len(), 2);
        assert_eq!(rosters.second.len(), 1);
        assert_eq!(rosters.first[0]["puuid"], "blue-1");
        assert_eq!(rosters.first[1]["puuid"], "blue-2");
    }

    #[test]
    fn premade_groups_are_marked_only_when_a_group_has_multiple_players() {
        let members = vec![
            json!({ "puuid": "one", "gameName": "一号", "teamParticipantId": 7 }),
            json!({ "puuid": "two", "gameName": "二号", "teamParticipantId": 7 }),
            json!({ "puuid": "solo", "gameName": "单排", "teamParticipantId": 8 }),
        ];
        let mut players = members
            .iter()
            .enumerate()
            .map(|(index, member)| participant(member, "ally", index, &HashMap::new()))
            .collect::<Vec<_>>();
        apply_premade_groups(&mut players, &members);
        assert_eq!(players[0].is_premade, Some(true));
        assert_eq!(players[0].premade_with, vec!["二号"]);
        assert_eq!(players[1].premade_with, vec!["一号"]);
        assert_eq!(players[2].is_premade, None);
    }

    #[test]
    fn player_history_is_capped_at_twenty_matches() {
        let games = (0..25)
            .map(|game_id| {
                json!({
                    "gameId": game_id,
                    "gameDuration": 1200,
                    "participants": [{ "participantId": 1, "championId": 103, "stats": {} }],
                    "participantIdentities": [{ "participantId": 1, "player": { "puuid": "target" } }]
                })
            })
            .collect::<Vec<_>>();
        let history = json!({ "games": { "games": games } });
        assert_eq!(
            parse_recent_matches(&history, &HashMap::new(), &HashMap::new(), false, "target").len(),
            PLAYER_RECENT_MATCH_LIMIT
        );
    }

    #[tokio::test]
    async fn live_main_history_returns_a_full_online_page_when_enabled() {
        if std::env::var("LOL_DESKTOP_LIVE_TEST").as_deref() != Ok("1") {
            return;
        }
        let mut config = AppConfig::default();
        config.providers.hide_unfinished_matches = true;
        let (_, matches) = match_history(&config, None, 0, 10)
            .await
            .expect("live online match history");
        assert_eq!(matches.len(), 10, "当前账号应返回完整的 10 条线上战绩");
        assert!(matches.iter().all(|game| !is_hidden_match(game)));
    }

    #[tokio::test]
    async fn live_in_progress_custom_roster_is_complete_when_enabled() {
        if std::env::var("LOL_DESKTOP_LIVE_TEST").as_deref() != Ok("1") {
            return;
        }
        let lobby = roster(&AppConfig::default())
            .await
            .expect("live current roster");
        let players = lobby.ally.iter().chain(&lobby.enemy).collect::<Vec<_>>();
        eprintln!(
            "phase={} id={} queue={} players={} bots={} champions={}",
            lobby.phase,
            lobby.id,
            lobby.queue_id,
            players.len(),
            players.iter().filter(|player| player.is_bot).count(),
            players
                .iter()
                .filter(|player| player.champion_id > 0)
                .count()
        );
        if (is_custom_queue_id(lobby.queue_id as i64) || is_custom_mode_label(&lobby.game_mode))
            && matches!(lobby.phase.as_str(), "GameStart" | "InProgress")
        {
            assert_eq!(players.len(), 10, "当前自定义局应保留完整十个席位");
            assert_eq!(
                players.iter().filter(|player| player.is_bot).count(),
                8,
                "当前自定义局应保留八个人机席位"
            );
            assert!(
                players.iter().all(|player| player.champion_id > 0),
                "进入游戏后所有席位都应带有效英雄"
            );
        }
    }
}
