import assert from "node:assert/strict";
import { existsSync } from "node:fs";
import { createRequire } from "node:module";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";

const { chromium } = createRequire(new URL("../../web/package.json", import.meta.url))("playwright-core");
const origin = "https://folderlens.example";
const dist = process.env.FOLDERLENS_DISK_UI_DIST || fileURLToPath(new URL("../../web/dist-desktop/", import.meta.url));
const edge = process.env.FOLDERLENS_BROWSER || [process.env["ProgramFiles(x86)"], process.env.ProgramFiles]
  .filter(Boolean).map(path => join(path, "Microsoft", "Edge", "Application", "msedge.exe")).find(existsSync);
const root = "D:\\Pilot4-UI-fixture";
const other = "E:\\Pilot4-target";
const child = root + "\\素材";
const fileName = "样本（不运行）.exe";
const filePath = root + "\\" + fileName;
const savedAt = "2026-11-29T16:10:00+08:00";
const key = n => n.toString(16).padStart(32, "0");
const item = (scanId, i, name, path, kind, bytes, quality = "complete") => ({
  id: scanId + "." + i, name, fullPath: path, kind, bytes, quality,
  status: quality === "partial" ? "部分可读" : quality === "unknown" ? "无法读取" : "完整",
  canBrowse: kind === "folder" && quality !== "unknown", canLocate: kind === "file" && quality === "complete",
});
const result = (n, patch = {}) => {
  const scanId = key(n);
  return {
    scanId, rootPath: root, path: root, notice: "", volumeFreeBytes: "12345678", volumeTotalBytes: "912345678",
    rootBytes: "4500012", rootQuality: "partial", locatedId: null,
    rows: [
      item(scanId, 0, fileName, filePath, "file", "2500012"),
      item(scanId, 1, "素材", child, "folder", "2000000", "partial"),
      item(scanId, 2, "受限目录", root + "\\受限目录", "folder", null, "unknown"),
    ], ...patch,
  };
};
const done = (message, canPaste = false) => ({ state: "done", message, canPaste });
const confirmation = (n, patch = {}) => ({
  state: "confirm", token: key(n), kind: "recycle", sourcePath: filePath, destinationPath: null,
  message: "等待确认。", canPaste: false, ...patch,
});

let browser;
test.before(async () => {
  assert.ok(existsSync(join(dist, "desktop.html")), "run web/npm run build:desktop before the browser acceptance suite");
  browser = await chromium.launch({ executablePath: edge });
});
test.after(() => browser?.close());

