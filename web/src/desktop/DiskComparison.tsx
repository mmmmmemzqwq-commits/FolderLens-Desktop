import { useState } from "react";
import { cn } from "@/lib/utils";
import type { BaselineInfo, CompareRow, DiskCompare, DiskSnapshot } from "./bridge";
import { accentButton, mutedText, primaryButton, secondaryButton, sectionBorder } from "./controls";
import { diskTableBody, diskTableHead } from "./DiskResults";
import { formatDiskBytes, formatExactDiskBytes, SIZE_UNIT_LABELS, type SizeUnit } from "./disk-values";
import { useDiskUnits } from "./disk-units";

const timestampFormat = new Intl.DateTimeFormat("zh-CN", { dateStyle: "medium", timeStyle: "short" });
const snapshotTime = new Intl.DateTimeFormat("zh-CN", { dateStyle: "medium", timeStyle: "medium" });

export function RecordTime({ timestamp, precise }: { timestamp: string; precise?: boolean }) {
  return <time dateTime={timestamp} className="tabular-nums">{(precise ? snapshotTime : timestampFormat).format(new Date(timestamp))}</time>;
}

export function BaselineFacts({ baseline, label, testId, precise }: { baseline: BaselineInfo; label: string; testId?: string; precise?: boolean }) {
  return (
    <div data-testid={testId} className="flex min-w-0 flex-wrap items-baseline gap-x-2 gap-y-0.5 text-xs">
      <span className={mutedText}>{label}</span>
      <code className="desktop-path min-w-0 select-text">{baseline.path}</code>
      <span className={mutedText}>记录时间 <RecordTime timestamp={baseline.savedAt} precise={precise} /></span>
    </div>
  );
}

export function SnapshotResults({ snapshots, snapshotId, comparison, disabled, onSelect, onDelete, onRemember }: {
  snapshots: readonly DiskSnapshot[] | null;
  snapshotId: string | null;
  comparison: DiskCompare | null;
  disabled: boolean;
  onSelect: (id: string) => void;
  onDelete: () => void;
  onRemember: () => void;
}) {
  const selected = snapshots?.find(snapshot => snapshot.id === snapshotId);
  const rows = comparison?.rows;
  const times = snapshots?.map(snapshot => snapshotTime.format(new Date(snapshot.savedAt))) ?? [];
  return (
    <section data-testid="disk-compare-panel" aria-label="和上次比" className="flex min-h-[120px] flex-1 flex-col">
      {snapshots?.length ? (
        <div className={cn("flex min-w-0 flex-wrap items-center gap-x-3 gap-y-2 border-b bg-[#fafbfd] px-4 py-2 dark:bg-[#171d28]", sectionBorder)}>
          <label className="text-sm font-medium" htmlFor="disk-snapshot-select">对比快照</label>
          <select id="disk-snapshot-select" data-testid="disk-snapshot-select" value={snapshotId ?? ""}
            disabled={disabled} onChange={event => onSelect(event.currentTarget.value)}
            className="h-8 min-w-0 max-w-full rounded-md border border-slate-300 bg-white px-2 text-sm dark:border-slate-600 dark:bg-slate-900">
            <option value="" disabled>选择快照</option>
            {snapshots.map((snapshot, index) => <option key={snapshot.id} value={snapshot.id}>
              {times[index]}{times.filter(time => time === times[index]).length > 1 ? `（第 ${index + 1} 条）` : ""}
              {snapshot.readOnly ? "（旧版，只读）" : ""}
            </option>)}
          </select>
          {selected && !selected.readOnly && <button type="button" data-testid="disk-snapshot-delete" disabled={disabled}
            onClick={onDelete} className={cn(secondaryButton, "min-h-8 px-2.5 text-xs")}>删除快照…</button>}
          {selected && <BaselineFacts baseline={selected} label="快照位置" precise />}
          {comparison?.message && <p className={cn("desktop-path basis-full text-xs", mutedText)}>{comparison.message}</p>}
        </div>
      ) : snapshots && (
        <div className="flex flex-wrap items-center gap-3 px-4 py-4">
          <p className={cn("text-sm", mutedText)}>本次扫描位置尚未保存快照。</p>
          <button type="button" data-testid="disk-compare-remember" disabled={disabled} onClick={onRemember} className={accentButton}>记住本次占用</button>
        </div>
      )}
      {!!rows?.length && <ComparisonTable key={snapshotId} rows={rows} />}
      {comparison && !comparison.message && rows?.length === 0 && <p className={cn("px-4 py-3 text-sm", mutedText)}>没有可比较的项目。</p>}
    </section>
  );
}

