import assert from "node:assert/strict";
import { existsSync } from "node:fs";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { chromium } from "playwright-core";

const origin = "https://folderlens.example";
const dist = process.env.FOLDERLENS_DIST ? resolve(process.env.FOLDERLENS_DIST) : fileURLToPath(new URL("../dist-desktop/", import.meta.url));
const edge = process.env.FOLDERLENS_BROWSER || [process.env["ProgramFiles(x86)"], process.env.ProgramFiles]
  .filter(Boolean).map(path => join(path, "Microsoft", "Edge", "Application", "msedge.exe")).find(existsSync);
const key = n => n.toString(16).padStart(32, "0");
const adapterId = key(17);
const adapters = [{ id: adapterId, name: "合成网卡", isVirtual: true }];
const points = [
  { ageSeconds: 5, upBps: 0, downBps: null },
  { ageSeconds: 0, upBps: null, downBps: 12_400_000 },
];
const baseRows = [
  { id: key(21), name: "空白.exe", pid: 404, upBps: null, downBps: null, tcpConnections: null, trend: [] },
  { id: key(22), name: "浏览器.exe", pid: 702, upBps: null, downBps: null, tcpConnections: 4, trend: [] },
  { id: key(23), name: "同步器.exe", pid: 911, upBps: null, downBps: null, tcpConnections: 2, trend: [] },
];
const since = "2026-12-01T12:00:00.000Z";
const fixture = (viewId, extra = {}) => ({
  viewId, mode: "tcp", upBps: 0, downBps: 12_400_000, machineTrend: points, machineNote: "", appsNote: "",
  canRequestElevation: true, elevationNote: "需要管理员确认才能采集进程速率。",
  rows: baseRows, adapters, adapterId: null, ...extra,
});

let browser;
test.before(async () => {
  assert.ok(existsSync(join(dist, "desktop.html")), "build desktop before browser acceptance");
  browser = await chromium.launch({ executablePath: edge, headless: true });
});
test.after(() => browser?.close());

