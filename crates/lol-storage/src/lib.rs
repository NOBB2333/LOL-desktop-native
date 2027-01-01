use chrono::{DateTime, Utc};
use lol_domain::{EncounterRecord, FinalBpRecord, MatchSummary, PlayerProfile};
use serde::{Serialize, de::DeserializeOwned};
use sqlx::{Row, SqlitePool, sqlite::SqliteConnectOptions};
use std::{path::Path, str::FromStr};
use thiserror::Error;

#[derive(Debug, Error)]
pub enum StorageError {
    #[error("database error: {0}")]
    Database(#[from] sqlx::Error),
    #[error("serialization error: {0}")]
    Json(#[from] serde_json::Error),
    #[error("invalid database path")]
    InvalidPath,
}

#[derive(Debug, Clone)]
pub struct Storage {
    pool: SqlitePool,
}

#[derive(Debug, Clone)]
pub struct CacheHit<T> {
    pub value: T,
    pub expires_at: Option<DateTime<Utc>>,
    pub updated_at: DateTime<Utc>,
    pub is_stale: bool,
}

fn normalize_queue_label(queue_id: i32, label: &mut String) {
    if queue_id == 440 {
        *label = "灵活排位".to_string();
    }
}

impl Storage {
    pub async fn open(path: &Path) -> Result<Self, StorageError> {
        if path != Path::new(":memory:")
            && let Some(parent) = path.parent()
        {
            tokio::fs::create_dir_all(parent)
                .await
                .map_err(sqlx::Error::Io)?;
        }
        let path = path.to_str().ok_or(StorageError::InvalidPath)?;
        let database_url = if path == ":memory:" {
            "sqlite::memory:".to_string()
        } else {
            format!("sqlite://{path}")
        };
        let options = SqliteConnectOptions::from_str(&database_url)?
            .create_if_missing(true)
            .foreign_keys(true)
            .journal_mode(sqlx::sqlite::SqliteJournalMode::Wal)
            .synchronous(sqlx::sqlite::SqliteSynchronous::Normal);
        let pool = SqlitePool::connect_with(options).await?;
        let storage = Self { pool };
        storage.migrate().await?;
        Ok(storage)
    }

    pub fn pool(&self) -> &SqlitePool {
        &self.pool
    }

    async fn migrate(&self) -> Result<(), StorageError> {
        for statement in MIGRATIONS {
            sqlx::query(statement).execute(&self.pool).await?;
        }
        let has_encounter_champion_id = sqlx::query_scalar::<_, i64>(
            "SELECT COUNT(*) FROM pragma_table_info('encounters') WHERE name = 'champion_id'",
        )
        .fetch_one(&self.pool)
        .await?
            > 0;
        if !has_encounter_champion_id {
            sqlx::query("ALTER TABLE encounters ADD COLUMN champion_id INTEGER NOT NULL DEFAULT 0")
                .execute(&self.pool)
                .await?;
        }
        let bp_columns = sqlx::query("PRAGMA table_info(final_bp_records)")
            .fetch_all(&self.pool)
            .await?
            .into_iter()
            .filter_map(|row| row.try_get::<String, _>("name").ok())
            .collect::<Vec<_>>();
        if !bp_columns
            .iter()
            .any(|column| column == "ally_champion_ids")
        {
            sqlx::query(
                "ALTER TABLE final_bp_records ADD COLUMN ally_champion_ids TEXT NOT NULL DEFAULT '[]'",
            )
            .execute(&self.pool)
            .await?;
        }
        if !bp_columns
            .iter()
            .any(|column| column == "enemy_champion_ids")
        {
            sqlx::query(
                "ALTER TABLE final_bp_records ADD COLUMN enemy_champion_ids TEXT NOT NULL DEFAULT '[]'",
            )
            .execute(&self.pool)
            .await?;
        }
        sqlx::query(
            "UPDATE final_bp_records SET game_mode = '灵活排位' WHERE queue_id = 440 AND game_mode <> '灵活排位'",
        )
        .execute(&self.pool)
        .await?;
        Ok(())
    }

    pub async fn record_encounter(&self, record: &EncounterRecord) -> Result<(), StorageError> {
        sqlx::query(
            "INSERT INTO encounters (game_id, puuid, game_name, champion_id, champion_name, side, result, encountered_at)\
             VALUES (?, ?, ?, ?, ?, ?, ?, ?)\
             ON CONFLICT(game_id, puuid) DO UPDATE SET game_name=excluded.game_name, champion_id=excluded.champion_id, champion_name=excluded.champion_name,\
             side=excluded.side, result=excluded.result, encountered_at=excluded.encountered_at",
        )
        .bind(record.game_id)
        .bind(&record.puuid)
        .bind(&record.game_name)
        .bind(record.champion_id)
        .bind(&record.champion_name)
        .bind(&record.side)
        .bind(&record.result)
        .bind(record.encountered_at)
        .execute(&self.pool)
        .await?;
        Ok(())
    }

    pub async fn recent_encounters(
        &self,
        limit: i64,
    ) -> Result<Vec<EncounterRecord>, StorageError> {
        let rows = sqlx::query(
            r#"SELECT game_id, puuid, game_name, champion_id, champion_name, side, result, encountered_at
               FROM encounters
               ORDER BY encountered_at DESC
               LIMIT ?"#,
        )
        .bind(limit)
        .fetch_all(&self.pool)
        .await?;
        rows.into_iter()
            .map(|row| {
                Ok(EncounterRecord {
                    game_id: row.try_get("game_id")?,
                    puuid: row.try_get("puuid")?,
                    game_name: row.try_get("game_name")?,
                    champion_id: row.try_get("champion_id")?,
                    champion_name: row.try_get("champion_name")?,
                    side: row.try_get("side")?,
                    result: row.try_get("result")?,
                    encountered_at: row.try_get("encountered_at")?,
                })
            })
            .collect::<Result<Vec<_>, sqlx::Error>>()
            .map_err(StorageError::from)
    }

    pub async fn save_final_bp(&self, record: &FinalBpRecord) -> Result<(), StorageError> {
        sqlx::query(
            r#"INSERT INTO final_bp_records
               (id, queue_id, game_mode, ally_champion_ids, ally_champions, enemy_champion_ids, enemy_champions, ally_score, enemy_score, ai_summary, created_at)
               VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
               ON CONFLICT(id) DO UPDATE SET
                 queue_id=excluded.queue_id,
                 game_mode=excluded.game_mode,
                 ally_champion_ids=excluded.ally_champion_ids,
                 ally_champions=excluded.ally_champions,
                 enemy_champion_ids=excluded.enemy_champion_ids,
                 enemy_champions=excluded.enemy_champions,
                 ally_score=excluded.ally_score,
                 enemy_score=excluded.enemy_score,
                 ai_summary=excluded.ai_summary"#,
        )
        .bind(&record.id)
        .bind(record.queue_id)
        .bind(&record.game_mode)
        .bind(serde_json::to_string(&record.ally_champion_ids)?)
        .bind(serde_json::to_string(&record.ally_champions)?)
        .bind(serde_json::to_string(&record.enemy_champion_ids)?)
        .bind(serde_json::to_string(&record.enemy_champions)?)
        .bind(record.ally_score)
        .bind(record.enemy_score)
        .bind(&record.ai_summary)
        .bind(record.created_at)
        .execute(&self.pool)
        .await?;
        Ok(())
    }

    pub async fn final_bp_history(&self, limit: i64) -> Result<Vec<FinalBpRecord>, StorageError> {
        let rows = sqlx::query(
            r#"SELECT id, queue_id, game_mode, ally_champion_ids, ally_champions, enemy_champion_ids, enemy_champions, ally_score, enemy_score, ai_summary, created_at
               FROM final_bp_records
               ORDER BY created_at DESC
               LIMIT ?"#,
        )
        .bind(limit)
        .fetch_all(&self.pool)
        .await?;
        rows.into_iter()
            .map(|row| {
                let mut record = FinalBpRecord {
                    id: row.try_get("id")?,
                    queue_id: row.try_get("queue_id")?,
                    game_mode: row.try_get("game_mode")?,
                    ally_champion_ids: serde_json::from_str(
                        &row.try_get::<String, _>("ally_champion_ids")?,
                    )?,
                    ally_champions: serde_json::from_str(
                        &row.try_get::<String, _>("ally_champions")?,
                    )?,
                    enemy_champion_ids: serde_json::from_str(
                        &row.try_get::<String, _>("enemy_champion_ids")?,
                    )?,
                    enemy_champions: serde_json::from_str(
                        &row.try_get::<String, _>("enemy_champions")?,
                    )?,
                    ally_score: row.try_get("ally_score")?,
                    enemy_score: row.try_get("enemy_score")?,
                    ai_summary: row.try_get("ai_summary")?,
                    created_at: row.try_get("created_at")?,
                };
                normalize_queue_label(record.queue_id, &mut record.game_mode);
                Ok(record)
            })
            .collect()
    }

    pub async fn put_cache<T: Serialize + ?Sized>(
        &self,
        namespace: &str,
        key: &str,
        value: &T,
        expires_at: Option<DateTime<Utc>>,
    ) -> Result<(), StorageError> {
        sqlx::query(
            "INSERT INTO cache_entries (namespace, cache_key, payload, expires_at, updated_at) VALUES (?, ?, ?, ?, ?)\
             ON CONFLICT(namespace, cache_key) DO UPDATE SET payload=excluded.payload, expires_at=excluded.expires_at, updated_at=excluded.updated_at",
        )
        .bind(namespace)
        .bind(key)
        .bind(serde_json::to_string(value)?)
        .bind(expires_at)
        .bind(Utc::now())
        .execute(&self.pool)
        .await?;
        Ok(())
    }

    pub async fn get_cache<T: DeserializeOwned>(
        &self,
        namespace: &str,
        key: &str,
    ) -> Result<Option<T>, StorageError> {
        let row = sqlx::query(
            "SELECT payload, expires_at FROM cache_entries WHERE namespace = ? AND cache_key = ?",
        )
        .bind(namespace)
        .bind(key)
        .fetch_optional(&self.pool)
        .await?;
        let Some(row) = row else {
            return Ok(None);
        };
        let expires_at = row.try_get::<Option<DateTime<Utc>>, _>("expires_at")?;
        if expires_at.is_some_and(|expires_at| expires_at <= Utc::now()) {
            return Ok(None);
        }
        Ok(Some(serde_json::from_str(
            &row.try_get::<String, _>("payload")?,
        )?))
    }

    pub async fn get_cache_allow_stale<T: DeserializeOwned>(
        &self,
        namespace: &str,
        key: &str,
    ) -> Result<Option<CacheHit<T>>, StorageError> {
        let row = sqlx::query(
            "SELECT payload, expires_at, updated_at FROM cache_entries WHERE namespace = ? AND cache_key = ?",
        )
        .bind(namespace)
        .bind(key)
        .fetch_optional(&self.pool)
        .await?;
        let Some(row) = row else {
            return Ok(None);
        };
        let expires_at = row.try_get::<Option<DateTime<Utc>>, _>("expires_at")?;
        Ok(Some(CacheHit {
            value: serde_json::from_str(&row.try_get::<String, _>("payload")?)?,
            is_stale: expires_at.is_some_and(|expires_at| expires_at <= Utc::now()),
            expires_at,
            updated_at: row.try_get("updated_at")?,
        }))
    }

    pub async fn save_matches(
        &self,
        puuid: &str,
        matches: &[MatchSummary],
    ) -> Result<(), StorageError> {
        let mut transaction = self.pool.begin().await?;
        for game in matches {
            let mut game = game.clone();
            normalize_queue_label(game.queue_id, &mut game.queue_name);
            sqlx::query(
                "INSERT INTO match_summaries (game_id, puuid, payload, played_at, updated_at) VALUES (?, ?, ?, ?, ?)\
                 ON CONFLICT(game_id, puuid) DO UPDATE SET payload=excluded.payload, played_at=excluded.played_at, updated_at=excluded.updated_at",
            )
            .bind(game.game_id)
            .bind(puuid)
            .bind(serde_json::to_string(&game)?)
            .bind(game.played_at)
            .bind(Utc::now())
            .execute(&mut *transaction)
            .await?;
        }
        transaction.commit().await?;
        Ok(())
    }

    pub async fn recent_matches(
        &self,
        puuid: &str,
        limit: i64,
    ) -> Result<Vec<MatchSummary>, StorageError> {
        let rows = sqlx::query(
            "SELECT payload FROM match_summaries WHERE puuid = ? ORDER BY played_at DESC LIMIT ?",
        )
        .bind(puuid)
        .bind(limit)
        .fetch_all(&self.pool)
        .await?;
        rows.into_iter()
            .map(|row| {
                let mut game: MatchSummary =
                    serde_json::from_str(&row.try_get::<String, _>("payload")?)?;
                normalize_queue_label(game.queue_id, &mut game.queue_name);
                Ok(game)
            })
            .collect::<Result<Vec<_>, StorageError>>()
    }

    pub async fn save_player_profile(&self, profile: &PlayerProfile) -> Result<(), StorageError> {
        sqlx::query(
            "INSERT INTO player_profiles (puuid, payload, updated_at) VALUES (?, ?, ?)\
             ON CONFLICT(puuid) DO UPDATE SET payload=excluded.payload, updated_at=excluded.updated_at",
        )
        .bind(&profile.puuid)
        .bind(serde_json::to_string(profile)?)
        .bind(Utc::now())
        .execute(&self.pool)
        .await?;
        Ok(())
    }

    pub async fn player_profile(&self, puuid: &str) -> Result<Option<PlayerProfile>, StorageError> {
        let row = sqlx::query("SELECT payload FROM player_profiles WHERE puuid = ?")
            .bind(puuid)
            .fetch_optional(&self.pool)
            .await?;
        row.map(|row| {
            serde_json::from_str(&row.try_get::<String, _>("payload")?).map_err(StorageError::from)
        })
        .transpose()
    }

    pub async fn put_asset_blob(
        &self,
        kind: &str,
        asset_id: i64,
        mime_type: &str,
        payload: &[u8],
    ) -> Result<(), StorageError> {
        sqlx::query(
            "INSERT INTO asset_blobs (kind, asset_id, mime_type, payload, updated_at) VALUES (?, ?, ?, ?, ?)\
             ON CONFLICT(kind, asset_id) DO UPDATE SET mime_type=excluded.mime_type, payload=excluded.payload, updated_at=excluded.updated_at",
        )
        .bind(kind)
        .bind(asset_id)
        .bind(mime_type)
        .bind(payload)
        .bind(Utc::now())
        .execute(&self.pool)
        .await?;
        Ok(())
    }

    pub async fn asset_blob(
        &self,
        kind: &str,
        asset_id: i64,
    ) -> Result<Option<(Vec<u8>, String)>, StorageError> {
        let row = sqlx::query(
            "SELECT payload, mime_type FROM asset_blobs WHERE kind = ? AND asset_id = ?",
        )
        .bind(kind)
        .bind(asset_id)
        .fetch_optional(&self.pool)
        .await?;
        match row {
            Some(row) => Ok(Some((row.try_get("payload")?, row.try_get("mime_type")?))),
            None => Ok(None),
        }
    }
}

const MIGRATIONS: &[&str] = &[
    "CREATE TABLE IF NOT EXISTS encounters (\
       game_id INTEGER NOT NULL, puuid TEXT NOT NULL, game_name TEXT NOT NULL, champion_id INTEGER NOT NULL DEFAULT 0, champion_name TEXT NOT NULL,\
       side TEXT NOT NULL, result TEXT, encountered_at TEXT NOT NULL, PRIMARY KEY (game_id, puuid))",
    "CREATE INDEX IF NOT EXISTS idx_encounters_time ON encounters(encountered_at DESC)",
    "CREATE TABLE IF NOT EXISTS final_bp_records (\
       id TEXT PRIMARY KEY, queue_id INTEGER NOT NULL, game_mode TEXT NOT NULL, ally_champion_ids TEXT NOT NULL DEFAULT '[]', ally_champions TEXT NOT NULL,\
       enemy_champion_ids TEXT NOT NULL DEFAULT '[]', enemy_champions TEXT NOT NULL, ally_score REAL NOT NULL, enemy_score REAL NOT NULL, ai_summary TEXT, created_at TEXT NOT NULL)",
    "CREATE TABLE IF NOT EXISTS cache_entries (\
       namespace TEXT NOT NULL, cache_key TEXT NOT NULL, payload TEXT NOT NULL, expires_at TEXT, updated_at TEXT NOT NULL,\
       PRIMARY KEY (namespace, cache_key))",
    "CREATE INDEX IF NOT EXISTS idx_cache_expiry ON cache_entries(expires_at)",
    "CREATE TABLE IF NOT EXISTS match_summaries (\
       game_id INTEGER NOT NULL, puuid TEXT NOT NULL, payload TEXT NOT NULL, played_at TEXT NOT NULL, updated_at TEXT NOT NULL,\
       PRIMARY KEY (game_id, puuid))",
    "CREATE INDEX IF NOT EXISTS idx_match_summaries_player_time ON match_summaries(puuid, played_at DESC)",
    "CREATE TABLE IF NOT EXISTS player_profiles (\
       puuid TEXT PRIMARY KEY, payload TEXT NOT NULL, updated_at TEXT NOT NULL)",
    "CREATE TABLE IF NOT EXISTS asset_catalog (\
       kind TEXT NOT NULL, asset_id INTEGER NOT NULL, name TEXT NOT NULL, description TEXT NOT NULL DEFAULT '',\
       icon_path TEXT NOT NULL DEFAULT '', updated_at TEXT NOT NULL, PRIMARY KEY (kind, asset_id))",
    "CREATE TABLE IF NOT EXISTS asset_blobs (\
       kind TEXT NOT NULL, asset_id INTEGER NOT NULL, mime_type TEXT NOT NULL, payload BLOB NOT NULL,\
       updated_at TEXT NOT NULL, PRIMARY KEY (kind, asset_id))",
    "CREATE TABLE IF NOT EXISTS opgg_snapshots (\
       mode TEXT NOT NULL, tier TEXT NOT NULL, patch TEXT NOT NULL, payload TEXT NOT NULL,\
       fetched_at TEXT NOT NULL, expires_at TEXT NOT NULL, PRIMARY KEY (mode, tier))",
    "CREATE TABLE IF NOT EXISTS bp_sessions (\
       id TEXT PRIMARY KEY, payload TEXT NOT NULL, started_at TEXT NOT NULL, completed_at TEXT)",
    "CREATE TABLE IF NOT EXISTS bp_actions (\
       session_id TEXT NOT NULL, action_index INTEGER NOT NULL, payload TEXT NOT NULL, created_at TEXT NOT NULL,\
       PRIMARY KEY (session_id, action_index), FOREIGN KEY(session_id) REFERENCES bp_sessions(id) ON DELETE CASCADE)",
];

#[cfg(test)]
mod tests {
    use super::*;

    fn cached_match(queue_id: i32, queue_name: &str) -> MatchSummary {
        serde_json::from_value(serde_json::json!({
            "gameId": 991,
            "championId": 103,
            "championName": "九尾妖狐",
            "position": "MIDDLE",
            "queueId": queue_id,
            "queueName": queue_name,
            "result": "胜利",
            "kda": "3 / 1 / 5",
            "kills": 3,
            "deaths": 1,
            "assists": 5,
            "durationMinutes": 25,
            "items": [],
            "summonerSpells": [],
            "runes": [],
            "damageDealt": 12000,
            "damageTaken": 8000,
            "damageTakenShare": 0.2,
            "heal": 1000,
            "goldEarned": 11000,
            "cs": 180,
            "towerDamage": 1000,
            "turretKills": 1,
            "towerLeader": false,
            "damageShare": 0.24,
            "killParticipation": 0.6,
            "performance": "solid",
            "mvp": null,
            "teamKills": 20,
            "participants": [],
            "bans": [],
            "playedAt": "2026-01-01T00:00:00Z",
            "dataStatus": {
                "source": "lcu",
                "fetchedAt": "2026-01-01T00:00:00Z",
                "expiresAt": null,
                "isStale": false,
                "error": null
            }
        }))
        .expect("cached match fixture")
    }

    #[tokio::test]
    async fn cache_round_trip() {
        let storage = Storage::open(Path::new(":memory:")).await.expect("storage");
        storage
            .put_cache("test", "one", &vec![1, 2, 3], None)
            .await
            .expect("cache write");
        let value = storage
            .get_cache::<Vec<i32>>("test", "one")
            .await
            .expect("cache read");
        assert_eq!(value, Some(vec![1, 2, 3]));
    }

    #[tokio::test]
    async fn stale_cache_remains_available_for_fallback() {
        let storage = Storage::open(Path::new(":memory:")).await.expect("storage");
        storage
            .put_cache(
                "test",
                "stale",
                &"cached",
                Some(Utc::now() - chrono::Duration::seconds(1)),
            )
            .await
            .expect("cache write");
        assert!(
            storage
                .get_cache::<String>("test", "stale")
                .await
                .expect("fresh read")
                .is_none()
        );
        let stale = storage
            .get_cache_allow_stale::<String>("test", "stale")
            .await
            .expect("stale read")
            .expect("cache hit");
        assert!(stale.is_stale);
        assert_eq!(stale.value, "cached");
    }

    #[tokio::test]
    async fn match_cache_normalizes_flex_ranked_on_write_and_read() {
        let storage = Storage::open(Path::new(":memory:")).await.expect("storage");
        let mut game = cached_match(440, "无限乱斗 5v5");
        storage
            .save_matches("player", std::slice::from_ref(&game))
            .await
            .expect("save normalized match");
        let stored_payload = sqlx::query_scalar::<_, String>(
            "SELECT payload FROM match_summaries WHERE game_id = 991 AND puuid = 'player'",
        )
        .fetch_one(storage.pool())
        .await
        .expect("stored match payload");
        assert_eq!(
            serde_json::from_str::<serde_json::Value>(&stored_payload).expect("stored match JSON")
                ["queueName"],
            "灵活排位"
        );

        game.queue_name = "无限乱斗 5v5".to_string();
        sqlx::query(
            "UPDATE match_summaries SET payload = ? WHERE game_id = 991 AND puuid = 'player'",
        )
        .bind(serde_json::to_string(&game).expect("dirty cached match"))
        .execute(storage.pool())
        .await
        .expect("write dirty cached match");
        let matches = storage
            .recent_matches("player", 1)
            .await
            .expect("read normalized cached match");
        assert_eq!(matches[0].queue_id, 440);
        assert_eq!(matches[0].queue_name, "灵活排位");
    }

    #[tokio::test]
    async fn final_bp_upsert_and_history_round_trip() {
        let storage = Storage::open(Path::new(":memory:")).await.expect("storage");
        let mut record = FinalBpRecord {
            id: "custom-game-1".to_string(),
            queue_id: 3140,
            game_mode: "自定义".to_string(),
            ally_champion_ids: vec![59],
            ally_champions: vec!["德玛西亚皇子".to_string()],
            enemy_champion_ids: vec![112],
            enemy_champions: vec!["奥术先驱".to_string()],
            ally_score: 50.0,
            enemy_score: 45.0,
            ai_summary: None,
            created_at: Utc::now(),
        };

        storage
            .save_final_bp(&record)
            .await
            .expect("insert final BP");
        record.ally_champions = vec!["圣锤之毅".to_string()];
        record.ally_champion_ids = vec![78];
        record.enemy_score = 52.0;
        record.ai_summary = Some("已更新".to_string());
        storage
            .save_final_bp(&record)
            .await
            .expect("update final BP");

        let history = storage
            .final_bp_history(10)
            .await
            .expect("read final BP history");
        assert_eq!(history.len(), 1);
        assert_eq!(history[0].ally_champions, vec!["圣锤之毅"]);
        assert_eq!(history[0].ally_champion_ids, vec![78]);
        assert_eq!(history[0].enemy_champion_ids, vec![112]);
        assert_eq!(history[0].enemy_score, 52.0);
        assert_eq!(history[0].ai_summary.as_deref(), Some("已更新"));
    }

    #[tokio::test]
    async fn encounter_history_query_preserves_the_from_separator() {
        let storage = Storage::open(Path::new(":memory:")).await.expect("storage");
        let record = EncounterRecord {
            game_id: 1001,
            puuid: "player-puuid".to_string(),
            game_name: "测试玩家".to_string(),
            champion_id: 112,
            champion_name: "奥术先驱".to_string(),
            side: "ally".to_string(),
            result: None,
            encountered_at: Utc::now(),
        };
        storage
            .record_encounter(&record)
            .await
            .expect("record encounter");

        let encounters = storage
            .recent_encounters(10)
            .await
            .expect("read encounters");
        assert_eq!(encounters.len(), 1);
        assert_eq!(encounters[0].puuid, "player-puuid");
        assert_eq!(encounters[0].champion_id, 112);
    }

    #[tokio::test]
    async fn migrate_adds_history_champion_ids_to_existing_tables() {
        let pool = sqlx::sqlite::SqlitePoolOptions::new()
            .max_connections(1)
            .connect("sqlite::memory:")
            .await
            .expect("legacy storage");
        sqlx::query(
            "CREATE TABLE encounters (\
             game_id INTEGER NOT NULL, puuid TEXT NOT NULL, game_name TEXT NOT NULL, champion_name TEXT NOT NULL,\
             side TEXT NOT NULL, result TEXT, encountered_at TEXT NOT NULL, PRIMARY KEY (game_id, puuid))",
        )
        .execute(&pool)
        .await
        .expect("legacy encounter table");
        sqlx::query(
            "CREATE TABLE final_bp_records (\
             id TEXT PRIMARY KEY, queue_id INTEGER NOT NULL, game_mode TEXT NOT NULL, ally_champions TEXT NOT NULL,\
             enemy_champions TEXT NOT NULL, ally_score REAL NOT NULL, enemy_score REAL NOT NULL, ai_summary TEXT, created_at TEXT NOT NULL)",
        )
        .execute(&pool)
        .await
        .expect("legacy BP table");
        sqlx::query(
            "INSERT INTO final_bp_records (id, queue_id, game_mode, ally_champions, enemy_champions, ally_score, enemy_score, ai_summary, created_at)\
             VALUES ('legacy-bp', 440, '无限乱斗 5v5', '[\"九尾妖狐\"]', '[\"奥术先驱\"]', 50, 49, NULL, '2026-01-01T00:00:00Z')",
        )
        .execute(&pool)
        .await
        .expect("legacy BP record");
        let storage = Storage { pool };

        storage.migrate().await.expect("upgrade storage");

        let champion_id_columns = sqlx::query_scalar::<_, i64>(
            "SELECT COUNT(*) FROM pragma_table_info('encounters') WHERE name = 'champion_id'",
        )
        .fetch_one(storage.pool())
        .await
        .expect("read migrated columns");
        assert_eq!(champion_id_columns, 1);
        let bp_champion_id_columns = sqlx::query_scalar::<_, i64>(
            "SELECT COUNT(*) FROM pragma_table_info('final_bp_records') WHERE name IN ('ally_champion_ids', 'enemy_champion_ids')",
        )
        .fetch_one(storage.pool())
        .await
        .expect("read migrated BP columns");
        assert_eq!(bp_champion_id_columns, 2);
        let stored_mode = sqlx::query_scalar::<_, String>(
            "SELECT game_mode FROM final_bp_records WHERE id = 'legacy-bp'",
        )
        .fetch_one(storage.pool())
        .await
        .expect("read normalized BP mode");
        assert_eq!(stored_mode, "灵活排位");
        let legacy = storage
            .final_bp_history(1)
            .await
            .expect("read upgraded BP record")
            .pop()
            .expect("legacy BP record retained");
        assert_eq!(legacy.ally_champions, vec!["九尾妖狐"]);
        assert!(legacy.ally_champion_ids.is_empty());
        assert_eq!(legacy.enemy_champions, vec!["奥术先驱"]);
        assert!(legacy.enemy_champion_ids.is_empty());
        assert_eq!(legacy.game_mode, "灵活排位");
    }
}
