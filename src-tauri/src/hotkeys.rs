//! Windows low-level keyboard listener used for game-time shortcuts.
//!
//! `RegisterHotKey` is deliberately not used here.  League and other overlays
//! commonly claim function keys, while a low-level listener can observe the
//! key without taking ownership of it or activating this window.

use crate::config::ShortcutConfig;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, OnceLock, RwLock};

static CAPTURE_ACTIVE: AtomicBool = AtomicBool::new(false);

#[tauri::command]
pub fn set_shortcut_capture(active: bool) {
    CAPTURE_ACTIVE.store(active, Ordering::Release);
}

#[cfg(windows)]
mod windows_listener {
    use super::*;
    use serde::Serialize;
    use std::collections::HashSet;
    use std::sync::mpsc::{self, Sender};
    use std::thread;
    use tauri::{AppHandle, Emitter, Manager};
    use windows_sys::Win32::Foundation::{LPARAM, WPARAM};
    use windows_sys::Win32::UI::Input::KeyboardAndMouse::{
        VK_CONTROL, VK_LCONTROL, VK_LMENU, VK_LSHIFT, VK_LWIN, VK_MENU, VK_RCONTROL, VK_RMENU,
        VK_RSHIFT, VK_RWIN, VK_SHIFT,
    };
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        CallNextHookEx, DispatchMessageW, GetMessageW, HHOOK, KBDLLHOOKSTRUCT, LLKHF_INJECTED, MSG,
        SetWindowsHookExW, TranslateMessage, WH_KEYBOARD_LL, WM_KEYDOWN, WM_KEYUP, WM_SYSKEYDOWN,
        WM_SYSKEYUP,
    };

    #[derive(Clone, Debug)]
    struct Binding {
        id: String,
        key: u32,
        control: bool,
        command_or_control: bool,
        shift: bool,
        alt: bool,
        win: bool,
    }

    static BINDINGS: OnceLock<Arc<RwLock<Vec<Binding>>>> = OnceLock::new();
    static KEY_EVENTS: OnceLock<Sender<String>> = OnceLock::new();
    static PRESSED: OnceLock<std::sync::Mutex<HashSet<u32>>> = OnceLock::new();
    static PENDING: OnceLock<std::sync::Mutex<Vec<String>>> = OnceLock::new();

    #[derive(Clone, Serialize)]
    #[serde(rename_all = "camelCase")]
    struct NativeShortcutSent {
        shortcut_id: String,
        line_count: usize,
    }

    #[derive(Clone, Serialize)]
    #[serde(rename_all = "camelCase")]
    struct NativeShortcutError {
        shortcut_id: String,
        message: String,
    }

    pub fn start(app: AppHandle, shortcuts: &[ShortcutConfig]) {
        let bindings = BINDINGS
            .get_or_init(|| Arc::new(RwLock::new(Vec::new())))
            .clone();
        replace_bindings(&bindings, shortcuts);
        PRESSED.get_or_init(|| std::sync::Mutex::new(HashSet::new()));
        PENDING.get_or_init(|| std::sync::Mutex::new(Vec::new()));

        let (tx, rx) = mpsc::channel::<String>();
        let _ = KEY_EVENTS.set(tx);
        thread::spawn(move || {
            while let Ok(id) = rx.recv() {
                if id == "open-game" {
                    let _ = app.emit("native-shortcut", id);
                    continue;
                }

                let shortcut_app = app.clone();
                tauri::async_runtime::spawn(async move {
                    let state = shortcut_app.state::<crate::state::AppState>();
                    match crate::commands::send_shortcut(id.clone(), state).await {
                        Ok(lines) => {
                            let _ = shortcut_app.emit(
                                "native-shortcut-sent",
                                NativeShortcutSent {
                                    shortcut_id: id,
                                    line_count: lines.len(),
                                },
                            );
                        }
                        Err(message) => {
                            tracing::warn!(shortcut_id = %id, error = %message, "快捷消息发送失败");
                            let _ = shortcut_app.emit(
                                "native-shortcut-error",
                                NativeShortcutError {
                                    shortcut_id: id,
                                    message,
                                },
                            );
                        }
                    }
                });
            }
        });

        thread::Builder::new()
            .name("lol-desktop-keyboard-hook".to_string())
            .spawn(|| unsafe {
                let hook =
                    SetWindowsHookExW(WH_KEYBOARD_LL, Some(keyboard_proc), std::ptr::null_mut(), 0);
                if hook.is_null() {
                    tracing::error!("无法安装 Windows 全局键盘监听");
                    return;
                }
                let mut message = std::mem::zeroed::<MSG>();
                while GetMessageW(&mut message, std::ptr::null_mut(), 0, 0) > 0 {
                    TranslateMessage(&message);
                    DispatchMessageW(&message);
                }
                windows_sys::Win32::UI::WindowsAndMessaging::UnhookWindowsHookEx(hook);
            })
            .ok();
    }

    pub fn update(shortcuts: &[ShortcutConfig]) {
        let bindings = BINDINGS
            .get_or_init(|| Arc::new(RwLock::new(Vec::new())))
            .clone();
        replace_bindings(&bindings, shortcuts);
    }

    fn replace_bindings(target: &Arc<RwLock<Vec<Binding>>>, shortcuts: &[ShortcutConfig]) {
        let next = shortcuts
            .iter()
            .filter(|shortcut| shortcut.enabled)
            .filter_map(|shortcut| parse_binding(shortcut))
            .collect();
        if let Ok(mut current) = target.write() {
            *current = next;
        }
    }

    fn parse_binding(shortcut: &ShortcutConfig) -> Option<Binding> {
        let mut parts = shortcut
            .key
            .split('+')
            .map(|part| part.trim().to_ascii_lowercase())
            .filter(|part| !part.is_empty())
            .collect::<Vec<_>>();
        let key = parts.pop().and_then(|part| virtual_key(&part))?;
        Some(Binding {
            id: shortcut.id.clone(),
            key,
            control: parts
                .iter()
                .any(|part| matches!(part.as_str(), "control" | "ctrl")),
            command_or_control: parts.iter().any(|part| {
                matches!(
                    part.as_str(),
                    "commandorcontrol" | "cmdorctrl" | "command-or-control"
                )
            }),
            shift: parts.iter().any(|part| part == "shift"),
            alt: parts
                .iter()
                .any(|part| matches!(part.as_str(), "alt" | "option")),
            win: parts
                .iter()
                .any(|part| matches!(part.as_str(), "win" | "windows" | "super")),
        })
    }

    fn virtual_key(key: &str) -> Option<u32> {
        if let Some(number) = key
            .strip_prefix('f')
            .and_then(|value| value.parse::<u32>().ok())
            && (1..=24).contains(&number)
        {
            // Windows uses VK_F1 = 0x70, so F<n> is 0x6f + n.
            return Some(0x6f + number);
        }
        if key.len() == 1 {
            let byte = key.as_bytes()[0];
            if byte.is_ascii_uppercase() || byte.is_ascii_lowercase() {
                return Some(byte.to_ascii_uppercase() as u32);
            }
            if byte.is_ascii_digit() {
                return Some(byte as u32);
            }
        }
        match key {
            "space" => Some(0x20),
            "enter" | "return" => Some(0x0d),
            "esc" | "escape" => Some(0x1b),
            "tab" => Some(0x09),
            "backspace" => Some(0x08),
            "oemtilde" | "`" => Some(0xc0),
            "minus" => Some(0xbd),
            "equal" | "=" => Some(0xbb),
            "left" => Some(0x25),
            "up" => Some(0x26),
            "right" => Some(0x27),
            "down" => Some(0x28),
            _ => None,
        }
    }

    fn modifiers(pressed: &HashSet<u32>) -> (bool, bool, bool, bool) {
        (
            [VK_CONTROL, VK_LCONTROL, VK_RCONTROL]
                .iter()
                .any(|key| pressed.contains(&u32::from(*key))),
            [VK_SHIFT, VK_LSHIFT, VK_RSHIFT]
                .iter()
                .any(|key| pressed.contains(&u32::from(*key))),
            [VK_MENU, VK_LMENU, VK_RMENU]
                .iter()
                .any(|key| pressed.contains(&u32::from(*key))),
            [VK_LWIN, VK_RWIN]
                .iter()
                .any(|key| pressed.contains(&u32::from(*key))),
        )
    }

    unsafe extern "system" fn keyboard_proc(code: i32, message: WPARAM, data: LPARAM) -> LPARAM {
        let event = (code >= 0).then(|| unsafe { &*(data as *const KBDLLHOOKSTRUCT) });
        // SendInput events are output, not physical shortcut state. Tracking
        // injected Enter/VK_PACKET events can poison the next shortcut run.
        let injected = event.is_some_and(|event| event.flags & LLKHF_INJECTED != 0);
        if !injected
            && code >= 0
            && (message == WM_KEYDOWN as usize || message == WM_SYSKEYDOWN as usize)
        {
            let key = event.map(|event| event.vkCode).unwrap_or_default();
            let (first_press, modifier_state) = PRESSED
                .get()
                .and_then(|pressed| pressed.lock().ok())
                .map(|mut pressed| {
                    let first_press = pressed.insert(key);
                    (first_press, modifiers(&pressed))
                })
                .unwrap_or((true, (false, false, false, false)));
            if first_press && !CAPTURE_ACTIVE.load(Ordering::Acquire) {
                let (control, shift, alt, win) = modifier_state;
                if let Some(bindings) = BINDINGS.get().and_then(|bindings| bindings.read().ok()) {
                    for binding in bindings.iter().filter(|binding| binding.key == key) {
                        let control_match = if binding.command_or_control {
                            control || win
                        } else {
                            control == binding.control && win == binding.win
                        };
                        if control_match && shift == binding.shift && alt == binding.alt {
                            if let Some(pending) = PENDING.get()
                                && let Ok(mut pending) = pending.lock()
                                && !pending.contains(&binding.id)
                            {
                                pending.push(binding.id.clone());
                            }
                        }
                    }
                }
            }
        } else if !injected
            && code >= 0
            && (message == WM_KEYUP as usize || message == WM_SYSKEYUP as usize)
        {
            let key = event.map(|event| event.vkCode).unwrap_or_default();
            let all_released = PRESSED
                .get()
                .and_then(|pressed| pressed.lock().ok())
                .map(|mut pressed| {
                    pressed.remove(&key);
                    pressed.is_empty()
                })
                .unwrap_or(false);
            if all_released && let Some(pending) = PENDING.get() {
                let pending = pending
                    .lock()
                    .ok()
                    .map(|mut pending| std::mem::take(&mut *pending))
                    .unwrap_or_default();
                if !CAPTURE_ACTIVE.load(Ordering::Acquire)
                    && let Some(sender) = KEY_EVENTS.get()
                {
                    for id in pending {
                        let _ = sender.send(id);
                    }
                }
            }
        }
        unsafe { CallNextHookEx(0 as HHOOK, code, message, data) }
    }

    #[cfg(test)]
    mod tests {
        use super::virtual_key;

        #[test]
        fn function_key_virtual_codes_are_aligned() {
            assert_eq!(virtual_key("f1"), Some(0x70));
            assert_eq!(virtual_key("f9"), Some(0x78));
            assert_eq!(virtual_key("f11"), Some(0x7a));
        }
    }
}

#[cfg(not(windows))]
pub fn start(_app: tauri::AppHandle, _shortcuts: &[ShortcutConfig]) {}

#[cfg(not(windows))]
pub fn update(_shortcuts: &[ShortcutConfig]) {}

#[cfg(windows)]
pub use windows_listener::{start, update};
