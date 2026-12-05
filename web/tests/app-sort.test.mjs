import test from "node:test";
import assert from "node:assert/strict";
import { sortApplications } from "../src/desktop/app-sort.ts";

test("uninstall sorts exact sizes and calendar dates with unknown last in both directions", () => {
  const unknown = { id: "u", name: "Unknown", sizeBytes: null, installDate: null };
  const a = { id: "a", name: "Alpha", sizeBytes: "9007199254740992", installDate: "2025-12-31" };
  const b = { id: "b", name: "Beta", sizeBytes: "9007199254740993", installDate: "2026-01-01" };
  for (const key of ["sizeBytes", "installDate"]) {
    assert.deepEqual(sortApplications([b, unknown, a], key, "ascending").map(x => x.id), ["a", "b", "u"]);
    assert.deepEqual(sortApplications([a, unknown, b], key, "descending").map(x => x.id), ["b", "a", "u"]);
  }
  assert.deepEqual(sortApplications([a, b, unknown], "name", "descending").map(x => x.id), ["u", "b", "a"]);
});
