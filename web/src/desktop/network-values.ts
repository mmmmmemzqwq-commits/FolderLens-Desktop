import type { NetworkMode, NetworkPoint, NetworkRow } from "./network-protocol";
import { formatDiskBytes, formatExactDiskBytes, type SizeUnit } from "./disk-values.ts";

export type NetworkRateDirection = "downBps" | "upBps";
type SeriesPoint = { ageSeconds: number; bps: number };

export function buildNetworkSeries(points: NetworkPoint[], direction: NetworkRateDirection): SeriesPoint[][] {
  const segments: SeriesPoint[][] = [];
  let current: SeriesPoint[] = [];
  for (const point of points) {
    const value = point[direction];
    const previous = current.at(-1);
    if (value === null || (previous !== undefined && previous.ageSeconds - point.ageSeconds > 3)) {
      if (current.length) segments.push(current);
      current = [];
    }
    if (value !== null) current.push({ ageSeconds: point.ageSeconds, bps: value });
  }
  if (current.length) segments.push(current);
  return segments;
}

const units = ["B/s", "KB/s", "MB/s", "GB/s", "TB/s", "PB/s", "EB/s"];
const scalar = new Intl.NumberFormat("zh-CN", { maximumFractionDigits: 1, useGrouping: false });

export function formatNetworkRate(bps: number | null): string {
  if (bps === null) return "未知";
  if (bps > 0 && bps < 0.1) return "<0.1 B/s";
  let unit = 0;
  while (bps >= 1000 && unit < units.length - 1) { bps /= 1000; unit++; }
  const amount = bps >= 10_000 ? bps.toExponential(2) : scalar.format(bps);
  return amount + " " + units[unit];
}

export const formatTcpConnections = (value: number | null): string => value === null ? "未知" : value + " 个";

export type NetworkSortColumn = "name" | "pid" | "up" | "down" | "total" | "tcp";
export type NetworkSort = { key: NetworkSortColumn; direction: "ascending" | "descending" };
type NetworkOrder = NetworkSort | { key: "combined"; direction: "descending" };
const names = new Intl.Collator("zh-CN", { numeric: true, sensitivity: "base" });

export function filterNetworkRows<T extends Pick<NetworkRow, "name" | "pid">>(rows: readonly T[], search: string): T[] {
  const needle = search.trim().toLocaleLowerCase();
  return rows.filter(row => row.name.toLocaleLowerCase().includes(needle) || String(row.pid).includes(needle));
}

export function networkTotalBytes(row: NetworkRow): bigint | null {
  return row.sessionUpBytes == null || row.sessionDownBytes == null ? null :
    BigInt(row.sessionUpBytes) + BigInt(row.sessionDownBytes);
}

export function activeNetworkOrder(mode: NetworkMode | undefined, sort: NetworkSort | null): NetworkOrder {
  return sort ?? { key: mode === "traffic" ? "combined" : "tcp", direction: "descending" };
}

function sortValue(row: NetworkRow, key: Exclude<NetworkOrder["key"], "name">): number | bigint | null {
  switch (key) {
    case "pid": return row.pid;
    case "up": return row.upBps;
    case "down": return row.downBps;
    case "total": return networkTotalBytes(row);
    case "tcp": return row.tcpConnections;
    case "combined": return row.upBps === null || row.downBps === null ? null : row.upBps / 2 + row.downBps / 2;
  }
}

export function orderNetworkRows<T extends NetworkRow>(rows: readonly T[], mode: NetworkMode | undefined, sort: NetworkSort | null): T[] {
  const { key, direction } = activeNetworkOrder(mode, sort);
  const sign = direction === "ascending" ? 1 : -1;
  const fallback = (a: T, b: T) => names.compare(a.name, b.name) || a.pid - b.pid ||
    a.id.localeCompare(b.id);
  if (key === "name") return [...rows].sort((a, b) => sign * names.compare(a.name, b.name) || fallback(a, b));
  return rows.map(row => ({ row, value: sortValue(row, key) })).sort((a, b) => {
    if (a.value === null) return b.value === null ? fallback(a.row, b.row) : 1;
    if (b.value === null) return -1;
    return (a.value < b.value ? -sign : a.value > b.value ? sign : 0) || fallback(a.row, b.row);
  }).map(item => item.row);
}

/** Never interpolate across missing samples. A cursor farther than 0.7s reads unknown. */
export function nearestNetworkPoint(points: readonly NetworkPoint[], ageSeconds: number): NetworkPoint | null {
  let result: NetworkPoint | null = null;
  let distance = 0.7;
  for (const point of points) {
    const difference = Math.abs(point.ageSeconds - ageSeconds);
    if (difference > distance) continue;
    distance = difference;
    result = point;
  }
  return result;
}

export const formatNetworkBytes = (bytes?: string | null, unit?: SizeUnit) => formatDiskBytes(bytes ?? null, { unit });
export const formatExactNetworkBytes = (bytes?: string | null) => formatExactDiskBytes(bytes ?? null);
