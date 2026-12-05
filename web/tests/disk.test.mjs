import assert from "node:assert/strict";
import test from "node:test";
import { RequestLane, CancelledByHostError } from "../src/desktop/request-lane.ts";
import { filterDiskRows, formatDiskBytes, formatExactDiskBytes, rankDiskRows } from "../src/desktop/disk-values.ts";
import { createDesktopBridge, DESKTOP_URL } from "../src/desktop/bridge.ts";

const fixturePath = "D:\\a";
const page = { scanId: "scan-a", rootPath: fixturePath, path: fixturePath, rows: [], notice: "", volumeFreeBytes: null, volumeTotalBytes: null };
function fixture() {
  const sent = [];
  const handlers = new Set();
  const emit = (data) => { handlers.forEach((h) => h({ data })); };
  const bridge = createDesktopBridge(DESKTOP_URL, {
    addEventListener: (_, callback) => handlers.add(callback),
    removeEventListener: (_, callback) => handlers.delete(callback),
    postMessage: (message) => sent.push(message),
  });
  const changes = [];
  const lane = new RequestLane(bridge, (state) => changes.push(state));
  return { sent, emit, changes, lane };
}

test("scan dismissal waits for a positive matching cancellation and late results cannot claim the next scan", async () => {
  const f = fixture();
  const previous = f.lane.run("disk.scan", { path: fixturePath }, { label: "正在扫描", path: fixturePath, cancellable: true });
  const first = f.sent.at(-1);
  const stopped = assert.rejects(previous, CancelledByHostError);
  const cancel = f.lane.cancel();
  const cancelCall = f.sent.at(-1);
  assert.deepEqual(cancelCall.args, { requestId: first.id });
  assert.equal(f.changes.at(-1).phase, "cancelling");
  f.emit({ v: 1, id: first.id, kind: "ok", data: page });
  await Promise.resolve();
  assert.equal(f.changes.at(-1).phase, "cancelling");
  f.emit({ v: 1, id: cancelCall.id, kind: "ok", data: { cancelled: true } });
  await cancel;
  await stopped;
  const next = f.lane.run("disk.scan", { path: fixturePath }, { label: "正在扫描", path: fixturePath, cancellable: true });
  const newId = f.sent.at(-1).id;
  f.emit({ v: 1, id: first.id, kind: "progress", message: "过期" });
  assert.equal(f.changes.at(-1).progress, null);
  f.emit({ v: 1, id: newId, kind: "ok", data: { ...page, scanId: "scan-b" } });
  assert.equal((await next).scanId, "scan-b");
});

test("negative cancellation keeps a completed result and overlapping commands do not send", async () => {
  const f = fixture();
  const running = f.lane.run("disk.scan", { path: fixturePath }, { label: "正在扫描", path: fixturePath, cancellable: true });
  assert.equal(f.lane.run("disk.scan", { path: "E:\\b" }, { label: "正在扫描" }), null);
  const id = f.sent[0].id;
  const cancel = f.lane.cancel();
  f.emit({ v: 1, id, kind: "ok", data: page });
  f.emit({ v: 1, id: f.sent.at(-1).id, kind: "ok", data: { cancelled: false } });
  await cancel;
  assert.equal((await running).scanId, "scan-a");
});

test("decimal formatting truncates exact bytes; signed differences and lower bounds never use lossy Number", () => {
  assert.equal(formatDiskBytes("2097152", { signed: true, unit: "decimal" }), "+2.09 MB");
  assert.equal(formatDiskBytes("-2097152", { signed: true, unit: "decimal" }), "-2.09 MB");
  assert.equal(formatDiskBytes("0", { quality: "partial" }), "至少 0 B");
  assert.equal(formatDiskBytes("100", { quality: "unknown" }), "未知");
  assert.equal(formatDiskBytes(null), "未知");
  assert.equal(formatExactDiskBytes("9007199254740993"), "9,007,199,254,740,993 字节");
  assert.equal(formatExactDiskBytes("2097152", { signed: true }), "+2,097,152 字节");
});

test("binary default matches Windows, while both modes keep exact signed bytes and lower bounds", () => {
  assert.equal(formatDiskBytes("2097152", { signed: true }), "+2.00 MB");
  assert.equal(formatDiskBytes("-2097152", { signed: true, unit: "binary" }), "-2.00 MB");
  assert.equal(formatDiskBytes("1073741824", { quality: "partial" }), "至少 1.00 GB");
  assert.equal(formatDiskBytes("1000000", { quality: "partial" }), "至少 976.56 KB");
  assert.equal(formatDiskBytes("1000000", { quality: "partial", unit: "decimal" }), "至少 1.00 MB");
  assert.equal(formatDiskBytes("1023"), "1023 B");
  assert.equal(formatDiskBytes("1024"), "1.00 KB");
  assert.equal(formatDiskBytes("9007199254740993", { quality: "unknown" }), "未知");
  assert.equal(formatExactDiskBytes("-2097152", { signed: true }), "-2,097,152 字节");
});

test("size filter matches the labeled threshold in each mode using exact bytes", () => {
  const rows = [
    { name: "decimal boundary", bytes: "10000000" }, { name: "below binary", bytes: "10485759" },
    { name: "binary boundary", bytes: "10485760" }, { name: "unknown", bytes: null },
  ];
  assert.deepEqual(filterDiskRows(rows, "", "10000000", "decimal"), rows.slice(0, 3));
  assert.deepEqual(filterDiskRows(rows, "", "10000000", "binary"), [rows[2]]);
});

test("rank keeps unknown rows below known exact bytes without coercing either into floating point", () => {
  const lower = { id: "lower", bytes: "9007199254740992", quality: "complete" };
  const greater = { id: "greater", bytes: "9007199254740993", quality: "partial" };
  const unavailable = { id: "unavailable", bytes: null, quality: "unknown" };
  const zero = { id: "zero", bytes: "0", quality: "complete" };
  const source = [lower, unavailable, greater, zero];
  assert.deepEqual(rankDiskRows(source).map((r) => r.id), ["greater", "lower", "zero", "unavailable"]);
  assert.equal(source[0], lower);
});

test("positive ack does not free the lane before the original terminal response", async () => {
  const f = fixture();
  const running = f.lane.run("disk.scan", { path: fixturePath }, { label: "正在扫描", path: fixturePath, cancellable: true });
  const originalId = f.sent[0].id;
  const stopped = assert.rejects(running, CancelledByHostError);
  const cancel = f.lane.cancel();
  f.emit({ v: 1, id: f.sent[1].id, kind: "ok", data: { cancelled: true } });
  await cancel;
  assert.equal(f.changes.at(-1).phase, "draining");
  assert.equal(f.lane.run("disk.scan", { path: fixturePath }, { label: "正在扫描" }), null);
  f.emit({ v: 1, id: originalId, kind: "error", message: "已取消本次操作。" });
  await stopped;
  assert.equal(f.changes.at(-1), null);
});
