use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Copy, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum DataMode {
    #[default]
    Live,
    Fixture,
    Replay,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "kebab-case")]
pub enum DataSource {
    Lcu,
    Opgg,
    SqliteFresh,
    SqliteStale,
    Fixture,
    Unavailable,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DataStatus {
    pub source: DataSource,
    pub fetched_at: DateTime<Utc>,
    pub expires_at: Option<DateTime<Utc>>,
    pub is_stale: bool,
    pub error: Option<String>,
}

impl DataStatus {
    pub fn fixture() -> Self {
        Self {
            source: DataSource::Fixture,
            fetched_at: Utc::now(),
            expires_at: None,
            is_stale: false,
            error: None,
        }
    }

    pub fn lcu() -> Self {
        Self {
            source: DataSource::Lcu,
            fetched_at: Utc::now(),
            expires_at: None,
            is_stale: false,
            error: None,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum ConnectionStatus {
    Connected,
    Disconnected,
    Connecting,
    Error,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ConnectionState {
    pub status: ConnectionStatus,
    pub phase: Option<String>,
    pub summoner_name: Option<String>,
    pub game_name: Option<String>,
    pub tag_line: Option<String>,
    pub summoner_level: Option<u32>,
    pub profile_icon_id: Option<i32>,
    pub platform_id: Option<String>,
    pub region: Option<String>,
    pub presence: String,
    pub solo_rank: Option<RankQueueSummary>,
    pub flex_rank: Option<RankQueueSummary>,
    pub queue_label: Option<String>,
    pub message: Option<String>,
    pub checked_at: DateTime<Utc>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RankQueueSummary {
    pub queue_type: String,
    pub tier: String,
    pub division: String,
    pub league_points: i32,
    pub wins: i32,
    pub losses: i32,
}

impl Default for ConnectionState {
    fn default() -> Self {
        Self {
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
            message: Some("未检测到 League Client".to_string()),
            checked_at: Utc::now(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RecentMatch {
    pub game_id: i64,
    pub champion_id: i32,
    pub champion_name: String,
    pub queue_name: String,
    pub position: String,
    pub kills: u16,
    pub deaths: u16,
    pub assists: u16,
    pub duration_minutes: u16,
    pub items: Vec<ItemSummary>,
    pub summoner_spells: Vec<SpellSummary>,
    pub runes: Vec<RuneSummary>,
    pub damage_dealt: u32,
    pub damage_taken: u32,
    pub heal: u32,
    pub gold_earned: u32,
    pub cs: u16,
    pub damage_share: f64,
    pub kill_participation: f64,
    #[serde(default)]
    pub solo_kills: Option<u16>,
    #[serde(default)]
    pub takedowns_first_x_minutes: Option<u16>,
    #[serde(default)]
    pub jungle_cs_before_10_minutes: Option<f64>,
    #[serde(default)]
    pub allied_jungle_monster_kills: Option<f64>,
    #[serde(default)]
    pub enemy_jungle_monster_kills: Option<f64>,
    #[serde(default)]
    pub dragon_takedowns: Option<u16>,
    #[serde(default)]
    pub baron_takedowns: Option<u16>,
    #[serde(default)]
    pub rift_herald_takedowns: Option<u16>,
    #[serde(default)]
    pub scuttle_crab_kills: Option<u16>,
    #[serde(default)]
    pub early_deaths_with_enemy_jungler: Option<u16>,
    #[serde(default)]
    pub jungle_top_activity: Option<f64>,
    #[serde(default)]
    pub jungle_mid_activity: Option<f64>,
    #[serde(default)]
    pub jungle_bottom_activity: Option<f64>,
    pub performance: String,
    pub mvp: Option<String>,
    pub win: bool,
    pub played_at: DateTime<Utc>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ItemSummary {
    pub id: i32,
    pub name: String,
    pub icon_url: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SpellSummary {
    pub id: i32,
    pub name: String,
    pub icon_url: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RuneSummary {
    pub id: i32,
    pub name: String,
    pub style: String,
    pub icon_url: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BanSummary {
    pub id: i32,
    pub name: String,
    pub icon_url: String,
    #[serde(default)]
    pub side: String,
    #[serde(default)]
    pub pick_turn: Option<u8>,
    #[serde(default)]
    pub banned_by: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MatchParticipant {
    pub puuid: String,
    pub game_name: String,
    #[serde(default)]
    pub is_bot: bool,
    pub champion_id: i32,
    pub champion_name: String,
    pub side: String,
    pub position: String,
    pub kills: u16,
    pub deaths: u16,
    pub assists: u16,
    pub damage_dealt: u32,
    pub damage_taken: u32,
    pub gold_earned: u32,
    pub cs: u16,
    pub win: bool,
    #[serde(default)]
    pub items: Vec<ItemSummary>,
    #[serde(default)]
    pub summoner_spells: Vec<SpellSummary>,
    #[serde(default)]
    pub runes: Vec<RuneSummary>,
    #[serde(default)]
    pub heal: u32,
    #[serde(default)]
    pub damage_share: f64,
    #[serde(default)]
    pub damage_taken_share: f64,
    #[serde(default)]
    pub kill_participation: f64,
    #[serde(default)]
    pub tower_damage: u32,
    #[serde(default)]
    pub turret_kills: u16,
    #[serde(default)]
    pub wards_placed: u16,
    #[serde(default)]
    pub wards_killed: u16,
    #[serde(default)]
    pub vision_score: u16,
    #[serde(default)]
    pub vision_wards_bought: u16,
    #[serde(default)]
    pub sight_wards_bought: u16,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ChampionUsage {
    pub champion_id: i32,
    pub champion_name: String,
    pub games: usize,
    pub wins: usize,
    pub win_rate: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct JunglePreference {
    pub sample_size: usize,
    pub wins: usize,
    pub win_rate: f64,
    pub style: String,
    pub label: String,
    pub evidence: String,
    pub average_kda: f64,
    pub average_kill_participation: f64,
    pub average_cs_per_minute: f64,
    pub average_early_takedowns: Option<f64>,
    pub average_objective_takedowns: Option<f64>,
    pub average_enemy_jungle_monsters: Option<f64>,
    pub preferred_lane: Option<String>,
    pub top_lane_rate: Option<f64>,
    pub mid_lane_rate: Option<f64>,
    pub bottom_lane_rate: Option<f64>,
    pub main_champions: Vec<ChampionUsage>,
    pub current_champion_games: usize,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ScoreComponent {
    pub key: String,
    pub label: String,
    pub score: f64,
    pub max_score: f64,
    pub evidence: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ScoreBreakdown {
    pub total: f64,
    pub confidence: f64,
    pub components: Vec<ScoreComponent>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerTag {
    pub key: String,
    pub label: String,
    pub tone: String,
    pub evidence: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PlayerProfile {
    pub puuid: String,
    pub game_name: String,
    pub tag_line: String,
    #[serde(default)]
    pub is_bot: bool,
    pub champion_id: i32,
    pub champion_name: String,
    pub profile_icon_id: i32,
    pub assigned_position: String,
    pub rank_tier: String,
    pub rank_division: String,
    pub league_points: i32,
    pub wins: i32,
    pub losses: i32,
    #[serde(default)]
    pub solo_rank: Option<RankQueueSummary>,
    #[serde(default)]
    pub flex_rank: Option<RankQueueSummary>,
    pub recent_matches: Vec<RecentMatch>,
    pub top_champions: Vec<ChampionUsage>,
    pub score: ScoreBreakdown,
    pub tags: Vec<PlayerTag>,
    #[serde(default)]
    pub jungle_preference: Option<JunglePreference>,
    pub encounter_count: i64,
    pub last_encountered_at: Option<DateTime<Utc>>,
    pub is_premade: Option<bool>,
    pub premade_with: Vec<String>,
    pub position_games: usize,
    pub position_win_rate: f64,
    pub current_champion_games: usize,
    pub current_champion_win_rate: f64,
    pub champion_pool_concentration: f64,
    pub data_complete: bool,
    pub unavailable_sources: Vec<String>,
    pub data_status: DataStatus,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TeamSummary {
    pub side: String,
    pub score: f64,
    pub title: String,
    pub focus_player_puuid: Option<String>,
    pub strengths: Vec<String>,
    pub risks: Vec<String>,
    pub composition: CompositionScore,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CompositionScore {
    pub early: u8,
    pub mid: u8,
    pub late: u8,
    pub teamfight: u8,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LiveLobby {
    pub id: String,
    pub queue_id: i32,
    pub game_mode: String,
    pub phase: String,
    pub ally: Vec<PlayerProfile>,
    pub enemy: Vec<PlayerProfile>,
    pub ally_summary: TeamSummary,
    pub enemy_summary: TeamSummary,
    #[serde(default)]
    pub layout_kind: String,
    #[serde(default)]
    pub teams: Vec<LiveTeam>,
    #[serde(default)]
    pub recent_match: Option<MatchSummary>,
    pub generated_at: DateTime<Utc>,
    pub is_fixture: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LiveTeam {
    pub id: String,
    pub label: String,
    pub side: String,
    pub players: Vec<PlayerProfile>,
    pub summary: Option<TeamSummary>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MatchSummary {
    pub game_id: i64,
    pub champion_id: i32,
    pub champion_name: String,
    pub position: String,
    #[serde(default)]
    pub queue_id: i32,
    pub queue_name: String,
    pub result: String,
    pub kda: String,
    pub kills: u16,
    pub deaths: u16,
    pub assists: u16,
    pub duration_minutes: u16,
    pub items: Vec<ItemSummary>,
    pub summoner_spells: Vec<SpellSummary>,
    pub runes: Vec<RuneSummary>,
    pub damage_dealt: u32,
    pub damage_taken: u32,
    pub damage_taken_share: f64,
    pub heal: u32,
    pub gold_earned: u32,
    pub cs: u16,
    pub tower_damage: u32,
    pub turret_kills: u16,
    pub tower_leader: bool,
    pub damage_share: f64,
    pub kill_participation: f64,
    pub performance: String,
    pub mvp: Option<String>,
    pub team_kills: u16,
    pub participants: Vec<MatchParticipant>,
    pub bans: Vec<String>,
    #[serde(default)]
    pub ban_details: Vec<BanSummary>,
    pub played_at: DateTime<Utc>,
    pub data_status: DataStatus,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ChampionOverview {
    pub id: i32,
    pub name: String,
    pub alias: String,
    pub abilities: Vec<String>,
    pub roles: Vec<String>,
    pub tier: String,
    pub win_rate: f64,
    pub pick_rate: f64,
    pub ban_rate: f64,
    pub kda: f64,
    pub icon_url: String,
    pub base_source: String,
    pub stats_source: String,
    pub data_status: DataStatus,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EncounterRecord {
    pub game_id: i64,
    pub puuid: String,
    pub game_name: String,
    #[serde(default)]
    pub champion_id: i32,
    pub champion_name: String,
    pub side: String,
    pub result: Option<String>,
    pub encountered_at: DateTime<Utc>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FinalBpRecord {
    pub id: String,
    pub queue_id: i32,
    pub game_mode: String,
    #[serde(default)]
    pub ally_champion_ids: Vec<i32>,
    pub ally_champions: Vec<String>,
    #[serde(default)]
    pub enemy_champion_ids: Vec<i32>,
    pub enemy_champions: Vec<String>,
    pub ally_score: f64,
    pub enemy_score: f64,
    pub ai_summary: Option<String>,
    pub created_at: DateTime<Utc>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DashboardSnapshot {
    pub connection: ConnectionState,
    pub recent_matches: Vec<MatchSummary>,
    pub recent_encounters: Vec<EncounterRecord>,
    pub patch: String,
    pub cached_champions: usize,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppBootstrap {
    pub data_mode: DataMode,
    pub dashboard: DashboardSnapshot,
    pub config_path: String,
    pub database_path: String,
    pub app_data_path: String,
    pub app_version: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppError {
    pub code: String,
    pub message: String,
    pub retryable: bool,
    pub source: Option<String>,
}
