import test from "node:test";
import assert from "node:assert/strict";

test("starter plugin returns inline_card on OCR text", async () => {
  globalThis.__snapfindHost = {
    log() {}
  };
  await import("../src/index.ts");
  const initRes = await globalThis.handleRpc("plugin.init", {
    pluginId: "SnapFind.Plugin.Starter",
    locale: "zh-CN",
    settings: { enabled: true }
  });
  assert.equal(initRes.ok, true);

  const res = await globalThis.handleRpc("result.onText", {
    text: "Hello SnapFind",
    locale: "zh-CN",
    settings: { enabled: true }
  });
  assert.equal(res.ui.type, "inline_card");
  assert.match(res.ui.body, /14/);
});