test("network sort/search, adapter and chart preserve passive sampling; rate elevation is explicit", async t => {
  const context = await browser.newContext({ viewport: { width: 900, height: 600 }, reducedMotion: "reduce" });
  const errors = [], unexpected = [];
  t.after(async () => {
    await context.close();
    assert.deepEqual(errors, []);
    assert.deepEqual(unexpected, []);
  });
  await context.route("**/*", async route => {
    const url = new URL(route.request().url());
    if (url.origin === origin && (url.pathname === "/desktop.html" || /^\/assets\/[\w.-]+$/.test(url.pathname)))
      return route.fulfill({ path: join(dist, url.pathname.slice(1)) });
    unexpected.push(url.href);
    return route.abort();
  });
  const page = await context.newPage();
  page.setDefaultTimeout(7_500);
  page.on("pageerror", error => errors.push(error.message));
  await page.addInitScript(() => {
    const port = new EventTarget();
    const requests = [];
    const emit = (id, data) => port.dispatchEvent(new MessageEvent("message", { data: { v: 1, id, kind: "ok", data } }));
    port.postMessage = message => {
      requests.push(message);
      let data;
      switch (message.op) {
        case "desktop.view": data = { page: message.args.page }; break;
        case "desktop.prefs.get": data = { theme: "system" }; break;
        case "disk.info": data = { systemRoot: "H:\\", freeBytes: "500", totalBytes: "1500" }; break;
        case "network.stop": data = { viewId: message.args.viewId, stopped: true }; break;
        case "network.inspect": data = { ...message.args, canOpen: false, message: "合成样本：无可打开目录。" }; break;
      }
      if (data) queueMicrotask(() => emit(message.id, data));
    };
    Object.defineProperty(window.chrome, "webview", { value: port });
    window.networkFixture = { requests, emit };
  });
  await page.goto(origin + "/desktop.html");
  const T = id => page.getByTestId(id);
  const calls = op => page.evaluate(op => window.networkFixture.requests.filter(request => request.op === op), op);
  const until = async (op, index = 0) => {
    await page.waitForFunction(({ op, index }) => window.networkFixture.requests.filter(request => request.op === op).length > index, { op, index });
    return (await calls(op))[index];
  };
  const reply = (request, data) => page.evaluate(([id, data]) => window.networkFixture.emit(id, data), [request.id, data]);
  const names = () => T("network-rows").locator("tbody th").allTextContents().then(items => items.map(item => item.trim()));

  await T("nav-network").click();
  const begin = await until("network.start");
  const { viewId } = begin.args;
  await reply(begin, fixture(viewId));
  await T("network-enable-rates").waitFor();
  assert.deepEqual(await names(), ["浏览器.exe", "同步器.exe", "空白.exe"]);
  assert.equal(await T("network-row-" + key(22)).getByTestId("network-row-cumulative").innerText(), "未知");
  assert.match(await T("network-machine-trend-peak").innerText(), /12\.4 MB\/s/);

  const chart = T("network-machine-trend-control");
  const readout = T("network-machine-trend-readout");
  await chart.focus();
  assert.match(await readout.innerText(), /12\.4 MB\/s/);
  await chart.press("ArrowLeft");
  assert.doesNotMatch(await readout.innerText(), /MB\/s/);
  assert.match(await readout.innerText(), /下载 未知/);
  const image = T("network-machine-trend");
  const box = await image.boundingBox();
  assert.ok(box);
  await page.mouse.move(box.x + box.width * (595 - 5 / 60 * 590) / 600, box.y + box.height / 2);
  assert.match(await readout.innerText(), /上传 0 B\/s/);

  const search = T("network-search");
  await search.fill("911");
  assert.deepEqual(await names(), ["同步器.exe"]);
  const oldSample = await until("network.sample");
  assert.deepEqual(oldSample.args, { viewId });
  assert.equal((await calls("network.start")).length, 1);
  assert.equal((await calls("network.stop")).length, 0);
  await search.clear();
  await T("network-sort-tcp").click();
  assert.deepEqual(await names(), ["同步器.exe", "浏览器.exe", "空白.exe"]);

  await T("network-adapter").selectOption(adapterId);
  const chooseAdapter = await until("network.adapter");
  assert.deepEqual(chooseAdapter.args, { viewId, adapterId });
  await reply(chooseAdapter, fixture(viewId, { adapterId, downBps: 222 }));
  await page.waitForFunction(() => document.querySelector('[data-testid="network-machine-down"]')?.textContent === "222 B/s");
  await reply(oldSample, fixture(viewId, { downBps: 999 }));
  assert.equal(await T("network-adapter").inputValue(), adapterId);
  assert.equal(await T("network-machine-down").innerText(), "222 B/s");
  const fresh = await until("network.sample", 1);
  assert.deepEqual(fresh.args, { viewId });

  await T("network-enable-rates").click();
  const dialog = page.getByRole("dialog", { name: "启用进程速率采集？" });
  const cancel = dialog.getByRole("button", { name: "取消" });
  await cancel.waitFor();
  assert.ok(await cancel.evaluate(node => document.activeElement === node));
  await page.keyboard.press("Escape");
  assert.deepEqual(await calls("network.prepareRates"), []);
  assert.deepEqual(await calls("network.enableRates"), []);
  await T("network-enable-rates").click();
  await dialog.getByRole("button", { name: "继续并请求管理员确认" }).click();
  const prepare = await until("network.prepareRates");
  assert.deepEqual(prepare.args, { viewId });
  const token = key(42);
  await reply(prepare, { viewId, token });
  const enable = await until("network.enableRates");
  assert.deepEqual(enable.args, { viewId, token });
  await reply(enable, { viewId, state: "cancelled", message: "已取消，继续使用 TCP 连接视图。" });
  await T("network-elevation-status").filter({ hasText: /已取消/ }).waitFor();
  assert.equal(await T("network-mode").innerText(), "TCP 连接视图");
  assert.equal((await calls("network.enableRates")).length, 1);
  const layoutHelp = T("network-untrusted-location");
  assert.equal(await layoutHelp.count(), 0, "ordinary TCP mode or cancelled confirmation isn't an installation failure");

  await T("network-enable-rates").click();
  await dialog.getByRole("button", { name: "继续并请求管理员确认" }).click();
  const locationPrepare = await until("network.prepareRates", 1);
  assert.deepEqual(locationPrepare.args, { viewId });
  const locationToken = key(43);
  await reply(locationPrepare, { viewId, token: locationToken });
  const locationCheck = await until("network.enableRates", 1);
  assert.deepEqual(locationCheck.args, { viewId, token: locationToken });
  await reply(locationCheck, { viewId, state: "unavailable", reason: "untrustedLocation", message: "未请求管理员授权。" });
  await layoutHelp.waitFor();
  assert.match(await layoutHelp.innerText(), /便携版或仅为当前用户安装.*TCP 连接数/s);
  assert.match(await layoutHelp.innerText(), /为所有用户安装.*手动启用并确认/s);
  assert.equal(await layoutHelp.locator("a,button").count(), 0);
  assert.equal(await T("network-enable-rates").count(), 0, "the same observation must not prompt again after its location failure");
  assert.equal((await calls("network.enableRates")).length, 2);

  const rows = [baseRows[0], { ...baseRows[1], upBps: 1_000, downBps: 0, sessionUpBytes: "9007199254740993",
    sessionDownBytes: "0", observedSince: since }, { ...baseRows[2], upBps: 0, downBps: 10_000, sessionUpBytes: "9007199254740992",
    sessionDownBytes: "0", observedSince: since }];
  await reply(fresh, fixture(viewId, { adapterId, mode: "traffic", rows, canRequestElevation: false, elevationNote: "" }));
  await T("network-mode").filter({ hasText: "进程速率视图" }).waitFor();
  assert.equal(await layoutHelp.count(), 0, "no location guidance attached to an available rate view");
  await T("network-sort-total").click();
  assert.deepEqual(await names(), ["浏览器.exe", "同步器.exe", "空白.exe"]);
  await T("network-row-" + key(22)).getByRole("button", { name: "浏览器.exe" }).click();
  assert.equal(await T("network-observed-since").getAttribute("datetime"), since);
  assert.equal(await T("network-detail-cumulative").locator('[title="9,007,199,254,740,993 字节"]').count(), 1);
  await page.setViewportSize({ width: 600, height: 400 });
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await T("nav-disk").click();
  assert.deepEqual((await until("network.stop")).args, { viewId });
  assert.equal((await calls("network.stop")).length, 1);

  // A fresh observation can report an already checked installation failure.
  // The card must appear on its initial frame, before any consent or helper RPC.
  await T("nav-network").click();
  const blockedStart = await until("network.start", 1);
  assert.notEqual(blockedStart.args.viewId, viewId);
  await reply(blockedStart, fixture(blockedStart.args.viewId, {
    canRequestElevation: false, elevationReason: "untrustedLocation", elevationNote: "",
  }));
  await layoutHelp.waitFor();
  assert.equal(await T("network-mode").innerText(), "TCP 连接视图");
  assert.equal(await T("network-enable-rates").count(), 0);
  assert.equal(await dialog.count(), 0);
  assert.equal(await layoutHelp.locator("a,button").count(), 0);
  assert.equal((await calls("network.prepareRates")).length, 2);
  assert.equal((await calls("network.enableRates")).length, 2);
  await T("nav-disk").click();
  assert.deepEqual((await until("network.stop", 1)).args, blockedStart.args);
});
