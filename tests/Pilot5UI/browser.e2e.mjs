import assert from "node:assert/strict";
import { existsSync } from "node:fs";
import { createRequire } from "node:module";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";

const { chromium } = createRequire(new URL("../../web/package.json", import.meta.url))("playwright-core");
const dist = process.env.FOLDERLENS_DIST ? resolve(process.env.FOLDERLENS_DIST) :
  fileURLToPath(new URL("../../web/dist-desktop/", import.meta.url));
const origin = "https://folderlens.example";
const edge = process.env.FOLDERLENS_BROWSER || [process.env["ProgramFiles(x86)"], process.env.ProgramFiles]
  .filter(Boolean).map(root => join(root, "Microsoft", "Edge", "Application", "msedge.exe")).find(existsSync);

const empty = { baseUrl: "", model: "", hasKey: false, configured: false, revision: "rev-empty" };
const remote = { baseUrl: "https://api.fixture.invalid/v1", model: "fixture-model", hasKey: true, configured: true, revision: "rev-remote" };
const local = { baseUrl: "http://127.0.0.1:12700/v1", model: "local-model", hasKey: false, configured: true, revision: "rev-local" };
const session = ({ baseUrl, model, configured, revision }, turns = [], notice) => ({
  baseUrl, model, configured, revision, skill: "只读建议", turns, ...(notice ? { notice } : {}),
});

let browser;
test.before(async () => {
  assert.ok(existsSync(join(dist, "desktop.html")), "build production desktop assets first");
  browser = await chromium.launch({ executablePath: edge, headless: true });
});
test.after(() => browser?.close());

async function boot(t, { width = 900, height = 600 } = {}) {
  const context = await browser.newContext({ viewport: { width, height }, reducedMotion: "reduce" });
  const external = [], errors = [];
  t.after(async () => {
    await context.close();
    assert.deepEqual(external, [], "AI pages must never connect to a provider directly");
    assert.deepEqual(errors, [], "uncaught UI errors");
  });
  await context.route("**/*", route => {
    const url = new URL(route.request().url());
    if (url.origin === origin && (url.pathname === "/desktop.html" || /^\/assets\/[\w.-]+$/.test(url.pathname))) {
      return route.fulfill({ path: join(dist, url.pathname.slice(1)) });
    }
    external.push(url.href);
    return route.abort();
  });
  const page = await context.newPage();
  page.setDefaultTimeout(5000);
  page.on("pageerror", error => errors.push(error.message));
  await page.addInitScript(() => {
    const requests = [];
    const host = new EventTarget();
    const emit = data => host.dispatchEvent(new MessageEvent("message", { data }));
    host.postMessage = m => {
      requests.push(m);
      const data = m.op === "desktop.prefs.get" ? { theme: "system" } : m.op === "desktop.prefs.set" ? { theme: m.args.theme }
        : m.op === "desktop.view" ? { page: m.args.page }
        : m.op === "home.overview" ? { drives: [], memory: { totalBytes: null, usedPercent: null }, windowsName: null }
        : m.op === "disk.info" ? { systemRoot: "H:\\", freeBytes: "300", totalBytes: "900" }
        : m.op === "optimizer.context.discard" ? { discarded: true } : undefined;
      if (data) queueMicrotask(() => emit({ v: 1, id: m.id, kind: "ok", data }));
    };
    Object.defineProperty(window.chrome, "webview", { value: host });
    window.p5Fixture = { requests, emit };
  });
  await page.goto(origin + "/desktop.html");
  await page.getByTestId("home-memory").waitFor();
  const T = id => page.getByTestId(id);
  const calls = op => page.evaluate(op => window.p5Fixture.requests.filter(x => !op || x.op === op), op);
  const request = async (op, index = 0) => {
    await page.waitForFunction(({ op, index }) => window.p5Fixture.requests.filter(x => x.op === op).length > index, { op, index });
    return (await calls(op))[index];
  };
  const emit = (call, data, kind = "ok") => page.evaluate(({ id, data, kind }) => {
    window.p5Fixture.emit({ v: 1, id, kind, ...(kind === "ok" ? { data } : { message: data }) });
  }, { id: call.id, data, kind });
  const progress = (call, text) => page.evaluate(({ id, text }) => {
    window.p5Fixture.emit({ v: 1, id, kind: "progress", text });
  }, { id: call.id, text });
  return { page, T, calls, request, emit, progress };
}

const focused = locator => locator.evaluate(element => element === document.activeElement);
const expectNoOverflow = page => page.evaluate(() => document.documentElement.scrollWidth <= innerWidth);

test("AI long conversation scrolls only the log; short-window composer and summary controls stay visible", async t => {
  const f = await boot(t, { width: 600, height: 400 });
  const { page, T, emit, request } = f;
  const turns = Array.from({ length: 12 }, (_, i) => ({
    question: "样本问题 " + (i + 1), answer: ("保留可滚动的完整文字。".repeat(120)) + "答复结尾 " + (i + 1), source: "model",
  }));
  await openOptimizer(f, session(remote, turns));
  await emit(await request("optimizer.context.status"), { available: ["disk", "startup", "apps", "network", "system"] });
  await T("optimizer-attachment-disk").waitFor();
  await T("optimizer-attachment-disk").check();
  const scroll = page.getByRole("log", { name: "优化会话" });
  const viewportBounds = async control => {
    const rect = await control.boundingBox();
    const { width, height } = page.viewportSize();
    assert.ok(rect && rect.y >= -1 && rect.x >= -1 && rect.width > 0 && rect.height > 0 &&
      rect.y + rect.height <= height + 1 && rect.x + rect.width <= width + 1,
      "control out of viewport " + JSON.stringify({ rect, width, height }));
    return rect;
  };
  for (const [width, height] of [[600, 400], [900, 600], [1280, 800]]) {
    await page.setViewportSize({ width, height });
    const question = T("optimizer-question");
    const send = T("optimizer-send");
    for (const control of [question, send, T("optimizer-attachments"), T("optimizer-context-preview")])
      await viewportBounds(control);
    const previous = await send.boundingBox();
    const positions = await scroll.evaluate(element => {
      const main = element.closest("main");
      element.scrollTop = 0;
      return { mainOverflow: main.scrollHeight - main.clientHeight, mainScroll: main.scrollTop,
        mainSize: main.clientHeight, header: main.querySelector(".ai-page-header").clientHeight,
        composer: main.querySelector(".ai-composer").clientHeight,
        logSize: element.clientHeight, logRange: element.scrollHeight - element.clientHeight };
    });
    assert.ok(positions.logSize >= 32 && positions.logRange > positions.logSize,
      `${width}×${height} has a useful conversation scroll pane: ${JSON.stringify(positions)}`);
    assert.ok(positions.mainOverflow <= 1 && positions.mainScroll === 0, "outer page must not be the scrolling surface");
    t.diagnostic(`${width}×${height}: transcript ${positions.logSize}px; outer scroll range ${positions.mainOverflow}px`);
    await scroll.evaluate(element => { element.scrollTop = element.scrollHeight; });
    assert.deepEqual(await send.boundingBox(), previous, "scrolling a long conversation must not move the composer");
    assert.ok(await expectNoOverflow(page));
  }
});

