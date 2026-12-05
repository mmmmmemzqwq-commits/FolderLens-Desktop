import type { DiskCompare, DiskPage, ReadQuality } from "./bridge.ts";

export const DISK_CATEGORIES = ["video", "archive", "installer", "audio", "image", "document", "other"] as const;
export type DiskCategory = typeof DISK_CATEGORIES[number];
export type DiskTopFile = {
  id: string; name: string; fullPath: string; bytes: string; category: DiskCategory; canLocate: boolean;
};
export type DiskCategoryTotal = { category: DiskCategory; bytes: string; fileCount: string };
export type DiskAnalysis = {
  scanId: string; category: DiskCategory | null; quality: ReadQuality;
  topFiles: DiskTopFile[]; categories: DiskCategoryTotal[];
};
export type DiskSnapshot = { id: string; path: string; savedAt: string; readOnly: boolean };
type Page = { scanId: string };
type Selection = Page & { snapshotId: string };

export type DiskP1Protocol = {
  "disk.refresh": [Page, DiskPage];
  "disk.analysis": [Page & { category?: DiskCategory }, DiskAnalysis];
  "disk.locateTop": [Page & { id: string }, DiskPage];
  "disk.snapshots.list": [Page, { snapshots: DiskSnapshot[] }];
  "disk.snapshots.save": [Page, { snapshot: DiskSnapshot }];
  "disk.snapshots.compare": [Selection, DiskCompare & { snapshotId: string }];
  "disk.snapshots.prepareDelete": [Selection, { snapshot: DiskSnapshot; token: string }];
  "disk.snapshots.delete": [Selection & { token: string }, { deleted: true }];
};

const record = (value: unknown): value is Record<string, unknown> =>
  typeof value === "object" && value !== null && !Array.isArray(value);

const exact = (value: Record<string, unknown>, names: readonly string[]) =>
  Object.keys(value).length === names.length && names.every(name => Object.hasOwn(value, name));

const text = (value: unknown, max: number): value is string =>
  typeof value === "string" && value.length > 0 && value.length <= max;

const integer = (value: unknown) => text(value, 29) && /^[0-9]+$/u.test(value);

const category = (value: unknown): value is DiskCategory =>
  typeof value === "string" && DISK_CATEGORIES.some(item => item === value);

const quality = (value: unknown): value is ReadQuality =>
  value === "complete" || value === "partial" || value === "unknown";

function topFile(value: unknown): value is DiskTopFile {
  return record(value) && exact(value, ["id", "name", "fullPath", "bytes", "category", "canLocate"]) &&
    text(value.id, 160) && text(value.name, 255) && text(value.fullPath, 2048) && integer(value.bytes) &&
    category(value.category) && typeof value.canLocate === "boolean";
}

function categoryTotal(value: unknown): value is DiskCategoryTotal {
  return record(value) && exact(value, ["category", "bytes", "fileCount"]) && category(value.category) &&
    integer(value.bytes) && integer(value.fileCount);
}

function snapshot(value: unknown): value is DiskSnapshot {
  return record(value) && exact(value, ["id", "path", "savedAt", "readOnly"]) &&
    text(value.id, 160) && text(value.path, 32767) && text(value.savedAt, 40) &&
    /^\d{4}-\d{2}-\d{2}T/u.test(value.savedAt) && Number.isFinite(Date.parse(value.savedAt)) &&
    typeof value.readOnly === "boolean";
}

export function isDiskP1Reply(op: string, args: unknown, data: unknown): boolean {
  if (!record(args) || !record(data)) return false;
  switch (op) {
    case "disk.analysis":
      return exact(data, ["scanId", "category", "quality", "topFiles", "categories"]) &&
        data.scanId === args.scanId && data.category === (args.category ?? null) &&
        (data.category === null || category(data.category)) && quality(data.quality) &&
        Array.isArray(data.topFiles) && data.topFiles.length <= 100 && data.topFiles.every(topFile) &&
        data.topFiles.every(file => data.category === null || file.category === data.category) &&
        new Set(data.topFiles.map(file => file.id)).size === data.topFiles.length &&
        Array.isArray(data.categories) && data.categories.length <= DISK_CATEGORIES.length &&
        data.categories.every(categoryTotal) && new Set(data.categories.map(item => item.category)).size === data.categories.length;
    case "disk.snapshots.list":
      return exact(data, ["snapshots"]) && Array.isArray(data.snapshots) && data.snapshots.length <= 3 &&
        data.snapshots.every(snapshot) && new Set(data.snapshots.map(item => item.id)).size === data.snapshots.length;
    case "disk.snapshots.save":
      return exact(data, ["snapshot"]) && snapshot(data.snapshot) && !data.snapshot.readOnly;
    case "disk.snapshots.prepareDelete":
      return exact(data, ["snapshot", "token"]) && snapshot(data.snapshot) && !data.snapshot.readOnly &&
        data.snapshot.id === args.snapshotId && text(data.token, 160);
    case "disk.snapshots.delete":
      return exact(data, ["deleted"]) && data.deleted === true;
    default:
      return false;
  }
}
