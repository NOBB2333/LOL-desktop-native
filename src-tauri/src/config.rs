use jsonc_parser::{
    ParseOptions,
    cst::{CstInputValue, CstObject, CstRootNode},
};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};
use std::path::{Path, PathBuf};

pub const DEFAULT_CONFIG: &str = r#"{
  // 配置由桌上英雄联盟维护；手工注释会在应用保存设置时保留。
  "version": 12,
  "appearance": {
    "theme": "mint",
    "colorMode": "light",
    "compact": false
  },
  "connection": {
    // local: Windows 本机；ssh: Mac 通过 OpenSSH 隧道访问 Windows。
    "kind": "local",
    "sshTarget": "",
    "identityFile": "",
    // SSH 隧道本地端口；0 表示自动探测 29999-30049。
    "forwardedPort": 0
  },
  "automation": {
    "enabled": true,
    "advisoryMode": false,
    "autoAccept": true,
    // 进入队列确认后等待 0-5 秒再接受，避免瞬间操作。
    "autoAcceptDelaySeconds": 3,
    "autoPick": false,
    "autoBan": false,
    "pickChampionIds": [103, 222, 64],
    "banChampionIds": [164, 7, 145],
    // 游戏内连续发送多条消息时，每条之间的等待时间。
    "shortcutSendIntervalMs": 1000,
    // {recent_games} 占位符展示的最近对局数量。
    "shortcutRecentGameCount": 5,
    "shortcuts": [
      {
        "id": "premade",
        "label": "发送已知组队",
        "key": "Ctrl+F9",
        "target": "premade",
        "template": "{position}-{current_champion}：{name}，组队 {premade}，近10场 {recent_wins}胜{recent_losses}负",
        "enabled": true
      },
      {
        "id": "enemy",
        "label": "发送敌方评估",
        "key": "Ctrl+F11",
        "target": "enemy",
        "template": "{position}-{current_champion}：{name}，{rank} {lp}LP，近10场 {recent_wins}胜{recent_losses}负，KDA {kda}，评分 {score}",
        "enabled": true
      },
      {
        "id": "ally",
        "label": "发送我方评估",
        "key": "Ctrl+F12",
        "target": "ally",
        "template": "{position}-{current_champion}：{name}，{rank} {lp}LP，近10场 {recent_wins}胜{recent_losses}负，KDA {kda}，评分 {score}",
        "enabled": true
      },
      {
        "id": "open-game",
        "label": "打开对局速看",
        "key": "CommandOrControl+Shift+G",
        "target": "lobby",
        "template": "对局速看：{team} {name}，近10场 {recent_wins}胜{recent_losses}负，KDA {kda}",
        "enabled": true
      }
    ]
  },
  "providers": {
    // 远端数据先进入 SQLite 缓存，超时后回退最后一次成功快照。
    "statsProvider": "auto",
    "requestTimeoutSeconds": 6,
    "cacheTtlMinutes": 120,
    // 默认保留训练/中途退出产生的 0 分钟记录。
    "hideUnfinishedMatches": false,
    // 结算、点赞和确认阶段仍显示；回到大厅后自动收起上一局面板。
    "clearLobbyAfterGame": true
  },
  "ai": {
    "enabled": false,
    "provider": "deepseek",
    "protocol": "openai",
    "baseUrl": "https://api.deepseek.com",
    "model": "deepseek-v4-flash",
    "apiKey": "",
    "automaticPregameAnalysis": false
  }
}
"#;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppConfig {
    pub version: u32,
    pub appearance: AppearanceConfig,
    pub connection: ConnectionConfig,
    pub automation: AutomationConfig,
    pub providers: ProviderConfig,
    pub ai: AiConfig,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppearanceConfig {
    pub theme: String,
    pub color_mode: String,
    pub compact: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ConnectionConfig {
    pub kind: String,
    pub ssh_target: String,
    pub identity_file: String,
    pub forwarded_port: u16,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AutomationConfig {
    pub enabled: bool,
    pub advisory_mode: bool,
    pub auto_accept: bool,
    #[serde(default = "default_auto_accept_delay_seconds")]
    pub auto_accept_delay_seconds: u64,
    pub auto_pick: bool,
    pub auto_ban: bool,
    #[serde(default)]
    pub pick_champion_ids: Vec<i32>,
    #[serde(default)]
    pub ban_champion_ids: Vec<i32>,
    #[serde(default = "default_shortcut_send_interval_ms")]
    pub shortcut_send_interval_ms: u64,
    #[serde(default = "default_shortcut_recent_game_count")]
    pub shortcut_recent_game_count: usize,
    #[serde(default = "default_shortcuts")]
    pub shortcuts: Vec<ShortcutConfig>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ShortcutConfig {
    pub id: String,
    pub label: String,
    pub key: String,
    pub target: String,
    pub template: String,
    pub enabled: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProviderConfig {
    pub stats_provider: String,
    pub request_timeout_seconds: u64,
    pub cache_ttl_minutes: u64,
    #[serde(default)]
    pub hide_unfinished_matches: bool,
    #[serde(default = "default_true")]
    pub clear_lobby_after_game: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AiConfig {
    pub enabled: bool,
    pub provider: String,
    pub protocol: String,
    pub base_url: String,
    pub model: String,
    pub api_key: String,
    pub automatic_pregame_analysis: bool,
}

impl Default for AppConfig {
    fn default() -> Self {
        jsonc_parser::parse_to_serde_value(DEFAULT_CONFIG, &ParseOptions::default())
            .expect("embedded default config must be valid")
    }
}

pub async fn load_or_create(path: &Path) -> anyhow::Result<AppConfig> {
    if let Some(parent) = path.parent() {
        tokio::fs::create_dir_all(parent).await?;
    }
    if !path.exists() {
        tokio::fs::write(path, DEFAULT_CONFIG).await?;
    }
    let content = tokio::fs::read_to_string(path).await?;
    let mut config: AppConfig =
        jsonc_parser::parse_to_serde_value(&content, &ParseOptions::default())?;
    let mut changed = false;
    if config.version < 2 {
        config.version = 2;
        if config.automation.shortcuts.is_empty() {
            config.automation.shortcuts = default_shortcuts();
        }
        changed = true;
    }
    if config.version < 3 {
        config.version = 3;
        changed = true;
    }
    if config.version < 4 {
        config.version = 4;
        changed = true;
    }
    if config.version < 5 {
        config.version = 5;
        for shortcut in &mut config.automation.shortcuts {
            if matches!(shortcut.id.as_str(), "ally" | "enemy")
                && shortcut.template.contains("{tag}")
            {
                shortcut.template =
                    "{position} {name}：{rank} {lp}LP，近10场 {recent_wins}胜{recent_losses}负，KDA {kda}，评分 {score}"
                        .to_string();
            }
        }
        changed = true;
    }
    if config.version < 6 {
        config.version = 6;
        if config.automation.enabled
            && (config.automation.auto_accept
                || config.automation.auto_pick
                || config.automation.auto_ban)
        {
            config.automation.advisory_mode = false;
        }
        changed = true;
    }
    if config.version < 8 {
        config.version = 8;
        let defaults = default_shortcuts();
        for shortcut in &mut config.automation.shortcuts {
            if let Some(default) = defaults.iter().find(|item| item.id == shortcut.id) {
                let old_ally_or_enemy = "{position} {name}：{rank} {lp}LP，近10场 {recent_wins}胜{recent_losses}负，KDA {kda}，评分 {score}";
                let old_premade =
                    "{position} {name}：组队 {premade}，近10场 {recent_wins}胜{recent_losses}负";
                if shortcut.template == old_ally_or_enemy || shortcut.template == old_premade {
                    shortcut.template = default.template.clone();
                }
            }
        }
        changed = true;
    }
    if config.version < 9 {
        config.version = 9;
        config.automation.enabled = true;
        config.automation.advisory_mode = false;
        config.automation.auto_accept = true;
        changed = true;
    }
    if config.version < 10 {
        config.version = 10;
        config.providers.clear_lobby_after_game = true;
        changed = true;
    }
    if config.version < 11 {
        config.version = 11;
        config.automation.shortcut_send_interval_ms = default_shortcut_send_interval_ms();
        config.automation.shortcut_recent_game_count = default_shortcut_recent_game_count();
        changed = true;
    }
    if config.version < 12 {
        config.version = 12;
        // Version 11 mirrored LeagueAkari's nominal 65 ms value. That proved
        // too aggressive for the direct Rust path, so migrate existing v11
        // installs to the reliable default as well.
        config.automation.shortcut_send_interval_ms = default_shortcut_send_interval_ms();
        changed = true;
    }
    let send_interval_ms = config
        .automation
        .shortcut_send_interval_ms
        .clamp(250, 5_000);
    if config.automation.shortcut_send_interval_ms != send_interval_ms {
        config.automation.shortcut_send_interval_ms = send_interval_ms;
        changed = true;
    }
    let recent_game_count = config.automation.shortcut_recent_game_count.clamp(1, 10);
    if config.automation.shortcut_recent_game_count != recent_game_count {
        config.automation.shortcut_recent_game_count = recent_game_count;
        changed = true;
    }
    if config.providers.stats_provider != "auto" {
        config.providers.stats_provider = "auto".to_string();
        changed = true;
    }
    if !config
        .automation
        .shortcuts
        .iter()
        .any(|shortcut| shortcut.id == "open-game")
    {
        config.automation.shortcuts.push(open_game_shortcut());
        changed = true;
    }
    if let Some(shortcut) = config
        .automation
        .shortcuts
        .iter_mut()
        .find(|shortcut| shortcut.id == "open-game")
        && shortcut.template.contains("{record}")
    {
        shortcut.template =
            "对局速看：{team} {name}，近10场 {recent_wins}胜{recent_losses}负，KDA {kda}"
                .to_string();
        changed = true;
    }
    if changed {
        save_preserving_comments(path, &config).await?;
    }
    Ok(config)
}

pub async fn save_preserving_comments(path: &Path, config: &AppConfig) -> anyhow::Result<()> {
    let current = tokio::fs::read_to_string(path)
        .await
        .unwrap_or_else(|_| DEFAULT_CONFIG.to_string());
    let output = {
        let root = CstRootNode::parse(&current, &ParseOptions::default())?;
        let root_object = root.object_value_or_set();
        let value = serde_json::to_value(config)?;
        if let Value::Object(map) = value {
            patch_object(&root_object, &map);
        }
        root.to_string()
    };
    let temp_path = path.with_extension("jsonc.tmp");
    tokio::fs::write(&temp_path, output).await?;
    if let Err(error) = tokio::fs::rename(&temp_path, path).await {
        if cfg!(windows) && path.exists() {
            tokio::fs::remove_file(path).await?;
            tokio::fs::rename(&temp_path, path).await?;
        } else {
            return Err(error.into());
        }
    }
    Ok(())
}

fn default_auto_accept_delay_seconds() -> u64 {
    3
}

fn default_shortcut_send_interval_ms() -> u64 {
    1_000
}

fn default_shortcut_recent_game_count() -> usize {
    5
}

fn default_true() -> bool {
    true
}

pub fn default_shortcuts() -> Vec<ShortcutConfig> {
    vec![
        ShortcutConfig {
            id: "premade".to_string(),
            label: "发送已知组队".to_string(),
            key: "Ctrl+F9".to_string(),
            target: "premade".to_string(),
            template: "{position}-{current_champion}：{name}，组队 {premade}，近10场 {recent_wins}胜{recent_losses}负"
                .to_string(),
            enabled: true,
        },
        ShortcutConfig {
            id: "enemy".to_string(),
            label: "发送敌方评估".to_string(),
            key: "Ctrl+F11".to_string(),
            target: "enemy".to_string(),
            template: "{position}-{current_champion}：{name}，{rank} {lp}LP，近10场 {recent_wins}胜{recent_losses}负，KDA {kda}，评分 {score}".to_string(),
            enabled: true,
        },
        ShortcutConfig {
            id: "ally".to_string(),
            label: "发送我方评估".to_string(),
            key: "Ctrl+F12".to_string(),
            target: "ally".to_string(),
            template: "{position}-{current_champion}：{name}，{rank} {lp}LP，近10场 {recent_wins}胜{recent_losses}负，KDA {kda}，评分 {score}".to_string(),
            enabled: true,
        },
        open_game_shortcut(),
    ]
}

fn open_game_shortcut() -> ShortcutConfig {
    ShortcutConfig {
        id: "open-game".to_string(),
        label: "打开对局速看".to_string(),
        key: "CommandOrControl+Shift+G".to_string(),
        target: "lobby".to_string(),
        template: "对局速看：{team} {name}，近10场 {recent_wins}胜{recent_losses}负，KDA {kda}"
            .to_string(),
        enabled: true,
    }
}

fn patch_object(object: &CstObject, values: &Map<String, Value>) {
    for (key, value) in values {
        if let Value::Object(nested) = value {
            let target = object.object_value_or_set(key);
            patch_object(&target, nested);
        } else {
            let value = to_cst_input(value);
            if let Some(property) = object.get(key) {
                property.set_value(value);
            } else {
                object.append(key, value);
            }
        }
    }
}

fn to_cst_input(value: &Value) -> CstInputValue {
    match value {
        Value::Null => CstInputValue::Null,
        Value::Bool(value) => (*value).into(),
        Value::Number(value) => value
            .as_i64()
            .map(Into::into)
            .or_else(|| value.as_u64().map(Into::into))
            .unwrap_or_else(|| value.as_f64().unwrap_or_default().into()),
        Value::String(value) => value.clone().into(),
        Value::Array(values) => CstInputValue::Array(values.iter().map(to_cst_input).collect()),
        Value::Object(values) => CstInputValue::Object(
            values
                .iter()
                .map(|(key, value)| (key.clone(), to_cst_input(value)))
                .collect(),
        ),
    }
}

pub fn identity_path(config: &ConnectionConfig) -> Option<PathBuf> {
    (!config.identity_file.trim().is_empty()).then(|| PathBuf::from(&config.identity_file))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn save_keeps_comments() {
        let path =
            std::env::temp_dir().join(format!("lol-desktop-config-{}.jsonc", uuid::Uuid::new_v4()));
        tokio::fs::write(&path, DEFAULT_CONFIG)
            .await
            .expect("write");
        let mut config = AppConfig::default();
        config.appearance.theme = "mint".to_string();
        save_preserving_comments(&path, &config)
            .await
            .expect("save");
        let result = tokio::fs::read_to_string(&path).await.expect("read");
        assert!(result.contains("手工注释"));
        assert!(result.contains("\"mint\""));
        let _ = tokio::fs::remove_file(path).await;
    }

    #[tokio::test]
    async fn save_round_trips_arrays_and_shortcuts() {
        let path =
            std::env::temp_dir().join(format!("lol-desktop-config-{}.jsonc", uuid::Uuid::new_v4()));
        tokio::fs::write(&path, DEFAULT_CONFIG)
            .await
            .expect("write");
        let mut config = AppConfig::default();
        config.automation.pick_champion_ids = vec![1, 2, 3, 4];
        config.automation.shortcuts.push(ShortcutConfig {
            id: "custom-test".to_string(),
            label: "测试消息".to_string(),
            key: "Ctrl+F9".to_string(),
            target: "custom".to_string(),
            template: "测试 {name}".to_string(),
            enabled: true,
        });
        save_preserving_comments(&path, &config)
            .await
            .expect("save");
        let loaded = load_or_create(&path).await.expect("load");
        assert_eq!(loaded.version, 12);
        assert_eq!(loaded.automation.shortcut_send_interval_ms, 1_000);
        assert_eq!(loaded.automation.auto_accept_delay_seconds, 3);
        assert!(loaded.providers.clear_lobby_after_game);
        assert_eq!(loaded.automation.pick_champion_ids, vec![1, 2, 3, 4]);
        assert_eq!(
            loaded.automation.shortcuts.last().unwrap().id,
            "custom-test"
        );
        let _ = tokio::fs::remove_file(path).await;
    }

    #[tokio::test]
    async fn migration_resolves_advisory_and_enabled_actions_conflict() {
        let path =
            std::env::temp_dir().join(format!("lol-desktop-config-{}.jsonc", uuid::Uuid::new_v4()));
        tokio::fs::write(&path, DEFAULT_CONFIG)
            .await
            .expect("write");
        let mut config = AppConfig::default();
        config.version = 5;
        config.automation.enabled = true;
        config.automation.advisory_mode = true;
        config.automation.auto_accept = true;
        save_preserving_comments(&path, &config)
            .await
            .expect("save");

        let loaded = load_or_create(&path).await.expect("load");
        assert_eq!(loaded.version, 12);
        assert!(!loaded.automation.advisory_mode);
        assert!(loaded.automation.auto_accept);
        assert!(loaded.providers.clear_lobby_after_game);
        let _ = tokio::fs::remove_file(path).await;
    }

    #[tokio::test]
    async fn version_nine_enables_post_game_panel_cleanup_by_default() {
        let path =
            std::env::temp_dir().join(format!("lol-desktop-config-{}.jsonc", uuid::Uuid::new_v4()));
        let legacy = DEFAULT_CONFIG
            .replace("\"version\": 12", "\"version\": 9")
            .replace(
                ",\n    // 结算、点赞和确认阶段仍显示；回到大厅后自动收起上一局面板。\n    \"clearLobbyAfterGame\": true",
                "",
            );
        tokio::fs::write(&path, legacy).await.expect("write");

        let loaded = load_or_create(&path).await.expect("load");
        assert_eq!(loaded.version, 12);
        assert!(loaded.providers.clear_lobby_after_game);
        let saved = tokio::fs::read_to_string(&path).await.expect("read");
        assert!(saved.contains("\"clearLobbyAfterGame\": true"));
        let _ = tokio::fs::remove_file(path).await;
    }

    #[tokio::test]
    async fn version_eleven_migrates_to_a_reliable_shortcut_interval() {
        let path =
            std::env::temp_dir().join(format!("lol-desktop-config-{}.jsonc", uuid::Uuid::new_v4()));
        let legacy = DEFAULT_CONFIG
            .replace("\"version\": 12", "\"version\": 11")
            .replace(
                "\"shortcutSendIntervalMs\": 1000",
                "\"shortcutSendIntervalMs\": 65",
            );
        tokio::fs::write(&path, legacy).await.expect("write");

        let loaded = load_or_create(&path).await.expect("load");
        assert_eq!(loaded.version, 12);
        assert_eq!(loaded.automation.shortcut_send_interval_ms, 1_000);
        let _ = tokio::fs::remove_file(path).await;
    }
}
