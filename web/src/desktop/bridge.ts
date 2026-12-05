import { isFileReply, type FileProtocol } from "./files-protocol.ts";
import { isTempReply, type TempProtocol } from "./temp-protocol.ts";
import { isCleanupReply, type CleanupProtocol } from "./cleanup-protocol.ts";
import { isCleanupAiReply, type CleanupAiProtocol } from "./cleanup-ai-protocol.ts";
import { isMaintenanceReply, type MaintenanceProtocol } from "./maintenance-protocol.ts";
import { isStartupReply, type StartupProtocol } from "./startup-protocol.ts";
import { isNetworkReply, type NetworkProtocol } from "./network-protocol.ts";
import { isAiReply, isOptimizerPreview, isOptimizerToolProgress, type AiProtocol, type OptimizerToolProgress } from "./ai-protocol.ts";
import { isDiskP1Reply, type DiskP1Protocol } from "./disk-analysis-protocol.ts";
import { isUpdateReply, type UpdateProtocol } from "./update-protocol.ts";
import { isSettingsAboutReply, type SettingsAboutProtocol } from "./settings-about-protocol.ts";
import { isHomeOverview, type HomeOverview } from "./home-protocol.ts";
import { isDiskInfo, type DiskInfo } from "./disk-info-protocol.ts";
export type { DiskAnalysis, DiskCategory, DiskCategoryTotal, DiskSnapshot, DiskTopFile } from "./disk-analysis-protocol.ts";
export type { DiskInfo } from "./disk-info-protocol.ts";

import { isDesktopTheme, type DesktopTheme } from "./theme.ts";
import { isSizeUnit, type SizeUnit } from "./disk-values.ts";

export const DESKTOP_URL = "https://folderlens.example/desktop.html";

const desktopViews = ["home", "disk", "temp", "startup", "uninstall", "network", "optimizer", "settings"] as const;
export type DesktopView = (typeof desktopViews)[number];
export type ReadQuality = "complete" | "partial" | "unknown";
export type DiskRow = {
  id: string;
  name: string;
  kind: "file" | "folder";
  fullPath: string;
  bytes: string | null;
  quality: ReadQuality;
  status: string;
  canBrowse: boolean;
  canLocate: boolean;
};
export type DiskPage = {
  scanId: string;
  rootPath: string;
  path: string;
  rows: DiskRow[];
  notice: string;
  volumeFreeBytes: string | null;
  volumeTotalBytes: string | null;
  locatedId?: string | null;
  rootBytes?: string | null;
  rootQuality?: ReadQuality;
  fromCache?: boolean;
  currentBytes?: string | null;
  currentQuality?: ReadQuality;
};
export type CompareRow = {
  name: string;
  kind: string;
  before: string | null;
  after: string | null;
  delta: string | null;
  state: string;
  path?: string | null; beforeQuality?: ReadQuality | null; afterQuality?: ReadQuality | null; note?: string;
};
export type BaselineInfo = {path:string; savedAt:string};
export type DiskCompare = { message: string; rows: CompareRow[]; state?: 'ready'|'missing'|'mismatch'|'unavailable'; baseline?: BaselineInfo|null };
export type DiskRemember = { state: "saved" | "replaceRequired"; message: string; baseline?: BaselineInfo|null };

const inspectStates = ["vendor", "windows", "store", "missing", "unverified", "unsupported", "changed"] as const;
const submitStates = ["started", "requested", "cancelled", "notSent", "failed", "uncertain", "changed"] as const;
const checkStates = ["present", "removed", "changed", "unknown"] as const;
export type AppRecord = {
  id: string;
  name: string;
  publisher: string;
  source: string;
  sizeBytes: string | null;
  installDate?: string;
  displayVersion?: string;
  installLocation?: string;
  iconDataUrl?: string;
  packageManaged?: true;
};
export type AppInventory = { rows: AppRecord[]; notes: string[] };
export type AppAttempt = { state: (typeof submitStates)[number]; message: string; canCheck: boolean };
export type AppInspection = {
  id: string;
  state: (typeof inspectStates)[number];
  message: string;
  path: string | null;
  arguments: string[];
  mayPrompt: boolean;
  token: string | null;
  attempt: AppAttempt | null;
  signature?: string;
  nonStandardDirectory?: boolean;
};
export type AppSubmission = AppAttempt & { id: string };
export type AppCheck = { id: string; state: (typeof checkStates)[number]; message: string; canInspectLocation?: true };