async function setup(t, sizeUnit = "binary", shortcutInfo = null) {
  const context = await browser.newContext({ viewport: { width: 900, height: 600 }, reducedMotion: "reduce" });
  const errors = [];
  const unexpected = [];
  t.after(async () => {
    const clipboardUses = await page.evaluate(() => window.diskTest.unsafeClipboard);
    await context.close();
    assert.deepEqual(errors, []);
    assert.deepEqual(unexpected, []);
    assert.equal(clipboardUses, 0);
  });
  await context.route("**/*", route => {
    const url = new URL(route.request().url());
    if (url.origin === origin && (url.pathname === "/desktop.html" || /^\/assets\/[\w.-]+$/.test(url.pathname)))
      return route.fulfill({ path: join(dist, url.pathname.slice(1)) });
    unexpected.push(url.href);
    return route.abort();
  });
  const page = await context.newPage();
  page.setDefaultTimeout(2500);
  page.on("pageerror", e => errors.push(e.message));
  await page.addInitScript(({ sizeUnit, shortcutInfo }) => {
    // No real shell, filesystem, or clipboard; only typed, recorded messages.
    const host = new EventTarget();
    const diskTest = { sent: [], canPaste: false, holdStatus: false, holdInfo: false, unsafeClipboard: 0 };
    Object.defineProperty(navigator, "clipboard", { get() {
      diskTest.unsafeClipboard++;
      throw new Error("Test must not use the system clipboard");
    } });
    diskTest.reply = (request, data, kind = "ok") => host.dispatchEvent(new MessageEvent("message", {
      data: { v: 1, id: request.id, kind, ...(kind === "ok" ? { data } : { message: data }) },
    }));
    host.postMessage = request => {
      diskTest.sent.push(request);
      let data;
      if (request.op === "desktop.view") data = { page: request.args.page };
      if (request.op === "desktop.prefs.get") data = { theme: "system", sizeUnit };
      if (request.op === "home.overview") data = { drives: [], memory: { totalBytes: null, usedPercent: null }, windowsName: null };
      if (request.op === "disk.info" && !diskTest.holdInfo)
        data = shortcutInfo || { systemRoot: "D:\\", freeBytes: "12345", totalBytes: "54321" };
      if (request.op === "files.status" && !diskTest.holdStatus) data = { scanId: request.args.scanId, canPaste: diskTest.canPaste };
      if (request.op === "files.cancel") data = { state: "cancelled", message: "已取消。", canPaste: diskTest.canPaste };
      if (data) queueMicrotask(() => diskTest.reply(request, data));
    };
    Object.defineProperty(window.chrome, "webview", { value: host });
    window.diskTest = diskTest;
  }, { sizeUnit, shortcutInfo });
  await page.goto(origin + "/desktop.html");
  const by = id => page.getByTestId(id);
  await by("home-memory").waitFor();
  assert.equal(await page.evaluate(() => window.diskTest.sent.some(m => m.op === "disk.info")), false);
  await by("nav-disk").click();
  await by("disk-manual-path").waitFor();
  const sent = op => page.evaluate(op => window.diskTest.sent.filter(m => m.op === op), op);
  const at = async (op, index = 0) => {
    await page.waitForFunction(([op, index]) => window.diskTest.sent.filter(m => m.op === op).length > index, [op, index], { timeout: 2500 });
    return (await sent(op))[index];
  };
  const reply = (request, data, kind = "ok") => page.evaluate(([m, value, type]) => window.diskTest.reply(m, value, type), [request, data, kind]);
  const answer = async (op, index, data) => reply(await at(op, index), data);
  const scan = async (fixture = result(1), index = 0) => {
    await by("disk-manual-path").fill(fixture.rootPath);
    await by("disk-scan-path").click();
    assert.deepEqual((await at("disk.scan", index)).args, { path: fixture.rootPath });
    await answer("disk.scan", index, fixture);
    // A re-scan keeps the previous page mounted until React commits the new receipt.
    // Wait for this receipt's path, not just the already-visible old element.
    await page.waitForFunction(expected => document.querySelector('[data-testid="disk-current-path"]')?.textContent?.trim() === expected,
      fixture.path, { timeout: 5000 });
    assert.equal(await by("disk-current-path").innerText(), fixture.path);
  };
  const row = name => by("disk-row").getByRole("button", { name, exact: true });
  const menu = page.getByRole("menu", { name: "次要文件操作" });
  const choice = name => menu.getByRole("menuitem", { name, exact: true });
  const dialog = page.getByRole("dialog");
  const cancel = dialog.getByRole("button", { name: "取消", exact: true });
  const focused = locator => locator.evaluate(node => document.activeElement === node);
  const canPaste = value => page.evaluate(value => { window.diskTest.canPaste = value; }, value);
  return { page, by, at, sent, reply, answer, scan, row, menu, choice, dialog, cancel, focused, canPaste };
}

test("disk shortcuts only prefill, refresh only on disk, and discard a late previous view reply", async t => {
  const modern = {
    systemRoot: "D:\\", freeBytes: "12345", totalBytes: "54321",
    fixedRoots: ["D:\\", "H:\\"], knownFolders: [{ kind: "downloads", path: "D:\\Users\\QA\\Downloads" }],
  };
  const s = await setup(t, "binary", modern);
  const shortcuts = s.by("disk-shortcuts"), input = s.by("disk-manual-path");
  await shortcuts.waitFor();
  assert.deepEqual((await s.at("disk.info")).args, {});
  assert.equal(await shortcuts.getByTestId("disk-shortcut-desktop").count(), 0);
  assert.equal(await shortcuts.getByTestId("disk-shortcut-documents").count(), 0);
  await shortcuts.getByRole("button", { name: "H: 盘" }).click();
  assert.equal(await input.inputValue(), "H:\\");
  await shortcuts.getByRole("button", { name: "下载" }).press("Enter");
  assert.equal(await input.inputValue(), modern.knownFolders[0].path);
  assert.ok(await s.focused(input));
  assert.deepEqual(await s.sent("disk.scan"), []);

  await s.by("nav-home").click();
  await s.by("home-memory").waitFor();
  assert.equal(await shortcuts.count(), 0);
  assert.equal((await s.sent("disk.info")).length, 1);
  await s.page.evaluate(() => { window.diskTest.holdInfo = true; });
  await s.by("nav-disk").click();
  const delayed = await s.at("disk.info", 1);
  await s.by("nav-home").click();
  await s.by("home-memory").waitFor();
  await s.reply(delayed, modern);
  await s.by("nav-disk").click();
  const refresh = await s.at("disk.info", 2);
  assert.equal(await shortcuts.count(), 0, "discard stale path choices when leaving the disk view");
  await s.reply(refresh, { ...modern, knownFolders: [] });
  await shortcuts.waitFor();
  assert.equal(await shortcuts.getByRole("button", { name: "下载" }).count(), 0);
  await shortcuts.getByRole("button", { name: "H: 盘" }).click();
  await s.by("disk-scan-path").click();
  assert.deepEqual((await s.at("disk.scan")).args, { path: "H:\\" }, "only an explicit scan submits the selected shortcut");
});

