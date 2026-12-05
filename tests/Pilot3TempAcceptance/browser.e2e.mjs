import assert from "node:assert/strict";
import { existsSync } from "node:fs";
import { createRequire } from "node:module";
import { join, resolve, sep } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import test from "node:test";
const { chromium } = createRequire(new URL("../../web/package.json", import.meta.url))("playwright-core");

const dist = process.env.FOLDERLENS_DIST ? pathToFileURL(resolve(process.env.FOLDERLENS_DIST) + sep) :
  new URL("../../web/dist-desktop/", import.meta.url);
const url = "https://folderlens.example/desktop.html";
const edge = process.env.FOLDERLENS_BROWSER || [
  process.env["ProgramFiles(x86)"], process.env.ProgramFiles,
].filter(Boolean).map((p) => join(p, "Microsoft", "Edge", "Application", "msedge.exe")).find(existsSync);
const key = (n) => n.toString(16).padStart(32, "0");
const stageHelp = "先移入安全暂存区（可还原），确认无误后再彻底删除才能腾出空间。";
const time = "2026-11-30T08:00:00+08:00";
const row = (n, name, bytes) => ({ id: key(n), name, path: "H:\\fixture\\Temp\\" + name, bytes, time });
const alpha = row(1, "可暂存.tmp", "1000001");
const beta = row(2, "已变化.tmp", "9");
const copy = { ...alpha, id: key(3) };
const report = (n, action, selectedBytes, items, deltaBytes = null, measurementNote = null) =>
  ({ id: key(n), action, selectedBytes, items, time, deltaBytes, measurementNote });
const item = ({ time: _unused, ...data }, status, detail) => ({ ...data, status, detail });
const stage = report(20, "stage", "1000010", [item(alpha, "success", "已暂存。"), item(beta, "skipped", "文件已变化。")]);
const purge = report(21, "purge", "1000001", [item(copy, "success", "已删除。")], "-7");
const unknown = report(22, "purge", "1000001", [item(copy, "unverified", "等待核实。")], null, "未取得前后读数。");

async function setup(t, viewport = { width: 600, height: 400 }) {
  assert.ok(existsSync(new URL("desktop.html", dist)), "npm run build:desktop must run before the browser check");
  const browser = await chromium.launch({ executablePath: edge });
  t.after(() => browser.close());
  const context = await browser.newContext({ viewport });
  const errors = [];
  const external = [];
  t.after(() => {
    assert.deepEqual(external, []);
    assert.deepEqual(errors, []);
  });
  await context.route("**/*", route => {
    const path = new URL(route.request().url());
    if (path.origin === new URL(url).origin && (path.pathname === "/desktop.html" || /^\/assets\/[\w.-]+$/.test(path.pathname)))
      return route.fulfill({ path: fileURLToPath(new URL(path.pathname.slice(1), dist)) });
    external.push(path.href);
    return route.abort();
  });

  const page = await context.newPage();
  page.setDefaultTimeout(5_000);
  page.on("pageerror", error => errors.push(error.message));
  await page.addInitScript(() => {
    const host = new EventTarget();
    const sent = [];
    const reply = (m, data) => host.dispatchEvent(new MessageEvent("message", { data: { v: 1, id: m.id, kind: "ok", data } }));
    host.postMessage = m => {
      sent.push(m);
      if (m.op === "desktop.view") reply(m, { page: m.args.page });
      if (m.op === "desktop.prefs.get") reply(m, { theme: "system", sizeUnit: "binary" });
      if (m.op === "desktop.prefs.set") reply(m, { theme: m.args.theme ?? "system", sizeUnit: m.args.sizeUnit ?? "binary" });
      if (m.op === "disk.info") reply(m, { systemRoot: "H:\\", freeBytes: "400", totalBytes: "800" });
      if (m.op === "temp.clear") reply(m, { cleared: true });
      if (m.op === "cleanup.downloads.list") reply(m, { rows: [], issue: null });
      if (m.op === "cleanup.recycle.stats") reply(m, { count: 0, bytes: "0" });
      if (m.op === "maintenance.query") reply(m, { operation: m.args.operation, status: {
        component: { estimatedBytes: null, recommended: null }, compactOs: "unknown",
        hibernate: { state: "unknown", bytes: null, battery: "unknown", mode: "unknown" },
      } });
    };
    Object.defineProperty(window.chrome, "webview", { value: host });
    window.tempTest = { sent, reply };
  });
  await page.goto(url);
  const byId = id => page.getByTestId(id);
  const visible = id => byId(id).waitFor();
  const openTemp = async () => { await byId("nav-temp").click(); await visible("temp-page"); };
  const messages = op => page.evaluate(op => window.tempTest.sent.filter(m => m.op === op), op);
  const take = async (op, index = 0) => {
    await page.waitForFunction(([op, i]) => window.tempTest.sent.filter(m => m.op === op).length > i, [op, index]);
    return (await messages(op))[index];
  };
  const reply = (m, data) => page.evaluate(([m, data]) => window.tempTest.reply(m, data), [m, data]);
  const answer = async (op, index, data) => reply(await take(op, index), data);
  const rows = (rows) => ({ rows, issue: null });
  const button = (name) => page.getByRole("button", { name, exact: true });
  const dialog = page.getByRole("dialog");
  const focusedCancel = () => page.waitForFunction(() => document.activeElement?.textContent?.trim() === "取消");
  const choose = async (target, expectedAction, ids, prepareIndex) => {
    await byId(target).click();
    const prepare = await take("temp.prepare", prepareIndex);
    assert.deepEqual(prepare.args, { action: expectedAction, ids });
    const token = key(100 + prepareIndex);
    await reply(prepare, { token, ...prepare.args });
    await dialog.waitFor();
    await focusedCancel();
    return token;
  };
  return { page, byId, visible, openTemp, messages, take, reply, answer, rows, button, dialog, choose };
}

