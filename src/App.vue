<script setup lang="ts">
import { darkTheme, dateZhCN, NConfigProvider, NMessageProvider, zhCN } from "naive-ui";
import { BarChart3, BookOpen, Bot, ChevronRight, CircleHelp, Clock3, History, Home, Moon, PanelLeftClose, PanelLeftOpen, Settings, Swords, Sun, Wifi, WifiOff, X } from "@lucide/vue";
import { computed, onBeforeUnmount, onMounted, ref, watch } from "vue";
import { RouterLink, RouterView, useRoute, useRouter } from "vue-router";
import AssetIcon from "./components/AssetIcon.vue";
import { backend, isTauri } from "./services/backend";
import { useAppStore } from "./stores/app";
import type { AccountPresence } from "./types/domain";

const PROJECT_URL = "https://github.com/NOBB2333/lol-desktop";
const app = useAppStore();
const route = useRoute();
const router = useRouter();
const lastAutoPhase = ref<string | null>(null);
const dark = computed(() => app.config.appearance.colorMode === "dark");
const immersive = computed(() => route.path === "/game" || route.path === "/live");
const navigation = [
  { to: "/", label: "首页", icon: Home },
  { to: "/matches", label: "战绩", icon: BarChart3 },
  { to: "/champions", label: "英雄", icon: BookOpen },
  { to: "/automation", label: "自动化", icon: Bot },
  { to: "/history", label: "历史", icon: History },
  { to: "/game", label: "对局", icon: Swords, badge: "实时" },
];
// 对局页覆盖选人、进入游戏、游戏中和观战；排队与结算仍保持当前页面。
const validGamePhases = ["ChampSelect", "GameStart", "InProgress", "WatchInProgress", "PreEndOfGame"];
const account = computed(() => app.connection);
const accountName = computed(() => account.value.gameName || account.value.summonerName || "未连接账号");
const accountTag = computed(() => account.value.tagLine ? `#${account.value.tagLine}` : "");
const presenceLabels: Record<AccountPresence, string> = {
  offline: "离线", online: "在线", away: "离开", inQueue: "正在排队", customLobby: "自定义房间", readyCheck: "准备确认", champSelect: "英雄选择", inGame: "游戏中", spectating: "观战中", endOfGame: "结算中", unknown: "状态未知",
};
const presenceLabel = computed(() => app.mode === "fixture" ? "Fixture 预览" : presenceLabels[account.value.presence] ?? "状态未知");
const presenceClass = computed(() => account.value.presence === "offline" ? "offline" : account.value.presence === "unknown" ? "unknown" : account.value.presence);
let stopOpenGameListener: (() => void) | null = null;
let stopLcuEventListener: (() => void) | null = null;

function isActive(to: string) {
  return to === "/" ? route.path === "/" : route.path === to || (to === "/game" && route.path === "/live");
}

function toggleTheme() {
  app.config.appearance.colorMode = dark.value ? "light" : "dark";
}

watch(() => app.connection.phase, (phase) => {
  if (app.mode !== "live" || !phase || !validGamePhases.includes(phase)) {
    lastAutoPhase.value = null;
    return;
  }
  if (lastAutoPhase.value === phase) return;
  lastAutoPhase.value = phase;
  if (route.path !== "/game" && route.path !== "/live") void router.push("/game");
});

function openGameView() {
  if (route.path !== "/game") void router.push("/game");
}

onMounted(() => {
  void app.initialize();
  window.addEventListener("open-game-view", openGameView);
  if (isTauri()) {
    void import("@tauri-apps/api/event").then(async ({ listen }) => {
      stopOpenGameListener = await listen("open-game-view", openGameView);
      stopLcuEventListener = await listen<{ uri: string }>("lcu-event", (event) => {
        if (!event.payload.uri || !event.payload.uri.startsWith("/lol-")) return;
        void backend.refreshConnection().then((connection) => app.updateConnection(connection)).catch(() => undefined);
      });
    });
  }
});

onBeforeUnmount(() => {
  window.removeEventListener("open-game-view", openGameView);
  stopOpenGameListener?.();
  stopLcuEventListener?.();
});
</script>

