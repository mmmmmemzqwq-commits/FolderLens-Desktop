import assert from "node:assert/strict";
import test from "node:test";
import { isCleanupReply, isCleanupRisk } from "../src/desktop/cleanup-protocol.ts";
import { isTempReply } from "../src/desktop/temp-protocol.ts";

const id = "a".repeat(32), second = "b".repeat(32), token = "c".repeat(32);
const readRisk = { minRisk: "high", reversible: "readonly", localWhatIsIt: "本机数据", localWhyRisk: "包含个人文件",
  localImpact: "只统计", localRecommendation: "在应用内备份" };
const stageRisk = { ...readRisk, minRisk: "medium", reversible: "stage" };
const installer = { id, name: "app.MSI", path: "D:\\Downloads\\app.MSI", bytes: "123", time: "2026-08-21T00:00:00.0000000Z",
  riskMeta: { ...readRisk, minRisk: "medium", reversible: "recycle" } };

test("cleanup downloads validates only old installer list schema, bounded unique IDs, exact ordered receipts", () => {
  const listed = { rows: [installer], issue: null };
  assert.ok(isCleanupReply("cleanup.downloads.list", {}, listed));
  for (const row of [{ ...installer, command: "unexpected" }, { ...installer, riskMeta: { ...installer.riskMeta, reversible: "permanent" } },
    { ...installer, name: "notes.txt", path: "D:\\Downloads\\notes.txt" }, { ...installer, path: "\\\\example\\Downloads\\app.MSI" },
    { ...installer, path: "D:\\Downloads\\..\\app.MSI" }, { ...installer, bytes: "-123" }]) {
    assert.equal(isCleanupReply("cleanup.downloads.list", {}, { rows: [row], issue: null }), false);
  }
  assert.equal(isCleanupReply("cleanup.downloads.list", { path: "D:\\" }, listed), false);
  assert.equal(isCleanupReply("cleanup.downloads.list", {}, { rows: [installer, installer], issue: null }), false);
  const ids = [id, second];
  assert.ok(isCleanupReply("cleanup.downloads.prepare", { ids }, { token, ids }));
  assert.equal(isCleanupReply("cleanup.downloads.prepare", { ids }, { token, ids: [...ids].reverse() }), false);
  assert.equal(isCleanupReply("cleanup.downloads.prepare", { ids: [id, id] }, { token, ids: [id, id] }), false);
  const oversized = Array.from({ length: 65 }, (_, i) => i.toString(16).padStart(32, "0"));
  assert.equal(isCleanupReply("cleanup.downloads.prepare", { ids: oversized }, { token, ids: oversized }), false);
  const items = [{ id, status: "unverified", detail: "Windows 未能核验" }];
  assert.ok(isCleanupReply("cleanup.downloads.commit", { token }, { token, items }));
  assert.equal(isCleanupReply("cleanup.downloads.commit", { token }, { token: second, items }), false);
  assert.equal(isCleanupReply("cleanup.downloads.commit", { token }, { token, items: [{ ...items[0], status: "deleted" }] }), false);
});

test("recycle wires preserve unknown, exact deltas, operation tokens, and do not accept a drive or delete flag", () => {
  assert.ok(isCleanupReply("cleanup.recycle.stats", {}, { count: null, bytes: null }));
  assert.ok(isCleanupReply("cleanup.recycle.stats", {}, { count: 4, bytes: "42" }));
  assert.equal(isCleanupReply("cleanup.recycle.stats", {}, { count: null, bytes: "0" }), false);
  assert.equal(isCleanupReply("cleanup.recycle.stats", {}, { count: -1, bytes: "0" }), false);
  assert.ok(isCleanupReply("cleanup.recycle.prepare", {}, { token }));
  assert.equal(isCleanupReply("cleanup.recycle.prepare", { drive: "C:\\" }, { token }), false);
  for (const deltaBytes of ["-42", "0", null])
    assert.ok(isCleanupReply("cleanup.recycle.commit", { token }, { token, completed: true, deltaBytes, message: "状态已核对" }));
  assert.equal(isCleanupReply("cleanup.recycle.commit", { token, permanent: true }, { token, completed: true, deltaBytes: "3", message: "失败" }), false);
  assert.ok(isCleanupReply("cleanup.cancel", { token }, { token, cancelled: true }));
  assert.equal(isCleanupReply("cleanup.cancel", { token }, { token: id, cancelled: true }), false);
});