test("autonomous tool progress is structured, native labels only; cancelled work cannot enter the trace", async t => {
  const f = await boot(t, { width: 600, height: 400 });
  const { page, T, calls, emit, progress, request } = f;
  const auto = { ...session(remote), autoDiagnose: true, redactLocalNames: true };
  await openOptimizer(f, auto);
  const send = async (question, index) => {
    await T("optimizer-question").fill(question);
    await T("optimizer-send").click();
    const ask = await request("optimizer.ask", index);
    assert.deepEqual(ask.args, { revision: remote.revision, question });
    return ask;
  };
  const postTool = (call, tool, extra = {}) => page.evaluate(data => window.p5Fixture.emit(data),
    { v: 1, id: call.id, kind: "progress", tool, ...extra });
  const update = T("optimizer-tool-progress");
  const first = await send("第一条只读诊断", 0);
  await progress(first, "伪装为进度的模型正文");
  await postTool(first, { label: "电脑概况", command: "not a status field" });
  await postTool(first, { label: "未知的伪造工具标签" });
  assert.equal(await page.getByText("伪装为进度的模型正文", { exact: true }).count(), 0);
  assert.equal(await update.count(), 0);
  await postTool(first, { label: "电脑概况" });
  await update.filter({ hasText: "正在只读查看：电脑概况…" }).waitFor();
  assert.equal(await T("optimizer-stream").count(), 0, "structured native status is not a model preview");
  await postTool(first, { phase: "waiting", label: "目录占用" });
  assert.equal(await update.innerText(), "正在只读查看：电脑概况…", "mixed progress shape is ignored");
  await postTool(first, { phase: "waiting" });
  await update.filter({ hasText: "正在等待 AI 回复…" }).waitFor({ timeout: 3000 });
  assert.equal(await update.getByText("电脑概况", { exact: false }).count(), 0, "completed local work must not look active");
  await T("optimizer-cancel").click();
  await update.waitFor({ state: "hidden" });
  const cancel = await request("host.cancel");
  assert.deepEqual(cancel.args, { requestId: first.id });
  await postTool(first, { label: "目录占用" });
  await postTool(first, { phase: "waiting" });
  assert.equal(await update.count(), 0, "pending cancellation must not republish progress");
  await emit(cancel, { cancelled: true });
  const stale = { question: "第一条只读诊断", answer: "不应显示", source: "model", toolTrace: [
    { tool: "get_system_overview", label: "电脑概况", arguments: "{}", status: "ok", summary: "已经取消的记录" },
  ] };
  await emit(first, { ...auto, turns: [stale] });
  await T("optimizer-status").filter({ hasText: "已取消等待" }).waitFor();
  assert.equal(await T("optimizer-tool-trace").count(), 0);

  const second = await send("第二条只读诊断", 1);
  await postTool(first, { label: "电脑概况" });
  await postTool(first, { phase: "waiting" });
  assert.equal(await update.count(), 0, "a new turn never accepts stale structured progress");
  await postTool(second, { label: "目录占用" });
  await update.filter({ hasText: "正在只读查看：目录占用…" }).waitFor();
  await postTool(second, { phase: "waiting" });
  await update.filter({ hasText: "正在等待 AI 回复…" }).waitFor();
  const turns = [{ question: "第二条只读诊断", answer: "正常答复", source: "model", toolTrace: [
    { tool: "inspect_folder_sizes", label: "目录占用", arguments: "<img src='/tool-request.png'> C:\\", status: "ok", summary: "完整统计" },
    { tool: "get_temp_summary", label: "临时文件", arguments: "", status: "timeout", summary: "[不执行](https://fixture.invalid/tool)" },
  ] }];
  await emit(second, { ...auto, turns });
  await update.waitFor({ state: "hidden" });
  const trace = T("optimizer-tool-trace");
  await trace.waitFor();
  const summary = trace.locator("summary");
  assert.match(await summary.innerText(), /本轮 AI 只读查看了 1 项本机信息/);
  assert.equal(await trace.getAttribute("open"), null);
  assert.equal(await T("optimizer-tool-trace-item").first().isVisible(), false);
  await summary.press("Enter");
  assert.equal(await T("optimizer-tool-trace-item").count(), 2);
  assert.match(await T("optimizer-tool-trace-item").first().innerText(), /<img.*C:.*完整统计/s);
  assert.match(await T("optimizer-tool-trace-item").last().innerText(), /读取超时.*https:\/\/fixture.invalid/s);
  assert.equal(await trace.locator("a,img,button").count(), 0, "trace is inert text, not Markdown or a URL surface");
  assert.equal((await calls("optimizer.ask")).length, 2);
});

async function openSettings({ T, request, emit }, config, index = 0) {
  await T("nav-settings").click();
  await T("ai-settings-page").waitFor();
  await emit(await request("ai.config.get", index), config);
  await T("ai-base-url").waitFor();
}

async function openOptimizer({ T, request, emit }, status, index = 0) {
  await T("nav-optimizer").click();
  await T("optimizer-page").waitFor();
  await emit(await request("optimizer.status", index), status);
  await T("optimizer-question").waitFor();
}

test("updates only check on explicit click and render inert notes, never a browser URL", async t => {
  const f = await boot(t);
  const { page, T, request, calls, emit } = f;
  const base = { currentVersion: "4.2.7-preview.6", notes: null, canOpenReleasePage: false };
  const notes = "<img src='/hostile-notes.png'> **说明**\nhttps://untrusted.invalid/setup.exe";
  const available = { ...base, state: "available", latestVersion: "4.2.7", notes, canOpenReleasePage: true };
  await openSettings(f, empty);
  assert.equal((await calls("settings.update.check")).length, 0);
  assert.equal((await calls("settings.update.openReleasePage")).length, 0);
  assert.equal(await T("update-open-release").count(), 0);
  await T("update-check").click();
  const initial = await request("settings.update.check", 0);
  assert.deepEqual(initial.args, {});
  await T("update-status").getByText("正在检查更新…", { exact: true }).waitFor();
  assert.ok(await T("update-check").isDisabled());
  await emit(initial, { ...base, state: "unconfigured", latestVersion: null });
  await T("update-status").getByText("未配置更新源", { exact: true }).waitFor();
  assert.equal(await T("update-open-release").count(), 0);

  await T("update-check").click();
  const late = await request("settings.update.check", 1);
  await T("nav-disk").click();
  await T("disk-manual-path").waitFor();
  await openSettings(f, empty, 1);
  await emit(late, available);
  assert.equal(await T("update-open-release").count(), 0);
  assert.equal((await calls("settings.update.check")).length, 2);

  await T("update-check").click();
  await emit(await request("settings.update.check", 2), { ...base, state: "current", latestVersion: "4.2.7-preview.5" });
  await T("update-status").getByText("已是最新版本", { exact: true }).waitFor();
  assert.equal(await T("update-open-release").count(), 0);

  await T("update-check").click();
  await emit(await request("settings.update.check", 3), available);
  await T("update-notes").waitFor();
  assert.equal(await T("update-notes").textContent(), notes);
  assert.equal(await T("update-notes").locator("img,a,b,strong").count(), 0);
  assert.match(await T("update-version").textContent(), /新版本 4\.2\.7$/);
  assert.ok(await expectNoOverflow(page));
  assert.equal((await calls("settings.update.openReleasePage")).length, 0);
  await T("update-open-release").click();
  const open = await request("settings.update.openReleasePage");
  assert.deepEqual(open.args, {});
  await emit(open, { opened: true });
  await T("update-status").getByText("已请求在默认浏览器打开。", { exact: true }).waitFor();
  assert.equal((await calls("settings.update.check")).length, 4);
});

