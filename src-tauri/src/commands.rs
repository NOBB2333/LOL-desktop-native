use crate::{config, fixtures, live, state::AppState};
use base64::{Engine as _, engine::general_purpose::STANDARD};
use chrono::{Duration as ChronoDuration, Utc};
use lol_domain::{
    AppBootstrap, ChampionOverview, DataMode, DataSource, DataStatus, EncounterRecord,
    FinalBpRecord, LiveLobby, MatchSummary, PlayerProfile,
};
use player_analysis::summarize_team;
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::collections::{HashMap, HashSet};
use std::sync::{
    OnceLock,
    atomic::{AtomicU64, Ordering},
};
use std::time::{SystemTime, UNIX_EPOCH};
use tauri::State;

static LOBBY_DISK_REQUEST_SEQ: AtomicU64 = AtomicU64::new(0);
static LOBBY_DISK_PROCESS_EPOCH: OnceLock<u64> = OnceLock::new();
static LOBBY_DISK_CACHE_LOCK: tokio::sync::Mutex<()> = tokio::sync::Mutex::const_new(());

fn next_request_seq_value(previous: u64, wall_clock_micros: u64) -> u64 {
    wall_clock_micros.max(previous.saturating_add(1))
}

fn next_lobby_disk_request_seq() -> u64 {
    let wall_clock_micros = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_micros()
        .min(u128::from(u64::MAX)) as u64;
    let mut previous = LOBBY_DISK_REQUEST_SEQ.load(Ordering::SeqCst);
    loop {
        let next = next_request_seq_value(previous, wall_clock_micros);
        match LOBBY_DISK_REQUEST_SEQ.compare_exchange_weak(
            previous,
            next,
            Ordering::SeqCst,
            Ordering::SeqCst,
        ) {
            Ok(_) => return next,
            Err(actual) => previous = actual,
        }
    }
}

fn lobby_disk_process_epoch() -> u64 {
    *LOBBY_DISK_PROCESS_EPOCH.get_or_init(|| {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos();
        let folded = (nanos as u64) ^ ((nanos >> 64) as u64);
        (folded ^ (u64::from(std::process::id()) << 32)).max(1)
    })
}

fn cache_write_is_superseded(
    existing_epoch: u64,
    existing_seq: u64,
    current_epoch: u64,
    current_seq: u64,
) -> bool {
    existing_epoch != 0 && existing_epoch == current_epoch && existing_seq > current_seq
}

#[tauri::command]
pub async fn get_bootstrap(state: State<'_, AppState>) -> Result<AppBootstrap, String> {
    let runtime = state.runtime.read().await;
    let data_mode = runtime.data_mode;
    let mut dashboard = fixtures::dashboard();
    dashboard.connection = runtime.connection.clone();
    if data_mode == DataMode::Live {
        dashboard.recent_matches.clear();
        dashboard.recent_encounters.clear();
        dashboard.cached_champions = 0;
    }
    drop(runtime);
    Ok(AppBootstrap {
        data_mode,
        dashboard,
        config_path: state.config_path.display().to_string(),
        database_path: state.database_path.display().to_string(),
        app_data_path: state.app_data_path.display().to_string(),
        app_version: env!("CARGO_PKG_VERSION").to_string(),
    })
}

#[tauri::command]
pub async fn get_config(state: State<'_, AppState>) -> Result<config::AppConfig, String> {
    Ok(state.runtime.read().await.config.clone())
}

#[tauri::command]
pub async fn save_config(
    value: config::AppConfig,
    state: State<'_, AppState>,
) -> Result<config::AppConfig, String> {
    config::save_preserving_comments(&state.config_path, &value)
        .await
        .map_err(|error| error.to_string())?;
    state.runtime.write().await.config = value.clone();
    crate::hotkeys::update(&value.automation.shortcuts);
    Ok(value)
}

#[tauri::command]
pub async fn set_data_mode(mode: DataMode, state: State<'_, AppState>) -> Result<DataMode, String> {
    state.runtime.write().await.data_mode = mode;
    Ok(mode)
}

#[tauri::command]
pub async fn refresh_connection(
    state: State<'_, AppState>,
) -> Result<lol_domain::ConnectionState, String> {
    let config = state.runtime.read().await.config.clone();
    let connection = live::connection_state(&config).await;
    state.runtime.write().await.connection = connection.clone();
    Ok(connection)
}

#[tauri::command]
pub async fn get_live_lobby(state: State<'_, AppState>) -> Result<LiveLobby, String> {
    let runtime = state.runtime.read().await;
    let mode = runtime.data_mode;
    let config = runtime.config.clone();
    let connection_phase = runtime.connection.phase.clone();
    drop(runtime);
    match mode {
        DataMode::Fixture => Ok(fixtures::live_lobby()),
        DataMode::Replay => {
            let mut lobby = fixtures::live_lobby();
            lobby.phase = "Replay".to_string();
            lobby.id = "replay-latest".to_string();
            Ok(lobby)
        }
        DataMode::Live => {
            let request_seq = next_lobby_disk_request_seq();
            let timeout =
                std::time::Duration::from_secs(config.providers.request_timeout_seconds.max(1));
            let (lobby_result, initial_identity) = tokio::join!(
                tokio::time::timeout(timeout, live::lobby(&config)),
                current_lcu_identity(&config),
            );
            let current_identity =
                verified_current_lcu_identity(&config, initial_identity.as_ref()).await;
            match lobby_result {
                Ok(Ok(mut lobby)) => {
                    // A custom game's lobby endpoint can disappear for a short
                    // window when the game client starts.  Keep only bot seats
                    // from the same game as a disk fallback.  Never merge the
                    // cached human roster: that is how an old custom game used
                    // to reappear after switching accounts or starting a new
                    // normal match.
                    lobby =
                        restore_last_lobby_cache(state.inner(), lobby, current_identity.as_ref())
                            .await;
                    lobby =
                        restore_custom_cache(state.inner(), lobby, current_identity.as_ref()).await;
                    lobby = restore_premade_cache(state.inner(), lobby, current_identity.as_ref())
                        .await;
                    save_custom_cache(
                        state.inner(),
                        &lobby,
                        current_identity.as_ref(),
                        request_seq,
                    )
                    .await?;
                    save_premade_cache(
                        state.inner(),
                        &lobby,
                        current_identity.as_ref(),
                        request_seq,
                    )
                    .await?;
                    save_last_lobby_cache(
                        state.inner(),
                        &lobby,
                        current_identity.as_ref(),
                        request_seq,
                    )
                    .await?;
                    if lobby.ally.is_empty() && lobby.enemy.is_empty() {
                        lobby.recent_match =
                            tokio::time::timeout(timeout, live::latest_match(&config))
                                .await
                                .ok()
                                .and_then(Result::ok)
                                .flatten();
                    }
                    for player in lobby.ally.iter().chain(&lobby.enemy) {
                        state
                            .storage
                            .save_player_profile(player)
                            .await
                            .map_err(|error| error.to_string())?;
                    }
                    let current_puuid = current_identity
                        .as_ref()
                        .and_then(|value| value.get("puuid"))
                        .and_then(Value::as_str);
                    let current_game_name = current_identity
                        .as_ref()
                        .and_then(|value| value.get("gameName"))
                        .and_then(Value::as_str);
                    let current_tag_line = current_identity
                        .as_ref()
                        .and_then(|value| value.get("tagLine"))
                        .and_then(Value::as_str);
                    persist_lobby_history(
                        &state,
                        &lobby,
                        current_puuid,
                        current_game_name,
                        current_tag_line,
                    )
                    .await?;
                    Ok(lobby)
                }
                result => {
                    let error = match result {
                        Ok(Err(error)) => error.to_string(),
                        Err(_) => format!(
                            "实时玩家刷新超过 {} 秒",
                            config.providers.request_timeout_seconds
                        ),
                        Ok(Ok(_)) => unreachable!(),
                    };
                    if let Some(identity) = current_identity.as_ref()
                        && let Some(lobby) = load_last_lobby_cache(
                            state.inner(),
                            identity,
                            retained_phase_for_lobby_error(&error).or_else(|| {
                                retained_phase_for_connection(connection_phase.as_deref())
                            }),
                        )
                        .await
                    {
                        return Ok(lobby);
                    }
                    Err(error)
                }
            }
        }
    }
}

/// Lightweight event-driven roster refresh.  It deliberately skips rank and
/// history requests so a champion pick can reach the UI within one LCU round
/// trip; the regular `get_live_lobby` query continues to fill profile stats.
#[tauri::command]
pub async fn get_live_roster(state: State<'_, AppState>) -> Result<LiveLobby, String> {
    let runtime = state.runtime.read().await;
    let mode = runtime.data_mode;
    let config = runtime.config.clone();
    drop(runtime);
    match mode {
        DataMode::Fixture => Ok(fixtures::live_lobby()),
        DataMode::Replay => {
            let mut lobby = fixtures::live_lobby();
            lobby.phase = "Replay".to_string();
            lobby.id = "replay-latest".to_string();
            Ok(lobby)
        }
        DataMode::Live => {
            let request_seq = next_lobby_disk_request_seq();
            let timeout =
                std::time::Duration::from_secs(config.providers.request_timeout_seconds.max(1));
            let (lobby_result, initial_identity) = tokio::join!(
                tokio::time::timeout(timeout, live::roster(&config)),
                current_lcu_identity(&config),
            );
            let current_identity =
                verified_current_lcu_identity(&config, initial_identity.as_ref()).await;
            let lobby = lobby_result
                .map_err(|_| "实时阵容刷新超时".to_string())?
                .map_err(|error| error.to_string())?;
            // The fast path is also used immediately after an application
            // restart, when the client may expose only human seats for a few
            // rounds. Reuse the same guarded bot-only disk fallback as the
            // enriched path so the first paint does not lose custom bots.
            let lobby = restore_custom_cache(state.inner(), lobby, current_identity.as_ref()).await;
            let lobby =
                restore_premade_cache(state.inner(), lobby, current_identity.as_ref()).await;
            save_custom_cache(
                state.inner(),
                &lobby,
                current_identity.as_ref(),
                request_seq,
            )
            .await?;
            save_premade_cache(
                state.inner(),
                &lobby,
                current_identity.as_ref(),
                request_seq,
            )
            .await?;
            save_last_lobby_cache(
                state.inner(),
                &lobby,
                current_identity.as_ref(),
                request_seq,
            )
            .await?;
            Ok(lobby)
        }
    }
}

const CUSTOM_LOBBY_CACHE_KEY: &str = "last-custom-v2";
const PREMADE_LOBBY_CACHE_KEY: &str = "last-premade-v1";
const LAST_LOBBY_CACHE_PREFIX: &str = "last-live-v2";

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct CachedCustomLobby {
    lobby: LiveLobby,
    owner_puuid: String,
    owner_game_name: String,
    owner_tag_line: String,
    #[serde(default)]
    request_epoch: u64,
    #[serde(default)]
    request_seq: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct CachedLiveLobby {
    lobby: LiveLobby,
    owner_puuid: String,
    #[serde(default)]
    has_game_order: bool,
    #[serde(default)]
    request_epoch: u64,
    #[serde(default)]
    request_seq: u64,
}

async fn current_lcu_identity(config: &config::AppConfig) -> Option<Value> {
    let client = live::client(config).await.ok()?;
    let summoner = client.current_summoner().await.ok()?;
    Some(
        summoner
            .as_array()
            .and_then(|values| values.first())
            .cloned()
            .unwrap_or(summoner),
    )
}

fn identity_puuid(identity: &Value) -> Option<&str> {
    identity
        .get("puuid")
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|value| !value.is_empty())
}

fn identity_text<'a>(identity: &'a Value, key: &str) -> &'a str {
    identity
        .get(key)
        .and_then(Value::as_str)
        .map(str::trim)
        .unwrap_or_default()
}

fn same_lcu_identity(initial: &Value, current: &Value) -> bool {
    match (identity_puuid(initial), identity_puuid(current)) {
        (Some(initial), Some(current)) => initial == current,
        (None, None) => {
            let initial_name = identity_text(initial, "gameName");
            let current_name = identity_text(current, "gameName");
            let initial_tag = identity_text(initial, "tagLine");
            let current_tag = identity_text(current, "tagLine");
            !initial_name.is_empty()
                && !initial_tag.is_empty()
                && initial_name.eq_ignore_ascii_case(current_name)
                && initial_tag.eq_ignore_ascii_case(current_tag)
        }
        _ => false,
    }
}

async fn verified_current_lcu_identity(
    config: &config::AppConfig,
    initial: Option<&Value>,
) -> Option<Value> {
    let initial = initial?;
    let current = current_lcu_identity(config).await?;
    same_lcu_identity(initial, &current).then_some(current)
}

fn cached_custom_lobby(lobby: &LiveLobby, identity: &Value) -> Option<CachedCustomLobby> {
    let owner_puuid = identity
        .get("puuid")
        .and_then(Value::as_str)
        .unwrap_or_default()
        .trim()
        .to_string();
    let owner_game_name = identity
        .get("gameName")
        .or_else(|| identity.get("displayName"))
        .and_then(Value::as_str)
        .unwrap_or_default()
        .trim()
        .to_string();
    let owner_tag_line = identity
        .get("tagLine")
        .and_then(Value::as_str)
        .unwrap_or_default()
        .trim()
        .to_string();
    if owner_puuid.is_empty() && owner_game_name.is_empty() {
        return None;
    }
    Some(CachedCustomLobby {
        lobby: lobby.clone(),
        owner_puuid,
        owner_game_name,
        owner_tag_line,
        request_epoch: lobby_disk_process_epoch(),
        request_seq: 0,
    })
}