async function fits(locator, width, height) {
  const box = await locator.boundingBox();
  assert.ok(box && box.x >= 0 && box.y >= 0 && box.x + box.width <= width && box.y + box.height <= height,
    `control must fit ${width}×${height}; actual ${JSON.stringify(box)}`);
}

test("empty-state scan, right-click and keyboard menu keep the requested target and restore focus", async t => {
  const s = await setup(t);
  await s.by("disk-scan-system-empty").waitFor();
  assert.equal(await s.by("disk-scan-system-empty").innerText(), "查看 D 盘占用");
  assert.equal((await s.sent("disk.scan")).length, 0);
  await s.by("disk-scan-system-empty").click();
  assert.deepEqual((await s.at("disk.scan")).args, { path: "D:\\" });
  const progress = s.page.getByRole("progressbar");
  assert.equal(await progress.getAttribute("aria-valuenow"), null);
  assert.equal(await progress.locator(".desktop-indeterminate").evaluate(el => getComputedStyle(el).animationName), "none");
  await s.answer("disk.scan", 0, result(1, { rootPath: "D:\\", path: "D:\\", rows: [] }));
  await s.scan(result(2), 1);
  assert.match(await s.by("disk-root-bytes").innerText(), /至少 4\.29 MB/);
  await s.row("素材").click();
  assert.equal(await s.page.getByText("移入回收站…", { exact: true }).count(), 0);
  await s.row(fileName).click({ button: "right" });
  await s.menu.waitFor();
  assert.match(await s.by("disk-detail").innerText(), /样本（不运行）/);
  assert.equal(await s.choice("粘贴到当前目录").isDisabled(), true);
  await fits(s.menu, 900, 600);
  await s.page.keyboard.press("Escape");
  assert.equal(await s.menu.count(), 0);
  assert.equal(await s.focused(s.row(fileName)), true);

  await s.row(fileName).press("Shift+F10");
  assert.equal(await s.focused(s.choice("复制")), true);
  await s.page.keyboard.press("ArrowDown");
  assert.equal(await s.focused(s.choice("剪切")), true);
  await s.page.keyboard.press("Tab");
  assert.equal(await s.menu.count(), 0);
  assert.equal(await s.focused(s.row("素材")), true);
  await s.row("受限目录").press("Shift+F10");
  assert.equal(await s.choice("移入回收站…").isDisabled(), true);
  assert.equal((await s.sent("files.recycle")).length, 0);
  await s.page.keyboard.press("Escape");
  await s.row(fileName).click();
  await s.by("disk-file-more").click();
  await s.menu.waitFor();
  await s.by("disk-file-more").click();
  await s.menu.waitFor({ state: "hidden" });
  await s.by("disk-file-more").click();
  await s.choice("复制").click();
  assert.deepEqual((await s.at("files.copy")).args, { scanId: key(2), id: key(2) + ".0" });
  await s.canPaste(true);
  await s.answer("files.copy", 0, done("已复制样本。", true));
  await s.by("disk-notice").getByText("已复制样本。", { exact: true }).waitFor();
  await s.canPaste(false); // Another application replaced the clipboard; the button alone proves nothing.
  await s.by("disk-file-more").click();
  await s.choice("粘贴到当前目录").click();
  const paste = await s.at("files.paste");
  assert.deepEqual(paste.args, { scanId: key(2) });
  await s.reply(paste, "剪贴板已变化，未粘贴。", "error");
  await s.by("disk-notice").getByRole("alert").getByText("剪贴板已变化，未粘贴。", { exact: true }).waitFor();
  assert.equal(await s.dialog.count(), 0);
  assert.equal((await s.sent("files.commit")).length, 0);
  await s.by("disk-file-more").click();
  assert.equal(await s.choice("粘贴到当前目录").isDisabled(), true);
  await s.page.keyboard.press("Escape");
  await s.by("disk-copy-path").click();
  assert.deepEqual((await s.at("files.copyPath")).args, { scanId: key(2), id: key(2) + ".0" });
  await s.canPaste(false);
  await s.answer("files.copyPath", 0, done("已复制路径。"));
  await s.by("disk-notice").getByText("已复制路径。", { exact: true }).waitFor();
});

