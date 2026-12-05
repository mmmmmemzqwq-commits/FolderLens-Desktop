import assert from "node:assert/strict";
import test from "node:test";
import { createDesktopBridge, DESKTOP_URL } from "../../web/src/desktop/bridge.ts";
import { normalizeAiBaseUrl } from "../../web/src/desktop/ai-config-values.ts";

const stored = { baseUrl: "https://api.fixture.invalid/v1", model: "fixture-model", hasKey: true, configured: true, revision: "rev-one" };
const empty = { baseUrl: "", model: "", hasKey: false, configured: false, revision: "rev-empty" };
const turn = { question: "开机很慢", answer: "请先描述什么时候开始变慢。", source: "model" };
const optimizer = { baseUrl: stored.baseUrl, model: stored.model, configured: true, revision: "rev-one", skill: "只读建议", turns: [turn] };

async function reply(op, args, data) {
  const fixture = new EventTarget();
  fixture.postMessage = message => queueMicrotask(() => fixture.dispatchEvent(new MessageEvent("message", {
    data: { v: 1, id: message.id, kind: "ok", data },
  })));
  const bridge = createDesktopBridge(DESKTOP_URL, fixture);
  try { return await bridge.request(op, args).result; }
  finally { bridge.dispose(); }
}

test("AI navigation must match the requested view", async () => {
  assert.deepEqual(await reply("desktop.view", { page: "optimizer" }, { page: "optimizer" }), { page: "optimizer" });
  assert.deepEqual(await reply("desktop.view", { page: "settings" }, { page: "settings" }), { page: "settings" });
  await assert.rejects(reply("desktop.view", { page: "settings" }, { page: "optimizer" }), /数据格式/);
});

test("update replies expose versions and text, never a URL or an installer", async () => {
  const unavailable = {
    state: "unconfigured", currentVersion: "4.2.7-preview.6", latestVersion: null, notes: null, canOpenReleasePage: false,
  };
  const current = { ...unavailable, state: "current", latestVersion: "4.2.7-preview.6" };
  const available = { ...unavailable, state: "available", latestVersion: "4.2.7", notes: "修复了一个显示问题。", canOpenReleasePage: true };
  for (const value of [unavailable, current, available]) assert.deepEqual(await reply("settings.update.check", {}, value), value);
  assert.deepEqual(await reply("settings.update.openReleasePage", {}, { opened: true }), { opened: true });
  for (const value of [
    { ...available, url: "not allowed" },
    { ...available, latestVersion: "01.0.0" },
    { ...available, notes: "x".repeat(4097) },
    { ...available, notes: null },
    { ...current, canOpenReleasePage: true },
    { ...unavailable, latestVersion: "4.2.6" },
    { ...available, notes: "\u0000" },
  ]) await assert.rejects(reply("settings.update.check", {}, value), /数据格式/);
  await assert.rejects(reply("settings.update.check", { url: "not allowed" }, available), /数据格式/);
  await assert.rejects(reply("settings.update.openReleasePage", {}, { opened: true, url: "not allowed" }), /数据格式/);
});

test("settings replies carry only public metadata, never a raw key", async () => {
  const save = { revision: empty.revision, baseUrl: stored.baseUrl, model: stored.model, keyAction: "set", key: "synthetic-test-key" };
  assert.deepEqual(await reply("ai.config.get", {}, empty), empty);
  assert.deepEqual(await reply("ai.config.save", save, stored), stored);
  assert.deepEqual(await reply("ai.config.clear", { revision: stored.revision }, empty), empty);
  await assert.rejects(reply("ai.config.get", {}, { ...stored, key: "synthetic-test-key" }), /数据格式/);
  await assert.rejects(reply("ai.config.get", {}, { ...stored, revision: 1 }), /数据格式/);
  await assert.rejects(reply("ai.config.get", {}, { ...stored, hasKey: "true" }), /数据格式/);
  await assert.rejects(reply("ai.config.get", {}, { ...stored, baseUrl: "ftp://wrong.invalid/" }), /数据格式/);
  await assert.rejects(reply("ai.config.clear", { revision: stored.revision }, stored), /数据格式/);
});

