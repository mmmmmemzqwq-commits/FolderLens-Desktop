import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { randomUUID } from "node:crypto";
import * as fs from "node:fs/promises";
import { createRequire } from "node:module";
import net from "node:net";
import path from "node:path";
import { setTimeout as sleep } from "node:timers/promises";
import { fileURLToPath } from "node:url";

const root = fileURLToPath(new URL("../../", import.meta.url));
const bin = fileURLToPath(new URL("./bin/Release/net10.0-windows/", import.meta.url));
const { chromium } = createRequire(path.join(root, "web/package.json"))("playwright-core");
if (!process.argv[2]) throw Error("Pass the expanded release directory as argv[2].");
const distribution = path.resolve(process.argv[2]);
const id = randomUUID().replaceAll("-", "");
const parent = path.join(root, "artifacts", "pilot6", "update-fixtures");
const stage = path.join(parent, id);
const host = path.join(stage, "host");
const exe = path.join(host, "FolderLens.UpdateCheckAcceptance.exe");
const origin = "https://folderlens.example";
let child, browser, userProfile, stderr = "";

async function until(fn, label, ms = 12000) {
  const end = Date.now() + ms;
  let last;
  while (Date.now() < end) {
    try { const value = await fn(); if (value) return value; } catch (error) { last = error; }
    await sleep(50);
  }
  throw Error(label + (last ? ": " + last.message : ""));
}
async function events() {
  return fs.readFile(path.join(stage, "events.txt"), "utf8")
    .then(text => text.trim().split(/\r?\n/)).catch(error => {
      if (error.code === "ENOENT") return [];
      throw error;
    });
}
const getCount = async () => (await events()).filter(line => line === "request:GET /manifest HTTP/1.1").length;
const openCalls = async () => (await events()).filter(line => line.startsWith("open:"));
async function removeOwned(base) {
  if (!base || !/^[0-9a-f]{32}$/.test(id)) return;
  const target = await fs.realpath(path.join(base, id)).catch(error => {
    if (error.code === "ENOENT") return null;
    throw error;
  });
  if (!target) return;
  const actualBase = await fs.realpath(base);
  assert.equal(path.relative(actualBase, target), id, "cleanup refuses a linked or out-of-scope profile");
  await fs.rm(target, { recursive: true, force: false, maxRetries: 8, retryDelay: 200 });
}
async function freePort() {
  const listener = net.createServer();
  await new Promise((ok, fail) => listener.listen(0, "127.0.0.1", ok).on("error", fail));
  const port = listener.address().port;
  await new Promise(ok => listener.close(ok));
  return port;
}

