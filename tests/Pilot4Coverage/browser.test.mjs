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
const hex = n => n.toString(16).padStart(32, "0");

let browser;
test.before(async () => {
  assert.ok(existsSync(join(dist, "desktop.html")), "build the production desktop assets first");
  browser = await chromium.launch({ executablePath: edge });
});
test.after(() => browser?.close());

async function boot(t, responses, viewport = { width: 1280, height: 800 }) {
  const context = await browser.newContext({ viewport, reducedMotion: "reduce" });
  const external = [], errors = [];
  t.after(async () => {
    await context.close();
    assert.deepEqual(external, [], "no external fetch from the desktop assets");
    assert.deepEqual(errors, [], "no uncaught UI errors");
  });
  await context.route("**/*", route => {
    const url = new URL(route.request().url());
    if (url.origin === origin && (url.pathname === "/desktop.html" || /^\/assets\/[\w.-]+$/.test(url.pathname)))
      return route.fulfill({ path: join(dist, url.pathname.slice(1)) });
    external.push(url.href);
    return route.abort();
  });

  const page = await context.newPage();
  page.setDefaultTimeout(5000);
  page.on("pageerror", error => errors.push(error.message));
  await page.exposeFunction("p4FixtureResponse", responses);
  await page.addInitScript(() => {
    const calls = [];
    const host = new EventTarget();
    host.postMessage = async m => {
      calls.push(m);
      let data;
      if (m.op === "desktop.view") data = { page: m.args.page };
      else if (m.op === "home.overview") data = { drives: [], memory: { totalBytes: null, usedPercent: null }, windowsName: null };
      else if (m.op === "disk.info") data = { systemRoot: "H:\\", freeBytes: "300", totalBytes: "900" };
      else data = await window.p4FixtureResponse(m);
      if (data !== undefined) queueMicrotask(() => host.dispatchEvent(new MessageEvent("message",
        { data: { v: 1, id: m.id, kind: "ok", data } })));
    };
    Object.defineProperty(window.chrome, "webview", { value: host });
    // Turn an accidental system clipboard access into a failed local test.
    Object.defineProperty(navigator, "clipboard", { get() { throw new Error("Clipboard not allowed in this test"); } });
    window.p4LastCalls = calls;
  });
  await page.goto(origin + "/desktop.html");
  const T = id => page.getByTestId(id);
  await T("home-memory").waitFor();
  return { page, T, calls: op => page.evaluate(op => window.p4LastCalls.filter(m => m.op === op).map(m => m.args), op) };
}

async function active(locator) {
  return locator.evaluate(e => e === document.activeElement);
}

