import assert from "node:assert/strict";
import test from "node:test";
import { clampCleanupRisk, isCleanupAiReply } from "../src/desktop/cleanup-ai-protocol.ts";

const revision = "fixture-r1";
const opaque = "a".repeat(32);
const other = "b".repeat(32);
const result = (id, riskLevel = "medium") => ({ id, riskLevel, whatIsIt: "缓存。", whyRisk: "可能仍在使用。",
  recommendation: "先关闭软件。", raised: false });
const receipt = (items, status = "ok", message = null) => ({ revision, status, items, message });
const check = (items, reply) => isCleanupAiReply("cleanup.ai.assess", { revision, items }, reply);

test("AI risk RPC guards exact settings, endpoint and never exposes a key", () => {
  const config = { revision, configured: true, baseUrl: "https://example.test/v1" };
  assert.equal(isCleanupAiReply("cleanup.ai.config", {}, config), true);
  assert.equal(isCleanupAiReply("cleanup.ai.config", {}, { revision, configured: false, baseUrl: null }), true);
  for (const bad of [{ ...config, key: "private" }, { ...config, baseUrl: "javascript:void(0)" },
    { ...config, baseUrl: "https://synthetic-user:synthetic-password@example.test/v1" }, { ...config, baseUrl: "http://example.test/v1" },
    { ...config, baseUrl: null }]) assert.equal(isCleanupAiReply("cleanup.ai.config", {}, bad), false);
});

test("AI risk only accepts unique issued-format IDs and fixed system targets", () => {
  assert.equal(check([opaque, "hibernate.off"], receipt([result(opaque), result("hibernate.off")])), true);
  for (const items of [[], [opaque, opaque], Array.from({ length: 21 }, (_, i) => i.toString(16).padStart(32,"0")),
    ["C:\\cache\\arbitrary.txt"], ["winsxs.resetbase"], [{ id: opaque, minRisk: "low" }]]) {
    assert.equal(check(items, receipt(items.map(id => result(id)))), false);
  }
  assert.equal(isCleanupAiReply("cleanup.ai.assess", { revision, items: [opaque], minRisk: "low" }, receipt([result(opaque)])), false);
});

test("AI risk checks revision, every result ID, bounded strict text and safe local fallback", () => {
  assert.equal(check([opaque], receipt([], "local", "使用本地说明。")), true);
  for (const data of [{ ...receipt([result(opaque)]), revision: "stale" }, receipt([result(other)]), receipt([]),
    receipt([result(opaque), result(opaque)]), receipt([{ ...result(opaque), recommendation: "长".repeat(101) }]),
    receipt([{ ...result(opaque), path: "C:\\unexpected" }]), receipt([{ ...result(opaque), riskLevel: "urgent" }]),
    receipt([result(opaque)], "local", "使用本地说明。")]) assert.equal(check([opaque], data), false);
});

test("risk rendering never picks a lower badge even for an inconsistent host reply", () => {
  for (const local of ["medium", "high"]) assert.equal(clampCleanupRisk(local, "low"), local);
  assert.equal(clampCleanupRisk("low", "high"), "high");
});