<template>
  <NConfigProvider :locale="zhCN" :date-locale="dateZhCN" :theme="dark ? darkTheme : null" :theme-overrides="{ common: { primaryColor: '#0f8a75', primaryColorHover: '#08745f', borderRadius: '5px' } }">
    <NMessageProvider>
      <div class="app-frame" :class="{ 'app-frame--collapsed': app.sidebarCollapsed, 'app-frame--immersive': immersive }">
        <aside class="sidebar" :class="{ 'sidebar--collapsed': app.sidebarCollapsed }">
          <div class="brand-lockup">
            <div class="brand-mark"><img src="/lol-mark.png" alt="" /></div>
            <div class="brand-copy"><strong>桌上英雄联盟</strong><span>LCU / BP 工作台</span></div>
          </div>
          <button class="sidebar-toggle sidebar-toggle--top" type="button" :aria-label="app.sidebarCollapsed ? '展开侧栏' : '收起侧栏'" @click="app.toggleSidebar()">
            <PanelLeftOpen v-if="app.sidebarCollapsed" :size="17" /><PanelLeftClose v-else :size="17" /><span>{{ app.sidebarCollapsed ? "展开导航" : "收起导航" }}</span>
          </button>
          <nav class="primary-nav" aria-label="主导航">
            <RouterLink v-for="item in navigation" :key="item.to" :to="item.to" class="nav-item" :class="{ active: isActive(item.to) }" :aria-label="item.label">
              <component :is="item.icon" :size="17" /><span>{{ item.label }}</span><em v-if="item.badge">{{ item.badge }}</em><ChevronRight v-if="isActive(item.to)" :size="14" class="nav-arrow" />
            </RouterLink>
          </nav>
          <div class="sidebar-foot">
            <RouterLink to="/settings" class="nav-item" :class="{ active: route.path === '/settings' }" aria-label="设置"><Settings :size="17" /><span>设置</span></RouterLink>
            <a :href="PROJECT_URL" target="_blank" rel="noreferrer" class="nav-item muted" aria-label="项目地址"><CircleHelp :size="17" /><span>项目地址</span></a>
          </div>
        </aside>
        <main class="main-area">
          <header class="topbar" :class="{ 'topbar--immersive': immersive }">
            <div class="breadcrumb"><span>桌上英雄联盟</span><ChevronRight :size="14" /><strong>{{ String(route.meta.title) }}</strong></div>
            <div class="topbar-actions">
              <button class="topbar-icon-button" type="button" :aria-label="dark ? '切换浅色模式' : '切换深色模式'" :title="dark ? '浅色模式' : '深色模式'" @click="toggleTheme"><Moon v-if="dark" :size="16" /><Sun v-else :size="16" /></button>
              <RouterLink to="/settings" class="topbar-account" title="打开设置">
                <AssetIcon kind="profile" :id="account.profileIconId ?? 0" :name="accountName" fallback-url="/fixtures/champions/Ahri.png" size="sm" />
                <span class="topbar-account__copy"><strong>{{ accountName }}<small>{{ accountTag }}</small></strong><em :data-presence="presenceClass"><i />{{ presenceLabel }}</em></span>
              </RouterLink>
              <span class="connection-pill" :data-status="app.connection.status"><i />{{ app.connection.status === "connected" ? "LCU" : app.mode === "fixture" ? "本地" : "未连接" }}<Wifi v-if="app.connection.status === 'connected'" :size="14" /><WifiOff v-else :size="14" /></span>
              <Clock3 v-if="account.queueLabel" :size="15" class="topbar-queue" :title="account.queueLabel" />
            </div>
          </header>
          <div v-if="app.error" class="runtime-error-banner" role="alert"><span>{{ app.error }}</span><button type="button" title="关闭错误提示" aria-label="关闭错误提示" @click="app.dismissError"><X :size="14" /></button></div>
          <div class="content-scroll"><RouterView /></div>
        </main>
      </div>
    </NMessageProvider>
  </NConfigProvider>
</template>