test("diagnostic settings require two approvals, lock the saved endpoint, and retain unsaved edits", async t => {
  const { page, T, calls, request, emit, ...rest } = await boot(t);
  const f = { T, request, emit, ...rest };
  const initial = { ...remote, autoDiagnose: false, redactLocalNames: true };
  await openSettings(f, initial);
  const badge = T("ai-diagnostic-mode");
  assert.equal(await badge.textContent(), "隐私模式（不自动读取）");
  await T("ai-model").fill("unsaved-model");
  await T("ai-base-url").fill("https://never-saved.invalid/v1");
  assert.ok(await badge.isDisabled(), "unsaved endpoint cannot be authorized");
  await T("ai-base-url").fill(initial.baseUrl);
  await badge.click();
  const confirmation = page.getByRole("dialog", { name: "开启自主诊断（只读）？" });
  await confirmation.waitFor();
  assert.ok(await focused(confirmation.getByRole("button", { name: "取消", exact: true })));
  assert.match(await confirmation.textContent(), /https:\/\/api\.fixture\.invalid\/v1.*不读取文件内容/);
  assert.ok(await T("ai-diagnostic-redact").isChecked());
  await confirmation.getByRole("button", { name: "取消", exact: true }).click();
  assert.deepEqual(await calls("ai.config.diagnostics"), []);
  await badge.click();
  await T("ai-diagnostic-redact").uncheck();
  await T("ai-diagnostic-unredacted").waitFor();
  await confirmation.getByRole("button", { name: "继续确认", exact: true }).click();
  const denied = await request("ai.config.diagnostics");
  assert.deepEqual(denied.args, { revision: initial.revision, autoDiagnose: true, redactLocalNames: false });
  assert.ok(await T("ai-config-save").isDisabled());
  assert.equal(await badge.textContent(), "隐私模式（不自动读取）", "renderer confirmation alone is not authority");
  await emit(denied, initial); // Native modal was cancelled.
  await T("ai-config-status").getByText("诊断模式未更改。", { exact: true }).waitFor();
  assert.equal(await T("ai-model").inputValue(), "unsaved-model");
  await badge.click();
  assert.ok(await T("ai-diagnostic-redact").isChecked());
  await confirmation.getByRole("button", { name: "继续确认", exact: true }).click();
  const confirmed = await request("ai.config.diagnostics", 1);
  assert.deepEqual(confirmed.args, { revision: initial.revision, autoDiagnose: true, redactLocalNames: true });
  await emit(confirmed, { ...initial, revision: "rev-granted", autoDiagnose: true });
  await badge.getByText("自主诊断（只读）", { exact: true }).waitFor();
  assert.equal(await T("ai-model").inputValue(), "unsaved-model");
  await badge.click();
  const managing = page.getByRole("dialog", { name: "管理自主诊断（只读）" });
  assert.ok(await focused(managing.getByRole("button", { name: "取消", exact: true })));
  await T("ai-diagnostic-redact").uncheck();
  await managing.getByRole("button", { name: "继续确认", exact: true }).click();
  const wrongEndpoint = await request("ai.config.diagnostics", 2);
  assert.deepEqual(wrongEndpoint.args, { revision: "rev-granted", autoDiagnose: true, redactLocalNames: false });
  await emit(wrongEndpoint, { ...local, revision: "different-endpoint-reply", autoDiagnose: true, redactLocalNames: false });
  await T("ai-config-status").getByText("AI 接口已变更，请重新读取后再设置。", { exact: true }).waitFor();
  await badge.click();
  assert.ok(await T("ai-diagnostic-redact").isChecked(), "foreign reply did not disable masking");
  await managing.getByRole("button", { name: "取消", exact: true }).click();
  assert.equal(await T("ai-model").inputValue(), "unsaved-model");
  assert.deepEqual((await calls()).filter(({ op }) => /^(optimizer\.ask|ai\.config\.(?:test|models|save))$/.test(op)), []);
});

test("optimizer mode preserves draft, revokes manual context, and cancels on navigation", async t => {
  const f = await boot(t);
  const { page, T, calls, request, emit } = f;
  const initial = { ...session(remote), autoDiagnose: false, redactLocalNames: true };
  await openOptimizer(f, initial);
  await emit(await request("optimizer.context.status"), { available: ["system"] });
  await T("optimizer-question").fill("暂未发送的草稿");
  await T("optimizer-attachment-system").check();
  await T("optimizer-context-preview").click();
  const preview = await request("optimizer.context.preview");
  const summary = "[基础系统概况]\nWindows=测试";
  await emit(preview, { attachments: ["system"], contextHash: "a".repeat(64), text: summary,
    utf8Bytes: new TextEncoder().encode(summary).length });
  await page.getByRole("button", { name: "使用此摘要", exact: true }).click();
  assert.ok(await T("optimizer-send").isEnabled());
  const badge = T("ai-diagnostic-mode");
  await badge.click();
  await page.getByRole("button", { name: "继续确认", exact: true }).click();
  const enabling = await request("ai.config.diagnostics");
  assert.ok(await T("optimizer-send").isDisabled());
  assert.equal(await T("optimizer-attachments").count(), 1, "no mode change before native response");
  await emit(enabling, { ...remote, revision: "rev-tools", autoDiagnose: true, redactLocalNames: true });
  await T("optimizer-autonomous-scope").waitFor();
  assert.equal(await T("optimizer-attachments").count(), 0);
  assert.equal(await T("optimizer-question").inputValue(), "暂未发送的草稿");
  assert.equal((await calls("optimizer.context.status")).length, 1, "active mode does not ask for manual attachment capabilities again");

  await badge.click();
  await T("ai-diagnostic-privacy").click();
  const disabling = await request("ai.config.diagnostics", 1);
  assert.deepEqual(disabling.args, { revision: "rev-tools", autoDiagnose: false, redactLocalNames: true });
  await emit(disabling, { ...remote, revision: "rev-privacy", autoDiagnose: false, redactLocalNames: true });
  await emit(await request("optimizer.context.status", 1), { available: ["system"] });
  await T("optimizer-attachments").waitFor();
  assert.equal(await T("optimizer-attachment-system").isChecked(), false);
  assert.equal(await T("optimizer-question").inputValue(), "暂未发送的草稿");

  await badge.click();
  await page.getByRole("button", { name: "继续确认", exact: true }).click();
  const cancelled = await request("ai.config.diagnostics", 2);
  await T("nav-settings").click();
  await T("ai-settings-page").waitFor();
  const cancel = await request("host.cancel");
  assert.deepEqual(cancel.args, { requestId: cancelled.id });
  await emit(cancel, { cancelled: true });
  await emit(cancelled, { ...remote, revision: "stale-after-navigation", autoDiagnose: true, redactLocalNames: true });
  const legacy = await request("ai.config.get");
  await emit(legacy, local);
  await T("ai-base-url").waitFor();
  assert.equal(await badge.textContent(), "隐私模式（不自动读取）");
  assert.ok(await badge.isDisabled(), "legacy host cannot initiate a risky change");
  assert.deepEqual(await calls("optimizer.ask"), []);
});