test("production desktop bundle: compact nav, 150%-equivalent layout, modal focus cycle, exact startup evidence levels and fixed fallback", async t => {
  const { page, T, calls } = await boot(t, m => {
    const key = n => n.toString(16).padStart(32, "0");
    const source = "当前用户 · 样本 Run";
    const impact = "仅影响这个入口下次运行。".repeat(90);
    const row = (n, name, software, attribution, evidence, status = "unknown", canChange = false) => ({
      id: key(n), name, software, source, attribution, evidence, impact, status, canChange,
      reason: canChange ? null : "无法读取自启状态。",
    });
    switch (m.op) {
      case "startup.list": return { rows: [
        row(1, "已签名样本", "Sample Studio", "verified", "合成案例：持句柄签名归属。", "enabled", true),
        row(2, "自报样本", "已核实", "inferred", "合成案例：仅为版本自报。"),
        row(3, "未知样本", "未核实", "unverified", "合成案例：只有快捷方式名称。"),
      ], notes: [] };
      case "startup.select": return { id: m.args.id, selected: true };
      case "startup.prepare": return { id: m.args.id, state: "ready", message: "", confirmation: {
        token: key(42), name: "已签名样本", source, impact, before: "enabled", after: "disabled",
      } };
      case "startup.settings": return { id: m.args.id, opened: true };
      case "startup.clear": return { cleared: true };
    }
  });

  const nav = page.getByRole("navigation", { name: "FolderLens 主导航" });
  assert.equal(await nav.evaluate(el => getComputedStyle(el).flexDirection), "column");
  await page.setViewportSize({ width: 900, height: 600 });
  assert.equal(await nav.evaluate(el => getComputedStyle(el).flexDirection), "row");
  assert.equal(await page.evaluate(() => matchMedia("(prefers-reduced-motion: reduce)").matches), true);
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  assert.equal(await page.getByRole("button", { name: /1280.+800|900.+600|模拟|Liquid Glass 组件演示/ }).count(), 0);

  await T("nav-startup").click();
  const detail = T("startup-detail");
  const row = name => T("startup-row").filter({ hasText: name });
  for (const [name, label] of [["自报样本", "推测"], ["未知样本", "未核实"], ["已签名样本", "已核实"]]) {
    await row(name).press("Enter");
    await detail.getByText("归属依据（" + label + "）", { exact: true }).waitFor();
  }
  assert.equal(await T("startup-settings").count(), 0);
  await row("未知样本").click();
  await T("startup-settings").click();
  await T("startup-result").filter({ hasText: "已请求打开 Windows 启动设置。" }).waitFor();
  assert.deepEqual(await calls("startup.settings"), [{ id: hex(3) }]);
  assert.equal(await T("startup-toggle").count(), 0);
  assert.match(await row("未知样本").innerText(), /未知/);

  await row("已签名样本").click();
  await page.setViewportSize({ width: 600, height: 400 }); // same CSS viewport as a 900×600 WebView at 150% zoom
  await T("theme-toggle").selectOption("dark");
  const trigger = T("startup-toggle");
  await trigger.press("Enter");
  const dialog = page.getByRole("dialog");
  const cancel = dialog.getByRole("button", { name: "取消", exact: true });
  const confirm = dialog.getByRole("button", { name: "确认关闭自启", exact: true });
  const close = dialog.getByRole("button", { name: "关闭对话框", exact: true });
  await dialog.waitFor();
  assert.ok(await active(cancel));
  for (const control of [cancel, confirm]) {
    const box = await control.boundingBox();
    assert.ok(box && box.x >= 0 && box.y >= 0 && box.x + box.width <= 600 && box.y + box.height <= 400);
  }
  const body = dialog.locator(".overflow-y-auto");
  assert.ok(await body.evaluate(el => el.clientHeight > 0 && el.scrollHeight > el.clientHeight));
  assert.ok(await body.evaluate(el => { el.scrollTop = el.scrollHeight; return el.scrollTop > 0; }));
  await page.keyboard.press("Tab");
  assert.ok(await active(confirm));
  assert.ok(await confirm.evaluate(el => el.matches(":focus-visible") && getComputedStyle(el).outlineWidth === "2px"));
  await page.keyboard.press("Tab");
  assert.ok(await active(close));
  await page.keyboard.press("Shift+Tab");
  assert.ok(await active(confirm));
  await page.keyboard.press("Escape");
  await dialog.waitFor({ state: "detached" });
  assert.ok(await active(trigger));
  assert.deepEqual(await calls("startup.submit"), []);
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
});