type EmptyArgs = Record<string, never>;
type PageArgs = { scanId: string };
type RowArgs = PageArgs & { id: string };
type Protocol = FileProtocol & TempProtocol & CleanupProtocol & CleanupAiProtocol & MaintenanceProtocol & StartupProtocol & NetworkProtocol & AiProtocol & DiskP1Protocol & UpdateProtocol & SettingsAboutProtocol & {
  "dialog.chooseFolder": [EmptyArgs, { path: string | null }];
  "host.cancel": [{ requestId: string }, { cancelled: boolean }];
  "desktop.view": [{ page: DesktopView }, { page: DesktopView }];
  "desktop.prefs.get": [EmptyArgs, DesktopPreferences];
  "desktop.prefs.set": [DesktopPreferencePatch, DesktopPreferences];
  "home.overview": [EmptyArgs, HomeOverview];
  "disk.info": [EmptyArgs, DiskInfo];
  "disk.scan": [{ path: string }, DiskPage];
  "disk.root": [PageArgs, DiskPage];
  "disk.up": [PageArgs, DiskPage];
  "disk.enter": [RowArgs, DiskPage];
  "disk.locate": [RowArgs, DiskPage];
  "disk.remember": [PageArgs & { replace: boolean }, DiskRemember];
  "disk.compare": [PageArgs, DiskCompare];
  "apps.list": [EmptyArgs, AppInventory];
  "apps.clear": [EmptyArgs, { cleared: true }];
  "apps.inspect": [{ id: string }, AppInspection];
  "apps.submit": [{ id: string; token: string }, AppSubmission];
  "apps.check": [{ id: string }, AppCheck];
  "apps.location": [{ id: string }, { id: string; path: string | null }];
  "apps.settings": [EmptyArgs, { opened: boolean }];
};
export type HostOperation = keyof Protocol;
export type HostArgs<O extends HostOperation> = Protocol[O][0];
export type HostResult<O extends HostOperation> = Protocol[O][1];

type MessageListener = (event: { data: unknown }) => void;
type HostPort = {
  addEventListener: (type: "message", listener: MessageListener) => void;
  removeEventListener: (type: "message", listener: MessageListener) => void;
  postMessage: (message: object) => void;
};
type RequestOptions = {
  onProgress?: (message: string) => void;
  onToolProgress?: (value: OptimizerToolProgress) => void;
  timeoutMs?: number;
};
export type Ticket<T> = { id: string; result: Promise<T>; abandon: () => void };
type PendingReply = {
  op: HostOperation;
  accept: (data: unknown) => void;
  fail: (error: Error) => void;
  progress: (message: string) => void;
  toolProgress: (value: OptimizerToolProgress) => void;
};

const isObject = (data: unknown): data is Record<string, unknown> =>
  typeof data === "object" && data !== null && !Array.isArray(data);
const isText = (value: unknown): value is string => typeof value === "string";
const isNotEmpty = (value: unknown): value is string => isText(value) && value.length > 0;
const isDecimal = (value: unknown, signed = false): boolean =>
  value === null || (isText(value) && (signed ? /^-?\d+$/ : /^\d+$/).test(value));

function baselineInfo(value:unknown): boolean {
  return value === undefined || value === null || (isObject(value) && isNotEmpty(value.path) &&
    isText(value.savedAt) && /^\d{4}-\d{2}-\d{2}T/.test(value.savedAt) && Number.isFinite(Date.parse(value.savedAt)));
}
function qualityValue(quality:unknown,bytes:unknown):boolean {
  return quality === "unknown" ? bytes === null : (quality === "complete" || quality === "partial") && isText(bytes) && isDecimal(bytes);
}
function compareSide(quality:unknown,bytes:unknown):boolean {
  return quality === undefined || (quality === null ? bytes === null || bytes === "0" : qualityValue(quality,bytes));
}
function isDiskRow(row: unknown): row is DiskRow {
  return isObject(row) && isNotEmpty(row.id) && isText(row.name) &&
    (row.kind === "file" || row.kind === "folder") && isNotEmpty(row.fullPath) &&
    isDecimal(row.bytes) &&
    (row.quality === "complete" || row.quality === "partial" || row.quality === "unknown") &&
    isText(row.status) && typeof row.canBrowse === "boolean" && typeof row.canLocate === "boolean";
}

