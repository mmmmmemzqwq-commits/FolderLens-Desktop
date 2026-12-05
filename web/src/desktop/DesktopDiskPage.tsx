import { useLayoutEffect, useRef, useState } from "react";
import { ArrowLeft, BookmarkCheck, ClipboardPaste, CornerLeftUp, ExternalLink, FolderSearch, HardDrive, History, Info, RefreshCw } from "lucide-react";
import { cn } from "@/lib/utils";
import { ConfirmDialog } from "./ConfirmDialog";
import type { DesktopBridge } from "./bridge";
import { RankResults } from "./DiskResults";
import { BaselineFacts, CompareResults, SnapshotResults } from "./DiskComparison";
import { DiskTopFiles, DiskTypes } from "./DiskAnalytics";
import { formatExactDiskBytes } from "./disk-values";
import type { DiskShortcutKind } from "./disk-info-protocol";
import { useDiskUnits } from "./disk-units";
import { accentButton, mutedText, primaryButton, secondaryButton, sectionBorder } from "./controls";
import { useDiskSession } from "./useDiskSession";

const inputStyle = "h-9 min-w-0 flex-1 rounded-lg border border-[#cbd5e1] bg-[#f8fafc] px-3 text-sm text-[#141923] placeholder:text-[#64748b] disabled:opacity-55 dark:border-slate-600 dark:bg-slate-900 dark:text-slate-100 dark:placeholder:text-slate-400";
const tabStyle = "inline-flex min-h-8 shrink-0 items-center gap-1.5 rounded-md px-3 py-1 text-sm font-medium transition-colors disabled:opacity-50";
const activeTab = "bg-white text-[#141923] shadow-xs dark:bg-slate-700 dark:text-white";
const inactiveTab = "text-[#526074] hover:text-[#141923] dark:text-slate-400 dark:hover:text-slate-200";

const folderLabels: Record<DiskShortcutKind, string> = { downloads: "下载", desktop: "桌面", documents: "文档" };
export type DiskPrefill = { path: string; source: "home" | "uninstall" };

