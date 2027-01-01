import type { PlayerProfile } from "../types/domain";

export const PREMADE_TONE_COUNT = 8;

function normalizedName(value: string) {
  return value.trim().toLocaleLowerCase();
}

function teamPremadeGroups(players: readonly PlayerProfile[]) {
  const names = new Map<string, number[]>();
  players.forEach((player, index) => {
    const name = normalizedName(player.gameName);
    if (!name || name === "未知玩家") return;
    const matches = names.get(name) ?? [];
    matches.push(index);
    names.set(name, matches);
  });

  const links = players.map(() => new Set<number>());
  players.forEach((player, index) => {
    if (!player.isPremade) return;
    for (const teammateName of player.premadeWith) {
      const matches = names.get(normalizedName(teammateName));
      // A name without a unique player match is not strong enough evidence to
      // color multiple cards as one party.
      if (matches?.length !== 1 || matches[0] === index) continue;
      const teammate = matches[0];
      links[index].add(teammate);
      links[teammate].add(index);
    }
  });

  const visited = new Set<number>();
  const groups: number[][] = [];
  links.forEach((neighbors, start) => {
    if (!neighbors.size || visited.has(start)) return;
    const group: number[] = [];
    const queue = [start];
    visited.add(start);
    while (queue.length) {
      const current = queue.shift()!;
      group.push(current);
      for (const neighbor of links[current]) {
        if (visited.has(neighbor)) continue;
        visited.add(neighbor);
        queue.push(neighbor);
      }
    }
    if (group.length > 1) groups.push(group.sort((left, right) => left - right));
  });
  return groups;
}

/**
 * Assigns one visual tone to every confirmed party. Teams are evaluated
 * separately so an identical display name on the other side cannot join two
 * unrelated parties. Tone numbers remain unique within the available palette.
 */
export function assignPremadeTones(teams: readonly (readonly PlayerProfile[])[]) {
  const tones = new Map<PlayerProfile, number>();
  let nextTone = 0;
  for (const players of teams) {
    for (const group of teamPremadeGroups(players)) {
      const tone = nextTone % PREMADE_TONE_COUNT;
      group.forEach((index) => tones.set(players[index], tone));
      nextTone += 1;
    }
  }
  return tones;
}
