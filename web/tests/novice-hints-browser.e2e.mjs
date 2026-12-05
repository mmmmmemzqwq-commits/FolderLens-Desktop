import assert from "node:assert/strict";
import { existsSync } from "node:fs";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { chromium } from "playwright-core";

const dist = process.env.FOLDERLENS_DIST ? resolve(process.env.FOLDERLENS_DIST) :
  fileURLToPath(new URL("../dist-desktop/", import.meta.url));
const edge = process.env.FOLDERLENS_BROWSER || [process.env["ProgramFiles(x86)"], process.env.ProgramFiles]
  .filter(Boolean).map(root => join(root, "Microsoft", "Edge", "Application", "msedge.exe")).find(existsSync);
const origin = "https://folderlens.example";

test("plain-name hints appear only in the selected disk, startup, and network details without new host actions", async t => {
  assert.ok(existsSync(join(dist, "desktop.html")), "build desktop first");
  const browser = await chromium.launch({ executablePath: edge, headless: true });
  t.after(() => browser.close());
  const context = await browser.newContext({ viewport: { width: 900, height: 600 } });
  const outside = [], pageErrors = [];
  await context.route("**/*", async route => {
    const url = new URL(route.request().url());
    if (url.origin === origin && (url.pathname === "/desktop.html" || /^\/assets\/[\w.-]+$/.test(url.pathname)))
      return route.fulfill({ path: join(dist, url.pathname.slice(1)) });
    outside.push(url.href);
    await route.abort();
  });
  const page = await context.newPage();
  page.setDefaultTimeout(5000);
  page.on("pageerror", error => pageErrors.push(error.message));
  await page.addInitScript(() => {
    const port = new EventTarget(), requests = [];
    const id = n => n.toString(16).padStart(32, "0");
    const diskRow = (n, name, fullPath, kind = "folder") => ({ id: id(n), name, fullPath, kind, bytes: "1024",
      quality: "complete", status: "", canBrowse: kind === "folder", canLocate: kind === "file" });
    const root = "C:\\";
    const registered = { id: id(1), name: "SecurityHealthSystray", software: "Windows 安全中心",
      source: "本用户 Run", attribution: "verified", evidence: "夹具身份已核对。", impact: "影响下次登录。",
      status: "enabled", canChange: true, reason: null, defaultEnabled: true };
    const service = { id: id(2), name: "Delivery Optimization", software: "Windows 更新",
      source: "服务", attribution: "inferred", evidence: "不代表运行。", impact: "只读。",
      status: "unknown", canChange: false, reason: "夹具保留的技术原因。",
      modern: { kind: "service", location: "DoSvc", programPath: null, triggers: ["自动"], publisher: null } };
    const process = (n, name) => ({ id: id(n), name, pid: 100 + n, upBps: null, downBps: null, tcpConnections: 2, trend: [] });
    port.postMessage = call => {
      requests.push(call);
      let data;
      switch (call.op) {
        case "desktop.view": data = { page: call.args.page }; break;
        case "desktop.prefs.get": data = { theme: "system", sizeUnit: "binary" }; break;
        case "disk.info": data = { systemRoot: root, freeBytes: "1000", totalBytes: "2000" }; break;
        case "disk.scan":
          data = { path: root, rootPath: root, scanId: id(3), notice: "", volumeFreeBytes: "1000", volumeTotalBytes: "2000",
            rows: [diskRow(4, "Windows", root + "Windows"), diskRow(5, "Program Files", root + "SafeCopy\\Program Files"),
              diskRow(6, "pagefile.sys", root + "pagefile.sys", "file")] };
          break;
        case "startup.list": data = { rows: [registered, service], notes: [] }; break;
        case "startup.select": data = { id: call.args.id, selected: true }; break;
        case "startup.clear": data = { cleared: true }; break;
        case "network.start":
        case "network.sample":
          data = { viewId: call.args.viewId, mode: "tcp", upBps: null, downBps: null,
            machineTrend: [], machineNote: "", appsNote: "", rows: [process(7, "CHROME.EXE"), process(8, "chrome.exe.old")] };
          break;
        case "network.inspect": data = { ...call.args, canOpen: false, message: "只读夹具。" }; break;
        case "network.stop": data = { viewId: call.args.viewId, stopped: true }; break;
      }
      if (data) queueMicrotask(() => port.dispatchEvent(new MessageEvent("message", { data: { v: 1, id: call.id, kind: "ok", data } })));
    };
    Object.defineProperty(window.chrome, "webview", { value: port });
    window.hintFixtureOps = requests;
  });

  await page.goto(origin + "/desktop.html");
  const T = id => page.getByTestId(id);
  const notice = "常见名称参考，请结合实际路径与发布者判断";
  await T("nav-disk").click();
  await T("disk-manual-path").fill("C:\\");
  await T("disk-scan-path").click();
  await page.getByRole("columnheader", { name: "占用大小", exact: true }).waitFor();
  const diskDetail = T("disk-detail");
  await T("disk-row").getByRole("button", { name: "Windows", exact: true }).click();
  await diskDetail.getByText(notice, { exact: true }).waitFor();
  assert.match(await diskDetail.innerText(), /Windows 系统目录|不要手动删除/);
  assert.match(await diskDetail.innerText(), /逻辑大小[\s\S]*精确字节[\s\S]*1,024 字节/);
  await T("disk-row").getByRole("button", { name: "Program Files", exact: true }).click();
  assert.equal(await T("novice-hint").count(), 0, "mismatched actual parent must not get a hint");

  await T("nav-startup").click();
  const startupDetail = T("startup-detail");
  const defaultRow = T("startup-row").filter({ hasText: "SecurityHealthSystray" });
  await defaultRow.click();
  assert.match(await defaultRow.innerText(), /已开启/);
  assert.doesNotMatch(await defaultRow.innerText(), /默认|批准/);
  await startupDetail.getByText("系统默认随开机启动，暂未被单独关闭过", { exact: true }).waitFor();
  await startupDetail.getByText(notice, { exact: true }).waitFor();
  await T("startup-row").filter({ hasText: "Delivery Optimization" }).click();
  const explanation = T("startup-readonly-explanation");
  await explanation.waitFor();
  assert.match(await explanation.innerText(), /由 Windows 服务管理/);
  assert.match(await startupDetail.innerText(), /未知/);
  assert.equal(await T("startup-toggle").count(), 0);
  await T("startup-technical-details").locator("summary").click();
  assert.equal(await T("startup-reason").innerText(), "夹具保留的技术原因。");

  await T("nav-network").click();
  await page.getByRole("button", { name: "CHROME.EXE", exact: true }).click();
  await T("novice-hint").getByText(notice, { exact: true }).waitFor();
  assert.match(await T("novice-hint").innerText(), /谷歌 Chrome 浏览器/);
  await page.getByRole("button", { name: "chrome.exe.old", exact: true }).click();
  assert.equal(await T("novice-hint").count(), 0);
  const ops = await page.evaluate(() => window.hintFixtureOps.map(call => call.op));
  assert.equal(ops.filter(op => op === "disk.scan").length, 1);
  assert.equal(ops.filter(op => op === "startup.select").length, 2);
  assert.ok(ops.every(op => !/^(?:startup\.(?:prepare|submit|settings)|network\.(?:openFolder|copy|prepareRates|enableRates)|files\.)/.test(op)));
  assert.deepEqual(outside, []);
  assert.deepEqual(pageErrors, []);
});
