import { mount } from "@vue/test-utils";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { fixtureLobby } from "../fixtures/data";
import PlayerDetailDrawer from "./PlayerDetailDrawer.vue";

const { push } = vi.hoisted(() => ({ push: vi.fn() }));

vi.mock("vue-router", () => ({
  useRouter: () => ({ push }),
}));

vi.mock("../services/backend", () => ({
  backend: {},
  isTauri: () => false,
}));

const DrawerStub = {
  template: "<div><slot /></div>",
};

const DrawerContentStub = {
  template: "<div><slot name='header' /><slot /></div>",
};

describe("PlayerDetailDrawer", () => {
  beforeEach(() => push.mockReset());

  it("opens the selected player's match history from the drawer identity", async () => {
    const player = fixtureLobby.ally[0];
    const wrapper = mount(PlayerDetailDrawer, {
      props: { show: true, player },
      global: {
        stubs: {
          Drawer: DrawerStub,
          DrawerContent: DrawerContentStub,
          Button: { template: "<button><slot name='icon' /><slot /></button>" },
          AssetIcon: true,
          MatchDetailCard: true,
        },
      },
    });

    await wrapper.get("[data-testid='player-history-link']").trigger("click");

    expect(wrapper.emitted("update:show")).toEqual([[false]]);
    expect(push).toHaveBeenCalledWith({
      name: "matches",
      query: { summoner: `${player.gameName}#${player.tagLine}` },
    });

    await wrapper.get("[data-testid='player-history-action']").trigger("click");
    expect(push).toHaveBeenCalledTimes(2);
  });

  it("shows evidence-backed jungle preference metrics", () => {
    const player = fixtureLobby.ally[1];
    const wrapper = mount(PlayerDetailDrawer, {
      props: { show: true, player },
      global: {
        stubs: {
          Drawer: DrawerStub,
          DrawerContent: DrawerContentStub,
          Button: { template: "<button><slot name='icon' /><slot /></button>" },
          AssetIcon: true,
          MatchDetailCard: true,
        },
      },
    });

    const jungle = wrapper.get("[data-testid='jungle-preference']");
    expect(jungle.text()).toContain("打野偏好");
    expect(jungle.text()).toContain("节奏带动型");
    expect(jungle.text()).toContain("前期参与击杀");
    expect(jungle.text()).toContain("资源参与");
  });
});