test("approved cross-volume cut warns explicitly; root, current and file locate never send an executable path", async t => {
  const s = await setup(t);
  await s.scan();
  await s.by("disk-open-root").click();
  assert.deepEqual((await s.at("files.open")).args, { scanId: key(1), target: "root" });
  await s.answer("files.open", 0, done("已打开扫描根目录。"));
  await s.row("素材").click();
  await s.by("disk-enter").click();
  await s.answer("disk.enter", 0, result(2, { path: child, rows: [] }));
  await s.by("disk-open-current").click();
  assert.deepEqual((await s.at("files.open", 1)).args, { scanId: key(2), target: "current" });
  await s.answer("files.open", 1, done("已打开当前目录。"));
  await s.by("disk-root").click();
  await s.answer("disk.root", 0, result(3));
  await s.row(fileName).click();
  await s.by("disk-open-explorer").click();
  assert.deepEqual((await s.at("files.open", 2)).args, { scanId: key(3), target: "row", id: key(3) + ".0" });
  await s.answer("files.open", 2, done("已在资源管理器定位；未运行文件。"));
  await s.by("disk-locate").click();
  assert.deepEqual((await s.at("disk.locate")).args, { scanId: key(3), id: key(3) + ".0" });
  await s.answer("disk.locate", 0, result(4, { locatedId: key(4) + ".0" }));
  await s.page.getByText("已定位", { exact: true }).waitFor();
  assert.equal(await s.by("disk-row").count(), 3, "locate keeps the other directory rows");
  await s.row(fileName).press("Shift+F10");
  await s.choice("剪切").click();
  assert.deepEqual((await s.at("files.cut")).args, { scanId: key(4), id: key(4) + ".0" });
  await s.canPaste(true);
  await s.answer("files.cut", 0, done("已剪切，尚未移动。", true));
  await s.scan(result(5, { rootPath: other, path: other, rows: [], rootQuality: "complete", rootBytes: "0" }), 1);
  await s.by("disk-paste-current").click();
  assert.deepEqual((await s.at("files.paste")).args, { scanId: key(5) });
  const approval = confirmation(60, { kind: "crossVolumeMove", destinationPath: other, canPaste: true });
  await s.answer("files.paste", 0, approval);
  await s.dialog.waitFor();
  assert.equal(await s.focused(s.cancel), true);
  const warning = await s.dialog.innerText();
  assert.ok(warning.includes(filePath) && warning.includes(other));
  assert.match(warning, /核验.*回收站/s);
  assert.match(warning, /不会.*腾出同等/s);
  await s.dialog.getByRole("button", { name: "确认跨盘移动", exact: true }).click();
  assert.deepEqual((await s.at("files.commit")).args, { scanId: key(5), token: approval.token });
  await s.canPaste(false);
  const received = item(key(6), 0, fileName, other + "\\" + fileName, "file", "2500012");
  await s.answer("files.commit", 0, {
    ...done("已核验目标副本，源项已移入回收站。源盘不会立即腾出同等空间。"), refreshRequired: false,
    page: result(6, { rootPath: other, path: other, rows: [received], rootQuality: "complete", rootBytes: "2500012" }),
  });
  await s.row(fileName).waitFor();
  await s.by("disk-notice").getByText(/源盘不会立即腾出同等空间/).waitFor();
  assert.deepEqual((await s.sent("files.open")).map(m => m.args.target), ["root", "current", "row"]);
  assert.equal((await s.sent("native.open")).length, 0);
});

