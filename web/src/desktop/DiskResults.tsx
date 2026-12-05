import { useCallback, useEffect, useId, useMemo, useRef, useState } from "react";
import { AlertTriangle, Copy, ExternalLink, File, Folder, FolderOpen, LocateFixed, MoreHorizontal } from "lucide-react";
import { cn } from "@/lib/utils";
import type { DiskPage, DiskRow } from "./bridge";
import { DISK_MINIMUMS, diskMinimumBytes, diskSharePercent, filterDiskRows, formatExactDiskBytes, measuredDiskTotal, SIZE_UNIT_LABELS, type DiskMinimum } from "./disk-values";
import { useDiskUnits } from "./disk-units";
import { accentButton, mutedText, secondaryButton, sectionBorder } from "./controls";
import { DiskFileMenu, type MenuTarget } from "./DiskFileMenu";
import { NoviceHint } from "./NoviceHint";
import { diskNoviceHint } from "./novice-hints";
import { canActOnRow, type DiskFileAction } from "./useDiskFileActions";

export const diskTableHead = "sticky top-0 z-10 border-b border-[#dce2ea] bg-[#f4f6f9] text-xs text-[#526074] dark:border-[#2a3342] dark:bg-[#151a24] dark:text-slate-400";
export const diskTableBody = "divide-y divide-[#edf1f6] bg-white dark:divide-[#232c3b] dark:bg-[#1a202c]";

export function DiskFilters({ search, minimum, onChange }: {
  search: string;
  minimum: DiskMinimum;
  onChange: (search: string, minimum: DiskMinimum) => void;
}) {
  const { unit } = useDiskUnits();
  return (
    <div className={cn("flex flex-wrap gap-2 border-b bg-[#fafbfd] px-4 py-2 dark:bg-[#171d28]", sectionBorder)}>
      <input data-testid="disk-search" type="search" aria-label="按名称搜索" placeholder="按名称搜索" value={search}
        onChange={event => onChange(event.currentTarget.value, minimum)}
        className="h-8 min-w-[min(100%,9rem)] flex-1 rounded-md border border-[#cbd5e1] bg-white px-2 text-sm dark:border-slate-600 dark:bg-slate-900" />
      <select data-testid="disk-minimum-size" aria-label="最小体积（按已统计字节）" value={minimum}
        onChange={event => {
          const value = DISK_MINIMUMS.find(item => item.value === event.currentTarget.value);
          if (value) onChange(search, value.value);
        }}
        className="h-8 max-w-full rounded-md border border-[#cbd5e1] bg-white px-2 text-sm dark:border-slate-600 dark:bg-slate-900">
        {DISK_MINIMUMS.map(item => <option value={item.value} key={item.value}
          title={item.value === "0" ? undefined : formatExactDiskBytes(diskMinimumBytes(item.value, unit))}>{item.label}</option>)}
      </select>
    </div>
  );
}

export function DiskShare({ percent, testId }: { percent: number; testId?: string }) {
  const label = "占已统计字节 " + percent.toLocaleString("zh-CN", { maximumFractionDigits: 2 }) + "%";
  return (
    <span data-testid={testId} role="img" aria-label={label} title={label}
      className="mt-1 block h-1 overflow-hidden rounded-full bg-[#e9eff6] dark:bg-slate-700">
      <span className="block h-full rounded-full bg-[#7eafe7] dark:bg-[#5d91cb]" style={{ width: percent + "%" }} />
    </span>
  );
}

function rowStatus(row: DiskRow): string {
  if (row.status) return row.status;
  return row.quality === "partial" ? "部分可读" : row.quality === "unknown" ? "无法读取" : "完整";
}

function EntryIcon({ row }: { row: DiskRow }) {
  return row.kind === "folder"
    ? <Folder aria-hidden="true" className="size-4 shrink-0 text-[#b45309] dark:text-amber-400" />
    : <File aria-hidden="true" className="size-4 shrink-0 text-[#475569] dark:text-slate-400" />;
}

