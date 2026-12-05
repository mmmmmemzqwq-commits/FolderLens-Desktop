import assert from "node:assert/strict";
import { existsSync } from "node:fs";
import { join, resolve, sep } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import test from "node:test";
import { chromium } from "playwright-core";

const desktopUrl = "https://folderlens.example/desktop.html";
const dist = process.env.FOLDERLENS_DIST ? pathToFileURL(resolve(process.env.FOLDERLENS_DIST) + sep) :
  new URL("../dist-desktop/", import.meta.url);
const edge = process.env.FOLDERLENS_BROWSER || [
  process.env["ProgramFiles(x86)"],
  process.env.ProgramFiles,
].filter(Boolean).map((p) => join(p, "Microsoft", "Edge", "Application", "msedge.exe")).find(existsSync);

const rootPath = "D:\\reports";
const file = (id = "artifact") => ({
  id, name: "archive.zip", kind: "file", fullPath: rootPath + "\\archive.zip",
  bytes: "7350012", quality: "complete", status: "完整", canBrowse: false, canLocate: true,
});
const folder = {
  id: "assets", name: "素材", kind: "folder", fullPath: rootPath + "\\素材",
  bytes: "2400300", quality: "partial", status: "部分可读", canBrowse: true, canLocate: false,
};
const denied = {
  id: "locked", name: "受限", kind: "folder", fullPath: rootPath + "\\受限",
  bytes: null, quality: "unknown", status: "无法读取", canBrowse: false, canLocate: false,
};
const results = (scanId, changes = {}) => ({
  scanId, rootPath, path: rootPath, rows: [denied, folder, file()], notice: "部分内容无法读取。",
  volumeFreeBytes: "550000000500", volumeTotalBytes: "960000000000", ...changes,
});
const overview = {
  drives: [
    { root: "C:\\", label: "系统卷", freeBytes: "149", totalBytes: "1000", isSystem: true },
    { root: "D:\\", label: "工作卷", freeBytes: "150", totalBytes: "1000", isSystem: false },
    { root: "E:\\", label: null, freeBytes: null, totalBytes: null, isSystem: false },
  ],
  memory: { totalBytes: "17179869184", usedPercent: 63 },
  windowsName: "Windows 11",
};

let browser;
test.before(async () => {
  assert.ok(existsSync(new URL("desktop.html", dist)), "build the dedicated desktop entry before running browser checks");
  browser = await chromium.launch({ executablePath: edge, headless: true });
});
test.after(() => browser?.close());

async function browserPage(t, withHost) {
  const context = await browser.newContext({ viewport: { width: 900, height: 600 } });
  const unexpectedRequests = [];
  const pageErrors = [];
  t.after(async () => {
    await context.close();
    assert.deepEqual(unexpectedRequests, []);
    assert.deepEqual(pageErrors, []);
  });
  await context.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    if (url.origin === new URL(desktopUrl).origin &&
        (url.pathname === "/desktop.html" || /^\/assets\/[\w.-]+$/.test(url.pathname))) {
      await route.fulfill({ path: fileURLToPath(new URL(url.pathname.slice(1), dist)) });
    } else {
      unexpectedRequests.push(url.href);
      await route.abort();
    }
  });
  const page = await context.newPage();
  page.setDefaultTimeout(5_000);
  page.on("pageerror", (error) => pageErrors.push(error.message));
  page.on("console", (entry) => {
    if (entry.type() === "error" && /Content Security Policy/.test(entry.text())) pageErrors.push(entry.text());
  });
  if (withHost) await page.addInitScript(() => {
    const transport = new EventTarget();
    const sent = [];
    let theme = "system", sizeUnit;
    transport.postMessage = (message) => {
      sent.push(message);
      if (message.op === "desktop.prefs.set") {
        theme = message.args.theme ?? theme;
        sizeUnit = message.args.sizeUnit ?? sizeUnit;
      }
      const data = message.op === "desktop.view" ? { page: message.args.page }
        : message.op === "desktop.prefs.get" || message.op === "desktop.prefs.set"
          ? sizeUnit === undefined ? { theme } : { theme, sizeUnit }
        : message.op === "temp.clear" ? { cleared: true }
        : null;
      if (data) queueMicrotask(() => transport.dispatchEvent(new MessageEvent("message", {
        data: { v: 1, id: message.id, kind: "ok", data },
      })));
    };
    Object.defineProperty(window.chrome, "webview", { value: transport });
    window.testHost = { sent, emit: (data) => transport.dispatchEvent(new MessageEvent("message", { data })) };
  });
  await page.goto(desktopUrl);
  return page;
}

async function request(page, op, after = 0) {
  await page.waitForFunction(({ op, after }) => window.testHost.sent.filter((m) => m.op === op).length > after, { op, after });
  return page.evaluate(({ op, after }) => window.testHost.sent.filter((m) => m.op === op)[after], { op, after });
}

const emit = (page, call, kind, value) =>
  page.evaluate(({ id, kind, value }) => window.testHost.emit({
    v: 1, id, kind, ...(kind === "ok" ? { data: value } : { message: value }),
  }), { id: call.id, kind, value });

const aiRiskConfig = { configured: true, revision: "cleanup-fixture-v1", baseUrl: "https://assessment.example/v1" };
const aiRiskItem = (id, riskLevel = "high") => ({ id, riskLevel, whatIsIt: "AI 解释：已识别该类元数据。",
  whyRisk: "AI 风险：可能仍在使用。", recommendation: "AI 建议：先保留。", raised: false });
const riskCalls = page => page.evaluate(() => window.testHost.sent.filter(m => m.op.startsWith("cleanup.ai.")));
async function answerDailyExtras(page, downloads = { rows: [], issue: null }, recycle = { count: 0, bytes: "0" }) {
  const download = await request(page, "cleanup.downloads.list");
  assert.deepEqual(download.args, {});
  await emit(page, download, "ok", downloads);
  const bin = await request(page, "cleanup.recycle.stats");
  assert.deepEqual(bin.args, {});
  await emit(page, bin, "ok", recycle);
}

test("daily cleanup lists the largest nonempty category first and never opts in a manual or higher-risk item", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  await T("nav-temp").click();
  assert.equal(await T("temp-age-days").inputValue(), "1");
  assert.equal(await page.evaluate(() => window.testHost.sent.some(item => item.op === "temp.scan" || item.op === "cleanup.downloads.list")), false);
  await T("temp-age-days").selectOption("0");
  assert.match(await T("temp-scan").innerText(), /一键扫描/);
  await T("temp-scan").click();
  const scan = await request(page, "temp.scan");
  assert.deepEqual(scan.args, { ageDays: 0 });
  const date = "2026-11-30T08:00:00+08:00";
  const risk = { minRisk: "low", reversible: "stage", localWhatIsIt: "缓存", localWhyRisk: "可能重建",
    localImpact: "可以还原", localRecommendation: "先核对" };
  const low = { id: "a".repeat(32), name: "temporary.tmp", path: "C:\\fixture\\temporary.tmp", bytes: "8000000", time: date, category: "userTemp", riskMeta: risk };
  const medium = { ...low, id: "b".repeat(32), name: "dev-cache", bytes: "40000000", category: "developerCaches", riskMeta: { ...risk, minRisk: "medium" } };
  const group = (category, bytes, count, patch = {}) => ({ category, sourcePath: "C:\\fixture",
    eligibleCount: count, eligibleBytes: bytes, bytes, quality: "complete", lockedCount: 0, skippedCount: 0,
    canStage: true, blockedByRunning: false, reason: null, ...patch });
  await emit(page, scan, "ok", { rows: [low, medium], issue: null, groups: [
    group("userTemp", low.bytes, 1, { quality: "partial" }), group("thumbnails", "0", 0), group("developerCaches", medium.bytes, 1),
    group("edgeCache", "0", 0, { bytes: "32", blockedByRunning: true, canStage: false, reason: "浏览器正在运行，仅统计。请先关闭浏览器后再暂存。" }),
  ] });
  const download = await request(page, "cleanup.downloads.list");
  await emit(page, download, "ok", { rows: [{ ...low, id: "c".repeat(32), name: "old.exe", path: "C:\\fixture\\old.exe" }]
    .map(({ category: _ignored, riskMeta: _risk, ...row }) => row), issue: null });
  const recycle = await request(page, "cleanup.recycle.stats");
  await emit(page, recycle, "ok", { count: 2, bytes: "42" });
  await T("temp-overview").getByText(/共发现可清理 至少/).waitFor();
  const cards = T("temp-group");
  assert.deepEqual(await cards.evaluateAll(items => items.map(item => item.dataset.category)), ["developerCaches", "userTemp"]);
  assert.equal(await T("temp-row").count(), 0);
  assert.equal(await T("temp-running-group").getByText(/启动增强/).count(), 1);
  assert.match(await T("temp-empty-sources").innerText(), /另有 1 个来源无可清理项/);
  await T("cleanup-downloads-detail").locator("summary").click();
  assert.equal(await T("cleanup-downloads-row").getByRole("checkbox").isChecked(), false);
  await T("temp-select-recommended").click();
  assert.equal(await cards.nth(0).getByRole("checkbox").isChecked(), false);
  assert.equal(await cards.nth(1).getByRole("checkbox").isChecked(), true);
  assert.equal(await T("cleanup-downloads-row").getByRole("checkbox").isChecked(), false);
  await cards.nth(1).getByTestId("temp-group-toggle").click();
  assert.equal(await T("temp-row").getByTestId("cleanup-risk-badge").count(), 0);
  await T("temp-row").getByRole("button", { name: low.name, exact: true }).click();
  await T("temp-detail").getByTestId("cleanup-risk-badge").waitFor();
  await T("temp-stage").click();
  const prepare = await request(page, "temp.prepare");
  assert.deepEqual(prepare.args, { action: "stage", ids: [low.id] });
  assert.equal(await page.evaluate(() => window.testHost.sent.some(item => item.op.endsWith(".commit"))), false);
});

const getAiRiskOffer = async (page, index = 0) => {
  const config = await request(page, "cleanup.ai.config", index);
  assert.deepEqual(config.args, {});
  await emit(page, config, "ok", aiRiskConfig);
  return page.getByRole("dialog", { name: "将元数据发送给 AI？" });
};

