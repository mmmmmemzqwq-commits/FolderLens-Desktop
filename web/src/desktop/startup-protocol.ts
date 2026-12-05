export type StartupKnownStatus = "enabled" | "disabled";
export type StartupStatus = StartupKnownStatus | "unknown";
export type StartupKind = "classic" | "task" | "service" | "msix";
type ModernStartup = {
  kind: Exclude<StartupKind, "classic">;
  location: string;
  programPath: string | null;
  triggers: string[];
  publisher: string | null;
};

export type StartupRow = {
  id: string;
  name: string;
  software: string;
  source: string;
  status: StartupStatus;
  attribution: "verified" | "inferred" | "unverified";
  evidence: string;
  impact: string;
  canChange: boolean;
  reason: string | null;
  modern?: ModernStartup;
  defaultEnabled?: true;
};

export type StartupInventory = { rows: StartupRow[]; notes: string[] };
export type StartupConfirmation = {
  token: string;
  name: string;
  source: string;
  before: StartupKnownStatus;
  after: StartupKnownStatus;
  impact: string;
};

export type StartupPreparation =
  | { id: string; state: "ready"; message: string; confirmation: StartupConfirmation }
  | { id: string; state: "blocked" | "stale"; message: string; confirmation: null };

export type StartupSubmission = {
  id: string;
  state: "verified" | "blocked" | "notVerified" | "stale";
  message: string;
  observed: StartupStatus;
  selectedId: string | null;
  inventory: StartupInventory | null;
};

type EmptyArgs = Record<string, never>;
type RowArgs = { id: string };
export type StartupProtocol = {
  "startup.list": [EmptyArgs, StartupInventory];
  "startup.select": [RowArgs, { id: string; selected: boolean }];
  "startup.prepare": [RowArgs, StartupPreparation];
  "startup.submit": [RowArgs & { token: string }, StartupSubmission];
  "startup.clear": [EmptyArgs, { cleared: true }];
  "startup.settings": [RowArgs, { id: string; opened: boolean }];
};

const isObject = (v: unknown): v is Record<string, unknown> =>
  typeof v === "object" && v !== null && !Array.isArray(v);
const exact = (v: Record<string, unknown>, keys: readonly string[]) =>
  Object.keys(v).length === keys.length && keys.every((key) => Object.hasOwn(v, key));
const text = (v: unknown): v is string => typeof v === "string";
const nonempty = (v: unknown): v is string => text(v) && v.trim().length > 0;
const opaque = (v: unknown): v is string => text(v) && /^[0-9a-f]{32}$/.test(v);
const known = (v: unknown): v is StartupKnownStatus => v === "enabled" || v === "disabled";
const status = (v: unknown): v is StartupStatus => known(v) || v === "unknown";

const coreServiceNames = new Set([
  "windefend", "rpcss", "dhcp", "dnscache", "eventlog", "bfe", "mpssvc", "wlansvc", "bits", "wuauserv", "cryptsvc",
  "audiosrv", "schedule", "plugplay", "dcomlaunch", "power", "samss", "lsm", "securityhealthservice", "sense",
  "wdnissvc", "trustedinstaller", "brokerinfrastructure", "codex-windows-sandbox-service",
]);