function formatSide(row: CompareRow, side: "before" | "after", unit: SizeUnit, exact = false) {
  const quality = side === "before" ? row.beforeQuality : row.afterQuality;
  if (quality === null) return "不在清单";
  return exact ? formatExactDiskBytes(row[side], { quality }) : formatDiskBytes(row[side], { quality, unit });
}

function compareDelta(row: CompareRow, unit: SizeUnit, exact = false) {
  if (row.delta === null && row.state.startsWith("已替换")) return exact ? "不同项目，不计算差值" : "不直接相减";
  return exact ? formatExactDiskBytes(row.delta, { signed: true }) : formatDiskBytes(row.delta, { signed: true, unit });
}

function ComparisonTable({ rows }: { rows: CompareRow[] }) {
  const { unit } = useDiskUnits();
  const [selectedIndex, setSelectedIndex] = useState(0);
  const selected = rows[selectedIndex];
  return (
    <div className="desktop-rank">
      <div className="desktop-table-panel">
        <div className="desktop-table-scroll">
          <table aria-label="占用变化" className="w-full min-w-[530px] table-fixed border-collapse text-left text-sm">
            <caption className={cn("px-4 py-1.5 text-left text-xs", mutedText)}>{SIZE_UNIT_LABELS[unit]}</caption>
            <thead className={diskTableHead}>
              <tr>
                <th scope="col" className="py-2 pr-2 pl-4 font-medium">名称</th>
                <th scope="col" className="w-14 px-2 py-2 font-medium">类型</th>
                <th scope="col" className="w-[5.25rem] px-2 py-2 text-right font-medium">上次</th>
                <th scope="col" className="w-[5.25rem] px-2 py-2 text-right font-medium">本次</th>
                <th scope="col" className="w-26 px-2 py-2 text-right font-medium">变化</th>
                <th scope="col" className="w-27 py-2 pr-3 pl-2 font-medium">状态</th>
              </tr>
            </thead>
            <tbody className={diskTableBody}>
              {rows.map((row, index) => (
                <tr key={row.name + ":" + row.kind + ":" + index} onClick={() => setSelectedIndex(index)}
                  className={cn("cursor-pointer", index === selectedIndex ? "bg-[#e5effd] dark:bg-blue-950/60" : "hover:bg-[#f4f7fb] dark:hover:bg-[#222a38]")}>
                  <td className="py-1.5 pr-2 pl-3">
                    <button type="button" title={row.name} aria-pressed={selectedIndex === index} onClick={() => setSelectedIndex(index)}
                      className="block min-h-7 w-full truncate rounded px-1 text-left font-medium">{row.name}</button>
                  </td>
                  <td className={cn("px-2 py-2 text-xs", mutedText)}>{row.kind}</td>
                  <td className="px-2 py-2 text-right text-xs tabular-nums" title={formatSide(row, "before", unit, true)}>{formatSide(row, "before", unit)}</td>
                  <td className="px-2 py-2 text-right text-xs tabular-nums" title={formatSide(row, "after", unit, true)}>{formatSide(row, "after", unit)}</td>
                  <td className="px-2 py-2 text-right text-xs font-medium tabular-nums" title={compareDelta(row, unit, true)}>{compareDelta(row, unit)}</td>
                  <td className={cn("desktop-path py-2 pr-3 pl-2 text-xs", mutedText)}>{row.state}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </div>
      {selected && (
        <aside data-testid="disk-compare-detail" aria-label="对比详情" className={cn("desktop-detail space-y-3 border-t bg-[#fafbfd] dark:bg-[#151a24]", sectionBorder)}>
          <div>
            <h2 className="desktop-path text-sm font-semibold">{selected.name}</h2>
            <p className={cn("desktop-path mt-1 text-xs", mutedText)}>{selected.state}</p>
          </div>
          <dl className="grid grid-cols-[auto_minmax(0,1fr)] gap-x-2 gap-y-1.5 text-xs">
            <dt className={mutedText}>上次精确字节</dt>
            <dd className="desktop-path text-right tabular-nums">{formatSide(selected, "before", unit, true)}</dd>
            <dt className={mutedText}>本次精确字节</dt>
            <dd className="desktop-path text-right tabular-nums">{formatSide(selected, "after", unit, true)}</dd>
            <dt className={mutedText}>精确差值</dt>
            <dd className="desktop-path text-right font-semibold tabular-nums">{compareDelta(selected, unit, true)}</dd>
          </dl>
          {selected.note && <p className={cn("desktop-path text-xs", mutedText)}>{selected.note}</p>}
          {selected.path && <code className="desktop-path block select-text text-xs">{selected.path}</code>}
        </aside>
      )}
    </div>
  );
}

export function CompareResults({ comparison, disabled, onRemember, onScan }: {
  comparison: DiskCompare | null;
  disabled: boolean;
  onRemember: () => void;
  onScan: (path: string) => void;
}) {
  const previous = comparison?.baseline;
  const mismatch = comparison?.state === "mismatch";
  const missing = comparison?.state === "missing";
  const rows = comparison?.rows;
  return (
    <section data-testid="disk-compare-panel" aria-label="和上次比" className="flex min-h-[120px] flex-1 flex-col">
      {(missing || mismatch) ? (
        <div className="flex flex-1 items-center justify-center p-4">
          <div className={cn("w-full max-w-lg space-y-3 rounded-xl border bg-white p-4 dark:bg-[#1a202c]", sectionBorder)}>
            <h2 className="text-sm font-semibold">{missing ? "先记住本次占用" : "请扫描上次的位置"}</h2>
            {previous && <BaselineFacts baseline={previous} label="上次记录" />}
            {comparison?.message && <p className={cn("desktop-path text-xs", mutedText)}>{comparison.message}</p>}
            <div className="flex flex-wrap gap-2">
              {mismatch && previous && (
                <button type="button" data-testid="disk-compare-scan-baseline" disabled={disabled}
                  onClick={() => onScan(previous.path)} className={primaryButton}>扫描上次的位置</button>
              )}
              <button type="button" data-testid={missing ? "disk-compare-remember" : "disk-compare-replace"} disabled={disabled}
                onClick={onRemember} className={missing ? accentButton : secondaryButton}>
                {missing ? "记住本次占用" : "用当前位置替换旧记录…"}
              </button>
            </div>
          </div>
        </div>
      ) : (
        <>
          {(previous || comparison?.message) && (
            <div className={cn("flex flex-wrap items-baseline gap-x-4 gap-y-1 border-b bg-[#fafbfd] px-4 py-2 text-xs dark:bg-[#171d28]", sectionBorder)}>
              {previous && <BaselineFacts baseline={previous} label="对比基准" />}
              {comparison?.message && <p className={cn("desktop-path", mutedText)}>{comparison.message}</p>}
            </div>
          )}
          {rows && rows.length > 0 && <ComparisonTable rows={rows} />}
          {comparison && !comparison.message && rows?.length === 0 && <p className={cn("px-4 py-3 text-sm", mutedText)}>没有可比较的项目。</p>}
        </>
      )}
    </section>
  );
}
