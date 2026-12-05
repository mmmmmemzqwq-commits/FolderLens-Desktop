export type CleanupRisk = {
  minRisk: "low" | "medium" | "high";
  reversible: "stage" | "recycle" | "toggle" | "permanent" | "readonly";
  localWhatIsIt: string; localWhyRisk: string; localImpact: string; localRecommendation: string;
};

export const CLEANUP_DOWNLOAD_BATCH_LIMIT = 64;
export const cleanupAdvisorIds = ["wechat", "wechatNew", "qq"] as const;
export type CleanupDownload = { id: string; name: string; path: string; bytes: string; time: string; riskMeta?: CleanupRisk };
export type CleanupDownloadResult = { id: string; status: "success" | "skipped" | "unverified"; detail: string };
export type CleanupAdvisor = { id: typeof cleanupAdvisorIds[number]; path: string | null; bytes: string | null;
  quality: "complete" | "partial" | "unknown"; reason: string | null; riskMeta?: CleanupRisk; assessId?: string };
export type CleanupRecycle = { count: number | null; bytes: string | null };
export type CleanupRecycleResult = { token: string; completed: boolean; deltaBytes: string | null; message: string };

export type CleanupProtocol = {
  "cleanup.downloads.list": [Record<string, never>, { rows: CleanupDownload[]; issue: string | null }];
  "cleanup.downloads.prepare": [{ ids: string[] }, { token: string; ids: string[] }];
  "cleanup.downloads.commit": [{ token: string }, { token: string; items: CleanupDownloadResult[] }];
  "cleanup.recycle.stats": [Record<string, never>, CleanupRecycle];
  "cleanup.recycle.prepare": [Record<string, never>, { token: string }];
  "cleanup.recycle.commit": [{ token: string }, CleanupRecycleResult];
  "cleanup.advisor.list": [Record<string, never>, { rows: CleanupAdvisor[] }];
  "cleanup.cancel": [{ token: string }, { token: string; cancelled: boolean }];
};

function shape(data: unknown, ...keys: string[]): data is Record<string, unknown> {
  return typeof data === "object" && data !== null && !Array.isArray(data) && Object.keys(data).length === keys.length &&
    keys.every(key => Object.hasOwn(data, key));
}
const shortText = (value: unknown): value is string => typeof value === "string" && value.length > 0 && value.length <= 1024;
const nullableText = (value: unknown) => value === null || shortText(value);
const opaque = (value: unknown): value is string => typeof value === "string" && /^[a-f\d]{32}$/u.test(value);
const exactBytes = (value: unknown): value is string => typeof value === "string" && /^(?:0|[1-9]\d{0,28})$/u.test(value);
const signedBytes = (value: unknown) => exactBytes(value) || typeof value === "string" && value[0] === "-" && value !== "-0" && exactBytes(value.slice(1));
const time = (value: unknown) => typeof value === "string" && /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,7})?(?:Z|[+-]\d\d:\d\d)$/u.test(value) && Number.isFinite(Date.parse(value));
const path = (value: unknown): value is string => typeof value === "string" && value.length <= 32767 && /^[a-z]:\\[^\\/:*?"<>|\u0000-\u001f]+(?:\\[^\\/:*?"<>|\u0000-\u001f]+)*$/iu.test(value) &&
  value.slice(3).split("\\").every(part => part !== "." && part !== "..");
const unique = (list: readonly string[]) => new Set(list).size === list.length;
const ids = (value: unknown): value is string[] => Array.isArray(value) && value.length > 0 &&
  value.length <= CLEANUP_DOWNLOAD_BATCH_LIMIT && value.every(opaque) && unique(value);

export function isCleanupRisk(value: unknown): value is CleanupRisk {
  return shape(value, "minRisk", "reversible", "localWhatIsIt", "localWhyRisk", "localImpact", "localRecommendation") &&
    (value.minRisk === "low" || value.minRisk === "medium" || value.minRisk === "high") &&
    ["stage", "recycle", "toggle", "permanent", "readonly"].some(kind => kind === value.reversible) &&
    [value.localWhatIsIt, value.localWhyRisk, value.localImpact, value.localRecommendation].every(shortText);
}