test("cleanup AI uses only selected IDs after cancel-first consent and reuses the same revision result", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  await T("nav-temp").click();
  assert.deepEqual(await riskCalls(page), [], "entering cleanup cannot send or look up AI configuration");
  await T("temp-scan").click();
  const scan = await request(page, "temp.scan");
  const chosen = "a".repeat(32), unselected = "b".repeat(32);
  await emit(page, scan, "ok", { issue: null, rows: [
    { id: chosen, name: "chosen.tmp", path: "C:\\fixture\\chosen.tmp", bytes: "12", time: "2025-11-19T11:22:00Z" },
    { id: unselected, name: "other.tmp", path: "C:\\fixture\\other.tmp", bytes: "20", time: "2025-11-19T11:22:00Z" },
  ] });
  await answerDailyExtras(page);
  await T("cleanup-ai-selected").waitFor();
  assert.equal(await T("cleanup-ai-selected").isDisabled(), true);
  await page.getByRole("checkbox", { name: "勾选暂存 chosen.tmp", exact: true }).check();
  await T("cleanup-ai-selected").click();
  const first = await getAiRiskOffer(page);
  await first.getByTestId("cleanup-ai-endpoint").getByText(aiRiskConfig.baseUrl, { exact: true }).waitFor();
  await first.getByText(/名称、大小、分类.*不读文件内容/).waitFor();
  assert.equal(await first.getByText(/Windows.*再请.*确认/).count(), 0, "risk consent has no second native prompt");
  const cancel = first.getByRole("button", { name: "取消", exact: true });
  assert.ok(await cancel.evaluate(node => node === document.activeElement));
  await cancel.press("Enter");
  assert.equal((await riskCalls(page)).length, 1, "keyboard default must not send metadata");

  await T("cleanup-ai-selected").click();
  const second = await getAiRiskOffer(page, 1);
  await second.getByRole("button", { name: "确认发送", exact: true }).click();
  const sent = await request(page, "cleanup.ai.assess");
  assert.deepEqual(sent.args, { revision: aiRiskConfig.revision, items: [chosen] });
  await emit(page, sent, "ok", { revision: aiRiskConfig.revision, status: "ok", items: [aiRiskItem(chosen)], message: null });
  await T("cleanup-ai-status").getByText("已判别 1 项。", { exact: true }).waitFor();
  await T("temp-row").filter({ hasText: "chosen.tmp" }).getByRole("button", { name: "chosen.tmp", exact: true }).click();
  await page.getByRole("button", { name: "AI 已判别，高风险，查看详情" }).waitFor();
  await T("temp-row").filter({ hasText: "other.tmp" }).getByRole("button", { name: "other.tmp", exact: true }).click();
  assert.equal(await T("temp-detail").getByRole("button", { name: "中风险，查看详情", exact: true }).count(), 1);
  await T("cleanup-ai-selected").click();
  const cached = await request(page, "cleanup.ai.config", 2);
  await emit(page, cached, "ok", aiRiskConfig);
  await T("cleanup-ai-status").getByText(/未重复发送/).waitFor();
  assert.equal((await riskCalls(page)).filter(m => m.op === "cleanup.ai.assess").length, 1);
  assert.equal(await page.evaluate(() => window.testHost.sent.some(m => m.op === "temp.prepare" || m.op === "temp.commit")), false);
});

test("cleanup AI risk badge works in manual mode and leaves local high/medium floors and impact authoritative", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  await enterMaintenance(page);
  const badge = T("maintenance-hibernate").getByTestId("cleanup-risk-badge");
  await badge.click();
  const detail = T("cleanup-risk-detail");
  await detail.getByText(/操作可撤回/).waitFor();
  assert.deepEqual(await riskCalls(page), [], "opening a local badge does not send anything");
  await detail.getByTestId("cleanup-ai-detail").click();
  const confirmation = await getAiRiskOffer(page);
  await confirmation.getByRole("button", { name: "确认发送" }).click();
  const sent = await request(page, "cleanup.ai.assess");
  assert.deepEqual(sent.args, { revision: aiRiskConfig.revision, items: ["hibernate.off"] }, "manual use has no AutoDiagnose condition");
  await emit(page, sent, "ok", { revision: aiRiskConfig.revision, status: "ok", items: [aiRiskItem("hibernate.off", "low")], message: null });
  await detail.getByTestId("cleanup-ai-raised").getByText(/保留中风险/).waitFor();
  assert.equal(await detail.getByText(/AI 建议：先保留/).count(), 0, "lower result may not supply contradictory advice");
  await detail.getByText(/操作可撤回/).waitFor();
  await detail.getByRole("button", { name: "关闭", exact: true }).click();
  assert.ok(await badge.evaluate(node => node === document.activeElement));
  await badge.getByText(/中风险/).waitFor();
  assert.deepEqual(await maintenanceActionCalls(page), []);

  await T("maintenance-hibernate-status").click();
  const update = await request(page, "maintenance.query", 2);
  await emit(page, update, "ok", { operation: "hibernate.status", status: maintenanceStatus });
  await T("maintenance-battery-warning").waitFor();
  assert.equal(await badge.getByText("✨", { exact: true }).count(), 0, "new hibernation observation retires its old assessed badge");
  assert.equal((await riskCalls(page)).filter(m => m.op === "cleanup.ai.assess").length, 1, "refresh must never auto-send");
  await badge.click();
  await T("cleanup-ai-detail").click();
  const refreshed = await getAiRiskOffer(page, 1);
  await refreshed.getByRole("button", { name: "确认发送" }).waitFor();
  await refreshed.getByRole("button", { name: "取消", exact: true }).click();
});

test("cleanup AI system batch supports cancellation and discards late answers without executing operations", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  await enterMaintenance(page);
  await T("cleanup-ai-system").click();
  const confirmation = await getAiRiskOffer(page);
  await confirmation.getByRole("button", { name: "确认发送" }).click();
  const sent = await request(page, "cleanup.ai.assess");
  assert.deepEqual(sent.args, { revision: aiRiskConfig.revision,
    items: ["winsxs.cleanup", "compactos.enable", "hibernate.off", "update.delivery"] });
  await T("cleanup-ai-stop").click();
  const cancel = await request(page, "host.cancel");
  assert.deepEqual(cancel.args, { requestId: sent.id });
  await emit(page, cancel, "ok", { cancelled: true });
  await emit(page, sent, "ok", { revision: aiRiskConfig.revision, status: "ok", items: sent.args.items.map(id => aiRiskItem(id)), message: null });
  await T("cleanup-ai-status").getByText(/无法撤回/).waitFor();
  assert.equal(await page.getByRole("button", { name: /AI 已判别/ }).count(), 0);
  assert.deepEqual(await maintenanceActionCalls(page), []);
});

test("cleanup AI not configured retains local explanation and offers Settings instead of sending", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  await enterMaintenance(page);
  await T("maintenance-winsxs").getByTestId("cleanup-risk-badge").click();
  await T("cleanup-risk-detail").getByTestId("cleanup-ai-detail").click();
  const config = await request(page, "cleanup.ai.config");
  await emit(page, config, "ok", { revision: "unconfigured", configured: false, baseUrl: null });
  const offered = page.getByRole("dialog", { name: "尚未配置 AI 助手" });
  await offered.getByText(/继续查看本机内置风险说明/).waitFor();
  await offered.getByRole("button", { name: "打开 AI 助手配置", exact: true }).click();
  await page.getByRole("main", { name: "设置" }).waitFor();
  assert.equal((await riskCalls(page)).filter(m => m.op === "cleanup.ai.assess").length, 0);
});

const maintenanceStatus = {
  component: { estimatedBytes: null, recommended: null }, compactOs: "unknown",
  hibernate: { state: "present", bytes: "8000000000", battery: "present", mode: "full" },
};
async function enterMaintenance(page, second = false) {
  if (!second) await page.getByTestId("nav-temp").click();
  await page.getByTestId("temp-section-l2").click();
  await page.getByTestId("maintenance-winsxs").waitFor();
  const compact = await request(page, "maintenance.query", second ? 2 : 0);
  assert.deepEqual(compact.args, { operation: "compactos.query" });
  const observed = { ...maintenanceStatus, compactOs: "enabled" };
  await emit(page, compact, "ok", { operation: "compactos.query", status: observed });
  const hibernate = await request(page, "maintenance.query", second ? 3 : 1);
  assert.deepEqual(hibernate.args, { operation: "hibernate.status" });
  await emit(page, hibernate, "ok", { operation: "hibernate.status", status: observed });
  const update = await request(page, "temp.system.stats", second ? 1 : 0);
  assert.deepEqual(update.args, {});
  await emit(page, update, "ok", { groups: [
    { category: "recycle", sourcePath: null, bytes: "42", quality: "complete", reason: null },
    { category: "windowsUpdate", sourcePath: null, bytes: "4200000000", quality: "partial", reason: "只统计已核验的缓存。" },
  ] });
  await page.getByTestId("maintenance-battery-warning").waitFor();
}
const maintenanceCalls = page => page.evaluate(() => window.testHost.sent.filter(message => message.op.startsWith("maintenance.")));
const maintenanceActionCalls = async page => (await maintenanceCalls(page)).filter(message => message.op !== "maintenance.query");

test("maintenance reads only safe status on entry and battery warning precedes a cancel-first confirmation", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  await enterMaintenance(page);
  assert.deepEqual((await maintenanceCalls(page)).map(call => call.args.operation), ["compactos.query", "hibernate.status"]);
  assert.deepEqual(await maintenanceActionCalls(page), [], "opening the tab must never request authorization");
  await T("maintenance-compactos-state").getByText("已开启", { exact: true }).waitFor();
  await page.locator('[data-testid="temp-system-row"][data-category="windowsUpdate"]').getByText(/至少/).waitFor();
  assert.equal(await page.locator('[data-testid="temp-system-row"][data-category="recycle"]').count(), 0);
  assert.equal(await T("temp-system-scan").count(), 1);
  assert.equal(await T("temp-system-settings").count(), 1);
  await T("maintenance-winsxs").getByTestId("cleanup-risk-badge").click();
  await T("cleanup-risk-detail").getByText(/影响/).waitFor();
  await page.keyboard.press("Escape");
  assert.deepEqual(await maintenanceActionCalls(page), [], "local risk details must not ask Windows or launch anything");

  await T("maintenance-battery-warning").getByText(/检测到电池/).waitFor();
  await T("maintenance-hibernate-mode").getByText("完整", { exact: true }).waitFor();
  await T("maintenance-hibernate-off").click();
  const prepare = await request(page, "maintenance.prepare");
  assert.deepEqual(prepare.args, { operation: "hibernate.off" });
  const token = "a".repeat(32);
  await emit(page, prepare, "ok", { operation: "hibernate.off", token });
  const dialog = page.getByRole("dialog");
  await dialog.getByText(/powercfg\.exe/i).waitFor();
  await dialog.getByText(/检测到电池/).waitFor();
  const cancel = dialog.getByRole("button", { name: "取消", exact: true });
  assert.ok(await cancel.evaluate(button => button === document.activeElement));
  await cancel.press("Enter");
  const revoke = await request(page, "maintenance.cancel");
  assert.deepEqual(revoke.args, { token });
  await emit(page, revoke, "ok", { token, cancelled: true });
  assert.deepEqual((await maintenanceActionCalls(page)).map(call => call.op), ["maintenance.prepare", "maintenance.cancel"]);
});

