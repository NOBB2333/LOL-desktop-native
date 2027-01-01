import { defineStore } from "pinia";
import { computed, ref, toRaw, watch } from "vue";
import { backend, isTauri } from "../services/backend";
import { fixtureBootstrap, fixtureConfig } from "../fixtures/data";
import type { AppBootstrap, AppConfig, ConnectionState, DataMode } from "../types/domain";

export type ConfigSaveState = "idle" | "dirty" | "saving" | "saved" | "error";

export const useAppStore = defineStore("app", () => {
  const bootstrap = ref<AppBootstrap>(structuredClone(fixtureBootstrap));
  const config = ref<AppConfig>(structuredClone(fixtureConfig));
  const initialized = ref(false);
  const busy = ref(false);
  const error = ref<string | null>(null);
  const configSaveState = ref<ConfigSaveState>("idle");
  const configSaveError = ref<string | null>(null);
  const shortcutRegistrationError = ref<string | null>(null);
  const automationStatus = ref<string | null>(null);
  const automationRuntimeError = ref<string | null>(null);
  const lastSavedAt = ref<string | null>(null);
  const sidebarCollapsed = ref(typeof localStorage === "undefined" ? true : localStorage.getItem("lol-desktop-sidebar") !== "expanded");
  let persistChain = Promise.resolve();
  let persistReady = false;
  let persistTimer: ReturnType<typeof setTimeout> | null = null;
  let lastSavedSnapshot = JSON.stringify(config.value);
  let browserShortcutCleanup: (() => void) | null = null;
  let nativeShortcutCleanups: (() => void)[] = [];

  const mode = computed(() => bootstrap.value.dataMode);
  const connection = computed(() => bootstrap.value.dashboard.connection);

  function applyAppearance() {
    document.documentElement.dataset.theme = config.value.appearance.theme;
    document.documentElement.dataset.colorMode = config.value.appearance.colorMode;
    document.documentElement.dataset.compact = String(config.value.appearance.compact);
  }

  watch(config, () => {
    applyAppearance();
    if (!persistReady) return;
    schedulePersist();
  }, { deep: true });

  async function registerAssessmentShortcuts() {
    shortcutRegistrationError.value = null;
    if (!isTauri()) {
      nativeShortcutCleanups.splice(0).forEach((cleanup) => cleanup());
      browserShortcutCleanup?.();
      browserShortcutCleanup = null;
      const handler = (event: KeyboardEvent) => {
        const shortcut = config.value.automation.shortcuts.find((item) => item.enabled && item.key.trim() && matchesShortcut(event, item.key));
        if (!shortcut) return;
        event.preventDefault();
        void dispatchShortcut(shortcut.id);
      };
      window.addEventListener("keydown", handler);
      browserShortcutCleanup = () => window.removeEventListener("keydown", handler);
      return;
    }
    try {
      browserShortcutCleanup?.();
      browserShortcutCleanup = null;
      nativeShortcutCleanups.splice(0).forEach((cleanup) => cleanup());
      const { listen } = await import("@tauri-apps/api/event");
      nativeShortcutCleanups = await Promise.all([
        listen<string>("native-shortcut", (event) => { void dispatchShortcut(event.payload); }),
        listen<{ shortcutId: string; lineCount: number }>("native-shortcut-sent", (event) => {
          error.value = null;
          automationStatus.value = `快捷消息 ${event.payload.shortcutId} 已发送 ${event.payload.lineCount} 条`;
        }),
        listen<{ message: string }>("native-shortcut-error", (event) => {
          error.value = `快捷发送失败：${event.payload.message}`;
        }),
      ]);
    } catch (cause) {
      shortcutRegistrationError.value = `快捷键监听失败：${cause instanceof Error ? cause.message : String(cause)}`;
      error.value = shortcutRegistrationError.value;
    }
  }

  async function dispatchShortcut(shortcutId: string) {
    if (shortcutId === "open-game") {
      await openGameView();
      return;
    }
    try {
      await backend.sendShortcut(shortcutId);
    } catch (cause) {
      error.value = cause instanceof Error ? cause.message : String(cause);
    }
  }

  async function openGameView() {
    if (isTauri()) {
      const { emit } = await import("@tauri-apps/api/event");
      await emit("open-game-view");
      return;
    }
    window.dispatchEvent(new CustomEvent("open-game-view"));
  }

  async function initialize() {
    if (initialized.value) return;
    busy.value = true;
    try {
      const [nextBootstrap, nextConfig] = await Promise.all([backend.bootstrap(), backend.config()]);
      bootstrap.value = nextBootstrap;
      config.value = nextConfig;
      lastSavedSnapshot = JSON.stringify(nextConfig);
      applyAppearance();
      if (isTauri()) {
        const { listen } = await import("@tauri-apps/api/event");
        await Promise.all([
          listen<ConnectionState>("connection-state", (event) => updateConnection(event.payload)),
          listen<{ reason: string }[]>("automation-actions", (event) => {
            automationRuntimeError.value = null;
            automationStatus.value = event.payload.map((action) => action.reason).join("；");
          }),
          listen<string>("automation-error", (event) => {
            automationRuntimeError.value = event.payload;
            error.value = `自动化执行失败：${event.payload}`;
          }),
        ]);
        // 后台轮询的首个事件可能早于前端监听器注册，启动后主动刷新一次补上竞态。
        if (nextBootstrap.dataMode === "live") {
          void backend.refreshConnection()
            .then((connection) => updateConnection(connection))
            .catch((cause) => { error.value = cause instanceof Error ? cause.message : String(cause); });
        }
      }
      await registerAssessmentShortcuts();
      persistReady = true;
      initialized.value = true;
    } catch (cause) {
      error.value = cause instanceof Error ? cause.message : String(cause);
      persistReady = true;
      initialized.value = true;
    } finally {
      busy.value = false;
    }
  }

  async function setMode(mode: DataMode) {
    bootstrap.value.dataMode = await backend.setMode(mode);
    if (mode === "live") updateConnection(await backend.refreshConnection());
  }

  function updateConnection(connection: ConnectionState) {
    bootstrap.value.dashboard.connection = connection;
  }

  function toggleSidebar() {
    sidebarCollapsed.value = !sidebarCollapsed.value;
    if (typeof localStorage !== "undefined") localStorage.setItem("lol-desktop-sidebar", sidebarCollapsed.value ? "collapsed" : "expanded");
  }

  function dismissError() {
    error.value = null;
  }

  async function persistConfig() {
    const snapshot = structuredClone(toRaw(config.value));
    const serialized = JSON.stringify(snapshot);
    if (serialized === lastSavedSnapshot) {
      configSaveState.value = "saved";
      return snapshot;
    }
    configSaveState.value = "saving";
    configSaveError.value = null;
    persistChain = persistChain.catch(() => undefined).then(async () => {
      await backend.saveConfig(snapshot);
    });
    try {
      await persistChain;
      lastSavedSnapshot = serialized;
      configSaveState.value = "saved";
      lastSavedAt.value = new Date().toISOString();
      applyAppearance();
      await registerAssessmentShortcuts();
      return snapshot;
    } catch (cause) {
      configSaveState.value = "error";
      configSaveError.value = cause instanceof Error ? cause.message : String(cause);
      throw cause;
    }
  }

  function schedulePersist() {
    configSaveState.value = "dirty";
    if (persistTimer) clearTimeout(persistTimer);
    persistTimer = setTimeout(() => {
      persistTimer = null;
      void persistConfig().catch(() => undefined);
    }, 300);
  }

  async function retryConfigSave() {
    if (persistTimer) {
      clearTimeout(persistTimer);
      persistTimer = null;
    }
    return persistConfig();
  }

  return {
    bootstrap, config, initialized, busy, error, mode, connection, sidebarCollapsed,
    configSaveState, configSaveError, shortcutRegistrationError, automationStatus, automationRuntimeError, lastSavedAt,
    initialize, setMode, updateConnection, toggleSidebar, dismissError, persistConfig, retryConfigSave, applyAppearance,
  };
});

function matchesShortcut(event: KeyboardEvent, shortcutKey: string) {
  const parts = shortcutKey.split("+").map((part) => part.trim().toLowerCase()).filter(Boolean);
  const key = parts.pop();
  if (!key) return false;
  const commandOrControl = parts.includes("commandorcontrol") || parts.includes("cmdorctrl");
  if (commandOrControl && !(event.metaKey || event.ctrlKey)) return false;
  if (parts.includes("control") && !event.ctrlKey) return false;
  if (parts.includes("command") && !event.metaKey) return false;
  if (parts.includes("shift") && !event.shiftKey) return false;
  if (parts.includes("alt") && !event.altKey) return false;
  if (!parts.includes("shift") && event.shiftKey) return false;
  if (!parts.includes("alt") && event.altKey) return false;
  const expected = key.startsWith("f") && key.length > 1 ? key : key;
  return event.key.toLowerCase() === expected || event.code.toLowerCase() === `key${expected}`;
}