test("advisor risk is offline and unknown rows may not contain paths or fabricated zeros", () => {
  assert.ok(isCleanupRisk(readRisk));
  assert.equal(isCleanupRisk({ ...readRisk, url: "https://example.invalid" }), false);
  assert.equal(isCleanupRisk({ ...readRisk, localImpact: "x".repeat(1025) }), false);
  const rows = [
    { id: "wechat", path: "D:\\Documents\\WeChat Files", bytes: "123", quality: "partial", reason: "达到上限", riskMeta: readRisk },
    { id: "wechatNew", path: null, bytes: null, quality: "unknown", reason: "未知" },
    { id: "qq", path: "D:\\Documents\\Tencent Files", bytes: "0", quality: "complete", reason: null },
  ];
  assert.ok(isCleanupReply("cleanup.advisor.list", {}, { rows }));
  assert.ok(isCleanupReply("cleanup.advisor.list", {}, {
    rows: [{ ...rows[0], path: null, reason: "超时，仅统计已核验部分" }, ...rows.slice(1)],
  }));
  assert.equal(isCleanupReply("cleanup.advisor.list", {}, {
    rows: [{ ...rows[0], path: null, bytes: null }, ...rows.slice(1)],
  }), false);
  assert.equal(isCleanupReply("cleanup.advisor.list", {}, {
    rows: [rows[0], rows[1], { ...rows[2], path: null }],
  }), false);
  assert.equal(isCleanupReply("cleanup.advisor.list", { root: "D:\\" }, { rows }), false);
  assert.equal(isCleanupReply("cleanup.advisor.list", {}, { rows: [rows[1], rows[0], rows[2]] }), false);
  assert.equal(isCleanupReply("cleanup.advisor.list", {}, { rows: [rows[0], { ...rows[1], bytes: "0" }, rows[2]] }), false);
  assert.equal(isCleanupReply("cleanup.advisor.list", {}, { rows: [rows[0], { ...rows[1], path: rows[0].path }, rows[2]] }), false);
  assert.equal(isCleanupReply("cleanup.advisor.list", {}, { rows: [{ ...rows[0], riskMeta: stageRisk }, rows[1], rows[2]] }), false);
});

test("extended temp groups preserve exact byte agreement and declare developer caches medium risk", () => {
  const category = "developerCaches";
  const rows = [{ id, name: "abc", path: "D:\\Cache\\abc", bytes: "123", time: installer.time, category, riskMeta: stageRisk }];
  const groups = [{ category, sourcePath: "D:\\Cache", eligibleCount: 1, eligibleBytes: "123", bytes: "123", quality: "complete",
    lockedCount: 0, skippedCount: 0, canStage: true, reason: null, riskMeta: stageRisk }];
  assert.ok(isTempReply("temp.scan", {}, { rows, issue: null, groups }));
  assert.equal(isTempReply("temp.scan", {}, { rows, issue: null, groups: [{ ...groups[0], eligibleBytes: "122" }] }), false);
  assert.equal(isTempReply("temp.scan", {}, { rows, issue: null, groups: [{ ...groups[0], riskMeta: { ...stageRisk, minRisk: "low" } }] }), false);
  assert.equal(isTempReply("temp.scan", {}, { rows, issue: null, groups: [{ ...groups[0], riskMeta: readRisk }] }), false);
  assert.ok(isTempReply("temp.list", {}, { rows, issue: null }));
});