test("maintenance commit uses the grant, shows current Windows progress and separates signed net space", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  await enterMaintenance(page);
  const token = "b".repeat(32);
  await T("maintenance-compactos-disable").click();
  const prepare = await request(page, "maintenance.prepare");
  assert.deepEqual(prepare.args, { operation: "compactos.disable" });
  await emit(page, prepare, "ok", { operation: "compactos.disable", token });
  const dialog = page.getByRole("dialog");
  await dialog.getByText(/compact\.exe/i).waitFor();
  await dialog.getByRole("button", { name: "继续到 Windows 确认", exact: true }).click();
  const commit = await request(page, "maintenance.commit");
  assert.deepEqual(commit.args, { token });
  await emit(page, commit, "progress", "正在等待 Windows 工具完成…");
  await T("maintenance-progress").getByText(/正在等待 Windows 工具完成/).waitFor();
  assert.ok(await T("maintenance-stop-waiting").isEnabled());
  await emit(page, commit, "ok", { token, operation: "compactos.disable", outcome: "completed",
    status: { ...maintenanceStatus, compactOs: "disabled" }, deltaBytes: "-9007199254740993", exitCode: 0 });
  await T("maintenance-result").getByText(/已完成/).waitFor();
  const delta = T("maintenance-delta");
  assert.match(await delta.textContent(), /系统盘可用空间净变化/);
  assert.equal(await delta.locator("[title]").getAttribute("title"), "-9,007,199,254,740,993 字节");
  await T("maintenance-compactos-state").getByText("已关闭", { exact: true }).waitFor();
});

test("stopping maintenance waiting never sends a kill, retry, or stale success", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  await page.setViewportSize({ width: 600, height: 400 });
  await enterMaintenance(page);
  const operation = "winsxs.cleanup", token = "c".repeat(32);
  await T("maintenance-winsxs-cleanup").click();
  await emit(page, await request(page, "maintenance.prepare"), "ok", { operation, token });
  await page.getByRole("dialog").getByRole("button", { name: "继续到 Windows 确认", exact: true }).click();
  const commit = await request(page, "maintenance.commit");
  const stopButton = await T("maintenance-stop-waiting").boundingBox();
  assert.ok(stopButton && stopButton.y >= 0 && stopButton.y + stopButton.height <= 400,
    "stop waiting is reachable without scrolling at 150% equivalent viewport");
  await T("maintenance-stop-waiting").click();
  const stop = await request(page, "maintenance.stopWaiting");
  assert.deepEqual(stop.args, { requestId: commit.id });
  await emit(page, stop, "ok", { stopped: true });
  await T("maintenance-result").getByText(/停止等待.*可能仍在运行/).waitFor();
  await emit(page, commit, "ok", { token, operation, outcome: "completed", status: maintenanceStatus,
    deltaBytes: "90000", exitCode: 0 });
  assert.deepEqual((await maintenanceActionCalls(page)).map(call => call.op), ["maintenance.prepare", "maintenance.commit", "maintenance.stopWaiting"]);
  assert.equal(await T("maintenance-delta").count(), 0);
});

test("maintenance displays unavailable DISM report and capacity as unknown, not a zero estimate", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  await enterMaintenance(page);
  const operation = "winsxs.analyze", token = "e".repeat(32);
  await T("maintenance-winsxs-analyze").click();
  await emit(page, await request(page, "maintenance.prepare"), "ok", { operation, token });
  await page.getByRole("dialog").getByRole("button", { name: "继续到 Windows 确认", exact: true }).click();
  const commit = await request(page, "maintenance.commit");
  await emit(page, commit, "ok", { token, operation, outcome: "unverified", status: maintenanceStatus, deltaBytes: null, exitCode: 0 });
  await T("maintenance-result").getByText(/未能回读 Windows 工具报告/).waitFor();
  await T("maintenance-delta").getByText("未知", { exact: true }).waitFor();
  assert.equal(await T("maintenance-winsxs").getByText(/0 B/).count(), 0);
  assert.equal(await T("maintenance-result").getByText(/已完成/).count(), 0);
});

test("maintenance displays the parsed WinSxS estimate and recommendation after explicit analysis", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  await enterMaintenance(page);
  const operation = "winsxs.analyze", token = "d".repeat(32);
  assert.deepEqual(await maintenanceActionCalls(page), []);
  await T("maintenance-winsxs-analyze").click();
  const prepared = await request(page, "maintenance.prepare");
  assert.deepEqual(prepared.args, { operation });
  await emit(page, prepared, "ok", { operation, token });
  await page.getByRole("dialog").getByRole("button", { name: "继续到 Windows 确认", exact: true }).click();
  await emit(page, await request(page, "maintenance.commit"), "ok", { token, operation, outcome: "completed",
    status: { ...maintenanceStatus, component: { estimatedBytes: "2147483648", recommended: true } }, deltaBytes: "0", exitCode: 0 });
  const card = T("maintenance-winsxs");
  await card.getByText("Windows 建议清理：是", { exact: true }).waitFor();
  assert.equal(await card.locator('[title="2,147,483,648 字节"]').innerText(), "2.00 GB");
  await T("maintenance-result").getByText(/已完成/).waitFor();
});

test("maintenance explains when a portable WinSxS analysis cannot start safely", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  await enterMaintenance(page);
  const operation = "winsxs.analyze", token = "a".repeat(32);
  assert.deepEqual(await maintenanceActionCalls(page), []);
  await T("maintenance-winsxs-analyze").click();
  await emit(page, await request(page, "maintenance.prepare"), "ok", { operation, token });
  await page.getByRole("dialog").getByRole("button", { name: "继续到 Windows 确认", exact: true }).click();
  await emit(page, await request(page, "maintenance.commit"), "ok", { token, operation, outcome: "untrustedLocation",
    status: maintenanceStatus, deltaBytes: null, exitCode: null });
  const result = T("maintenance-result");
  await result.getByText(/便携版.*Program Files.*管理员身份运行/).waitFor();
  await result.getByText(/未请求 Windows 管理员授权/).waitFor();
  assert.equal(await T("maintenance-delta").count(), 0);
  assert.equal(await result.getByText(/已完成/).count(), 0);
  assert.deepEqual((await maintenanceActionCalls(page)).map(call => call.op), ["maintenance.prepare", "maintenance.commit"]);
});

test("maintenance shows the actual reduced-hibernation mode after readback", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  const operation = "hibernate.reduced", token = "f".repeat(32);
  await enterMaintenance(page);
  await T("maintenance-hibernate-reduced").click();
  await emit(page, await request(page, "maintenance.prepare"), "ok", { operation, token });
  const confirmation = page.getByRole("dialog");
  await confirmation.getByText(/只支持快速启动/).waitFor();
  await confirmation.getByRole("button", { name: "继续到 Windows 确认", exact: true }).click();
  const commit = await request(page, "maintenance.commit");
  await emit(page, commit, "ok", { token, operation, outcome: "completed", status: { ...maintenanceStatus,
    hibernate: { ...maintenanceStatus.hibernate, mode: "reduced" } }, deltaBytes: "0", exitCode: 0 });
  await T("maintenance-result").getByText(/已完成/).waitFor();
  await T("maintenance-hibernate-mode").getByText("精简（仅快速启动）", { exact: true }).waitFor();
});

test("maintenance revokes a late prepare when leaving the system subtab", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  await enterMaintenance(page);
  const operation = "winsxs.analyze", token = "d".repeat(32);
  await T("maintenance-winsxs-analyze").click();
  const prepare = await request(page, "maintenance.prepare");
  await T("temp-section-l1").click();
  await T("maintenance-winsxs").waitFor({ state: "detached" });
  await emit(page, prepare, "ok", { operation, token });
  const revoke = await request(page, "maintenance.cancel");
  assert.deepEqual(revoke.args, { token });
  await emit(page, revoke, "ok", { token, cancelled: true });
  await enterMaintenance(page, true);
  assert.equal(await page.getByRole("dialog").count(), 0);
  assert.deepEqual((await maintenanceActionCalls(page)).map(call => call.op), ["maintenance.prepare", "maintenance.cancel"]);
});

async function siteReady(page) {
  if (await page.getByTestId("nav-disk").getAttribute("aria-current") !== "page")
    await page.getByTestId("nav-disk").click();
  await emit(page, await request(page, "disk.info"), "ok", {
    systemRoot: "E:\\", freeBytes: "220000000000", totalBytes: "450000000000",
  });
  await page.getByRole("button", { name: "查看 E 盘占用", exact: true }).waitFor();
}
async function startScan(page) {
  await page.getByTestId("disk-manual-path").fill(rootPath);
  await page.getByTestId("disk-scan-path").click();
  const scan = await request(page, "disk.scan");
  assert.deepEqual(scan.args, { path: rootPath });
  await emit(page, scan, "ok", results("scan-1"));
  await page.getByTestId("disk-current-path").waitFor();
  return scan;
}

test("home starts read-only and passes scene context without scanning or changing startup items", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  const sentOps = () => page.evaluate(() => window.testHost.sent.map(m => m.op).sort());
  await page.getByRole("main", { name: "首页", exact: true }).waitFor();
  assert.equal(await page.getByRole("navigation").getByRole("button").first().getAttribute("data-testid"), "nav-home");
  const read = await request(page, "home.overview");
  assert.deepEqual(read.args, {});
  assert.deepEqual(await sentOps(), ["desktop.prefs.get", "home.overview"]);
  await emit(page, read, "ok", overview);
  await T("home-memory").getByText("63%").waitFor();
  assert.equal(await T("home-space-low").count(), 1, "15% is not marked low");
  assert.equal(await T("home-drive").count(), 3);
  await T("home-drive").filter({ hasText: "E:" }).getByText("容量未知").waitFor();
  assert.equal(await T("home-scene").count(), 4);
  for (const [width, height] of [[1280, 800], [900, 600], [600, 400]]) {
    await page.setViewportSize({ width, height });
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  }
  await T("home-scene-startup").click();
  await page.getByRole("main", { name: "开机启动", exact: true }).waitFor();
  assert.equal(await T("startup-state-filter").inputValue(), "enabled");
  assert.equal((await sentOps()).some(op => op.startsWith("startup.") && op !== "startup.list"), false);

  await T("nav-home").click();
  await emit(page, await request(page, "home.overview", 1), "ok", overview);
  await T("home-scene-disk").click();
  const info = await request(page, "disk.info");
  await emit(page, info, "ok", { systemRoot: "C:\\", freeBytes: "149", totalBytes: "1000" });
  assert.equal(await T("disk-manual-path").inputValue(), "C:\\");
  assert.equal(await T("disk-uninstall-prefill").count(), 0);
  assert.equal((await sentOps()).includes("disk.scan"), false);
  await T("nav-home").click();
  await emit(page, await request(page, "home.overview", 2), "ok", overview);
  await T("home-drive").filter({ hasText: "D:" }).getByRole("button").click();
  assert.equal(await T("disk-manual-path").inputValue(), "D:\\");
  assert.equal((await sentOps()).includes("disk.scan"), false);
  await T("nav-startup").click();
  await T("startup-state-filter").waitFor();
  assert.equal(await T("startup-state-filter").inputValue(), "all", "ordinary navigation does not keep the scenario's filter");
});