fn custom_cache_owner_matches(cache: &CachedCustomLobby, identity: &Value) -> bool {
    let current_puuid = identity
        .get("puuid")
        .and_then(Value::as_str)
        .unwrap_or_default()
        .trim();
    if !cache.owner_puuid.is_empty() {
        return !current_puuid.is_empty() && cache.owner_puuid == current_puuid;
    }
    let current_name = identity
        .get("gameName")
        .or_else(|| identity.get("displayName"))
        .and_then(Value::as_str)
        .unwrap_or_default()
        .trim();
    let current_tag = identity
        .get("tagLine")
        .and_then(Value::as_str)
        .unwrap_or_default()
        .trim();
    !cache.owner_game_name.is_empty()
        && cache.owner_game_name.eq_ignore_ascii_case(current_name)
        && (cache.owner_tag_line.is_empty()
            || (!current_tag.is_empty() && cache.owner_tag_line.eq_ignore_ascii_case(current_tag)))
}

fn retained_phase_for_lobby_error(error: &str) -> Option<&'static str> {
    let phase = error.strip_prefix("当前客户端阶段为 ")?.split_once('，')?.0;
    retained_phase_for_connection(Some(phase))
}

fn retained_phase_for_connection(phase: Option<&str>) -> Option<&'static str> {
    match phase?.trim() {
        "PreEndOfGame" => Some("PreEndOfGame"),
        "WaitingForStats" => Some("WaitingForStats"),
        "EndOfGame" => Some("EndOfGame"),
        "Lobby" | "None" | "Matchmaking" | "ReadyCheck" | "TerminatedInError" => Some("Retained"),
        _ => None,
    }
}

fn last_lobby_cache_key(identity: &Value) -> Option<String> {
    identity_puuid(identity).map(|puuid| format!("{LAST_LOBBY_CACHE_PREFIX}:{puuid}"))
}

fn phase_has_game_order(phase: &str) -> bool {
    matches!(
        phase,
        "GameStart" | "InProgress" | "WatchInProgress" | "Spectating" | "Watching"
    )
}

fn terminal_game_phase(phase: &str) -> bool {
    matches!(phase, "PreEndOfGame" | "WaitingForStats" | "EndOfGame")
}

fn cached_live_lobby(
    lobby: &LiveLobby,
    identity: &Value,
    request_seq: u64,
) -> Option<CachedLiveLobby> {
    let owner_puuid = identity_puuid(identity)?.to_string();
    Some(CachedLiveLobby {
        lobby: lobby.clone(),
        owner_puuid,
        has_game_order: phase_has_game_order(&lobby.phase),
        request_epoch: lobby_disk_process_epoch(),
        request_seq,
    })
}

fn last_lobby_owner_matches(cache: &CachedLiveLobby, identity: &Value) -> bool {
    identity_puuid(identity).is_some_and(|puuid| cache.owner_puuid == puuid)
}

fn retained_owned_lobby(
    stored: &CachedLiveLobby,
    identity: &Value,
    phase: Option<&str>,
) -> Option<LiveLobby> {
    let phase = phase?;
    if !last_lobby_owner_matches(stored, identity) {
        return None;
    }
    let mut lobby = stored.lobby.clone();
    lobby.phase = phase.to_string();
    Some(lobby)
}

async fn load_last_lobby_cache(
    state: &AppState,
    identity: &Value,
    phase: Option<&str>,
) -> Option<LiveLobby> {
    let key = last_lobby_cache_key(identity)?;
    let stored = state
        .storage
        .get_cache::<CachedLiveLobby>("live-lobby", &key)
        .await
        .ok()
        .flatten()?;
    retained_owned_lobby(&stored, identity, phase)
}

fn restore_owned_last_lobby(
    current: LiveLobby,
    stored: &CachedLiveLobby,
    identity: &Value,
) -> LiveLobby {
    if !last_lobby_owner_matches(stored, identity)
        || !exact_same_numeric_game(&current, &stored.lobby)
    {
        return current;
    }
    if current.ally.is_empty() && current.enemy.is_empty() {
        let mut restored = stored.lobby.clone();
        restored.phase = current.phase;
        return restored;
    }
    if !stored.has_game_order
        || !terminal_game_phase(&current.phase)
        || stored.lobby.ally.len() < current.ally.len()
        || stored.lobby.enemy.len() < current.enemy.len()
    {
        return current;
    }

    let mut restored = current.clone();
    restored.ally = restore_same_game_team(&current.ally, &stored.lobby.ally);
    restored.enemy = restore_same_game_team(&current.enemy, &stored.lobby.enemy);
    preserve_same_numeric_game_premades(&mut restored, &stored.lobby);
    sync_cached_lobby_teams(&mut restored);
    if last_lobby_quality(&restored) < last_lobby_quality(&current) {
        return current;
    }
    restored
}

async fn restore_last_lobby_cache(
    state: &AppState,
    lobby: LiveLobby,
    identity: Option<&Value>,
) -> LiveLobby {
    let Some(identity) = identity else {
        return lobby;
    };
    let Some(key) = last_lobby_cache_key(identity) else {
        return lobby;
    };
    let Some(stored) = state
        .storage
        .get_cache::<CachedLiveLobby>("live-lobby", &key)
        .await
        .ok()
        .flatten()
    else {
        return lobby;
    };
    restore_owned_last_lobby(lobby, &stored, identity)
}

fn has_premade_evidence(lobby: &LiveLobby) -> bool {
    lobby
        .ally
        .iter()
        .chain(&lobby.enemy)
        .any(|player| player.is_premade == Some(true) || !player.premade_with.is_empty())
}

fn should_cache_last_lobby(lobby: &LiveLobby) -> bool {
    lobby.id.parse::<i64>().is_ok_and(|id| id > 0)
        && (!lobby.ally.is_empty() || !lobby.enemy.is_empty())
}

fn has_known_player_name(player: &PlayerProfile) -> bool {
    let name = player.game_name.trim();
    !name.is_empty()
        && name != "未知玩家"
        && !name.starts_with("蓝方玩家")
        && !name.starts_with("红方玩家")
}

fn has_known_position(player: &PlayerProfile) -> bool {
    matches!(
        player
            .assigned_position
            .trim()
            .to_ascii_uppercase()
            .as_str(),
        "TOP" | "JUNGLE" | "MIDDLE" | "MID" | "BOTTOM" | "BOT" | "ADC" | "UTILITY" | "SUPPORT"
    )
}

fn player_id_quality(player: &PlayerProfile) -> u8 {
    let id = player.puuid.trim();
    if id.is_empty()
        || id.starts_with("ally-slot-")
        || id.starts_with("enemy-slot-")
        || id.starts_with("ally-bot-")
        || id.starts_with("enemy-bot-")
    {
        0
    } else if id.chars().all(|character| character.is_ascii_digit()) {
        1
    } else {
        2
    }
}

fn last_lobby_quality(lobby: &LiveLobby) -> (usize, usize, usize, usize, usize, usize) {
    let players = lobby.ally.iter().chain(&lobby.enemy).collect::<Vec<_>>();
    (
        players
            .iter()
            .filter(|player| {
                (has_known_player_name(player) && player_id_quality(player) > 0)
                    || (player.is_bot && player.champion_id > 0)
            })
            .count(),
        players
            .iter()
            .filter(|player| player_id_quality(player) == 2)
            .count(),
        players
            .iter()
            .filter(|player| has_known_player_name(player))
            .count(),
        players
            .iter()
            .filter(|player| player.champion_id > 0)
            .count(),
        players
            .iter()
            .filter(|player| has_known_position(player))
            .count(),
        players.len(),
    )
}

fn player_order_key(player: &PlayerProfile) -> String {
    if has_known_player_name(player) {
        return format!(
            "name:{}#{}",
            player.game_name.trim().to_lowercase(),
            player.tag_line.trim().to_lowercase()
        );
    }
    if player_id_quality(player) > 0 {
        return format!("id:{}", player.puuid.trim());
    }
    format!(
        "slot:{}:{}:{}",
        player.is_bot, player.champion_id, player.assigned_position
    )
}

fn last_lobby_topology(lobby: &LiveLobby) -> Vec<String> {
    lobby
        .ally
        .iter()
        .map(|player| format!("ally:{}", player_order_key(player)))
        .chain(
            lobby
                .enemy
                .iter()
                .map(|player| format!("enemy:{}", player_order_key(player))),
        )
        .collect()
}

fn sync_cached_lobby_teams(lobby: &mut LiveLobby) {
    lobby.ally_summary = summarize_team("ally", &lobby.ally);
    lobby.enemy_summary = summarize_team("enemy", &lobby.enemy);
    for team in &mut lobby.teams {
        match team.side.as_str() {
            "ally" => {
                team.players = lobby.ally.clone();
                team.summary = Some(lobby.ally_summary.clone());
            }
            "enemy" => {
                team.players = lobby.enemy.clone();
                team.summary = Some(lobby.enemy_summary.clone());
            }
            _ => {}
        }
    }
}

fn merge_same_game_last_lobby(
    mut current: CachedLiveLobby,
    stored: &CachedLiveLobby,
) -> CachedLiveLobby {
    if !exact_same_numeric_game(&current.lobby, &stored.lobby) {
        return current;
    }
    let mut ordered = current.lobby.clone();
    ordered.ally = restore_current_game_order(&current.lobby.ally, &stored.lobby.ally);
    ordered.enemy = restore_current_game_order(&current.lobby.enemy, &stored.lobby.enemy);
    let ordered_is_safe = last_lobby_quality(&ordered) >= last_lobby_quality(&stored.lobby);
    let terminal_order_evidence = !stored.has_game_order
        && terminal_game_phase(&current.lobby.phase)
        && last_lobby_topology(&current.lobby) != last_lobby_topology(&stored.lobby);
    if ordered_is_safe && (current.has_game_order || terminal_order_evidence) {
        current.lobby = ordered;
        current.has_game_order = true;
    } else {
        current.lobby.ally = restore_same_game_team(&current.lobby.ally, &stored.lobby.ally);
        current.lobby.enemy = restore_same_game_team(&current.lobby.enemy, &stored.lobby.enemy);
        current.has_game_order = stored.has_game_order;
    }
    preserve_same_numeric_game_premades(&mut current.lobby, &stored.lobby);
    sync_cached_lobby_teams(&mut current.lobby);
    current
}

async fn save_last_lobby_cache(
    state: &AppState,
    lobby: &LiveLobby,
    identity: Option<&Value>,
    request_seq: u64,
) -> Result<(), String> {
    if !should_cache_last_lobby(lobby) {
        return Ok(());
    }
    let Some(identity) = identity else {
        return Ok(());
    };
    let Some(key) = last_lobby_cache_key(identity) else {
        return Ok(());
    };
    let Some(mut next) = cached_live_lobby(lobby, identity, request_seq) else {
        return Ok(());
    };
    let _guard = LOBBY_DISK_CACHE_LOCK.lock().await;
    let existing = state
        .storage
        .get_cache::<CachedLiveLobby>("live-lobby", &key)
        .await
        .map_err(|error| error.to_string())?;
    if let Some(existing) = existing {
        if cache_write_is_superseded(
            existing.request_epoch,
            existing.request_seq,
            next.request_epoch,
            request_seq,
        ) {
            return Ok(());
        }
        if last_lobby_owner_matches(&existing, identity) {
            next = merge_same_game_last_lobby(next, &existing);
        }
    }
    state
        .storage
        .put_cache("live-lobby", &key, &next, None)
        .await
        .map_err(|error| error.to_string())
}

async fn save_premade_cache(
    state: &AppState,
    lobby: &LiveLobby,
    identity: Option<&Value>,
    request_seq: u64,
) -> Result<(), String> {
    if !lobby.id.parse::<i64>().is_ok_and(|id| id > 0) || !has_premade_evidence(lobby) {
        return Ok(());
    }
    let Some(identity) = identity else {
        return Ok(());
    };
    let Some(mut next) = cached_custom_lobby(lobby, identity) else {
        return Ok(());
    };
    next.request_seq = request_seq;
    let _guard = LOBBY_DISK_CACHE_LOCK.lock().await;
    let existing = state
        .storage
        .get_cache::<CachedCustomLobby>("live-lobby", PREMADE_LOBBY_CACHE_KEY)
        .await
        .map_err(|error| error.to_string())?;
    if let Some(existing) = existing {
        if cache_write_is_superseded(
            existing.request_epoch,
            existing.request_seq,
            next.request_epoch,
            request_seq,
        ) {
            return Ok(());
        }
        if custom_cache_owner_matches(&existing, identity) {
            preserve_same_numeric_game_premades(&mut next.lobby, &existing.lobby);
        }
    }
    state
        .storage
        .put_cache("live-lobby", PREMADE_LOBBY_CACHE_KEY, &next, None)
        .await
        .map_err(|error| error.to_string())
}

fn custom_lobby_quality(lobby: &LiveLobby) -> (usize, usize, usize) {
    let players = lobby.ally.iter().chain(&lobby.enemy).collect::<Vec<_>>();
    (
        players.len(),
        players.iter().filter(|player| player.is_bot).count(),
        players
            .iter()
            .filter(|player| player.champion_id > 0)
            .count(),
    )
}

async fn save_custom_cache(
    state: &AppState,
    lobby: &LiveLobby,
    identity: Option<&Value>,
    request_seq: u64,
) -> Result<(), String> {
    if !should_cache_custom_lobby(lobby) {
        return Ok(());
    }
    let Some(identity) = identity else {
        return Ok(());
    };
    let Some(mut next) = cached_custom_lobby(lobby, identity) else {
        return Ok(());
    };
    next.request_seq = request_seq;
    let _guard = LOBBY_DISK_CACHE_LOCK.lock().await;
    let existing = state
        .storage
        .get_cache::<CachedCustomLobby>("live-lobby", CUSTOM_LOBBY_CACHE_KEY)
        .await
        .map_err(|error| error.to_string())?;
    if let Some(existing) = existing {
        if cache_write_is_superseded(
            existing.request_epoch,
            existing.request_seq,
            next.request_epoch,
            request_seq,
        ) {
            return Ok(());
        }
        if custom_cache_owner_matches(&existing, identity) {
            preserve_same_numeric_game_premades(&mut next.lobby, &existing.lobby);
            if existing.lobby.id == next.lobby.id
                && custom_lobby_quality(&existing.lobby) > custom_lobby_quality(&next.lobby)
            {
                return Ok(());
            }
        }
    }
    state
        .storage
        .put_cache("live-lobby", CUSTOM_LOBBY_CACHE_KEY, &next, None)
        .await
        .map_err(|error| error.to_string())
}