test("autonomous diagnostic protocol is saved explicitly and resets when editing the provider address", async t => {
  const f = await boot(t);
  const { T, request, calls, emit } = f;
  await openSettings(f, { ...remote, protocol: "auto" });
  const protocol = T("ai-tool-protocol");
  assert.equal(await protocol.inputValue(), "auto");
  await protocol.selectOption("responses");
  assert.deepEqual(await calls("ai.config.save"), []);
  await T("ai-config-save").click();
  const save = await request("ai.config.save");
  assert.deepEqual(save.args, {
    revision: remote.revision, baseUrl: remote.baseUrl, model: remote.model, protocol: "responses", keyAction: "keep",
  });
  await emit(save, { ...remote, revision: "rev-responses", protocol: "responses" });
  await T("ai-config-status").filter({ hasText: "已保存" }).waitFor();
  assert.equal(await protocol.inputValue(), "responses");
  await T("ai-base-url").fill(local.baseUrl);
  assert.equal(await protocol.inputValue(), "auto");
  await T("ai-base-url").fill(remote.baseUrl);
  assert.equal(await protocol.inputValue(), "responses");
  await protocol.selectOption("auto");
  await T("ai-config-save").click();
  const reset = await request("ai.config.save", 1);
  assert.equal(reset.args.protocol, "auto");
  assert.equal(reset.args.revision, "rev-responses");
  await emit(reset, { ...remote, revision: "rev-auto", protocol: "auto" });
  await T("ai-config-status").filter({ hasText: "已保存" }).waitFor();
  assert.deepEqual(await calls("ai.config.test"), []);
  assert.deepEqual(await calls("optimizer.ask"), []);
});

test("settings keep credentials out of display and bind reuse to the saved address", async t => {
  const f = await boot(t);
  const { page, T, request, calls, emit } = f;
  const key = "fixture-key-never-a-real-secret";
  await openSettings(f, empty);
  assert.equal(await T("nav-settings").getAttribute("aria-label"), "设置");
  assert.equal(await T("nav-settings").getAttribute("aria-current"), "page");
  assert.ok(await focused(page.getByRole("heading", { name: "设置", exact: true })));
  assert.equal(await T("ai-key").getAttribute("type"), "password");
  await T("ai-base-url").fill("http://api.fixture.invalid/v1");
  await T("ai-model").fill(remote.model);
  await T("ai-config-save").click();
  await T("ai-config-status").filter({ hasText: "HTTPS" }).waitFor();
  await T("ai-base-url").fill("https://api.fixture.invalid/v1");
  await T("ai-config-save").click();
  await T("ai-config-status").filter({ hasText: "API Key" }).waitFor();
  assert.deepEqual(await calls("ai.config.save"), []);
  await T("ai-key").fill(key);
  await T("ai-config-save").click();
  const save = await request("ai.config.save");
  assert.deepEqual(save.args, { revision: empty.revision, baseUrl: remote.baseUrl, model: remote.model, keyAction: "set", key });
  assert.equal(await T("ai-config-save").isDisabled(), true);
  await emit(save, remote);
  await T("ai-config-status").filter({ hasText: "已保存" }).waitFor();
  assert.equal(await T("ai-key").inputValue(), "");
  assert.ok(!(await page.locator("body").innerText()).includes(key));
  assert.deepEqual(await page.evaluate(() => [localStorage.length, sessionStorage.length]), [0, 0]);

  await T("ai-model").fill("fixture-follow-up");
  await T("ai-config-save").click();
  const update = await request("ai.config.save", 1);
  assert.deepEqual(update.args, { revision: remote.revision, baseUrl: remote.baseUrl, model: "fixture-follow-up", keyAction: "keep" });
  const updated = { ...remote, model: update.args.model, revision: "rev-second" };
  await emit(update, updated);
  await T("ai-config-status").filter({ hasText: "已保存" }).waitFor();
  await T("ai-base-url").fill("https://other.fixture.invalid/v1");
  await T("ai-config-save").click();
  await T("ai-config-status").filter({ hasText: "API Key" }).waitFor();
  assert.equal((await calls("ai.config.save")).length, 2, "the old key must not follow a changed remote address");

  await T("ai-base-url").fill("http://127.0.0.1:12700/v1/");
  await T("ai-model").fill(local.model);
  await T("ai-config-save").click();
  const loopback = await request("ai.config.save", 2);
  assert.deepEqual(loopback.args, { revision: updated.revision, baseUrl: local.baseUrl, model: local.model, keyAction: "remove" });
  await emit(loopback, local);
  await T("ai-config-status").filter({ hasText: "已保存" }).waitFor();
  const localFollowUp = { ...local, model: "local-follow-up", revision: "rev-local-follow-up" };
  await T("ai-model").fill(localFollowUp.model);
  await T("ai-config-save").click();
  const loopbackModelOnly = await request("ai.config.save", 3);
  assert.deepEqual(loopbackModelOnly.args, {
    revision: local.revision, baseUrl: local.baseUrl, model: localFollowUp.model, keyAction: "keep",
  }, "a keyless model-only update preserves same-address context and sends no Key");
  await emit(loopbackModelOnly, localFollowUp);
  await T("ai-config-status").filter({ hasText: "已保存" }).waitFor();
  await T("theme-toggle").focus();
  await T("theme-toggle").press("End");
  await T("theme-toggle").press("Enter");
  assert.equal(await page.locator("html").evaluate(node => node.classList.contains("dark")), true);
  await page.setViewportSize({ width: 600, height: 400 });
  assert.equal(await expectNoOverflow(page), true);
  await T("ai-config-remove").click();
  const dialog = page.getByRole("dialog", { name: "移除 API 配置？" });
  await dialog.waitFor();
  assert.ok(await focused(dialog.getByRole("button", { name: "取消", exact: true })));
  await page.keyboard.press("Escape");
  await dialog.waitFor({ state: "hidden" });
  assert.deepEqual(await calls("ai.config.clear"), []);
  await T("ai-config-remove").click();
  await dialog.getByRole("button", { name: "确认移除" }).click();
  const clear = await request("ai.config.clear");
  assert.deepEqual(clear.args, { revision: localFollowUp.revision });
  await emit(clear, { ...empty, revision: "rev-cleared" });
  await T("ai-config-status").filter({ hasText: "已移除" }).waitFor();
  assert.equal(await T("ai-base-url").inputValue(), "");
  assert.equal(await T("ai-key").inputValue(), "");
});

test("testing a saved API needs a cost confirmation and only sends the saved revision", async t => {
  const f = await boot(t);
  const { page, T, request, calls, emit } = f;
  await openSettings(f, remote);
  assert.equal(await T("ai-key").inputValue(), "");
  await T("ai-model").fill("draft-only");
  await T("ai-key").fill("unsaved-dummy-key");
  await T("ai-config-test").click();
  const dialog = page.getByRole("dialog", { name: "测试已保存连接？" });
  await dialog.waitFor();
  assert.match(await dialog.innerText(), /测试内容/);
  assert.match(await dialog.innerText(), /可能计费/);
  assert.match(await dialog.innerText(), /fixture-model/);
  assert.doesNotMatch(await dialog.innerText(), /draft-only|unsaved-dummy-key/);
  assert.deepEqual(await calls("ai.config.test"), []);
  assert.ok(await focused(dialog.getByRole("button", { name: "取消", exact: true })));
  await dialog.getByRole("button", { name: "确认测试" }).click();
  const connection = await request("ai.config.test");
  assert.deepEqual(connection.args, { revision: remote.revision });
  await T("ai-config-test-cancel").click();
  const cancel = await request("host.cancel");
  assert.deepEqual(cancel.args, { requestId: connection.id });
  await emit(cancel, { cancelled: true });
  await emit(connection, { tested: true, message: "不应显示的迟到成功" });
  await T("ai-config-status").filter({ hasText: "已取消等待" }).waitFor();
  assert.doesNotMatch(await page.locator("body").innerText(), /不应显示的迟到成功/);
  await T("ai-config-test").click();
  await dialog.getByRole("button", { name: "确认测试" }).click();
  await emit(await request("ai.config.test", 1), { tested: true, message: "测试连接成功。" });
  await T("ai-config-status").filter({ hasText: "测试连接成功" }).waitFor();
});