test("a late overview cannot populate a later home visit", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  const withdrawn = await request(page, "home.overview");
  await T("nav-temp").click();
  await page.getByRole("main", { name: "深度清理", exact: true }).waitFor();
  await T("nav-home").click();
  const fresh = await request(page, "home.overview", 1);
  await emit(page, withdrawn, "ok", { ...overview, windowsName: "Windows 10" });
  assert.equal(await T("home-drive").count(), 0);
  await emit(page, fresh, "ok", { drives: [], memory: { totalBytes: null, usedPercent: null }, windowsName: null });
  await T("home-windows").filter({ hasText: "Windows 版本未知" }).waitFor();
  assert.match(await T("home-memory").innerText(), /总量 未知[\s\S]*已用 未知/);
  assert.equal(await page.getByRole("progressbar").count(), 0);
  assert.equal(await page.evaluate(() => window.testHost.sent.some(m => /^(disk|temp)\.scan$/.test(m.op))), false);
});

test("cleanup guide reads only on request; local risk details and Disk prefill cannot clean or scan", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  const seen = () => page.evaluate(() => window.testHost.sent.map(m => m.op));
  await T("nav-temp").click();
  await page.getByRole("main", { name: "深度清理", exact: true }).waitFor();
  for (const label of ["日常与软件清理", "系统深度瘦身", "大户专治指引", "暂存区与记录"])
    assert.equal(await page.getByRole("button", { name: label, exact: true }).count(), 1);
  await T("cleanup-advisor-tab").click();
  await T("cleanup-advisor-read").waitFor();
  assert.equal((await seen()).some(op => /^(cleanup|temp)\./.test(op)), false, "opening the guide must not read or scan");
  await T("cleanup-advisor-read").click();
  const read = await request(page, "cleanup.advisor.list");
  assert.deepEqual(read.args, {});
  const path = "H:\\Fixture\\Documents\\WeChat Files";
  await emit(page, read, "ok", { rows: [
    { id: "wechat", path, bytes: "1048577", quality: "partial", reason: "仅统计已核验部分。" },
    { id: "wechatNew", path: null, bytes: "103", quality: "partial", reason: "统计达到时间上限，仅统计已核验部分。" },
    { id: "qq", path: null, bytes: null, quality: "unknown", reason: "无法核验本机目录。" },
  ] });
  const measured = T("cleanup-advisor-row").filter({ hasText: path });
  await measured.waitFor();
  assert.equal(await T("cleanup-advisor-row").count(), 3);
  assert.match(await measured.innerText(), /至少|仅统计已核验部分/);
  const timed = T("cleanup-advisor-row").filter({ hasText: "统计达到时间上限" });
  assert.match(await timed.innerText(), /至少 103/);
  assert.equal(await timed.getByTestId("cleanup-advisor-disk").count(), 0);
  const unavailable = T("cleanup-advisor-row").filter({ hasText: "无法核验本机目录。" });
  assert.match(await unavailable.innerText(), /未知|未测|不可用/);
  assert.equal(await unavailable.locator('[data-testid="cleanup-advisor-disk"]:enabled').count(), 0,
    "an unknown source cannot prefill a path");
  assert.equal(await T("temp-page").getByRole("checkbox").count(), 0, "advisory data is never a cleanup selection");

  const beforeDetails = await seen();
  const badge = measured.getByTestId("cleanup-risk-badge");
  assert.match(await badge.innerText(), /高风险|含个人资料/);
  await badge.click();
  const details = page.getByRole("dialog");
  await details.waitFor();
  assert.match(await details.innerText(), /仅查看，不做改动/);
  assert.match(await details.innerText(), /不读取文件内容/);
  assert.deepEqual(await seen(), beforeDetails, "local risk details are offline and read nothing");
  await page.keyboard.press("Escape");
  await details.waitFor({ state: "hidden" });
  await measured.getByTestId("cleanup-advisor-disk").click();
  const disk = await request(page, "disk.info");
  await emit(page, disk, "ok", { systemRoot: "H:\\", freeBytes: "200", totalBytes: "800" });
  assert.equal(await T("disk-manual-path").inputValue(), path);
  // Leaving the existing temp view may revoke its pending capability; it does not read or mutate files.
  const cleanup = (await seen()).filter(op => op !== "temp.clear" && /^(cleanup|temp|files)\.|^disk\.scan$|^native\.open$/.test(op));
  assert.deepEqual(cleanup, ["cleanup.advisor.list"], "Disk handoff is prefill only; no scan, opening, or cleanup");
});

test("cleanup download candidates start unchecked and only confirmed opaque IDs go to the Recycle Bin", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  const count = op => page.evaluate(op => window.testHost.sent.filter(m => m.op === op).length, op);
  await T("nav-temp").click();
  await T("temp-scan").waitFor();
  assert.equal(await count("cleanup.downloads.list"), 0);
  await T("temp-scan").click();
  await emit(page, await request(page, "temp.scan"), "ok", { rows: [], issue: null });
  const ids = ["1".repeat(32), "2".repeat(32)];
  const time = "2026-10-01T00:00:00.0000000Z";
  await answerDailyExtras(page, { rows: [
    { id: ids[0], name: "旧版安装包.exe", path: "H:\\Fixture\\Downloads\\旧版安装包.exe", bytes: "200", time },
    { id: ids[1], name: "另一个安装包.msi", path: "H:\\Fixture\\Downloads\\另一个安装包.msi", bytes: "300", time },
  ], issue: null });
  await T("cleanup-downloads-detail").locator("summary").click();
  const checks = T("cleanup-downloads-row").getByRole("checkbox");
  await checks.last().waitFor();
  assert.equal(await checks.count(), 2);
  assert.equal(await checks.first().isChecked(), false);
  assert.equal(await checks.last().isChecked(), false);
  assert.equal(await count("cleanup.downloads.prepare"), 0);
  assert.ok(await T("cleanup-downloads-move").isDisabled());
  const wanted = T("cleanup-downloads-row").filter({ hasText: "旧版安装包.exe" });
  await wanted.getByRole("button", { name: "旧版安装包.exe", exact: true }).click();
  await wanted.getByTestId("cleanup-risk-badge").click();
  const risk = T("cleanup-risk-detail");
  await risk.waitFor();
  assert.match(await risk.innerText(), /中风险/);
  assert.match(await risk.innerText(), /回收站清空前可还原/);
  assert.equal(await count("cleanup.downloads.prepare"), 0, "viewing risk does not authorize a move");
  await risk.getByRole("button", { name: "关闭", exact: true }).click();
  await wanted.getByRole("checkbox").check();
  await T("cleanup-downloads-move").click();
  const prepare = await request(page, "cleanup.downloads.prepare");
  assert.deepEqual(prepare.args, { ids: [ids[0]] });
  const token = "a".repeat(32);
  await emit(page, prepare, "ok", { token, ids: [ids[0]] });
  const dialog = page.getByRole("dialog");
  await dialog.waitFor();
  assert.match(await dialog.innerText(), /移入.*回收站/s);
  assert.match(await dialog.innerText(), /还原/);
  assert.equal(await count("cleanup.downloads.commit"), 0);
  await dialog.getByRole("button", { name: /^(确认)?移入回收站$/ }).click();
  const commit = await request(page, "cleanup.downloads.commit");
  assert.deepEqual(commit.args, { token });
  await emit(page, commit, "ok", { token, items: [{ id: ids[0], status: "success", detail: "已移入 Windows 回收站。" }] });
  await T("cleanup-downloads-result").filter({ hasText: "已移入回收站 1 项" }).waitFor();
  assert.equal(await count("cleanup.recycle.commit"), 0, "moving selected files never empties the Bin");
  assert.equal(await count("temp.commit"), 0, "download candidates cannot enter the staged deletion lane");
});

test("cleanup Recycle Bin destructive confirmation defaults to Cancel and revokes its exact token", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  const count = op => page.evaluate(op => window.testHost.sent.filter(m => m.op === op).length, op);
  await T("nav-temp").click();
  await T("temp-scan").waitFor();
  assert.equal(await count("cleanup.recycle.stats"), 0);
  assert.equal(await T("temp-page").locator('[data-testid="cleanup-recycle-empty"]:enabled').count(), 0);
  await T("temp-scan").click();
  await emit(page, await request(page, "temp.scan"), "ok", { rows: [], issue: null });
  await answerDailyExtras(page, { rows: [], issue: null }, { count: 2, bytes: "3000" });
  await T("cleanup-recycle-stats").filter({ hasText: "2 项" }).waitFor();
  await T("cleanup-recycle-empty").click();
  const prepare = await request(page, "cleanup.recycle.prepare");
  assert.deepEqual(prepare.args, {});
  const token = "b".repeat(32);
  await emit(page, prepare, "ok", { token });
  const dialog = page.getByRole("dialog", { name: "永久清空回收站？", exact: true });
  await dialog.waitFor();
  assert.match(await dialog.innerText(), /永久.*(?:不可|无法|不能)(?:还原|恢复)/s);
  await page.waitForFunction(() => document.activeElement?.textContent?.trim() === "取消");
  assert.equal(await count("cleanup.recycle.commit"), 0);
  await page.keyboard.press("Enter");
  const cancel = await request(page, "cleanup.cancel");
  assert.deepEqual(cancel.args, { token });
  await emit(page, cancel, "ok", { token, cancelled: true });
  await dialog.waitFor({ state: "hidden" });
  assert.equal(await count("cleanup.recycle.commit"), 0, "keyboard confirmation of the default focus must not empty the Bin");
});

test("disk blank state follows a Home drive rather than silently targeting the system drive", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  await emit(page, await request(page, "home.overview"), "ok", overview);
  await T("home-drive").filter({ hasText: "D:" }).getByRole("button").click();
  await emit(page, await request(page, "disk.info"), "ok", { systemRoot: "C:\\", freeBytes: "149", totalBytes: "1000" });
  await page.getByRole("heading", { name: "已选择扫描位置", exact: true }).waitFor();
  assert.equal(await T("disk-manual-path").inputValue(), "D:\\");
  assert.equal(await T("disk-empty-selected-path").textContent(), "D:\\");
  assert.equal(await T("disk-scan-prefill-empty").innerText(), "扫描此位置");
  assert.equal(await T("disk-scan-system-empty").innerText(), "改为查看 C 盘占用");
  assert.equal(await page.evaluate(() => window.testHost.sent.some(m => m.op === "disk.scan")), false);
  await T("disk-scan-prefill-empty").click();
  assert.deepEqual((await request(page, "disk.scan")).args, { path: "D:\\" });
});

test("disk blank state keeps the system action for an empty or equivalent system selection", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  await siteReady(page);
  await page.getByRole("heading", { name: "选择一个位置查看占用", exact: true }).waitFor();
  assert.equal(await T("disk-empty-selected-path").count(), 0);
  assert.equal(await T("disk-scan-system-empty").innerText(), "查看 E 盘占用");
  assert.equal(await T("disk-scan-prefill-empty").count(), 0);

  await T("disk-manual-path").fill("  e:/  ");
  await page.getByRole("heading", { name: "已准备好查看 E 盘占用", exact: true }).waitFor();
  assert.equal(await T("disk-empty-selected-path").textContent(), "e:/");
  assert.equal(await T("disk-scan-system-empty").innerText(), "查看 E 盘占用");
  assert.equal(await T("disk-scan-prefill-empty").count(), 0);
  assert.equal(await page.evaluate(() => window.testHost.sent.some(m => m.op === "disk.scan")), false);
  await T("disk-scan-system-empty").click();
  assert.deepEqual((await request(page, "disk.scan")).args, { path: "E:\\" });
});

