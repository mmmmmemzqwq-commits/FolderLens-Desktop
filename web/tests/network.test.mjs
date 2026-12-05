import assert from "node:assert/strict";
import test from "node:test";
import { isNetworkReply } from "../src/desktop/network-protocol.ts";
import { buildNetworkSeries } from "../src/desktop/network-values.ts";

const viewId = "a".repeat(32);
const id = "b".repeat(32);
const frame = {
  viewId, mode: "tcp", upBps: 0, downBps: null, machineTrend: [
    { ageSeconds: 2, upBps: null, downBps: null },
    { ageSeconds: 0, upBps: 0, downBps: null },
  ], machineNote: "合成", appsNote: "合成", rows: [
    { id, pid: 10, name: "test.exe", upBps: null, downBps: null, tcpConnections: 3, trend: [] },
  ],
};

test("network replies bind the view/row and distinguish truthful zero from TCP-only unknown", () => {
  assert.equal(isNetworkReply("network.sample", { viewId }, frame), true);
  assert.equal(isNetworkReply("network.sample", { viewId: id }, frame), false);
  assert.equal(isNetworkReply("network.sample", { viewId }, { ...frame, upBps: -1 }), false);
  assert.equal(isNetworkReply("network.sample", { viewId }, { ...frame, rows: [{ ...frame.rows[0], upBps: 0 }] }), false);
  assert.equal(isNetworkReply("network.sample", { viewId }, { ...frame, rows: [...frame.rows, ...frame.rows] }), false);
  assert.equal(isNetworkReply("network.sample", { viewId }, { ...frame, mode: "unavailable" }), false);
  assert.equal(isNetworkReply("network.inspect", { viewId, id }, { viewId, id, canOpen: true, message: "" }), true);
  assert.equal(isNetworkReply("network.inspect", { viewId, id }, { viewId, id: viewId, canOpen: true, message: "" }), false);
  assert.equal(isNetworkReply("network.copy", { viewId, id, field: "summary" },
    { viewId, id, field: "pid", copied: true, message: "已复制" }), false);
});

test("age above 60 seconds, reversed time, infinite rates and negative counts are invalid", () => {
  const first = frame.machineTrend[0];
  assert.equal(isNetworkReply("network.start", { viewId }, { ...frame, machineTrend: [{ ...first, ageSeconds: 61 }] }), false);
  assert.equal(isNetworkReply("network.start", { viewId }, { ...frame, machineTrend: [...frame.machineTrend].reverse() }), false);
  assert.equal(isNetworkReply("network.start", { viewId }, { ...frame, upBps: Infinity }), false);
  assert.equal(isNetworkReply("network.start", { viewId }, { ...frame, rows: [{ ...frame.rows[0], tcpConnections: -1 }] }), false);
});

test("chart uses real age and breaks per direction without treating an isolated zero as missing", () => {
  const input = [
    { ageSeconds: 13, upBps: 30, downBps: 40 },
    { ageSeconds: 12, upBps: null, downBps: 0 },
    { ageSeconds: 11, upBps: 0, downBps: null },
    { ageSeconds: 4.5, upBps: 10, downBps: 5 },
    { ageSeconds: 3.5, upBps: 20, downBps: 25 },
  ];
  assert.deepEqual(buildNetworkSeries(input, "downBps"), [
    [{ ageSeconds: 13, bps: 40 }, { ageSeconds: 12, bps: 0 }],
    [{ ageSeconds: 4.5, bps: 5 }, { ageSeconds: 3.5, bps: 25 }],
  ]);
  assert.deepEqual(buildNetworkSeries(input, "upBps"), [
    [{ ageSeconds: 13, bps: 30 }], [{ ageSeconds: 11, bps: 0 }],
    [{ ageSeconds: 4.5, bps: 10 }, { ageSeconds: 3.5, bps: 20 }],
  ]);
});

