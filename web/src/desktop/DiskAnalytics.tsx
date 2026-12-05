import { useCallback, useEffect, useId, useMemo, useState } from "react";
import { LocateFixed } from "lucide-react";
import { cn } from "@/lib/utils";
import type { DiskAnalysis, DiskCategory } from "./bridge";
import { mutedText, secondaryButton, sectionBorder } from "./controls";
import { DiskFileMenu, type MenuTarget } from "./DiskFileMenu";
import { diskTableBody, diskTableHead, DiskFilters, DiskShare } from "./DiskResults";
import { diskSharePercent, filterDiskRows, formatExactDiskBytes, measuredDiskTotal, SIZE_UNIT_LABELS, type DiskMinimum } from "./disk-values";
import { useDiskUnits } from "./disk-units";

type TopFile = DiskAnalysis["topFiles"][number];
const names = {
  video: "视频", archive: "压缩包/镜像", installer: "安装包", audio: "音频",
  image: "图片", document: "文档", other: "其他",
} satisfies Record<DiskCategory, string>;

function Coverage({ quality }: { quality: DiskAnalysis["quality"] }) {
  if (quality === "complete") return null;
  return <span>{quality === "unknown" ? "统计未知" : "部分可读，仅显示已统计结果"}</span>;
}

export function DiskTypes({ analysis, disabled, onCategory }: {
  analysis: DiskAnalysis | null;
  disabled: boolean;
  onCategory: (category: DiskCategory) => void;
}) {
  const { unit, formatSize } = useDiskUnits();
  const totals = analysis && analysis.quality !== "unknown" ? analysis.categories : [];
  const measured = useMemo(() => measuredDiskTotal(totals), [totals]);
  return (
    <section aria-label="文件类型分布" className="min-h-[8rem] flex-1">
      {analysis && (
        <>
          <div className={cn("flex flex-wrap items-center justify-between gap-2 border-b px-4 py-2 text-xs", sectionBorder, mutedText)}>
            <span>扫描范围内已统计的文件 · {SIZE_UNIT_LABELS[unit]}</span>
            <Coverage quality={analysis.quality} />
          </div>
          {totals.length === 0 && analysis.quality !== "unknown" && <p className={cn("px-4 py-6 text-sm", mutedText)}>没有已统计的文件。</p>}
          <ul className="max-w-4xl divide-y divide-slate-100 px-4 py-1 dark:divide-slate-800">
            {totals.map(item => {
              const percent = diskSharePercent(item.bytes, measured);
              const count = BigInt(item.fileCount).toLocaleString("zh-CN");
              return (
                <li key={item.category}>
                  <button type="button" data-testid="disk-category" disabled={disabled} onClick={() => onCategory(item.category)}
                    className="w-full rounded-md px-2 py-2 text-left hover:bg-blue-50/60 disabled:opacity-60 dark:hover:bg-blue-950/30">
                    <span className="flex min-w-0 flex-wrap items-baseline justify-between gap-x-3 gap-y-0.5">
                      <span className="text-sm font-medium">{names[item.category]}</span>
                      <span className={cn("flex flex-wrap items-baseline gap-x-3 text-xs tabular-nums", mutedText)}>
                        <span>{count} 个文件</span>
                        <span title={formatExactDiskBytes(item.bytes)}>{formatSize(item.bytes)}</span>
                      </span>
                    </span>
                    {percent !== null && <DiskShare percent={percent} />}
                  </button>
                </li>
              );
            })}
          </ul>
        </>
      )}
    </section>
  );
}