test("recycle safely cancels stale selections; a repeated confirmation commits once and discards unrefreshed data", async t => {
  const s = await setup(t);
  await s.scan();
  await s.row(fileName).press("Shift+F10");
  await s.choice("移入回收站…").click();
  assert.deepEqual((await s.at("files.recycle")).args, { scanId: key(1), id: key(1) + ".0" });
  await s.row("素材").click();
  await s.answer("files.recycle", 0, confirmation(90));
  assert.deepEqual((await s.at("files.cancel")).args, { scanId: key(1), token: key(90) });
  assert.equal(await s.dialog.count(), 0);
  assert.equal((await s.sent("files.commit")).length, 0);

  await s.row(fileName).click();
  await s.by("disk-file-more").click();
  await s.choice("移入回收站…").click();
  await s.answer("files.recycle", 1, confirmation(91, { sourcePath: child }));
  assert.deepEqual((await s.at("files.cancel", 1)).args, { scanId: key(1), token: key(91) });
  assert.equal(await s.dialog.count(), 0, "wrong echoed path does not open confirmation");

  await s.row(fileName).press("Shift+F10");
  await s.choice("移入回收站…").click();
  await s.answer("files.recycle", 2, confirmation(92));
  await s.dialog.waitFor();
  assert.equal(await s.focused(s.cancel), true);
  assert.match(await s.dialog.innerText(), /非永久删除/);
  assert.ok((await s.dialog.innerText()).includes(filePath));
  await s.page.setViewportSize({ width: 600, height: 400 }); // 900×600 at 150% scaling
  const confirm = s.dialog.getByRole("button", { name: "移入回收站", exact: true });
  await fits(s.cancel, 600, 400);
  await fits(confirm, 600, 400);
  await s.page.keyboard.press("Enter");
  await s.dialog.waitFor({ state: "hidden" });
  assert.deepEqual((await s.at("files.cancel", 2)).args, { scanId: key(1), token: key(92) });
  assert.equal((await s.sent("files.commit")).length, 0);
  assert.equal(await s.focused(s.row(fileName)), true);

  await s.by("theme-toggle").selectOption("dark");
  assert.equal(await s.page.locator("html").getAttribute("class"), "dark");
  await s.page.setViewportSize({ width: 1280, height: 800 });
  await s.row(fileName).press("Shift+F10");
  await fits(s.menu, 1280, 800);
  await s.choice("移入回收站…").click();
  await s.answer("files.recycle", 3, confirmation(93));
  await s.dialog.waitFor();
  await s.page.keyboard.press("Tab");
  assert.equal(await s.focused(confirm), true);
  await s.page.keyboard.press("Tab");
  assert.equal(await s.focused(s.dialog.getByRole("button", { name: "关闭对话框", exact: true })), true);
  await confirm.evaluate(button => { button.click(); button.click(); });
  assert.deepEqual((await s.at("files.commit")).args, { scanId: key(1), token: key(93) });
  await s.answer("files.commit", 0, {
    state: "notCompleted", message: "回收站操作未完成。", canPaste: false, page: null, refreshRequired: true,
  });
  await s.by("disk-retry").waitFor();
  assert.equal(await s.by("disk-row").count(), 0);
  assert.equal(await s.by("disk-compare").count(), 0);
  assert.equal(await s.by("disk-enter").count(), 0);
  assert.equal((await s.sent("files.commit")).length, 1, "same dialog approval cannot send two writes");
  assert.equal((await s.sent("files.purge")).length, 0);
  await s.by("disk-retry").click();
  assert.deepEqual((await s.at("disk.scan", 1)).args, { path: root });
});

test("quick keyboard activation of a menu is not swallowed by a slow clipboard status reply", async t => {
  const s = await setup(t);
  await s.scan();
  await s.page.setViewportSize({ width: 300, height: 200 }); // 900×600 physical at 200% OS DPI and 150% web zoom
  await s.page.evaluate(() => { window.diskTest.holdStatus = true; });
  await s.row(fileName).press("Shift+F10");
  await fits(s.menu, 300, 200);
  await s.page.keyboard.press("End");
  assert.equal(await s.focused(s.choice("移入回收站…")), true);
  await s.page.keyboard.press("Enter");
  assert.deepEqual((await s.at("files.recycle")).args, { scanId: key(1), id: key(1) + ".0" });
  await s.answer("files.recycle", 0, confirmation(100));
  await s.dialog.waitFor();
  await fits(s.cancel, 300, 200);
  await fits(s.dialog.getByRole("button", { name: "移入回收站", exact: true }), 300, 200);
  await s.page.keyboard.press("Escape");
  assert.equal((await s.sent("files.commit")).length, 0);
});