test("network chart breaks each direction independently; three copy actions and unavailable folder reach only fixtures", async t => {
  const { page, T, calls } = await boot(t, m => {
    const key = n => n.toString(16).padStart(32, "0");
    const point = (ageSeconds, upBps, downBps) => ({ ageSeconds, upBps, downBps });
    const row = (n, pid, name, tcpConnections) => ({ id: key(n), pid, name, tcpConnections, upBps: null, downBps: null, trend: [] });
    switch (m.op) {
      case "network.start":
      case "network.sample": return { viewId: m.args.viewId, mode: "tcp", upBps: 0, downBps: 2500,
        machineTrend: [point(8, 100, 200), point(7, 50, 400), point(6, null, 300), point(5, 0, null),
          point(4, 20, 600), point(3, 40, 150), point(2, 50, 700), point(1, null, 300), point(0, 10, 700)],
        machineNote: "", appsNote: "", rows: [row(1, 4242, "样本进程", 7), row(2, 777, "仅可读进程", 0)],
      };
      case "network.stop": return { ...m.args, stopped: true };
      case "network.inspect": return { ...m.args, canOpen: m.args.id === key(1),
        message: m.args.id === key(1) ? "" : "当前权限不足。" };
      case "network.openFolder": return { ...m.args, opened: true, message: "已请求打开样本目录。" };
      case "network.copy": return { ...m.args, copied: true, message: "复制接收端：" + m.args.field };
    }
  }, { width: 900, height: 600 });
  await T("nav-network").click();
  await T("network-mode").filter({ hasText: "TCP 连接视图" }).waitFor();
  assert.equal(await T("network-machine-up").innerText(), "0 B/s", "measured zero is not unknown");
  assert.equal(await T("network-machine-down").innerText(), "2.5 KB/s");

  const chart = T("network-machine-trend");
  const download = chart.locator('path[data-direction="download"]');
  const upload = chart.locator('path[data-direction="upload"]');
  assert.equal(await download.count(), 2, "one download null splits paths");
  assert.equal(await upload.count(), 2, "upload has two paths plus an isolated post-gap point");
  assert.equal(await chart.locator('line[data-direction="upload"]').count(), 1);
  for (const path of await download.all()) assert.equal(await path.getAttribute("stroke-dasharray"), null);
  for (const path of await upload.all()) assert.equal(await path.getAttribute("stroke-dasharray"), "5 4");
  for (const direction of [download, upload]) {
    const paths = await direction.evaluateAll(items => items.map(p => p.getAttribute("d").match(/[\d.]+/g).map(Number)));
    assert.ok(paths[0].at(-2) < paths[1][0], "SVG path has a real x gap, not a fabricated zero");
  }

  const row = T("network-row-" + hex(1));
  await row.getByRole("button", { name: "样本进程" }).press("Enter");
  const cells = row.getByRole("cell");
  assert.deepEqual(await cells.allInnerTexts(), ["4242", "未知", "未知", "7 个"]);
  const noProcessRates = T("network-app-trend");
  assert.equal(await noProcessRates.locator("[data-direction]").count(), 0);
  assert.match(await noProcessRates.getAttribute("aria-label"), /无进程速率样本/);
  for (const field of ["name", "pid", "summary"]) {
    await T("network-copy-" + field).click();
    await T("network-action-status").filter({ hasText: "复制接收端：" + field }).waitFor();
  }
  const copied = await calls("network.copy");
  assert.deepEqual(copied.map(({ id, field }) => [id, field]), ["name", "pid", "summary"].map(field => [hex(1), field]));
  assert.equal(new Set(copied.map(call => call.viewId)).size, 1);
  await T("network-open-folder").click();
  assert.equal((await calls("network.openFolder")).length, 1);
  await T("network-row-" + hex(2)).click();
  await T("network-folder-status").filter({ hasText: "当前权限不足。" }).waitFor();
  assert.equal(await T("network-open-folder").count(), 0);
  assert.deepEqual(await T("network-row-" + hex(2)).getByRole("cell").allInnerTexts(), ["777", "未知", "未知", "0 个"]);
  assert.equal(await T("network-page").getByRole("button", { name: /限速|断网|结束进程|杀进程|模拟/ }).count(), 0);
  await T("nav-disk").click();
  await page.waitForFunction(() => window.p4LastCalls.some(m => m.op === "network.stop"));
  assert.deepEqual(await calls("network.stop"), [{ viewId: copied[0].viewId }]);
});

test("uninstall keeps unreadable inventory separate from row details and opens the backup through the mock boundary only", async t => {
  const { T, calls } = await boot(t, m => {
    const sample = { id: "missing-fixture", name: "丢失样本", publisher: "Fixture Publisher", source: "HKLM 64 位", sizeBytes: null };
    switch (m.op) {
      case "apps.list": return { rows: [sample], notes: ["测试来源不可读。"] };
      case "apps.clear": return { cleared: true };
      case "apps.inspect": return { id: sample.id, state: "missing", message: "文件不存在。", path: "H:\\Fixture\\missing.exe",
        arguments: [], mayPrompt: false, token: null, attempt: null };
      case "apps.settings": return { opened: true };
    }
  });
  await T("nav-uninstall").click();
  await T("apps-filter").fill("fIXtuRe puBLiSher");
  await T("apps-row").filter({ hasText: "丢失样本" }).waitFor();
  await T("apps-row").click();
  await T("apps-path").filter({ hasText: "H:\\Fixture\\missing.exe" }).waitFor();
  assert.equal(await T("apps-detail").getByText("测试来源不可读。", { exact: true }).count(), 0);
  assert.equal(await T("apps-action").count(), 0);
  await T("apps-settings").click();
  assert.deepEqual(await calls("apps.settings"), [{}]);
  assert.equal(await T("apps-action").count(), 0);
  assert.deepEqual(await calls("apps.submit"), []);
  assert.deepEqual(await calls("apps.check"), []);
});