for (const system of [false, true]) {
  test("disk blank state after a Downloads shortcut scans only the selected " + (system ? "secondary system action" : "primary folder action"), async t => {
    const page = await browserPage(t, true);
    const T = id => page.getByTestId(id);
    const downloads = "C:\\Users\\FolderLens QA\\Downloads";
    await T("nav-disk").click();
    await emit(page, await request(page, "disk.info"), "ok", {
      systemRoot: "C:\\", freeBytes: "149", totalBytes: "1000", fixedRoots: ["C:\\"],
      knownFolders: [{ kind: "downloads", path: downloads }],
    });
    await T("disk-shortcut-downloads").click();
    assert.equal(await T("disk-manual-path").inputValue(), downloads);
    await page.getByRole("heading", { name: "已选择扫描位置", exact: true }).waitFor();
    assert.equal(await T("disk-empty-selected-path").textContent(), downloads);
    assert.equal(await page.evaluate(() => window.testHost.sent.some(m => m.op === "disk.scan")), false);
    await T(system ? "disk-scan-system-empty" : "disk-scan-prefill-empty").click();
    assert.deepEqual((await request(page, "disk.scan")).args, { path: system ? "C:\\" : downloads });
  });
}

test("desktop page without WebView2 does not expose sample data or active scan commands", async (t) => {
  const page = await browserPage(t, false);
  await page.getByTestId("host-connection-error").waitFor();
  assert.equal(await page.getByTestId("nav-disk").isDisabled(), true);
  assert.equal(await page.getByTestId("disk-scan-system").count(), 0);
  assert.equal(await page.getByTestId("disk-row").count(), 0);
  assert.equal(await page.getByText("Liquid Glass 组件演示").count(), 0);
});

test("all navigation entries and Settings use the main surface and preserve the disk page", async (t) => {
  const page = await browserPage(t, true);
  await siteReady(page);
  assert.deepEqual(await page.evaluate(() => window.testHost.sent.map((m) => m.op).sort()),
    ["desktop.prefs.get", "desktop.view", "disk.info", "home.overview"]);
  const nav = page.getByRole("navigation");
  assert.equal(await nav.evaluate((el) => getComputedStyle(el).flexDirection), "row");
  await startScan(page);
  assert.equal(await page.getByTestId("disk-row").first().innerText().then((s) => s.includes("archive.zip")), true);
  assert.equal(await page.getByTestId("disk-row").filter({ hasText: "素材" }).innerText().then((s) => s.includes("至少 2.28 MB")), true);
  assert.equal(await page.getByTestId("disk-row").filter({ hasText: "受限" }).innerText().then((s) => s.includes("未知")), true);
  await page.getByTestId("disk-row").filter({ hasText: "素材" }).click();
  if (process.env.FOLDERLENS_SCREENSHOT_DIR) await page.screenshot({ path: join(process.env.FOLDERLENS_SCREENSHOT_DIR, "desktop-900.png"), animations: "disabled" });
  for (const [module, label] of [["home", "首页"], ["temp", "深度清理"], ["startup", "开机启动"], ["network", "网络占用"], ["uninstall", "软件卸载"], ["optimizer", "AI 优化"], ["settings", "设置"], ["disk", "磁盘占用"]]) {
    await page.getByTestId("nav-" + module).click();
    await page.getByRole("main", { name: label, exact: true }).waitFor();
    assert.equal(await page.getByTestId("nav-" + module).getAttribute("aria-current"), "page");
    assert.equal(await page.evaluate(() => window.testHost.sent.some(x => x.op === "native.open")), false);
  }
  assert.equal(await page.getByTestId("disk-current-path").innerText(), rootPath);
  await page.getByTestId("theme-toggle").selectOption("dark");
  assert.equal(await page.evaluate(() => document.documentElement.classList.contains("dark")), true);
  await page.setViewportSize({ width: 1280, height: 800 });
  assert.equal(await nav.evaluate((el) => getComputedStyle(el).flexDirection), "column");
  if (process.env.FOLDERLENS_SCREENSHOT_DIR) await page.screenshot({ path: join(process.env.FOLDERLENS_SCREENSHOT_DIR, "desktop-1280-dark.png"), animations: "disabled" });
  await page.setViewportSize({ width: 600, height: 400 });
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), true);
});

test("Settings preserves preferences and loads About locally; only explicit actions check or open", async t => {
  const page = await browserPage(t, true);
  const T = id => page.getByTestId(id);
  const operations = () => page.evaluate(() => window.testHost.sent.map(m => m.op));
  const metadata = { version: "4.2.7-preview.6", dataDirectory: "%LOCALAPPDATA%\\FolderLens-Desktop-Pilot6-P2-02" };
  await T("nav-settings").click();
  const main = page.getByRole("main", { name: "设置", exact: true });
  await main.getByRole("heading", { name: "设置", exact: true }).waitFor();
  await main.getByRole("heading", { name: "常规与显示" }).waitFor();
  await main.getByRole("heading", { name: "AI 助手配置" }).waitFor();
  await main.getByRole("heading", { name: "软件更新与关于" }).waitFor();
  const about = await request(page, "settings.about.get");
  assert.deepEqual(about.args, {});
  assert.deepEqual((await operations()).sort(), ["ai.config.get", "desktop.prefs.get", "desktop.view", "home.overview", "settings.about.get"]);
  assert.equal(await T("settings-open-data-directory").isDisabled(), true);
  await emit(page, about, "ok", metadata);
  await T("settings-current-version").filter({ hasText: metadata.version }).waitFor();
  assert.equal(await T("settings-data-directory").innerText(), metadata.dataDirectory);
  await T("settings-appearance").selectOption("dark");
  assert.deepEqual((await request(page, "desktop.prefs.set")).args, { theme: "dark" });
  assert.equal(await T("theme-toggle").inputValue(), "dark");
  await T("theme-toggle").selectOption("light");
  assert.equal(await T("settings-appearance").inputValue(), "light");

  await T("settings-open-data-directory").click();
  const open = await request(page, "settings.about.openDataDirectory");
  assert.deepEqual(open.args, {});
  assert.equal(await T("settings-open-data-directory").isDisabled(), true);
  await emit(page, open, "error", "找不到这个位置，请确认路径后重试。");
  await T("settings-open-data-status").filter({ hasText: "找不到这个位置" }).waitFor();
  await T("settings-open-data-directory").click();
  await emit(page, await request(page, "settings.about.openDataDirectory", 1), "ok", { opened: true });
  await T("settings-open-data-status").filter({ hasText: "已请求在资源管理器中打开" }).waitFor();

  await T("update-check").click();
  assert.deepEqual((await request(page, "settings.update.check")).args, {});
  assert.equal((await operations()).filter(op => op === "settings.update.check").length, 1);
  await T("nav-home").click();
  await T("nav-settings").click();
  const later = await request(page, "settings.about.get", 1);
  await T("nav-home").click();
  await T("nav-settings").click();
  const fresh = await request(page, "settings.about.get", 2);
  await emit(page, later, "ok", metadata);
  assert.equal(await T("settings-open-data-directory").isDisabled(), true, "a reply pending when the view closed cannot enable open");
  await emit(page, fresh, "error", "不可用");
  await T("settings-current-version").getByText("未知").waitFor();
});

test("Settings switches capacity units without rescanning or changing the exact byte tooltip", async t => {
  const page = await browserPage(t, true);
  await siteReady(page);
  await startScan(page);
  const fact = page.getByTestId("disk-row").filter({ hasText: "archive.zip" }).locator('[title="7,350,012 字节"]');
  await fact.filter({ hasText: /^7\.00 MB$/ }).waitFor();
  assert.equal(await page.getByTestId("disk-size-unit").innerText(), "与 Windows 一致（1 GB = 1024 MB）");
  await page.getByTestId("nav-settings").click();
  const picker = page.getByRole("combobox", { name: "容量显示单位" });
  assert.equal(await picker.inputValue(), "binary");
  await picker.selectOption("decimal");
  assert.deepEqual((await request(page, "desktop.prefs.set")).args, { sizeUnit: "decimal" });
  await page.getByTestId("nav-disk").click();
  await fact.filter({ hasText: /^7\.35 MB$/ }).waitFor();
  assert.equal(await page.getByTestId("disk-size-unit").innerText(), "十进制（1 MB = 1,000,000 字节）");
  const scans = await page.evaluate(() => window.testHost.sent.filter(message => message.op === "disk.scan"));
  assert.equal(scans.length, 1);
});

const vendorApp = { id: "app-vendor", name: "Atlas Studio", publisher: "Atlas Labs", source: "HKCU · 64 位", sizeBytes: "2400000" };
const windowsApp = { id: "app-windows", name: "Windows Sample", publisher: "Sample Tools", source: "HKLM · 32 位", sizeBytes: null };
const storeApp = { id: "app-store", name: "Store Sample", publisher: "Store Fixture", source: "Microsoft Store / MSIX", sizeBytes: null, packageManaged: true };
const vendorPath = "C:\\Program Files\\Atlas Studio\\Uninstall.exe";
const windowsPath = "C:\\Windows\\System32\\msiexec.exe";
const windowsTarget = "{3D7BBD72-33E2-4F10-90B8-A19C23BAD28F}";
const detailResponse = (app = vendorApp, overrides = {}) => ({
  id: app.id, state: "vendor", message: "厂商卸载程序已核实。", path: vendorPath,
  arguments: ["/wizard", "Two Words"], mayPrompt: true, token: "vendor-confirm", attempt: null, ...overrides,
});

async function listApps(page, after = 0, rows = [vendorApp, windowsApp], notes = []) {
  const call = await request(page, "apps.list", after);
  assert.deepEqual(call.args, {});
  await emit(page, call, "ok", { rows, notes });
  if (rows.length) await page.getByTestId("apps-row").filter({ hasText: rows[0].name }).first().waitFor();
  return call;
}

async function acknowledgeClear(page, index) {
  const clear = await request(page, "apps.clear", index);
  assert.deepEqual(clear.args, {});
  await emit(page, clear, "ok", { cleared: true });
  return clear;
}

async function assertBefore(page, first, second) {
  const ids = await page.evaluate(() => window.testHost.sent.map((item) => item.id));
  assert.ok(ids.indexOf(first.id) < ids.indexOf(second.id));
}

