import { beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { fixtureConfig } from "../fixtures/data";

let backend: typeof import("./backend")["backend"];

beforeAll(async () => {
  const values = new Map<string, string>();
  vi.stubGlobal("localStorage", {
    getItem: (key: string) => values.get(key) ?? null,
    setItem: (key: string, value: string) => values.set(key, value),
    removeItem: (key: string) => values.delete(key),
    clear: () => values.clear(),
  });
  ({ backend } = await import("./backend"));
});

describe("browser shortcut preview", () => {
  beforeEach(async () => {
    localStorage.clear();
    await backend.saveConfig(structuredClone(fixtureConfig));
  });

  it("renders the configured number of recent games", async () => {
    const config = structuredClone(fixtureConfig);
    config.automation.shortcutRecentGameCount = 3;
    const enemy = config.automation.shortcuts.find((shortcut) => shortcut.id === "enemy");
    if (!enemy) throw new Error("enemy shortcut fixture missing");
    enemy.template = "{name} {recent_games}";
    await backend.saveConfig(config);

    const lines = await backend.previewShortcut("enemy");

    expect(lines).toHaveLength(5);
    expect(lines[0]).toContain("近3场：");
    expect(lines[0].match(/；/g)).toHaveLength(2);
  });

  it("matches the two-line Rust premade summary", async () => {
    const lines = await backend.previewShortcut("premade");

    expect(lines).toHaveLength(2);
    expect(lines[0]).toMatch(/^敌方开黑：/);
    expect(lines[1]).toMatch(/^我方开黑：/);
    expect(lines.join("\n")).toContain("河道观察者");
  });
});
