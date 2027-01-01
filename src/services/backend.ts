import { invoke } from "@tauri-apps/api/core";
import type {
  AppBootstrap,
  AppConfig,
  AssetPayload,
  ChampionOverview,
  DataMode,
  EncounterRecord,
  FinalBpRecord,
  LiveLobby,
  MatchSummary,
  PlayerProfile,
  ShortcutValidation,
} from "../types/domain";
import {
  fixtureBootstrap,
  fixtureBpHistory,
  fixtureChampions,
  fixtureConfig,
  fixtureEncounters,
  fixtureLobby,
  fixtureMatches,
} from "../fixtures/data";
import { visibleMatches } from "../utils/matchFilters";
import { roleName } from "../utils/format";

declare global {
  interface Window {
    __TAURI_INTERNALS__?: unknown;
  }
}

let browserMode: DataMode = "fixture";
let browserConfig = structuredClone(fixtureConfig);
const assetRequests = new Map<string, Promise<AssetPayload>>();
const storedBrowserConfig = typeof localStorage === "undefined" ? null : localStorage.getItem("lol-desktop-config");
if (storedBrowserConfig) {
  try { browserConfig = JSON.parse(storedBrowserConfig) as AppConfig; } catch { localStorage.removeItem("lol-desktop-config"); }
}

export const isTauri = () => typeof window !== "undefined" && Boolean(window.__TAURI_INTERNALS__);

async function command<T>(name: string, args?: Record<string, unknown>): Promise<T> {
  if (!isTauri()) throw new Error("browser-preview");
  return invoke<T>(name, args);
}

export const backend = {
  async bootstrap(): Promise<AppBootstrap> {
    if (!isTauri()) return { ...structuredClone(fixtureBootstrap), dataMode: browserMode };
    return command("get_bootstrap");
  },
  async config(): Promise<AppConfig> {
    if (!isTauri()) return structuredClone(browserConfig);
    return command("get_config");
  },
  async saveConfig(value: AppConfig): Promise<AppConfig> {
    if (!isTauri()) {
      browserConfig = structuredClone(value);
      localStorage.setItem("lol-desktop-config", JSON.stringify(browserConfig));
      return structuredClone(value);
    }
    return command("save_config", { value });
  },
  async setMode(mode: DataMode): Promise<DataMode> {
    browserMode = mode;
    if (!isTauri()) return mode;
    return command("set_data_mode", { mode });
  },
  async refreshConnection() {
    if (!isTauri()) return structuredClone(fixtureBootstrap.dashboard.connection);
    return command<AppBootstrap["dashboard"]["connection"]>("refresh_connection");
  },
  async lobby(): Promise<LiveLobby> {
    if (!isTauri()) {
      const lobby = structuredClone(fixtureLobby);
      lobby.isFixture = browserMode !== "live";
      lobby.phase = browserMode === "replay" ? "Replay" : "ChampSelect";
      return lobby;
    }
    return command("get_live_lobby");
  },
  async lobbyRoster(): Promise<LiveLobby> {
    if (!isTauri()) {
      const lobby = structuredClone(fixtureLobby);
      lobby.isFixture = browserMode !== "live";
      lobby.phase = browserMode === "replay" ? "Replay" : "ChampSelect";
      return lobby;
    }
    return command("get_live_roster");
  },
  async matches(summonerName?: string, page = 0, pageSize = 10): Promise<MatchSummary[]> {
    if (!isTauri()) {
      const source = visibleMatches(fixtureMatches, browserConfig.providers.hideUnfinishedMatches);
      const start = page * pageSize;
      return structuredClone(source.slice(start, start + pageSize));
    }
    return command("get_match_history", { summonerName: summonerName?.trim() || null, page, pageSize });
  },
  async champions(): Promise<ChampionOverview[]> {
    if (!isTauri()) return structuredClone(fixtureChampions);
    return command("get_champions");
  },
  async asset(kind: "champion" | "item" | "spell" | "perk" | "profile", id: number): Promise<AssetPayload> {
    if (!isTauri()) throw new Error("浏览器 Fixture 使用静态资源");
    const key = `${kind}:${id}`;
    const cached = assetRequests.get(key);
    if (cached) return cached;
    const request = command<AssetPayload>("get_asset", { kind, id }).catch((cause) => {
      assetRequests.delete(key);
      throw cause;
    });
    assetRequests.set(key, request);
    return request;
  },
  async encounters(): Promise<EncounterRecord[]> {
    if (!isTauri()) return structuredClone(fixtureEncounters);
    return command("get_encounters");
  },
  async bpHistory(): Promise<FinalBpRecord[]> {
    if (!isTauri()) return structuredClone(fixtureBpHistory);
    return command("get_bp_history");
  },
  async saveMatchExport(gameId: number, format: "csv" | "json", content: string): Promise<string> {
    if (!isTauri()) return "";
    return command("save_match_export", { gameId, format, content });
  },
  async sendShortcut(shortcutId: string): Promise<string[]> {
    if (!isTauri()) {
      const shortcut = browserConfig.automation.shortcuts.find((item) => item.id === shortcutId);
      if (!shortcut) throw new Error("快捷消息不存在");
      const allPlayers = [...fixtureLobby.ally, ...fixtureLobby.enemy];
      if (shortcut.target === "premade") {
        return [
          `敌方开黑：${browserPremadeGroups(fixtureLobby.enemy)}`,
          `我方开黑：${browserPremadeGroups(fixtureLobby.ally)}`,
        ];
      }
      const players = shortcut.target === "ally" ? fixtureLobby.ally : shortcut.target === "enemy" ? fixtureLobby.enemy : shortcut.target === "lobby" ? allPlayers : [fixtureLobby.ally[0]];
      return players.map((player) => renderBrowserTemplate(shortcut.template, player, fixtureLobby.ally.some((item) => item.puuid === player.puuid) ? "我方" : "敌方"));
    }
    return command("send_shortcut", { shortcutId });
  },
  async setShortcutCapture(active: boolean): Promise<void> {
    if (!isTauri()) return;
    return command("set_shortcut_capture", { active });
  },
  async sendAssessments(kind: "ally" | "enemy" | "premade"): Promise<string[]> {
    const shortcut = browserConfig.automation.shortcuts.find((item) => item.target === kind);
    return this.sendShortcut(shortcut?.id ?? kind);
  },
  async previewShortcut(shortcutId: string): Promise<string[]> {
    if (!isTauri()) return this.sendShortcut(shortcutId);
    return command("preview_shortcut", { shortcutId });
  },
  async previewAssessments(kind: "ally" | "enemy" | "premade" = "ally"): Promise<string[]> {
    const shortcut = browserConfig.automation.shortcuts.find((item) => item.target === kind);
    return this.previewShortcut(shortcut?.id ?? kind);
  },
  async runAutomation(): Promise<{ actionType: string; actionId: number; championId: number; executed: boolean; reason: string }[]> {
    if (!isTauri()) return [];
    return command("run_automation");
  },
  async validateShortcutTemplate(template: string): Promise<ShortcutValidation> {
    if (!isTauri()) return validateBrowserTemplate(template);
    return command("validate_shortcut_template", { template });
  },
  async checkUpdate(): Promise<string> {
    if (!isTauri()) return "浏览器预览不检查更新";
    const { check } = await import("@tauri-apps/plugin-updater");
    const update = await check();
    return update ? `发现新版本 ${update.version}` : "当前已是最新版本";
  },
};

