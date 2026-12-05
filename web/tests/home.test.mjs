import assert from "node:assert/strict";
import test from "node:test";
import { createDesktopBridge, DESKTOP_URL } from "../src/desktop/bridge.ts";

const disk = { root: "C:\\", label: "Windows", freeBytes: "99", totalBytes: "1000", isSystem: true };
const good = {
  drives: [disk, { root: "D:\\", label: null, freeBytes: null, totalBytes: null, isSystem: false }],
  memory: { totalBytes: "9007199254740993", usedPercent: 75 },
  windowsName: "Windows 11",
};

test("home overview uses exactly one bounded v1 read with no path argument", async () => {
  let accept;
  const sent = [];
  const bridge = createDesktopBridge(DESKTOP_URL, {
    addEventListener(_kind, listener) { accept = listener; },
    removeEventListener() {},
    postMessage(message) { sent.push(message); },
  });
  const send = (data, args = {}) => {
    const ticket = bridge.request("home.overview", args);
    assert.deepEqual(sent.at(-1), { v: 1, id: ticket.id, op: "home.overview", args });
    accept({ data: { v: 1, id: ticket.id, kind: "ok", data } });
    return ticket.result;
  };
  assert.deepEqual(await send(good), good);
  const unknown = { drives: [], memory: { totalBytes: null, usedPercent: null }, windowsName: null };
  assert.deepEqual(await send(unknown), unknown);
  for (const data of [
    { ...good, hostname: "private" }, { ...good, windowsName: "x\r\ny" }, { ...good, windowsName: "unknown host" },
    { ...good, memory: { totalBytes: "0", usedPercent: 60 } },
    { ...good, memory: { totalBytes: "18446744073709551616", usedPercent: 0 } },
    { ...good, memory: { totalBytes: null, usedPercent: 101 } },
    { ...good, memory: { totalBytes: "7", usedPercent: 12.5 } },
    { ...good, drives: [disk, disk] },
    { ...good, drives: [disk, { ...disk, root: "D:\\" }] },
    ...[
      { root: "c:\\" }, { root: "C:\\Users" }, { root: "\\\\server\\path" },
      { label: "C:\\private" }, { label: "abc\u202e.exe" }, { label: "x".repeat(65) }, { label: "owner@example" },
      { freeBytes: "1001" }, { freeBytes: null }, { totalBytes: "0" },
      { serial: "123" }, { freeBytes: "-1" },
    ].map(patch => ({ ...good, drives: [{ ...disk, ...patch }] })),
  ]) await assert.rejects(send(data), /数据格式/);
  await assert.rejects(send(good, { path: "D:\\" }), /数据格式/);
  bridge.dispose();
});