export function DiskTopFiles({ analysis, category, active, disabled, onClearCategory, onLocate }: {
  analysis: DiskAnalysis | null;
  category: DiskCategory | null;
  active: boolean;
  disabled: boolean;
  onClearCategory: () => void;
  onLocate: (file: TopFile) => void;
}) {
  const { unit, formatSize } = useDiskUnits();
  const [search, setSearch] = useState("");
  const [minimum, setMinimum] = useState<DiskMinimum>("0");
  const [menu, setMenu] = useState<MenuTarget<TopFile> | null>(null);
  const menuId = useId();
  const rows = useMemo(() => filterDiskRows(analysis?.topFiles ?? [], search, minimum, unit), [analysis, search, minimum, unit]);
  const dismiss = useCallback((restoreFocus: boolean) => {
    setMenu(null);
    if (restoreFocus && menu?.trigger.isConnected) menu.trigger.focus({ preventScroll: true });
  }, [menu]);
  useEffect(() => { if (!active) setMenu(null); }, [active]);

  function showMenu(target: MenuTarget<TopFile>) {
    if (!disabled && target.row.canLocate) setMenu(target);
  }

  return (
    <section aria-label="大文件排行" className="desktop-rank">
      <div className="desktop-table-panel">
        <DiskFilters search={search} minimum={minimum} onChange={(text, bytes) => {
          setMenu(null);
          setSearch(text);
          setMinimum(bytes);
        }} />
        <div className={cn("flex flex-wrap items-center justify-between gap-2 border-b px-4 py-1.5 text-xs", sectionBorder, mutedText)}>
          <span>{category === null ? "扫描范围内的前 100 个文件" : `${names[category]} · 最多 100 个`} · {SIZE_UNIT_LABELS[unit]}</span>
          {analysis && <Coverage quality={analysis.quality} />}
          {category !== null && (
            <button type="button" data-testid="disk-clear-category" disabled={disabled}
              className={cn(secondaryButton, "min-h-7 px-2 text-xs")} onClick={onClearCategory}>查看所有类型</button>
          )}
        </div>
        {analysis && analysis.quality !== "unknown" && (
          <div className="desktop-table-scroll">
            <table aria-label="大文件排行" className="w-full min-w-[350px] table-fixed border-collapse text-left text-sm">
              <thead className={diskTableHead}>
                <tr>
                  <th scope="col" className="py-2 pr-1 pl-4 font-medium">名称</th>
                  <th scope="col" className="w-24 px-2 text-right font-medium" title="按逻辑大小统计">占用大小</th>
                  <th scope="col" className="w-28 px-2 text-left font-medium">位置</th>
                </tr>
              </thead>
              <tbody className={diskTableBody}>
                {rows.map(row => (
                  <tr key={row.id} data-testid="disk-top-row" onContextMenu={event => {
                    event.preventDefault();
                    const trigger = event.currentTarget.querySelector("button");
                    if (trigger) showMenu({ row, trigger, source: "row", point: { x: event.clientX, y: event.clientY } });
                  }}>
                    <td className="py-1.5 pr-2 pl-4">
                      <span className="desktop-path font-medium">{row.name}</span>
                      <code className={cn("desktop-path block text-xs", mutedText)}>{row.fullPath}</code>
                    </td>
                    <td className="px-2 text-right text-xs tabular-nums" title={formatExactDiskBytes(row.bytes)}>{formatSize(row.bytes)}</td>
                    <td className="px-2">
                      <button type="button" data-testid="disk-top-locate" disabled={disabled || !row.canLocate}
                        aria-haspopup="menu" aria-keyshortcuts="Shift+F10 ContextMenu"
                        className={cn(secondaryButton, "min-h-7 gap-1 px-1.5 text-xs")}
                        onKeyDown={event => {
                          if ((event.shiftKey && event.key === "F10") || event.key === "ContextMenu") {
                            event.preventDefault();
                            showMenu({ row, trigger: event.currentTarget, source: "row" });
                          }
                        }}
                        onClick={() => onLocate(row)}>
                        <LocateFixed className="size-3.5 shrink-0" aria-hidden="true" />查看所在位置
                      </button>
                    </td>
                  </tr>
                ))}
                {!rows.length && <tr><td colSpan={3} className={cn("p-6 text-center", mutedText)}>没有符合条件的大文件。</td></tr>}
              </tbody>
            </table>
          </div>
        )}
      </div>
      {menu && active && (
        <DiskFileMenu id={menuId} target={menu} locateOnly disabled={disabled} onDismiss={dismiss}
          onLocate={row => { dismiss(true); onLocate(row); }} />
      )}
    </section>
  );
}
