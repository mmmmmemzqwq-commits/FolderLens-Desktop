export type NetworkMode = "traffic" | "tcp" | "unavailable";
export type NetworkPoint = { ageSeconds: number; upBps: number | null; downBps: number | null };
export type NetworkAdapter = { id: string; name: string; isVirtual: boolean };
export type NetworkRow = {
  id: string;
  pid: number;
  name: string;
  upBps: number | null;
  downBps: number | null;
  tcpConnections: number | null;
  trend: NetworkPoint[];
  sessionUpBytes?: string | null;
  sessionDownBytes?: string | null;
  observedSince?: string | null;
};
type ViewArgs = { viewId: string };
type RowArgs = ViewArgs & { id: string };
export type NetworkCopyField = "name" | "pid" | "summary";
type CopyArgs = RowArgs & { field: NetworkCopyField };
export type NetworkSnapshot = ViewArgs & {
  mode: NetworkMode;
  upBps: number | null;
  downBps: number | null;
  machineTrend: NetworkPoint[];
  machineNote: string;
  appsNote: string;
  rows: NetworkRow[];
  canRequestElevation?: boolean;
  elevationReason?: "untrustedLocation";
  elevationNote?: string;
  adapters?: NetworkAdapter[];
  adapterId?: string | null;
};
export type NetworkEnableResult = ViewArgs & { message: string } & (
  { state: "started" | "cancelled"; reason?: never } | { state: "unavailable"; reason?: "untrustedLocation" }
);

export type NetworkProtocol = {
  "network.start": [ViewArgs, NetworkSnapshot];
  "network.sample": [ViewArgs, NetworkSnapshot];
  "network.adapter": [ViewArgs & { adapterId: string | null }, NetworkSnapshot];
  "network.prepareRates": [ViewArgs, ViewArgs & { token: string | null }];
  "network.enableRates": [ViewArgs & { token: string }, NetworkEnableResult];
  "network.stop": [ViewArgs, ViewArgs & { stopped: boolean }];
  "network.inspect": [RowArgs, RowArgs & { canOpen: boolean; message: string }];
  "network.openFolder": [RowArgs, RowArgs & { opened: boolean; message: string }];
  "network.copy": [CopyArgs, CopyArgs & { copied: boolean; message: string }];
};

const object = (value: unknown): value is Record<string, unknown> =>
  typeof value === "object" && value !== null && !Array.isArray(value);
const isId = (value: unknown): value is string => typeof value === "string" && /^[a-f0-9]{32}$/.test(value);
const isText = (value: unknown): value is string => typeof value === "string";
const isFiniteNumber = (value: unknown): value is number => typeof value === "number" && Number.isFinite(value);
const isInt = (value: unknown, min: number) => isFiniteNumber(value) && Number.isSafeInteger(value) && value >= min;
const isRate = (value: unknown) => value === null || (isFiniteNumber(value) && value >= 0);
const isField = (field: unknown) => field === "name" || field === "pid" || field === "summary";
const exact = (value: Record<string, unknown>, names: readonly string[]) =>
  Object.keys(value).length === names.length && names.every(key => Object.hasOwn(value, key));
const shortText = (value: unknown, max: number) => isText(value) && value.length <= max;
const isBytes = (value: unknown) => isText(value) && /^(?:0|[1-9]\d{0,28})$/u.test(value);
const isTime = (value: unknown) => isText(value) && value.length <= 40 &&
  /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})$/u.test(value) &&
  Number.isFinite(Date.parse(value));

function validAdapters(value: unknown): value is NetworkAdapter[] {
  if (!Array.isArray(value) || value.length > 128) return false;
  const seen = new Set<string>();
  return value.every((entry: unknown) => {
    if (!object(entry) || !exact(entry, ["id", "name", "isVirtual"]) || !isId(entry.id) || seen.has(entry.id) ||
      !isText(entry.name) || !entry.name.trim() || entry.name.length > 256 || typeof entry.isVirtual !== "boolean") return false;
    seen.add(entry.id);
    return true;
  });
}