fn contains_custom_marker(value: &str) -> bool {
    let value = value.trim().to_ascii_lowercase();
    ["自定义", "训练", "custom", "practice", "tutorial"]
        .iter()
        .any(|marker| value.contains(marker))
}

fn is_custom_live_lobby(lobby: &LiveLobby) -> bool {
    matches!(lobby.queue_id, 0 | 3140) || contains_custom_marker(&lobby.game_mode)
}

fn should_cache_custom_lobby(lobby: &LiveLobby) -> bool {
    is_custom_live_lobby(lobby)
        && lobby.id.parse::<i64>().is_ok_and(|id| id > 0)
        && (!lobby.ally.is_empty() || !lobby.enemy.is_empty())
        && lobby
            .ally
            .iter()
            .chain(&lobby.enemy)
            .any(|player| player.is_bot)
}

fn is_cached_bot(player: &PlayerProfile) -> bool {
    player.is_bot || player.puuid.starts_with("ally-bot-") || player.puuid.starts_with("enemy-bot-")
}

fn same_profile_key(left: &PlayerProfile, right: &PlayerProfile) -> bool {
    (!left.puuid.is_empty() && left.puuid == right.puuid)
        || (left.game_name != "未知玩家"
            && !left.game_name.is_empty()
            && left.game_name.eq_ignore_ascii_case(&right.game_name)
            && (left.tag_line.is_empty()
                || right.tag_line.is_empty()
                || left.tag_line.eq_ignore_ascii_case(&right.tag_line)))
}

fn same_premade_profile_key(left: &PlayerProfile, right: &PlayerProfile) -> bool {
    let left_has_stable_puuid = has_stable_puuid(left);
    let right_has_stable_puuid = has_stable_puuid(right);
    if left_has_stable_puuid && right_has_stable_puuid {
        return left.puuid == right.puuid;
    }
    if left.game_name == "未知玩家"
        || right.game_name == "未知玩家"
        || left.game_name.is_empty()
        || !left.game_name.eq_ignore_ascii_case(&right.game_name)
    {
        return false;
    }
    !left.tag_line.is_empty()
        && !right.tag_line.is_empty()
        && left.tag_line.eq_ignore_ascii_case(&right.tag_line)
}

fn has_stable_puuid(player: &PlayerProfile) -> bool {
    player_id_quality(player) == 2
}

fn premade_name_key(player: &PlayerProfile) -> Option<String> {
    let name = player.game_name.trim();
    (!name.is_empty() && name != "未知玩家").then(|| name.to_lowercase())
}

fn unique_unclaimed_premade_match(
    player: &PlayerProfile,
    stored: &[PlayerProfile],
    claimed: &[bool],
    current_name_counts: &HashMap<String, usize>,
) -> Option<usize> {
    let name = premade_name_key(player)?;
    if current_name_counts.get(&name).copied().unwrap_or_default() != 1 {
        return None;
    }
    let mut matches = stored.iter().enumerate().filter_map(|(index, cached)| {
        if claimed[index]
            || premade_name_key(cached).as_deref() != Some(name.as_str())
            || (has_stable_puuid(player) && has_stable_puuid(cached))
            || (!player.tag_line.is_empty()
                && !cached.tag_line.is_empty()
                && !player.tag_line.eq_ignore_ascii_case(&cached.tag_line))
        {
            return None;
        }
        Some(index)
    });
    let index = matches.next()?;
    matches.next().is_none().then_some(index)
}

fn same_custom_game(current: &LiveLobby, stored: &LiveLobby) -> bool {
    if current.queue_id != stored.queue_id
        && !(is_custom_live_lobby(current) && is_custom_live_lobby(stored))
    {
        return false;
    }
    let current_id = current.id.trim();
    let stored_id = stored.id.trim();
    let current_numeric = current_id.parse::<i64>().ok().is_some_and(|id| id > 0);
    let stored_numeric = stored_id.parse::<i64>().ok().is_some_and(|id| id > 0);
    if current_numeric && stored_numeric {
        // Numeric game IDs are authoritative: never attach a previous custom
        // game to a new one, even when the same human account is present.
        return current_id == stored_id;
    }

    // During the lobby -> game transition some LCU builds expose a synthetic
    // or empty game ID. A shared human identity is a sufficiently strong
    // anchor for the same custom room; only bot seats are restored below, so
    // stale human profiles can never leak into the new account view.
    let current_humans = current
        .ally
        .iter()
        .chain(&current.enemy)
        .filter(|player| !is_cached_bot(player) && !is_slot_player(player))
        .collect::<Vec<_>>();
    let stored_humans = stored
        .ally
        .iter()
        .chain(&stored.enemy)
        .filter(|player| !is_cached_bot(player) && !is_slot_player(player))
        .collect::<Vec<_>>();
    !current_humans.is_empty()
        && current_humans.iter().any(|current| {
            stored_humans
                .iter()
                .any(|stored| same_profile_key(current, stored))
        })
}

fn exact_same_numeric_game(current: &LiveLobby, stored: &LiveLobby) -> bool {
    current
        .id
        .parse::<i64>()
        .ok()
        .filter(|id| *id > 0)
        .zip(stored.id.parse::<i64>().ok().filter(|id| *id > 0))
        .is_some_and(|(current, stored)| current == stored)
}