function isCompareRow(row: unknown): row is CompareRow {
  return isObject(row) && isText(row.name) && isText(row.kind) && isText(row.state) &&
    isDecimal(row.before) && isDecimal(row.after) && isDecimal(row.delta, true) &&
    compareSide(row.beforeQuality,row.before) && compareSide(row.afterQuality,row.after) &&
    (!([row.beforeQuality,row.afterQuality].some(q=>q==="partial" || q==="unknown")) || row.delta===null) &&
    (row.path==null || isNotEmpty(row.path)) && (row.note===undefined || isText(row.note));
}

function isAppRecord(row: unknown): row is AppRecord {
  return isObject(row) && isNotEmpty(row.id) && isNotEmpty(row.name) && isText(row.publisher) &&
    isNotEmpty(row.source) && isDecimal(row.sizeBytes) &&
    (row.installDate === undefined || isAppDate(row.installDate)) &&
    (row.displayVersion === undefined || (isNotEmpty(row.displayVersion) && row.displayVersion.length <= 1024)) &&
    (row.packageManaged === undefined || row.packageManaged === true) &&
    (row.installLocation === undefined || (row.packageManaged === true
      ? isAppLocalPath(row.installLocation) : isRegisteredAppLocation(row.installLocation))) &&
    (row.iconDataUrl === undefined || (isText(row.iconDataUrl) && row.iconDataUrl.length <= 22_000 &&
      /^data:image\/png;base64,[a-z0-9+/]+={0,2}$/i.test(row.iconDataUrl)));
}

function isAppDate(value: unknown) {
  if (!isText(value) || !/^\d{4}-\d\d-\d\d$/.test(value)) return false;
  const time = Date.parse(value + "T00:00:00Z");
  return Number.isFinite(time) && new Date(time).toISOString().slice(0, 10) === value;
}

const isAppLocalPath = (value: unknown): value is string =>
  isText(value) && value.length <= 1024 && /^[a-z]:\\[^\x00-\x1f:*?"<>|/%]+$/i.test(value);

function isRegisteredAppLocation(value: unknown): boolean {
  return isAppLocalPath(value) && !/[\p{Cc}\p{Cf}\p{Cs}\p{Zl}\p{Zp}\ufffd]/u.test(value) &&
    value.slice(3).split("\\").every(part => part.length > 0 && part.length <= 255 && !/[. ]$/.test(part) &&
      !/^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³])$/i.test(part.split(".", 1)[0].replace(/ +$/, "")));
}

const isOneOf = (choices: readonly string[], value: unknown) => isText(value) && choices.includes(value);
const isTextArray = (value: unknown): value is string[] => Array.isArray(value) && value.every(isText);

type DesktopPreferences = { theme: DesktopTheme; sizeUnit?: SizeUnit };
type DesktopPreferencePatch = { theme: DesktopTheme; sizeUnit?: SizeUnit } | { theme?: DesktopTheme; sizeUnit: SizeUnit };
function isDesktopPreferences(data: Record<string, unknown>): data is DesktopPreferences {
  return Object.hasOwn(data, "theme") && isDesktopTheme(data.theme) &&
    Object.keys(data).every(key => key === "theme" || key === "sizeUnit") &&
    (!Object.hasOwn(data, "sizeUnit") || isSizeUnit(data.sizeUnit));
}

function isAppAttempt(data: unknown): data is AppAttempt {
  return isObject(data) && isOneOf(submitStates, data.state) && isText(data.message) && typeof data.canCheck === "boolean";
}

function isAppInspection(data: Record<string, unknown>): boolean {
  const classicReady = data.state === "vendor" || data.state === "windows";
  const store = data.state === "store";
  return Object.keys(data).every(key => ["id", "state", "message", "path", "arguments", "mayPrompt", "token", "attempt", "signature", "nonStandardDirectory"].includes(key)) &&
    isOneOf(inspectStates, data.state) && isText(data.message) &&
    (data.path === null || isNotEmpty(data.path)) && isTextArray(data.arguments) &&
    typeof data.mayPrompt === "boolean" &&
    (!store || (!data.mayPrompt && data.arguments.length === 0 && (data.path === null || isAppLocalPath(data.path)))) &&
    (data.token === null || ((store || (classicReady && isAppLocalPath(data.path))) && isNotEmpty(data.token))) &&
    (data.signature === undefined || ((classicReady || store) && isNotEmpty(data.signature) &&
      data.signature.length <= 256 && !/[\x00-\x1f\x7f]/.test(data.signature))) &&
    (!Object.hasOwn(data, "nonStandardDirectory") ||
      (classicReady && isAppLocalPath(data.path) && typeof data.nonStandardDirectory === "boolean")) &&
    (data.attempt === null || isAppAttempt(data.attempt));
}