const templateFields = ["name", "tag", "position", "rank", "lp", "score", "recent_wins", "recent_losses", "recent_win_rate", "recent_games", "streak", "kda", "current_champion", "champion_games", "champion_win_rate", "top_champions", "premade", "risk", "team"] as const;

function validateBrowserTemplate(template: string): ShortcutValidation {
  const errors: string[] = [];
  if (!template.trim()) errors.push("模板不能为空");
  const opened = (template.match(/\{/g) ?? []).length;
  const closed = (template.match(/\}/g) ?? []).length;
  if (opened !== closed) errors.push("占位符括号没有闭合");
  for (const field of template.matchAll(/\{([^{}]+)\}/g)) {
    if (!templateFields.includes(field[1] as typeof templateFields[number])) errors.push(`未知占位符：{${field[1]}}`);
  }
  return { valid: errors.length === 0, errors, preview: errors.length ? "" : renderBrowserTemplate(template, fixtureLobby.ally[0], "我方") };
}

function renderBrowserTemplate(template: string, player: typeof fixtureLobby.ally[number], team: string): string {
  const completed = player.recentMatches.filter((match) => match.durationMinutes > 0);
  const wins = completed.filter((match) => match.win).length;
  const losses = completed.length - wins;
  const averageKda = completed.length ? completed.reduce((sum, match) => sum + (match.kills + match.assists) / Math.max(1, match.deaths), 0) / completed.length : 0;
  const currentChampion = player.championId > 0 && player.championName !== "等待选择" ? player.championName : "未选择";
  const recentGameCount = Math.min(10, Math.max(1, browserConfig.automation.shortcutRecentGameCount ?? 5));
  const recentGames = completed.slice(0, recentGameCount).map((match) => `${match.win ? "胜" : "负"} ${match.championName} ${match.kills}/${match.deaths}/${match.assists}`).join("；");
  const values: Record<string, string> = {
    name: player.gameName, tag: player.tagLine, position: roleName(player.assignedPosition),
    rank: `${player.rankTier} ${player.rankDivision}`.trim(), lp: String(player.leaguePoints), score: player.score.total.toFixed(0),
    recent_wins: String(wins), recent_losses: String(losses), recent_win_rate: `${Math.round(wins / Math.max(1, wins + losses) * 100)}%`,
    recent_games: recentGames ? `近${recentGameCount}场：${recentGames}` : "暂无近期对局",
    streak: player.tags.find((item) => item.key === "hot" || item.key === "slump")?.label ?? "状态稳定", kda: averageKda.toFixed(2),
    current_champion: currentChampion, champion_games: String(player.currentChampionGames), champion_win_rate: `${Math.round(player.currentChampionWinRate * 100)}%`,
    top_champions: player.topChampions.map((item) => `${item.championName} ${Math.round(item.winRate * 100)}%`).join("、"),
    premade: player.premadeWith.join("、") || "无", risk: player.tags.map((item) => item.label).join("、"), team,
  };
  return template.replace(/\{([^{}]+)\}/g, (_, key: string) => values[key] ?? `{${key}}`);
}

function browserPremadeGroups(players: PlayerProfile[]): string {
  const groups = new Map<string, string[]>();
  for (const player of players.filter((item) => item.isPremade)) {
    const names = [...player.premadeWith, player.gameName].sort((left, right) => left.localeCompare(right, "zh-CN"));
    if (names.length > 1) groups.set(names.join("\u001f"), names);
  }
  return groups.size ? [...groups.values()].map((names) => `[${names.join("、")}]`).join("；") : "[]";
}