fn merge_same_game_premade_evidence(target: &mut PlayerProfile, source: &PlayerProfile) {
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

fn preserve_same_numeric_game_premades(current: &mut LiveLobby, stored: &LiveLobby) {
    if !exact_same_numeric_game(current, stored) {
        return;
    }
    for (current_team, stored_team) in [
        (&mut current.ally, &stored.ally),
        (&mut current.enemy, &stored.enemy),
    ] {
        let current_name_counts = current_team.iter().filter_map(premade_name_key).fold(
            HashMap::<String, usize>::new(),
            |mut counts, name| {
                *counts.entry(name).or_default() += 1;
                counts
            },
        );
        let mut claimed = vec![false; stored_team.len()];
        for player in current_team.iter_mut() {
            let matched = stored_team
                .iter()
                .enumerate()
                .find_map(|(index, candidate)| {
                    (!claimed[index] && same_premade_profile_key(player, candidate))
                        .then_some(index)
                })
                .or_else(|| {
                    unique_unclaimed_premade_match(
                        player,
                        stored_team,
                        &claimed,
                        &current_name_counts,
                    )
                });
            if let Some(index) = matched {
                claimed[index] = true;
                merge_same_game_premade_evidence(player, &stored_team[index]);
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

fn restore_owned_premades(
    mut current: LiveLobby,
    stored: &CachedCustomLobby,
    identity: &Value,
) -> LiveLobby {
    if custom_cache_owner_matches(stored, identity) {
        preserve_same_numeric_game_premades(&mut current, &stored.lobby);
    }
    current
}

async fn restore_premade_cache(
    state: &AppState,
    lobby: LiveLobby,
    identity: Option<&Value>,
) -> LiveLobby {
    let Some(identity) = identity else {
        return lobby;
    };
    let Some(stored) = state
        .storage
        .get_cache::<CachedCustomLobby>("live-lobby", PREMADE_LOBBY_CACHE_KEY)
        .await
        .ok()
        .flatten()
    else {
        return lobby;
    };
    restore_owned_premades(lobby, &stored, identity)
}

fn is_slot_player(player: &PlayerProfile) -> bool {
    player.puuid.starts_with("ally-slot-")
        || player.puuid.starts_with("enemy-slot-")
        || player.game_name.trim().is_empty()
        || player.game_name == "未知玩家"
}

async fn restore_custom_cache(
    state: &AppState,
    lobby: LiveLobby,
    identity: Option<&Value>,
) -> LiveLobby {
    if !is_custom_live_lobby(&lobby) {
        return lobby;
    }
    let Some(identity) = identity else {
        return lobby;
    };
    let Some(stored) = state
        .storage
        .get_cache::<CachedCustomLobby>("live-lobby", CUSTOM_LOBBY_CACHE_KEY)
        .await
        .ok()
        .flatten()
    else {
        return lobby;
    };
    if !custom_cache_owner_matches(&stored, identity) {
        return lobby;
    }
    restore_custom_bot_lobby(lobby, stored.lobby)
}

fn restore_custom_bot_lobby(current: LiveLobby, stored: LiveLobby) -> LiveLobby {
    if !is_custom_live_lobby(&current) || !same_custom_game(&current, &stored) {
        return current;
    }
    let age = Utc::now().signed_duration_since(stored.generated_at);
    if age.num_hours() > 6 || age.num_minutes() < -5 {
        return current;
    }

    let mut lobby = current;
    let exact_numeric_game = lobby
        .id
        .parse::<i64>()
        .ok()
        .filter(|id| *id > 0)
        .zip(stored.id.parse::<i64>().ok().filter(|id| *id > 0))
        .is_some_and(|(current, cached)| current == cached);
    // The cached topology is authoritative for custom rooms.  A custom game
    // may intentionally be asymmetric (for example 4v2), so completeness is
    // based on the stored non-empty seat counts rather than a fixed 5v5.
    let stored_is_complete = !stored.ally.is_empty() || !stored.enemy.is_empty();
    if exact_numeric_game && stored_is_complete {
        let current_has_game_order = matches!(
            lobby.phase.as_str(),
            "GameStart" | "InProgress" | "WatchInProgress"
        ) && lobby.ally.len() == stored.ally.len()
            && lobby.enemy.len() == stored.enemy.len();
        if current_has_game_order {
            // Live Client Data orders a complete in-game roster by position.
            // Keep that topology while carrying the enriched cached fields
            // forward, then persist it as the latest same-game snapshot.
            lobby.ally = restore_current_game_order(&lobby.ally, &stored.ally);
            lobby.enemy = restore_current_game_order(&lobby.enemy, &stored.enemy);
        } else {
            // EndOfGame can return the old champion-select order or collapse a
            // custom roster to its human seats. The last complete in-game
            // snapshot remains the authoritative topology in both cases.
            lobby.ally = restore_same_game_team(&lobby.ally, &stored.ally);
            lobby.enemy = restore_same_game_team(&lobby.enemy, &stored.enemy);
        }
    } else {
        lobby.ally = restore_bot_seats(&lobby.ally, &stored.ally, "ally");
        lobby.enemy = restore_bot_seats(&lobby.enemy, &stored.enemy, "enemy");
    }
    preserve_same_numeric_game_premades(&mut lobby, &stored);
    lobby.ally_summary = summarize_team("ally", &lobby.ally);
    lobby.enemy_summary = summarize_team("enemy", &lobby.enemy);
    for team in &mut lobby.teams {
        match team.side.as_str() {
            "ally" => {
                team.players = lobby.ally.clone();
                team.summary = Some(lobby.ally_summary.clone());
            }
            "enemy" => {
                team.players = lobby.enemy.clone();
                team.summary = Some(lobby.enemy_summary.clone());
            }
            _ => {}
        }
    }
    lobby
}

fn restore_current_game_order(
    current: &[PlayerProfile],
    stored: &[PlayerProfile],
) -> Vec<PlayerProfile> {
    let mut claimed = vec![false; stored.len()];
    current
        .iter()
        .map(|live| {
            let matched = stored.iter().enumerate().find_map(|(index, cached)| {
                (!claimed[index] && same_profile_key(live, cached)).then_some(index)
            });
            let matched = matched.or_else(|| {
                if !is_cached_bot(live) {
                    return None;
                }
                stored.iter().enumerate().find_map(|(index, cached)| {
                    (!claimed[index]
                        && is_cached_bot(cached)
                        && live.champion_id > 0
                        && live.champion_id == cached.champion_id)
                        .then_some(index)
                })
            });
            let Some(index) = matched else {
                return live.clone();
            };
            claimed[index] = true;
            let mut merged = stored[index].clone();
            merge_same_game_player(&mut merged, live);
            merged
        })
        .collect()
}

fn restore_same_game_team(
    current: &[PlayerProfile],
    stored: &[PlayerProfile],
) -> Vec<PlayerProfile> {
    let mut restored = stored.to_vec();
    let mut claimed = vec![false; restored.len()];
    for live in current {
        let matched = restored.iter().enumerate().find_map(|(index, cached)| {
            (!claimed[index] && same_profile_key(live, cached)).then_some(index)
        });
        let matched = matched.or_else(|| {
            if !is_cached_bot(live) {
                return None;
            }
            restored.iter().enumerate().find_map(|(index, cached)| {
                (!claimed[index]
                    && is_cached_bot(cached)
                    && live.champion_id > 0
                    && live.champion_id == cached.champion_id)
                    .then_some(index)
            })
        });
        if let Some(index) = matched {
            claimed[index] = true;
            merge_same_game_player(&mut restored[index], live);
        }
    }
    restored
}

fn merge_same_game_player(cached: &mut PlayerProfile, live: &PlayerProfile) {
    if has_known_player_name(live) {
        if player_id_quality(live) >= player_id_quality(cached) {
            cached.puuid = live.puuid.clone();
        }
        cached.game_name = live.game_name.clone();
    }
    if !live.tag_line.trim().is_empty() {
        cached.tag_line = live.tag_line.clone();
    }
    if live.champion_id > 0 {
        cached.champion_id = live.champion_id;
        cached.champion_name = live.champion_name.clone();
    }
    if live.profile_icon_id > 0 {
        cached.profile_icon_id = live.profile_icon_id;
    }
    if !live.assigned_position.trim().is_empty()
        && !matches!(
            live.assigned_position.to_ascii_uppercase().as_str(),
            "UNKNOWN" | "NONE" | "INVALID"
        )
    {
        cached.assigned_position = live.assigned_position.clone();
    }
    cached.is_bot |= live.is_bot;
    merge_same_game_premade_evidence(cached, live);
}

fn restore_bot_seats(
    current: &[PlayerProfile],
    stored: &[PlayerProfile],
    side: &str,
) -> Vec<PlayerProfile> {
    let mut players = current.to_vec();
    let mut claimed = vec![false; players.len()];
    for cached in stored.iter().filter(|player| is_cached_bot(player)) {
        if let Some(index) = players.iter().enumerate().find_map(|(index, player)| {
            (!claimed[index] && same_profile_key(player, cached)).then_some(index)
        }) {
            copy_bot_fields(&mut players[index], cached);
            claimed[index] = true;
            continue;
        }
        let preferred_slot = players.iter().enumerate().find_map(|(index, player)| {
            if claimed[index] || !is_slot_player(player) {
                return None;
            }
            let same_champion = cached.champion_id > 0 && player.champion_id == cached.champion_id;
            let same_position = !cached.assigned_position.trim().is_empty()
                && !cached.assigned_position.eq_ignore_ascii_case("unknown")
                && cached
                    .assigned_position
                    .eq_ignore_ascii_case(&player.assigned_position);
            (same_champion || same_position).then_some(index)
        });
        let replacement_slot = preferred_slot.or_else(|| {
            players.iter().enumerate().find_map(|(index, player)| {
                (!claimed[index] && is_slot_player(player)).then_some(index)
            })
        });
        let mut restored = cached.clone();
        restored.is_bot = true;
        if restored.puuid.is_empty() {
            restored.puuid = format!("{side}-bot-{}", players.len());
        }
        if let Some(index) = replacement_slot {
            players[index] = restored;
            claimed[index] = true;
            continue;
        }
        if players.len() < stored.len() {
            players.push(restored);
            claimed.push(true);
        }
    }
    players
}

fn copy_bot_fields(target: &mut PlayerProfile, source: &PlayerProfile) {
    target.is_bot = true;
    if target.champion_id == 0 && source.champion_id > 0 {
        target.champion_id = source.champion_id;
        target.champion_name = source.champion_name.clone();
    }
    if target.profile_icon_id == 0 {
        target.profile_icon_id = source.profile_icon_id;
    }
    if target.assigned_position.trim().is_empty() || target.assigned_position == "unknown" {
        target.assigned_position = source.assigned_position.clone();
    }
}

async fn persist_lobby_history(
    state: &State<'_, AppState>,
    lobby: &LiveLobby,
    current_puuid: Option<&str>,
    current_game_name: Option<&str>,
    current_tag_line: Option<&str>,
) -> Result<(), String> {
    if let Ok(game_id) = lobby.id.parse::<i64>()
        && game_id > 0
    {
        for (player, side) in lobby
            .ally
            .iter()
            .map(|player| (player, "ally"))
            .chain(lobby.enemy.iter().map(|player| (player, "enemy")))
            .filter(|(player, _)| {
                !player.puuid.is_empty()
                    && current_puuid != Some(player.puuid.as_str())
                    && !player.puuid.starts_with("ally-slot-")
                    && !player.puuid.starts_with("enemy-slot-")
                    && !same_player_identity(player, current_game_name, current_tag_line)
            })
        {
            state
                .storage
                .record_encounter(&EncounterRecord {
                    game_id,
                    puuid: player.puuid.clone(),
                    game_name: player.game_name.clone(),
                    champion_id: player.champion_id,
                    champion_name: player.champion_name.clone(),
                    side: side.to_string(),
                    result: None,
                    encountered_at: lobby.generated_at,
                })
                .await
                .map_err(|error| error.to_string())?;
        }
    }

    if let Some(record) = final_bp_record(lobby) {
        state
            .storage
            .save_final_bp(&record)
            .await
            .map_err(|error| error.to_string())?;
    }
    Ok(())
}

fn final_bp_record(lobby: &LiveLobby) -> Option<FinalBpRecord> {
    let ally_picks = lobby
        .ally
        .iter()
        .filter(|player| player.champion_id > 0)
        .map(|player| (player.champion_id, player.champion_name.clone()))
        .collect::<Vec<_>>();
    let enemy_picks = lobby
        .enemy
        .iter()
        .filter(|player| player.champion_id > 0)
        .map(|player| (player.champion_id, player.champion_name.clone()))
        .collect::<Vec<_>>();
    if lobby.ally.is_empty()
        || lobby.enemy.is_empty()
        || ally_picks.len() != lobby.ally.len()
        || enemy_picks.len() != lobby.enemy.len()
    {
        return None;
    }
    let (ally_champion_ids, ally_champions) = ally_picks.into_iter().unzip();
    let (enemy_champion_ids, enemy_champions) = enemy_picks.into_iter().unzip();
    Some(FinalBpRecord {
        id: lobby.id.clone(),
        queue_id: lobby.queue_id,
        game_mode: live::canonical_queue_label(i64::from(lobby.queue_id), &lobby.game_mode),
        ally_champion_ids,
        ally_champions,
        enemy_champion_ids,
        enemy_champions,
        ally_score: lobby.ally_summary.score,
        enemy_score: lobby.enemy_summary.score,
        ai_summary: None,
        created_at: lobby.generated_at,
    })
}

fn same_player_identity(
    player: &lol_domain::PlayerProfile,
    current_game_name: Option<&str>,
    current_tag_line: Option<&str>,
) -> bool {
    let Some(current_name) = current_game_name else {
        return false;
    };
    if !current_name.eq_ignore_ascii_case(&player.game_name) {
        return false;
    }
    match (
        current_tag_line
            .map(str::trim)
            .filter(|value| !value.is_empty()),
        (!player.tag_line.trim().is_empty()).then_some(player.tag_line.trim()),
    ) {
        (Some(current_tag), Some(player_tag)) => current_tag.eq_ignore_ascii_case(player_tag),
        _ => true,
    }
}

#[tauri::command]
pub async fn get_match_history(
    summoner_name: Option<String>,
    page: Option<u32>,
    page_size: Option<u32>,
    state: State<'_, AppState>,
) -> Result<Vec<MatchSummary>, String> {
    let runtime = state.runtime.read().await;
    let mode = runtime.data_mode;
    let config = runtime.config.clone();
    drop(runtime);
    let page = page.unwrap_or_default();
    let page_size = page_size.unwrap_or(10).clamp(1, 50);
    let hide_unfinished = config.providers.hide_unfinished_matches;
    if mode != DataMode::Live {
        let matches = fixtures::match_history();
        let start = (page as usize).saturating_mul(page_size as usize);
        return Ok(matches
            .into_iter()
            .filter(|game| !hide_unfinished || !live::is_hidden_match(game))
            .skip(start)
            .take(page_size as usize)
            .collect());
    }
    let timeout = std::time::Duration::from_secs(config.providers.request_timeout_seconds.max(1));
    let explicit_subject = summoner_name
        .as_deref()
        .map(str::trim)
        .filter(|name| !name.is_empty())
        .map(ToString::to_string);
    let current_subject = if explicit_subject.is_none() {
        tokio::time::timeout(
            std::time::Duration::from_millis(1200),
            current_lcu_identity(&config),
        )
        .await
        .ok()
        .flatten()
        .and_then(|identity| {
            identity
                .get("puuid")
                .and_then(Value::as_str)
                .map(str::trim)
                .filter(|puuid| !puuid.is_empty())
                .map(ToString::to_string)
        })
    } else {
        None
    };
    // If the current account cannot be identified, do not use a shared
    // "current" fallback key: after an account switch that could surface the
    // previous account's cached history.
    let cache_key = explicit_subject
        .or(current_subject)
        .map(|subject| format!("{subject}:{page}:{page_size}:hide={hide_unfinished}"));
    match tokio::time::timeout(
        timeout,
        live::match_history(&config, summoner_name.as_deref(), page, page_size),
    )
    .await
    {
        Ok(Ok((puuid, mut matches))) => {
            for game in &mut matches {
                live::normalize_match_queue_label(game);
            }
            let matches = if hide_unfinished {
                matches
                    .into_iter()
                    .filter(|game| !live::is_hidden_match(game))
                    .collect()
            } else {
                matches
            };
            state
                .storage
                .save_matches(&puuid, &matches)
                .await
                .map_err(|error| error.to_string())?;
            if let Some(cache_key) = cache_key.as_deref() {
                state
                    .storage
                    .put_cache(
                        "match-history",
                        cache_key,
                        &matches,
                        Some(Utc::now() + ChronoDuration::minutes(2)),
                    )
                    .await
                    .map_err(|error| error.to_string())?;
            }
            Ok(matches)
        }
        result => {
            let error = match result {
                Ok(Err(error)) => error.to_string(),
                Err(_) => format!(
                    "LCU 战绩刷新超过 {} 秒",
                    config.providers.request_timeout_seconds
                ),
                Ok(Ok(_)) => unreachable!(),
            };
            let hit = if let Some(cache_key) = cache_key.as_deref() {
                state
                    .storage
                    .get_cache_allow_stale::<Vec<MatchSummary>>("match-history", cache_key)
                    .await
                    .map_err(|cause| cause.to_string())?
            } else {
                None
            };
            if let Some(hit) = hit {
                let mut matches = hit.value;
                for game in &mut matches {
                    live::normalize_match_queue_label(game);
                }
                if hide_unfinished {
                    matches.retain(|game| !live::is_hidden_match(game));
                }
                for game in &mut matches {
                    game.data_status = DataStatus {
                        source: if hit.is_stale {
                            DataSource::SqliteStale
                        } else {
                            DataSource::SqliteFresh
                        },
                        fetched_at: hit.updated_at,
                        expires_at: hit.expires_at,
                        is_stale: hit.is_stale,
                        error: Some(error.clone()),
                    };
                }
                return Ok(matches);
            }
            Err(error)
        }
    }
}

#[tauri::command]
pub async fn get_champions(state: State<'_, AppState>) -> Result<Vec<ChampionOverview>, String> {
    let runtime = state.runtime.read().await;
    let mode = runtime.data_mode;
    let config = runtime.config.clone();
    drop(runtime);
    if mode != DataMode::Live {
        return Ok(fixtures::champions());
    }
    let timeout = std::time::Duration::from_secs(config.providers.request_timeout_seconds.max(1));
    let catalog_cache_key = "champions:catalog:v2";
    let cached_catalog = state
        .storage
        .get_cache::<Vec<ChampionOverview>>("lcu", catalog_cache_key)
        .await
        .ok()
        .flatten();
    let (mut catalog, catalog_from_cache) = if let Some(catalog) = cached_catalog {
        (catalog, true)
    } else {
        (
            live::champion_catalog(&config)
                .await
                .map_err(|error| error.to_string())?,
            false,
        )
    };
    if !catalog_from_cache && catalog.iter().all(|champion| champion.base_source == "lcu") {
        state
            .storage
            .put_cache(
                "lcu",
                catalog_cache_key,
                &catalog,
                Some(
                    Utc::now() + ChronoDuration::minutes(config.providers.cache_ttl_minutes as i64),
                ),
            )
            .await
            .map_err(|error| error.to_string())?;
    }
    let cache_key = "ranked:emerald_plus";
    let snapshot = if let Some(snapshot) = state
        .storage
        .get_cache::<opgg_provider::OpggSnapshot>("opgg", cache_key)
        .await
        .ok()
        .flatten()
    {
        Some((snapshot, false, None, true))
    } else {
        match tokio::time::timeout(
            timeout,
            opgg_provider::fetch_ranked("emerald_plus", timeout),
        )
        .await
        {
            Ok(Ok(snapshot)) => {
                state
                    .storage
                    .put_cache(
                        "opgg",
                        cache_key,
                        &snapshot,
                        Some(
                            Utc::now()
                                + ChronoDuration::minutes(
                                    config.providers.cache_ttl_minutes as i64,
                                ),
                        ),
                    )
                    .await
                    .map_err(|error| error.to_string())?;
                Some((snapshot, false, None, false))
            }
            result => {
                let error = match result {
                    Ok(Err(error)) => error.to_string(),
                    Err(_) => format!(
                        "OP.GG 刷新超过 {} 秒",
                        config.providers.request_timeout_seconds
                    ),
                    Ok(Ok(_)) => unreachable!(),
                };
                state
                    .storage
                    .get_cache_allow_stale::<opgg_provider::OpggSnapshot>("opgg", cache_key)
                    .await
                    .map_err(|cause| cause.to_string())?
                    .map(|hit| (hit.value, hit.is_stale, Some(error), false))
            }
        }
    };
    if let Some((snapshot, stale, error, from_cache)) = snapshot {
        for champion in &mut catalog {
            let Some(meta) = snapshot.champions.get(&champion.id).and_then(|values| {
                values
                    .iter()
                    .find(|meta| meta.is_main_position)
                    .or_else(|| values.first())
            }) else {
                continue;
            };
            champion.roles = snapshot
                .champions
                .get(&champion.id)
                .into_iter()
                .flatten()
                .map(|value| value.position.clone())
                .filter(|value| !value.is_empty())
                .collect();
            champion.tier = if meta.tier > 0 {
                format!("T{}", meta.tier)
            } else {
                "-".to_string()
            };
            champion.win_rate = meta.win_rate;
            champion.pick_rate = meta.pick_rate;
            champion.ban_rate = meta.ban_rate;
            champion.data_status = DataStatus {
                source: if stale {
                    DataSource::SqliteStale
                } else if from_cache {
                    DataSource::SqliteFresh
                } else {
                    DataSource::Opgg
                },
                fetched_at: snapshot.fetched_at,
                expires_at: Some(
                    snapshot.fetched_at
                        + ChronoDuration::minutes(config.providers.cache_ttl_minutes as i64),
                ),
                is_stale: stale,
                error: error.clone(),
            };
            champion.stats_source = if stale || from_cache {
                "sqlite".to_string()
            } else {
                "opgg".to_string()
            };
        }
    }
    Ok(catalog)
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AssetPayload {
    kind: String,
    id: i64,
    mime_type: String,
    data_url: String,
    source: String,
}

#[tauri::command]
pub async fn get_asset(
    kind: String,
    id: i64,
    state: State<'_, AppState>,
) -> Result<AssetPayload, String> {
    if let Some((bytes, mime_type)) = state
        .storage
        .asset_blob(&kind, id)
        .await
        .map_err(|error| error.to_string())?
    {
        return Ok(asset_payload(kind, id, mime_type, bytes, "sqlite"));
    }
    let config = state.runtime.read().await.config.clone();
    let timeout = std::time::Duration::from_secs(config.providers.request_timeout_seconds.max(1));
    let (bytes, mime_type) = tokio::time::timeout(timeout, live::asset_binary(&config, &kind, id))
        .await
        .map_err(|_| {
            format!(
                "资源加载超过 {} 秒",
                config.providers.request_timeout_seconds
            )
        })?
        .map_err(|error| error.to_string())?;
    state
        .storage
        .put_asset_blob(&kind, id, &mime_type, &bytes)
        .await
        .map_err(|error| error.to_string())?;
    Ok(asset_payload(kind, id, mime_type, bytes, "lcu"))
}

fn asset_payload(
    kind: String,
    id: i64,
    mime_type: String,
    bytes: Vec<u8>,
    source: &str,
) -> AssetPayload {
    let data_url = format!("data:{mime_type};base64,{}", STANDARD.encode(bytes));
    AssetPayload {
        kind,
        id,
        mime_type,
        data_url,
        source: source.to_string(),
    }
}

#[tauri::command]
pub async fn get_encounters(state: State<'_, AppState>) -> Result<Vec<EncounterRecord>, String> {
    if state.runtime.read().await.data_mode == DataMode::Live {
        state
            .storage
            .recent_encounters(100)
            .await
            .map_err(|error| error.to_string())
    } else {
        Ok(fixtures::encounters())
    }
}

#[tauri::command]
pub async fn get_bp_history(state: State<'_, AppState>) -> Result<Vec<FinalBpRecord>, String> {
    if state.runtime.read().await.data_mode == DataMode::Live {
        state
            .storage
            .final_bp_history(50)
            .await
            .map_err(|error| error.to_string())
    } else {
        Ok(fixtures::bp_history())
    }
}

#[tauri::command]
pub async fn save_match_export(
    game_id: i64,
    format: String,
    content: String,
    state: State<'_, AppState>,
) -> Result<String, String> {
    let extension = match format.as_str() {
        "csv" => "csv",
        "json" => "json",
        _ => return Err("仅支持导出 CSV 或 JSON".to_string()),
    };
    let directory = state.app_data_path.join("exports");
    tokio::fs::create_dir_all(&directory)
        .await
        .map_err(|error| error.to_string())?;
    let path = directory.join(format!("lol-match-{game_id}.{extension}"));
    tokio::fs::write(&path, content)
        .await
        .map_err(|error| error.to_string())?;
    Ok(path.display().to_string())
}

#[tauri::command]
pub async fn send_assessments(
    kind: String,
    state: State<'_, AppState>,
) -> Result<Vec<String>, String> {
    let shortcut_id = {
        let runtime = state.runtime.read().await;
        runtime
            .config
            .automation
            .shortcuts
            .iter()
            .find(|shortcut| shortcut.target == kind)
            .map(|shortcut| shortcut.id.clone())
            .ok_or_else(|| format!("没有为 {kind} 配置快捷消息"))?
    };
    send_shortcut(shortcut_id, state).await
}

#[tauri::command]
pub async fn run_automation(
    state: State<'_, AppState>,
) -> Result<Vec<live::AutomationAction>, String> {
    let runtime = state.runtime.read().await;
    if runtime.data_mode != DataMode::Live {
        return Ok(Vec::new());
    }
    if !runtime.config.automation.enabled {
        return Err("自动化总开关未开启".to_string());
    }
    let config = runtime.config.clone();
    drop(runtime);
    live::automation_once(&config)
        .await
        .map_err(|error| error.to_string())
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ShortcutValidation {
    valid: bool,
    errors: Vec<String>,
    preview: String,
}

#[tauri::command]
pub fn validate_shortcut_template(template: String) -> ShortcutValidation {
    let errors = template_errors(&template);
    let preview = if errors.is_empty() {
        let lobby = fixtures::live_lobby();
        lobby
            .ally
            .first()
            .map(|player| render_template(&template, player, "我方"))
            .unwrap_or_default()
    } else {
        String::new()
    };
    ShortcutValidation {
        valid: errors.is_empty(),
        errors,
        preview,
    }
}

#[tauri::command]
pub async fn send_shortcut(
    shortcut_id: String,
    state: State<'_, AppState>,
) -> Result<Vec<String>, String> {
    let runtime = state.runtime.read().await;
    let mode = runtime.data_mode;
    let config = runtime.config.clone();
    drop(runtime);
    let shortcut = config
        .automation
        .shortcuts
        .iter()
        .find(|shortcut| shortcut.id == shortcut_id && shortcut.enabled)
        .cloned()
        .ok_or_else(|| "快捷消息不存在或已停用".to_string())?;
    let validation = template_errors(&shortcut.template);
    if !validation.is_empty() {
        return Err(validation.join("；"));
    }
    let (phase, lines) = build_shortcut_lines(&config, mode, &shortcut).await?;
    if mode != DataMode::Live {
        return Ok(lines);
    }

    if lines.is_empty() {
        return Err("当前阶段没有可发送的快捷消息；请先完成英雄选择或配置可用目标".to_string());
    }

    if matches!(phase.as_str(), "InProgress" | "GameStart") {
        live::send_in_game_chat(&lines, config.automation.shortcut_send_interval_ms)
            .await
            .map_err(|error| error.to_string())?;
        return Ok(lines);
    }
    if !matches!(phase.as_str(), "ChampSelect" | "ReadyCheck") {
        return Err(format!(
            "当前客户端阶段为 {phase}，快捷消息仅支持英雄选择聊天或游戏内键盘发送"
        ));
    }

    let client = live::client(&config)
        .await
        .map_err(|error| error.to_string())?;
    let conversations: Vec<Value> = client
        .get("/lol-chat/v1/conversations")
        .await
        .map_err(|error| error.to_string())?;
    let conversation_id = conversations
        .iter()
        .find(|item| item.get("type").and_then(Value::as_str) == Some("championSelect"))
        .and_then(|item| item.get("id"))
        .and_then(Value::as_str)
        .ok_or_else(|| "未找到英雄选择聊天会话".to_string())?;
    for (index, line) in lines.iter().enumerate() {
        if index > 0 {
            tokio::time::sleep(std::time::Duration::from_millis(
                config
                    .automation
                    .shortcut_send_interval_ms
                    .clamp(250, 5_000),
            ))
            .await;
        }
        let _: Value = client
            .post(
                &format!("/lol-chat/v1/conversations/{conversation_id}/messages"),
                &json!({ "body": line, "type": "chat" }),
            )
            .await
            .map_err(|error| error.to_string())?;
    }
    Ok(lines)
}

/// Resolve a shortcut against the freshest lobby snapshot without performing
/// any side effect. This is shared by preview and real sending paths so the
/// generated text cannot drift from what a shortcut would actually send.
async fn build_shortcut_lines(
    config: &config::AppConfig,
    mode: DataMode,
    shortcut: &config::ShortcutConfig,
) -> Result<(String, Vec<String>), String> {
    let live_phase = if mode == DataMode::Live {
        let client = live::client(config)
            .await
            .map_err(|error| error.to_string())?;
        Some(
            client
                .gameflow_phase()
                .await
                .map_err(|error| error.to_string())?
                .trim()
                .to_string(),
        )
    } else {
        None
    };
    let lobby = match mode {
        DataMode::Live => match live::lobby(config).await {
            Ok(lobby) if !lobby.ally.is_empty() || !lobby.enemy.is_empty() => lobby,
            Ok(lobby) => live::cached_champ_select_lobby().await.unwrap_or(lobby),
            Err(error) => live::cached_champ_select_lobby()
                .await
                .ok_or_else(|| error.to_string())?,
        },
        _ => fixtures::live_lobby(),
    };
    let phase = live_phase
        .as_deref()
        .filter(|value| !value.is_empty())
        .unwrap_or(&lobby.phase)
        .to_string();
    let lines = if shortcut.target == "premade" {
        premade_summary_lines(&lobby)
    } else {
        let players = match shortcut.target.as_str() {
            "ally" => lobby
                .ally
                .iter()
                .map(|player| (player.clone(), "我方"))
                .collect::<Vec<_>>(),
            "enemy" => lobby
                .enemy
                .iter()
                .map(|player| (player.clone(), "敌方"))
                .collect(),
            "lobby" => lobby
                .ally
                .iter()
                .map(|player| (player.clone(), "我方"))
                .chain(lobby.enemy.iter().map(|player| (player.clone(), "敌方")))
                .collect(),
            "custom" => lobby
                .ally
                .iter()
                .take(1)
                .map(|player| (player.clone(), "我方"))
                .collect(),
            _ => return Err("未知的发送目标".to_string()),
        };
        players
            .iter()
            .flat_map(|(player, team)| {
                render_template_with_recent_count(
                    &shortcut.template,
                    player,
                    team,
                    &phase,
                    config.automation.shortcut_recent_game_count,
                )
                .lines()
                .flat_map(split_chat_line)
                .collect::<Vec<_>>()
            })
            .collect::<Vec<_>>()
    };
    Ok((phase, lines))
}

#[tauri::command]
pub async fn preview_shortcut(
    shortcut_id: String,
    state: State<'_, AppState>,
) -> Result<Vec<String>, String> {
    let runtime = state.runtime.read().await;
    let mode = runtime.data_mode;
    let config = runtime.config.clone();
    drop(runtime);
    let shortcut = config
        .automation
        .shortcuts
        .iter()
        .find(|shortcut| shortcut.id == shortcut_id)
        .cloned()
        .ok_or_else(|| "快捷消息不存在或已停用".to_string())?;
    let validation = template_errors(&shortcut.template);
    if !validation.is_empty() {
        return Err(validation.join("；"));
    }
    let (_, lines) = build_shortcut_lines(&config, mode, &shortcut).await?;
    Ok(lines)
}

fn premade_summary_lines(lobby: &LiveLobby) -> Vec<String> {
    let ally = premade_groups(&lobby.ally);
    let enemy = premade_groups(&lobby.enemy);
    vec![
        format!("敌方开黑：{}", format_premade_groups(&enemy)),
        format!("我方开黑：{}", format_premade_groups(&ally)),
    ]
}

fn premade_groups(players: &[PlayerProfile]) -> Vec<Vec<String>> {
    let mut seen = HashSet::new();
    let mut groups = Vec::new();
    for player in players
        .iter()
        .filter(|player| player.is_premade == Some(true))
    {
        let mut names = player.premade_with.clone();
        names.push(player.game_name.clone());
        names.sort_unstable();
        let key = names.join("\u{1f}");
        if seen.insert(key) {
            groups.push(names);
        }
    }
    groups.sort_by_key(|group| group.first().cloned().unwrap_or_default());
    groups
}

fn format_premade_groups(groups: &[Vec<String>]) -> String {
    if groups.is_empty() {
        return "[]".to_string();
    }
    groups
        .iter()
        .map(|group| format!("[{}]", group.join("、")))
        .collect::<Vec<_>>()
        .join("；")
}

const TEMPLATE_FIELDS: &[&str] = &[
    "name",
    "tag",
    "position",
    "rank",
    "lp",
    "score",
    "recent_wins",
    "recent_losses",
    "recent_win_rate",
    "recent_games",
    "streak",
    "kda",
    "current_champion",
    "champion_games",
    "champion_win_rate",
    "top_champions",
    "premade",
    "risk",
    "team",
];

// 英雄联盟聊天输入框有长度上限；模板中的每一行仍保持独立发送，过长时再按字符拆分。
const MAX_CHAT_LINE_CHARS: usize = 120;

fn split_chat_line(line: &str) -> Vec<String> {
    let trimmed = line.trim();
    if trimmed.is_empty() {
        return Vec::new();
    }
    let chars = trimmed.chars().collect::<Vec<_>>();
    chars
        .chunks(MAX_CHAT_LINE_CHARS)
        .map(|chunk| chunk.iter().collect::<String>())
        .collect()
}

fn template_errors(template: &str) -> Vec<String> {
    let mut errors = Vec::new();
    if template.trim().is_empty() {
        errors.push("模板不能为空".to_string());
    }
    if template.matches('{').count() != template.matches('}').count() {
        errors.push("占位符括号没有闭合".to_string());
        return errors;
    }
    let mut rest = template;
    while let Some(start) = rest.find('{') {
        let after = &rest[start + 1..];
        let Some(end) = after.find('}') else { break };
        let field = &after[..end];
        if !TEMPLATE_FIELDS.contains(&field) {
            errors.push(format!("未知占位符：{{{field}}}"));
        }
        rest = &after[end + 1..];
    }
    errors.sort();
    errors.dedup();
    errors
}

fn position_label(position: &str) -> String {
    match position.trim().to_ascii_uppercase().as_str() {
        "TOP" => "上路",
        "JUNGLE" | "JUG" => "打野",
        "MIDDLE" | "MID" => "中路",
        "BOTTOM" | "BOT" | "ADC" => "下路",
        "UTILITY" | "SUPPORT" | "SUP" => "辅助",
        _ => "待定",
    }
    .to_string()
}

fn recent_primary_position(player: &lol_domain::PlayerProfile) -> Option<String> {
    let mut counts = [0_usize; 5];
    for game in player.recent_matches.iter().take(20) {
        let index = match game.position.trim().to_ascii_uppercase().as_str() {
            "TOP" => Some(0),
            "JUNGLE" | "JUG" => Some(1),
            "MIDDLE" | "MID" => Some(2),
            "BOTTOM" | "BOT" | "ADC" => Some(3),
            "UTILITY" | "SUPPORT" | "SUP" => Some(4),
            _ => None,
        };
        if let Some(index) = index {
            counts[index] += 1;
        }
    }
    let (index, count) = counts
        .into_iter()
        .enumerate()
        .max_by_key(|(index, count)| (*count, std::cmp::Reverse(*index)))?;
    (count > 0).then(|| ["上路", "打野", "中路", "下路", "辅助"][index].to_string())
}

fn shortcut_position_label(player: &lol_domain::PlayerProfile, phase: &str) -> String {
    let label = position_label(&player.assigned_position);
    if label != "待定" {
        return label;
    }
    if let Some(label) = recent_primary_position(player) {
        return label;
    }
    let champion_selected = player.champion_id > 0 && player.champion_name != "等待选择";
    if champion_selected
        || matches!(
            phase,
            "GameStart"
                | "InProgress"
                | "EndOfGame"
                | "PreEndOfGame"
                | "WatchInProgress"
                | "Spectating"
                | "Watching"
        )
    {
        "待定".to_string()
    } else {
        "等待选择".to_string()
    }
}

fn rank_label(tier: &str) -> &str {
    match tier.trim().to_ascii_uppercase().as_str() {
        "CHALLENGER" => "王者",
        "GRANDMASTER" => "宗师",
        "MASTER" => "大师",
        "DIAMOND" => "钻石",
        "EMERALD" => "翡翠",
        "PLATINUM" => "铂金",
        "GOLD" => "黄金",
        "SILVER" => "白银",
        "BRONZE" => "青铜",
        "IRON" => "黑铁",
        "UNRANKED" | "" => "未定级",
        _ => tier,
    }
}

fn render_template(template: &str, player: &lol_domain::PlayerProfile, team: &str) -> String {
    render_template_for_phase(template, player, team, "")
}

fn render_template_for_phase(
    template: &str,
    player: &lol_domain::PlayerProfile,
    team: &str,
    phase: &str,
) -> String {
    render_template_with_recent_count(template, player, team, phase, 5)
}

fn render_template_with_recent_count(
    template: &str,
    player: &lol_domain::PlayerProfile,
    team: &str,
    phase: &str,
    recent_game_count: usize,
) -> String {
    let recent = player.recent_matches.iter().take(10).collect::<Vec<_>>();
    let wins = recent.iter().filter(|game| game.win).count();
    let losses = recent.len().saturating_sub(wins);
    let kda = if recent.is_empty() {
        0.0
    } else {
        recent
            .iter()
            .map(|game| f64::from(game.kills + game.assists) / f64::from(game.deaths.max(1)))
            .sum::<f64>()
            / recent.len() as f64
    };
    let streak = player
        .tags
        .iter()
        .find(|tag| {
            matches!(
                tag.key.as_str(),
                "hot" | "slump" | "win-streak" | "loss-streak"
            )
        })
        .or_else(|| player.tags.first())
        .map(|tag| tag.label.as_str())
        .unwrap_or("状态稳定");
    let risk = player
        .tags
        .iter()
        .map(|tag| tag.label.as_str())
        .collect::<Vec<_>>()
        .join("、");
    let top_champions = player
        .top_champions
        .iter()
        .map(|champion| {
            format!(
                "{} {:.0}%",
                champion.champion_name,
                champion.win_rate * 100.0
            )
        })
        .collect::<Vec<_>>()
        .join("、");
    let current_champion_unselected = player.champion_id == 0 || player.champion_name == "等待选择";
    let current_champion = if current_champion_unselected {
        "未选择".to_string()
    } else {
        player.champion_name.clone()
    };
    let recent_games = player
        .recent_matches
        .iter()
        .filter(|game| game.duration_minutes > 0)
        .take(recent_game_count.clamp(1, 10))
        .map(|game| {
            format!(
                "{} {} {}/{}/{}",
                if game.win { "胜" } else { "负" },
                game.champion_name,
                game.kills,
                game.deaths,
                game.assists
            )
        })
        .collect::<Vec<_>>()
        .join("；");
    let values = [
        ("name", player.game_name.clone()),
        (
            "tag",
            player
                .tags
                .first()
                .map(|tag| tag.label.clone())
                .unwrap_or_default(),
        ),
        ("position", shortcut_position_label(player, phase)),
        (
            "rank",
            format!("{} {}", rank_label(&player.rank_tier), player.rank_division)
                .trim()
                .to_string(),
        ),
        ("lp", player.league_points.to_string()),
        ("score", format!("{:.0}", player.score.total)),
        ("recent_wins", wins.to_string()),
        ("recent_losses", losses.to_string()),
        (
            "recent_win_rate",
            format!(
                "{:.0}%",
                wins as f64 / (wins + losses).max(1) as f64 * 100.0
            ),
        ),
        (
            "recent_games",
            if recent_games.is_empty() {
                "暂无近期对局".to_string()
            } else {
                format!("近{}场：{recent_games}", recent_game_count.clamp(1, 10))
            },
        ),
        ("streak", streak.to_string()),
        ("kda", format!("{kda:.2}")),
        ("current_champion", current_champion),
        ("champion_games", player.current_champion_games.to_string()),
        (
            "champion_win_rate",
            format!("{:.0}%", player.current_champion_win_rate * 100.0),
        ),
        ("top_champions", top_champions),
        (
            "premade",
            if player.premade_with.is_empty() {
                "无".to_string()
            } else {
                player.premade_with.join("、")
            },
        ),
        ("risk", risk),
        ("team", team.to_string()),
    ];
    let mut rendered_template = template.to_string();
    if current_champion_unselected {
        // Do not leave a dangling "位置-" when a player has not locked a
        // champion yet.  Custom templates that use the field elsewhere keep
        // the explicit "未选择" value.
        rendered_template =
            rendered_template.replace("{position}-{current_champion}", "{position}");
    }
    values
        .into_iter()
        .fold(rendered_template, |output, (key, value)| {
            output.replace(&format!("{{{key}}}"), &value)
        })
}

#[cfg(test)]
mod shortcut_tests {
    use super::*;

    #[test]
    fn disk_request_sequence_rejects_only_older_writes_from_this_process() {
        let first = next_request_seq_value(0, 1_000_000);
        let same_tick_second = next_request_seq_value(first, 1_000_000);
        assert_eq!(same_tick_second, first + 1);
        assert!(cache_write_is_superseded(7, same_tick_second, 7, first));
        assert!(!cache_write_is_superseded(7, same_tick_second, 8, first));
        assert!(!cache_write_is_superseded(0, u64::MAX, 8, first));
    }

    #[test]
    fn validates_and_renders_shortcut_templates() {
        assert!(template_errors("{position} {name} {score}").is_empty());
        assert!(!template_errors("{unknown}").is_empty());
        assert!(!template_errors("{name").is_empty());
        let lobby = fixtures::live_lobby();
        let output = render_template(
            "{team} {name} {recent_wins}胜 {current_champion}",
            &lobby.ally[0],
            "我方",
        );
        assert!(output.contains("我方"));
        assert!(output.contains(&lobby.ally[0].game_name));
    }

    #[test]
    fn recent_games_placeholder_honors_the_configured_count() {
        let lobby = fixtures::live_lobby();
        let output = render_template_with_recent_count(
            "{recent_games}",
            &lobby.ally[0],
            "我方",
            "InProgress",
            3,
        );

        assert!(output.starts_with("近3场："));
        assert_eq!(output.matches('；').count(), 2);
        assert!(output.contains('/'));
    }

    #[test]
    fn splits_multiline_and_long_chat_messages() {
        let lines = "  第一行\n\n第二行  "
            .lines()
            .flat_map(split_chat_line)
            .collect::<Vec<_>>();
        assert_eq!(lines, vec!["第一行", "第二行"]);
        assert_eq!(
            split_chat_line(&"a".repeat(MAX_CHAT_LINE_CHARS + 1)).len(),
            2
        );
    }

    #[tokio::test]
    async fn default_chat_shortcuts_generate_only_non_empty_lines() {
        let config = config::AppConfig::default();
        for (target, expected_count) in [("premade", 2), ("enemy", 5), ("ally", 5)] {
            let shortcut = config
                .automation
                .shortcuts
                .iter()
                .find(|shortcut| shortcut.target == target)
                .expect("default shortcut");
            let (_, lines) = build_shortcut_lines(&config, DataMode::Fixture, shortcut)
                .await
                .expect("default shortcut lines");

            assert_eq!(lines.len(), expected_count, "target: {target}");
            assert!(
                lines.iter().all(|line| !line.trim().is_empty()),
                "target: {target}"
            );
        }
    }

    #[test]
    fn exact_same_game_cache_restores_complete_topology() {
        let mut current = fixtures::live_lobby();
        current.id = "123456".to_string();
        current.queue_id = 3140;
        current.game_mode = "多人训练模式自定义".to_string();
        current.ally.truncate(1);
        current.enemy.truncate(1);
        current.teams[0].players = current.ally.clone();
        current.teams[1].players = current.enemy.clone();

        let mut stored = fixtures::live_lobby();
        stored.id = current.id.clone();
        stored.queue_id = current.queue_id;
        stored.game_mode = current.game_mode.clone();
        for (index, player) in stored.enemy.iter_mut().enumerate() {
            player.puuid = format!("enemy-bot-{index}");
            player.is_bot = true;
            player.game_name = format!("训练机器人 {index}");
        }
        let mut stale_human = stored.ally[0].clone();
        stale_human.puuid = "stale-human".to_string();
        stale_human.game_name = "同局队友".to_string();
        stored.ally[1] = stale_human;

        let restored = restore_custom_bot_lobby(current, stored);
        assert!(restored.enemy.iter().any(|player| player.is_bot));
        assert!(
            restored
                .ally
                .iter()
                .any(|player| player.game_name == "同局队友")
        );
        assert_eq!(restored.ally.len(), 5);
        assert_eq!(restored.enemy.len(), 5);
    }

    #[test]
    fn exact_same_game_cache_does_not_duplicate_current_player_across_teams() {
        let mut stored = fixtures::live_lobby();
        stored.id = "901035978819".to_string();
        stored.queue_id = 3140;
        stored.game_mode = "多人训练模式自定义".to_string();
        let current_player = stored.ally[0].clone();
        let teammate_name = stored.ally[1].game_name.clone();
        for (index, player) in stored
            .ally
            .iter_mut()
            .chain(&mut stored.enemy)
            .enumerate()
            .filter(|(_, player)| player.puuid != current_player.puuid)
        {
            if index >= 2 {
                player.is_bot = true;
                player.puuid = format!("cached-bot-{index}");
            }
        }

        let mut current = stored.clone();
        current.ally = vec![current_player.clone()];
        current.enemy = vec![current_player.clone()];
        let restored = restore_custom_bot_lobby(current, stored);
        let players = restored
            .ally
            .iter()
            .chain(&restored.enemy)
            .collect::<Vec<_>>();
        assert_eq!(players.len(), 10);
        assert_eq!(
            players
                .iter()
                .filter(|player| player.puuid == current_player.puuid)
                .count(),
            1
        );
        assert!(
            players
                .iter()
                .any(|player| player.game_name == teammate_name)
        );
    }

    #[test]
    fn end_of_game_false_does_not_clear_cached_premade_evidence() {
        let mut cached = fixtures::live_lobby().ally[0].clone();
        cached.is_premade = Some(true);
        cached.premade_with = vec!["同局队友".to_string()];
        let mut live = cached.clone();
        live.is_premade = Some(false);
        live.premade_with.clear();

        merge_same_game_player(&mut cached, &live);
        assert_eq!(cached.is_premade, Some(true));
        assert_eq!(cached.premade_with, vec!["同局队友"]);
    }

    #[test]
    fn premade_cache_is_strictly_scoped_to_the_numeric_game_id() {
        let mut stored = fixtures::live_lobby();
        stored.id = "1001".to_string();
        stored.ally[0].is_premade = Some(true);
        stored.ally[0].premade_with = vec![stored.ally[1].game_name.clone()];
        let mut next = stored.clone();
        next.id = "1002".to_string();
        next.ally[0].is_premade = Some(false);
        next.ally[0].premade_with.clear();

        preserve_same_numeric_game_premades(&mut next, &stored);
        assert_eq!(next.ally[0].is_premade, Some(false));
        assert!(next.ally[0].premade_with.is_empty());
    }

    #[test]
    fn temporary_slot_ids_are_not_used_to_restore_premade_evidence() {
        let mut stored = fixtures::live_lobby();
        stored.id = "1001".to_string();
        stored.ally[0].puuid = "ally-slot-0".to_string();
        stored.ally[0].game_name = "未知玩家".to_string();
        stored.ally[0].tag_line.clear();
        stored.ally[0].is_premade = Some(true);
        stored.ally[0].premade_with = vec![stored.ally[1].game_name.clone()];
        let mut restarted = stored.clone();
        restarted.ally[0].is_premade = Some(false);
        restarted.ally[0].premade_with.clear();

        preserve_same_numeric_game_premades(&mut restarted, &stored);
        assert_eq!(restarted.ally[0].is_premade, Some(false));
        assert!(restarted.ally[0].premade_with.is_empty());
    }

    #[test]
    fn complete_in_progress_custom_roster_replaces_champion_select_order() {
        let mut stored = fixtures::live_lobby();
        stored.id = "1001".to_string();
        stored.queue_id = 3140;
        stored.game_mode = "自定义".to_string();
        stored.phase = "ChampSelect".to_string();
        for player in stored.ally.iter_mut().skip(1).chain(&mut stored.enemy) {
            player.is_bot = true;
        }
        let mut current = stored.clone();
        current.phase = "InProgress".to_string();
        current.ally.rotate_left(2);
        current.enemy.reverse();
        let expected_ally = current
            .ally
            .iter()
            .map(|player| player.puuid.clone())
            .collect::<Vec<_>>();
        let expected_enemy = current
            .enemy
            .iter()
            .map(|player| player.puuid.clone())
            .collect::<Vec<_>>();

        let restored = restore_custom_bot_lobby(current, stored);

        assert_eq!(
            restored
                .ally
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            expected_ally
        );
        assert_eq!(
            restored
                .enemy
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            expected_enemy
        );
        assert_eq!(
            restored
                .ally
                .iter()
                .chain(&restored.enemy)
                .filter(|player| player.is_bot)
                .count(),
            9
        );
    }

    #[test]
    fn end_of_game_custom_roster_keeps_cached_in_progress_order() {
        let mut stored = fixtures::live_lobby();
        stored.id = "1001".to_string();
        stored.queue_id = 3140;
        stored.game_mode = "自定义".to_string();
        stored.phase = "InProgress".to_string();
        for player in stored.ally.iter_mut().skip(1).chain(&mut stored.enemy) {
            player.is_bot = true;
        }
        stored.ally.rotate_left(2);
        stored.enemy.reverse();
        let expected_ally = stored
            .ally
            .iter()
            .map(|player| player.puuid.clone())
            .collect::<Vec<_>>();
        let expected_enemy = stored
            .enemy
            .iter()
            .map(|player| player.puuid.clone())
            .collect::<Vec<_>>();
        let cached_premade = stored
            .ally
            .iter()
            .find(|player| player.is_premade == Some(true))
            .map(|player| (player.puuid.clone(), player.premade_with.clone()))
            .expect("fixture premade player");
        let mut current = fixtures::live_lobby();
        current.id = "1001".to_string();
        current.queue_id = 3140;
        current.game_mode = "自定义".to_string();
        current.phase = "EndOfGame".to_string();
        for player in current.ally.iter_mut().chain(&mut current.enemy) {
            player.is_premade = Some(false);
            player.premade_with.clear();
        }

        let restored = restore_custom_bot_lobby(current, stored);

        assert_eq!(
            restored
                .ally
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            expected_ally
        );
        assert_eq!(
            restored
                .enemy
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            expected_enemy
        );
        assert_eq!(restored.ally.len() + restored.enemy.len(), 10);
        let restored_premade = restored
            .ally
            .iter()
            .find(|player| player.puuid == cached_premade.0)
            .expect("same cached premade player");
        assert_eq!(restored_premade.is_premade, Some(true));
        assert_eq!(restored_premade.premade_with, cached_premade.1);
    }

    #[test]
    fn custom_cache_never_leaks_into_a_different_game() {
        let mut current = fixtures::live_lobby();
        current.id = "new-game".to_string();
        current.queue_id = 420;
        current.game_mode = "单双排".to_string();
        let mut stored = current.clone();
        stored.id = "old-game".to_string();
        stored.enemy[0].is_bot = true;
        stored.enemy[0].puuid = "enemy-bot-0".to_string();
        let restored = restore_custom_bot_lobby(current.clone(), stored);
        assert_eq!(restored.enemy.len(), current.enemy.len());
        assert!(restored.enemy.iter().all(|player| !player.is_bot));
    }

    #[test]
    fn custom_queue_3140_is_detected_without_mode_text_or_visible_bots() {
        let mut lobby = fixtures::live_lobby();
        lobby.queue_id = 3140;
        lobby.game_mode.clear();
        for player in lobby.ally.iter_mut().chain(&mut lobby.enemy) {
            player.is_bot = false;
        }
        assert!(is_custom_live_lobby(&lobby));
    }

    #[test]
    fn numeric_game_ids_never_restore_bots_across_games() {
        let mut current = fixtures::live_lobby();
        current.id = "1002".to_string();
        current.queue_id = 3140;
        current.game_mode = "自定义".to_string();
        current.enemy.truncate(1);
        let mut stored = current.clone();
        stored.id = "1001".to_string();
        let mut bot = stored.enemy[0].clone();
        bot.puuid = "enemy-bot-stable".to_string();
        bot.is_bot = true;
        stored.enemy.push(bot);
        let restored = restore_custom_bot_lobby(current.clone(), stored);
        assert_eq!(restored.enemy.len(), current.enemy.len());
        assert!(restored.enemy.iter().all(|player| !player.is_bot));
    }

    #[test]
    fn cached_bots_replace_full_placeholder_teams() {
        let mut current = fixtures::live_lobby();
        current.id = "1001".to_string();
        current.queue_id = 3140;
        current.game_mode = "自定义".to_string();
        let template = current.enemy[0].clone();
        current.enemy = (0..5)
            .map(|index| {
                let mut player = template.clone();
                player.puuid = format!("enemy-slot-{index}");
                player.game_name = "未知玩家".to_string();
                player.champion_id = 0;
                player.is_bot = false;
                player
            })
            .collect();
        let mut stored = current.clone();
        stored.enemy = (0..5)
            .map(|index| {
                let mut player = template.clone();
                player.puuid = format!("enemy-bot-{index}");
                player.game_name = format!("训练机器人 {index}");
                player.champion_id = 10 + index;
                player.is_bot = true;
                player
            })
            .collect();
        let restored = restore_custom_bot_lobby(current, stored);
        assert_eq!(restored.enemy.len(), 5);
        assert_eq!(
            restored.enemy.iter().filter(|player| player.is_bot).count(),
            5
        );
        assert!(
            restored
                .enemy
                .iter()
                .all(|player| !player.puuid.contains("-slot-"))
        );
    }

    #[test]
    fn asymmetric_custom_cache_never_forces_five_vs_five_or_duplicates() {
        let mut stored = fixtures::live_lobby();
        stored.id = "440022".to_string();
        stored.queue_id = 3140;
        stored.game_mode = "多人训练模式自定义".to_string();
        stored.ally.truncate(4);
        stored.enemy.truncate(2);
        for (index, player) in stored
            .ally
            .iter_mut()
            .chain(&mut stored.enemy)
            .enumerate()
            .skip(1)
        {
            player.is_bot = true;
            player.puuid = format!("cached-bot-{index}");
            player.game_name = format!("训练机器人 {index}");
        }
        let mut current = stored.clone();
        current.phase = "InProgress".to_string();
        current.ally = vec![stored.ally[0].clone(), stored.ally[0].clone()];
        current.enemy = vec![stored.enemy[0].clone()];
        current.teams[0].players = current.ally.clone();
        current.teams[1].players = current.enemy.clone();

        let restored = restore_custom_bot_lobby(current, stored);
        assert_eq!(restored.ally.len(), 4);
        assert_eq!(restored.enemy.len(), 2);
        let identities = restored
            .ally
            .iter()
            .chain(&restored.enemy)
            .map(|player| player.puuid.clone())
            .collect::<std::collections::HashSet<_>>();
        assert_eq!(identities.len(), 6);
    }

    #[test]
    fn custom_cache_owner_must_match_the_logged_in_account() {
        let cache = CachedCustomLobby {
            lobby: fixtures::live_lobby(),
            owner_puuid: "account-a".to_string(),
            owner_game_name: "账号A".to_string(),
            owner_tag_line: "11111".to_string(),
            request_epoch: 0,
            request_seq: 0,
        };
        assert!(custom_cache_owner_matches(
            &cache,
            &json!({ "puuid": "account-a", "gameName": "账号A", "tagLine": "11111" })
        ));
        assert!(!custom_cache_owner_matches(
            &cache,
            &json!({ "puuid": "account-b", "gameName": "账号B", "tagLine": "22222" })
        ));
        assert!(!custom_cache_owner_matches(
            &cache,
            &json!({ "gameName": "账号A", "tagLine": "11111" })
        ));
    }

    #[test]
    fn retained_lobby_is_available_only_for_the_owner_and_idle_or_settlement_phases() {
        let identity = json!({
            "puuid": "account-a",
            "gameName": "账号A",
            "tagLine": "11111"
        });
        let mut stored_lobby = fixtures::live_lobby();
        stored_lobby.id = "9001002012".to_string();
        let stored = cached_live_lobby(&stored_lobby, &identity, 1).expect("owned lobby");
        assert_ne!(
            last_lobby_cache_key(&identity),
            last_lobby_cache_key(&json!({ "puuid": "account-b" }))
        );
        assert_eq!(
            retained_phase_for_connection(Some("None")),
            Some("Retained")
        );
        assert_eq!(
            retained_phase_for_connection(Some("EndOfGame")),
            Some("EndOfGame")
        );

        let retained = retained_owned_lobby(
            &stored,
            &identity,
            retained_phase_for_lobby_error("当前客户端阶段为 Lobby，尚未进入英雄选择"),
        )
        .expect("retained lobby");
        assert_eq!(retained.phase, "Retained");

        let settlement = retained_owned_lobby(
            &stored,
            &identity,
            retained_phase_for_lobby_error("当前客户端阶段为 WaitingForStats，尚未进入英雄选择"),
        )
        .expect("settlement lobby");
        assert_eq!(settlement.phase, "WaitingForStats");
        assert!(retained_owned_lobby(&stored, &identity, None).is_none());
        assert!(
            retained_owned_lobby(&stored, &json!({ "puuid": "account-b" }), Some("Retained"))
                .is_none()
        );
        let name_only_identity = json!({ "gameName": "账号A", "tagLine": "11111" });
        assert!(cached_live_lobby(&stored_lobby, &name_only_identity, 2).is_none());

        let mut empty_same_game = fixtures::live_lobby();
        empty_same_game.id = stored.lobby.id.clone();
        empty_same_game.phase = "EndOfGame".to_string();
        empty_same_game.ally.clear();
        empty_same_game.enemy.clear();
        let restored = restore_owned_last_lobby(empty_same_game, &stored, &identity);
        assert_eq!(restored.phase, "EndOfGame");
        assert_eq!(restored.ally.len(), stored.lobby.ally.len());
        assert_eq!(restored.enemy.len(), stored.lobby.enemy.len());

        let mut other_game = restored.clone();
        other_game.id = "9001002999".to_string();
        other_game.ally.clear();
        other_game.enemy.clear();
        let other_game = restore_owned_last_lobby(other_game, &stored, &identity);
        assert!(other_game.ally.is_empty());
        assert!(other_game.enemy.is_empty());
    }

    #[test]
    fn terminal_lobby_restores_the_persisted_in_game_order_after_restart() {
        let identity = json!({
            "puuid": "account-a",
            "gameName": "账号A",
            "tagLine": "11111"
        });
        let mut in_game = fixtures::live_lobby();
        in_game.id = "9001002014".to_string();
        in_game.phase = "InProgress".to_string();
        in_game.ally.rotate_left(2);
        in_game.enemy.reverse();
        in_game.ally[0].is_premade = Some(true);
        in_game.ally[0].premade_with = vec![in_game.ally[1].game_name.clone()];
        let expected_ally = in_game
            .ally
            .iter()
            .map(|player| player.puuid.clone())
            .collect::<Vec<_>>();
        let expected_enemy = in_game
            .enemy
            .iter()
            .map(|player| player.puuid.clone())
            .collect::<Vec<_>>();
        let stored = cached_live_lobby(&in_game, &identity, 1).expect("in-game snapshot");
        assert!(stored.has_game_order);

        let mut terminal = fixtures::live_lobby();
        terminal.id = in_game.id.clone();
        terminal.phase = "EndOfGame".to_string();
        let refreshed_puuid = terminal.ally[0].puuid.clone();
        terminal.ally[0].game_name = "蓝方玩家 1".to_string();
        terminal.ally[0].profile_icon_id = 9876;
        for player in terminal.ally.iter_mut().chain(&mut terminal.enemy) {
            player.is_premade = Some(false);
            player.premade_with.clear();
        }

        let restored = restore_owned_last_lobby(terminal, &stored, &identity);
        assert_eq!(restored.phase, "EndOfGame");
        assert_eq!(
            restored
                .ally
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            expected_ally
        );
        assert_eq!(
            restored
                .enemy
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            expected_enemy
        );
        let refreshed = restored
            .ally
            .iter()
            .find(|player| player.puuid == refreshed_puuid)
            .expect("refreshed player remains in the restored topology");
        assert_eq!(refreshed.profile_icon_id, 9876);
        assert_ne!(refreshed.game_name, "蓝方玩家 1");
        assert_eq!(
            restored.teams[0]
                .players
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            expected_ally
        );
        assert_eq!(
            restored.teams[0]
                .summary
                .as_ref()
                .map(|summary| summary.score),
            Some(restored.ally_summary.score)
        );
        assert!(
            restored
                .ally
                .iter()
                .any(|player| player.is_premade == Some(true))
        );
    }

    #[test]
    fn terminal_order_restore_is_scoped_and_never_drops_current_players() {
        let identity = json!({ "puuid": "account-a" });
        let other_identity = json!({ "puuid": "account-b" });
        let mut in_game = fixtures::live_lobby();
        in_game.id = "9001002015".to_string();
        in_game.phase = "InProgress".to_string();
        in_game.ally.reverse();
        let stored = cached_live_lobby(&in_game, &identity, 1).expect("in-game snapshot");

        let mut terminal = fixtures::live_lobby();
        terminal.id = in_game.id.clone();
        terminal.phase = "EndOfGame".to_string();
        let terminal_order = terminal
            .ally
            .iter()
            .map(|player| player.puuid.clone())
            .collect::<Vec<_>>();

        let wrong_owner = restore_owned_last_lobby(terminal.clone(), &stored, &other_identity);
        assert_eq!(
            wrong_owner
                .ally
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            terminal_order
        );

        let mut other_game = terminal.clone();
        other_game.id = "9001002999".to_string();
        let other_game = restore_owned_last_lobby(other_game, &stored, &identity);
        assert_eq!(
            other_game
                .ally
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            terminal_order
        );

        let mut partial = stored.clone();
        partial.lobby.ally.pop();
        let partial = restore_owned_last_lobby(terminal, &partial, &identity);
        assert_eq!(partial.ally.len(), 5);
        assert_eq!(
            partial
                .ally
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            terminal_order
        );
    }

    #[test]
    fn cache_identity_must_stay_the_same_across_a_lobby_request() {
        let account_a = json!({ "puuid": "account-a", "gameName": "账号A", "tagLine": "11111" });
        let account_a_again =
            json!({ "puuid": "account-a", "gameName": "已改名", "tagLine": "22222" });
        let account_b = json!({ "puuid": "account-b", "gameName": "账号B", "tagLine": "33333" });
        assert!(same_lcu_identity(&account_a, &account_a_again));
        assert!(!same_lcu_identity(&account_a, &account_b));
        assert!(!same_lcu_identity(
            &json!({ "gameName": "同名", "tagLine": "11111" }),
            &json!({ "gameName": "同名", "tagLine": "22222" })
        ));
    }

    #[test]
    fn premade_restore_does_not_match_different_stable_puuids_by_name() {
        let mut stored = fixtures::live_lobby();
        stored.id = "9001002010".to_string();
        stored.ally[0].puuid = "stable-player-a".to_string();
        stored.ally[0].game_name = "同名玩家".to_string();
        stored.ally[0].tag_line.clear();
        stored.ally[0].is_premade = Some(true);

        let mut current = stored.clone();
        current.ally[0].puuid = "stable-player-b".to_string();
        current.ally[0].is_premade = Some(false);
        current.ally[0].premade_with.clear();
        preserve_same_numeric_game_premades(&mut current, &stored);

        assert_eq!(current.ally[0].is_premade, Some(false));
        assert!(current.ally[0].premade_with.is_empty());
    }

    #[test]
    fn premade_restore_uses_an_unstable_name_only_when_it_is_unique() {
        let mut stored = fixtures::live_lobby();
        stored.id = "9001002011".to_string();
        stored.ally[0].game_name = "唯一玩家".to_string();
        stored.ally[0].tag_line.clear();
        stored.ally[0].is_premade = Some(true);
        stored.ally[0].premade_with = vec![stored.ally[1].game_name.clone()];

        let mut current = stored.clone();
        current.ally[0].puuid = "123456".to_string();
        current.ally[0].is_premade = Some(false);
        current.ally[0].premade_with.clear();
        preserve_same_numeric_game_premades(&mut current, &stored);
        assert_eq!(current.ally[0].is_premade, Some(true));

        let mut ambiguous = current.clone();
        ambiguous.ally[0].is_premade = Some(false);
        ambiguous.ally[0].premade_with.clear();
        ambiguous.ally[1].puuid = "ally-slot-1".to_string();
        ambiguous.ally[1].game_name = "唯一玩家".to_string();
        ambiguous.ally[1].tag_line.clear();
        ambiguous.ally[1].is_premade = Some(false);
        preserve_same_numeric_game_premades(&mut ambiguous, &stored);
        assert_eq!(ambiguous.ally[0].is_premade, Some(false));
        assert_eq!(ambiguous.ally[1].is_premade, Some(false));
    }

    #[test]
    fn last_lobby_uses_safe_in_game_order_without_losing_resolved_players() {
        let mut stored = fixtures::live_lobby();
        stored.id = "9001002013".to_string();
        stored.phase = "ChampSelect".to_string();

        let mut in_game = stored.clone();
        in_game.phase = "InProgress".to_string();
        in_game.ally.reverse();
        in_game.enemy.reverse();
        let expected_ally = in_game
            .ally
            .iter()
            .map(|player| player.puuid.clone())
            .collect::<Vec<_>>();
        let expected_enemy = in_game
            .enemy
            .iter()
            .map(|player| player.puuid.clone())
            .collect::<Vec<_>>();

        let stored = cached_live_lobby(&stored, &json!({ "puuid": "account-a" }), 1)
            .expect("champ-select cache");
        let in_game = cached_live_lobby(&in_game, &json!({ "puuid": "account-a" }), 2)
            .expect("in-game cache");
        let ordered = merge_same_game_last_lobby(in_game, &stored);
        assert!(ordered.has_game_order);
        assert_eq!(
            ordered
                .lobby
                .ally
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            expected_ally
        );
        assert_eq!(
            ordered
                .lobby
                .enemy
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            expected_enemy
        );

        let mut placeholders = ordered.lobby.clone();
        for (index, player) in placeholders
            .ally
            .iter_mut()
            .chain(&mut placeholders.enemy)
            .enumerate()
        {
            player.puuid = format!("ally-slot-{index}");
            player.game_name = "未知玩家".to_string();
            player.tag_line.clear();
        }
        placeholders.ally.reverse();
        placeholders.enemy.reverse();
        let placeholders = cached_live_lobby(&placeholders, &json!({ "puuid": "account-a" }), 3)
            .expect("placeholder cache");
        let protected = merge_same_game_last_lobby(placeholders, &ordered);
        assert!(protected.has_game_order);
        assert_eq!(
            protected
                .lobby
                .ally
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            expected_ally
        );
        assert_eq!(
            protected
                .lobby
                .enemy
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            expected_enemy
        );

        let mut terminal = stored.lobby.clone();
        terminal.phase = "EndOfGame".to_string();
        terminal.ally.reverse();
        terminal.enemy.reverse();
        let terminal_expected = terminal
            .ally
            .iter()
            .map(|player| player.puuid.clone())
            .collect::<Vec<_>>();
        let terminal = cached_live_lobby(&terminal, &json!({ "puuid": "account-a" }), 4)
            .expect("terminal cache");
        assert!(!terminal.has_game_order);
        let terminal = merge_same_game_last_lobby(terminal, &stored);
        assert!(terminal.has_game_order);
        assert_eq!(
            terminal
                .lobby
                .ally
                .iter()
                .map(|player| player.puuid.clone())
                .collect::<Vec<_>>(),
            terminal_expected
        );
    }

    #[test]
    fn premade_evidence_restores_after_restart_for_a_normal_game() {
        let identity = json!({
            "puuid": "account-a",
            "gameName": "账号A",
            "tagLine": "11111"
        });
        let mut stored_lobby = fixtures::live_lobby();
        stored_lobby.id = "9001002003".to_string();
        stored_lobby.queue_id = 440;
        stored_lobby.game_mode = "灵活排位".to_string();
        stored_lobby.ally[0].is_premade = Some(true);
        stored_lobby.ally[0].premade_with = vec![stored_lobby.ally[1].game_name.clone()];
        let stored = cached_custom_lobby(&stored_lobby, &identity).expect("owned lobby");

        let mut restarted = stored_lobby.clone();
        restarted.ally[0].is_premade = Some(false);
        restarted.ally[0].premade_with.clear();
        restarted.teams[0].players = restarted.ally.clone();

        let restored = restore_owned_premades(restarted, &stored, &identity);
        assert_eq!(restored.ally[0].is_premade, Some(true));
        assert_eq!(
            restored.ally[0].premade_with,
            vec![restored.ally[1].game_name.clone()]
        );
        assert_eq!(restored.teams[0].players[0].is_premade, Some(true));
    }

    #[test]
    fn premade_evidence_never_restores_for_another_account_or_game() {
        let owner = json!({
            "puuid": "account-a",
            "gameName": "账号A",
            "tagLine": "11111"
        });
        let mut stored_lobby = fixtures::live_lobby();
        stored_lobby.id = "9001002003".to_string();
        stored_lobby.ally[0].is_premade = Some(true);
        stored_lobby.ally[0].premade_with = vec![stored_lobby.ally[1].game_name.clone()];
        let stored = cached_custom_lobby(&stored_lobby, &owner).expect("owned lobby");

        let mut other_game = stored_lobby.clone();
        other_game.id = "9001002004".to_string();
        other_game.ally[0].is_premade = Some(false);
        other_game.ally[0].premade_with.clear();
        let other_game = restore_owned_premades(other_game, &stored, &owner);
        assert_eq!(other_game.ally[0].is_premade, Some(false));
        assert!(other_game.ally[0].premade_with.is_empty());

        let mut other_account_lobby = stored_lobby.clone();
        other_account_lobby.ally[0].is_premade = Some(false);
        other_account_lobby.ally[0].premade_with.clear();
        let other_account = json!({
            "puuid": "account-b",
            "gameName": "账号B",
            "tagLine": "22222"
        });
        let other_account = restore_owned_premades(other_account_lobby, &stored, &other_account);
        assert_eq!(other_account.ally[0].is_premade, Some(false));
        assert!(other_account.ally[0].premade_with.is_empty());
    }

    #[test]
    fn premade_evidence_restores_for_a_custom_game_without_changing_bot_seats() {
        let identity = json!({
            "puuid": "account-a",
            "gameName": "账号A",
            "tagLine": "11111"
        });
        let mut stored_lobby = fixtures::live_lobby();
        stored_lobby.id = "9001002005".to_string();
        stored_lobby.queue_id = 3140;
        stored_lobby.game_mode = "自定义".to_string();
        for (index, player) in stored_lobby.enemy.iter_mut().enumerate() {
            player.puuid = format!("enemy-bot-{index}");
            player.game_name = format!("训练机器人 {index}");
            player.is_bot = true;
        }
        stored_lobby.ally[0].is_premade = Some(true);
        stored_lobby.ally[0].premade_with = vec![stored_lobby.ally[1].game_name.clone()];
        let stored = cached_custom_lobby(&stored_lobby, &identity).expect("owned lobby");

        let expected_bots = stored_lobby
            .enemy
            .iter()
            .map(|player| (player.puuid.clone(), player.champion_id))
            .collect::<Vec<_>>();
        let mut restarted = stored_lobby.clone();
        restarted.ally[0].is_premade = Some(false);
        restarted.ally[0].premade_with.clear();
        let restored = restore_owned_premades(restarted, &stored, &identity);

        assert_eq!(restored.ally[0].is_premade, Some(true));
        assert_eq!(
            restored
                .enemy
                .iter()
                .map(|player| (player.puuid.clone(), player.champion_id))
                .collect::<Vec<_>>(),
            expected_bots
        );
    }

    #[test]
    fn custom_cache_quality_prefers_the_complete_bot_roster() {
        let complete = fixtures::live_lobby();
        let mut partial = complete.clone();
        partial.ally.truncate(1);
        partial.enemy.truncate(1);
        assert!(custom_lobby_quality(&complete) > custom_lobby_quality(&partial));
    }

    #[test]
    fn unselected_template_does_not_leave_a_dash() {
        let mut player = fixtures::live_lobby().ally[0].clone();
        player.champion_id = 0;
        player.champion_name = "等待选择".to_string();
        let output = render_template("{position}-{current_champion}：{name}", &player, "我方");
        assert!(!output.contains("-未选择"));
        assert!(output.contains("上路："));
    }

    #[test]
    fn unknown_position_distinguishes_waiting_from_a_selected_champion() {
        let mut player = fixtures::live_lobby().ally[0].clone();
        player.assigned_position = "NONE".to_string();
        player.recent_matches.clear();
        player.champion_id = 0;
        player.champion_name = "等待选择".to_string();
        let waiting = render_template_for_phase(
            "{position}-{current_champion}：{name}",
            &player,
            "我方",
            "ChampSelect",
        );
        assert!(waiting.starts_with("等待选择："));

        player.champion_id = 18;
        player.champion_name = "麦林炮手".to_string();
        let selected = render_template_for_phase(
            "{position}-{current_champion}：{name}",
            &player,
            "我方",
            "ChampSelect",
        );
        assert!(selected.starts_with("待定-麦林炮手："));
        assert!(!selected.contains("等待选择"));
    }

    #[test]
    fn active_game_shortcut_never_reports_waiting_for_selection() {
        let mut player = fixtures::live_lobby().ally[0].clone();
        player.assigned_position = "unknown".to_string();
        player.recent_matches.clear();
        player.champion_id = 0;
        player.champion_name = "等待选择".to_string();
        let output = render_template_for_phase(
            "{position}-{current_champion}：{name}",
            &player,
            "我方",
            "InProgress",
        );
        assert!(output.starts_with("待定："));
        assert!(!output.contains("等待选择"));
    }

    #[test]
    fn shortcut_positions_are_always_chinese() {
        assert_eq!(position_label("TOP"), "上路");
        assert_eq!(position_label("JUNGLE"), "打野");
        assert_eq!(position_label("MIDDLE"), "中路");
        assert_eq!(position_label("BOTTOM"), "下路");
        assert_eq!(position_label("UTILITY"), "辅助");
    }

    #[test]
    fn shortcut_uses_recent_primary_position_when_lcu_has_no_assignment() {
        let mut player = fixtures::live_lobby().ally[0].clone();
        player.assigned_position = "NONE".to_string();
        for (index, game) in player.recent_matches.iter_mut().enumerate() {
            game.position = if index < 7 { "MIDDLE" } else { "TOP" }.to_string();
        }
        assert_eq!(shortcut_position_label(&player, "InProgress"), "中路");
    }

    #[test]
    fn final_bp_archive_keeps_champion_ids_and_normalizes_queue_before_storage() {
        let mut lobby = fixtures::live_lobby();
        lobby.queue_id = 440;
        lobby.game_mode = "无限乱斗 5v5".to_string();

        let record = final_bp_record(&lobby).expect("complete BP record");

        assert_eq!(record.game_mode, "灵活排位");
        assert_eq!(record.ally_champion_ids.len(), record.ally_champions.len());
        assert_eq!(
            record.enemy_champion_ids.len(),
            record.enemy_champions.len()
        );
        assert_eq!(record.ally_champion_ids[0], lobby.ally[0].champion_id);
        assert_eq!(record.ally_champions[0], lobby.ally[0].champion_name);
    }

    #[test]
    fn cached_match_queue_id_is_backward_compatible_and_normalizes_flex_ranked() {
        let mut cached = fixtures::match_history().remove(0);
        let mut legacy_json = serde_json::to_value(&cached).expect("serialize cached match");
        legacy_json
            .as_object_mut()
            .expect("match object")
            .remove("queueId");
        let mut legacy: MatchSummary =
            serde_json::from_value(legacy_json).expect("deserialize legacy match");
        assert_eq!(legacy.queue_id, 0);
        let legacy_label = legacy.queue_name.clone();
        live::normalize_match_queue_label(&mut legacy);
        assert_eq!(legacy.queue_name, legacy_label);

        cached.queue_id = 440;
        cached.queue_name = "无限乱斗 5v5".to_string();
        live::normalize_match_queue_label(&mut cached);
        assert_eq!(cached.queue_name, "灵活排位");
    }
}