test("temp main surface: checklist, default-cancel focus, 150% equivalent layout, no duplicate submission, and real result semantics", async (t) => {
  const { page, byId, visible, openTemp, messages, take, reply, answer, rows, button, dialog, choose } = await setup(t);

  await openTemp();
  assert.equal((await messages("temp.scan")).length, 0);
  await byId("temp-recovery").click();
  await answer("temp.list", 0, rows([]));
  await page.getByText("暂存清单为空。", { exact: true }).waitFor();
  assert.equal((await messages("temp.scan")).length, 0, "recovery does not trigger a scan");
  await byId("temp-preview").click();
  await byId("temp-scan").click();
  await answer("temp.scan", 0, rows([alpha, beta]));
  await byId("temp-row").filter({ hasText: alpha.name }).getByRole("button", { name: alpha.name }).press("Enter");
  assert.equal(await byId("temp-stage").isDisabled(), true, "highlight is not a check");
  await byId("temp-check").nth(0).check();
  await byId("temp-check").nth(1).check();

  let token = await choose("temp-stage", "stage", [alpha.id, beta.id], 0);
  assert.ok((await dialog.innerText()).includes(alpha.name) && (await dialog.innerText()).includes(beta.name));
  await dialog.getByText(stageHelp, { exact: true }).waitFor();
  for (const name of ["取消", "确认暂存"]) {
    const box = await dialog.getByRole("button", { name, exact: true }).boundingBox();
    assert.ok(box && box.y >= 0 && box.y + box.height <= 400, "confirmation controls remain in the viewport");
  }
  await page.keyboard.press("Enter");
  await dialog.waitFor({ state: "hidden" });
  const cancel = await take("temp.cancel");
  await reply(cancel, { token, cancelled: true });
  assert.deepEqual(cancel.args, { token });
  assert.equal((await messages("temp.commit")).length, 0, "default action is cancel");
  await page.waitForFunction(() => document.activeElement?.getAttribute("data-testid") === "temp-stage");

  token = await choose("temp-stage", "stage", [alpha.id, beta.id], 1);
  await dialog.getByRole("button", { name: "确认暂存", exact: true }).click();
  const send = await take("temp.commit");
  assert.deepEqual(send.args, { token });
  await dialog.waitFor({ state: "hidden" });
  assert.equal((await messages("temp.commit")).length, 1);
  await reply(send, { token, batch: stage });
  await page.getByText(/已安全移入暂存区.*成功 1.+跳过 1.+尚未释放磁盘空间/).waitFor();
  assert.equal((await messages("temp.list")).length, 1, "stage completion must not open recovery automatically");
  await byId("temp-stage-open-recovery").click();
  await answer("temp.list", 1, rows([copy]));
  await byId("temp-restore").waitFor();
  assert.equal(await byId("temp-check").isChecked(), false, "guide never selects files");
  assert.equal(await byId("temp-purge").isDisabled(), true, "guide never authorizes purge");
  assert.equal((await messages("temp.commit")).length, 1, "guide only reads");
  await byId("temp-preview").click();
  await byId("temp-skips").click();
  await answer("temp.history", 0, { batches: [stage] });
  await page.getByText("文件已变化。", { exact: true }).waitFor();
  assert.equal(await page.getByText("已暂存。", { exact: true }).count(), 0, "show only skipped batch items");

  await byId("nav-disk").click();
  await visible("disk-scan-system");
  await openTemp();
  assert.equal((await messages("temp.scan")).length, 1, "re-entry does not scan");
  await byId("temp-recovery").click();
  await answer("temp.list", 2, rows([copy]));
  await byId("temp-row").getByRole("button", { name: copy.name }).waitFor();
  await byId("temp-history").click();
  await answer("temp.history", 1, { batches: [stage] });
  const record = page.getByRole("article").filter({ has: page.getByRole("heading", { name: "暂存", exact: true }) });
  await record.getByText("成功 1 / 跳过 1", { exact: true }).waitFor();
  await record.getByText(`${copy.name} · 成功`, { exact: true }).waitFor();

  await button("暂存清单").click();
  await answer("temp.list", 3, rows([copy]));
  await byId("temp-row").getByRole("button", { name: copy.name }).click();
  await byId("temp-detail").filter({ hasText: copy.name }).waitFor();
  assert.equal(await byId("temp-restore").isDisabled(), true, "highlight is details only for restore");
  assert.equal(await byId("temp-purge").isDisabled(), true, "highlight is details only for purge");
  await byId("temp-check").check();
  assert.equal(await byId("temp-restore").isEnabled(), true);
  assert.equal(await byId("temp-purge").isEnabled(), true);

  token = await choose("temp-purge", "purge", [copy.id], 2);
  const warning = await dialog.innerText();
  assert.ok(warning.includes("不进入回收站") && warning.includes("不可还原"));
  await dialog.getByRole("button", { name: "确认永久删除", exact: true }).click();
  const removal = await take("temp.commit", 1);
  await reply(removal, { token, batch: purge });
  await byId("temp-processing").filter({ hasText: "976.56 KB" }).waitFor();
  assert.equal(await byId("temp-processing").locator("[title]").getAttribute("title"), "1,000,001 字节");
  assert.ok((await byId("temp-space-delta").innerText()).includes("-7 字节"), "volume delta remains exact and signed");
  assert.equal(await byId("temp-processing").count(), 1);

  await byId("nav-disk").click();
  await visible("disk-scan-system");
  await openTemp();
  assert.equal((await messages("temp.scan")).length, 1, "re-entry does not scan");
  await byId("temp-recovery").click();
  await answer("temp.list", 4, rows([]));
  await page.getByText("暂存清单为空。", { exact: true }).waitFor();
  await byId("temp-delete-results").click();
  await answer("temp.history", 2, { batches: [unknown, purge, stage] });
  await byId("temp-space-delta").filter({ hasText: "无法测得" }).waitFor();
  assert.equal(await byId("temp-processing").filter({ hasText: "待核实 1" }).count(), 1);
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), true);
  await byId("theme-toggle").selectOption("dark");
  assert.equal(await page.evaluate(() => document.documentElement.classList.contains("dark")), true);
});