test("endpoint-only settings can list models but are not configured", async () => {
  const endpointOnly = { ...stored, model: "", configured: false, canListModels: true };
  const save = { revision: empty.revision, baseUrl: stored.baseUrl, model: "", keyAction: "set", key: "fixture-only" };
  assert.deepEqual(await reply("ai.config.save", save, endpointOnly), endpointOnly);
  const loopback = { ...endpointOnly, baseUrl: "http://127.0.0.1:11434/v1", hasKey: false };
  assert.deepEqual(await reply("ai.config.get", {}, loopback), loopback);
  assert.deepEqual(await reply("ai.config.get", {}, { ...stored, canListModels: true }), { ...stored, canListModels: true });
  assert.deepEqual(await reply("ai.config.clear", { revision: stored.revision }, { ...empty, canListModels: false }),
    { ...empty, canListModels: false });
  for (const bad of [
    { ...endpointOnly, hasKey: false },
    { ...endpointOnly, canListModels: false },
    { ...endpointOnly, canListModels: "true" },
    { ...endpointOnly, configured: true },
    { ...endpointOnly, model: "fixture\n", configured: true },
    { ...endpointOnly, model: "fixture\u0085", configured: true },
    { ...empty, canListModels: true },
  ]) await assert.rejects(reply("ai.config.get", {}, bad), /数据格式/);
});

test("only known diagnostic transport settings cross the bridge and explicit save must echo", async () => {
  for (const protocol of ["auto", "chat", "responses"]) {
    const data = { ...stored, protocol };
    assert.deepEqual(await reply("ai.config.get", {}, data), data);
    const change = { revision: stored.revision, baseUrl: stored.baseUrl, model: stored.model, keyAction: "keep", protocol };
    assert.deepEqual(await reply("ai.config.save", change, data), data);
    await assert.rejects(reply("ai.config.save", change, stored), /数据格式/);
  }
  for (const protocol of ["", "auto\n", "responses/v2", false, null]) {
    await assert.rejects(reply("ai.config.get", {}, { ...stored, protocol }), /数据格式/);
  }
  await assert.rejects(reply("ai.config.clear", { revision: stored.revision }, { ...empty, protocol: "responses" }), /数据格式/);
});

test("diagnostics flags are paired, revision-consistent and compatible with dormant same-address consent", async () => {
  const args = { revision: stored.revision, autoDiagnose: true, redactLocalNames: false };
  const declined = { ...stored, autoDiagnose: false, redactLocalNames: true };
  const granted = { ...stored, ...args, revision: "new-revision" };
  for (const data of [declined, granted]) assert.deepEqual(await reply("ai.config.diagnostics", args, data), data);
  const dormant = { ...granted, configured: false, model: "" };
  assert.deepEqual(await reply("ai.config.get", {}, dormant), dormant);
  for (const bad of [stored, { ...granted, autoDiagnose: "true" }, { ...granted, autoDiagnose: false },
    { ...granted, redactLocalNames: true }, { ...granted, apiKey: "fixture-only" }])
    await assert.rejects(reply("ai.config.diagnostics", args, bad), /数据格式/);
  for (const extra of [{ ...args, endpoint: stored.baseUrl }, { ...args, autoDiagnose: false }])
    await assert.rejects(reply("ai.config.diagnostics", extra, granted), /数据格式/);
  await assert.rejects(reply("ai.config.clear", { revision: stored.revision },
    { ...empty, autoDiagnose: true, redactLocalNames: true }), /数据格式/);
});

test("native tool traces have an exact bounded schema and cannot encode actions or raw results", async () => {
  const row = { tool: "inspect_folder_sizes", label: "目录占用", arguments: "已遮盖", status: "partial", summary: "部分统计" };
  const args = { revision: optimizer.revision, question: turn.question };
  const trace = { ...optimizer, autoDiagnose: true, redactLocalNames: true, turns: [{ ...turn, toolTrace: [row] }] };
  assert.deepEqual(await reply("optimizer.ask", args, trace), trace);
  for (const bad of [
    [], Array(7).fill(row), [{ ...row, tool: "shell" }], [{ ...row, status: "deleted" }],
    [{ ...row, raw: "{}" }], [{ ...row, arguments: "查".repeat(180) }], [{ ...row, summary: "异常\n内容" }],
  ]) await assert.rejects(reply("optimizer.ask", args, { ...trace, turns: [{ ...turn, toolTrace: bad }] }), /数据格式/);
  await assert.rejects(reply("optimizer.ask", args, { ...trace, turns: [{ ...turn, toolTrace: [row], attachments: ["disk"] }] }), /数据格式/);
});

