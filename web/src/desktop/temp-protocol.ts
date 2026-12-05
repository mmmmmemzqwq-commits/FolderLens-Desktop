import { isCleanupRisk, type CleanupRisk } from "./cleanup-protocol.ts";

export type TempAction = "stage" | "restore" | "purge";
export const TEMP_BATCH_LIMIT = 3500;
const TEMP_RECOVERY_LIST_LIMIT = 10_000;
const tempCategories = ["userTemp", "crashDumps", "thumbnails", "edgeCache", "chromeCache", "firefoxCache",
  "windowsReports", "shaderCaches", "appCaches", "developerCaches"] as const;
const systemCategories = ["recycle", "deliveryOptimization", "windowsUpdate"] as const;
export type TempCategory = typeof tempCategories[number];
export type TempSystemCategory = typeof systemCategories[number];
export type TempQuality = "complete" | "partial" | "unknown";
export type TempAgeDays = 0 | 1 | 3 | 7;
export type TempRow = { id: string; name: string; path: string; bytes: string; time: string; category?: TempCategory; riskMeta?: CleanupRisk };
export type TempGroup = {
  category: TempCategory; sourcePath: string; eligibleCount: number; eligibleBytes: string;
  bytes: string | null; quality: TempQuality; lockedCount: number; skippedCount: number;
  canStage: boolean; reason: string | null; riskMeta?: CleanupRisk; assessId?: string; blockedByRunning?: boolean;
};
export type TempSystemGroup = {
  category: TempSystemCategory; sourcePath: string | null; bytes: string | null; quality: TempQuality; reason: string | null; riskMeta?: CleanupRisk;
};
export type TempRows = { rows: TempRow[]; issue: string | null; groups?: TempGroup[] };
export type TempOutcome = Omit<TempRow, "time" | "category" | "riskMeta"> & {
  status: "success" | "skipped" | "unverified";
  detail: string;
};
export type TempBatch = {
  id: string;
  action: TempAction;
  time: string;
  items: TempOutcome[];
  selectedBytes: string;
  deltaBytes: string | null;
  measurementNote: string | null;
};

export type TempProtocol = {
  "temp.scan": [{ ageDays?: TempAgeDays }, TempRows];
  "temp.system.stats": [Record<string, never>, { groups: TempSystemGroup[] }];
  "temp.system.settings": [Record<string, never>, { opened: true }];
  "temp.list": [Record<string, never>, TempRows];
  "temp.history": [Record<string, never>, { batches: TempBatch[] }];
  "temp.clear": [Record<string, never>, { cleared: true }];
  "temp.prepare": [{ action: TempAction; ids: string[] }, { action: TempAction; ids: string[]; token: string }];
  "temp.cancel": [{ token: string }, { token: string; cancelled: boolean }];
  "temp.commit": [{ token: string }, { token: string; batch: TempBatch }];
};

const isObject = (data: unknown): data is Record<string, unknown> =>
  typeof data === "object" && data !== null && !Array.isArray(data);
const shape = (data: unknown, ...keys: string[]): data is Record<string, unknown> =>
  isObject(data) && Object.keys(data).length === keys.length && keys.every((key) => Object.hasOwn(data, key));
const riskShape = (data: unknown, ...keys: string[]): data is Record<string, unknown> =>
  shape(data, ...keys) || shape(data, ...keys, "riskMeta") && isCleanupRisk(data.riskMeta);
const text = (value: unknown): value is string => typeof value === "string" && value.length > 0;
const nullableText = (value: unknown): boolean => value === null || text(value);
const opaque = (value: unknown): value is string => typeof value === "string" && /^[0-9a-f]{32}$/.test(value);
const action = (value: unknown): value is TempAction => value === "stage" || value === "restore" || value === "purge";
const bytes = (value: unknown): value is string =>
  typeof value === "string" && /^(?:0|[1-9][0-9]{0,18})$/.test(value) && BigInt(value) <= 9223372036854775807n;
const signedBytes = (value: unknown): value is string =>
  bytes(value) || (typeof value === "string" && value.startsWith("-") && value !== "-0" && bytes(value.slice(1)));
