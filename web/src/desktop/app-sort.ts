import type { AppRecord } from "./bridge";

export type AppSortKey = "name" | "sizeBytes" | "installDate";
export type SortDirection = "ascending" | "descending";
const names = new Intl.Collator(undefined, { numeric: true, sensitivity: "base" });

export function sortApplications<T extends Pick<AppRecord, "name" | "sizeBytes" | "installDate" | "id">>(
  rows: readonly T[], key: AppSortKey, direction: SortDirection,
): T[] {
  const sign = direction === "ascending" ? 1 : -1;
  return [...rows].sort((a, b) => {
    const first = a[key], second = b[key];
    if (first == null && second != null) return 1;
    if (first != null && second == null) return -1;
    let comparison = 0;
    if (first != null && second != null) {
      if (key === "sizeBytes") {
        const av = BigInt(first), bv = BigInt(second);
        comparison = av < bv ? -1 : av > bv ? 1 : 0;
      } else if (key === "installDate") comparison = first < second ? -1 : first > second ? 1 : 0;
      else comparison = names.compare(first, second);
    }
    return comparison * sign || names.compare(a.name, b.name) || (a.id < b.id ? -1 : a.id > b.id ? 1 : 0);
  });
}