test("connection test accepts only a typed result without credentials or raw bodies", async () => {
  const args = { revision: stored.revision };
  const success = { tested: true, message: "连接成功。" };
  assert.deepEqual(await reply("ai.config.test", args, success), success);
  for (const malformed of [{ tested: "true", message: "" }, { tested: true }, { ...success, raw: "unexpected body" }]) {
    await assert.rejects(reply("ai.config.test", args, malformed), /数据格式/);
  }
});

test("optimizer replies enforce plain, bounded turns, verified sources, and an empty reset", async () => {
  const ask = { revision: optimizer.revision, question: turn.question };
  assert.deepEqual(await reply("optimizer.status", {}, optimizer), optimizer);
  assert.deepEqual(await reply("optimizer.ask", ask, { ...optimizer, turns: [{ ...turn, source: "local" }] }),
    { ...optimizer, turns: [{ ...turn, source: "local" }] });
  assert.deepEqual(await reply("optimizer.reset", {}, { ...optimizer, turns: [] }), { ...optimizer, turns: [] });
  for (const malformed of [
    { ...optimizer, turns: [{ ...turn, source: "tool" }] },
    { ...optimizer, turns: [{ ...turn, answer: { html: "<b>bad</b>" } }] },
    { ...optimizer, turns: [{ ...turn, question: "x".repeat(4001) }] },
    { ...optimizer, turns: [{ ...turn, answer: "x".repeat(3201) }] },
    { ...optimizer, turns: Array.from({ length: 13 }, () => turn) },
    { ...optimizer, turns: [{ ...turn, actions: ["disk.scan"] }] },
  ]) {
    await assert.rejects(reply("optimizer.ask", ask, malformed), /数据格式/);
  }
  await assert.rejects(reply("optimizer.reset", {}, optimizer), /数据格式/);
});
test("the only tool handoffs are the five existing view IDs", async () => {
  for (const suggestedView of [null, "disk", "temp", "startup", "network", "uninstall"]) {
    const snapshot = { ...optimizer, suggestedView };
    assert.deepEqual(await reply("optimizer.status", {}, snapshot), snapshot);
  }
  for (const suggestedView of ["settings", "optimizer", "files.recycle", { page: "disk" }]) {
    await assert.rejects(reply("optimizer.status", {}, { ...optimizer, suggestedView }), /数据格式/);
  }
});

test("Base URL keeps literal paths and never guesses a provider prefix", () => {
  for (const [input, baseUrl, loopback] of [
    ["https://Service.Fixture.invalid", "https://service.fixture.invalid", false],
    ["https://service.fixture.invalid/api/Chat/completions", "https://service.fixture.invalid/api/Chat/completions", false],
    ["http://127.0.0.1:1234/v1/chat/completions/", "http://127.0.0.1:1234/v1", true],
    ["http://[0:0:0:0:0:0:0:1]:1234/chat/completions", "http://[::1]:1234", true],
  ]) {
    assert.deepEqual(normalizeAiBaseUrl(input), { baseUrl, loopback });
  }
  for (const input of [
    "https://synthetic-user:synthetic-password@api.fixture.invalid/v1",
    "https://service.fixture.invalid/v1?",
    "http://api.fixture.invalid/v1",
    "http://127.0.0.1.outside.invalid/v1",
    "http://127.0.0.1:0/v1",
    "http://127.0.0.1:1234/v1/chat/completions/chat/completions",
  ]) assert.equal(normalizeAiBaseUrl(input), null, input);
});

test("model discovery returns only a small distinct list of presentable model IDs", async () => {
  const args = { revision: stored.revision };
  for (const models of [[], ["fixture-model", "vendor/model:v2"], Array.from({length: 300}, (_, i) => "m" + i)]) {
    assert.deepEqual(await reply("ai.config.models", args, {models}), {models});
  }
  for (const data of [
    {models: ["fixture", "fixture"]}, {models: [" leading"]}, {models: ["bad\nname"]},
    {models: [" "]}, {models: ["x".repeat(201)]}, {models: Array.from({length: 301}, (_, i) => "m" + i)},
    {models: [{id: "fixture"}]}, {models: [], raw: "not allowed"},
  ]) {
    await assert.rejects(reply("ai.config.models", args, data), /数据格式/);
  }
});