const time = (value: unknown): boolean =>
  typeof value === "string" && /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,7})?(?:[+-]\d\d:\d\d|Z)$/.test(value) &&
  Number.isFinite(Date.parse(value));
const unique = (ids: readonly string[]): boolean => new Set(ids).size === ids.length;
const idList = (value: unknown): value is string[] =>
  Array.isArray(value) && value.length > 0 && value.length <= TEMP_BATCH_LIMIT && value.every(opaque) && unique(value);

function row(value: unknown): value is TempRow {
  return (riskShape(value, "id", "name", "path", "bytes", "time") ||
    (riskShape(value, "id", "name", "path", "bytes", "time", "category") && category(value.category))) &&
    opaque(value.id) && text(value.name) && text(value.path) && bytes(value.bytes) && time(value.time) &&
    (value.riskMeta === undefined || isCleanupRisk(value.riskMeta) && value.riskMeta.reversible === "stage" &&
      (value.category !== "developerCaches" || value.riskMeta.minRisk === "medium"));
}

function outcome(value: unknown): value is TempOutcome {
  return shape(value, "id", "name", "path", "bytes", "status", "detail") &&
    opaque(value.id) && text(value.name) && text(value.path) && bytes(value.bytes) && text(value.detail) &&
    (value.status === "success" || value.status === "skipped" || value.status === "unverified");
}

function batch(value: unknown): value is TempBatch {
  if (!(shape(value, "id", "action", "time", "items", "selectedBytes", "deltaBytes", "measurementNote") &&
    opaque(value.id) && action(value.action) && time(value.time) &&
    Array.isArray(value.items) && value.items.length > 0 && value.items.length <= TEMP_BATCH_LIMIT && value.items.every(outcome) &&
    unique(value.items.map((item) => item.id)) &&
    value.selectedBytes === value.items.reduce((sum, item) => sum + BigInt(item.bytes), 0n).toString())) return false;
  return value.action === "purge"
    ? (value.deltaBytes === null ? text(value.measurementNote) : signedBytes(value.deltaBytes) && value.measurementNote === null)
    : value.deltaBytes === null && value.measurementNote === null;
}

const category = (value: unknown): value is TempCategory => tempCategories.some(item => item === value);
const systemCategory = (value: unknown): value is TempSystemCategory => systemCategories.some(item => item === value);
const sumBytes = (value: unknown): value is string => typeof value === "string" && /^(?:0|[1-9]\d{0,28})$/u.test(value);
const count = (value: unknown): value is number => typeof value === "number" && Number.isSafeInteger(value) && value >= 0 && value <= 100000;
const measured = (value: unknown, quality: unknown) => quality === "unknown" ? value === null :
  (quality === "complete" || quality === "partial") && sumBytes(value);
const uniqueCategories = (rows: readonly { category: string }[]) => unique(rows.map(row => row.category));

function group(value: unknown): value is TempGroup {
  const keys = ["category", "sourcePath", "eligibleCount", "eligibleBytes", "bytes", "quality",
    "lockedCount", "skippedCount", "canStage", "reason"];
  if (!isObject(value)) return false;
  if (Object.hasOwn(value, "blockedByRunning")) {
    if (typeof value.blockedByRunning !== "boolean") return false;
    keys.push("blockedByRunning");
  }
  if (Object.hasOwn(value, "assessId")) {
    if (!opaque(value.assessId)) return false;
    keys.push("assessId");
  }
  return riskShape(value, ...keys) &&
    category(value.category) && typeof value.sourcePath === "string" && value.sourcePath.length <= 32767 &&
    count(value.eligibleCount) && count(value.lockedCount) && count(value.skippedCount) &&
    typeof value.canStage === "boolean" && (value.canStage || value.eligibleCount === 0) &&
    sumBytes(value.eligibleBytes) && (value.eligibleCount !== 0 || value.eligibleBytes === "0") &&
    measured(value.bytes, value.quality) &&
    (sumBytes(value.bytes) ? BigInt(value.bytes) >= BigInt(value.eligibleBytes) : value.eligibleCount === 0) &&
    nullableText(value.reason) && (value.riskMeta === undefined || isCleanupRisk(value.riskMeta) &&
      value.riskMeta.reversible === (value.canStage ? "stage" : "readonly") &&
      (value.category !== "developerCaches" || value.riskMeta.minRisk === "medium"));
}