test("uninstall source filters revoke stale consent and Store uses a separate confirmed flow", async (t) => {
  const page = await browserPage(t, true);
  await siteReady(page);
  await page.getByTestId("nav-uninstall").click();
  await listApps(page, 0, [vendorApp, storeApp]);
  await page.getByTestId("apps-source-desktop").click();
  assert.equal(await page.getByTestId("apps-row").count(), 1);
  await page.getByTestId("apps-row").first().click();
  await acknowledgeClear(page, 0);
  await emit(page, await request(page, "apps.inspect"), "ok", detailResponse(vendorApp, { signature: "未检测到数字签名" }));
  await page.getByTestId("apps-detail").getByText("未检测到数字签名", { exact: true }).waitFor();
  await page.getByTestId("apps-source-store").click();
  await acknowledgeClear(page, 1);
  assert.equal(await page.getByTestId("apps-action").count(), 0);
  assert.equal(await page.getByTestId("apps-row").count(), 1);
  await page.getByTestId("apps-row").getByText(storeApp.name).click();
  await acknowledgeClear(page, 2);
  await emit(page, await request(page, "apps.inspect", 1), "ok", detailResponse(storeApp, {
    state: "store", message: "", path: null, arguments: [], mayPrompt: false, token: "store-confirm",
    signature: "Windows 应用包签名类型已核对",
  }));
  await page.getByTestId("apps-detail").getByText("Microsoft Store 应用移除", { exact: true }).waitFor();
  assert.equal(await page.getByTestId("apps-settings").count(), 0);
  await page.getByTestId("apps-action").click();
  const dialog = page.getByRole("dialog", { name: "为当前用户移除「Store Sample」？" });
  await dialog.waitFor();
  await dialog.getByText("签名状态：Windows 应用包签名类型已核对", { exact: true }).waitFor();
  await page.waitForFunction(() => document.activeElement?.textContent?.trim() === "取消");
  await dialog.getByRole("button", { name: "取消", exact: true }).click();
  assert.equal(await page.evaluate(() => window.testHost.sent.some(m => m.op === "apps.submit")), false);
  await page.getByTestId("apps-action").click();
  await dialog.getByRole("button", { name: "移除应用", exact: true }).click();
  const submitted = await request(page, "apps.submit");
  assert.deepEqual(submitted.args, { id: storeApp.id, token: "store-confirm" });
  await emit(page, submitted, "ok", { id: storeApp.id, state: "requested", message: "", canCheck: true });
  await page.getByTestId("apps-check").click();
  await emit(page, await request(page, "apps.check"), "ok", { id: storeApp.id, state: "removed", message: "已核实当前用户的原应用包已移除。" });
  await page.getByTestId("apps-check-result").getByText("当前用户的应用包已移除", { exact: true }).waitFor();
  assert.equal(await page.getByTestId("apps-inspect-location").count(), 0);
});

test("vendor and Windows confirmations show the exact target before a single submission", async (t) => {
  const page = await browserPage(t, true);
  await siteReady(page);
  await page.getByTestId("nav-uninstall").click();
  await listApps(page, 0, [vendorApp, windowsApp], ["一处登记来源不可读。"]);
  await page.getByText("一处登记来源不可读。", { exact: true }).waitFor();
  assert.equal(await page.getByTestId("nav-uninstall").getAttribute("aria-current"), "page");
  assert.equal(await page.evaluate(() => window.testHost.sent.some((m) => m.op === "native.open")), false);
  await page.getByTestId("apps-filter").fill("atlas labs");
  assert.equal(await page.getByTestId("apps-row").count(), 1);
  await page.getByTestId("apps-row").first().press("Enter");
  const clear1 = await acknowledgeClear(page, 0);
  const inspect = await request(page, "apps.inspect");
  assert.deepEqual(inspect.args, { id: vendorApp.id });
  await assertBefore(page, clear1, inspect);
  assert.equal(await page.getByTestId("apps-action").count(), 0);
  await emit(page, inspect, "ok", detailResponse());
  const action = page.getByTestId("apps-action");
  await action.waitFor();
  assert.equal(await page.locator(".desktop-apps-grid").evaluate((grid) => getComputedStyle(grid).gridTemplateColumns.split(" ").length), 2);
  if (process.env.FOLDERLENS_SCREENSHOT_DIR) await page.screenshot({ path: join(process.env.FOLDERLENS_SCREENSHOT_DIR, "uninstall-900.png"), animations: "disabled" });
  await action.click();
  const dialog = page.getByRole("dialog", { name: "启动「Atlas Studio」的卸载程序？" });
  await dialog.waitFor();
  await page.waitForFunction(() => document.activeElement?.textContent?.trim() === "取消");
  const technical = dialog.getByTestId("apps-confirm-technical");
  assert.equal(await technical.getAttribute("open"), null);
  assert.match(await dialog.innerText(), /Atlas Labs[\s\S]*将打开软件自带的卸载程序/);
  for (const text of [vendorPath, "HKCU · 64 位", "/wizard", "Two Words"])
    assert.ok(!(await dialog.innerText()).includes(text), text);
  await page.keyboard.press("Shift+Tab");
  assert.equal(await technical.locator("summary").evaluate(node => node === document.activeElement), true);
  await page.keyboard.press("Enter");
  assert.notEqual(await technical.getAttribute("open"), null);
  assert.equal(await page.evaluate(() => window.testHost.sent.some(m => m.op === "apps.submit")), false);
  for (const label of [vendorPath, "Atlas Labs", "HKCU · 64 位", "/wizard", "Two Words", "Windows 可能要求管理员确认", "无需用管理员身份重开 FolderLens"]) {
    assert.ok((await dialog.innerText()).includes(label), label);
  }
  await page.setViewportSize({ width: 600, height: 400 });
  for (const name of ["取消", "启动卸载程序"]) {
    const box = await dialog.getByRole("button", { name, exact: true }).boundingBox();
    assert.ok(box && box.y >= 0 && box.y + box.height <= 400);
  }
  await page.keyboard.press("Escape");
  await dialog.waitFor({ state: "hidden" });
  assert.equal(await action.evaluate((el) => el === document.activeElement), true);
  assert.equal(await page.evaluate(() => window.testHost.sent.some((m) => m.op === "apps.submit")), false);
  await action.click();
  await dialog.getByRole("button", { name: "启动卸载程序", exact: true }).evaluate((el) => { el.click(); el.click(); });
  const submit = await request(page, "apps.submit");
  assert.deepEqual(submit.args, { id: vendorApp.id, token: "vendor-confirm" });
  await emit(page, submit, "ok", { id: vendorApp.id, state: "started", message: "卸载程序已启动。", canCheck: true });
  await page.getByTestId("apps-status").getByText("已启动卸载程序", { exact: true }).waitFor();
  assert.equal(await page.evaluate(() => window.testHost.sent.filter((m) => m.op === "apps.submit").length), 1);
  assert.equal(await page.getByTestId("apps-action").count(), 0);
  assert.equal(await page.evaluate(() => window.testHost.sent.some((m) => m.op === "apps.check")), false);
  const outcomes = [["present", "安装记录仍在"], ["removed", "安装记录已移除"], ["changed", "安装登记已变化"], ["unknown", "无法核实安装记录"]];
  for (const [index, [state, label]] of outcomes.entries()) {
    await page.getByTestId("apps-check").click();
    const check = await request(page, "apps.check", index);
    assert.deepEqual(check.args, { id: vendorApp.id });
    await emit(page, check, "ok", { id: vendorApp.id, state, message: "仅核对原安装记录。" });
    await page.getByTestId("apps-check-result").getByText(label, { exact: true }).waitFor();
  }
  assert.equal(await page.getByText(/已卸载|卸载成功/).count(), 0);

  await page.setViewportSize({ width: 1280, height: 800 });
  await page.getByTestId("theme-toggle").selectOption("dark");
  await page.getByTestId("apps-filter").clear();
  await page.getByTestId("apps-row").filter({ hasText: windowsApp.name }).click();
  const clear2 = await acknowledgeClear(page, 1);
  const windowsInspect = await request(page, "apps.inspect", 1);
  await assertBefore(page, clear2, windowsInspect);
  await emit(page, windowsInspect, "ok", detailResponse(windowsApp, {
    state: "windows", message: "Windows 单项卸载", path: windowsPath,
    arguments: ["/x", windowsTarget], token: "windows-confirm",
  }));
  await action.click();
  const windowsDialog = page.getByRole("dialog", { name: "由 Windows 卸载「Windows Sample」？" });
  await windowsDialog.getByText("查看技术细节", { exact: true }).click();
  await windowsDialog.getByText(windowsPath, { exact: true }).waitFor();
  await windowsDialog.getByText(windowsTarget, { exact: true }).waitFor();
  assert.equal(await page.locator(".desktop-apps-grid").evaluate((grid) => getComputedStyle(grid).gridTemplateColumns.split(" ").length), 2);
  if (process.env.FOLDERLENS_SCREENSHOT_DIR) await page.screenshot({ path: join(process.env.FOLDERLENS_SCREENSHOT_DIR, "uninstall-1280-dark-confirm.png"), animations: "disabled" });
  await windowsDialog.getByRole("button", { name: "卸载", exact: true }).click();
  const windowsSubmit = await request(page, "apps.submit", 1);
  assert.deepEqual(windowsSubmit.args, { id: windowsApp.id, token: "windows-confirm" });
  await emit(page, windowsSubmit, "ok", { id: windowsApp.id, state: "requested", message: "等待 Windows 确认。", canCheck: true });
  await page.getByTestId("apps-status").getByText("已发出卸载请求", { exact: true }).waitFor();
});

test("Windows handoff consent shows the verified off-Program Files path and signature", async (t) => {
  const page = await browserPage(t, true);
  await siteReady(page);
  await page.getByTestId("nav-uninstall").click();
  await listApps(page, 0, [windowsApp]);
  await page.getByTestId("apps-row").click();
  await acknowledgeClear(page, 0);
  const note = "卸载程序不在标准 Program Files 目录；已核验数字签名和目录保护。";
  const offProgramFiles = "D:\\Software\\Windows Sample\\Uninstall.exe";
  await emit(page, await request(page, "apps.inspect"), "ok", detailResponse(windowsApp, {
    state: "windows", message: note, path: offProgramFiles, arguments: ["/removeonly"], signature: "Sample Tools", nonStandardDirectory: true, mayPrompt: true, token: "windows-confirm",
  }));
  const detail = page.getByTestId("apps-detail");
  await detail.getByText(note, { exact: true }).waitFor({ timeout: 4000 });
  const detailWarning = detail.getByTestId("apps-risk-warning");
  assert.match(await detailWarning.innerText({ timeout: 4000 }), /Program Files.*核对发行商/);
  assert.doesNotMatch(await detailWarning.innerText(), /未检测到/);
  await page.getByTestId("apps-action").click();
  const dialog = page.getByRole("dialog", { name: "由 Windows 卸载「Windows Sample」？" });
  await dialog.getByText(note, { exact: true }).waitFor();
  await dialog.getByText("签名状态：Sample Tools", { exact: true }).waitFor();
  assert.equal(await dialog.getByTestId("apps-risk-warning").innerText(), await detailWarning.innerText());
  await page.waitForFunction(() => document.activeElement?.textContent?.trim() === "取消");
  await dialog.getByText("查看技术细节", { exact: true }).click();
  await dialog.getByText(offProgramFiles, { exact: true }).waitFor();
  await dialog.getByText("/removeonly", { exact: true }).waitFor();
  await dialog.getByRole("button", { name: "取消", exact: true }).click();
  assert.equal(await page.evaluate(() => window.testHost.sent.filter(item => item.op === "apps.submit").length), 0);
});