function Details({ row, parentPath, disabled, menuId, menuOpen, onOpen, onFileAction, onMenu }: {
  row: DiskRow | null;
  parentPath: string;
  disabled: boolean;
  menuId: string;
  menuOpen: boolean;
  onOpen: (row: DiskRow) => void;
  onFileAction: (action: DiskFileAction, row: DiskRow) => void;
  onMenu: (target: MenuTarget) => void;
}) {
  const { formatSize } = useDiskUnits();
  const verified = row !== null && canActOnRow(row);
  const hint = row && diskNoviceHint(row, parentPath);
  return (
    <aside data-testid="disk-detail" aria-label="项目详情" className={cn("desktop-detail border-t bg-[#fafbfd] dark:bg-[#151a24]", sectionBorder)}>
      {row ? (
        <div className="flex flex-col gap-3">
          <div className="flex items-start gap-2">
            <EntryIcon row={row} />
            <h2 className="desktop-path min-w-0 text-sm font-semibold leading-tight">{row.name}</h2>
          </div>
          <dl className="grid grid-cols-[4.25rem_1fr] gap-x-2 gap-y-1.5 text-xs">
            <dt className={mutedText}>类型</dt>
            <dd>{row.kind === "folder" ? "文件夹" : "文件"}</dd>
            <dt className={mutedText}>逻辑大小</dt>
            <dd className="font-medium tabular-nums" title={formatExactDiskBytes(row.bytes, { quality: row.quality })}>{formatSize(row.bytes, { quality: row.quality })}</dd>
            <dt className={mutedText}>精确字节</dt>
            <dd className="desktop-path min-w-0 tabular-nums">{formatExactDiskBytes(row.bytes, { quality: row.quality })}</dd>
            <dt className={mutedText}>状态</dt>
            <dd className={cn("desktop-path min-w-0", row.quality === "partial" && "text-amber-800 dark:text-amber-300")}>{rowStatus(row)}</dd>
          </dl>
          <div>
            <div className="mb-1 flex flex-wrap items-center justify-between gap-x-2 text-xs">
              <span className={mutedText}>完整路径</span>
              <button type="button" data-testid="disk-copy-path" disabled={disabled || !verified}
                onClick={() => onFileAction("copyPath", row)}
                className="inline-flex items-center gap-1 font-medium text-[#0f62fe] hover:underline disabled:opacity-50 disabled:no-underline dark:text-blue-400">
                <Copy aria-hidden="true" className="size-3" />复制路径
              </button>
            </div>
            <code className="desktop-path block select-text rounded-lg border border-[#e5eaf2] bg-white p-2 text-xs leading-relaxed text-[#334155] dark:border-slate-700 dark:bg-slate-900 dark:text-slate-200">{row.fullPath}</code>
          </div>
          {hint && <NoviceHint hint={hint} />}
          {row.kind === "folder" && row.canBrowse && (
            <button type="button" data-testid="disk-enter" disabled={disabled} onClick={() => onOpen(row)} className={accentButton}>
              <FolderOpen aria-hidden="true" className="size-4" />进入文件夹
            </button>
          )}
          {row.kind === "file" && row.canLocate && (
            <button type="button" data-testid="disk-locate" disabled={disabled} onClick={() => onOpen(row)} className={accentButton} title="在应用内定位，不运行文件">
              <LocateFixed aria-hidden="true" className="size-4" />查看所在位置
            </button>
          )}
          {verified && (
            <button type="button" data-testid="disk-open-explorer" disabled={disabled} onClick={() => onFileAction("open", row)}
              className={cn(secondaryButton, "whitespace-normal text-xs")}
              title={row.kind === "file" ? "在资源管理器定位，不运行文件" : undefined}>
              <ExternalLink aria-hidden="true" className="size-3.5 shrink-0" />
              {row.kind === "folder" ? "在资源管理器打开所选文件夹" : "在资源管理器打开所在目录"}
            </button>
          )}
          <button
            type="button" data-testid="disk-file-more" aria-haspopup="menu" aria-expanded={menuOpen}
            aria-controls={menuOpen ? menuId : undefined} aria-disabled={disabled || undefined}
            onClick={event => { if (!disabled) onMenu({ row, source: "details", trigger: event.currentTarget }); }}
            className="inline-flex min-h-8 items-center justify-center gap-1.5 rounded-lg px-2.5 py-1 text-xs font-medium text-[#526074] hover:bg-slate-100 aria-disabled:opacity-50 dark:text-slate-300 dark:hover:bg-slate-800"
          >
            <MoreHorizontal aria-hidden="true" className="size-4 shrink-0" />次要文件操作
          </button>
        </div>
      ) : (
        <span className={cn("text-xs", mutedText)}>选择一项查看详情</span>
      )}
    </aside>
  );
}