test("comparison shows real saved metadata, mismatching path recovery and exact/partial details", async t => {
  const s = await setup(t);
  await s.scan();
  await s.by("disk-compare").click();
  await s.answer("disk.compare", 0, { state: "missing", baseline: null, rows: [], message: "未保存对比记录。" });
  await s.by("disk-compare-remember").click();
  assert.deepEqual((await s.at("disk.remember")).args, { scanId: key(1), replace: false });
  const baseline = { path: other, savedAt };
  await s.answer("disk.remember", 0, { state: "saved", baseline: { path: root, savedAt }, message: "已记住本次占用。" });
  await s.by("disk-baseline-summary").waitFor();
  assert.equal(await s.by("disk-baseline-summary").locator("time").getAttribute("datetime"), savedAt);
  assert.ok((await s.by("disk-baseline-summary").innerText()).includes(root));

  await s.by("disk-compare").click();
  await s.answer("disk.compare", 1, { state: "mismatch", baseline, rows: [], message: "当前目录与记录不匹配。" });
  const panel = s.by("disk-compare-panel");
  assert.ok((await panel.innerText()).includes(other));
  await s.by("disk-compare-replace").click();
  await s.answer("disk.remember", 1, { state: "replaceRequired", baseline, message: "只保留一份记录。" });
  await s.dialog.waitFor();
  assert.equal(await s.focused(s.cancel), true);
  assert.ok((await s.dialog.innerText()).includes(other) && (await s.dialog.innerText()).includes(root));
  assert.equal(await s.dialog.locator("time").getAttribute("datetime"), savedAt);
  await s.page.keyboard.press("Escape");
  assert.equal((await s.sent("disk.remember")).length, 2);
  await s.by("disk-compare-scan-baseline").click();
  assert.deepEqual((await s.at("disk.scan", 1)).args, { path: other });
  await s.answer("disk.scan", 1, result(2, { path: other, rootPath: other, rows: [] }));
  await s.by("disk-compare").click();
  await s.answer("disk.compare", 2, {
    state: "ready", baseline, message: "列出 2 项变化或未知。", rows: [
      { name: "精确", kind: "文件", before: "9007199254740993", beforeQuality: "complete", after: "9007199256838145", afterQuality: "complete", delta: "2097152", state: "增长", path: other + "\\精确", note: "" },
      { name: "部分", kind: "文件夹", before: "1500000", beforeQuality: "partial", after: null, afterQuality: "unknown", delta: null, state: "变化未知", path: other + "\\部分", note: "本次清单不完整，不代表已移除。" },
    ],
  });
  assert.equal(await panel.locator("time").getAttribute("datetime"), savedAt);
  const detail = s.by("disk-compare-detail");
  await detail.getByText("+2,097,152 字节", { exact: true }).waitFor();
  await detail.getByText("9,007,199,254,740,993 字节", { exact: true }).waitFor();
  await panel.getByRole("button", { name: "部分", exact: true }).press("Enter");
  await detail.getByText("至少 1,500,000 字节", { exact: true }).waitFor();
  await detail.getByText("本次清单不完整，不代表已移除。", { exact: true }).waitFor();
  assert.ok((await detail.innerText()).includes(other + "\\部分"));
  await s.page.setViewportSize({ width: 600, height: 400 });
  assert.equal(await s.page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), true);
});

test("measured shares, exact local filters, and a cached page refresh do not change scan scope", async t => {
  const s = await setup(t, "decimal"); // Keep the original decimal byte-boundary fixture.
  const scanId = key(1);
  await s.scan(result(1, {
    fromCache: false, currentBytes: "115000001", currentQuality: "partial",
    rows: [
      item(scanId, 0, "不足十兆.tmp", root + "\\不足十兆.tmp", "file", "9999999"),
      item(scanId, 1, "恰好十兆.zip", root + "\\恰好十兆.zip", "file", "10000000"),
      item(scanId, 2, "素材", child, "folder", "95000002", "partial"),
      item(scanId, 3, "受限", root + "\\受限", "folder", null, "unknown"),
    ],
  }));
  await s.row("受限").waitFor();
  assert.equal(await s.by("disk-row").filter({ hasText: "受限" }).getByTestId("disk-row-share").count(), 0);
  assert.ok(await s.by("disk-row").filter({ hasText: "素材" }).getByTestId("disk-row-share").count());
  assert.equal(await s.by("disk-row").filter({ hasText: "恰好十兆.zip" }).getByTestId("disk-row-share").getAttribute("aria-label"),
    "占已统计字节 8.69%");
  await s.by("disk-minimum-size").selectOption("10000000");
  assert.equal(await s.by("disk-row").count(), 2);
  await s.by("disk-search").fill(" ZIP ");
  await s.row("恰好十兆.zip").waitFor();
  assert.equal(await s.by("disk-row").count(), 1);
  await s.row("恰好十兆.zip").click();
  await s.by("disk-detail").getByRole("heading", { name: "恰好十兆.zip" }).waitFor();
  await s.by("disk-search").fill("素材");
  assert.equal(await s.by("disk-detail").getByRole("heading", { name: "恰好十兆.zip" }).count(), 0);
  assert.equal((await s.sent("disk.scan")).length, 1);
  await s.by("disk-search").clear();
  await s.row("素材").press("Enter");
  assert.deepEqual((await s.at("disk.enter")).args, { scanId, id: scanId + ".2" });
  await s.answer("disk.enter", 0, result(2, {
    path: child, rows: [], fromCache: true, currentBytes: "0", currentQuality: "complete",
  }));
  await s.by("disk-cache-note").waitFor();
  assert.equal(await s.by("disk-current-path").innerText(), child);
  await s.by("disk-refresh").click();
  assert.deepEqual((await s.at("disk.refresh")).args, { scanId: key(2) });
  await s.answer("disk.refresh", 0, result(3, {
    path: child, rows: [], fromCache: false, currentBytes: "0", currentQuality: "complete",
  }));
  await s.by("disk-cache-note").waitFor({ state: "detached" });
  assert.equal(await s.by("disk-current-path").innerText(), child);
});

