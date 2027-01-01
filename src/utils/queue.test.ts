import { describe, expect, it } from "vitest";
import { queueLabel } from "./queue";

describe("queueLabel", () => {
  it("keeps queue 440 identified as flex ranked despite a conflicting archived label", () => {
    expect(queueLabel(440, "无限乱斗 5v5")).toBe("灵活排位");
  });

  it("preserves labels for queues that are not in the stable mapping", () => {
    expect(queueLabel(9999, "新模式")).toBe("新模式");
  });
});