test("recovery checkbox state controls multi-restore, skip jump, and a separately confirmed multi-delete", async t => {
  const { page, byId, openTemp, messages, take, reply, answer, rows, dialog, choose } = await setup(t);
  await openTemp();
  await byId("temp-recovery").click();
  const copies = [row(101, "正常.tmp", "20"), row(102, "同名.tmp", "10"), row(103, "不选.tmp", "7")];
  const checked = () => page.locator('[data-testid="temp-check"]:checked').count();
  const checkAll = byId("temp-recovery-all-check");
  await answer("temp.list", 0, rows(copies));
  await checkAll.waitFor();
  await byId("temp-row").first().click();
  await byId("temp-detail").filter({ hasText: "正常.tmp" }).waitFor();
  assert.equal(await checked(), 0, "row never selects");
  assert.equal(await byId("temp-restore").isDisabled(), true);
  assert.equal(await byId("temp-purge").isDisabled(), true);
  await byId("temp-check").first().check();
  assert.equal(await checkAll.evaluate(input => input.indeterminate), true);
  await checkAll.click();
  assert.equal(await checked(), 3);
  await byId("temp-recovery-clear-all").click();
  assert.equal(await checked(), 0);
  await byId("temp-recovery-select-all").click();
  assert.equal(await checked(), 3);
  await checkAll.click();
  assert.equal(await checked(), 0);
  await byId("temp-recovery-select-all").click();
  await byId("temp-check").last().uncheck();
  assert.equal((await messages("temp.prepare")).length, 0, "selection does not authorize");

  const targets = copies.slice(0, 2);
  const ids = targets.map(c => c.id);
  let token = await choose("temp-restore", "restore", ids, 0);
  assert.match(await dialog.innerText(), /还原所选 2 个暂存副本到原位置.*原位置已有同名文件时跳过/s);
  await page.keyboard.press("Escape");
  await answer("temp.cancel", 0, { token, cancelled: true });
  assert.equal((await messages("temp.commit")).length, 0, "cancel performs no batch restore");
  token = await choose("temp-restore", "restore", ids, 1);
  await dialog.getByRole("button", { name: "确认还原", exact: true }).click();
  const restoreCommit = await take("temp.commit");
  assert.deepEqual(restoreCommit.args, { token });
  const restored = report(30, "restore", "30", [item(targets[0], "success", "已还原。"), item(targets[1], "skipped", "目标已存在，不覆盖。")]);
  await reply(restoreCommit, { token, batch: restored });
  const remaining = [row(104, copies[1].name, copies[1].bytes), row(105, copies[2].name, copies[2].bytes)];
  await answer("temp.list", 1, rows(remaining));
  await byId("temp-restore-result").filter({ hasText: "还原完成 · 成功 1 / 跳过 1" }).waitFor();
  assert.equal(await checked(), 0, "new snapshot never carries old checks");
  await byId("temp-restore-skips").click();
  await answer("temp.history", 0, { batches: [restored, stage] });
  await page.getByText("目标已存在，不覆盖。", { exact: true }).waitFor();
  assert.equal(await page.getByText("已还原。", { exact: true }).count(), 0);
  assert.equal(await page.getByText("文件已变化。", { exact: true }).count(), 0);

  await byId("temp-list").click();
  const finalRows = [row(106, copies[1].name, copies[1].bytes), row(107, copies[2].name, copies[2].bytes)];
  await answer("temp.list", 2, rows(finalRows));
  await byId("temp-recovery-select-all").click();
  token = await choose("temp-purge", "purge", finalRows.map(c => c.id), 2);
  assert.match(await dialog.innerText(), /永久删除所选 2 个暂存副本.*不进入回收站，不可还原/s);
  assert.equal((await messages("temp.commit")).length, 1, "purge needs separate user confirmation");
  await dialog.getByRole("button", { name: "确认永久删除", exact: true }).click();
  const purgeCommit = await take("temp.commit", 1);
  assert.deepEqual(purgeCommit.args, { token });
  const deleted = report(32, "purge", "17", finalRows.map(row => item(row, "success", "已删除。")), "-7");
  await reply(purgeCommit, { token, batch: deleted });
  await byId("temp-processing").filter({ hasText: "成功 2 / 跳过 0" }).waitFor();
  await byId("temp-space-delta").filter({ hasText: "-7 字节" }).waitFor();
});