function isManageableModern(v: ModernStartup): boolean {
  // An actionable row must already be approved by the native host. Reject an
  // inconsistent wire shape here; the host remains the authority for eligibility.
  const path = v.programPath;
  if (path === null || !/^[a-z]:\\[^<>:"/|?*\x00-\x1f]+\.exe$/i.test(path) ||
    /^[a-z]:\\windows\\|\\svchost\.exe$/i.test(path) || path.slice(3).split("\\").some(part => !part || /[. ]$/.test(part))) {
    return false;
  }
  const component = (name: string) => /^[A-Za-z0-9_][A-Za-z0-9_. -]*$/.test(name) && !/[. ]$/.test(name);
  if (v.location.length > 240 || /^microsoft (?:corporation|windows)$/i.test(v.publisher?.trim() ?? "")) return false;
  return v.kind === "service" ? component(v.location) && !coreServiceNames.has(v.location.toLowerCase()) :
    v.kind === "task" && v.location.startsWith("\\") && !/^\\Microsoft(?:\\|$)/i.test(v.location) &&
    !v.triggers.includes("其他计划") &&
    v.location.slice(1).split("\\").every(component);
}

function isRow(v: unknown): v is StartupRow {
  if (!isObject(v)) return false;
  const keys = ["id", "name", "software", "source", "status", "attribution", "evidence", "impact", "canChange", "reason"];
  if (Object.hasOwn(v, "modern")) keys.push("modern");
  if (Object.hasOwn(v, "defaultEnabled")) keys.push("defaultEnabled");
  return exact(v, keys) &&
    opaque(v.id) && nonempty(v.name) && nonempty(v.software) && nonempty(v.source) && status(v.status) &&
    (v.attribution === "verified" || v.attribution === "inferred" || v.attribution === "unverified") &&
    nonempty(v.evidence) && nonempty(v.impact) &&
    (v.modern === undefined || (isModern(v.modern) &&
      (v.canChange === false || (v.attribution === "verified" && isManageableModern(v.modern))))) &&
    (v.defaultEnabled === undefined || (v.defaultEnabled === true && v.modern === undefined && v.status === "enabled" && v.canChange === true)) &&
    (v.canChange === true ? known(v.status) && v.reason === null : v.canChange === false && nonempty(v.reason));
}

function isModern(v: unknown): v is ModernStartup {
  const label = (entry: unknown) => nonempty(entry) && entry.length <= 2048;
  return isObject(v) && exact(v, ["kind", "location", "programPath", "triggers", "publisher"]) &&
    (v.kind === "task" || v.kind === "service" || v.kind === "msix") && label(v.location) &&
    (v.programPath === null || label(v.programPath)) && (v.publisher === null || label(v.publisher)) &&
    Array.isArray(v.triggers) && v.triggers.length > 0 && v.triggers.length <= 8 && v.triggers.every(label);
}

export function startupTool(row: StartupRow) {
  return row.modern?.kind === "task" ? "任务计划程序" : row.modern?.kind === "service" ? "Windows 服务" : "Windows 启动设置";
}

export function startupManagementKind(row: StartupRow | null): "service" | "task" | undefined {
  const kind = row?.modern?.kind;
  return row?.canChange && (kind === "service" || kind === "task") ? kind : undefined;
}

function isInventory(v: unknown): v is StartupInventory {
  return isObject(v) && exact(v, ["rows", "notes"]) && Array.isArray(v.rows) && v.rows.every(isRow) &&
    new Set(v.rows.map((row) => row.id)).size === v.rows.length &&
    Array.isArray(v.notes) && v.notes.every(text);
}

function isConfirmation(v: unknown): v is StartupConfirmation {
  return isObject(v) && exact(v, ["token", "name", "source", "before", "after", "impact"]) &&
    opaque(v.token) && nonempty(v.name) && nonempty(v.source) && nonempty(v.impact) &&
    known(v.before) && known(v.after) && v.before !== v.after;
}

export function isStartupReply(op: string, args: unknown, data: unknown): boolean {
  if (!isObject(args) || !isObject(data)) return false;
  if (op === "startup.list") return exact(args, []) && isInventory(data);
  if (op === "startup.clear") return exact(args, []) && exact(data, ["cleared"]) && data.cleared === true;
  if (!opaque(args.id) || data.id !== args.id) return false;

  if (op === "startup.submit") {
    if (!exact(args, ["id", "token"]) || !opaque(args.token) ||
      !exact(data, ["id", "state", "message", "observed", "selectedId", "inventory"]) ||
      (data.state !== "verified" && data.state !== "blocked" && data.state !== "notVerified" && data.state !== "stale") ||
      !nonempty(data.message) || !status(data.observed) ||
      (data.inventory !== null && (!isInventory(data.inventory) || data.inventory.rows.some((row) => row.id === args.id)))) return false;
    if (data.selectedId === null) return data.observed === "unknown" && data.state !== "verified";
    if (!opaque(data.selectedId) || !data.inventory) return false;
    const row = data.inventory.rows.find((candidate) => candidate.id === data.selectedId);
    return row?.status === data.observed && (data.state !== "verified" || known(data.observed));
  }

  if (!exact(args, ["id"])) return false;
  switch (op) {
    case "startup.select":
      return exact(data, ["id", "selected"]) && typeof data.selected === "boolean";
    case "startup.prepare":
      return exact(data, ["id", "state", "message", "confirmation"]) &&
        (data.state === "ready"
          ? text(data.message) && isConfirmation(data.confirmation)
          : (data.state === "blocked" || data.state === "stale") && nonempty(data.message) && data.confirmation === null);
    case "startup.settings":
      return exact(data, ["id", "opened"]) && typeof data.opened === "boolean";
    default:
      return false;
  }
}
