import type { DiskPage, ReadQuality } from "./bridge.ts";

type PageTarget = { scanId: string };
type RowTarget = PageTarget & { id: string };
type Approval = PageTarget & { token: string };
type OpenTarget = PageTarget & ({ target: "root" | "current" } | { target: "row"; id: string });
type Result = { message: string; canPaste: boolean };
export type FileConfirmation = Result & { state: "confirm"; token: string; sourcePath: string } & (
  { kind: "recycle"; destinationPath: null } | { kind: "paste" | "crossVolumeMove"; destinationPath: string }
);
type RefreshedPage = DiskPage & { rootBytes: string | null; rootQuality: ReadQuality };
export type FileCommit = Result & { state: "done" | "notCompleted" } & (
  { refreshRequired: true; page: null } | { refreshRequired: false; page: RefreshedPage }
);

export type FileProtocol = {
  "files.status": [PageTarget, PageTarget & { canPaste: boolean }];
  "files.copy": [RowTarget, Result & { state: "done" }];
  "files.cut": [RowTarget, Result & { state: "done" }];
  "files.copyPath": [RowTarget, Result & { state: "done" }];
  "files.open": [OpenTarget, Result & { state: "done" }];
  "files.paste": [PageTarget, FileConfirmation];
  "files.recycle": [RowTarget, FileConfirmation];
  "files.commit": [Approval, FileCommit];
  "files.cancel": [Approval, Result & { state: "cancelled" }];
};

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === "object" && value !== null && !Array.isArray(value);
const shape = (value: unknown, ...keys: string[]): value is Record<string, unknown> =>
  isRecord(value) && Object.keys(value).length === keys.length && keys.every(key => Object.hasOwn(value, key));
const text = (value: unknown): value is string => typeof value === "string" && value.trim().length > 0;
const path = (value: unknown): value is string => typeof value === "string" && /^[a-z]:\\/i.test(value) && !value.includes("\0");
const token = (value: unknown): value is string => typeof value === "string" && /^[0-9a-f]{32}$/.test(value);
const bytes = (value: unknown): value is string => typeof value === "string" && /^(?:0|[1-9]\d{0,28})$/.test(value);
const nullableBytes = (value: unknown) => value === null || bytes(value);
const measured = (quality: unknown, value: unknown) => quality === "unknown" ? value === null :
  (quality === "complete" || quality === "partial") && bytes(value);
const pageTarget = (args: unknown) => shape(args, "scanId") && text(args.scanId);
const rowTarget = (args: unknown) => shape(args, "scanId", "id") && text(args.scanId) && text(args.id);
const approval = (args: unknown): args is Approval => shape(args, "scanId", "token") && text(args.scanId) && token(args.token);
const outcome = (data: unknown, state: "done" | "cancelled") => shape(data, "state", "message", "canPaste") &&
  data.state === state && text(data.message) && typeof data.canPaste === "boolean";

function confirmation(data: unknown, action: "paste" | "recycle"): boolean {
  if (!shape(data, "state", "token", "kind", "sourcePath", "destinationPath", "message", "canPaste") ||
    data.state !== "confirm" || !token(data.token) || !path(data.sourcePath) ||
    !text(data.message) || typeof data.canPaste !== "boolean") return false;
  return action === "recycle" ? data.kind === "recycle" && data.destinationPath === null :
    (data.kind === "paste" || data.kind === "crossVolumeMove") && path(data.destinationPath) && data.canPaste;
}

function row(value: unknown): value is { id: string; kind: "file" | "folder" } {
  return isRecord(value) && text(value.id) && text(value.name) && path(value.fullPath) && measured(value.quality, value.bytes) &&
    typeof value.status === "string" && (value.kind === "file" || value.kind === "folder") &&
    typeof value.canBrowse === "boolean" && typeof value.canLocate === "boolean" &&
    (value.kind === "folder" ? !value.canLocate : !value.canBrowse);
}

function refreshedPage(value: unknown, previous: string): boolean {
  return isRecord(value) && text(value.scanId) && value.scanId !== previous && path(value.rootPath) && path(value.path) &&
    typeof value.notice === "string" && nullableBytes(value.volumeFreeBytes) && nullableBytes(value.volumeTotalBytes) &&
    measured(value.rootQuality, value.rootBytes) && Array.isArray(value.rows) && value.rows.every(row) &&
    new Set(value.rows.map(item => item.id)).size === value.rows.length &&
    (value.locatedId == null || value.rows.some(item => item.id === value.locatedId && item.kind === "file"));
}

export function isFileReply(op: string, args: unknown, data: unknown): boolean {
  switch (op) {
    case "files.status":
      return shape(args, "scanId") && text(args.scanId) && shape(data, "scanId", "canPaste") &&
        data.scanId === args.scanId && typeof data.canPaste === "boolean";
    case "files.copy":
    case "files.cut":
    case "files.copyPath":
      return rowTarget(args) && outcome(data, "done");
    case "files.open":
      return isRecord(args) && text(args.scanId) && (args.target === "row"
        ? shape(args, "scanId", "target", "id") && text(args.id)
        : shape(args, "scanId", "target") && (args.target === "root" || args.target === "current")) && outcome(data, "done");
    case "files.paste":
      return pageTarget(args) && confirmation(data, "paste");
    case "files.recycle":
      return rowTarget(args) && confirmation(data, "recycle");
    case "files.cancel":
      return approval(args) && outcome(data, "cancelled");
    case "files.commit":
      return approval(args) && shape(data, "state", "message", "canPaste", "refreshRequired", "page") &&
        (data.state === "done" || data.state === "notCompleted") && text(data.message) && typeof data.canPaste === "boolean" &&
        (data.refreshRequired === true ? data.page === null : data.refreshRequired === false && refreshedPage(data.page, args.scanId));
    default:
      return false;
  }
}
