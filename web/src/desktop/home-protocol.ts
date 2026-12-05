export type HomeDrive = {
  root: string;
  label: string | null;
  freeBytes: string | null;
  totalBytes: string | null;
  isSystem: boolean;
};

export type HomeOverview = {
  drives: HomeDrive[];
  memory: { totalBytes: string | null; usedPercent: number | null };
  windowsName: string | null;
};

function shape(value: unknown, ...keys: string[]): value is Record<string, unknown> {
  return !!value && typeof value === "object" && !Array.isArray(value) &&
    Object.keys(value).length === keys.length && keys.every(key => Object.hasOwn(value, key));
}

function bytes(value: unknown): bigint | null {
  if (typeof value !== "string" || !/^(0|[1-9]\d{0,19})$/.test(value)) return null;
  const parsed = BigInt(value);
  return parsed <= 18_446_744_073_709_551_615n ? parsed : null;
}

const text = (value: unknown, length: number): value is string =>
  typeof value === "string" && value.length > 0 && value.length <= length && !/[\p{Cc}\p{Cf}\p{Cs}]/u.test(value);

function isDrive(value: unknown): value is HomeDrive {
  if (!shape(value, "root", "label", "freeBytes", "totalBytes", "isSystem") ||
      typeof value.root !== "string" || !/^[A-Z]:\\$/.test(value.root) ||
      (value.label !== null && (!text(value.label, 64) || /[:@\\/\ufffd]/.test(value.label) || value.label.trim() !== value.label)) ||
      typeof value.isSystem !== "boolean") return false;
  if (value.freeBytes === null && value.totalBytes === null) return true;
  const free = bytes(value.freeBytes), total = bytes(value.totalBytes);
  return free !== null && total !== null && total > 0n && free <= total;
}

export function isHomeOverview(value: unknown): value is HomeOverview {
  if (!shape(value, "drives", "memory", "windowsName") ||
      (value.windowsName !== null && value.windowsName !== "Windows 10" && value.windowsName !== "Windows 11" &&
        value.windowsName !== "Windows Server") ||
      !shape(value.memory, "totalBytes", "usedPercent") ||
      !Array.isArray(value.drives) || value.drives.length > 26 ||
      !value.drives.every(isDrive) ||
      new Set(value.drives.map(drive => drive.root)).size !== value.drives.length ||
      value.drives.filter(drive => drive.isSystem).length > 1) return false;
  const total = bytes(value.memory.totalBytes);
  const percent = value.memory.usedPercent;
  return (value.memory.totalBytes === null || (total !== null && total > 0n)) &&
    (percent === null || (typeof percent === "number" && Number.isInteger(percent) && percent >= 0 && percent <= 100));
}
