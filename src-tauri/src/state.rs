use crate::config::AppConfig;
use lol_domain::{ConnectionState, DataMode};
use lol_storage::Storage;
use std::path::PathBuf;
use tokio::sync::RwLock;

pub struct RuntimeState {
    pub data_mode: DataMode,
    pub connection: ConnectionState,
    pub config: AppConfig,
}

pub struct AppState {
    pub runtime: RwLock<RuntimeState>,
    pub storage: Storage,
    pub config_path: PathBuf,
    pub database_path: PathBuf,
    pub app_data_path: PathBuf,
}
