import assert from "node:assert/strict";
import test from "node:test";
import { isMaintenanceReply } from "../src/desktop/maintenance-protocol.ts";

const token = "9".repeat(32), wrongToken = "a".repeat(32);
const requestId = "cbe990a9-c714-4b6b-94ea-09c75608edf8";
const status = {
  component: { estimatedBytes: "1100000001", recommended: true },
  compactOs: "unknown",
  hibernate: { state: "present", bytes: "1342177280", battery: "present", mode: "full" },
};

test("maintenance prepare takes only the known operation enum, never executable paths or arguments", () => {
  const operation = "winsxs.cleanup";
  assert.ok(isMaintenanceReply("maintenance.prepare", { operation }, { operation, token }));
  for (const args of [{ operation, args: ["/ResetBase"] }, { operation, path: "C:\\somewhere" },
    { operation: "winsxs.resetBase" }, { operation: "compactos.query" }, { operation: "update.delivery" }])
    assert.equal(isMaintenanceReply("maintenance.prepare", args, { ...args, token }), false);
  assert.equal(isMaintenanceReply("maintenance.prepare", { operation }, { operation: "hibernate.off", token }), false);
});

test("maintenance readonly requests preserve unknown and reject autostart or caller paths", () => {
  const operation = "hibernate.status";
  assert.ok(isMaintenanceReply("maintenance.query", { operation }, { operation, status }));
  const unknown = { component: { estimatedBytes: null, recommended: null }, compactOs: "unknown",
    hibernate: { state: "unknown", bytes: null, battery: "unknown", mode: "unknown" } };
  assert.ok(isMaintenanceReply("maintenance.query", { operation }, { operation, status: unknown }));
  for (const hibernate of [{ state: "unknown", bytes: "0", battery: "unknown", mode: "unknown" },
    { state: "absent", bytes: "0", battery: "absent", mode: "none" }, { state: "present", bytes: "100", battery: true, mode: "unknown" },
    { state: "present", bytes: "18446744073709551616", battery: "present", mode: "full" },
    { state: "present", bytes: "5", battery: "present", mode: "none" },
    { state: "absent", bytes: null, battery: "present", mode: "reduced" },
    { state: "unknown", bytes: null, battery: "present", mode: "full" }])
    assert.equal(isMaintenanceReply("maintenance.query", { operation }, { operation, status: { ...status, hibernate } }), false);
  assert.equal(isMaintenanceReply("maintenance.query", { operation, path: "C:\\hiberfil.sys" }, { operation, status }), false);
  assert.equal(isMaintenanceReply("maintenance.query", { operation: "winsxs.analyze" }, { operation: "winsxs.analyze", status }), false);
  assert.equal(isMaintenanceReply("maintenance.query", { operation }, { operation: "compactos.query", status }), false);
});

test("maintenance results use the issued token, precise signed net deltas and no process output", () => {
  const response = { token, operation: "compactos.disable", outcome: "completed", status: { ...status, compactOs: "disabled" },
    deltaBytes: "-9007199254740993", exitCode: 0 };
  assert.ok(isMaintenanceReply("maintenance.commit", { token }, response));
  const rejected = [{ ...response, token: wrongToken }, { ...response, status: { ...status, compactOs: true } },
    { ...response, deltaBytes: "-0" }, { ...response, deltaBytes: "+5" }, { ...response, outcome: "success" },
    { ...response, exitCode: 2 ** 32 }, { ...response, stdout: "untrusted output" },
    { ...response, operation: "hibernate.status" }];
  for (const result of rejected) assert.equal(isMaintenanceReply("maintenance.commit", { token }, result), false);
  assert.equal(isMaintenanceReply("maintenance.commit", { token, confirmed: true }, response), false);
  assert.ok(isMaintenanceReply("maintenance.commit", { token }, {
    ...response, outcome: "cancelled", deltaBytes: null, exitCode: null,
  }));
});

test("maintenance never reports completed from an inconsistent or unverified state", () => {
  const committed = (operation, observed, exitCode = 0, outcome = "completed") => isMaintenanceReply("maintenance.commit", { token }, {
    token, operation, outcome, status: observed, deltaBytes: null, exitCode,
  });
  assert.ok(committed("winsxs.analyze", status));
  assert.equal(committed("winsxs.analyze", { ...status, component: { estimatedBytes: null, recommended: null } }), false);
  assert.equal(committed("winsxs.analyze", { ...status, component: { estimatedBytes: "5", recommended: null } }), false);
  assert.ok(committed("winsxs.analyze", { ...status, component: { estimatedBytes: "5", recommended: null } }, 0, "unverified"));
  assert.equal(committed("compactos.disable", status), false);
  assert.equal(committed("compactos.disable", { ...status, compactOs: "enabled" }), false);
  assert.equal(committed("hibernate.off", status), false);
  assert.equal(committed("hibernate.reduced", status), false, "presence alone cannot establish reduced mode");
  assert.ok(committed("hibernate.reduced", status, 0, "unverified"));
  assert.ok(committed("hibernate.reduced", { ...status, hibernate: { ...status.hibernate, mode: "reduced" } }));
  assert.equal(committed("winsxs.cleanup", status, 87), false);
  assert.ok(committed("winsxs.cleanup", status));
});

test("WinSxS can explain an untrusted helper install without an exit code or disk delta", () => {
  const response = { token, operation: "winsxs.analyze", outcome: "untrustedLocation", status, deltaBytes: null, exitCode: null };
  assert.ok(isMaintenanceReply("maintenance.commit", { token }, response));
  assert.equal(isMaintenanceReply("maintenance.commit", { token }, { ...response, operation: "winsxs.cleanup" }), false);
  assert.equal(isMaintenanceReply("maintenance.commit", { token }, { ...response, exitCode: 0 }), false);
  assert.equal(isMaintenanceReply("maintenance.commit", { token }, { ...response, deltaBytes: "0" }), false);
});

test("cancelling a grant and stopping an active waiter accept disjoint IDs and strict replies", () => {
  assert.ok(isMaintenanceReply("maintenance.cancel", { token }, { token, cancelled: true }));
  assert.equal(isMaintenanceReply("maintenance.cancel", { token: requestId }, { token: requestId, cancelled: true }), false);
  assert.ok(isMaintenanceReply("maintenance.stopWaiting", { requestId }, { stopped: true }));
  assert.equal(isMaintenanceReply("maintenance.stopWaiting", { requestId: token }, { stopped: true }), false);
  assert.equal(isMaintenanceReply("maintenance.stopWaiting", { requestId, kill: true }, { stopped: true }), false);
});