test("recovery full selection respects the 3500 limit and can be cleared", async t => {
  const { page, byId, openTemp, messages, answer, rows } = await setup(t);
  await openTemp();
  await byId("temp-recovery").click();
  const many = Array.from({ length: 3501 }, (_, i) => row(500 + i, "样本-" + i + ".tmp", "0"));
  await answer("temp.list", 0, rows(many));
  await byId("temp-recovery-selection-limit").filter({ hasText: "全选仅勾选清单前 3500 项" }).waitFor({ timeout: 15_000 });
  assert.equal(await byId("temp-row").count(), 3501);
  assert.equal(await page.locator('[data-testid="temp-check"]:checked').count(), 0);
  await byId("temp-recovery-select-all").click();
  assert.equal(await page.locator('[data-testid="temp-check"]:checked').count(), 3500);
  assert.equal(await byId("temp-check").last().isChecked(), false);
  assert.equal(await byId("temp-check").last().isDisabled(), true);
  await byId("temp-recovery-all-check").click();
  assert.equal(await page.locator('[data-testid="temp-check"]:checked').count(), 0);
  assert.equal(await byId("temp-check").last().isDisabled(), false);
  assert.equal((await messages("temp.prepare")).length + (await messages("temp.commit")).length, 0);
});

test("grouped staging is collapsed and unchecked; system tab auto-reads but opens tools only on explicit clicks", async t => {
  const { page, byId, openTemp, messages, take, reply, answer, dialog, choose } = await setup(t, { width: 900, height: 600 });
  await openTemp();
  assert.equal(await byId("temp-section-l1").textContent(), "日常与软件清理");
  assert.equal(await byId("temp-section-l2").textContent(), "系统深度瘦身");
  const age = byId("temp-age-days");
  assert.equal(await age.inputValue(), "1");
  assert.deepEqual((await age.locator("option").evaluateAll(options => options.map(option => option.value))).sort(), ["0", "1", "3", "7"]);
  assert.equal((await messages("temp.scan")).length, 0);
  await age.selectOption("3");
  assert.equal((await messages("temp.scan")).length, 0);
  await byId("temp-scan").click();
  assert.deepEqual((await take("temp.scan")).args, { ageDays: 3 });
  const dump = { ...row(70, "崩溃.dmp", "5000000"), path: "H:\\fixture\\CrashDumps\\崩溃.dmp", category: "crashDumps" };
  const group = (category, sourcePath, patch) => ({
    category, sourcePath, eligibleCount: 0, eligibleBytes: "0", bytes: "0",
    quality: "complete", lockedCount: 0, skippedCount: 0, canStage: true, reason: null, ...patch,
  });
  await answer("temp.scan", 0, {
    rows: [{ ...alpha, category: "userTemp" }, { ...beta, category: "userTemp" }, dump],
    issue: null,
    groups: [
      group("userTemp", "H:\\fixture\\Temp", {
        eligibleCount: 2, eligibleBytes: "1000010", bytes: "1000010", quality: "partial", lockedCount: 1,
      }),
      group("crashDumps", "H:\\fixture\\CrashDumps", {
        eligibleCount: 1, eligibleBytes: "5000000", bytes: "5000000",
      }),
      group("edgeCache", "H:\\fixture\\Edge\\User Data", {
        bytes: "777000001", canStage: false, blockedByRunning: true, reason: "浏览器正在运行，仅统计。请先关闭浏览器后再暂存。 每个浏览器最多统计 32 个配置目录。",
      }),
      group("chromeCache", "H:\\fixture\\Chrome\\User Data", {
        bytes: "311", canStage: false, reason: "无法核验浏览器已关闭，仅统计。",
      }),
    ],
  });
  await byId("temp-stage").waitFor();
  await page.getByText(stageHelp, { exact: true }).waitFor();
  assert.equal(await byId("temp-stage").isDisabled(), true);
  assert.equal(await byId("temp-check").filter({ visible: true }).count(), 0);
  assert.equal(await page.locator('[data-testid="temp-check"]:checked').count(), 0);
  const userTemp = page.locator('[data-testid="temp-group"][data-category="userTemp"]');
  const crashDumps = page.locator('[data-testid="temp-group"][data-category="crashDumps"]');
  const edge = page.locator('[data-testid="temp-running-group"][data-category="edgeCache"]');
  const chrome = byId("temp-empty-sources");
  assert.match(await userTemp.innerText(), /锁定.*1|1.*锁定/);
  assert.match(await edge.innerText(), /完全关闭/);
  const edgeGuide = edge.getByTestId("temp-browser-running-guidance");
  assert.match(await edgeGuide.innerText(), /后台运行.*重新扫描.*托盘.*启动增强/s);
  assert.equal(await edgeGuide.getByRole("button").count() + await edgeGuide.getByRole("link").count(), 0);
  assert.match(await edge.innerText(), /32 个配置目录/);
  assert.equal(await chrome.getByTestId("temp-browser-running-guidance").count(), 0, "unknown is not reported as running");
  await chrome.locator("summary").click();
  assert.match(await chrome.innerText(), /无法核验浏览器已关闭/);
  assert.equal(await edge.getByTestId("temp-group-select").count(), 0);
  assert.equal(await edge.getByTestId("temp-check").count(), 0);
  await userTemp.getByTestId("temp-group-toggle").click();
  await crashDumps.getByTestId("temp-group-toggle").click();
  assert.equal(await byId("temp-check").filter({ visible: true }).count(), 3);
  await userTemp.getByTestId("temp-group-select").press("Space");
  assert.equal(await userTemp.locator('[data-testid="temp-check"]:checked').count(), 2);
  assert.equal(await crashDumps.locator('[data-testid="temp-check"]:checked').count(), 0);
  await userTemp.getByTestId("temp-group-select").uncheck();
  assert.equal(await byId("temp-stage").isDisabled(), true);
  await crashDumps.getByTestId("temp-group-select").click();
  const token = await choose("temp-stage", "stage", [dump.id], 0);
  await dialog.getByText(stageHelp, { exact: true }).waitFor();
  await page.keyboard.press("Escape");
  assert.deepEqual((await take("temp.cancel")).args, { token });
  await answer("temp.cancel", 0, { token, cancelled: true });
  await dialog.waitFor({ state: "hidden" });
  assert.equal((await messages("temp.commit")).length, 0);

  await age.selectOption("1");
  assert.equal(await byId("temp-row").count(), 0, "changed age retires old eligible IDs");
  assert.equal((await messages("temp.scan")).length, 1);
  await byId("temp-section-l2").click();
  await page.getByRole("region", { name: "Windows 系统空间（交由系统清理）" }).waitFor();
  assert.equal((await messages("temp.system.stats")).length, 1, "system tab automatically reads bounded status");
  assert.equal((await messages("temp.system.settings")).length, 0);
  assert.equal((await messages("maintenance.prepare")).length + (await messages("maintenance.commit")).length, 0);
  assert.deepEqual((await take("temp.system.stats")).args, {});
  await answer("temp.system.stats", 0, { groups: [
    { category: "recycle", sourcePath: null, bytes: "34500001", quality: "complete", reason: null },
    { category: "windowsUpdate", sourcePath: null, bytes: null, quality: "unknown", reason: "需系统权限" },
  ] });
  const update = page.locator('[data-testid="temp-system-row"][data-category="windowsUpdate"]');
  assert.equal(await page.locator('[data-testid="temp-system-row"][data-category="recycle"]').count(), 0);
  await update.getByText("未知", { exact: true }).waitFor();
  assert.match(await update.innerText(), /需系统权限/);
  assert.equal(await byId("temp-check").count(), 0);
  assert.equal(await byId("temp-stage").count(), 0);
  assert.equal(await byId("temp-purge").count(), 0);
  await byId("temp-system-settings").click();
  assert.deepEqual((await take("temp.system.settings")).args, {}, "the WebView cannot supply a URI");
  await answer("temp.system.settings", 0, { opened: true });
  await page.setViewportSize({ width: 600, height: 400 });
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), true);
  assert.equal((await messages("temp.prepare")).length, 1);
});
