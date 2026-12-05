import assert from "node:assert/strict";
import test from "node:test";
import { createDesktopBridge, DESKTOP_URL } from "../src/desktop/bridge.ts";

function fixture() {
  const handlers = new Set();
  const sent = [];
  const port = {
    addEventListener(type, listener) { if (type === "message") handlers.add(listener); },
    removeEventListener(type, listener) { if (type === "message") handlers.delete(listener); },
    postMessage(message) { sent.push(message); },
  };
  return {
    port,
    sent,
    emit(data) { handlers.forEach((handler) => handler({ data })); },
  };
}

test("desktop transport is unavailable outside the dedicated mapped page or without the host", () => {
  const { port } = fixture();
  for (const url of ["http://folderlens.example/desktop.html", "https://folderlens.example/index.html", DESKTOP_URL + "?pilot", DESKTOP_URL + "#rank"]) {
    assert.equal(createDesktopBridge(url, port), null);
  }
  assert.equal(createDesktopBridge(DESKTOP_URL, undefined), null);
});

test("typed diagnostic progress is isolated from model text, other RPCs and retired requests", async () => {
  const f = fixture();
  const bridge = createDesktopBridge(DESKTOP_URL, f.port);
  const text = [], tools = [];
  const options = { onProgress: value => text.push(value), onToolProgress: value => tools.push(value) };
  const ask = bridge.request("optimizer.ask", { revision: "fixture", question: "电脑慢" }, options);
  const prefs = bridge.request("desktop.prefs.get", {}, options);
  const emit = (id, data) => f.emit({ v: 1, id, kind: "progress", ...data });
  const retired = assert.rejects(ask.result, /请求已结束/);
  try {
    emit(ask.id, { text: "正在只读查看：模型自称的内容" });
    emit(ask.id, { tool: { label: "目录占用" } });
    emit(ask.id, { tool: { phase: "waiting" } });
    emit(ask.id, { tool: { label: "目录占用", path: "private-path" } });
    emit(ask.id, { tool: { label: "目录占用", phase: "waiting" } });
    emit(ask.id, { tool: { phase: "done" } });
    emit(ask.id, { tool: { label: "执行命令" } });
    emit(ask.id, { tool: { label: "目录占用" }, text: "混合形态" });
    emit(ask.id, { tool: ["目录占用"] });
    emit(prefs.id, { tool: { label: "目录占用" } });
    assert.deepEqual(text, ["正在只读查看：模型自称的内容"]);
    assert.deepEqual(tools, [{ label: "目录占用" }, { phase: "waiting" }]);
    ask.abandon();
    await retired;
    emit(ask.id, { tool: { label: "电脑概况" } });
    assert.equal(tools.length, 2);
    f.emit({ v: 1, id: prefs.id, kind: "ok", data: { theme: "system" } });
    await prefs.result;
  } finally {
    prefs.result.catch(() => {});
    bridge.dispose();
    await retired.catch(() => {});
  }
});

