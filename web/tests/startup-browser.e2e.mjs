import assert from "node:assert/strict";
import { existsSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { chromium } from "playwright-core";

const origin = "https://folderlens.example";
const dist = new URL("../dist-desktop/", import.meta.url);
const edge = process.env.FOLDERLENS_BROWSER || [
  process.env["ProgramFiles(x86)"], process.env.ProgramFiles,
].filter(Boolean).map((root) => join(root, "Microsoft", "Edge", "Application", "msedge.exe")).find(existsSync);

const active = {
  id: "a".repeat(32), name: "Dock agent", software: "Dock", source: "本用户 Run",
  attribution: "inferred", evidence: "EXE 版本信息；未验证签名。", impact: "只影响下次登录时从此入口启动。",
  status: "enabled", canChange: true, reason: null,
};
const unavailable = {
  ...active, id: "b".repeat(32), name: "Unresolved Calendar", software: "未核实", source: "所有用户 Run",
  attribution: "unverified", evidence: "只读取到启动入口名称。", status: "unknown", canChange: false,
  reason: "当前账户没有读取启动批准记录的权限。",
};
const ready = {
  id: active.id, state: "ready", message: "",
  confirmation: {
    name: active.name, source: active.source, impact: active.impact,
    token: "c".repeat(32), before: "enabled", after: "disabled",
  },
};
const rows = (entries = [active, unavailable]) => ({ rows: entries, notes: [] });

let browser;
test.before(async () => {
  assert.ok(existsSync(new URL("desktop.html", dist)), "run npm run build:desktop before the browser check");
  browser = await chromium.launch({ executablePath: edge, headless: true });
});
test.after(() => browser?.close());

async function boot(t, zoomed = false, entries) {
  const context = await browser.newContext(zoomed
    ? { viewport: { width: 600, height: 400 }, deviceScaleFactor: 1.5 }
    : { viewport: { width: 900, height: 600 } });
  const outside = [];
  const pageErrors = [];
  t.after(async () => {
    await context.close();
    assert.deepEqual(outside, []);
    assert.deepEqual(pageErrors, []);
  });
  await context.route("**/*", async (route) => {
    const url = new URL(route.request().url());
    if (url.origin === origin && (url.pathname === "/desktop.html" || /^\/assets\/[\w.-]+$/.test(url.pathname))) {
      await route.fulfill({ path: fileURLToPath(new URL(url.pathname.slice(1), dist)) });
      return;
    }
    outside.push(url.href);
    await route.abort();
  });
  const page = await context.newPage();
  page.setDefaultTimeout(5_000);
  page.on("pageerror", (error) => pageErrors.push(error.message));
  await page.addInitScript(() => {
    const transport = new EventTarget();
    const sent = [];
    const emit = (reply) => transport.dispatchEvent(new MessageEvent("message", { data: reply }));
    transport.postMessage = (message) => {
      sent.push(message);
      if (message.op === "desktop.view" || message.op === "startup.clear" || message.op === "disk.info") {
        const data = message.op === "desktop.view" ? { page: message.args.page }
          : message.op === "startup.clear" ? { cleared: true }
          : { systemRoot: null, freeBytes: null, totalBytes: null };
        queueMicrotask(() => emit({ v: 1, id: message.id, kind: "ok", data }));
      }
    };
    Object.defineProperty(window.chrome, "webview", { value: transport });
    window.startupFixture = { sent, emit };
  });
  await page.goto(origin + "/desktop.html");
  await page.getByTestId("nav-startup").click();
  const list = await request(page, "startup.list");
  assert.deepEqual(list.args, {});
  assert.deepEqual((await sent(page)).filter((x) => x.op.startsWith("startup.")).map((x) => x.op), ["startup.list"]);
  await reply(page, list, rows(entries));
  await page.getByTestId("startup-row").first().waitFor();
  return page;
}

const sent = (page) => page.evaluate(() => window.startupFixture.sent);
async function request(page, op, index = 0) {
  await page.waitForFunction(({ op, index }) => window.startupFixture.sent.filter((x) => x.op === op).length > index, { op, index });
  return (await sent(page)).filter((x) => x.op === op)[index];
}
const reply = (page, call, data) => page.evaluate(
  ({ id, data }) => window.startupFixture.emit({ v: 1, kind: "ok", id, data }), { id: call.id, data },
);
const rowButton = (page, entry) => page.getByTestId("startup-row").filter({ hasText: entry.name });
async function select(page, entry, index = 0, keyboard = false) {
  const button = rowButton(page, entry);
  if (keyboard) await button.press("Enter");
  else await button.click();
  const call = await request(page, "startup.select", index);
  assert.deepEqual(call.args, { id: entry.id });
  await reply(page, call, { id: entry.id, selected: true });
  await page.getByTestId("startup-detail").getByRole("heading", { name: entry.name }).waitFor();
}
async function prepare(page, index = 0) {
  await page.getByTestId("startup-toggle").click();
  const call = await request(page, "startup.prepare", index);
  assert.deepEqual(call.args, { id: active.id });
  await reply(page, call, ready);
  await page.getByRole("dialog").waitFor();
}

async function assertReadonlyReason(page, expected) {
  const details = page.getByTestId("startup-technical-details");
  const reason = page.getByTestId("startup-reason");
  assert.equal(await details.getAttribute("open"), null);
  assert.equal(await reason.isVisible(), false);
  assert.match(await page.getByTestId("startup-readonly-explanation").innerText(), /无法确认/);
  await details.getByText("查看技术细节", { exact: true }).click();
  assert.equal(await reason.innerText(), expected);
}

test("compact dark keyboard confirmation defaults to cancel and unknown readback never flips optimistically", async (t) => {
  const page = await boot(t, true);
  await page.getByTestId("theme-toggle").selectOption("dark");
  await page.waitForFunction(() => document.documentElement.classList.contains("dark"));
  assert.equal(await page.locator("main").evaluate((element) => element.scrollWidth <= element.clientWidth + 1), true);
  await select(page, active, 0, true);
  assert.match(await page.getByTestId("startup-detail").innerText(), /归属依据（推测）/);
  await prepare(page);
  const cancel = page.getByRole("button", { name: "取消", exact: true });
  const confirm = page.getByRole("button", { name: "确认关闭自启", exact: true });
  assert.equal(await cancel.evaluate((element) => document.activeElement === element), true);
  assert.equal(await page.getByTestId("startup-confirm-transition").innerText(), "已开启 → 已关闭");
  for (const button of [cancel, confirm]) {
    const bounds = await button.boundingBox();
    assert.ok(bounds && bounds.y >= 0 && bounds.y + bounds.height <= 400, "dialog buttons fit the effective 150% viewport");
  }
  await page.keyboard.press("Tab");
  assert.equal(await confirm.evaluate((element) => document.activeElement === element), true);
  await page.keyboard.press("Escape");
  await page.getByRole("dialog").waitFor({ state: "detached" });
  const cancelled = await request(page, "startup.select", 1);
  assert.deepEqual(cancelled.args, { id: active.id });
  await reply(page, cancelled, { id: active.id, selected: true });
  assert.equal((await sent(page)).filter((x) => x.op === "startup.submit").length, 0);

  await prepare(page, 1);
  await confirm.evaluate((element) => { element.click(); element.click(); });
  const submission = await request(page, "startup.submit");
  assert.deepEqual(submission.args, { id: active.id, token: ready.confirmation.token });
  await page.getByTestId("startup-reading-back").waitFor();
  assert.match(await rowButton(page, active).innerText(), /已开启/);
  assert.equal((await sent(page)).filter((x) => x.op === "startup.submit").length, 1);

  const actual = { ...active, id: "d".repeat(32), status: "unknown", canChange: false, reason: "启动批准记录格式未识别。" };
  await reply(page, submission, {
    id: active.id, state: "notVerified", message: "未能确认所请求的状态。",
    observed: "unknown", inventory: rows([actual, unavailable]), selectedId: actual.id,
  });
  await page.locator('[data-testid="startup-result"][data-observed="unknown"]').waitFor();
  assert.match(await rowButton(page, actual).innerText(), /未知/);
  assert.equal(await page.getByTestId("startup-toggle").count(), 0);
  await assertReadonlyReason(page, actual.reason);
  assert.equal((await sent(page)).filter((x) => x.op === "startup.settings").length, 0);
  await page.getByTestId("startup-settings").click();
  const fallback = await request(page, "startup.settings");
  assert.deepEqual(fallback.args, { id: actual.id });
  await reply(page, fallback, { id: actual.id, opened: true });
  await page.getByText("已请求打开 Windows 启动设置。").waitFor();
  assert.match(await rowButton(page, actual).innerText(), /未知/);
});

test("a delayed confirmation cannot migrate across rows or survive leaving the page", async (t) => {
  const page = await boot(t);
  await select(page, active);
  await page.getByTestId("startup-toggle").click();
  const oldPrepare = await request(page, "startup.prepare");
  await select(page, unavailable, 1);
  await reply(page, oldPrepare, ready);
  assert.equal(await page.getByRole("dialog").count(), 0);
  await assertReadonlyReason(page, unavailable.reason);
  assert.equal(await page.getByTestId("startup-toggle").count(), 0);

  await select(page, active, 2);
  await prepare(page, 1);
  await page.getByRole("button", { name: "确认关闭自启", exact: true }).click();
  const submit = await request(page, "startup.submit");
  await page.getByTestId("startup-reading-back").waitFor();
  await page.getByTestId("nav-disk").click();
  await request(page, "startup.clear");
  await page.getByTestId("nav-startup").click();
  const reentry = await request(page, "startup.list", 1);
  const current = { ...unavailable, id: "f".repeat(32) };
  await reply(page, reentry, rows([current]));
  await select(page, current, 3);

  const oldUpdated = { ...active, status: "disabled", id: "d".repeat(32) };
  await reply(page, submit, {
    id: active.id, state: "verified", message: "已读回并确认：已关闭。",
    observed: "disabled", inventory: rows([oldUpdated]), selectedId: oldUpdated.id,
  });
  assert.equal(await page.getByTestId("startup-result").count(), 0);
  assert.equal(await rowButton(page, oldUpdated).count(), 0);
  await assertReadonlyReason(page, current.reason);
});

test("a verified-shaped response for the opposite of the confirmation is discarded", async (t) => {
  const page = await boot(t);
  await select(page, active);
  await prepare(page);
  await page.getByRole("button", { name: "确认关闭自启", exact: true }).click();
  const submit = await request(page, "startup.submit");
  const unchanged = { ...active, id: "d".repeat(32) };
  await reply(page, submit, {
    id: active.id, state: "verified", message: "假阳性",
    observed: unchanged.status, inventory: rows([unchanged]), selectedId: unchanged.id,
  });
  await page.locator('[data-testid="startup-result"][data-state="notVerified"]').waitFor();
  assert.match(await page.getByTestId("startup-result").innerText(), /未收到可核对的读回结果/);
  assert.equal(await page.getByTestId("startup-toggle").count(), 0);
  assert.equal((await sent(page)).filter((x) => x.op === "startup.submit").length, 1);
});

test("unverified tasks with additional schedules show context but remain read-only", async (t) => {
  const entry = { ...unavailable, name: "Third-party calendar task", source: "任务计划程序 · 只读",
    modern: { kind: "task", location: "\\Fixture\\Calendar", programPath: "C:\\Example\\Calendar.exe",
      triggers: ["登录", "其他计划"], publisher: null } };
  const page = await boot(t, false, [entry]);
  await select(page, entry);
  const note = page.getByTestId("startup-readonly-caution");
  assert.match(await note.innerText(), /其他触发计划/);
  assert.match(await note.innerText(), /未核实目标程序的数字签名/);
  assert.equal(await page.getByTestId("startup-toggle").count(), 0);
  assert.equal((await sent(page)).filter(({ op }) => op === "startup.prepare" || op === "startup.submit").length, 0);
});

for (const fixture of [
  {
    kind: "service", name: "Dock sync service", source: "自动启动服务", location: "DockSyncSvc",
    action: "取消开机自启（设为手动）…", title: "将此服务设为手动启动？", confirm: "确认设为手动", restore: "恢复自动启动…",
    tools: "打开 Windows 服务", transition: "已开启 · 自动 → 已关闭 · 手动", disabled: /已关闭 · 手动/, triggers: ["自动"], nextTriggers: ["手动"],
    restoreTitle: "恢复此服务的自动启动？", restoreConfirm: "确认恢复自动", restoreTransition: "已关闭 · 手动 → 已开启 · 自动",
  },
  {
    kind: "task", name: "Dock calendar sync", source: "计划任务", location: "\\Dock\\Calendar Sync",
    action: "禁用此计划任务…", title: "禁用此计划任务？", confirm: "确认禁用任务", restore: "启用此计划任务…",
    tools: "打开任务计划程序", transition: "已开启 → 已关闭", disabled: /已关闭/, triggers: ["登录时"], nextTriggers: ["登录时"],
    restoreTitle: "启用此计划任务？", restoreConfirm: "确认启用任务", restoreTransition: "已关闭 → 已开启",
  },
]) {
  test(`verified ${fixture.kind} uses a warning confirmation and waits for readback`, async (t) => {
    const entry = {
      ...active, name: fixture.name, source: fixture.source, attribution: "verified", evidence: "已核验目标程序。",
      impact: "会改变下次启动行为，不会结束正在运行的程序。",
      modern: { kind: fixture.kind, location: fixture.location, programPath: "C:\\Program Files\\Dock\\Agent.exe", triggers: fixture.triggers, publisher: "Dock" },
    };
    const readonly = {
      ...entry, id: unavailable.id, name: "Protected system item", canChange: false, status: "unknown",
      reason: "系统项不可修改。", modern: { ...entry.modern, programPath: "C:\\Windows\\System32\\svchost.exe" },
    };
    const page = await boot(t, true, [entry, readonly]);
    await select(page, readonly);
    assert.equal(await page.getByTestId("startup-toggle").count(), 0);
    assert.equal(await page.getByTestId("startup-risk-warning").count(), 0);
    await select(page, entry, 1);
    const warning = page.getByTestId("startup-risk-warning");
    assert.match(await warning.innerText(), /可能影响.*后台运行或更新/);
    if (fixture.kind === "service") assert.match(await warning.innerText(), /重开 FolderLens.*登记未变化.*恢复/);
    assert.equal(await page.getByRole("button", { name: fixture.tools }).isVisible(), true);
    await page.getByRole("button", { name: fixture.tools }).click();
    const settings = await request(page, "startup.settings");
    assert.deepEqual(settings.args, { id: entry.id });
    await reply(page, settings, { id: entry.id, opened: true });
    await page.getByTestId("startup-result").waitFor();

    const confirmation = { ...ready.confirmation, name: entry.name, source: entry.source, impact: entry.impact };
    const action = page.getByRole("button", { name: fixture.action, exact: true });
    await action.click();
    const prep = await request(page, "startup.prepare");
    assert.deepEqual(prep.args, { id: entry.id });
    await reply(page, prep, { ...ready, id: entry.id, confirmation });
    const dialog = page.getByRole("dialog", { name: fixture.title });
    await dialog.waitFor();
    await dialog.getByText(fixture.location, { exact: true }).waitFor();
    await dialog.getByText(entry.modern.programPath, { exact: true }).waitFor();
    await dialog.getByText(/管理员确认（UAC）/).waitFor();
    assert.equal(await dialog.getByTestId("startup-confirm-transition").innerText(), fixture.transition);
    const cancel = dialog.getByRole("button", { name: "取消", exact: true });
    assert.equal(await cancel.evaluate((el) => document.activeElement === el), true);
    await cancel.click();
    const selectAgain = await request(page, "startup.select", 2);
    await reply(page, selectAgain, { id: entry.id, selected: true });
    assert.equal((await sent(page)).filter((x) => x.op === "startup.submit").length, 0);

    await action.click();
    const fresh = await request(page, "startup.prepare", 1);
    const token = "e".repeat(32);
    await reply(page, fresh, { ...ready, id: entry.id, confirmation: { ...confirmation, token } });
    const confirm = dialog.getByRole("button", { name: fixture.confirm, exact: true });
    for (const button of [cancel, confirm]) {
      const bounds = await button.boundingBox();
      assert.ok(bounds && bounds.y >= 0 && bounds.y + bounds.height <= 400, "dialog actions remain visible at 150%");
    }
    await confirm.evaluate((el) => { el.click(); el.click(); });
    const submission = await request(page, "startup.submit");
    assert.deepEqual(submission.args, { id: entry.id, token });
    assert.equal((await sent(page)).filter((x) => x.op === "startup.submit").length, 1);
    await page.getByTestId("startup-reading-back").waitFor();
    assert.match(await rowButton(page, entry).innerText(), /已开启/);

    const actual = { ...entry, id: "d".repeat(32), status: "disabled", modern: { ...entry.modern, triggers: fixture.nextTriggers } };
    await reply(page, submission, {
      id: entry.id, state: "verified", message: "已重新读取 Windows 状态。", observed: "disabled", inventory: rows([actual, readonly]), selectedId: actual.id,
    });
    assert.match(await rowButton(page, actual).innerText(), fixture.disabled);
    await page.getByRole("button", { name: fixture.restore, exact: true }).click();
    const restorePrepare = await request(page, "startup.prepare", 2);
    assert.deepEqual(restorePrepare.args, { id: actual.id });
    const restoreToken = "f".repeat(32);
    await reply(page, restorePrepare, { ...ready, id: actual.id,
      confirmation: { ...confirmation, before: "disabled", after: "enabled", token: restoreToken },
    });
    const restoreDialog = page.getByRole("dialog", { name: fixture.restoreTitle });
    assert.equal(await restoreDialog.getByTestId("startup-confirm-transition").innerText(), fixture.restoreTransition);
    await restoreDialog.getByRole("button", { name: fixture.restoreConfirm, exact: true }).click();
    const restoration = await request(page, "startup.submit", 1);
    assert.deepEqual(restoration.args, { id: actual.id, token: restoreToken });
    const restored = { ...entry, id: "1".repeat(32) };
    await reply(page, restoration, {
      id: actual.id, state: "verified", message: "已重新读取 Windows 状态。", observed: "enabled", inventory: rows([restored, readonly]), selectedId: restored.id,
    });
    await action.waitFor();
    assert.match(await rowButton(page, restored).innerText(), /已开启/);
  });
}
