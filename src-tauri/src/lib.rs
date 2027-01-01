mod commands;
mod config;
mod fixtures;
mod game_input;
mod hotkeys;
mod live;
mod state;

use crate::state::{AppState, RuntimeState};
use lol_domain::{ConnectionState, DataMode};
use std::path::Path;
use tauri::{Emitter, Manager};

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    tauri::Builder::default()
        .plugin(tauri_plugin_updater::Builder::new().build())
        .plugin(tauri_plugin_opener::init())
        .setup(|app| {
            let app_data = app.path().home_dir()?.join(".lol_desktop");
            let legacy_app_data = app.path().app_data_dir()?;
            migrate_legacy_data(&legacy_app_data, &app_data)?;
            let config_path = app_data.join("config.jsonc");
            let database_path = app_data.join("lol-desktop.sqlite3");
            let config = tauri::async_runtime::block_on(config::load_or_create(&config_path))?;
            let shortcuts = config.automation.shortcuts.clone();
            let storage =
                tauri::async_runtime::block_on(lol_storage::Storage::open(&database_path))?;
            app.manage(AppState {
                runtime: tokio::sync::RwLock::new(RuntimeState {
                    data_mode: DataMode::Live,
                    connection: ConnectionState::default(),
                    config,
                }),
                storage,
                config_path,
                database_path,
                app_data_path: app_data,
            });

            let app_handle = app.handle().clone();
            hotkeys::start(app_handle.clone(), &shortcuts);
            let event_handle = app_handle.clone();
            tauri::async_runtime::spawn(lcu_event_bridge(event_handle));
            let connection_handle = app_handle.clone();
            tauri::async_runtime::spawn(async move {
                let mut interval = tokio::time::interval(std::time::Duration::from_secs(5));
                loop {
                    interval.tick().await;
                    let state = connection_handle.state::<AppState>();
                    let runtime = state.runtime.read().await;
                    if runtime.data_mode != DataMode::Live {
                        continue;
                    }
                    let config = runtime.config.clone();
                    drop(runtime);
                    let connection = live::connection_state(&config).await;
                    state.runtime.write().await.connection = connection.clone();
                    let _ = connection_handle.emit("connection-state", connection);
                }
            });
            let automation_handle = app.handle().clone();
            tauri::async_runtime::spawn(async move {
                let mut interval = tokio::time::interval(std::time::Duration::from_millis(100));
                interval.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
                loop {
                    interval.tick().await;
                    let state = automation_handle.state::<AppState>();
                    let runtime = state.runtime.read().await;
                    if runtime.data_mode != DataMode::Live
                        || !runtime.config.automation.enabled
                        || runtime.config.automation.advisory_mode
                        || !(runtime.config.automation.auto_accept
                            || runtime.config.automation.auto_pick
                            || runtime.config.automation.auto_ban)
                    {
                        continue;
                    }
                    let config = runtime.config.clone();
                    drop(runtime);
                    run_automation_and_emit(&automation_handle, &config).await;
                }
            });
            Ok(())
        })
        .invoke_handler(tauri::generate_handler![
            commands::get_bootstrap,
            commands::get_config,
            commands::save_config,
            commands::set_data_mode,
            commands::refresh_connection,
            commands::get_live_lobby,
            commands::get_live_roster,
            commands::get_match_history,
            commands::get_champions,
            commands::get_asset,
            commands::get_encounters,
            commands::get_bp_history,
            commands::save_match_export,
            commands::send_assessments,
            commands::run_automation,
            commands::send_shortcut,
            commands::preview_shortcut,
            commands::validate_shortcut_template,
            hotkeys::set_shortcut_capture,
        ])
        .run(tauri::generate_context!())
        .expect("error while running tauri application");
}

/// Keep existing installations usable while moving the visible data directory to the home folder.
/// Only missing files are copied; the legacy directory is never deleted or overwritten.
fn migrate_legacy_data(legacy: &Path, current: &Path) -> anyhow::Result<()> {
    if legacy == current || !legacy.exists() {
        return Ok(());
    }
    std::fs::create_dir_all(current)?;
    for entry in std::fs::read_dir(legacy)? {
        let entry = entry?;
        let source = entry.path();
        if !source.is_file() {
            continue;
        }
        let destination = current.join(entry.file_name());
        if !destination.exists() {
            std::fs::copy(source, destination)?;
        }
    }
    Ok(())
}

async fn lcu_event_bridge(app_handle: tauri::AppHandle) {
    loop {
        let config = {
            let state = app_handle.state::<AppState>();
            let runtime = state.runtime.read().await;
            if runtime.data_mode != DataMode::Live {
                drop(runtime);
                tokio::time::sleep(std::time::Duration::from_secs(2)).await;
                continue;
            }
            runtime.config.clone()
        };

        let mut should_retry = true;
        if let Ok(client) = live::client(&config).await
            && let Ok(mut events) = client.event_stream().await
        {
            should_retry = false;
            while let Some(result) = events.recv().await {
                match result {
                    Ok(event) if relevant_lcu_event(&event.uri) => {
                        let _ = app_handle.emit("lcu-event", &event);
                        spawn_automation(app_handle.clone());
                    }
                    Ok(_) => {}
                    Err(error) => {
                        let _ = app_handle.emit("lcu-event-error", error.to_string());
                        break;
                    }
                }
            }
        }
        if should_retry {
            tokio::time::sleep(std::time::Duration::from_secs(3)).await;
        } else {
            tokio::time::sleep(std::time::Duration::from_millis(250)).await;
        }
    }
}

fn spawn_automation(app_handle: tauri::AppHandle) {
    tauri::async_runtime::spawn(async move {
        let config = {
            let state = app_handle.state::<AppState>();
            let runtime = state.runtime.read().await;
            if runtime.data_mode != DataMode::Live || !runtime.config.automation.enabled {
                return;
            }
            runtime.config.clone()
        };
        run_automation_and_emit(&app_handle, &config).await;
    });
}

async fn run_automation_and_emit(app_handle: &tauri::AppHandle, config: &config::AppConfig) {
    match live::automation_once(config).await {
        Ok(actions) if !actions.is_empty() => {
            let _ = app_handle.emit("automation-actions", actions);
        }
        Ok(_) => {}
        Err(error) => {
            let _ = app_handle.emit("automation-error", error.to_string());
        }
    }
}

fn relevant_lcu_event(uri: &str) -> bool {
    matches!(
        uri,
        "/lol-gameflow/v1/gameflow-phase"
            | "/lol-gameflow/v1/session"
            | "/lol-champ-select/v1/session"
            | "/lol-lobby/v2/lobby"
            | "/lol-matchmaking/v1/ready-check"
            | "/lol-spectator/v1/spectator/metadata"
            | "/lol-spectator/v1/spectator/game"
    ) || uri.starts_with("/lol-champ-select/v1/session/actions/")
}
