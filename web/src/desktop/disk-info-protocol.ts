export const diskShortcutKinds = ["downloads", "desktop", "documents"] as const;
export type DiskShortcutKind = typeof diskShortcutKinds[number];
export type DiskInfo = {
  systemRoot: string | null;
  freeBytes: string | null;
  totalBytes: string | null;
  fixedRoots?: string[];
  knownFolders?: { kind: DiskShortcutKind; path: string }[];
};

const record = (value: unknown): value is Record<string, unknown> =>
  typeof value === "object" && value !== null && !Array.isArray(value);
const shape = (value: Record<string, unknown>, keys: string[]) =>
  Object.keys(value).length === keys.length && keys.every(key => Object.hasOwn(value, key));
const isRoot = (value: unknown): value is string => typeof value === "string" && value.length === 3 && /^[A-Z]:\\$/.test(value);

function bytes(value: unknown): bigint | null {
  if (typeof value !== "string" || !/^(0|[1-9][0-9]{0,19})$/.test(value)) return null;
  const amount = BigInt(value);
  return amount <= 18446744073709551615n ? amount : null;
}

function isShortcutPath(value: unknown, roots: ReadonlySet<string>): boolean {
  if (typeof value !== "string" || value.length < 4 || value.length > 1024 ||
      !roots.has(value.slice(0, 3)) || /[\p{Cc}\p{Cf}\p{Cs}\ufffd/:"<>|?*]/u.test(value.slice(3))) return false;
  const parts = value.slice(3).split("\\");
  return parts.length <= 32 && parts.every(part => part.length > 0 && part.length <= 255 && !/[. ]$/.test(part) &&
    !/^onedrive(?:$| - )/i.test(part) && !/^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³])$/i.test(
      part.split(".", 1)[0].replace(/ +$/, "")));
}

export function isDiskInfo(data: Record<string, unknown>, args: unknown): data is DiskInfo {
  if (!record(args) || Object.keys(args).length !== 0 || !(data.systemRoot === null || isRoot(data.systemRoot))) return false;
  if (data.freeBytes !== null || data.totalBytes !== null) {
    const free = bytes(data.freeBytes), total = bytes(data.totalBytes);
    if (data.systemRoot === null || free === null || total === null || total === 0n || free > total) return false;
  }
  const keys = ["systemRoot", "freeBytes", "totalBytes"];
  if (shape(data, keys)) return true; // Legacy native replies have no shortcuts.
  if (!shape(data, [...keys, "fixedRoots", "knownFolders"]) || !Array.isArray(data.fixedRoots) ||
      data.fixedRoots.length > 26 || !data.fixedRoots.every(isRoot) || !Array.isArray(data.knownFolders) ||
      data.knownFolders.length > diskShortcutKinds.length) return false;
  const roots = new Set(data.fixedRoots);
  const seen = new Set<unknown>();
  return roots.size === data.fixedRoots.length && (data.systemRoot === null || roots.has(data.systemRoot)) &&
    data.knownFolders.every(item => {
      if (!record(item) || !shape(item, ["kind", "path"]) || !diskShortcutKinds.some(kind => kind === item.kind) ||
          seen.has(item.kind) || !isShortcutPath(item.path, roots)) return false;
      seen.add(item.kind);
      return true;
    });
}
