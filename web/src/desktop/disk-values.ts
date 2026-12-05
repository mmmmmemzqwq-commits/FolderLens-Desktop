import type { DiskRow, ReadQuality } from "./bridge.ts";

export type SizeUnit = "binary" | "decimal";
export const DEFAULT_SIZE_UNIT: SizeUnit = "binary";
export const isSizeUnit = (value: unknown): value is SizeUnit => value === "binary" || value === "decimal";
export const SIZE_UNIT_LABELS = {
  binary: "与 Windows 一致（1 GB = 1024 MB）",
  decimal: "十进制（1 MB = 1,000,000 字节）",
} satisfies Record<SizeUnit, string>;

const DECIMAL_UNITS = [
  [1_000_000_000_000n, "TB"],
  [1_000_000_000n, "GB"],
  [1_000_000n, "MB"],
  [1_000n, "KB"],
] as const;
const BINARY_UNITS = [
  [1024n ** 4n, "TB"],
  [1024n ** 3n, "GB"],
  [1024n ** 2n, "MB"],
  [1024n, "KB"],
] as const;
type Options = { quality?: ReadQuality; signed?: boolean };

function formatValue(bytes: string | null, options: Options, format: (magnitude: bigint) => string) {
  if (bytes === null || options.quality === "unknown") return "未知";
  const value = BigInt(bytes);
  const sign = value < 0n ? "-" : options.signed && value > 0n ? "+" : "";
  const magnitude = value < 0n ? -value : value;
  return (options.quality === "partial" ? "至少 " : "") + sign + format(magnitude);
}

export function formatDiskBytes(bytes: string | null, options: Options & { unit?: SizeUnit } = {}): string {
  return formatValue(bytes, options, (value) => {
    const units = options.unit === "decimal" ? DECIMAL_UNITS : BINARY_UNITS;
    for (const [factor, unit] of units) {
      if (value >= factor) {
        const hundredths = value * 100n / factor;
        return (hundredths / 100n).toString() + "." + (hundredths % 100n).toString().padStart(2, "0") + " " + unit;
      }
    }
    return value.toString() + " B";
  });
}

export function formatExactDiskBytes(bytes: string | null, options: Options = {}): string {
  return formatValue(bytes, options, (value) => value.toLocaleString("zh-CN") + " 字节");
}

export function rankDiskRows<T extends Pick<DiskRow, "bytes" | "quality">>(rows: readonly T[]): T[] {
  const ranked = rows.map((row) => ({
    row, bytes: row.bytes === null || row.quality === "unknown" ? null : BigInt(row.bytes),
  }));
  ranked.sort((a, b) => {
    if (a.bytes === b.bytes) return 0;
    if (a.bytes === null) return 1;
    if (b.bytes === null) return -1;
    return a.bytes > b.bytes ? -1 : 1;
  });
  return ranked.map((item) => item.row);
}

export const DISK_MINIMUMS = [
  { value: "0", binary: "0", label: "全部" },
  { value: "10000000", binary: "10485760", label: "≥10 MB" },
  { value: "100000000", binary: "104857600", label: "≥100 MB" },
  { value: "1000000000", binary: "1073741824", label: "≥1 GB" },
] as const;
export type DiskMinimum = (typeof DISK_MINIMUMS)[number]["value"];

// Keep the existing select values stable; the threshold follows the displayed unit.
export function diskMinimumBytes(minimum: DiskMinimum, unit: SizeUnit): string {
  return unit === "decimal" ? minimum : DISK_MINIMUMS.find(item => item.value === minimum)!.binary;
}

type MeasuredRow = Pick<DiskRow, "bytes"> & Partial<Pick<DiskRow, "quality">>;

export function filterDiskRows<T extends MeasuredRow & Pick<DiskRow, "name">>(rows: readonly T[], search: string,
  minimum: DiskMinimum, unit: SizeUnit = DEFAULT_SIZE_UNIT) {
  const query = search.trim().toLocaleLowerCase();
  const threshold = BigInt(diskMinimumBytes(minimum, unit));
  return rows.filter(row => (!query || row.name.toLocaleLowerCase().includes(query)) &&
    (threshold === 0n || (row.quality !== "unknown" && row.bytes !== null && BigInt(row.bytes) >= threshold)));
}

export function measuredDiskTotal(rows: readonly MeasuredRow[]) {
  return rows.reduce((sum, row) => row.bytes === null || row.quality === "unknown" ? sum : sum + BigInt(row.bytes), 0n);
}

export function diskSharePercent(bytes: string | null, total: bigint): number | null {
  if (bytes === null || total <= 0n) return null;
  const value = BigInt(bytes) * 10000n / total;
  return Number(value > 10000n ? 10000n : value) / 100;
}