function validate<O extends HostOperation>(op: O, args: HostArgs<O>, data: unknown): data is HostResult<O> {
  if (!isObject(data)) return false;
  switch (op) {
    case "dialog.chooseFolder":
      return data.path === null || isNotEmpty(data.path);
    case "host.cancel":
      return typeof data.cancelled === "boolean";
    case "desktop.view":
      return "page" in args && data.page === args.page && isOneOf(desktopViews, data.page);
    case "desktop.prefs.get":
      return isDesktopPreferences(data);
    case "desktop.prefs.set":
      return isDesktopPreferences(data) && ("theme" in args || "sizeUnit" in args) &&
        (!("theme" in args) || data.theme === args.theme) &&
        (!("sizeUnit" in args) || data.sizeUnit === args.sizeUnit);
    case "home.overview":
      return Object.keys(args).length === 0 && isHomeOverview(data);
    case "disk.info":
      return isDiskInfo(data, args);
    case "disk.scan":
    case "disk.root":
    case "disk.up":
    case "disk.enter":
    case "disk.locate":
    case "disk.refresh":
    case "disk.locateTop":
      return isNotEmpty(data.scanId) && isNotEmpty(data.rootPath) && isNotEmpty(data.path) &&
        ((data.rootQuality === undefined && data.rootBytes === undefined) || qualityValue(data.rootQuality,data.rootBytes)) &&
        ((data.fromCache === undefined && data.currentQuality === undefined && data.currentBytes === undefined) ||
          (typeof data.fromCache === "boolean" && qualityValue(data.currentQuality, data.currentBytes))) &&
        (op !== "disk.refresh" || data.fromCache === false) &&
        (op !== "disk.locateTop" || (data.fromCache === false && isNotEmpty(data.locatedId))) &&
        Array.isArray(data.rows) && data.rows.every(isDiskRow) && isText(data.notice) &&
        isDecimal(data.volumeFreeBytes) && isDecimal(data.volumeTotalBytes) &&
        (data.locatedId == null || (isNotEmpty(data.locatedId) && data.rows.some((row) => row.id === data.locatedId)));
    case "disk.remember":
      return (data.state === "saved" || data.state === "replaceRequired") && isText(data.message) && baselineInfo(data.baseline);
    case "disk.compare":
    case "disk.snapshots.compare":
      return (op !== "disk.snapshots.compare" || ("snapshotId" in args && data.snapshotId === args.snapshotId)) &&
        isText(data.message) && Array.isArray(data.rows) && data.rows.every(isCompareRow) && baselineInfo(data.baseline) &&
        (data.state===undefined || isOneOf(["ready","missing","mismatch","unavailable"] as const,data.state));
    case "apps.list":
      return Array.isArray(data.rows) && data.rows.every(isAppRecord) &&
        new Set(data.rows.map((row) => row.id)).size === data.rows.length && isTextArray(data.notes);
    case "apps.clear":
      return data.cleared === true;
    case "apps.inspect":
      return "id" in args && data.id === args.id && isAppInspection(data);
    case "apps.submit":
      return "id" in args && data.id === args.id && isAppAttempt(data);
    case "apps.check":
      return "id" in args && data.id === args.id && isOneOf(checkStates, data.state) && isText(data.message) &&
        (data.canInspectLocation === undefined || (data.state === "removed" && data.canInspectLocation === true));
    case "apps.location":
      return "id" in args && data.id === args.id && Object.keys(data).length === 2 &&
        (data.path === null || isAppLocalPath(data.path));
    case "apps.settings":
      return typeof data.opened === "boolean";
    case "disk.analysis":
    case "disk.snapshots.list":
    case "disk.snapshots.save":
    case "disk.snapshots.prepareDelete":
    case "disk.snapshots.delete":
      return isDiskP1Reply(op,args,data);
    case "settings.update.check":
    case "settings.update.openReleasePage":
      return isUpdateReply(op, args, data);
    case "settings.about.get":
    case "settings.about.openDataDirectory":
      return isSettingsAboutReply(op, args, data);
    default:
      return op.startsWith("files.") ? isFileReply(op,args,data) : op.startsWith("temp.") ? isTempReply(op, args, data) :
        op.startsWith("cleanup.ai.") ? isCleanupAiReply(op, args, data) :
        op.startsWith("cleanup.") ? isCleanupReply(op, args, data) :
        op.startsWith("maintenance.") ? isMaintenanceReply(op, args, data) :
        op.startsWith("startup.") ? isStartupReply(op, args, data) :
        op.startsWith("network.") ? isNetworkReply(op, args, data) : isAiReply(op, data, args);
  }
}