function validCumulative(row: Record<string, unknown>, rates: boolean) {
  const up = row.sessionUpBytes;
  const down = row.sessionDownBytes;
  const since = row.observedSince;
  if ((up != null && !isBytes(up)) || (down != null && !isBytes(down))) return false;
  if (!rates) return up == null && down == null && since == null;
  if (up != null || down != null) return isTime(since);
  return since == null || isTime(since); // First observation may establish the clock without a delta.
}

function isTrend(value: unknown, rates = true): boolean {
  if (!Array.isArray(value) || value.length > 120) return false;
  let previousAge = 60;
  return value.every((point: unknown) => {
    if (!object(point) || !isFiniteNumber(point.ageSeconds) || point.ageSeconds < 0 || point.ageSeconds > previousAge ||
      !isRate(point.upBps) || !isRate(point.downBps) || (!rates && (point.upBps !== null || point.downBps !== null))) return false;
    previousAge = point.ageSeconds;
    return true;
  });
}

export function isNetworkReply(op: string, args: unknown, data: unknown): boolean {
  if (!object(args) || !object(data) || !isId(args.viewId) || args.viewId !== data.viewId) return false;
  switch (op) {
    case "network.start":
    case "network.sample":
    case "network.adapter": {
      if (op === "network.adapter" && (!exact(args, ["viewId", "adapterId"]) ||
        !(args.adapterId === null || isId(args.adapterId)) || data.adapterId !== args.adapterId)) return false;
      const rates = data.mode === "traffic";
      if ((!rates && data.mode !== "tcp" && data.mode !== "unavailable") || !isRate(data.upBps) || !isRate(data.downBps) ||
        !isTrend(data.machineTrend) || !isText(data.machineNote) || !isText(data.appsNote) ||
        (data.canRequestElevation !== undefined && typeof data.canRequestElevation !== "boolean") ||
        (data.canRequestElevation === true && data.mode !== "tcp") ||
        (Object.hasOwn(data, "elevationReason") && (data.elevationReason !== "untrustedLocation" ||
          data.mode !== "tcp" || data.canRequestElevation === true)) ||
        (data.elevationNote !== undefined && !shortText(data.elevationNote, 2000)) ||
        (data.adapters !== undefined && !validAdapters(data.adapters)) ||
        (data.adapterId != null && (!isId(data.adapterId) || !validAdapters(data.adapters) ||
          !data.adapters.some(adapter => adapter.id === data.adapterId))) ||
        !Array.isArray(data.rows) || data.rows.length > 2048 || (data.mode === "unavailable" && data.rows.length !== 0)) return false;
      const ids = new Set<string>();
      return data.rows.every((row: unknown) => {
        if (!object(row) || !isId(row.id) || ids.has(row.id) || !isText(row.name) || !row.name ||
          !isInt(row.pid, 1) || !isRate(row.upBps) || !isRate(row.downBps) ||
          (!rates && (row.upBps !== null || row.downBps !== null)) ||
          !(row.tcpConnections === null || isInt(row.tcpConnections, 0)) || !isTrend(row.trend, rates) ||
          !validCumulative(row, rates)) return false;
        ids.add(row.id);
        return true;
      });
    }
    case "network.prepareRates":
      return exact(args, ["viewId"]) && exact(data, ["viewId", "token"]) && (data.token === null || isId(data.token));
    case "network.enableRates": {
      if (!exact(args, ["viewId", "token"]) || !isId(args.token) || !shortText(data.message, 2000)) return false;
      if (Object.hasOwn(data, "reason")) return exact(data, ["viewId", "state", "message", "reason"]) &&
        data.state === "unavailable" && data.reason === "untrustedLocation";
      return exact(data, ["viewId", "state", "message"]) &&
        (data.state === "started" || data.state === "cancelled" || data.state === "unavailable");
    }
    case "network.stop":
      return typeof data.stopped === "boolean";
    case "network.inspect":
    case "network.openFolder":
    case "network.copy":
      if (!isId(args.id) || data.id !== args.id || !isText(data.message)) return false;
      if (op === "network.inspect") return typeof data.canOpen === "boolean";
      if (op === "network.openFolder") return typeof data.opened === "boolean";
      return isField(args.field) && data.field === args.field && typeof data.copied === "boolean";
    default:
      return false;
  }
}
