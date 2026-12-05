import assert from "node:assert/strict";
import test from "node:test";
import { createDesktopBridge, DESKTOP_URL } from "../src/desktop/bridge.ts";

const fixture = () => {
  let accept = () => {};
  const sent = [];
  const bridge = createDesktopBridge(DESKTOP_URL, {
    addEventListener(_kind, receive) { accept = receive; },
    removeEventListener() {},
    postMessage(message) { sent.push(message); },
  });
  const respond = (ticket, data) => accept({ data: { v: 1, id: ticket.id, kind: "ok", data } });
  return { bridge, sent, respond };
};

test("three appearance selections resolve against system color scheme", async () => {
  const { isDesktopTheme, isDarkTheme } = await import("../src/desktop/theme.ts");
  for (const valid of ["system", "light", "dark"]) assert.equal(isDesktopTheme(valid), true);
  for (const invalid of ["", "Dark", "blue", 1, null, { theme: "dark" }]) assert.equal(isDesktopTheme(invalid), false);
  assert.equal(isDarkTheme("system", false), false);
  assert.equal(isDarkTheme("system", true), true);
  assert.equal(isDarkTheme("light", true), false);
  assert.equal(isDarkTheme("dark", false), true);
});

test("preference transport accepts only exact theme replies and checks set echo", async () => {
  const { bridge, sent, respond } = fixture();
  const get = bridge.request("desktop.prefs.get", {});
  assert.deepEqual(sent[0], { v: 1, id: get.id, op: "desktop.prefs.get", args: {} });
  respond(get, { theme: "system" });
  assert.deepEqual(await get.result, { theme: "system" });
  for (const bad of [{ theme: "dark", path: "x" }, { theme: "Dark" }, { theme: null }, {}]) {
    const t = bridge.request("desktop.prefs.get", {});
    respond(t, bad);
    await assert.rejects(t.result, /数据格式/);
  }
  const wrong = bridge.request("desktop.prefs.set", { theme: "light" });
  respond(wrong, { theme: "dark" });
  await assert.rejects(wrong.result, /数据格式/);
  const set = bridge.request("desktop.prefs.set", { theme: "dark" });
  assert.deepEqual(sent.at(-1).args, { theme: "dark" });
  respond(set, { theme: "dark" });
  assert.deepEqual(await set.result, { theme: "dark" });
  bridge.dispose();
});

test("capacity preference shares the v1 channel without discarding legacy theme-only replies", async () => {
  const { bridge, sent, respond } = fixture();
  const get = bridge.request("desktop.prefs.get", {});
  respond(get, { theme: "dark", sizeUnit: "decimal" });
  assert.deepEqual(await get.result, { theme: "dark", sizeUnit: "decimal" });
  for (const data of [{ theme: "dark", sizeUnit: null }, { theme: "dark", sizeUnit: "SI" },
    { theme: "dark", path: "other" }, { theme: "dark", sizeUnit: "binary", extra: true }, Object.create({ theme: "dark" })]) {
    const bad = bridge.request("desktop.prefs.get", {});
    respond(bad, data);
    await assert.rejects(bad.result, /数据格式/);
  }
  for (const data of [{ theme: "dark" }, { theme: "dark", sizeUnit: "binary" }]) {
    const wrong = bridge.request("desktop.prefs.set", { sizeUnit: "decimal" });
    respond(wrong, data);
    await assert.rejects(wrong.result, /数据格式/);
  }
  const set = bridge.request("desktop.prefs.set", { sizeUnit: "decimal" });
  assert.deepEqual(sent.at(-1).args, { sizeUnit: "decimal" });
  respond(set, { theme: "dark", sizeUnit: "decimal" });
  assert.deepEqual(await set.result, { theme: "dark", sizeUnit: "decimal" });
  const both = bridge.request("desktop.prefs.set", { theme: "system", sizeUnit: "binary" });
  respond(both, { theme: "system", sizeUnit: "binary" });
  assert.deepEqual(await both.result, { theme: "system", sizeUnit: "binary" });
  bridge.dispose();
});
