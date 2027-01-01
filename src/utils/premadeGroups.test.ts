import { describe, expect, it } from "vitest";
import { fixtureLobby } from "../fixtures/data";
import type { PlayerProfile } from "../types/domain";
import { assignPremadeTones } from "./premadeGroups";

function player(name: string, premadeWith: string[] = [], isPremade = premadeWith.length > 0): PlayerProfile {
  return {
    ...structuredClone(fixtureLobby.ally[0]),
    puuid: `puuid-${name}`,
    gameName: name,
    isPremade,
    premadeWith,
  };
}

describe("premade card tones", () => {
  it("assigns one tone to every member of a party and a different tone to another party", () => {
    const first = player("甲", ["乙"]);
    const second = player("乙", ["甲"]);
    const third = player("丙", ["丁"]);
    const fourth = player("丁", ["丙"]);
    const tones = assignPremadeTones([[first, second], [third, fourth]]);

    expect(tones.get(first)).toBe(tones.get(second));
    expect(tones.get(third)).toBe(tones.get(fourth));
    expect(tones.get(first)).not.toBe(tones.get(third));
  });

  it("does not color a solo player or an unconfirmed one-person marker", () => {
    const solo = player("单排");
    const unconfirmed = player("未知队友", [], true);
    const tones = assignPremadeTones([[solo, unconfirmed]]);

    expect(tones.has(solo)).toBe(false);
    expect(tones.has(unconfirmed)).toBe(false);
  });

  it("recovers a party when only one member carries the teammate list", () => {
    const first = player("甲", ["乙"]);
    const second = player("乙", [], true);
    const tones = assignPremadeTones([[first, second]]);

    expect(tones.get(first)).toBe(tones.get(second));
  });

  it("keeps equal names on opposing teams in separate groups", () => {
    const allyFirst = player("同名", ["我方队友"]);
    const allySecond = player("我方队友", ["同名"]);
    const enemyFirst = player("同名", ["敌方队友"]);
    const enemySecond = player("敌方队友", ["同名"]);
    const tones = assignPremadeTones([[allyFirst, allySecond], [enemyFirst, enemySecond]]);

    expect(tones.get(allyFirst)).toBe(tones.get(allySecond));
    expect(tones.get(enemyFirst)).toBe(tones.get(enemySecond));
    expect(tones.get(allyFirst)).not.toBe(tones.get(enemyFirst));
  });
});