test("analysis shows measured type totals; Top files locate by page and opaque ID, never file RPC", async t => {
  const s = await setup(t);
  const scanId = key(1);
  await s.scan(result(1, { fromCache: false, currentBytes: "4500012", currentQuality: "partial" }));
  await s.by("disk-types").click();
  assert.deepEqual((await s.at("disk.analysis")).args, { scanId });
  const archive = {
    id: scanId + ".top.0", name: "sample.zip", fullPath: child + "\\sample.zip",
    bytes: "9007199254740993", category: "archive", canLocate: true,
  };
  const categories = [{ category: "archive", bytes: archive.bytes, fileCount: "2" }];
  await s.answer("disk.analysis", 0, { scanId, category: null, quality: "partial", topFiles: [archive], categories });
  const category = s.by("disk-category").filter({ hasText: "压缩包/镜像" });
  await category.waitFor();
  assert.match(await category.innerText(), /2/);
  assert.equal(await category.locator('[title="9,007,199,254,740,993 字节"]').count(), 1);
  await category.click();
  assert.deepEqual((await s.at("disk.analysis", 1)).args, { scanId, category: "archive" });
  await s.answer("disk.analysis", 1, { scanId, category: "archive", quality: "partial", topFiles: [archive], categories });
  const file = s.by("disk-top-row").filter({ hasText: archive.name });
  await file.waitFor();
  await file.getByRole("button", { name: "查看所在位置" }).press("Shift+F10");
  const menu = s.page.getByRole("menu", { name: "大文件操作" });
  await menu.waitFor();
  await menu.getByRole("menuitem", { name: "查看所在位置" }).press("Enter");
  assert.deepEqual((await s.at("disk.locateTop")).args, { scanId, id: archive.id });
  assert.equal((await s.sent("files.open")).length, 0);
  assert.equal((await s.sent("files.recycle")).length, 0);
  const located = item(key(2), 0, archive.name, archive.fullPath, "file", archive.bytes);
  await s.answer("disk.locateTop", 0, result(2, {
    path: child, rows: [located], locatedId: located.id, fromCache: false,
    currentBytes: archive.bytes, currentQuality: "complete",
  }));
  await s.row(archive.name).waitFor();
  assert.equal(await s.row(archive.name).getAttribute("aria-current"), "location");
  await s.by("disk-types").click();
  const unknown = { scanId: key(2), category: null, quality: "unknown", topFiles: [],
    categories: [{ category: "archive", bytes: "0", fileCount: "0" }] };
  await s.answer("disk.analysis", 2, unknown);
  const typePanel = s.page.getByRole("region", { name: "文件类型分布" });
  await typePanel.getByText("统计未知", { exact: true }).waitFor();
  assert.equal(await s.by("disk-category").count(), 0, "an unreadable scan may not imply a measured zero");
  await s.by("disk-top").click();
  const topPanel = s.page.getByRole("region", { name: "大文件排行" });
  await topPanel.getByText("统计未知", { exact: true }).waitFor();
  assert.doesNotMatch(await topPanel.innerText(), /没有符合条件的大文件/);
});

