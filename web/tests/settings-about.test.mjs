import assert from "node:assert/strict";
import test from "node:test";
import { createDesktopBridge, DESKTOP_URL } from "../src/desktop/bridge.ts";

test("About accepts only version and the symbolic FolderLens profile; open is parameterless", async () => {
  let receive;
  const sent = [];
  const bridge = createDesktopBridge(DESKTOP_URL, {
    addEventListener(_kind, listener) { receive = listener; },
    removeEventListener() {},
    postMessage(message) { sent.push(message); },
  });
  const reply = async (op, args, data) => {
    const ticket = bridge.request(op, args);
    assert.deepEqual(sent.at(-1), { v: 1, id: ticket.id, op, args });
    receive({ data: { v: 1, id: ticket.id, kind: "ok", data } });
    return ticket.result;
  };
  const get = "settings.about.get", open = "settings.about.openDataDirectory";
  const valid = { version: "4.2.7-preview.6", dataDirectory: "%LOCALAPPDATA%\\FolderLens-Desktop-Pilot6-P2-02" };
  assert.deepEqual(await reply(get, {}, valid), valid);
  const isolated = { ...valid, dataDirectory: valid.dataDirectory + "\\test-profiles\\" + "a".repeat(32) };
  assert.deepEqual(await reply(get, {}, isolated), isolated);
  assert.deepEqual(await reply(open, {}, { opened: true }), { opened: true });
  for (const bad of [
    { ...valid, path: "unexpected" }, { ...valid, version: "4.02.7" }, { ...valid, version: "unknown" },
    ...["C:\\Users\\Alice", "%LOCALAPPDATA%\\SomeOtherApp", valid.dataDirectory + "\\..\\other",
      valid.dataDirectory + "\\test-profiles\\bad", valid.dataDirectory + "\n",
      "\\\\server\\share"].map(dataDirectory => ({ ...valid, dataDirectory })),
  ]) await assert.rejects(reply(get, {}, bad), /数据格式/);
  await assert.rejects(reply(get, { pathname: "C:\\" }, valid), /数据格式/);
  for (const bad of [{ opened: false }, { opened: true, path: "C:\\" }])
    await assert.rejects(reply(open, {}, bad), /数据格式/);
  await assert.rejects(reply(open, { path: "C:\\" }, { opened: true }), /数据格式/);
  bridge.dispose();
});
