import assert from "node:assert/strict";
import { test } from "node:test";
import { isTempReply } from "../../web/src/desktop/temp-protocol.ts";

const key = (ch) => ch.repeat(32);
const time = "2026-11-30T05:01:33.1122334+08:00";
const row = { id: key("a"), name: "测试.tmp", path: "H:\\fixture\\Temp\\测试.tmp", bytes: "1000001", time };
const purge = {
  id: key("c"), action: "purge", time, selectedBytes: "1000001", deltaBytes: "-7", measurementNote: null,
  items: [{ id: row.id, name: row.name, path: row.path, bytes: row.bytes, status: "success", detail: "已永久删除" }],
};

test("temp display replies require exact shape and unique opaque IDs", () => {
  assert.equal(isTempReply("temp.scan", {}, { rows: [row], issue: null }), true);
  assert.equal(isTempReply("temp.scan", { path: row.path }, { rows: [row], issue: null }), false);
  assert.equal(isTempReply("temp.list", {}, { rows: [row, row], issue: null }), false);
  assert.equal(isTempReply("temp.list", {}, { rows: [{ ...row, key: "native-key" }], issue: null }), false);
  assert.equal(isTempReply("temp.scan", {}, { rows: [{ ...row, id: row.path }], issue: null }), false);
});

test("temp confirmation cannot refer to a different batch or commit token", () => {
  const args = { action: "stage", ids: [key("a"), key("b")] };
  assert.equal(isTempReply("temp.prepare", args, { ...args, token: key("f") }), true);
  assert.equal(isTempReply("temp.prepare", args, { ...args, ids: [...args.ids].reverse(), token: key("f") }), false);
  assert.equal(isTempReply("temp.prepare", args, { ...args, action: "purge", token: key("f") }), false);
  assert.equal(isTempReply("temp.commit", { token: key("d") }, { token: key("e"), batch: purge }), false);
  assert.equal(isTempReply("temp.cancel", { token: key("d") }, { token: key("d"), cancelled: true }), true);
});

test("temp recovery list supports more rows than one 3500-item ordered action", () => {
  const token = key("f");
  const many = Array.from({ length: 3501 }, (_, i) => ({ ...row, id: i.toString(16).padStart(32, "0") }));
  assert.equal(isTempReply("temp.list", {}, { rows: many, issue: null }), true);
  assert.equal(isTempReply("temp.scan", {}, { rows: many, issue: null }), false);
  const atLimit = { action: "restore", ids: many.slice(0, 3500).map(item => item.id) };
  assert.equal(isTempReply("temp.prepare", atLimit, { ...atLimit, token }), true);
  const overLimit = { action: "restore", ids: many.map(item => item.id) };
  assert.equal(isTempReply("temp.prepare", overLimit, { ...overLimit, token }), false);
  const order = { action: "restore", ids: [row.id, key("b")] };
  assert.equal(isTempReply("temp.prepare", order, { ...order, ids: order.ids.toReversed(), token }), false);
  assert.equal(isTempReply("temp.prepare", { ...order, ids: [row.id, row.id] }, { ...order, token }), false);
  const [ok] = purge.items;
  const batch = { ...purge, action: "restore", selectedBytes: "2000002", deltaBytes: null,
    items: [ok, { ...ok, id: key("b"), status: "skipped", detail: "原位置有同名文件，不覆盖。" }] };
  assert.equal(isTempReply("temp.commit", { token }, { token, batch }), true);
  assert.equal(isTempReply("temp.history", {}, { batches: [batch] }), true);
  assert.equal(isTempReply("temp.commit", { token }, { token, batch: { ...batch, items: [ok, ok] } }), false);
  assert.equal(isTempReply("temp.commit", { token }, { token, batch: { ...batch, deltaBytes: "-7" } }), false);
});

test("logical size and exact signed net are different values; missing measurements stay unknown", () => {
  const token = key("d");
  assert.equal(isTempReply("temp.commit", { token }, { token, batch: purge }), true);
  assert.equal(isTempReply("temp.history", {}, { batches: [{ ...purge, deltaBytes: null, measurementNote: "未取得完整的读数。" }] }), true);
  assert.equal(isTempReply("temp.history", {}, { batches: [{ ...purge, deltaBytes: null }] }), false);
  assert.equal(isTempReply("temp.history", {}, { batches: [{ ...purge, selectedBytes: "100001" }] }), false);
  assert.equal(isTempReply("temp.history", {}, { batches: [{ ...purge, action: "stage" }] }), false);
});
test("tiered Temp exposes only measured, eligible L1 rows and fixed L2 read-only results", () => {
  const row = {id:"a".repeat(32),name:"one.tmp",path:"C:/Local/Temp/one.tmp",bytes:"9",time:"2026-12-01T01:00:00Z",category:"userTemp"};
  const group = {category:"userTemp",sourcePath:"C:/Local/Temp",eligibleCount:1,eligibleBytes:"9",bytes:"27",
    quality:"partial",lockedCount:1,skippedCount:1,canStage:true,reason:"部分被占用"};
  const good = {rows:[row],issue:null,groups:[group]};
  assert.equal(isTempReply("temp.scan",{ageDays:3},good),true);
  assert.equal(isTempReply("temp.scan",{},good),true);
  assert.equal(isTempReply("temp.scan",{ageDays:0},{rows:[{...row,category:"thumbnails"}],
    issue:null,groups:[{...group,category:"thumbnails"}]}),true);
  assert.equal(isTempReply("temp.scan",{ageDays:0},{...good,groups:[{...group,blockedByRunning:true}]}),true);
  assert.equal(isTempReply("temp.scan",{ageDays:0},{...good,groups:[{...group,blockedByRunning:false}]}),true);
  assert.equal(isTempReply("temp.scan",{ageDays:2},good),false);
  assert.equal(isTempReply("temp.scan",{ageDays:7,path:row.path},good),false);
  for (const item of [
    {...good,rows:[{...row,category:"windowsUpdate"}]},
    {...good,groups:[{...group,canStage:false}]},
    {...good,groups:[{...group,eligibleBytes:"8"}]},
    {...good,groups:[{...group,quality:"unknown",bytes:"0"}]},
    {...good,groups:[{...group,blockedByRunning:"false"}]},
  ]) assert.equal(isTempReply("temp.scan",{ageDays:3},item),false);
  const system = {groups:[{category:"recycle",sourcePath:null,bytes:"0",quality:"complete",reason:null},
    {category:"deliveryOptimization",sourcePath:"C:/Windows/Cache",bytes:null,quality:"unknown",reason:"需系统权限"}]};
  assert.equal(isTempReply("temp.system.stats",{},system),true);
  assert.equal(isTempReply("temp.system.stats",{path:"C:/Windows"},system),false);
  assert.equal(isTempReply("temp.system.stats",{},{...system,rows:[row]}),false);
  assert.equal(isTempReply("temp.system.stats",{},{groups:[{...system.groups[1],bytes:"0"}]}),false);
  assert.equal(isTempReply("temp.system.settings",{},{opened:true}),true);
  assert.equal(isTempReply("temp.system.settings",{uri:"other"},{opened:true}),false);
});