test("AI progress accepts exact bounded preview messages only on an active optimizer request", async () => {
  const fixture = new EventTarget();
  fixture.postMessage = () => {};
  const bridge = createDesktopBridge(DESKTOP_URL, fixture);
  const output = [];
  const args = {revision: optimizer.revision, question: turn.question};
  const ask = bridge.request("optimizer.ask", args, {onProgress: text => output.push(text)});
  const settings = bridge.request("ai.config.get", {}, {onProgress: text => output.push("settings:" + text)});
  const emit = (id, rest) => fixture.dispatchEvent(new MessageEvent("message", {data:{v:1,id,...rest}}));
  const fail = assert.rejects(ask.result, /请求已结束/);
  try {
    emit(ask.id,{kind:"progress",message:"disk-shaped"});
    emit(ask.id,{kind:"progress",text:"too many fields",message:"unexpected"});
    emit(ask.id,{kind:"progress",text:"x".repeat(3201)});
    emit(ask.id,{kind:"progress",text:"  "});
    emit(settings.id,{kind:"progress",text:"the wrong operation"});
    emit(ask.id,{kind:"progress",text:"第一段建议。"});
    assert.deepEqual(output,["第一段建议。"]);
    ask.abandon();
    await fail;
    emit(ask.id,{kind:"progress",text:"late"});
    assert.deepEqual(output,["第一段建议。"]);
    emit(settings.id,{kind:"ok",data:stored});
    await settings.result;
  } finally {
    // Dispose settles both promises even when running this regression against the old bridge.
    settings.result.catch(() => {});
    bridge.dispose();
    await fail.catch(() => {});
  }
});

test("diagnostic preview binds the checked set and exact UTF-8 length without returning raw fields", async () => {
  const available = ["disk", "system"];
  assert.deepEqual(await reply("optimizer.context.status", {}, { available }), { available });
  await assert.rejects(reply("optimizer.context.status", {}, { available: ["disk", "disk"] }), /数据格式/);
  await assert.rejects(reply("optimizer.context.status", {}, { available, inventory: ["unexpected"] }), /数据格式/);
  const attachments = ["disk", "system"];
  const args = { revision: stored.revision, attachments };
  const text = "磁盘：<USER>\\示例\n概况 [已脱敏]";
  const contextHash = "a".repeat(64);
  const valid = { attachments, text, utf8Bytes: new TextEncoder().encode(text).length, contextHash };
  assert.deepEqual(await reply("optimizer.context.preview", args, valid), valid);
  for (const malformed of [
    { ...valid, attachments: ["disk"] },
    { ...valid, attachments: ["system", "disk"] },
    { ...valid, attachments: ["disk", "disk"] },
    { ...valid, contextHash: "A".repeat(64) },
    { ...valid, text: "文件".repeat(4096), utf8Bytes: 8192 },
    { ...valid, text: "\u0000", utf8Bytes: 1 },
    { ...valid, utf8Bytes: text.length },
    { ...valid, raw: "no raw body" },
  ]) await assert.rejects(reply("optimizer.context.preview", args, malformed), /数据格式/);
  assert.deepEqual(await reply("optimizer.context.discard", {}, { discarded: true }), { discarded: true });
  await assert.rejects(reply("optimizer.context.discard", {}, { discarded: false }), /数据格式/);
});

test("diagnostic turn labels only carry a valid set and never attach to a redacted question", async () => {
  const approved = { ...turn, attachments: ["disk", "startup"] };
  const attached = { ...optimizer, turns: [approved] };
  assert.deepEqual(await reply("optimizer.status", {}, attached), attached);
  const localFallback = { ...optimizer, turns: [{ ...approved, source: "local" }] };
  assert.deepEqual(await reply("optimizer.status", {}, localFallback), localFallback,
    "a local fallback is possible after a transmitted model request was not adopted");
  for (const changed of [
    { ...approved, source: "local", question: "［疑似凭据，内容未保留］" },
    { ...approved, attachments: ["disk", "disk"] },
    { ...approved, attachments: ["startup", "disk"] },
    { ...approved, attachments: ["files.recycle"] },
    { ...approved, attachments: [] },
  ]) await assert.rejects(reply("optimizer.status", {}, { ...optimizer, turns: [changed] }), /数据格式/);
});