test("modern snapshots select by ID and delete only after review, without switching the comparison silently", async t => {
  const s = await setup(t);
  const scanId = key(1);
  await s.scan(result(1, { fromCache: false, currentBytes: "4500012", currentQuality: "partial" }));
  const latest = { id: key(30), path: root, savedAt: "2026-11-30T16:10:00+08:00", readOnly: false };
  const older = { id: key(31), path: root, savedAt, readOnly: false };
  const wrongRoot = { ...latest, id: key(32), path: other };
  await s.by("disk-compare").click();
  assert.deepEqual((await s.at("disk.snapshots.list")).args, { scanId });
  await s.answer("disk.snapshots.list", 0, { snapshots: [wrongRoot, latest, older] });
  const compare = (snapshot, index) => s.answer("disk.snapshots.compare", index, {
    snapshotId: snapshot.id, state: "ready", baseline: { path: root, savedAt: snapshot.savedAt },
    message: "", rows: [{ name: "精确", kind: "文件", before: "9007199254740993", after: "9007199256838145", delta: "2097152", state: "增长" }],
  });
  assert.deepEqual((await s.at("disk.snapshots.compare")).args, { scanId, snapshotId: latest.id });
  await compare(latest, 0);
  const select = s.by("disk-snapshot-select");
  assert.equal(await select.locator(`option[value="${wrongRoot.id}"]`).count(), 0);
  await select.selectOption(older.id);
  assert.deepEqual((await s.at("disk.snapshots.compare", 1)).args, { scanId, snapshotId: older.id });
  await compare(older, 1);
  const detail = s.by("disk-compare-detail");
  await detail.getByText("+2,097,152 字节", { exact: true }).waitFor();
  const button = s.by("disk-snapshot-delete");
  const token = key(40);
  await button.click();
  assert.deepEqual((await s.at("disk.snapshots.prepareDelete")).args, { scanId, snapshotId: older.id });
  await s.answer("disk.snapshots.prepareDelete", 0, { snapshot: older, token });
  await s.dialog.waitFor();
  assert.ok(await s.focused(s.cancel));
  assert.equal(await s.dialog.locator("time").getAttribute("datetime"), savedAt);
  await s.page.keyboard.press("Escape");
  assert.deepEqual(await s.sent("disk.snapshots.delete"), []);
  await button.click();
  await s.answer("disk.snapshots.prepareDelete", 1, { snapshot: older, token });
  await s.dialog.getByRole("button", { name: "删除快照", exact: true }).click();
  assert.deepEqual((await s.at("disk.snapshots.delete")).args, { scanId, snapshotId: older.id, token });
  await s.answer("disk.snapshots.delete", 0, { deleted: true });
  await s.answer("disk.snapshots.list", 1, { snapshots: [latest] });
  await s.page.waitForFunction(() => document.querySelector('[data-testid="disk-snapshot-select"]')?.value === "");
  assert.equal(await detail.count(), 0);
  assert.equal((await s.sent("disk.snapshots.compare")).length, 2);
  await s.page.setViewportSize({ width: 600, height: 400 });
  assert.equal(await s.page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
});

test("leaving the disk view revokes a pending file approval; an uncertain commit is never retried", async t => {
  const s = await setup(t);
  await s.scan();
  await s.row(fileName).press("Shift+F10");
  await s.choice("移入回收站…").click();
  await s.at("files.recycle");
  await s.by("nav-temp").click();
  await s.by("temp-page").waitFor();
  await s.answer("files.recycle", 0, confirmation(150));
  assert.deepEqual((await s.at("files.cancel")).args, { scanId: key(1), token: key(150) });
  await s.by("nav-disk").click();
  await s.by("disk-row").first().waitFor();
  assert.equal(await s.dialog.count(), 0);
  assert.equal((await s.sent("files.commit")).length, 0);

  await s.row(fileName).press("Shift+F10");
  await s.choice("移入回收站…").click();
  await s.answer("files.recycle", 1, confirmation(151));
  await s.dialog.getByRole("button", { name: "移入回收站", exact: true }).click();
  await s.reply(await s.at("files.commit"), "宿主连接中断。", "error");
  await s.by("disk-notice").getByRole("alert").getByText(/未确认文件操作结果/).waitFor();
  assert.equal(await s.by("disk-row").count(), 0);
  assert.equal(await s.focused(s.by("disk-manual-path")), true);
  await s.by("disk-retry").click();
  assert.deepEqual((await s.at("disk.scan", 1)).args, { path: root });
  await s.answer("disk.scan", 1, result(2));
  await s.row(fileName).waitFor();
  assert.equal((await s.sent("files.commit")).length, 1);
});