test("unsigned vendor uninstall warns before action without changing confirmation behavior", async (t) => {
  const page = await browserPage(t, true);
  await siteReady(page);
  await page.getByTestId("nav-uninstall").click();
  await listApps(page, 0, [vendorApp]);
  await page.getByTestId("apps-row").click();
  await acknowledgeClear(page, 0);
  await emit(page, await request(page, "apps.inspect"), "ok", detailResponse(vendorApp, {
    signature: "未检测到数字签名",
  }));
  const warning = page.getByTestId("apps-detail").getByTestId("apps-risk-warning");
  const warningText = await warning.innerText({ timeout: 4000 });
  assert.match(warningText, /未检测到.*数字签名/);
  assert.match(warningText, /确认软件来源可信/);
  assert.doesNotMatch(warningText, /Program Files/, "the page does not infer directory safety from the path");
  await page.getByTestId("apps-action").click();
  const dialog = page.getByRole("dialog", { name: "启动「Atlas Studio」的卸载程序？" });
  assert.equal(await dialog.getByTestId("apps-risk-warning").innerText(), warningText);
  await page.waitForFunction(() => document.activeElement?.textContent?.trim() === "取消");
  await dialog.getByRole("button", { name: "取消", exact: true }).click();
  assert.equal(await page.evaluate(() => window.testHost.sent.filter(item => item.op === "apps.submit").length), 0);
});

test("switching rows, filtering, refreshing and reopening never adopts a late uninstall result", async (t) => {
  const page = await browserPage(t, true);
  await siteReady(page);
  await startScan(page);
  await page.getByTestId("nav-uninstall").click();
  await listApps(page);
  const row = (app) => page.getByTestId("apps-row").filter({ hasText: app.name });
  await row(vendorApp).click();
  await acknowledgeClear(page, 0);
  const slowVendor = await request(page, "apps.inspect");
  await row(windowsApp).click();
  await acknowledgeClear(page, 1);
  const missing = await request(page, "apps.inspect", 1);
  const missingPath = "C:\\Program Files\\Sample\\Missing.exe";
  await emit(page, missing, "ok", detailResponse(windowsApp, {
    state: "missing", message: "找不到卸载文件。", path: missingPath, token: null,
    arguments: [], mayPrompt: false,
  }));
  await emit(page, slowVendor, "ok", detailResponse());
  await page.getByTestId("apps-detail").getByText("找不到卸载文件。", { exact: true }).waitFor();
  assert.equal(await page.getByTestId("apps-path").innerText(), missingPath);
  assert.equal(await page.getByTestId("apps-action").count(), 0);
  await page.getByTestId("apps-settings").click();
  const settings = await request(page, "apps.settings");
  assert.deepEqual(settings.args, {});
  await emit(page, settings, "ok", { opened: false });
  await page.getByTestId("apps-detail").getByRole("alert").waitFor();

  await page.getByTestId("apps-filter").fill(vendorApp.publisher);
  await acknowledgeClear(page, 2);
  assert.equal(await page.getByTestId("apps-path").count(), 0);
  await page.getByTestId("apps-filter").clear();
  await row(windowsApp).waitFor();
  assert.equal(await row(windowsApp).getAttribute("aria-pressed"), "false");
  assert.equal(await page.getByTestId("apps-path").count(), 0);
  assert.equal(await page.getByTestId("apps-action").count(), 0);
  await row(vendorApp).click();
  await acknowledgeClear(page, 3);
  const refreshOld = await request(page, "apps.inspect", 2);
  await page.getByTestId("apps-refresh").click();
  const clearRefresh = await acknowledgeClear(page, 4);
  const refresh = await listApps(page, 1);
  await assertBefore(page, clearRefresh, refresh);
  await emit(page, refreshOld, "ok", detailResponse());
  assert.equal(await page.getByTestId("apps-path").count(), 0);
  await row(vendorApp).click();
  await acknowledgeClear(page, 5);
  const leaveOld = await request(page, "apps.inspect", 3);
  await page.getByTestId("nav-disk").click();
  const clearLeave = await acknowledgeClear(page, 6);
  assert.equal(await page.getByTestId("disk-current-path").innerText(), rootPath);
  await page.getByTestId("nav-uninstall").click();
  const reopen = await listApps(page, 2);
  await assertBefore(page, clearLeave, reopen);
  await emit(page, leaveOld, "ok", detailResponse());
  assert.equal(await page.getByTestId("apps-path").count(), 0);
  assert.equal(await page.getByTestId("apps-action").count(), 0);
  assert.equal(await page.getByTestId("apps-status").count(), 0);
});

test("refresh revokes open uninstall consent before the replacement list arrives", async (t) => {
  const page = await browserPage(t, true);
  await siteReady(page);
  await page.getByTestId("nav-uninstall").click();
  await listApps(page);
  await page.getByTestId("apps-row").first().click();
  await acknowledgeClear(page, 0);
  await emit(page, await request(page, "apps.inspect"), "ok", detailResponse());
  await page.getByTestId("apps-action").click();
  const dialog = page.getByRole("dialog");
  await dialog.waitFor();
  assert.match(await dialog.innerText(), /Atlas Studio/);

  // Exercise the refresh handler while consent is open without a user click through the modal.
  await page.getByTestId("apps-refresh").evaluate((button) => button.click());
  await dialog.waitFor({ state: "detached" });
  for (const id of ["apps-path", "apps-action", "apps-check-result"]) {
    assert.equal(await page.getByTestId(id).count(), 0);
  }
  await acknowledgeClear(page, 1);
  await listApps(page, 1);
  assert.equal(await page.getByTestId("apps-row").first().getAttribute("aria-pressed"), "false");
  assert.equal(await page.getByTestId("apps-action").count(), 0);
  assert.equal(await page.evaluate(() => window.testHost.sent.filter((m) => m.op === "apps.submit").length), 0);
});

test("same-name uninstall records show only the selected registration and target", async (t) => {
  const page = await browserPage(t, true);
  await siteReady(page);
  await page.getByTestId("nav-uninstall").click();
  const sharedName = "Atlas Tools";
  const records = [{ ...vendorApp, name: sharedName, installLocation: "D:\\Apps\\Atlas" },
    { ...windowsApp, name: sharedName, installLocation: "G:\\Other install\\Atlas" }];
  await listApps(page, 0, records);
  await page.getByTestId("apps-filter").fill(sharedName);
  assert.equal(await page.getByTestId("apps-row").count(), 2);
  for (const [index, record] of records.entries()) {
    const alternative = records[1 - index];
    await page.getByTestId("apps-row").filter({ hasText: record.publisher }).click();
    await acknowledgeClear(page, index);
    const inspect = await request(page, "apps.inspect", index);
    assert.deepEqual(inspect.args, { id: record.id });
    const path = index === 0 ? vendorPath : windowsPath;
    await emit(page, inspect, "ok", detailResponse(record, { path, token: `confirmation-${index}` }));
    const summary = await page.getByTestId("apps-detail").innerText();
    assert.ok(summary.includes("登记安装位置") && summary.includes(record.installLocation));
    assert.ok(!summary.includes(alternative.installLocation));
    await page.getByTestId("apps-action").click();
    const dialog = page.getByRole("dialog");
    await dialog.getByText("查看技术细节", { exact: true }).click();
    for (const text of [sharedName, path, record.source]) assert.ok((await dialog.innerText()).includes(text));
    for (const text of [index === 0 ? windowsPath : vendorPath, alternative.source]) {
      assert.ok(!(await dialog.innerText()).includes(text), `mixed registration details: ${text}`);
    }
    await dialog.getByRole("button", { name: "取消", exact: true }).click();
  }
  assert.equal(await page.evaluate(() => window.testHost.sent.filter((m) => m.op === "apps.submit").length), 0);
});

for (const operation of ["apps.submit", "apps.check"]) {
  test(`a late ${operation} reply stays with its originating uninstall selection`, async (t) => {
    const page = await browserPage(t, true);
    await page.emulateMedia({ reducedMotion: "reduce" });
    await siteReady(page);
    await page.getByTestId("nav-uninstall").click();
    await listApps(page);
    const row = (app) => page.getByTestId("apps-row").filter({ hasText: app.name });
    await row(vendorApp).click();
    await acknowledgeClear(page, 0);
    await emit(page, await request(page, "apps.inspect"), "ok", detailResponse());
    await page.getByTestId("apps-action").click();
    await page.getByRole("dialog").getByRole("button", { name: "启动卸载程序", exact: true }).click();
    const submission = await request(page, "apps.submit");
    assert.deepEqual(submission.args, { id: vendorApp.id, token: "vendor-confirm" });
    const attempt = { id: vendorApp.id, state: "started", message: "首个样本已启动。", canCheck: true };
    let late = submission;
    let reply = attempt;
    if (operation === "apps.check") {
      await emit(page, submission, "ok", attempt);
      const check = page.getByTestId("apps-check");
      await check.click();
      late = await request(page, "apps.check");
      assert.deepEqual(late.args, { id: vendorApp.id });
      assert.equal(await check.locator("svg").evaluate((svg) => getComputedStyle(svg).animationName), "none");
      reply = { id: vendorApp.id, state: "removed", message: "首个样本核对完成。" };
    }

    await row(windowsApp).click();
    await acknowledgeClear(page, 1);
    const inspect = await request(page, "apps.inspect", 1);
    assert.deepEqual(inspect.args, { id: windowsApp.id });
    await emit(page, inspect, "ok", detailResponse(windowsApp, {
      state: "windows", message: "Windows 单项卸载", path: windowsPath, token: "windows-confirm",
    }));
    await page.getByTestId("apps-action").waitFor();
    await emit(page, late, "ok", reply);
    await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    const detail = page.getByTestId("apps-detail");
    assert.equal(await detail.getByRole("heading").innerText(), windowsApp.name);
    assert.equal(await detail.getByTestId("apps-path").innerText(), windowsPath);
    assert.equal(await detail.getByTestId("apps-status").count(), 0);
    assert.equal(await detail.getByTestId("apps-check-result").count(), 0);
    assert.equal(await detail.getByTestId("apps-action").isEnabled(), true);
  });
}