try {
  await fs.mkdir(parent, { recursive: true });
  await fs.mkdir(stage);
  await fs.cp(bin, host, { recursive: true });
  const native = path.join(distribution, "FolderLens.dll");
  await fs.copyFile(native, path.join(host, "FolderLens.dll"));
  await fs.cp(path.join(distribution, "wwwroot"), path.join(host, "wwwroot"), { recursive: true });
  assert.deepEqual(await fs.readFile(path.join(host, "FolderLens.dll")), await fs.readFile(native));
  await fs.writeFile(path.join(stage, "qa.marker"), id);
  const port = await freePort();
  child = spawn(exe, ["--webview", id], {
    cwd: host, windowsHide: true, stdio: ["ignore", "ignore", "pipe"],
    env: { ...process.env, WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS: "--remote-debugging-address=127.0.0.1 --remote-debugging-port=" + port },
  });
  child.stderr.setEncoding("utf8").on("data", chunk => { stderr += chunk; });
  const profileName = await until(async () => (await events()).find(e => e.startsWith("profile:"))?.slice(8), "missing private fixture profile");
  assert.match(profileName, /^FolderLens-Desktop-Pilot6-P2-02$/);
  userProfile = path.join(process.env.LOCALAPPDATA, profileName, "test-profiles");
  const version = await until(async () => {
    if (child.exitCode !== null) throw Error("fixture exited " + child.exitCode + "\n" + stderr);
    const info = await fetch("http://127.0.0.1:" + port + "/json/version");
    return info.ok && info.json();
  }, "waiting for test WebView2", 23000);
  browser = await chromium.connectOverCDP(version.webSocketDebuggerUrl);
  const page = await until(() => browser.contexts().flatMap(c => c.pages()).find(p => p.url() === origin + "/desktop.html"), "waiting for React workspace");
  const T = name => page.getByTestId(name);
  const status = value => T("update-status").filter({ hasText: value }).waitFor({ timeout: 6000 });
  const raw = (op, args, extra = {}) => page.evaluate(({ op, args, extra }) => new Promise((done, fail) => {
    const bus = window.chrome.webview, id = crypto.randomUUID();
    const timer = setTimeout(() => { bus.removeEventListener("message", receive); fail(Error("no reply: " + op)); }, 5000);
    function receive(event) {
      if (event.data?.id !== id) return;
      clearTimeout(timer);
      bus.removeEventListener("message", receive);
      done(event.data);
    }
    bus.addEventListener("message", receive);
    bus.postMessage({ v: 1, id, op, args, ...extra });
  }), { op, args, extra });
  const reject = async (op, args = {}, extra = {}) => assert.equal((await raw(op, args, extra)).kind, "error");
  await T("home-memory").waitFor({ timeout: 10000 });
  await reject("settings.update.check");
  assert.equal(await getCount(), 0);
  await T("nav-settings").click();
  await T("update-check").waitFor();
  await reject("settings.update.openReleasePage");
  await reject("settings.update.check", { url: "https://must-not-fetch.invalid/" });
  await reject("settings.update.check", {}, { url: "https://must-not-fetch.invalid/" });
  assert.equal(await getCount(), 0);
  assert.deepEqual(await openCalls(), []);
  await T("update-check").click();
  await status("已是最新版本");
  assert.equal(await getCount(), 1);
  await reject("settings.update.openReleasePage");
  await T("update-check").click();
  await status("发现新版本");
  assert.equal(await getCount(), 2);
  assert.match(await T("update-notes").textContent(), /<img src='https:\/\/notes\.invalid\/image'> \*\*普通文本\*\*/);
  assert.equal(await T("update-notes").locator("img,a,strong").count(), 0);
  assert.deepEqual(await openCalls(), []);
  await T("update-open-release").click();
  await status("已请求在默认浏览器打开");
  const handoffs = await openCalls();
  assert.equal(handoffs.length, 1);
  assert.match(handoffs[0], /^open:https:\/\/127\.0\.0\.1:\d+\/release$/);
  assert.equal(await getCount(), 2);

  await T("update-check").click();
  await status("正在检查更新");
  await until(async () => (await getCount()) === 3, "slow TLS request did not start");
  await reject("settings.update.check"); // While pending, even an otherwise valid second envelope is not sent.
  assert.equal(await getCount(), 3);
  await T("nav-disk").click();
  await T("disk-manual-path").waitFor();
  await until(async () => (await events()).includes("request:cancelled"), "leaving Settings did not cancel TLS");
  await T("nav-settings").click();
  await T("update-check").waitFor();
  await reject("settings.update.openReleasePage");
  assert.equal(await T("update-open-release").count(), 0);
  await T("update-check").click();
  await status("更新服务未返回有效的 JSON 清单");
  assert.equal(await getCount(), 4);
  assert.deepEqual(await openCalls(), handoffs);
  assert.deepEqual((await events()).filter(line => line.startsWith("request:") && line !== "request:cancelled"),
    Array(4).fill("request:GET /manifest HTTP/1.1"));
  console.log("PASS released DLL + WebView2 + local pinned TLS: no startup traffic, current/new/error, plain notes, explicit pinned handoff, scope/concurrency, leave cancellation, no redirect");
} finally {
  try {
    if (child && child.exitCode === null) {
      await fs.writeFile(path.join(stage, "close"), "");
      try { await until(() => child.exitCode !== null, "fixture did not close", 7000); }
      catch (error) { if (child.exitCode === null) child.kill(); throw error; }
      assert.equal(child.exitCode, 0, stderr);
    }
  } finally {
    await browser?.close().catch(() => {});
    await removeOwned(userProfile);
    await removeOwned(parent);
  }
}