test("adapter, cumulative and elevation messages keep exact process/view boundaries", () => {
  const adapterId = "d".repeat(32);
  const token = "e".repeat(32);
  const since = "2026-12-01T12:00:00.000Z";
  const adapters = [{ id: adapterId, name: "虚拟网卡", isVirtual: true }];
  const row = { ...frame.rows[0], sessionUpBytes: "9007199254740993", sessionDownBytes: "0", observedSince: since };
  const traffic = { ...frame, mode: "traffic", rows: [row], adapters, adapterId, canRequestElevation: false };
  assert.equal(isNetworkReply("network.adapter", { viewId, adapterId }, traffic), true);
  assert.equal(isNetworkReply("network.sample", { viewId }, { ...traffic,
    rows: [{ ...row, sessionUpBytes: null, sessionDownBytes: null }] }), true, "a first sample can give the start time but neither delta");
  assert.equal(isNetworkReply("network.adapter", { viewId, adapterId: null }, traffic), false);
  assert.equal(isNetworkReply("network.sample", { viewId }, { ...traffic, adapters: [...adapters, ...adapters] }), false);
  for (const patch of [
    { sessionUpBytes: "09" }, { sessionUpBytes: 9007199254740993 }, { observedSince: null }, { observedSince: "2026-12-01" },
  ]) assert.equal(isNetworkReply("network.sample", { viewId }, { ...traffic, rows: [{ ...row, ...patch }] }), false);
  assert.equal(isNetworkReply("network.sample", { viewId }, { ...traffic, mode: "tcp" }), false);
  assert.equal(isNetworkReply("network.sample", { viewId }, { ...traffic, canRequestElevation: true }), false);
  assert.equal(isNetworkReply("network.prepareRates", { viewId }, { viewId, token }), true);
  assert.equal(isNetworkReply("network.prepareRates", { viewId, command: "no" }, { viewId, token }), false);
  assert.equal(isNetworkReply("network.enableRates", { viewId, token }, { viewId, state: "cancelled", message: "已取消" }), true);
  assert.equal(isNetworkReply("network.enableRates", { viewId, token }, { viewId, state: "started", message: "已启动", process: 1 }), false);
  const restricted = { viewId, state: "unavailable", message: "位置未通过保护校验，未请求管理员授权。", reason: "untrustedLocation" };
  assert.equal(isNetworkReply("network.enableRates", { viewId, token }, restricted), true);
  for (const patch of [{ reason: "other" }, { reason: null }, { state: "cancelled" }, { state: "started" }, { path: "no" }]) {
    assert.equal(isNetworkReply("network.enableRates", { viewId, token }, { ...restricted, ...patch }), false);
  }
  assert.equal(isNetworkReply("network.enableRates", { viewId, token, reason: "untrustedLocation" }, restricted), false);
});

test("prechecked installation reason only describes a TCP snapshot without an elevation offer", () => {
  const blocked = { ...frame, canRequestElevation: false, elevationReason: "untrustedLocation" };
  assert.equal(isNetworkReply("network.start", { viewId }, blocked), true);
  const { canRequestElevation, ...withoutOffer } = blocked;
  assert.equal(isNetworkReply("network.sample", { viewId }, withoutOffer), true);
  assert.equal(isNetworkReply("network.adapter", { viewId, adapterId: null }, { ...blocked, adapterId: null }), true);
  assert.equal(isNetworkReply("network.start", { viewId }, frame), true, "legacy TCP snapshot without the field still works");
  const illegal = [
    { mode: "traffic" }, { mode: "unavailable", rows: [] }, { canRequestElevation: true },
    { elevationReason: "other" }, { elevationReason: null }, { elevationReason: 1 }, { elevationReason: undefined },
  ];
  for (const patch of illegal) assert.equal(isNetworkReply("network.sample", { viewId }, { ...blocked, ...patch }), false,
    "illegal precheck combination " + JSON.stringify(patch));
});

test("all six columns sort both ways with unknown-last, adaptive defaults and exact cumulative bytes", async () => {
  const { orderNetworkRows, filterNetworkRows, networkTotalBytes, nearestNetworkPoint } = await import("../src/desktop/network-values.ts");
  const names = rows => rows.map(row => row.name);
  const rows = [
    { ...frame.rows[0], name: "C Unknown", pid: 7, tcpConnections: null },
    { ...frame.rows[0], name: "B Large", pid: 20, tcpConnections: 1, upBps: 3, downBps: 0,
      sessionUpBytes: "9007199254740993", sessionDownBytes: "1" },
    { ...frame.rows[0], name: "A Small", pid: 13, tcpConnections: 9, upBps: 0, downBps: 5,
      sessionUpBytes: "9007199254740992", sessionDownBytes: "1" },
    { ...frame.rows[0], name: "D Partial", pid: 22, tcpConnections: 0, upBps: 50, downBps: null,
      sessionUpBytes: "50", sessionDownBytes: null },
  ];
  assert.equal(networkTotalBytes(rows[1]), 9007199254740994n);
  assert.equal(networkTotalBytes(rows[3]), null);
  assert.deepEqual(names(orderNetworkRows(rows, "traffic", null)), ["A Small", "B Large", "C Unknown", "D Partial"]);
  assert.deepEqual(names(orderNetworkRows(rows, "tcp", null)), ["A Small", "B Large", "D Partial", "C Unknown"]);
  for (const key of ["down", "up", "total", "tcp", "pid", "name"]) {
    const asc = orderNetworkRows(rows, "traffic", { key, direction: "ascending" });
    const desc = orderNetworkRows(rows, "traffic", { key, direction: "descending" });
    assert.notDeepEqual(names(asc), names(desc), key);
    if (key !== "name" && key !== "pid") assert.equal(desc.at(-1).name, asc.at(-1).name, key + " keeps unknown values at the end");
  }
  assert.equal(orderNetworkRows(rows, "traffic", { key: "total", direction: "descending" })[0].name, "B Large");
  assert.deepEqual(names(filterNetworkRows(rows, " large ")), ["B Large"]);
  assert.deepEqual(names(filterNetworkRows(rows, "13")), ["A Small"]);
  const points = [{ ageSeconds: 9, upBps: 0, downBps: null }, { ageSeconds: 2, upBps: null, downBps: 4 }];
  assert.equal(nearestNetworkPoint(points, 5), null, "must not invent values across a gap");
  assert.equal(nearestNetworkPoint(points, 8.9)?.upBps, 0);
});