function withRisk(value: unknown, ...keys: string[]): value is Record<string, unknown> {
  return shape(value, ...keys) || shape(value, ...keys, "riskMeta") && isCleanupRisk(value.riskMeta);
}
function download(value: unknown): value is CleanupDownload {
  return withRisk(value, "id", "name", "path", "bytes", "time") && opaque(value.id) && shortText(value.name) &&
    /\.(exe|msi|msix|iso|cab)$/iu.test(value.name) && path(value.path) && value.path.endsWith("\\" + value.name) &&
    exactBytes(value.bytes) && time(value.time) && (value.riskMeta === undefined ||
      isCleanupRisk(value.riskMeta) && value.riskMeta.minRisk === "medium" && value.riskMeta.reversible === "recycle");
}
function downloadResult(value: unknown): value is CleanupDownloadResult {
  return shape(value, "id", "status", "detail") && opaque(value.id) && shortText(value.detail) &&
    (value.status === "success" || value.status === "skipped" || value.status === "unverified");
}
function advisor(value: unknown): value is CleanupAdvisor {
  const keys = ["id", "path", "bytes", "quality", "reason"];
  return (withRisk(value, ...keys) || withRisk(value, ...keys, "assessId") && opaque(value.assessId)) &&
    cleanupAdvisorIds.some(id => id === value.id) &&
    nullableText(value.reason) && (value.riskMeta === undefined ||
      isCleanupRisk(value.riskMeta) && value.riskMeta.minRisk === "high" && value.riskMeta.reversible === "readonly") &&
    (value.quality === "unknown" ? value.path === null && value.bytes === null :
      exactBytes(value.bytes) && (value.quality === "complete" ? path(value.path) :
        value.quality === "partial" && (path(value.path) || value.path === null && shortText(value.reason))));
}

export function isCleanupReply(op: string, args: unknown, data: unknown): boolean {
  switch (op) {
    case "cleanup.downloads.list":
      return shape(args) && shape(data, "rows", "issue") && Array.isArray(data.rows) && data.rows.length <= 200 &&
        data.rows.every(download) && unique(data.rows.map(row => row.id)) && nullableText(data.issue);
    case "cleanup.downloads.prepare":
      return shape(args, "ids") && ids(args.ids) && shape(data, "token", "ids") && opaque(data.token) && ids(data.ids) &&
        data.ids.length === args.ids.length && (data.ids as string[]).every((id, index) => id === (args.ids as string[])[index]);
    case "cleanup.downloads.commit":
      return shape(args, "token") && opaque(args.token) && shape(data, "token", "items") && data.token === args.token &&
        Array.isArray(data.items) && data.items.length > 0 && data.items.length <= CLEANUP_DOWNLOAD_BATCH_LIMIT &&
        data.items.every(downloadResult) && unique(data.items.map(row => row.id));
    case "cleanup.recycle.stats":
      return shape(args) && shape(data, "count", "bytes") && (data.count === null ? data.bytes === null :
        typeof data.count === "number" && Number.isSafeInteger(data.count) && data.count >= 0 && exactBytes(data.bytes));
    case "cleanup.recycle.prepare":
      return shape(args) && shape(data, "token") && opaque(data.token);
    case "cleanup.recycle.commit":
      return shape(args, "token") && opaque(args.token) && shape(data, "token", "completed", "deltaBytes", "message") &&
        data.token === args.token && typeof data.completed === "boolean" && shortText(data.message) &&
        (data.deltaBytes === null || signedBytes(data.deltaBytes));
    case "cleanup.cancel":
      return shape(args, "token") && opaque(args.token) && shape(data, "token", "cancelled") &&
        data.token === args.token && typeof data.cancelled === "boolean";
    case "cleanup.advisor.list":
      return shape(args) && shape(data, "rows") && Array.isArray(data.rows) && data.rows.length === cleanupAdvisorIds.length &&
        data.rows.every(advisor) && data.rows.every((row, index) => row.id === cleanupAdvisorIds[index]) &&
        unique(data.rows.flatMap(row => row.assessId ? [row.assessId] : []));
    default: return false;
  }
}