test("out-of-order responses are correlated by UUID and progress is not a terminal reply", async () => {
  const f = fixture();
  const bridge = createDesktopBridge(DESKTOP_URL, f.port);
  const updates = [];
  const scan = bridge.request("disk.scan", { path: "D:\\reports" }, { onProgress: (m) => updates.push(m) });
  const native = bridge.request("desktop.view", { page: "startup" });
  assert.match(scan.id, /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
  assert.notEqual(scan.id, native.id);
  assert.deepEqual(f.sent, [
    { v: 1, id: scan.id, op: "disk.scan", args: { path: "D:\\reports" } },
    { v: 1, id: native.id, op: "desktop.view", args: { page: "startup" } },
  ]);
  f.emit({ v: 1, id: native.id, kind: "ok", data: { page: "startup" } });
  f.emit({ v: 2, id: scan.id, kind: "progress", message: "not supported" });
  f.emit({ v: 1, id: scan.id, kind: "progress", message: "正在读取 D:\\reports" });
  assert.deepEqual(await native.result, { page: "startup" });
  const page = {
    scanId: "scan-1", rootPath: "D:\\reports", path: "D:\\reports",
    rows: [{ id: "one", name: "one", kind: "file", fullPath: "D:\\reports\\one", bytes: "9007199254740993", quality: "complete", status: "完整", canBrowse: false, canLocate: true }],
    notice: "", volumeFreeBytes: "1000", volumeTotalBytes: "9007199254740994",
  };
  f.emit({ v: 1, id: scan.id, kind: "ok", data: page });
  f.emit({ v: 1, id: scan.id, kind: "progress", message: "late" });
  assert.deepEqual(await scan.result, page);
  assert.deepEqual(updates, ["正在读取 D:\\reports"]);
  bridge.dispose();
});

test("missing or lossy wire data is not treated as success", async () => {
  const f = fixture();
  const bridge = createDesktopBridge(DESKTOP_URL, f.port);
  const info = bridge.request("disk.info", {});
  f.emit({ v: 1, id: info.id, kind: "ok", data: { systemRoot: "C:\\", freeBytes: 1, totalBytes: "2" } });
  await assert.rejects(info.result, /数据格式/);
  const choose = bridge.request("dialog.chooseFolder", {});
  f.emit({ v: 1, id: choose.id, kind: "error", message: "拒绝访问" });
  await assert.rejects(choose.result, /拒绝访问/);
  bridge.dispose();
});

test("abandoned or expired requests reject and cannot emit stale progress", async () => {
  const f = fixture();
  const bridge = createDesktopBridge(DESKTOP_URL, f.port);
  let count = 0;
  const scan = bridge.request("disk.scan", { path: "D:\\a" }, { onProgress: () => count++ });
  scan.abandon();
  f.emit({ v: 1, id: scan.id, kind: "progress", message: "late" });
  await assert.rejects(scan.result, /请求已结束/);
  assert.equal(count, 0);
  const info = bridge.request("disk.info", {}, { timeoutMs: 5 });
  await assert.rejects(info.result, /未响应/);
  bridge.dispose();
});

test("a real reply may not identify the system drive", async () => {
  const f = fixture();
  const bridge = createDesktopBridge(DESKTOP_URL, f.port);
  const info = bridge.request("disk.info", {});
  const data = { systemRoot: null, freeBytes: null, totalBytes: null };
  f.emit({ v: 1, id: info.id, kind: "ok", data });
  assert.deepEqual(await info.result, data);
  bridge.dispose();
});

test("disk shortcuts keep the v1 envelope narrow and accept only matching fixed local paths", async () => {
  const base = { systemRoot: "C:\\", freeBytes: "1", totalBytes: "8" };
  const modern = { ...base, fixedRoots: ["C:\\", "D:\\"], knownFolders: [{ kind: "downloads", path: "D:\\Users\\Example\\Downloads" }] };
  const f = fixture(), bridge = createDesktopBridge(DESKTOP_URL, f.port);
  const reply = (value, args = {}) => {
    const ticket = bridge.request("disk.info", args);
    f.emit({ v: 1, id: ticket.id, kind: "ok", data: value });
    return ticket.result;
  };
  try {
    assert.deepEqual(await reply(base), base);
    assert.deepEqual(await reply(modern), modern);
    for (const bad of [
      { ...modern, path: "C:\\no" },
      { ...base, knownFolders: [] },
      { ...modern, fixedRoots: ["C:\\", "C:\\", "D:\\"] },
      { ...modern, fixedRoots: ["C:\\test", "D:\\"] },
      { ...modern, systemRoot: "E:\\" },
      { ...modern, knownFolders: [{ ...modern.knownFolders[0], label: "bad" }] },
      { ...modern, knownFolders: [modern.knownFolders[0], modern.knownFolders[0]] },
      ...["\\\\server\\share", "E:\\Users\\Example", "D:\\Users\\Example\\..\\File", "D:\\data:stream", "D:\\Users\\Example\\OneDrive - Work\\Desktop",
        "D:\\Users\\Example\\fake.\\Downloads", "D:\\Users\\Example\\Desktop\\", "D:\\Users\\Example\\NUL\\Desktop",
        "D:\\Users\\Example\\D\u202Eownloads"].map(path => ({ ...modern, knownFolders: [{ kind: "downloads", path }] })),
    ]) await assert.rejects(reply(bad), /数据格式/);
    await assert.rejects(reply(modern, { path: "C:\\other" }), /数据格式/);
    await assert.rejects(reply(modern, []), /数据格式/);
  } finally { bridge.dispose(); }
});

test("uninstall replies use narrowly shaped records and preserve exact byte strings", async () => {
  const f = fixture();
  const bridge = createDesktopBridge(DESKTOP_URL, f.port);
  const row = { id: "one", name: "One", publisher: "Publisher", source: "HKCU", sizeBytes: "9007199254740993" };
  const detail = {
    id: "one", state: "vendor", message: "可启动", path: "C:\\Folder\\Uninstall.exe",
    arguments: ["/choose", "A B"], mayPrompt: true, token: "issued", attempt: null,
  };
  const store = { ...detail, state: "store", path: null, arguments: [], mayPrompt: false };
  const cases = [
    ["apps.list", {}, { rows: [row], notes: ["一处无法读取"] }, { rows: [{ ...row, sizeBytes: 9007199254740992 }], notes: [] }],
    ...["\\\\server\\share", "D:\\Apps\\..\\Other", "D:\\Apps\\NUL", "D:\\Apps\\", "D:\\Apps\u202E", "D:\\"].map(path =>
      ["apps.list", {}, { rows: [{ ...row, installLocation: "G:\\独立安装\\程序" }], notes: [] },
        { rows: [{ ...row, installLocation: path }], notes: [] }]),
    ["apps.clear", {}, { cleared: true }, { cleared: false }],
    ["apps.inspect", { id: "one" }, detail, { ...detail, arguments: "/choose A B" }],
    ["apps.inspect", { id: "one" }, store, { ...store, arguments: ["/silent"] }],
    ["apps.inspect", { id: "one" }, store, { ...store, mayPrompt: true }],
    ["apps.inspect", { id: "one" }, store, { ...store, packageFullName: "must-not-cross-the-bridge" }],
    ["apps.inspect", { id: "one" }, { ...detail, signature: "Test Signer" }, { ...detail, signature: false }],
    ["apps.inspect", { id: "one" }, { ...detail, nonStandardDirectory: true }, { ...detail, nonStandardDirectory: "true" }],
    ["apps.inspect", { id: "one" }, { ...detail, nonStandardDirectory: false }, { ...detail, nonStandardDirectory: null }],
    ["apps.inspect", { id: "one" }, store, { ...store, nonStandardDirectory: true }],
    ["apps.inspect", { id: "one" }, { ...detail, state: "missing", token: null }, { ...detail, state: "missing", token: null, nonStandardDirectory: true }],
    ["apps.inspect", { id: "one" }, { ...detail, token: null }, { ...detail, path: null, token: null, nonStandardDirectory: true }],
    ["apps.inspect", { id: "one" }, { ...detail, token: null, attempt: { state: "started", message: "已启动", canCheck: true } }, { ...detail, token: null, attempt: { state: "removed", message: "?", canCheck: true } }],
    ["apps.inspect", { id: "one" }, { ...detail, state: "missing", token: null }, { ...detail, state: "missing" }],
    ["apps.submit", { id: "one", token: "issued" }, { id: "one", state: "uncertain", message: "?", canCheck: true }, { id: "another", state: "uncertain", message: "?", canCheck: true }],
    ["apps.check", { id: "one" }, { id: "one", state: "removed", message: "原记录不在" }, { id: "one", state: "uninstalled", message: "?" }],
    ["apps.settings", {}, { opened: true }, { opened: "yes" }],
  ];
  for (const [op, args, valid, invalid] of cases) {
    const accepted = bridge.request(op, args);
    assert.deepEqual(f.sent.at(-1), { v: 1, id: accepted.id, op, args });
    f.emit({ v: 1, id: accepted.id, kind: "ok", data: valid });
    assert.deepEqual(await accepted.result, valid, op);
    const rejected = bridge.request(op, args);
    f.emit({ v: 1, id: rejected.id, kind: "ok", data: invalid });
    await assert.rejects(rejected.result, /数据格式/, op);
  }
  bridge.dispose();
});