export class DesktopBridge {
  #port: HostPort;
  #pending = new Map<string, PendingReply>();
  #disposed = false;

  constructor(port: HostPort) {
    this.#port = port;
    port.addEventListener("message", this.#onMessage);
  }

  #onMessage: MessageListener = ({ data }) => {
    if (!isObject(data) || data.v !== 1 || !isText(data.id)) return;
    const pending = this.#pending.get(data.id);
    if (!pending) return;
    if (data.kind === "progress") {
      if (pending.op === "optimizer.ask") {
        if (Object.keys(data).length !== 4) return;
        if (isOptimizerPreview(data.text)) pending.progress(data.text);
        else if (isOptimizerToolProgress(data.tool)) pending.toolProgress(data.tool);
      } else if (pending.op === "maintenance.commit") {
        if (Object.keys(data).length === 4 && isNotEmpty(data.message) && data.message.length <= 160)
          pending.progress(data.message);
      } else if (pending.op.startsWith("disk.") && isNotEmpty(data.message)) {
        pending.progress(data.message);
      }
    } else if (data.kind === "ok") {
      pending.accept(data.data);
    } else if (data.kind === "error") {
      pending.fail(new Error(isNotEmpty(data.message) ? data.message : "桌面宿主未能完成操作。"));
    }
  };

  request<O extends HostOperation>(op: O, args: HostArgs<O>, options: RequestOptions = {}): Ticket<HostResult<O>> {
    const id = globalThis.crypto.randomUUID();
    const result = new Promise<HostResult<O>>((resolve, reject) => {
      if (this.#disposed) {
        reject(new Error("桌面宿主连接已关闭。"));
        return;
      }

      let timer: ReturnType<typeof globalThis.setTimeout> | undefined;
      const timeoutMs = options.timeoutMs ?? 15_000;
      const finish = (complete: () => void) => {
        if (!this.#pending.delete(id)) return;
        if (timer !== undefined) globalThis.clearTimeout(timer);
        complete();
      };
      const fail = (error: Error) => finish(() => reject(error));
      this.#pending.set(id, {
        op,
        accept: (data) => {
          if (validate(op, args, data)) finish(() => resolve(data));
          else fail(new Error("桌面宿主返回的数据格式不正确。"));
        },
        fail,
        progress: (message) => options.onProgress?.(message),
        toolProgress: (value) => options.onToolProgress?.(value),
      });
      if (timeoutMs > 0) timer = globalThis.setTimeout(() => fail(new Error("桌面宿主未响应。")), timeoutMs);
      try {
        this.#port.postMessage({ v: 1, id, op, args });
      } catch {
        fail(new Error("无法连接到桌面宿主。"));
      }
    });
    return {
      id,
      result,
      abandon: () => this.#pending.get(id)?.fail(new Error("请求已结束。")),
    };
  }

  dispose() {
    if (this.#disposed) return;
    this.#disposed = true;
    this.#port.removeEventListener("message", this.#onMessage);
    for (const pending of this.#pending.values()) pending.fail(new Error("桌面宿主连接已关闭。"));
  }
}

export function createDesktopBridge(href: string, port: unknown): DesktopBridge | null {
  if (href !== DESKTOP_URL || !isObject(port) ||
    typeof port.addEventListener !== "function" || typeof port.removeEventListener !== "function" ||
    typeof port.postMessage !== "function") return null;
  return new DesktopBridge(port as HostPort);
}

export function connectDesktopHost(browser: Window): DesktopBridge | null {
  const { chrome } = browser as Window & { chrome?: { webview?: unknown } };
  if (browser.top !== browser) return null;
  return createDesktopBridge(browser.location.href, chrome?.webview);
}

export function hostErrorMessage(error: unknown): string {
  return error instanceof Error && error.message ? error.message : "未能完成操作，请重试。";
}