function systemGroup(value: unknown): value is TempSystemGroup {
  return riskShape(value, "category", "sourcePath", "bytes", "quality", "reason") &&
    systemCategory(value.category) && nullableText(value.sourcePath) && measured(value.bytes, value.quality) && nullableText(value.reason) &&
    (value.riskMeta === undefined || isCleanupRisk(value.riskMeta) && value.riskMeta.reversible === "readonly");
}

function preview(data: unknown, allowGroups: boolean, rowLimit: number = TEMP_BATCH_LIMIT) {
  if (shape(data, "rows", "issue"))
    return Array.isArray(data.rows) && data.rows.length <= rowLimit && data.rows.every(row) &&
      unique(data.rows.map(item => item.id)) && nullableText(data.issue);
  if (!allowGroups || !shape(data, "rows", "issue", "groups") || !Array.isArray(data.rows) || data.rows.length > rowLimit ||
    !data.rows.every(row) || !unique(data.rows.map(item => item.id)) || !nullableText(data.issue) ||
    !Array.isArray(data.groups) || data.groups.length > tempCategories.length ||
    !data.groups.every(group) || !uniqueCategories(data.groups) ||
    !unique([...data.rows.map(item => item.id), ...data.groups.flatMap(item => item.assessId ? [item.assessId] : [])])) return false;
  const totals = new Map<TempCategory,{count:number;bytes:bigint}>();
  for (const item of data.rows) {
    if (!item.category) return false;
    const total = totals.get(item.category) ?? { count: 0, bytes: 0n };
    total.count++;
    total.bytes += BigInt(item.bytes);
    totals.set(item.category, total);
  }
  const groups = data.groups as TempGroup[];
  return [...totals.keys()].every(key => groups.some(group => group.category === key)) &&
    groups.every(group => (totals.get(group.category)?.count ?? 0) === group.eligibleCount &&
      (totals.get(group.category)?.bytes ?? 0n).toString() === group.eligibleBytes);
}

export function isTempReply(op: string, args: unknown, data: unknown): boolean {
  switch (op) {
    case "temp.scan":
      return (shape(args) || (shape(args, "ageDays") && (args.ageDays === 0 || args.ageDays === 1 || args.ageDays === 3 || args.ageDays === 7))) &&
        preview(data, true);
    case "temp.list":
      return shape(args) && preview(data, false, TEMP_RECOVERY_LIST_LIMIT);
    case "temp.system.stats":
      return shape(args) && shape(data, "groups") && Array.isArray(data.groups) && data.groups.length <= systemCategories.length &&
        data.groups.every(systemGroup) && uniqueCategories(data.groups);
    case "temp.system.settings":
      return shape(args) && shape(data, "opened") && data.opened === true;
    case "temp.history":
      return shape(args) && shape(data, "batches") && Array.isArray(data.batches) &&
        data.batches.every(batch) && unique(data.batches.map((item) => item.id));
    case "temp.clear":
      return shape(args) && shape(data, "cleared") && data.cleared === true;
    case "temp.prepare":
      return shape(args, "action", "ids") && action(args.action) && idList(args.ids) &&
        shape(data, "action", "ids", "token") && data.action === args.action && opaque(data.token) &&
        idList(data.ids) && data.ids.length === args.ids.length &&
        args.ids.every((id, index) => (data.ids as string[])[index] === id);
    case "temp.cancel":
      return shape(args, "token") && opaque(args.token) && shape(data, "token", "cancelled") &&
        data.token === args.token && typeof data.cancelled === "boolean";
    case "temp.commit":
      return shape(args, "token") && opaque(args.token) && shape(data, "token", "batch") &&
        data.token === args.token && batch(data.batch);
    default:
      return false;
  }
}
