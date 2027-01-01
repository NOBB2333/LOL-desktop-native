#[cfg(windows)]
use anyhow::Context;

/// Send one or more lines through League's in-game chat.
///
/// The game has no LCU endpoint for this chat. On Windows, input is injected
/// only while the League game process owns the foreground window.
pub async fn send_in_game_chat(lines: &[String], interval_ms: u64) -> anyhow::Result<()> {
    let lines = lines
        .iter()
        .filter(|line| !line.trim().is_empty())
        .cloned()
        .collect::<Vec<_>>();
    if lines.is_empty() {
        anyhow::bail!("当前对局没有可发送的快捷消息");
    }

    #[cfg(windows)]
    {
        tokio::task::spawn_blocking(move || windows::send_chat(&lines, interval_ms))
            .await
            .context("键盘模拟任务失败")??;
        Ok(())
    }

    #[cfg(not(windows))]
    {
        let _ = lines;
        anyhow::bail!("游戏内快捷消息需要 Windows 键盘模拟；macOS 请在英雄选择阶段发送");
    }
}

#[cfg(windows)]
mod windows {
    use std::path::Path;
    use std::sync::Mutex;
    use std::thread;
    use std::time::Duration;

    use anyhow::Context;
    use windows_sys::Win32::Foundation::CloseHandle;
    use windows_sys::Win32::Security::{
        GetTokenInformation, TOKEN_ELEVATION, TOKEN_QUERY, TokenElevation,
    };
    use windows_sys::Win32::System::Threading::{
        GetCurrentProcess, OpenProcess, OpenProcessToken, PROCESS_QUERY_LIMITED_INFORMATION,
        QueryFullProcessImageNameW,
    };
    use windows_sys::Win32::UI::Input::KeyboardAndMouse::{
        INPUT, INPUT_0, INPUT_KEYBOARD, KEYBDINPUT, KEYEVENTF_KEYUP, KEYEVENTF_UNICODE,
        MAPVK_VK_TO_VSC, MapVirtualKeyW, SendInput,
    };
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        GetForegroundWindow, GetWindowThreadProcessId,
    };

    const LEAGUE_GAME_PROCESS_NAME: &str = "League of Legends.exe";
    const VK_RETURN: u16 = 0x0d;
    const KEY_HOLD_DELAY: Duration = Duration::from_millis(20);
    const CHAT_OPEN_DELAY: Duration = Duration::from_millis(100);
    const TEXT_CHUNK_UTF16_UNITS: usize = 8;
    const TEXT_CHUNK_DELAY: Duration = Duration::from_millis(3);
    const TEXT_SETTLE_DELAY: Duration = Duration::from_millis(80);
    const FINAL_SUBMIT_SETTLE_DELAY: Duration = Duration::from_millis(150);
    const MIN_MESSAGE_INTERVAL_MS: u64 = 250;
    static SEND_LOCK: Mutex<()> = Mutex::new(());

    pub(super) fn send_chat(lines: &[String], interval_ms: u64) -> anyhow::Result<()> {
        let _send_guard = SEND_LOCK
            .try_lock()
            .map_err(|_| anyhow::anyhow!("已有一组游戏内快捷消息正在发送，请稍后重试"))?;
        ensure_process_is_elevated()?;
        let between_messages_delay = configured_message_interval(interval_ms);

        let last_index = lines.len().saturating_sub(1);
        for (index, line) in lines.iter().enumerate() {
            ensure_league_game_is_foreground()?;
            press_virtual_key(VK_RETURN)?;

            let line_result = (|| -> anyhow::Result<()> {
                // League processes injected input on its render/message loop. A
                // short settle period prevents the next batch from arriving
                // before the chat box has actually opened.
                thread::sleep(CHAT_OPEN_DELAY);
                ensure_league_game_is_foreground()?;
                send_unicode_text(line)?;
                thread::sleep(TEXT_SETTLE_DELAY);
                ensure_league_game_is_foreground()?;
                press_virtual_key(VK_RETURN)
            })();
            if let Err(error) = line_result {
                // The opening Enter succeeded, so try one final close/send
                // press before returning any later error.
                let _ = press_virtual_key(VK_RETURN);
                return Err(error);
            }

            if index != last_index {
                thread::sleep(between_messages_delay);
            } else {
                // Keep the worker alive briefly so the final Enter is consumed
                // before another shortcut is allowed to start.
                thread::sleep(FINAL_SUBMIT_SETTLE_DELAY);
            }
        }
        Ok(())
    }

    fn configured_message_interval(interval_ms: u64) -> Duration {
        Duration::from_millis(interval_ms.clamp(MIN_MESSAGE_INTERVAL_MS, 5_000))
    }

    fn ensure_process_is_elevated() -> anyhow::Result<()> {
        if current_process_is_elevated()? {
            return Ok(());
        }
        anyhow::bail!(
            "游戏内快捷发送需要管理员权限；release 请确认启动时的 UAC，dev 请从管理员 PowerShell 运行 pnpm tauri:dev"
        );
    }

    fn current_process_is_elevated() -> anyhow::Result<bool> {
        let mut token = std::ptr::null_mut();
        let opened = unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) };
        if opened == 0 {
            return Err(std::io::Error::last_os_error()).context("无法读取当前程序权限状态");
        }

        let mut elevation = TOKEN_ELEVATION::default();
        let mut returned_length = 0;
        let queried = unsafe {
            GetTokenInformation(
                token,
                TokenElevation,
                (&mut elevation as *mut TOKEN_ELEVATION).cast(),
                std::mem::size_of::<TOKEN_ELEVATION>() as u32,
                &mut returned_length,
            )
        };
        unsafe { CloseHandle(token) };

        if queried == 0 {
            return Err(std::io::Error::last_os_error()).context("无法读取当前程序权限级别");
        }
        Ok(elevation.TokenIsElevated != 0)
    }

    fn ensure_league_game_is_foreground() -> anyhow::Result<()> {
        let process_path = foreground_process_path()?;
        let process_name = process_path
            .file_name()
            .and_then(|name| name.to_str())
            .unwrap_or("未知进程");

        if !is_league_game_path(&process_path) {
            anyhow::bail!(
                "英雄联盟游戏窗口不在前台（当前前台进程：{process_name}）；请切回游戏后使用快捷键发送"
            );
        }
        Ok(())
    }

    fn foreground_process_path() -> anyhow::Result<std::path::PathBuf> {
        let window = unsafe { GetForegroundWindow() };
        if window.is_null() {
            anyhow::bail!("Windows 当前没有前台窗口");
        }

        let mut process_id = 0;
        unsafe { GetWindowThreadProcessId(window, &mut process_id) };
        if process_id == 0 {
            anyhow::bail!("无法识别当前前台窗口所属进程");
        }

        let process =
            unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false.into(), process_id) };
        if process.is_null() {
            return Err(std::io::Error::last_os_error())
                .context("无法读取当前前台进程；请确认本应用与英雄联盟权限级别一致");
        }

        let mut buffer = vec![0u16; 32_768];
        let mut length = buffer.len() as u32;
        let queried =
            unsafe { QueryFullProcessImageNameW(process, 0, buffer.as_mut_ptr(), &mut length) };
        unsafe { CloseHandle(process) };

        if queried == 0 {
            return Err(std::io::Error::last_os_error()).context("无法读取当前前台进程路径");
        }

        buffer.truncate(length as usize);
        Ok(std::path::PathBuf::from(String::from_utf16_lossy(&buffer)))
    }

    fn is_league_game_path(path: &Path) -> bool {
        path.file_name()
            .and_then(|name| name.to_str())
            .is_some_and(|name| name.eq_ignore_ascii_case(LEAGUE_GAME_PROCESS_NAME))
    }

    fn press_virtual_key(key: u16) -> anyhow::Result<()> {
        send_inputs(&[virtual_key_input(key, false)])?;
        thread::sleep(KEY_HOLD_DELAY);
        send_inputs(&[virtual_key_input(key, true)])?;
        Ok(())
    }

    fn virtual_key_input(key: u16, key_up: bool) -> INPUT {
        let scan_code = unsafe { MapVirtualKeyW(key as u32, MAPVK_VK_TO_VSC) } as u16;
        keyboard_input(key, scan_code, if key_up { KEYEVENTF_KEYUP } else { 0 })
    }

    fn send_unicode_text(text: &str) -> anyhow::Result<()> {
        let chunks = unicode_input_chunks(text);
        let last_index = chunks.len().saturating_sub(1);
        for (index, inputs) in chunks.iter().enumerate() {
            send_inputs(inputs)?;
            if index != last_index {
                // Give League's render loop time to consume generated text
                // before more keyboard events and the final Enter arrive.
                thread::sleep(TEXT_CHUNK_DELAY);
            }
        }
        Ok(())
    }

    #[cfg(test)]
    fn unicode_inputs(text: &str) -> Vec<INPUT> {
        text.encode_utf16()
            .flat_map(unicode_inputs_for_unit)
            .collect()
    }

    fn unicode_input_chunks(text: &str) -> Vec<Vec<INPUT>> {
        text.encode_utf16()
            .collect::<Vec<_>>()
            .chunks(TEXT_CHUNK_UTF16_UNITS)
            .map(|chunk| {
                chunk
                    .iter()
                    .copied()
                    .flat_map(unicode_inputs_for_unit)
                    .collect()
            })
            .collect()
    }

    fn unicode_inputs_for_unit(code_unit: u16) -> [INPUT; 2] {
        [
            keyboard_input(0, code_unit, KEYEVENTF_UNICODE),
            keyboard_input(0, code_unit, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP),
        ]
    }

    fn keyboard_input(virtual_key: u16, scan_code: u16, flags: u32) -> INPUT {
        INPUT {
            r#type: INPUT_KEYBOARD,
            Anonymous: INPUT_0 {
                ki: KEYBDINPUT {
                    wVk: virtual_key,
                    wScan: scan_code,
                    dwFlags: flags,
                    time: 0,
                    dwExtraInfo: 0,
                },
            },
        }
    }

    fn send_inputs(inputs: &[INPUT]) -> anyhow::Result<()> {
        if inputs.is_empty() {
            return Ok(());
        }

        let sent = unsafe {
            SendInput(
                inputs.len() as u32,
                inputs.as_ptr(),
                std::mem::size_of::<INPUT>() as i32,
            )
        };
        if sent != inputs.len() as u32 {
            let error = std::io::Error::last_os_error();
            anyhow::bail!(
                "Windows 键盘模拟只发送了 {sent}/{} 个输入事件（{error}）；请确认本应用与英雄联盟均以管理员权限运行",
                inputs.len()
            );
        }
        Ok(())
    }

    #[cfg(test)]
    mod tests {
        use super::*;

        #[test]
        fn recognizes_only_the_league_game_executable() {
            assert!(is_league_game_path(Path::new(
                r"C:\Riot Games\League of Legends\Game\League of Legends.exe"
            )));
            assert!(is_league_game_path(Path::new(
                r"C:\Riot Games\League of Legends\Game\LEAGUE OF LEGENDS.EXE"
            )));
            assert!(!is_league_game_path(Path::new(
                r"C:\Riot Games\League of Legends\LeagueClientUx.exe"
            )));
        }

        #[test]
        fn unicode_input_contains_a_down_and_up_event_per_utf16_unit() {
            let inputs = unicode_inputs("A中😀");
            let units = "A中😀".encode_utf16().collect::<Vec<_>>();
            assert_eq!(inputs.len(), units.len() * 2);

            for (pair, code_unit) in inputs.chunks_exact(2).zip(units) {
                let down = unsafe { pair[0].Anonymous.ki };
                let up = unsafe { pair[1].Anonymous.ki };
                assert_eq!(down.wVk, 0);
                assert_eq!(down.wScan, code_unit);
                assert_eq!(down.dwFlags, KEYEVENTF_UNICODE);
                assert_eq!(up.wVk, 0);
                assert_eq!(up.wScan, code_unit);
                assert_eq!(up.dwFlags, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP);
            }
        }

        #[test]
        fn long_unicode_text_is_injected_in_complete_key_pairs() {
            let chunks = unicode_input_chunks("12345678中文ABC");
            assert_eq!(chunks.len(), 2);
            assert_eq!(chunks[0].len(), TEXT_CHUNK_UTF16_UNITS * 2);
            assert!(chunks.iter().all(|chunk| chunk.len() % 2 == 0));
        }

        #[test]
        fn enter_uses_a_real_virtual_key_and_scan_code() {
            let down = virtual_key_input(VK_RETURN, false);
            let up = virtual_key_input(VK_RETURN, true);
            let down = unsafe { down.Anonymous.ki };
            let up = unsafe { up.Anonymous.ki };

            assert_eq!(down.wVk, VK_RETURN);
            assert_ne!(down.wScan, 0);
            assert_eq!(down.dwFlags, 0);
            assert_eq!(up.wVk, VK_RETURN);
            assert_eq!(up.wScan, down.wScan);
            assert_eq!(up.dwFlags, KEYEVENTF_KEYUP);
        }

        #[test]
        fn message_interval_never_races_the_chat_open_close_animation() {
            assert_eq!(
                configured_message_interval(20),
                Duration::from_millis(MIN_MESSAGE_INTERVAL_MS)
            );
            assert_eq!(
                configured_message_interval(1_000),
                Duration::from_millis(1_000)
            );
            assert_eq!(
                configured_message_interval(9_000),
                Duration::from_millis(5_000)
            );
        }

        #[test]
        fn can_read_the_current_process_elevation_state() {
            current_process_is_elevated().expect("current process elevation state");
        }
    }
}