test("presets edit the form only; model discovery requires confirming the saved endpoint", async t => {
  const f = await boot(t);
  const { page, T, request, calls, emit } = f;
  await openSettings(f, remote);
  const endpoints = [
    ["deepseek", "https://api.deepseek.com/v1", "deepseek-chat"],
    ["openai", "https://api.openai.com/v1", "gpt-4.1-mini"],
    ["qwen", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-plus"],
    ["ollama", "http://127.0.0.1:11434/v1", ""],
    ["lm-studio", "http://127.0.0.1:1234/v1", ""],
  ];
  await T("ai-key").fill("unsaved-test-value");
  for (const [preset, url, defaultModel] of endpoints) {
    await T("ai-preset").selectOption(preset);
    assert.equal(await T("ai-base-url").inputValue(), url);
    assert.equal(await T("ai-key").inputValue(), "");
    assert.ok(await T("ai-model").getAttribute("placeholder"));
    assert.equal(await T("ai-model").inputValue(), defaultModel);
    const toolHint = T("ai-model-tool-hint");
    assert.equal(await toolHint.count(), preset === "openai" ? 1 : 0);
    if (preset === "openai") {
      assert.match(await toolHint.innerText(), /gpt-4\.1-mini.*gpt-4o.*chatgpt-4o-latest.*不支持/s);
      assert.equal(await T("ai-model").getAttribute("aria-describedby"), "ai-model-tool-hint");
    }
    if (defaultModel) {
      await T("ai-model").fill(defaultModel + "-override");
      assert.equal(await T("ai-model").inputValue(), defaultModel + "-override");
    }
    assert.equal(await T("ai-models").isDisabled(), true, "an unsaved address must not query a different endpoint");
  }
  await T("ai-preset").selectOption("custom");
  assert.equal(await T("ai-base-url").inputValue(), endpoints.at(-1)[1]);
  assert.deepEqual((await calls()).filter(m => /^ai\.config\.(?!get)/.test(m.op)), []);

  await T("ai-base-url").fill(remote.baseUrl);
  await T("ai-models").click();
  const dialog = page.getByRole("dialog", { name: "获取模型列表？" });
  await dialog.waitFor();
  assert.ok((await dialog.innerText()).includes("GET " + remote.baseUrl + "/models"));
  assert.ok(await focused(dialog.getByRole("button", { name: "取消", exact: true })));
  await page.keyboard.press("Escape");
  await dialog.waitFor({ state: "hidden" });
  assert.deepEqual(await calls("ai.config.models"), []);
  await T("ai-models").click();
  await dialog.getByRole("button", { name: "确认获取", exact: true }).click();
  const discover = await request("ai.config.models");
  assert.deepEqual(discover.args, { revision: remote.revision });
  await emit(discover, { models: ["fixture-first", "fixture-second",
    ...Array.from({ length: 298 }, (_, index) => "fixture-model-" + index)] });
  const candidates = T("ai-models-list");
  await candidates.waitFor();
  assert.equal(await candidates.locator("option").count(), 301, "includes the unselected placeholder");
  await candidates.selectOption("fixture-second");
  assert.equal(await T("ai-model").inputValue(), "fixture-second");
  assert.ok(await T("ai-config-test").isDisabled(), "a different model selected from the list must be saved first");
  assert.deepEqual(await calls("ai.config.save"), []);
  await T("ai-preset").selectOption("ollama");
  assert.equal(await candidates.count(), 0, "models from an old destination do not follow a preset");

  await T("ai-base-url").fill(remote.baseUrl);
  await T("ai-models").click();
  await dialog.getByRole("button", { name: "确认获取", exact: true }).click();
  await emit(await request("ai.config.models", 1), "测试：服务不支持模型列表。", "error");
  await T("ai-config-status").filter({ hasText: "手动" }).waitFor();
  await T("ai-model").fill("manual-model");
  assert.equal(await T("ai-model").inputValue(), "manual-model");
});

test("AI setup can save an endpoint before discovering and activating a model", async t => {
  const f = await boot(t);
  const { page, T, request, calls, emit } = f;
  await openSettings(f, { ...empty, canListModels: false });
  const phase = { ...local, model: "", revision: "rev-endpoint", configured: false, canListModels: true };
  const activated = { ...phase, model: "user-picked", revision: "rev-activated", configured: true };
  await T("ai-base-url").fill(phase.baseUrl);
  assert.ok(await T("ai-models").isDisabled());
  assert.ok(await T("ai-config-test").isDisabled());
  await T("ai-config-save").click();
  const save = await request("ai.config.save");
  assert.deepEqual(save.args, { baseUrl: phase.baseUrl, revision: empty.revision, model: "", keyAction: "remove" });
  await emit(save, phase);
  assert.equal((await calls("ai.config.models")).length, 0);
  assert.equal((await calls("ai.config.test")).length, 0);
  assert.equal(await T("ai-key").inputValue(), "");
  assert.ok(await T("ai-config-test").isDisabled());
  await T("ai-models").click();
  const dialog = page.getByRole("dialog", { name: "获取模型列表？" });
  await dialog.getByText("GET " + phase.baseUrl + "/models", { exact: true }).waitFor();
  assert.equal((await calls("ai.config.models")).length, 0);
  await dialog.getByRole("button", { name: "确认获取" }).click();
  const discover = await request("ai.config.models");
  assert.deepEqual(discover.args, { revision: phase.revision });
  await emit(discover, { models: [activated.model] });
  await T("ai-models-list").selectOption(activated.model);
  await T("ai-model-unsaved").filter({ hasText: "保存配置" }).waitFor();
  assert.ok(await T("ai-config-test").isDisabled());
  assert.equal((await calls("ai.config.save")).length, 1);
  assert.equal((await calls("ai.config.models")).length, 1);
  assert.equal((await calls("ai.config.test")).length, 0);
  await T("ai-config-save").click();
  const enable = await request("ai.config.save", 1);
  assert.deepEqual(enable.args, { baseUrl: phase.baseUrl, revision: phase.revision, model: activated.model, keyAction: "keep" });
  await emit(enable, activated);
  await T("ai-config-test").click();
  const testDialog = page.getByRole("dialog", { name: "测试已保存连接？" });
  await testDialog.getByText(activated.model, { exact: true }).waitFor();
  await testDialog.getByRole("button", { name: "确认测试" }).click();
  const probe = await request("ai.config.test");
  assert.deepEqual(probe.args, { revision: activated.revision });
  await emit(probe, { tested: true, message: "连接成功。" });
  await T("ai-config-status").filter({ hasText: "连接成功" }).waitFor();
});

test("unconfigured optimization offers an intentional local turn and draft survives navigation", async t => {
  const f = await boot(t);
  const { page, T, request, calls, emit } = f;
  await openOptimizer(f, session(empty));
  const optimizer = T("optimizer-page");
  assert.ok(await focused(page.getByRole("heading", { name: "AI 优化", exact: true })));
  assert.match(await optimizer.innerText(), /不会读取.*文件.*进程/);
  await optimizer.getByRole("button", { name: /突然重启/ }).click();
  const question = await T("optimizer-question").inputValue();
  assert.match(question, /突然重启/);
  assert.deepEqual(await calls("optimizer.ask"), []);
  await T("optimizer-settings").press("Enter");
  await T("ai-settings-page").waitFor();
  await emit(await request("ai.config.get"), empty);
  await T("ai-config-back").press("Enter");
  await emit(await request("optimizer.status", 1), session(empty));
  assert.equal(await T("optimizer-question").inputValue(), question);
  await T("optimizer-send").press("Enter");
  const ask = await request("optimizer.ask");
  assert.deepEqual(ask.args, { revision: empty.revision, question });
  const answer = "先保存工作，请不要反复强制关机。";
  await emit(ask, session(empty, [{ question, answer, source: "local" }]));
  await T("optimizer-answer").filter({ hasText: answer }).waitFor();
  await optimizer.getByText("本地分流", { exact: true }).waitFor();
  assert.equal(await T("optimizer-question").inputValue(), "");
  assert.deepEqual((await calls()).map(m => m.op).filter(x => /^(home|files|disk|apps|temp|startup|network)\./.test(x)),
    ["home.overview"], "only the landing overview was read; optimizer did not read or operate original modules");
});

test("safe Markdown formats model text without active content, and clear stops a pending turn", async t => {
  const f = await boot(t);
  const { page, T, request, calls, emit } = f;
  await openOptimizer(f, session(remote));
  const optimizer = T("optimizer-page");
  assert.match(await optimizer.innerText(), /api\.fixture\.invalid\/v1/);
  assert.match(await optimizer.innerText(), /fixture-model/);
  assert.match(await optimizer.innerText(), /本条问题.*本会话近期.*模型问答/);
  const question = "最近开机很慢，怎么办？";
  await T("optimizer-question").fill(question);
  await T("optimizer-send").click();
  const ask = await request("optimizer.ask");
  assert.deepEqual(ask.args, { revision: remote.revision, question });
  assert.ok(await T("optimizer-send").isDisabled());
  const answer = "### 排查开机\n\n1. 查找 **关键现象**\n2. 对比 *预期记录*\n\n> 保留最近记录。\n\n- 仅查看 `ms-settings:`\n\n" +
    "<b>这不是 HTML</b>\n[外部链接](https://outside.fixture.invalid/link)\n<img src='https://outside.fixture.invalid/pixel'>\n" + "x".repeat(1200);
  const history = [{ question, answer, source: "model" }];
  await emit(ask, session(remote, history));
  const formatted = T("optimizer-answer");
  await formatted.getByRole("heading", { name: "排查开机", level: 3 }).waitFor();
  assert.equal(await formatted.locator("ol > li").count(), 2);
  assert.equal(await formatted.locator("ul > li").count(), 1);
  assert.equal(await formatted.locator("strong").innerText(), "关键现象");
  assert.equal(await formatted.locator("em").innerText(), "预期记录");
  assert.equal(await formatted.locator("blockquote").innerText(), "保留最近记录。");
  assert.equal(await formatted.locator("code").innerText(), "ms-settings:");
  assert.match(await formatted.innerText(), /<b>这不是 HTML<\/b>/);
  assert.match(await formatted.innerText(), /https:\/\/outside\.fixture\.invalid\/link/);
  await optimizer.getByText("模型回复", { exact: true }).waitFor();
  assert.equal(await formatted.locator("a, img, b, script, iframe, button").count(), 0);
  assert.equal(await expectNoOverflow(page), true);

  await T("optimizer-question").fill("追问：应该先看哪个现象？");
  await T("optimizer-send").click();
  const next = await request("optimizer.ask", 1);
  assert.deepEqual(next.args, { revision: remote.revision, question: "追问：应该先看哪个现象？" });
  await T("optimizer-clear").click();
  const dialog = page.getByRole("dialog", { name: "清空会话？" });
  await dialog.waitFor();
  assert.ok(await focused(dialog.getByRole("button", { name: "取消", exact: true })));
  await page.keyboard.press("Escape");
  await dialog.waitFor({ state: "hidden" });
  assert.deepEqual(await calls("optimizer.reset"), []);
  await T("optimizer-clear").click();
  await dialog.getByRole("button", { name: "确认清空" }).click();
  const reset = await request("optimizer.reset");
  assert.deepEqual(reset.args, {});
  const cancel = await request("host.cancel");
  assert.deepEqual(cancel.args, { requestId: next.id });
  await emit(cancel, { cancelled: true });
  await emit(next, session(remote, [...history, { question: next.args.question, answer: "迟到的旧问题", source: "model" }]));
  await emit(reset, session(remote));
  await T("optimizer-status").filter({ hasText: "已清空会话" }).waitFor();
  assert.equal(await T("optimizer-answer").count(), 0);
  assert.equal(await T("optimizer-question").inputValue(), "");
  assert.doesNotMatch(await optimizer.innerText(), /迟到的旧问题/);
});

test("streaming follows only a bottom-pinned reader, and cancel immediately drops the draft bubble", async t => {
  const f = await boot(t);
  const { T, page, request, emit, progress } = f;
  await openOptimizer(f, session(remote));
  const question = "最近出现启动缓慢。";
  const log = page.getByRole("log", { name: "优化会话" });
  const bubble = T("optimizer-stream");
  const atBottom = () => page.waitForFunction(() => {
    const el = document.querySelector('[role="log"]');
    return el && el.scrollHeight > el.clientHeight && el.scrollHeight - el.clientHeight - el.scrollTop <= 24;
  });
  await T("optimizer-question").fill(question);
  await T("optimizer-send").click();
  const ask = await request("optimizer.ask");
  await bubble.waitFor();
  const paragraph = "先查看一项可观察的记录，不要自动执行其他操作。";
  let text = "### 第一段\n\n" + (`- ${paragraph}\n`).repeat(25);
  await progress(ask, text);
  await bubble.getByRole("heading", { name: "第一段" }).waitFor();
  await atBottom();
  assert.equal(await T("optimizer-stream-cursor").evaluate(el => getComputedStyle(el).animationName), "none");
  assert.equal(await T("optimizer-turn").count(), 0);
  await log.evaluate(el => { el.scrollTop = 0; });
  await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
  text += "\n### 后续段落\n\n" + (`- ${paragraph}\n`).repeat(20);
  await progress(ask, text);
  await bubble.getByRole("heading", { name: "后续段落" }).waitFor({ state: "attached" });
  assert.equal(await log.evaluate(el => el.scrollTop), 0);
  await emit(ask, session(remote, [{ question, answer: text, source: "model" }]));
  await bubble.waitFor({ state: "detached" });
  await T("optimizer-answer").waitFor();
  assert.equal(await log.evaluate(el => el.scrollTop), 0, "the final answer does not jump a reader back to the bottom");

  await T("optimizer-question").fill("第二次问题");
  await T("optimizer-send").click();
  const second = await request("optimizer.ask", 1);
  await progress(second, "**仅预览的第二轮**");
  await bubble.getByText("仅预览的第二轮").waitFor({ state: "attached" });
  await T("optimizer-cancel").click();
  await bubble.waitFor({ state: "detached" });
  const cancel = await request("host.cancel");
  await progress(second, "不应出现的迟到分片");
  await emit(cancel, { cancelled: true });
  await emit(second, session(remote));
  await T("optimizer-status").filter({ hasText: "已取消等待" }).waitFor();
  assert.equal(await T("optimizer-turn").count(), 1);
  assert.equal(await bubble.count(), 0);
});

test("accepted cancellation suppresses a racing reply; stale destination changes never re-send the draft", async t => {
  const f = await boot(t);
  const { T, request, emit, calls } = f;
  await openOptimizer(f, session(remote));
  const draft = "慢了好几天。";
  await T("optimizer-question").fill(draft);
  await T("optimizer-send").click();
  const first = await request("optimizer.ask");
  await T("optimizer-cancel").click();
  const cancel = await request("host.cancel");
  await emit(first, session(remote, [{ question: draft, answer: "迟到模型消息", source: "model" }]));
  await emit(cancel, { cancelled: true });
  await T("optimizer-status").filter({ hasText: "不会撤回" }).waitFor();
  assert.equal(await T("optimizer-answer").count(), 0);
  assert.equal(await T("optimizer-question").inputValue(), draft);

  await T("optimizer-send").click();
  const second = await request("optimizer.ask", 1);
  await emit(second, session(local, [], "API 配置已变更。"));
  await T("optimizer-status").filter({ hasText: "配置已变更" }).waitFor();
  assert.match(await T("optimizer-page").innerText(), /127\.0\.0\.1:12700\/v1/);
  assert.equal(await T("optimizer-question").inputValue(), draft);
  assert.equal((await calls("optimizer.ask")).length, 2);

  await T("nav-disk").click();
  await openOptimizer(f, session(local, [{ question: "旧问题", answer: "先记录现象。", source: "local" }]), 1);
  await T("optimizer-answer").filter({ hasText: "先记录现象" }).waitFor();
  assert.equal(await T("optimizer-question").inputValue(), draft);
});
test("second example offers offline startup guidance and only opens Startup on click", async t => {
  const f = await boot(t);
  const { T, request, emit, calls, page } = f;
  await openOptimizer(f, session(empty));
  const initialViews = (await calls("desktop.view")).length;
  const question = "开机后电脑很卡，想看看哪些软件开机自启了。";
  const example = page.locator('[aria-label="问题示例"]').getByRole("button").nth(1);
  assert.equal(await example.innerText(), question);
  await example.click();
  assert.equal(await T("optimizer-question").inputValue(), question);
  assert.deepEqual(await calls("optimizer.ask"), []);
  assert.equal((await calls("desktop.view")).length, initialViews);
  assert.equal(await T("optimizer-send").innerText(), "获取本地建议");
  await T("optimizer-send").click();
  const ask = await request("optimizer.ask");
  assert.deepEqual(ask.args, { revision: empty.revision, question });
  const answer = "本机离线建议 · 未读取设备、未改动\n\n开机慢\n1. 记下最慢的阶段。\n2. 在「开机启动」只看已开启的项。\n3. 先别关开关。\n\n本条未发送。可在「设置 → AI 助手配置」接入自己的 AI 服务。";
  await emit(ask, { ...session(empty, [{ question, answer, source: "local" }]), suggestedView: "startup" });
  const guidance = T("optimizer-answer");
  await guidance.filter({ hasText: "设置 → AI 助手配置" }).waitFor();
  assert.deepEqual((await guidance.textContent()).split("\n").filter(line => /^[1-3]\. /.test(line)).map(line => line[0]), ["1", "2", "3"]);
  const tool = T("optimizer-open-tool");
  await tool.waitFor();
  assert.equal(await tool.innerText(), "打开开机启动");
  assert.equal((await calls("desktop.view")).length, initialViews);
  assert.equal((await calls("startup.list")).length, 0);
  assert.equal((await calls("optimizer.context.preview")).length, 0);
  await tool.click();
  await page.getByRole("main", { name: "开机启动", exact: true }).waitFor();
  assert.deepEqual((await calls("desktop.view")).slice(initialViews).map(m => m.args), [{ page: "startup" }]);
});

test("offline tool entry remains manual and local protections cannot offer it", async t => {
  const f = await boot(t);
  const { T, request, emit, calls, page } = f;
  await openOptimizer(f, session(empty));
  const initialViews = (await calls("desktop.view")).length;
  const question = "磁盘空间快用完了，我想先弄清原因。";
  const answer = "本机离线建议 · 未读取设备、未改动\n\n磁盘空间\n1. 确认哪个盘快满。\n2. 核对较大的目录。\n3. 先不删除。";
  const guidance = { question, answer, source: "local" };
  const send = T("optimizer-send");
  const button = T("optimizer-open-tool");
  const prompt = async (value, index, turns, suggestedView = "disk") => {
    await T("optimizer-question").fill(value);
    await send.click();
    const ask = await request("optimizer.ask", index);
    assert.deepEqual(ask.args, { revision: empty.revision, question: value });
    await emit(ask, { ...session(empty, turns), suggestedView });
  };

  await prompt(question, 0, [guidance]);
  await T("optimizer-answer").filter({ hasText: "本机离线建议" }).waitFor();
  await button.waitFor();
  assert.equal(await button.innerText(), "打开磁盘占用");
  assert.equal((await calls("desktop.view")).length, initialViews);
  assert.deepEqual((await calls()).map(m => m.op).filter(x => /^(home|files|disk|apps|temp|startup|network)\./.test(x)), ["home.overview"]);
  assert.deepEqual(await calls("optimizer.context.preview"), []);

  const urgent = { question: "硬盘异响了", answer: "疑似存储故障。停止额外读写。未发送。", source: "local" };
  await prompt(urgent.question, 1, [guidance, urgent]); // defensive UI test: inconsistent injected tool
  await T("optimizer-answer").filter({ hasText: "停止额外读写" }).waitFor();
  assert.equal(await button.count(), 0);

  await prompt(question, 2, [guidance, urgent, guidance]);
  await button.waitFor();
  assert.equal(await T("optimizer-turn").first().getByTestId("optimizer-open-tool").count(), 0);
  assert.equal((await calls("desktop.view")).length, initialViews);
  await button.press("Enter");
  await page.getByRole("main", { name: "磁盘占用", exact: true }).waitFor();
  assert.deepEqual((await calls("desktop.view")).slice(initialViews).map(m => m.args), [{ page: "disk" }]);
  assert.deepEqual(await calls("disk.scan"), []);
});
test("a model handoff opens one existing tool on click without scanning or dropping history", async t => {
  const f = await boot(t);
  const { T, request, emit, calls, page } = f;
  await openOptimizer(f, session(remote));
  const initialViews = (await calls("desktop.view")).length;
  const question = "我想先看磁盘占用。";
  await T("optimizer-question").fill(question);
  await T("optimizer-send").click();
  const ask = await request("optimizer.ask");
  const reply = { question, answer: "可以先看磁盘占用，再决定下一步。", source: "model" };
  const status = { ...session(remote, [reply]), suggestedView: "disk" };
  await emit(ask, status);
  const button = T("optimizer-open-tool");
  await button.waitFor();
  assert.equal(await button.innerText(), "打开磁盘占用");
  assert.equal((await calls("desktop.view")).length, initialViews);
  assert.deepEqual(await calls("disk.scan"), []);

  await button.press("Enter");
  await page.getByRole("main", { name: "磁盘占用", exact: true }).waitFor();
  assert.deepEqual((await calls("desktop.view")).slice(initialViews).map(m => m.args), [{ page: "disk" }]);
  assert.deepEqual(await calls("disk.scan"), []);
  await openOptimizer(f, status, 1);
  await T("optimizer-answer").filter({ hasText: reply.answer }).waitFor();

  await T("optimizer-question").fill("现在突然看到蓝屏了。");
  await T("optimizer-send").click();
  await button.waitFor({ state: "hidden" });
  const localTurn = { question: "现在突然看到蓝屏了。", answer: "先保存工作，不要反复强制重启。", source: "local" };
  await emit(await request("optimizer.ask", 1), { ...session(remote, [reply, localTurn]), suggestedView: "disk" });
  await T("optimizer-answer").filter({ hasText: localTurn.answer }).waitFor();
  assert.equal(await button.count(), 0, "a tool suggestion cannot be attached to a local risk response");
});

test("diagnostic attachments are opt-in and one-round; previews are verbatim and stale sets cannot send", async t => {
  const f = await boot(t, { width: 600, height: 400 });
  const { page, T, request, calls, emit } = f;
  await openOptimizer(f, session(remote));
  const availability = await request("optimizer.context.status");
  assert.deepEqual(availability.args, {});
  await emit(availability, { available: ["system", "disk"] });
  const group = T("optimizer-attachments");
  const disk = T("optimizer-attachment-disk"), system = T("optimizer-attachment-system");
  const send = T("optimizer-send"), preview = T("optimizer-context-preview");
  await disk.waitFor();
  assert.equal(await group.getByRole("checkbox", { checked: true }).count(), 0);
  assert.equal(await T("optimizer-attachment-startup").isDisabled(), true);
  assert.deepEqual(await calls("optimizer.context.preview"), []);
  assert.deepEqual(await calls("optimizer.context.discard"), []);
  assert.equal(await expectNoOverflow(page), true);

  const ordinaryQuestion = "先聊聊电脑为什么会卡。";
  await T("optimizer-question").fill(ordinaryQuestion);
  await send.click();
  const plain = await request("optimizer.ask");
  assert.deepEqual(plain.args, { revision: remote.revision, question: ordinaryQuestion });
  const first = { question: ordinaryQuestion, answer: "请先看具体发生时机。", source: "model" };
  await emit(plain, session(remote, [first]));
  await T("optimizer-answer").filter({ hasText: first.answer }).waitFor();
  assert.equal(await T("optimizer-turn-attachments").count(), 0);

  const question = "根据选定摘要分析。";
  await T("optimizer-question").fill(question);
  await disk.check();
  assert.equal(await send.isDisabled(), true);
  assert.deepEqual(await calls("optimizer.context.preview"), []);
  await preview.click();
  const pending = await request("optimizer.context.preview");
  assert.deepEqual(pending.args, { revision: remote.revision, attachments: ["disk"] });
  await system.check();
  assert.deepEqual((await request("optimizer.context.discard")).args, {});
  const makePreview = (attachments, text, letter) => ({
    attachments, text, contextHash: letter.repeat(64), utf8Bytes: new TextEncoder().encode(text).length,
  });
  await emit(pending, makePreview(["disk"], "无效的旧摘要。", "a"));
  const dialog = page.getByRole("dialog", { name: "预览将发送的脱敏摘要" });
  assert.equal(await dialog.count(), 0, "late preview must not reopen");
  assert.equal(await send.isDisabled(), true);
  const exact = [
    "[磁盘占用摘要]",
    '扫描根目录="C:\\\\Users\\\\<USER>\\\\私有样本"；盘符可用字节=未知',
    '最大子项 名称="大文件夹"；逻辑字节=4096',
    '最大子项 名称="项目文件"；逻辑字节=42',
    "",
    "  **只显示原文** <img src='https://outside.fixture.invalid/pixel'>",
    "[基础系统概况]",
    'Windows="Windows 10.0 (构建 22631)"；逻辑处理器=8',
    "[软件列表摘要]",
    '软件 名称="非响应模块条目"；发布者=未知',
    "[已脱敏]",
  ].join("\n");
  const joint = makePreview(["disk", "system"], exact, "b");
  await preview.click();
  const next = await request("optimizer.context.preview", 1);
  assert.deepEqual(next.args, { revision: remote.revision, attachments: ["disk", "system"] });
  await emit(next, joint);
  await dialog.waitFor();
  assert.ok(await focused(dialog.getByRole("button", { name: "取消", exact: true })));
  const summary = T("optimizer-context-summary");
  assert.match(await summary.innerText(), /将附带/);
  assert.match(await summary.innerText(), /磁盘摘要.*扫描位置与磁盘容量.*2 个较大的项目/s);
  assert.match(await summary.innerText(), /系统概况.*Windows 版本与硬件概况/s);
  assert.doesNotMatch(await summary.innerText(), /对比增长项|固定盘剩余占比|软件列表|私有样本|项目文件|非响应模块条目/);
  assert.equal(await T("optimizer-context-text").isVisible(), false);
  assert.equal(await expectNoOverflow(page), true);
  const disclosure = dialog.getByText("查看将发送的完整脱敏原文", { exact: true });
  const beforeDisclosure = (await calls()).length;
  await page.keyboard.press("Shift+Tab");
  assert.ok(await focused(disclosure), "keyboard can reach the closed disclosure from Cancel");
  await page.keyboard.press("Enter");
  await T("optimizer-context-text").waitFor({ state: "visible" });
  assert.equal((await calls()).length, beforeDisclosure, "expanding never invokes the host");
  assert.equal(await T("optimizer-context-text").textContent(), exact);
  assert.match(await T("optimizer-context-bytes").innerText(), new RegExp(String(joint.utf8Bytes)));
  assert.equal(await T("optimizer-context-text").locator("img, a, b, strong").count(), 0);
  assert.equal((await calls("optimizer.ask")).length, 1, "preview is not send");
  assert.equal((await calls("optimizer.context.preview")).length, 2, "expanding doesn't request another preview");
  await page.keyboard.press("Escape");
  assert.equal(await send.isDisabled(), true);
  await preview.click();
  await emit(await request("optimizer.context.preview", 2), joint);
  await dialog.waitFor();
  assert.equal(await T("optimizer-context-text").isVisible(), false, "each new preview starts collapsed");
  await dialog.getByRole("button", { name: "使用此摘要", exact: true }).click();
  await send.click();
  const attached = await request("optimizer.ask", 1);
  assert.deepEqual(attached.args, { revision: remote.revision, question, attachments: ["disk", "system"], contextHash: joint.contextHash });
  const second = { question, answer: "按这份快照核查。", source: "model", attachments: ["disk", "system"] };
  await emit(attached, session(remote, [first, second]));
  await T("optimizer-turn-attachments").filter({ hasText: /磁盘摘要.*系统概况/ }).waitFor();
  assert.equal(await group.getByRole("checkbox", { checked: true }).count(), 0);

  await T("optimizer-question").fill("硬盘开始异响，后来找不到盘。");
  await disk.check();
  await preview.click();
  const ref = await request("optimizer.context.preview", 3);
  const single = makePreview(["disk"], "磁盘摘要", "c");
  await emit(ref, single);
  await dialog.getByRole("button", { name: "使用此摘要", exact: true }).click();
  await send.click();
  const guarded = await request("optimizer.ask", 2);
  const third = { question: guarded.args.question, answer: "先停止额外读写。", source: "local" };
  await emit(guarded, session(remote, [first, second, third]));
  await T("optimizer-answer").filter({ hasText: third.answer }).waitFor();
  assert.equal(await T("optimizer-turn").last().getByTestId("optimizer-turn-attachments").count(), 0);
  assert.equal(await group.getByRole("checkbox", { checked: true }).count(), 0);
  await T("optimizer-question").fill("继续。");
  await send.click();
  const followUp = await request("optimizer.ask", 3);
  assert.deepEqual(followUp.args, { revision: remote.revision, question: "继续。" });
  await emit(followUp, session(remote, [first, second, third]));
  await disk.check();
  await preview.click();
  const beforeClear = await request("optimizer.context.preview", 4);
  await T("optimizer-clear").click();
  const clear = page.getByRole("dialog", { name: "清空会话？" });
  await clear.waitFor();
  await emit(beforeClear, single);
  assert.equal(await dialog.count(), 0, "a pending preview cannot create a second dialog while clearing");
  await clear.getByRole("button", { name: "确认清空", exact: true }).click();
  await emit(await request("optimizer.reset"), session(remote));
  await T("optimizer-status").filter({ hasText: "已清空会话" }).waitFor();
  assert.equal(await group.getByRole("checkbox", { checked: true }).count(), 0);
  assert.equal(await T("optimizer-turn-attachments").count(), 0);
});