export function DesktopDiskPage({ bridge, active, prefill }: {
  bridge: DesktopBridge | null;
  onNotify: (message: string, error?: boolean) => void;
  active: boolean;
  prefill?: DiskPrefill | null;
}) {
  const { formatSize } = useDiskUnits();
  const disk = useDiskSession(bridge, active);
  const { page, busy, feedback, info, infoError, manualPath, replace, view, files, baseline, fileResultVersion, retained, snapshotDelete } = disk;
  const currentPathRef = useRef<HTMLElement>(null);
  const manualPathRef = useRef<HTMLInputElement>(null);
  const focusedResult = useRef(fileResultVersion);
  const usedPrefill = useRef<typeof prefill>(null);
  const [dismissedPrefill, setDismissedPrefill] = useState<typeof prefill>(null);
  const setManualPath = disk.setManualPath;
  useLayoutEffect(() => {
    if (!active || focusedResult.current === fileResultVersion) return;
    focusedResult.current = fileResultVersion;
    (currentPathRef.current ?? manualPathRef.current)?.focus();
  }, [active, fileResultVersion]);
  useLayoutEffect(() => {
    if (!active || !prefill || usedPrefill.current === prefill) return;
    usedPrefill.current = prefill;
    setManualPath(prefill.path); // Retain the user's explicit Scan button as the only scan trigger.
    manualPathRef.current?.focus({ preventScroll: true });
  }, [active, prefill, setManualPath]);
  const infoLoading = Boolean(bridge && !info && !infoError);
  const disableActions = !bridge || !active || infoLoading || busy !== null || replace !== null || files.confirmation !== null || snapshotDelete !== null;
  const busyLabel = busy?.phase === "cancelling" ? "正在等待取消确认" :
    busy?.phase === "draining" ? "正在结束本次操作" : busy?.label;
  const systemLetter = info?.systemRoot?.match(/^([a-z]):/i)?.[1]?.toUpperCase();
  const systemLabel = systemLetter ? "查看 " + systemLetter + " 盘占用" : "查看系统盘占用";
  const trimmedManual = manualPath.trim();
  // Compare the display choice only. The system action still sends the host's
  // canonical root, and a different selection sends the original trimmed input.
  const rootKey = (path: string) => path.replace(/[\\/]+$/u, "").toLowerCase();
  const selectedSystem = !!(trimmedManual && info?.systemRoot && rootKey(trimmedManual) === rootKey(info.systemRoot));
  const showSelectedAction = !!trimmedManual && !selectedSystem;
  const blankTitle = selectedSystem ? "已准备好" + systemLabel :
    showSelectedAction ? "已选择扫描位置" : infoLoading ? "正在读取系统盘" : "选择一个位置查看占用";
  const volumeDrive = page?.rootPath.match(/^([a-z]:)/i)?.[1]?.toUpperCase();
  const canGoUp = Boolean(page && page.path !== page.rootPath);
  const isNotRootSummary = canGoUp || Boolean(page?.locatedId);
  const modern = page?.fromCache !== undefined;
  const pageNotice = view === "ranking" ? page?.notice : null;
  const confirmation = files.confirmation;
  const crossVolume = confirmation?.kind === "crossVolumeMove";
  const recycling = confirmation?.kind === "recycle";
  const launchSystem = () => { if (info?.systemRoot) disk.scan(info.systemRoot); };
  const scanManual = () => {
    if (disableActions || !trimmedManual) return;
    setDismissedPrefill(prefill);
    disk.scan(trimmedManual);
  };
  const fillShortcut = (path: string) => {
    if (disableActions) return;
    setDismissedPrefill(prefill);
    setManualPath(path);
    manualPathRef.current?.focus({ preventScroll: true });
  };

  return (
    <>
      <div className={cn("flex flex-wrap items-center gap-2 border-b bg-white px-4 py-3 dark:bg-[#1a202c]", sectionBorder)}>
        <button
          type="button" data-testid="disk-scan-system" disabled={disableActions || !info?.systemRoot}
          onClick={launchSystem}
          title={info?.systemRoot ?? undefined} className={primaryButton}
        >
          <HardDrive aria-hidden="true" className="size-4" />
          {systemLabel}
        </button>
        <button type="button" data-testid="disk-choose-folder" disabled={disableActions} onClick={disk.chooseFolder} className={secondaryButton}>
          <FolderSearch aria-hidden="true" className="size-4" />选择文件夹…
        </button>
        <form onSubmit={(event) => {
          event.preventDefault();
          scanManual();
        }} className="flex min-w-[min(100%,200px)] flex-1 items-center gap-1.5">
          <label htmlFor="disk-path" className="sr-only">手动输入扫描路径</label>
          <input
            id="disk-path" ref={manualPathRef} data-testid="disk-manual-path" type="text" autoComplete="off" spellCheck={false}
            placeholder="输入完整路径" value={manualPath} onChange={(event) => disk.setManualPath(event.currentTarget.value)}
            disabled={disableActions} className={inputStyle}
          />
          <button type="submit" data-testid="disk-scan-path" disabled={disableActions || !trimmedManual} className={secondaryButton}>扫描</button>
        </form>
        {active && info && !!((info.knownFolders?.length ?? 0) + (info.fixedRoots?.length ?? 0)) && (
          <div data-testid="disk-shortcuts" role="group" aria-label="常用位置" className="flex basis-full flex-wrap items-center gap-1.5">
            <span className={cn("mr-1 text-xs", mutedText)}>常用位置</span>
            {info.knownFolders?.map(({ kind, path }) => (
              <button key={kind} type="button" data-testid={"disk-shortcut-" + kind} disabled={disableActions}
                onClick={() => fillShortcut(path)} className={cn(secondaryButton, "min-h-8 px-2 text-xs")}>{folderLabels[kind]}</button>
            ))}
            {info.fixedRoots?.map(root => (
              <button key={root} type="button" data-testid="disk-shortcut-root" data-root={root} disabled={disableActions}
                onClick={() => fillShortcut(root)} className={cn(secondaryButton, "min-h-8 px-2 text-xs")}>{root.slice(0, 2)} 盘</button>
            ))}
          </div>
        )}
      </div>

      {active && prefill?.source === "uninstall" && prefill !== dismissedPrefill && manualPath === prefill.path && (
        <p role="status" data-testid="disk-uninstall-prefill"
          className="border-b border-blue-200 bg-blue-50 px-4 py-2 text-sm text-blue-950 dark:border-blue-900/60 dark:bg-blue-950/30 dark:text-blue-100">
          已为你填入原安装目录，点击「扫描」可查看是否还有残留文件。
        </p>
      )}

      {!bridge ? (
        <div className="flex flex-1 items-center justify-center p-5">
          <div role="alert" data-testid="host-connection-error" className={cn("w-full max-w-md rounded-xl border bg-white p-6 shadow-xs dark:bg-[#1a202c]", sectionBorder)}>
            <h1 className="font-semibold">未连接到桌面宿主</h1>
            <p className={cn("mt-1.5 text-sm", mutedText)}>请从 FolderLens 桌面应用重新打开。</p>
          </div>
        </div>
      ) : null}

      {(infoError || info?.systemRoot === null) && (
        <div role="alert" data-testid="host-info-error" className={cn("flex flex-wrap items-center justify-between gap-2 border-b bg-[#f7f9fc] px-4 py-2 text-sm dark:bg-[#151a24]", sectionBorder)}>
          <span>未能识别系统盘。{infoError}</span>
          <button type="button" disabled={disableActions} onClick={disk.retryInfo} className={secondaryButton}>重新读取系统盘</button>
        </div>
      )}

      {busy && !busy.quiet && (
        <section data-testid="disk-progress" aria-label="正在处理" className={cn("border-b bg-white px-4 py-2.5 dark:bg-[#1a202c]", sectionBorder)}>
          <div className="flex flex-wrap items-start justify-between gap-2">
            <div aria-live="polite" className="min-w-0 flex-1 text-sm">
              <div className="flex items-center gap-2 font-semibold">
                <RefreshCw aria-hidden="true" className="size-4 shrink-0 animate-spin text-[#0f62fe] motion-reduce:animate-none dark:text-blue-400" />
                <span>{busyLabel}</span>
              </div>
              {busy.path && <code className={cn("desktop-path mt-1 block text-xs", mutedText)}>{busy.path}</code>}
              {busy.phase === "waiting" && busy.progress && <p className={cn("desktop-path mt-1 text-xs", mutedText)}>{busy.progress}</p>}
              {busy.cancelNotice && <p className="mt-1 text-xs text-amber-800 dark:text-amber-300">{busy.cancelNotice}</p>}
            </div>
            {busy.cancellable && (
              <button type="button" data-testid="disk-cancel" disabled={busy.phase !== "waiting"} onClick={disk.cancelRequest} className={secondaryButton}>取消</button>
            )}
          </div>
          <div role="progressbar" aria-label={busyLabel} className="mt-2 h-1.5 overflow-hidden rounded-full bg-blue-100 dark:bg-slate-700">
            <div className="desktop-indeterminate h-full w-[35%] rounded-full bg-[#0f62fe] dark:bg-blue-400" />
          </div>
        </section>
      )}

      {(pageNotice || feedback) && (
        <div data-testid="disk-notice">
          {feedback && (
            <div className={cn(
              "flex flex-wrap items-center justify-between gap-2 border-b px-4 py-2 text-sm",
              feedback.tone === "error" ? "border-red-200 bg-red-50 text-red-900 dark:border-red-900/60 dark:bg-red-950/30 dark:text-red-200" :
              feedback.tone === "success" ? "border-blue-200 bg-blue-50 text-[#1e3a5f] dark:border-blue-900/60 dark:bg-blue-950/30 dark:text-blue-200" :
              "border-[#dce2ea] bg-[#f8fafc] text-[#334155] dark:border-[#2a3342] dark:bg-[#151a24] dark:text-slate-200",
            )}>
              <p className="desktop-path min-w-0 flex-1" role={feedback.tone === "error" ? "alert" : "status"}>{feedback.message}</p>
              {feedback.retry && <button type="button" data-testid="disk-retry" disabled={disableActions} onClick={feedback.retry.run} className={secondaryButton}>{feedback.retry.label}</button>}
            </div>
          )}
          {pageNotice && (
            <p className="desktop-path flex items-start gap-1.5 border-b border-amber-200 bg-amber-50/80 px-4 py-2 text-xs text-amber-900 dark:border-amber-800/60 dark:bg-amber-950/35 dark:text-amber-200">
              <Info aria-hidden="true" className="size-3.5 shrink-0" />{pageNotice}
            </p>
          )}
        </div>
      )}

      {bridge && !page && !busy && !feedback ? (
        <div className="flex flex-1 items-center justify-center p-5">
          <div className={cn("w-full max-w-lg rounded-xl border bg-white p-6 shadow-xs dark:bg-[#1a202c]", sectionBorder)}>
            <h1 className="text-lg font-semibold">{blankTitle}</h1>
            {trimmedManual && <code data-testid="disk-empty-selected-path" className={cn("desktop-path mt-1 block select-text text-sm", mutedText)}>
              {trimmedManual}
            </code>}
            <div className="mt-3 flex flex-wrap gap-2">
              {showSelectedAction && <button type="button" data-testid="disk-scan-prefill-empty"
                disabled={disableActions} onClick={scanManual} className={primaryButton}>
                <HardDrive aria-hidden="true" className="size-4" />扫描此位置
              </button>}
              <button type="button" data-testid="disk-scan-system-empty" aria-label={showSelectedAction ? undefined : "立即" + systemLabel}
                disabled={disableActions || !info?.systemRoot} onClick={launchSystem}
                className={showSelectedAction ? secondaryButton : primaryButton}>
                <HardDrive aria-hidden="true" className="size-4" />{showSelectedAction ? "改为" + systemLabel : systemLabel}
              </button>
            </div>
          </div>
        </div>
      ) : null}

      {page && (
        <>
          <div className={cn("flex flex-wrap items-start gap-x-5 gap-y-1 border-b bg-[#f7f9fc] px-4 py-2 text-xs dark:bg-[#151a24]", sectionBorder)}>
            <div className="flex shrink-0 flex-wrap items-center gap-1.5">
              <span className={mutedText}>所在磁盘{volumeDrive ? " " + volumeDrive : ""}</span>
              <strong className="font-semibold tabular-nums" title={"可用 " + formatExactDiskBytes(page.volumeFreeBytes) + " / 共 " + formatExactDiskBytes(page.volumeTotalBytes)}>
                可用 {formatSize(page.volumeFreeBytes)} / 共 {formatSize(page.volumeTotalBytes)}
              </strong>
            </div>
            <div className="flex min-w-0 items-start gap-1.5">
              <span className={cn("shrink-0", mutedText)}>{retained ? "上次扫描范围" : "本次扫描范围"}</span>
              <div className="flex min-w-0 flex-wrap gap-x-2 gap-y-0.5">
                <code className="desktop-path min-w-0 select-text">{page.rootPath}</code>
                {page.rootBytes !== undefined && (
                  <span data-testid="disk-root-bytes" title={formatExactDiskBytes(page.rootBytes, { quality: page.rootQuality })} className="tabular-nums">
                    已统计 {formatSize(page.rootBytes, { quality: page.rootQuality })}
                  </span>
                )}
              </div>
            </div>
            {baseline && view !== "compare" && <BaselineFacts testId="disk-baseline-summary" baseline={baseline} label="已记住" />}
          </div>

          <div className={cn("flex flex-wrap items-center justify-between gap-2 border-b bg-white px-4 py-2 dark:bg-[#1a202c]", sectionBorder)}>
            <div className="flex min-w-0 flex-wrap items-center gap-1 rounded-lg bg-[#eef2f7] p-0.5 dark:bg-slate-800" aria-label="占用视图" role="group">
              <button type="button" data-testid="disk-ranking" aria-pressed={view === "ranking"} disabled={disableActions} onClick={disk.showRanking} className={cn(tabStyle, view === "ranking" ? activeTab : inactiveTab)}>
                占用排行
              </button>
              {modern && <>
                <button type="button" data-testid="disk-top" aria-pressed={view === "top"} disabled={disableActions}
                  onClick={() => disk.showAnalysis("top")} className={cn(tabStyle, view === "top" ? activeTab : inactiveTab)}>大文件排行</button>
                <button type="button" data-testid="disk-types" aria-pressed={view === "types"} disabled={disableActions}
                  onClick={() => disk.showAnalysis("types")} className={cn(tabStyle, view === "types" ? activeTab : inactiveTab)}>文件类型分布</button>
              </>}
              <button type="button" data-testid="disk-compare" aria-pressed={view === "compare"} disabled={disableActions} onClick={disk.compare} className={cn(tabStyle, view === "compare" ? activeTab : inactiveTab)}>
                <History aria-hidden="true" className="size-3.5" />和上次比
              </button>
            </div>
            <div className="flex flex-wrap items-center gap-1.5">
              <button type="button" data-testid="disk-remember" disabled={disableActions} onClick={() => disk.saveBaseline(page.scanId, false)} className={accentButton}>
                <BookmarkCheck aria-hidden="true" className="size-3.5" />记住本次占用
              </button>
              <button type="button" data-testid="disk-open-root" disabled={disableActions}
                onClick={() => files.open("root")} className={secondaryButton}>
                <ExternalLink aria-hidden="true" className="size-3.5" />打开扫描根目录
              </button>
              <button type="button" data-testid="disk-rescan" disabled={disableActions} onClick={() => disk.scan(page.rootPath)} className={secondaryButton}>
                <RefreshCw aria-hidden="true" className="size-3.5" />重新扫描
              </button>
            </div>
          </div>

          <div className={cn("desktop-root-actions items-center gap-2 border-b bg-[#f8fafc] px-4 py-2 text-xs dark:bg-[#141923]", sectionBorder)}>
            <button type="button" data-testid="disk-up" disabled={disableActions || !canGoUp} onClick={() => disk.navigate("disk.up")} className={cn(secondaryButton, "min-h-7 px-2.5 py-1 text-xs")}>
              <CornerLeftUp aria-hidden="true" className="size-3.5" />上一级
            </button>
            <button type="button" data-testid="disk-root" disabled={disableActions || !isNotRootSummary} onClick={() => disk.navigate("disk.root")} className={cn(secondaryButton, "min-h-7 px-2.5 py-1 text-xs")}>
              <ArrowLeft aria-hidden="true" className="size-3.5" />返回总览
            </button>
            {isNotRootSummary && (
              <button type="button" data-testid="disk-open-current" disabled={disableActions} onClick={() => files.open("current")}
                className={cn(secondaryButton, "min-h-7 px-2.5 py-1 text-xs")}>
                <ExternalLink aria-hidden="true" className="size-3.5" />打开当前目录
              </button>
            )}
            {modern && (canGoUp || page.fromCache) && (
              <button type="button" data-testid="disk-refresh" disabled={disableActions} onClick={disk.refresh}
                className={cn(secondaryButton, "min-h-7 px-2.5 py-1 text-xs")}>
                <RefreshCw aria-hidden="true" className="size-3.5" />刷新当前目录
              </button>
            )}
            {view === "ranking" && !disk.selected && (files.canPaste || isNotRootSummary) && (
              <button type="button" data-testid="disk-paste-current" aria-disabled={disableActions || !files.canPaste || undefined}
                title={files.canPaste ? undefined : "先在本窗口复制或剪切项目"}
                onClick={() => { if (!disableActions && files.canPaste) files.run("paste"); }}
                className={cn(secondaryButton, "min-h-7 px-2.5 py-1 text-xs aria-disabled:opacity-50")}>
                <ClipboardPaste aria-hidden="true" className="size-3.5" />粘贴到当前目录
              </button>
            )}
            <div className="flex min-w-0 items-start gap-1.5">
              <span className={cn("shrink-0", mutedText)}>当前目录</span>
              <code ref={currentPathRef} tabIndex={-1} data-testid="disk-current-path" className="desktop-path min-w-0 select-text rounded-sm">{page.path}</code>
            </div>
            {page.fromCache && <span data-testid="disk-cache-note" className={mutedText}>基于本次扫描缓存</span>}
          </div>

          {view === "compare"
            ? modern
              ? <SnapshotResults snapshots={disk.snapshots} snapshotId={disk.snapshotId} comparison={disk.comparison} disabled={disableActions}
                  onSelect={disk.selectSnapshot} onDelete={disk.prepareSnapshotDelete} onRemember={() => disk.saveBaseline(page.scanId, false)} />
              : <CompareResults comparison={disk.comparison} disabled={disableActions} onScan={disk.scan}
                  onRemember={() => disk.saveBaseline(page.scanId, false)} />
            : view === "types"
              ? <DiskTypes analysis={disk.analysis} disabled={disableActions} onCategory={category => disk.showAnalysis("top", category)} />
              : view === "top"
                ? <DiskTopFiles key={`${page.scanId}:${disk.analysisCategory ?? ""}`} active={active} analysis={disk.analysis}
                    category={disk.analysisCategory} disabled={disableActions} onClearCategory={() => disk.showAnalysis("top")} onLocate={disk.openTop} />
                : <RankResults key={page.scanId} page={page} rows={disk.rows} selected={disk.selected} disabled={disableActions}
                    active={active} canPaste={files.canPaste} onSelect={disk.selectRow} onClearSelection={disk.clearSelection}
                    onOpen={disk.openRow} onFileAction={files.run} />}
        </>
      )}

      <ConfirmDialog
        open={active && replace !== null}
        title="替换上次记录？"
        confirmLabel="替换记录"
        defaultFocusCancel
        onCancel={disk.cancelReplace}
        onConfirm={() => { if (replace) disk.saveBaseline(replace.scanId, true); }}
      >
        <div className="space-y-2">
          <p className="desktop-path">{replace?.message || "只保留一份记录。替换后，原记录将不可用于比较。"}</p>
          {replace?.baseline && <BaselineFacts label="旧记录位置" baseline={replace.baseline} />}
          {page && <div className="flex items-start gap-2 text-xs"><span className={cn("shrink-0", mutedText)}>新记录位置</span><code className="desktop-path min-w-0 select-text">{page.rootPath}</code></div>}
        </div>
      </ConfirmDialog>

      <ConfirmDialog open={active && snapshotDelete !== null} title="删除这条快照？" confirmLabel="删除快照"
        tone="danger" onCancel={disk.cancelSnapshotDelete} onConfirm={disk.deleteSnapshot}>
        <div className="space-y-2">
          <p>只删除快照记录，不改动源文件。</p>
          {snapshotDelete && <BaselineFacts baseline={snapshotDelete.snapshot} label="快照位置" precise />}
        </div>
      </ConfirmDialog>

      <ConfirmDialog
        open={active && confirmation !== null}
        title={recycling ? "移入回收站" : crossVolume ? "跨盘移动" : "粘贴到当前目录"}
        confirmLabel={recycling ? "移入回收站" : crossVolume ? "确认跨盘移动" : "确认粘贴"}
        tone={recycling || crossVolume ? "warning" : "primary"}
        onCancel={files.cancel}
        onConfirm={files.submit}
      >
        {confirmation && (
          <div className="space-y-2">
            <p>{recycling ? "移入系统回收站（可还原，非永久删除）。无法回收时不执行。" : crossVolume
              ? "先复制并核验目标副本，再将源项移入源盘回收站。源盘不会立即腾出同等可用空间。"
              : confirmation.message}</p>
            <dl className="space-y-1.5 rounded-lg border border-slate-200 bg-[#f8fafc] p-2 text-xs dark:border-slate-700 dark:bg-slate-900">
              <dt className={mutedText}>{recycling ? "项目路径" : "源路径"}</dt>
              <dd><code className="desktop-path select-text">{confirmation.sourcePath}</code></dd>
              {confirmation.destinationPath !== null && <>
                <dt className={mutedText}>目标目录</dt>
                <dd><code className="desktop-path select-text">{confirmation.destinationPath}</code></dd>
              </>}
            </dl>
          </div>
        )}
      </ConfirmDialog>
    </>
  );
}