test("a failed submit transport does not imply a cancellation, success, or automatic retry", async (t) => {
  const page = await browserPage(t, true);
  await siteReady(page);
  await page.getByTestId("nav-uninstall").click();
  await listApps(page, 0, [vendorApp]);
  await page.getByTestId("apps-row").first().click();
  await acknowledgeClear(page, 0);
  await emit(page, await request(page, "apps.inspect"), "ok", detailResponse());
  await page.getByTestId("apps-action").click();
  await page.getByRole("dialog").getByRole("button", { name: "启动卸载程序", exact: true }).click();
  const submit = await request(page, "apps.submit");
  await emit(page, submit, "error", "连接中断。");
  await page.getByTestId("apps-status").getByText("未确认请求是否送达", { exact: true }).waitFor();
  assert.equal(await page.getByTestId("apps-action").count(), 0);
  assert.equal(await page.evaluate(() => window.testHost.sent.filter((m) => m.op === "apps.submit").length), 1);
  assert.equal(await page.evaluate(() => window.testHost.sent.some((m) => m.op === "apps.check")), false);
  await page.getByTestId("apps-check").click();
  const check = await request(page, "apps.check");
  assert.deepEqual(check.args, { id: vendorApp.id });
  await emit(page, check, "ok", { id: vendorApp.id, state: "unknown", message: "没有可核对的卸载请求。" });
  await page.getByTestId("apps-check-result").getByText("无法核实安装记录", { exact: true }).waitFor();
  assert.equal(await page.getByText(/已卸载|卸载成功/).count(), 0);

  await page.getByTestId("apps-refresh").click();
  await acknowledgeClear(page, 1);
  await listApps(page, 1, [vendorApp]);
  assert.equal(await page.getByTestId("apps-check-result").count(), 0, "refresh drops the outcome from the old list");
  assert.equal(await page.getByTestId("apps-action").count(), 0, "refresh requires choosing a new row");
  await page.getByTestId("nav-disk").click();
  await acknowledgeClear(page, 2);
  await page.getByTestId("nav-uninstall").click();
  const refreshed = { ...vendorApp, id: "app-vendor-fresh" };
  await listApps(page, 2, [refreshed]);
  await page.getByTestId("apps-row").first().click();
  await acknowledgeClear(page, 3);
  const inspect = await request(page, "apps.inspect", 1);
  assert.deepEqual(inspect.args, { id: refreshed.id });
  await emit(page, inspect, "ok", detailResponse(refreshed, {
    token: null, attempt: { state: "uncertain", message: "没有宿主回执。", canCheck: true },
  }));
  await page.getByTestId("apps-status").getByText("未确认请求是否送达", { exact: true }).waitFor();
  assert.equal(await page.getByTestId("apps-action").count(), 0);
  assert.equal(await page.getByRole("dialog").count(), 0);
  assert.equal(await page.evaluate(() => window.testHost.sent.filter((m) => m.op === "apps.submit").length), 1);
});

test("a background disk confirmation waits for the disk tab without trapping focus", async (t) => {
  const page = await browserPage(t, true);
  await siteReady(page);
  await startScan(page);
  await page.getByTestId("disk-remember").click();
  const remember = await request(page, "disk.remember");
  await page.getByTestId("nav-uninstall").click();
  await listApps(page);
  await emit(page, remember, "ok", { state: "replaceRequired", message: "替换将覆盖上次记录。" });
  const input = page.getByTestId("apps-filter");
  await input.focus();
  await page.keyboard.press("Tab");
  assert.equal(await page.getByTestId("apps-refresh").evaluate((button) => document.activeElement === button), true);
  await page.getByTestId("nav-disk").click();
  await acknowledgeClear(page, 0);
  const dialog = page.getByRole("dialog", { name: "替换上次记录？" });
  await dialog.waitFor();
  await page.waitForFunction(() => document.activeElement?.textContent?.trim() === "取消");
  await page.keyboard.press("Escape");
  assert.equal(await page.getByTestId("disk-current-path").innerText(), rootPath);
});

test("navigation adopts a new page id, compare keeps the directory and a located root item can return to ranking", async (t) => {
  const page = await browserPage(t, true);
  await siteReady(page);
  await startScan(page);

  await page.getByTestId("disk-row").filter({ hasText: "素材" }).click();
  await page.getByTestId("disk-enter").click();
  const enter = await request(page, "disk.enter");
  assert.deepEqual(enter.args, { scanId: "scan-1", id: "assets" });
  await emit(page, enter, "ok", results("scan-2", { path: folder.fullPath, rows: [], notice: "" }));
  await page.getByText(folder.fullPath, { exact: true }).waitFor();

  await page.getByTestId("disk-compare").click();
  const compare = await request(page, "disk.compare");
  assert.deepEqual(compare.args, { scanId: "scan-2" });
  await emit(page, compare, "ok", { message: "", rows: [{
    name: "素材", kind: "文件夹", before: "9007199254740992", after: "9007199256838144", delta: "2097152", state: "增加",
  }] });
  assert.equal(await page.getByTestId("disk-compare-panel").getByText("+2.00 MB", { exact: true }).innerText(), "+2.00 MB");
  assert.equal(await page.getByTestId("disk-compare-panel").getByText("+2,097,152 字节", { exact: true }).innerText(), "+2,097,152 字节");
  await page.getByTestId("disk-ranking").click();
  assert.equal(await page.getByTestId("disk-current-path").innerText(), folder.fullPath);

  await page.getByTestId("disk-up").click();
  const up = await request(page, "disk.up");
  assert.deepEqual(up.args, { scanId: "scan-2" });
  await emit(page, up, "ok", results("scan-3"));

  await page.getByTestId("disk-row").filter({ hasText: "archive.zip" }).click();
  await page.getByTestId("disk-locate").click();
  const locate = await request(page, "disk.locate");
  assert.deepEqual(locate.args, { scanId: "scan-3", id: "artifact" });
  await emit(page, locate, "ok", results("scan-4", { rows: [file("located")], locatedId: "located" }));
  await page.getByText("已定位", { exact: true }).waitFor();
  assert.equal(await page.getByTestId("disk-current-path").innerText(), rootPath);
  await page.getByTestId("disk-root").click();
  const root = await request(page, "disk.root");
  assert.deepEqual(root.args, { scanId: "scan-4" });
  await emit(page, root, "ok", results("scan-5"));
  await page.waitForFunction(() => document.querySelectorAll('[data-testid="disk-row"]').length === 3);
});

test("cancel is acknowledged before retry and replacing a baseline defaults to Cancel", async (t) => {
  const page = await browserPage(t, true);
  await siteReady(page);
  const first = await startScan(page);
  await page.getByTestId("disk-scan-path").click();
  const scan = await request(page, "disk.scan", 1);
  await emit(page, first, "progress", "旧扫描");
  await emit(page, scan, "progress", "正在读取新路径");
  await page.getByText("正在读取新路径", { exact: true }).waitFor();
  assert.equal(await page.getByText("旧扫描", { exact: true }).count(), 0);
  await page.getByTestId("disk-cancel").click();
  const cancel = await request(page, "host.cancel");
  assert.deepEqual(cancel.args, { requestId: scan.id });
  assert.equal(await page.getByTestId("disk-retry").count(), 0);
  await emit(page, cancel, "ok", { cancelled: true });
  await page.getByText("正在结束本次操作", { exact: true }).waitFor();
  assert.equal(await page.getByTestId("disk-retry").count(), 0);
  await emit(page, scan, "error", "已取消本次操作。");
  assert.equal(await page.getByTestId("disk-current-path").innerText(), rootPath);
  await page.getByTestId("disk-retry").click();
  const retry = await request(page, "disk.scan", 2);
  assert.deepEqual(retry.args, scan.args);
  await emit(page, retry, "ok", results("scan-2"));

  await page.getByTestId("disk-remember").click();
  const ask = await request(page, "disk.remember");
  assert.deepEqual(ask.args, { scanId: "scan-2", replace: false });
  await emit(page, ask, "ok", { state: "replaceRequired", message: "替换将覆盖上次记录。" });
  const dialog = page.getByRole("dialog", { name: "替换上次记录？" });
  const cancelDialog = dialog.getByRole("button", { name: "取消", exact: true });
  await cancelDialog.waitFor();
  await page.waitForFunction(() => document.activeElement?.textContent?.trim() === "取消");
  await page.setViewportSize({ width: 600, height: 400 });
  const confirm = dialog.getByRole("button", { name: "替换记录", exact: true });
  for (const element of [cancelDialog, confirm]) {
    const box = await element.boundingBox();
    assert.ok(box && box.y >= 0 && box.y + box.height <= 400);
  }
  await cancelDialog.click();
  assert.equal(await page.evaluate(() => window.testHost.sent.filter((m) => m.op === "disk.remember").length), 1);
  await page.getByTestId("disk-remember").click();
  await emit(page, await request(page, "disk.remember", 1), "ok", { state: "replaceRequired", message: "替换将覆盖上次记录。" });
  await dialog.getByRole("button", { name: "替换记录", exact: true }).click();
  const replace = await request(page, "disk.remember", 2);
  assert.deepEqual(replace.args, { scanId: "scan-2", replace: true });
  await emit(page, replace, "ok", { state: "saved", message: "已记住新记录。" });
  await page.getByTestId("disk-notice").getByText("已记住新记录。", { exact: true }).waitFor();
});

test("when no system drive is identified the real folder picker and retry still work", async (t) => {
  const page = await browserPage(t, true);
  await page.getByTestId("nav-disk").click();
  await emit(page, await request(page, "disk.info"), "ok", { systemRoot: null, freeBytes: null, totalBytes: null });
  await page.getByTestId("host-info-error").getByText("未能识别系统盘。", { exact: true }).waitFor();
  assert.equal(await page.getByTestId("disk-scan-system").isDisabled(), true);
  assert.equal(await page.getByTestId("disk-manual-path").isEnabled(), true);
  await page.getByTestId("disk-manual-path").fill(rootPath);
  assert.equal(await page.getByTestId("disk-scan-prefill-empty").isEnabled(), true);
  assert.equal(await page.getByTestId("disk-scan-system-empty").isDisabled(), true);
  assert.equal(await page.evaluate(() => window.testHost.sent.some(m => m.op === "disk.scan")), false);
  await page.getByTestId("disk-manual-path").fill("");
  const pickButton = page.getByTestId("disk-choose-folder");
  await pickButton.click();
  const pick = await request(page, "dialog.chooseFolder");
  assert.deepEqual(pick.args, {});
  await emit(page, pick, "ok", { path: null });
  await pickButton.click();
  assert.equal(await page.evaluate(() => window.testHost.sent.some((m) => m.op === "disk.scan")), false);
  await emit(page, await request(page, "dialog.chooseFolder", 1), "ok", { path: rootPath });
  const scan = await request(page, "disk.scan");
  assert.deepEqual(scan.args, { path: rootPath });
  await emit(page, scan, "error", "无法读取该位置：当前账户没有权限。");
  await page.getByTestId("disk-notice").getByRole("alert").waitFor();
  assert.equal(await page.getByTestId("disk-row").count(), 0);
  await page.getByTestId("disk-retry").click();
  const retry = await request(page, "disk.scan", 1);
  assert.deepEqual(retry.args, { path: rootPath });
  await emit(page, retry, "ok", results("scan-retry", { rows: [] }));
  assert.equal(await page.getByTestId("disk-current-path").innerText(), rootPath);
});
