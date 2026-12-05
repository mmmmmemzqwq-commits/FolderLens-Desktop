import assert from "node:assert/strict";
import test from "node:test";
import { isStartupReply } from "../src/desktop/startup-protocol.ts";

const id = "a".repeat(32);
const newId = "d".repeat(32);
const token = "e".repeat(32);
const row = {
  id, name: "Dock agent", software: "Dock", source: "本用户 Run", status: "enabled", attribution: "inferred",
  evidence: "EXE 版本信息；签名未验证。", impact: "只影响该入口下次登录时启动。", canChange: true, reason: null,
};

test("startup list rejects duplicate and non-opaque IDs, and unknown rows claiming to be actionable", () => {
  const inventory = (rows) => ({ rows, notes: [] });
  const isValid = (rows) => isStartupReply("startup.list", {}, inventory(rows));
  assert.equal(isValid([row]), true);
  assert.equal(isValid([{ ...row, status: "unknown", canChange: false, reason: "未读取批准记录。" }]), true);
  assert.equal(isValid([{ ...row, status: "unknown" }]), false);
  assert.equal(isValid([{ ...row, canChange: false }]), false);
  assert.equal(isValid([{ ...row, id: "HKCU\\Run" }]), false);
  assert.equal(isValid([row, row]), false);
  assert.equal(isValid([{ ...row, fingerprint: "private" }]), false);
});

test("confirmation is bound to selected row and changes from a known state to its opposite", () => {
  const confirmation = { token, name: row.name, source: row.source, before: "enabled", after: "disabled", impact: row.impact };
  const reply = { id, state: "ready", message: "", confirmation };
  assert.equal(isStartupReply("startup.prepare", { id }, reply), true);
  assert.equal(isStartupReply("startup.prepare", { id: newId }, reply), false);
  assert.equal(isStartupReply("startup.prepare", { id }, { ...reply, confirmation: { ...confirmation, after: "enabled" } }), false);
  assert.equal(isStartupReply("startup.prepare", { id }, { ...reply, confirmation: { ...confirmation, before: "unknown" } }), false);
  assert.equal(isStartupReply("startup.prepare", { id }, { ...reply, state: "blocked" }), false);
  assert.equal(isStartupReply("startup.prepare", { id }, { id, state: "blocked", message: "格式未识别。", confirmation: null }), true);
});

test("only known, verified ordinary services and tasks may expose startup management", () => {
  const inventory = (candidate) => isStartupReply("startup.list", {}, { rows: [candidate], notes: [] });
  const service = { ...row, attribution: "verified", modern: {
    kind: "service", location: "Dock Telemetry Service", programPath: "C:\\Program Files\\Dock\\Agent.exe", triggers: ["自动"], publisher: "Dock Software",
  } };
  const task = { ...service, modern: { ...service.modern, kind: "task", location: "\\Dock\\Calendar Sync", triggers: ["登录时"] } };
  assert.equal(inventory(service), true);
  assert.equal(inventory(task), true);
  for (const candidate of [
    { ...service, attribution: "inferred" },
    { ...service, status: "unknown" },
    { ...service, modern: { ...service.modern, programPath: null } },
    { ...service, modern: { ...service.modern, programPath: "\\\\server\\app.exe" } },
    { ...service, modern: { ...service.modern, programPath: "C:\\Windows\\System32\\different.exe" } },
    { ...service, modern: { ...service.modern, programPath: "D:\\Fake\\svchost.exe" } },
    { ...service, modern: { ...service.modern, location: "codex-windows-sandbox-service" } },
    { ...service, modern: { ...service.modern, location: "WinDefend" } },
    { ...service, modern: { ...service.modern, location: "Dock /delete" } },
    { ...service, modern: { ...service.modern, kind: "msix" } },
    { ...task, modern: { ...task.modern, location: "\\Microsoft\\Windows\\Task" } },
    { ...task, modern: { ...task.modern, location: "\\Microsoft\\Office\\Task" } },
    { ...task, modern: { ...task.modern, publisher: "Microsoft Corporation" } },
    { ...task, modern: { ...task.modern, triggers: ["登录", "其他计划"] } },
    { ...task, modern: { ...task.modern, location: "\\Dock\\..\\Calendar Sync" } },
  ]) assert.equal(inventory(candidate), false);
  assert.equal(inventory({ ...task, canChange: false, reason: "系统任务仅供查看。" }), true);
});

test("a readback result must bind the observed status to a unique row from a fresh inventory", () => {
  const args = { id, token };
  const inventory = { rows: [{ ...row, id: newId, status: "disabled" }], notes: [] };
  const verified = { id, state: "verified", message: "读回：已关闭。", observed: "disabled", selectedId: newId, inventory };
  assert.equal(isStartupReply("startup.submit", args, verified), true);
  assert.equal(isStartupReply("startup.submit", args, { ...verified, id: newId }), false);
  assert.equal(isStartupReply("startup.submit", args, { ...verified, observed: "enabled" }), false);
  assert.equal(isStartupReply("startup.submit", args, { ...verified, selectedId: id }), false);
  assert.equal(isStartupReply("startup.submit", args, { ...verified, selectedId: null, inventory: null, observed: "unknown" }), false);
  const unknown = {
    ...verified, state: "notVerified", message: "读回未知。", observed: "unknown",
    inventory: { ...inventory, rows: [{ ...inventory.rows[0], status: "unknown", canChange: false, reason: "未能核对。" }] },
  };
  assert.equal(isStartupReply("startup.submit", args, unknown), true);
  assert.equal(isStartupReply("startup.submit", args, { ...unknown, state: "verified" }), false);
});

test("only scoped settings, clear and row-selection replies are accepted", () => {
  assert.equal(isStartupReply("startup.settings", { id }, { id, opened: true }), true);
  assert.equal(isStartupReply("startup.settings", { id, uri: "ms-settings:about" }, { id, opened: true }), false);
  assert.equal(isStartupReply("startup.settings", { id }, { id: newId, opened: true }), false);
  assert.equal(isStartupReply("startup.select", { id }, { id, selected: false }), true);
  assert.equal(isStartupReply("startup.clear", {}, { cleared: true }), true);
  assert.equal(isStartupReply("startup.unsupported", {}, { cleared: true }), false);
});