export function RankResults({ page, rows, selected, disabled, active: activePage, canPaste, onSelect, onClearSelection, onOpen, onFileAction }: {
  page: DiskPage;
  rows: DiskRow[];
  selected: DiskRow | null;
  disabled: boolean;
  active: boolean;
  canPaste: boolean;
  onSelect: (id: string) => void;
  onClearSelection: () => void;
  onOpen: (row: DiskRow) => void;
  onFileAction: (action: DiskFileAction, row: DiskRow) => void;
}) {
  const { unit, formatSize } = useDiskUnits();
  const locatedRef = useRef<HTMLTableRowElement>(null);
  const menuId = useId();
  const [menu, setMenu] = useState<MenuTarget | null>(null);
  const [search, setSearch] = useState("");
  const [minimum, setMinimum] = useState<DiskMinimum>("0");
  const visibleRows = useMemo(() => filterDiskRows(rows, search, minimum, unit), [rows, search, minimum, unit]);
  const measured = useMemo(() => page.currentBytes === undefined ? measuredDiskTotal(rows)
    : BigInt(page.currentBytes ?? "0"), [page.currentBytes, rows]);
  const visibleSelection = selected && visibleRows.includes(selected) ? selected : null;
  const shownMenu = activePage && menu?.row.id === visibleSelection?.id ? menu : null;
  const dismiss = useCallback((restoreFocus: boolean) => {
    setMenu(null);
    if (restoreFocus && menu?.trigger.isConnected) menu.trigger.focus({ preventScroll: true });
  }, [menu]);
  useEffect(() => { if (!shownMenu && menu) setMenu(null); }, [shownMenu, menu]);
  useEffect(() => {
    if (!page.locatedId || !locatedRef.current) return;
    locatedRef.current.scrollIntoView({ block: "nearest" });
    locatedRef.current.querySelector("button")?.focus({ preventScroll: true });
  }, [page.scanId, page.locatedId]);
  const isRanking = page.path === page.rootPath && !page.locatedId;

  function filter(value: string, size: DiskMinimum) {
    if (selected && !filterDiskRows([selected], value, size, unit).length) {
      setMenu(null);
      onClearSelection();
    }
    setSearch(value);
    setMinimum(size);
  }

  function showMenu(target: MenuTarget) {
    if (disabled) return;
    if (target.source === "details" && shownMenu?.trigger === target.trigger) {
      dismiss(true);
      return;
    }
    onSelect(target.row.id);
    setMenu(target);
  }

  return (
    <div className="desktop-rank">
      <div className="desktop-table-panel">
        {page.fromCache !== undefined && <DiskFilters search={search} minimum={minimum} onChange={filter} />}
        <div className={cn("flex flex-wrap items-center justify-between gap-x-2 gap-y-1 border-b bg-[#fafbfd] px-4 py-1.5 text-xs dark:bg-[#171d28]", sectionBorder, mutedText)}>
          <span>{isRanking ? "按占用大小排列" : "目录内容"} · <span data-testid="disk-size-unit">{SIZE_UNIT_LABELS[unit]}</span></span>
          <span className="tabular-nums">{visibleRows.length === rows.length ? `共 ${rows.length} 项` : `${visibleRows.length} / ${rows.length} 项`}</span>
        </div>
        <div className="desktop-table-scroll">
          <table aria-label={isRanking ? "占用排行" : "目录内容"} className="w-full min-w-[365px] table-fixed border-collapse text-left text-sm">
            <thead className={diskTableHead}>
              <tr>
                <th scope="col" className="py-2 pr-2 pl-4 font-medium">名称</th>
                <th scope="col" className="w-16 px-2 py-2 font-medium">类型</th>
                <th scope="col" className="w-28 px-2 py-2 text-right font-medium" title="按逻辑大小统计">占用大小</th>
                <th scope="col" className="w-28 py-2 pr-3 pl-2 font-medium">状态</th>
              </tr>
            </thead>
            <tbody className={diskTableBody}>
              {visibleRows.map(row => {
                const active = visibleSelection?.id === row.id;
                const located = page.locatedId === row.id;
                const percent = row.quality === "unknown" ? null : diskSharePercent(row.bytes, measured);
                return (
                  <tr
                    ref={located ? locatedRef : undefined}
                    key={row.id} data-testid="disk-row" data-row-kind={row.kind}
                    onClick={() => onSelect(row.id)}
                    onDoubleClick={() => { if (!disabled) onOpen(row); }}
                    onContextMenu={event => {
                      event.preventDefault();
                      const trigger = event.currentTarget.querySelector("button");
                      if (trigger) showMenu({ row, trigger, source: "row", point: { x: event.clientX, y: event.clientY } });
                    }}
                    className={cn(
                      "cursor-pointer transition-colors motion-reduce:transition-none",
                      active ? "bg-[#e5effd] dark:bg-blue-950/60" : "hover:bg-[#f4f7fb] dark:hover:bg-[#222a38]",
                      located && "ring-2 ring-inset ring-[#0f62fe] dark:ring-blue-400",
                    )}
                  >
                    <td className="py-1.5 pr-1 pl-3">
                      <button
                        type="button" aria-pressed={active} aria-current={located ? "location" : undefined}
                        aria-label={row.name} title={row.name}
                        aria-haspopup="menu" aria-keyshortcuts="Shift+F10 ContextMenu"
                        onKeyDown={(event) => {
                          if ((event.shiftKey && event.key === "F10") || event.key === "ContextMenu") {
                            event.preventDefault();
                            showMenu({ row, trigger: event.currentTarget, source: "row" });
                            return;
                          }
                          if (event.key !== "Enter" || disabled) return;
                          event.preventDefault();
                          onSelect(row.id);
                          onOpen(row);
                        }}
                        className="flex min-h-7 w-full min-w-0 items-center gap-2 rounded px-1 text-left font-medium"
                      >
                        <EntryIcon row={row} />
                        <span className="truncate">{row.name}</span>
                        {rows[0]?.id === row.id && isRanking && row.bytes !== null && row.quality !== "unknown" && (
                          <span className="hidden shrink-0 rounded bg-[#eef2f7] px-1.5 py-0.5 text-[11px] text-[#334155] sm:inline dark:bg-slate-700 dark:text-slate-200">已读最大</span>
                        )}
                        {located && <span className="shrink-0 rounded bg-[#0f62fe] px-1.5 py-0.5 text-[11px] text-white">已定位</span>}
                      </button>
                    </td>
                    <td className={cn("px-2 py-2 text-xs", mutedText)}>{row.kind === "folder" ? "文件夹" : "文件"}</td>
                    <td className="px-2 py-2 text-right font-medium tabular-nums" title={formatExactDiskBytes(row.bytes, { quality: row.quality })}>
                      {formatSize(row.bytes, { quality: row.quality })}
                      {percent !== null && <DiskShare percent={percent} testId="disk-row-share" />}
                    </td>
                    <td className={cn("py-2 pr-3 pl-2 text-xs", row.quality === "partial" ? "text-amber-800 dark:text-amber-300" : mutedText)}>
                      <span className="flex min-w-0 items-start gap-1">
                        {row.quality === "partial" && <AlertTriangle aria-hidden="true" className="mt-px size-3.5 shrink-0" />}
                        <span className="desktop-path">{rowStatus(row)}</span>
                      </span>
                    </td>
                  </tr>
                );
              })}
              {visibleRows.length === 0 && (
                <tr><td colSpan={4} className={cn("px-4 py-10 text-center", mutedText)}>{rows.length ? "没有符合筛选条件的项目。" : "没有可显示的项目。"}</td></tr>
              )}
            </tbody>
          </table>
        </div>
      </div>
      <Details row={visibleSelection} parentPath={page.path} disabled={disabled} onOpen={onOpen} onFileAction={onFileAction}
        menuId={menuId} menuOpen={shownMenu?.source === "details"} onMenu={showMenu} />
      {shownMenu && (
        <DiskFileMenu id={menuId} target={shownMenu} canPaste={canPaste} disabled={disabled} onDismiss={dismiss}
          onAction={(action, row) => { dismiss(true); onFileAction(action, row); }} />
      )}
    </div>
  );
}
