# LolDesktop — AI Agent Coding Rules (`AGENTS.md`)

> Workspace: **LolDesktop (桌上英雄联盟 · AwAUI)** (`.NET 11` / `C# 15` / `AwAUI 0.3.32` + `AwA.Arc 0.3.11`)
> Rewritten from `LOL-desktop-native` (Zig + Vue 3), following the exact project layout and coding standards of `OpenCap` (`meeting_summary`).
> Official AwAUI Docs: `https://awaui.com/llms.txt` · Rules: `https://awaui.com/llms/rules.txt`
> Official AwA.Arc Docs: `https://awaui.com/arc/llms.txt` · Rules: `https://awaui.com/arc/packs/rules.txt`

---

## 1. Workspace Skills (Load On Demand)

Before editing UI, CSS, `.awaui` markup, AwA.Arc components, or C# 15 code, activate the matching skill under `.agents/skills/`:

| Skill | Path | When to use |
| :--- | :--- | :--- |
| **`awaui-debug`** | `.agents/skills/awaui-debug/SKILL.md` | Live UI snapshot, inspect, hot-reload verification, metrics, a11y, screenshots (`awaui dev` / `awaui debug`) |
| **`awaui-authoring`** | `.agents/skills/awaui-authoring/SKILL.md` | Writing `.awaui` SFC or pure C# UI, Tailwind v4 CSS, `Platform` APIs |
| **`awa-arc`** | `.agents/skills/awa-arc/SKILL.md` | Using `AwAUI.Arc.*` (`AwA.Arc`) components, OKLCH design tokens, `ArcTheme`, Motion |
| **`csharp-15`** | `.agents/skills/csharp-15/SKILL.md` | `.NET 11` / `C# 15` syntax (`union`, `closed class`, `with(...)` collection args, extension indexers) |

---

## 2. AwAUI & AwA.Arc Non-Negotiable Rules

1. **7 intrinsics only**: `div`, `text`, `span`, `img`, `input`, `textarea`, `svg` (`<path>` inside `<svg>` only). Never emit HTML tags.
2. **`class` vs `Class`**: lowercase `class` on intrinsics, PascalCase `Class` on components.
3. **Icons**: `<Icon Document="@LucideIcons.Plus" Size="16px" />` or `<Icon Document="@ArcIcons.X" Size="16px" />` (never `<LucideIcon>`).
4. **Loop identity & virtualization**: Always put `@key` / `Key` on loop items; use `ItemsRepeater` for long lists.
5. **Prevent tag collisions**: `<AwAUIMarkupBuiltInNamespaces>none</AwAUIMarkupBuiltInNamespaces>` is enabled in `LolDesktop.App.csproj` so `<Button>`/`<Select>`/`<Tabs>`/`<Switch>` resolve to `AwA.Arc`.
6. **NativeAOT / Trim-safe & `partial` C# Components**: Every custom C# `Component` subclass with public properties MUST be declared `partial`. Use `System.Text.Json` source generation in `Core`/`Lcu`/`Services`.
7. **Semantic OKLCH tokens only**: Dark mode root selector is `[data-arc-theme="dark"]`. Do not scatter hard-coded hex colors.
8. **Zero disk/IO/network inside `Build()`**: Cache results in reactive `State<T>` and refresh asynchronously.
9. **High-performance isolated leaves**: Keep minimap/charts/timers in dedicated `DrawingSurface` / `Text.Bind` leaf components.

---

## 3. Domain Invariants (Inherited from `LOL-desktop-native`)

1. **Read-only official APIs only**: Never read game memory, inject, or modify client files.
2. **`side` (relative) vs `team` (absolute 100/200)**: Always pair timeline seats using absolute `team` first; fall back to `side` only for legacy caches lacking `team`.
3. **Missing team data → `null` (`—`)**: Never fake 100% kill participation or 0 when `participants.Count < 2`.
4. **Timeline cache key prefix `v2:`**: Bump prefix whenever serialized timeline JSON shape changes.
5. **Honest frame-damage degradation**: Use `FramesHaveDamage(frames)` before showing per-fight damage bars.
6. **Minimap positions**: Smooth eased interpolation (`easedFraction`), never interpolate toward `(0,0)`, freeze dead players at `lastKnownPositionBefore` when local recording is available.
7. **Room roster is authoritative**: Never merge a previous 10-player match cache into a Lobby/Matchmaking room snapshot.
8. **Local game recording**: Default OFF; obtain `gameId` from `/lol-gameflow/v1/session` (never `allgamedata.gameData`); `retentionDays == 0` means keep forever (never default missing field to 0); never prune when clock is unreliable (`now <= 0`).
9. **Recording player matching**: Match Live Client Data players by `rid` (`name#tag`), name-only fallback, then `team + championId` with a `claimed` set — never by `puuid` (empty on real `allPlayers`).
10. **Champion abilities**: Preserve exact LCU `spellKey` slot and decimal cooldowns without padding zeros; reset active tab to `q` when changing champion.
11. **Asset caching**: Cache `"lcu"` DTOs only (24 MB FIFO budget); never cache CommunityDragon URL fallbacks as permanently resolved.

---

## 4. Verification Loop

```sh
awaui check src/LolDesktop.App
dotnet build LolDesktop.slnx
dotnet test tests/LolDesktop.Tests/LolDesktop.Tests.csproj
```
