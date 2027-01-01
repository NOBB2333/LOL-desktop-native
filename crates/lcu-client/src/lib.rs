use base64::Engine;
use futures_util::{SinkExt, StreamExt};
use reqwest::{Method, StatusCode};
use serde::{Deserialize, Serialize, de::DeserializeOwned};
use serde_json::{Value, json};
use std::{path::Path, process::Stdio, time::Duration};
use thiserror::Error;
use tokio::{process::Command, sync::mpsc};
use tokio_tungstenite::{Connector, connect_async_tls_with_config, tungstenite};

const EVENT_TOPIC: &str = "OnJsonApiEvent";

// 远程 SSH 目标仍通过 PowerShell 取凭据；Windows 本机发现使用下方的原生 API。
const REMOTE_WINDOWS_DISCOVERY_SCRIPT: &str = r#"
$OutputEncoding = [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new()
$processes = @(Get-CimInstance Win32_Process -Filter "Name='LeagueClientUx.exe'" -ErrorAction SilentlyContinue)
$process = $processes | Where-Object { $_.CommandLine -match '--(?:app|riotclient-app)-port=' -and $_.CommandLine -match '--(?:remoting|riotclient)-auth-token=' } | Select-Object -First 1
if ($null -ne $process -and -not [string]::IsNullOrWhiteSpace($process.CommandLine)) {
  [Console]::Out.Write($process.CommandLine)
  exit 0
}
$fallback = $processes | Select-Object -First 1
$executable = if ($null -ne $fallback) { $fallback.ExecutablePath } else { $null }
if ([string]::IsNullOrWhiteSpace($executable)) {
  $nativeProcess = Get-Process -Name LeagueClientUx -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($null -ne $nativeProcess) { $executable = $nativeProcess.Path }
}
if (-not [string]::IsNullOrWhiteSpace($executable)) {
  $lockfile = Join-Path (Split-Path -Parent $executable) 'lockfile'
  if (Test-Path -LiteralPath $lockfile) {
    [Console]::Out.Write((Get-Content -Raw -LiteralPath $lockfile))
    exit 0
  }
}
[Console]::Error.Write('未找到带 LCU 凭据的 LeagueClientUx.exe 进程或同目录 lockfile')
exit 3
"#;

#[derive(Debug, Error)]
pub enum LcuError {
    #[error("League Client credentials were not found")]
    CredentialsNotFound,
    #[error("invalid League Client credentials: {0}")]
    InvalidCredentials(String),
    #[error("LCU request failed: {0}")]
    Request(#[from] reqwest::Error),
    #[error("LCU returned {status}: {body}")]
    Response { status: StatusCode, body: String },
    #[error("LCU response could not be decoded: {0}")]
    Decode(#[from] serde_json::Error),
    #[error("process discovery failed: {0}")]
    Process(String),
    #[error("lockfile discovery failed: {0}")]
    Lockfile(String),
    #[error("LCU event stream failed: {0}")]
    WebSocket(String),
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct LcuCredentials {
    pub port: u16,
    pub auth_token: String,
    pub protocol: String,
}

impl LcuCredentials {
    pub fn from_command_line(command_line: &str) -> Result<Self, LcuError> {
        let port = argument_value(command_line, "--app-port")
            .or_else(|| argument_value(command_line, "--riotclient-app-port"))
            .ok_or_else(|| LcuError::InvalidCredentials("missing --app-port".to_string()))?
            .parse::<u16>()
            .map_err(|error| LcuError::InvalidCredentials(error.to_string()))?;
        let auth_token = argument_value(command_line, "--remoting-auth-token")
            .or_else(|| argument_value(command_line, "--riotclient-auth-token"))
            .ok_or_else(|| {
                LcuError::InvalidCredentials("missing --remoting-auth-token".to_string())
            })?;

        Ok(Self {
            port,
            auth_token,
            protocol: "https".to_string(),
        })
    }

    pub fn from_lockfile(content: &str) -> Result<Self, LcuError> {
        let parts = content.trim().split(':').collect::<Vec<_>>();
        if parts.len() < 5 {
            return Err(LcuError::InvalidCredentials(
                "lockfile must contain name:pid:port:token:protocol".to_string(),
            ));
        }
        Ok(Self {
            port: parts[2]
                .parse::<u16>()
                .map_err(|error| LcuError::InvalidCredentials(error.to_string()))?,
            auth_token: parts[3].to_string(),
            protocol: parts[4].to_string(),
        })
    }

    pub fn with_port(mut self, local_port: u16) -> Self {
        self.port = local_port;
        self
    }

    fn authorization(&self) -> String {
        let encoded =
            base64::engine::general_purpose::STANDARD.encode(format!("riot:{}", self.auth_token));
        format!("Basic {encoded}")
    }
}

fn argument_value(command_line: &str, key: &str) -> Option<String> {
    let equal_prefix = format!("{key}=");
    let tokens = split_command_line(command_line);
    for (index, token) in tokens.iter().enumerate() {
        if let Some(value) = token.strip_prefix(&equal_prefix) {
            return Some(value.trim_matches('"').to_string());
        }
        if token == key {
            return tokens
                .get(index + 1)
                .map(|value| value.trim_matches('"').to_string());
        }
    }
    None
}

fn split_command_line(command_line: &str) -> Vec<String> {
    let mut tokens = Vec::new();
    let mut current = String::new();
    let mut quoted = false;
    for character in command_line.chars() {
        match character {
            '"' => quoted = !quoted,
            value if value.is_whitespace() && !quoted => {
                if !current.is_empty() {
                    tokens.push(std::mem::take(&mut current));
                }
            }
            value => current.push(value),
        }
    }
    if !current.is_empty() {
        tokens.push(current);
    }
    tokens
}

pub async fn discover_local_process() -> Result<LcuCredentials, LcuError> {
    #[cfg(target_os = "windows")]
    {
        let pids = windows_process::find_process_ids("LeagueClientUx.exe")?;
        if pids.is_empty() {
            return Err(LcuError::CredentialsNotFound);
        }

        let mut failures = Vec::new();
        for pid in pids {
            match windows_process::read_command_line(pid) {
                Ok(command_line) => match LcuCredentials::from_command_line(&command_line) {
                    Ok(credentials) => return Ok(credentials),
                    Err(error) => failures.push(format!("PID {pid} 命令行解析失败：{error}")),
                },
                Err(error) => failures.push(format!("PID {pid} 命令行读取失败：{error}")),
            }

            match windows_process::read_image_path(pid) {
                Ok(executable) => {
                    let Some(directory) = executable.parent() else {
                        failures.push(format!("PID {pid} 无法确定客户端目录"));
                        continue;
                    };
                    let lockfile = directory.join("lockfile");
                    match std::fs::read_to_string(&lockfile) {
                        Ok(content) => match LcuCredentials::from_lockfile(&content) {
                            Ok(credentials) => return Ok(credentials),
                            Err(error) => failures.push(format!(
                                "PID {pid} 的 lockfile 格式无效（{}）：{error}",
                                lockfile.display()
                            )),
                        },
                        Err(error) => failures.push(format!(
                            "PID {pid} 的 lockfile 读取失败（{}）：{error}",
                            lockfile.display()
                        )),
                    }
                }
                Err(error) => failures.push(format!("PID {pid} 可执行路径读取失败：{error}")),
            }
        }

        return Err(LcuError::Process(format!(
            "已发现 LeagueClientUx.exe，但无法读取 LCU 凭据。若游戏以管理员身份运行，请也以管理员身份运行本程序。{}",
            failures.join("；")
        )));
    }

    #[cfg(not(target_os = "windows"))]
    {
        Err(LcuError::CredentialsNotFound)
    }
}

pub async fn discover_remote_process(
    ssh_target: &str,
    identity_file: Option<&Path>,
) -> Result<LcuCredentials, LcuError> {
    let mut command = Command::new("ssh");
    command.args(["-o", "BatchMode=yes", "-o", "ConnectTimeout=5"]);
    if let Some(identity_file) = identity_file {
        command.arg("-i").arg(identity_file);
    }
    suppress_console_window(&mut command);
    let output = command
        .arg(ssh_target)
        .arg("powershell.exe")
        .args([
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-Command",
            REMOTE_WINDOWS_DISCOVERY_SCRIPT,
        ])
        .stdin(Stdio::null())
        .output()
        .await
        .map_err(|error| LcuError::Process(error.to_string()))?;
    if !output.status.success() {
        return Err(LcuError::Process(
            String::from_utf8_lossy(&output.stderr).trim().to_string(),
        ));
    }
    credentials_from_discovery_output(&String::from_utf8_lossy(&output.stdout))
}

fn credentials_from_discovery_output(output: &str) -> Result<LcuCredentials, LcuError> {
    LcuCredentials::from_command_line(output).or_else(|command_error| {
        LcuCredentials::from_lockfile(output).map_err(|lockfile_error| {
            LcuError::Process(format!(
                "进程输出既不包含启动凭据，也不是有效 lockfile（{command_error}；{lockfile_error}）"
            ))
        })
    })
}

#[cfg(target_os = "windows")]
mod windows_process {
    use super::LcuError;
    use ntapi::ntpsapi::{NtQueryInformationProcess, ProcessCommandLineInformation};
    use std::{mem, path::PathBuf};
    use winapi::shared::{minwindef::FALSE, ntdef::UNICODE_STRING};
    use winapi::um::{
        handleapi::{CloseHandle, INVALID_HANDLE_VALUE},
        processthreadsapi::OpenProcess,
        tlhelp32::{
            CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW,
            TH32CS_SNAPPROCESS,
        },
        winbase::QueryFullProcessImageNameW,
        winnt::{HANDLE, PROCESS_QUERY_LIMITED_INFORMATION},
    };

    const ERROR_ACCESS_DENIED: i32 = 5;

    struct OwnedHandle(HANDLE);

    impl Drop for OwnedHandle {
        fn drop(&mut self) {
            if !self.0.is_null() && self.0 != INVALID_HANDLE_VALUE {
                unsafe { CloseHandle(self.0) };
            }
        }
    }

    pub fn find_process_ids(process_name: &str) -> Result<Vec<u32>, LcuError> {
        let expected = process_name.to_ascii_lowercase();
        let mut pids = Vec::new();

        unsafe {
            let snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if snapshot == INVALID_HANDLE_VALUE {
                return Err(LcuError::Process(format!(
                    "无法创建 Windows 进程快照：{}",
                    std::io::Error::last_os_error()
                )));
            }
            let _snapshot = OwnedHandle(snapshot);
            let mut entry: PROCESSENTRY32W = mem::zeroed();
            entry.dwSize = mem::size_of::<PROCESSENTRY32W>() as u32;

            if Process32FirstW(snapshot, &mut entry) == FALSE {
                return Err(LcuError::Process(format!(
                    "无法读取 Windows 进程快照：{}",
                    std::io::Error::last_os_error()
                )));
            }

            loop {
                let length = entry
                    .szExeFile
                    .iter()
                    .position(|character| *character == 0)
                    .unwrap_or(entry.szExeFile.len());
                let executable = String::from_utf16_lossy(&entry.szExeFile[..length]);
                if executable.to_ascii_lowercase() == expected {
                    pids.push(entry.th32ProcessID);
                }
                if Process32NextW(snapshot, &mut entry) == FALSE {
                    break;
                }
            }
        }

        Ok(pids)
    }

    pub fn read_command_line(pid: u32) -> Result<String, String> {
        let handle = open_process(pid)?;
        let _handle = OwnedHandle(handle);
        let word_size = mem::size_of::<usize>();
        let mut buffer = vec![0usize; 8192usize.div_ceil(word_size)];
        let mut return_size = 0u32;

        unsafe {
            let mut status = NtQueryInformationProcess(
                handle,
                ProcessCommandLineInformation,
                buffer.as_mut_ptr().cast(),
                (buffer.len() * word_size) as u32,
                &mut return_size,
            );
            if status != 0 && return_size as usize > buffer.len() * word_size {
                buffer.resize((return_size as usize).div_ceil(word_size), 0);
                status = NtQueryInformationProcess(
                    handle,
                    ProcessCommandLineInformation,
                    buffer.as_mut_ptr().cast(),
                    (buffer.len() * word_size) as u32,
                    &mut return_size,
                );
            }
            if status != 0 {
                return Err(format!("NtQueryInformationProcess 返回状态码 {status:#x}"));
            }
            if return_size < mem::size_of::<UNICODE_STRING>() as u32 {
                return Err("Windows 返回了空的进程命令行".to_string());
            }

            let command = &*buffer.as_ptr().cast::<UNICODE_STRING>();
            if command.Buffer.is_null() || command.Length == 0 {
                return Err("Windows 返回了空的进程命令行".to_string());
            }
            let characters =
                std::slice::from_raw_parts(command.Buffer, (command.Length / 2) as usize);
            Ok(String::from_utf16_lossy(characters))
        }
    }

    pub fn read_image_path(pid: u32) -> Result<PathBuf, String> {
        let handle = open_process(pid)?;
        let _handle = OwnedHandle(handle);
        let mut buffer = vec![0u16; 32_768];
        let mut length = buffer.len() as u32;
        let succeeded =
            unsafe { QueryFullProcessImageNameW(handle, 0, buffer.as_mut_ptr(), &mut length) };
        if succeeded == FALSE {
            return Err(format!(
                "QueryFullProcessImageNameW 失败：{}",
                std::io::Error::last_os_error()
            ));
        }
        Ok(PathBuf::from(String::from_utf16_lossy(
            &buffer[..length as usize],
        )))
    }

    fn open_process(pid: u32) -> Result<HANDLE, String> {
        let handle = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid) };
        if !handle.is_null() {
            return Ok(handle);
        }

        let error = std::io::Error::last_os_error();
        if error.raw_os_error() == Some(ERROR_ACCESS_DENIED) {
            Err("访问被拒绝，请让本程序与游戏使用相同的权限级别".to_string())
        } else {
            Err(format!("OpenProcess 失败：{error}"))
        }
    }
}

/// 在 Windows 上为子进程设置 `CREATE_NO_WINDOW`(0x08000000),避免从 GUI 应用
/// spawn powershell / ssh 时每次都弹出控制台窗口。非 Windows 平台为 no-op。
///
/// 说明：tokio::process::Command 自带 `creation_flags` 方法（内部转发到
/// std Command 的 `creation_flags`），无需再引入 `std::os::windows::process::CommandExt`。
#[cfg(target_os = "windows")]
fn suppress_console_window(command: &mut Command) {
    command.creation_flags(0x0800_0000);
}

#[cfg(not(target_os = "windows"))]
fn suppress_console_window(_command: &mut Command) {}

pub async fn discover_lockfile(paths: &[impl AsRef<Path>]) -> Result<LcuCredentials, LcuError> {
    let mut failures = Vec::new();
    for path in paths {
        match tokio::fs::read_to_string(path.as_ref()).await {
            Ok(content) if content.trim().is_empty() => {
                failures.push(format!("{} 为空", path.as_ref().display()));
            }
            Ok(content) => match LcuCredentials::from_lockfile(&content) {
                Ok(credentials) if !credentials.auth_token.trim().is_empty() => {
                    return Ok(credentials);
                }
                Ok(_) => failures.push(format!("{} 缺少认证令牌", path.as_ref().display())),
                Err(error) => failures.push(format!("{}：{error}", path.as_ref().display())),
            },
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => continue,
            Err(error) => failures.push(format!("{}：{error}", path.as_ref().display())),
        }
    }
    if failures.is_empty() {
        Err(LcuError::CredentialsNotFound)
    } else {
        Err(LcuError::Lockfile(failures.join("；")))
    }
}

/// Read every non-empty, well-formed lockfile candidate.  A machine can have
/// both a Riot Client lockfile and a League Client lockfile; callers can probe
/// the returned credentials and select the one that serves LCU endpoints.
pub async fn discover_lockfile_candidates(paths: &[impl AsRef<Path>]) -> Vec<LcuCredentials> {
    let mut candidates = Vec::new();
    for path in paths {
        let Ok(content) = tokio::fs::read_to_string(path.as_ref()).await else {
            continue;
        };
        if content.trim().is_empty() {
            continue;
        }
        if let Ok(credentials) = LcuCredentials::from_lockfile(&content) {
            if !credentials.auth_token.trim().is_empty() && credentials.port > 0 {
                candidates.push(credentials);
            }
        }
    }
    candidates
}

#[derive(Debug, Clone)]
pub struct LcuClient {
    credentials: LcuCredentials,
    host: String,
    client: reqwest::Client,
}

impl LcuClient {
    pub fn new(credentials: LcuCredentials) -> Result<Self, LcuError> {
        Self::with_host(credentials, "127.0.0.1")
    }

    pub fn with_host(
        credentials: LcuCredentials,
        host: impl Into<String>,
    ) -> Result<Self, LcuError> {
        let client = reqwest::Client::builder()
            .danger_accept_invalid_certs(true)
            .connect_timeout(Duration::from_secs(2))
            .timeout(Duration::from_secs(8))
            .pool_idle_timeout(Duration::from_secs(30))
            .build()?;
        Ok(Self {
            credentials,
            host: host.into(),
            client,
        })
    }

    pub async fn get<T: DeserializeOwned>(&self, endpoint: &str) -> Result<T, LcuError> {
        self.request(Method::GET, endpoint, Option::<&Value>::None)
            .await
    }

    pub async fn post<B: Serialize + ?Sized, T: DeserializeOwned>(
        &self,
        endpoint: &str,
        body: &B,
    ) -> Result<T, LcuError> {
        self.request(Method::POST, endpoint, Some(body)).await
    }

    pub async fn patch<B: Serialize + ?Sized, T: DeserializeOwned>(
        &self,
        endpoint: &str,
        body: &B,
    ) -> Result<T, LcuError> {
        self.request(Method::PATCH, endpoint, Some(body)).await
    }

    pub async fn delete(&self, endpoint: &str) -> Result<(), LcuError> {
        let response = self
            .client
            .delete(self.url(endpoint))
            .header("Authorization", self.credentials.authorization())
            .send()
            .await?;
        ensure_success(response).await.map(|_| ())
    }

    async fn request_no_content<B: Serialize + ?Sized>(
        &self,
        method: Method,
        endpoint: &str,
        body: Option<&B>,
    ) -> Result<(), LcuError> {
        let mut request = self
            .client
            .request(method, self.url(endpoint))
            .header("Authorization", self.credentials.authorization());
        if let Some(body) = body {
            request = request.json(body);
        }
        ensure_success(request.send().await?).await.map(|_| ())
    }

    pub async fn get_binary(&self, endpoint: &str) -> Result<(bytes::Bytes, String), LcuError> {
        let response = self
            .client
            .get(self.url(endpoint))
            .header("Authorization", self.credentials.authorization())
            .send()
            .await?;
        let status = response.status();
        let mime_type = response
            .headers()
            .get(reqwest::header::CONTENT_TYPE)
            .and_then(|value| value.to_str().ok())
            .unwrap_or("application/octet-stream")
            .to_string();
        let body = response.bytes().await?;
        if status.is_success() {
            Ok((body, mime_type))
        } else {
            Err(LcuError::Response {
                status,
                body: String::from_utf8_lossy(&body).into_owned(),
            })
        }
    }

    async fn request<B: Serialize + ?Sized, T: DeserializeOwned>(
        &self,
        method: Method,
        endpoint: &str,
        body: Option<&B>,
    ) -> Result<T, LcuError> {
        let mut request = self
            .client
            .request(method, self.url(endpoint))
            .header("Authorization", self.credentials.authorization());
        if let Some(body) = body {
            request = request.json(body);
        }
        let bytes = ensure_success(request.send().await?).await?;
        Ok(serde_json::from_slice(&bytes)?)
    }

    pub async fn current_summoner(&self) -> Result<Value, LcuError> {
        self.get("/lol-summoner/v1/current-summoner").await
    }

    pub async fn summoner_by_name(&self, name: &str) -> Result<Value, LcuError> {
        self.get(&format!(
            "/lol-summoner/v1/summoners?name={}",
            encode_query(name)
        ))
        .await
    }

    pub async fn summoner_by_id(&self, summoner_id: &str) -> Result<Value, LcuError> {
        self.get(&format!("/lol-summoner/v1/summoners/{summoner_id}"))
            .await
    }

    pub async fn lobby(&self) -> Result<Value, LcuError> {
        self.get("/lol-lobby/v2/lobby").await
    }

    pub async fn gameflow_phase(&self) -> Result<String, LcuError> {
        self.get("/lol-gameflow/v1/gameflow-phase").await
    }

    pub async fn champ_select_session(&self) -> Result<Value, LcuError> {
        self.get("/lol-champ-select/v1/session").await
    }

    pub async fn ready_check(&self) -> Result<Value, LcuError> {
        self.get("/lol-matchmaking/v1/ready-check").await
    }

    pub async fn accept_ready_check(&self) -> Result<(), LcuError> {
        self.request_no_content(
            Method::POST,
            "/lol-matchmaking/v1/ready-check/accept",
            Some(&()),
        )
        .await
    }

    pub async fn complete_champ_select_action(
        &self,
        action_id: i64,
        champion_id: i32,
    ) -> Result<(), LcuError> {
        self.request_no_content(
            Method::PATCH,
            &format!("/lol-champ-select/v1/session/actions/{action_id}"),
            Some(&json!({ "completed": true, "championId": champion_id })),
        )
        .await
    }

    pub async fn ranked_stats(&self, puuid: &str) -> Result<Value, LcuError> {
        self.get(&format!("/lol-ranked/v1/ranked-stats/{puuid}"))
            .await
    }

    pub async fn match_history(
        &self,
        puuid: &str,
        begin: u16,
        end: u16,
    ) -> Result<Value, LcuError> {
        self.get(&format!(
            "/lol-match-history/v1/products/lol/{puuid}/matches?begIndex={begin}&endIndex={end}"
        ))
        .await
    }

    pub async fn event_stream(
        &self,
    ) -> Result<mpsc::Receiver<Result<LcuEvent, LcuError>>, LcuError> {
        let request = tungstenite::http::Request::builder()
            .uri(self.websocket_url())
            .header("Authorization", self.credentials.authorization())
            .body(())
            .map_err(|error| LcuError::WebSocket(error.to_string()))?;
        let connector = native_tls::TlsConnector::builder()
            .danger_accept_invalid_certs(true)
            .build()
            .map_err(|error| LcuError::WebSocket(error.to_string()))?;
        let (socket, _) = connect_async_tls_with_config(
            request,
            None,
            false,
            Some(Connector::NativeTls(connector)),
        )
        .await
        .map_err(|error| LcuError::WebSocket(error.to_string()))?;
        let (mut writer, mut reader) = socket.split();
        writer
            .send(tungstenite::Message::Text(
                format!("[5,\"{EVENT_TOPIC}\"]").into(),
            ))
            .await
            .map_err(|error| LcuError::WebSocket(error.to_string()))?;

        let (sender, receiver) = mpsc::channel(128);
        tokio::spawn(async move {
            while let Some(message) = reader.next().await {
                let event = match message {
                    Ok(message @ tungstenite::Message::Text(_)) => {
                        match parse_event_message(message) {
                            Ok(Some(event)) => Ok(event),
                            Ok(None) => continue,
                            Err(error) => Err(error),
                        }
                    }
                    Ok(tungstenite::Message::Close(_)) => break,
                    Ok(_) => continue,
                    Err(error) => Err(LcuError::WebSocket(error.to_string())),
                };
                if sender.send(event).await.is_err() {
                    break;
                }
            }
        });
        Ok(receiver)
    }

    fn url(&self, endpoint: &str) -> String {
        format!(
            "{}://{}:{}{}",
            self.credentials.protocol,
            self.host,
            self.credentials.port,
            normalize_endpoint(endpoint)
        )
    }

    fn websocket_url(&self) -> String {
        let protocol = if self.credentials.protocol == "http" {
            "ws"
        } else {
            "wss"
        };
        format!("{protocol}://{}:{}/", self.host, self.credentials.port)
    }
}

fn normalize_endpoint(endpoint: &str) -> String {
    if endpoint.starts_with('/') {
        endpoint.to_string()
    } else {
        format!("/{endpoint}")
    }
}

fn encode_query(value: &str) -> String {
    value
        .bytes()
        .flat_map(|byte| match byte {
            b'A'..=b'Z' | b'a'..=b'z' | b'0'..=b'9' | b'-' | b'_' | b'.' | b'~' => {
                vec![byte as char]
            }
            byte => format!("%{byte:02X}").chars().collect(),
        })
        .collect()
}

async fn ensure_success(response: reqwest::Response) -> Result<bytes::Bytes, LcuError> {
    let status = response.status();
    let body = response.bytes().await?;
    if status.is_success() {
        Ok(body)
    } else {
        Err(LcuError::Response {
            status,
            body: String::from_utf8_lossy(&body).into_owned(),
        })
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LcuEvent {
    pub uri: String,
    pub event_type: String,
    pub data: Value,
}

/// Parse an LCU WebSocket frame.
///
/// The server sends a subscription acknowledgement (and occasionally other
/// protocol frames) on the same stream as API events. Only opcode 8 with the
/// `OnJsonApiEvent` topic is an application event; all other frames are
/// intentionally ignored instead of tearing down the stream.
fn parse_event_message(message: tungstenite::Message) -> Result<Option<LcuEvent>, LcuError> {
    let text = message
        .into_text()
        .map_err(|error| LcuError::WebSocket(error.to_string()))?;
    let payload: Value = serde_json::from_str(&text)?;
    let values = payload
        .as_array()
        .ok_or_else(|| LcuError::WebSocket("unexpected event payload".to_string()))?;
    if values.first().and_then(Value::as_i64) != Some(8)
        || values.get(1).and_then(Value::as_str) != Some(EVENT_TOPIC)
    {
        return Ok(None);
    }
    let event = values
        .get(2)
        .ok_or_else(|| LcuError::WebSocket("event data is missing".to_string()))?;
    Ok(Some(serde_json::from_value(event.clone())?))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_equals_style_process_arguments() {
        let credentials = LcuCredentials::from_command_line(
            r#"LeagueClientUx.exe --app-port=54321 --remoting-auth-token=secret-value"#,
        )
        .expect("credentials");
        assert_eq!(credentials.port, 54321);
        assert_eq!(credentials.auth_token, "secret-value");
    }

    #[test]
    fn parses_lockfile() {
        let credentials = LcuCredentials::from_lockfile("LeagueClient:123:4444:token:https")
            .expect("credentials");
        assert_eq!(credentials.port, 4444);
        assert_eq!(credentials.protocol, "https");
    }

    #[test]
    fn accepts_lockfile_as_process_discovery_fallback() {
        let credentials = credentials_from_discovery_output("LeagueClient:123:5555:token:https")
            .expect("credentials");
        assert_eq!(credentials.port, 5555);
        assert_eq!(credentials.auth_token, "token");
    }

    #[test]
    fn ignores_websocket_subscription_acknowledgement() {
        let message = tungstenite::Message::Text("[5,\"OnJsonApiEvent\"]".into());
        assert!(
            parse_event_message(message)
                .expect("acknowledgement parses")
                .is_none()
        );
    }

    #[test]
    fn parses_only_json_api_event_frames() {
        let message = tungstenite::Message::Text(
            r#"[8,"OnJsonApiEvent",{"uri":"/lol-champ-select/v1/session","eventType":"Update","data":{}}]"#.into(),
        );
        let event = parse_event_message(message)
            .expect("event parses")
            .expect("application event");
        assert_eq!(event.uri, "/lol-champ-select/v1/session");
    }

    #[cfg(target_os = "windows")]
    #[tokio::test]
    async fn discovers_running_client_when_live_test_is_enabled() {
        if std::env::var_os("LOL_DESKTOP_LIVE_TEST").is_none() {
            return;
        }
        let credentials = discover_local_process().await.expect("discover LCU");
        let phase = LcuClient::new(credentials)
            .expect("create client")
            .gameflow_phase()
            .await
            .expect("read gameflow phase");
        assert!(!phase.trim().is_empty());
    }
}
