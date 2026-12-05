import { ArrowDown, ArrowUp, Info, RefreshCw, Search, TriangleAlert } from "lucide-react";
import { ConfirmDialog } from "./ConfirmDialog";
import { cn } from "@/lib/utils";
import type { AppAttempt, AppCheck, AppInspection, DesktopBridge } from "./bridge";
import { accentButton, mutedText, secondaryButton, sectionBorder } from "./controls";
import { formatExactDiskBytes, SIZE_UNIT_LABELS } from "./disk-values";
import { useDiskUnits } from "./disk-units";
import { useDesktopUninstall, type AppSourceFilter } from "./useDesktopUninstall";
import { AppIcon } from "./AppIcon";
import type { AppSortKey } from "./app-sort";

const inspectionLabels: Record<AppInspection["state"], string> = {
  vendor: "软件自带卸载程序",
  windows: "Windows 原生卸载",
  store: "Microsoft Store 应用移除",
  missing: "找不到卸载文件",
  unverified: "无法核实卸载目标",
  unsupported: "不支持的卸载方式",
  changed: "安装登记已变化",
};

const attemptLabels: Record<AppAttempt["state"], string> = {
  started: "已启动卸载程序",
  requested: "已发出卸载请求",
  cancelled: "已取消卸载请求",
  notSent: "未发出卸载请求",
  failed: "Windows 未完成应用移除",
  uncertain: "未确认请求是否送达",
  changed: "安装登记已变化，未提交",
};

const checkLabels: Record<AppCheck["state"], string> = {
  present: "安装记录仍在",
  removed: "安装记录已移除",
  changed: "安装登记已变化",
  unknown: "无法核实安装记录",
};
const storeCheckLabels: Record<AppCheck["state"], string> = {
  present: "当前用户仍安装此应用包",
  removed: "当前用户的应用包已移除",
  changed: "应用包已变化",
  unknown: "无法核实应用包",
};
const sources = { all: "全部", desktop: "桌面软件", store: "商店应用" } satisfies Record<AppSourceFilter, string>;

function AppTarget({ inspection, inDialog = false }: { inspection: AppInspection; inDialog?: boolean }) {
  const ready = inspection.state === "vendor" || inspection.state === "windows";
  return (
    <>
      {inspection.path !== null && (
        <div>
          <dt className={mutedText}>{inspection.state === "store" ? "应用包安装路径" : "卸载程序路径"}</dt>
          <dd data-testid={inDialog ? undefined : "apps-path"} className="desktop-path mt-0.5 font-mono">{inspection.path}</dd>
        </div>
      )}
      {!inDialog && inspection.signature && (
        <div><dt className={mutedText}>签名状态</dt><dd className="desktop-path mt-0.5">{inspection.signature}</dd></div>
      )}
      {ready && (
        <div>
          <dt className={mutedText}>参数</dt>
          <dd className="mt-0.5">
            {inspection.arguments.length ? (
              <ol className="ml-5 list-decimal space-y-0.5">
                {inspection.arguments.map((argument, index) => (
                  <li key={index}><code className="desktop-path whitespace-pre-wrap">{argument || '""'}</code></li>
                ))}
              </ol>
            ) : "无"}
          </dd>
        </div>
      )}
    </>
  );
}

function AppRiskWarning({ inspection }: { inspection: AppInspection }) {
  if (inspection.state !== "vendor" && inspection.state !== "windows") return null;
  const unsigned = inspection.signature === "未检测到数字签名";
  const nonStandard = inspection.nonStandardDirectory === true;
  if (!unsigned && !nonStandard) return null;

  return (
    <div data-testid="apps-risk-warning" role="note" className="flex gap-2 rounded-md border border-amber-300 bg-amber-50 p-2.5 text-xs leading-relaxed text-amber-950 dark:border-amber-700 dark:bg-amber-950/45 dark:text-amber-100">
      <TriangleAlert aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
      <div className="space-y-1">
        {unsigned && <p>未检测到此卸载程序的数字签名，请确认软件来源可信后再启动。</p>}
        {nonStandard && <p>卸载程序不在默认 Program Files 目录。{inspection.mayPrompt ?
          "若 Windows 请求授权，请核对发行商与程序路径后再继续。" : "请先核对卸载程序路径与来源。"}</p>}
      </div>
    </div>
  );
}

export function DesktopUninstallPage({ bridge, onLocation }: { bridge: DesktopBridge; onLocation: (path: string) => Promise<void> }) {
  const { unit, formatSize } = useDiskUnits();
  const app = useDesktopUninstall(bridge, onLocation);
  const { inventory, selection, rows } = app;
  const row = selection?.row;
  const inspection = selection?.inspection;
  const attempt = selection?.attempt;
  const check = selection?.check;
  const phase = selection?.phase;
  const isVendor = inspection?.state === "vendor";
  const isStore = inspection?.state === "store";
  const hasFallback = Boolean(selection &&
    (inspection ? ["missing", "unverified", "unsupported"].includes(inspection.state) : selection.error) &&
    (phase === "idle" || phase === "settings"));
  function sortButton(key: AppSortKey, label: string, alignment = "") {
    const direction = app.sort.key === key ? app.sort.direction : null;
    const Arrow = direction === "ascending" ? ArrowUp : ArrowDown;
    return <button type="button" data-testid={"apps-sort-" + key} aria-pressed={direction !== null}
      title={key === "sizeBytes" ? SIZE_UNIT_LABELS[unit] : undefined}
      aria-label={direction === null ? label : label + (direction === "ascending" ? "，升序" : "，降序")}
      onClick={() => app.changeSort(key)} className={cn("inline-flex min-w-0 items-center gap-0.5 text-left leading-tight", alignment)}>
      {label}{direction && <Arrow className="size-3 shrink-0" aria-hidden="true" />}
    </button>;
  }

  return (
    <>
      <div className={cn("flex flex-wrap items-center gap-x-4 gap-y-2 border-b bg-white px-4 py-3 dark:bg-[#1a202c]", sectionBorder)}>
        <h1 className="mr-auto text-base font-semibold">软件卸载</h1>
        <div role="group" aria-label="软件来源" className="flex flex-wrap gap-1">
          {(Object.keys(sources) as AppSourceFilter[]).map((key) =>
            <button type="button" key={key} data-testid={`apps-source-${key}`} aria-pressed={app.source === key}
              className={cn(secondaryButton, "min-h-8 px-2 text-xs", app.source === key &&
                "border-blue-500 bg-blue-50 text-blue-800 dark:border-blue-400 dark:bg-blue-950 dark:text-blue-200")}
              onClick={() => app.updateSource(key)}>{sources[key]}</button>)}
        </div>
        <label className="relative flex min-w-[min(100%,200px)] flex-1 items-center sm:max-w-[300px]">
          <span className="sr-only">筛选软件名称或发布者</span>
          <Search aria-hidden="true" className={cn("pointer-events-none absolute left-2.5 size-4", mutedText)} />
          <input
            data-testid="apps-filter" type="search" autoComplete="off" spellCheck={false}
            className="h-9 w-full min-w-0 rounded-lg border border-[#cbd5e1] bg-[#f8fafc] pr-2.5 pl-8 text-sm placeholder:text-[#526074] dark:border-slate-600 dark:bg-slate-900 dark:placeholder:text-slate-400"
            placeholder="筛选软件名称或发布者" value={app.filter} onChange={(event) => app.updateFilter(event.currentTarget.value)}
          />
        </label>
        <button type="button" data-testid="apps-refresh" disabled={inventory.kind === "loading"} onClick={app.refresh} className={secondaryButton}>
          <RefreshCw aria-hidden="true" className="size-3.5" />刷新列表
        </button>
      </div>

      {inventory.kind === "ready" && inventory.data.notes.length > 0 && (
        <div role="status" aria-label="软件列表读取提示" className="flex max-h-[24vh] shrink-0 items-start gap-1.5 overflow-auto border-b border-amber-200 bg-amber-50/80 px-4 py-2 text-xs text-amber-900 dark:border-amber-800/60 dark:bg-amber-950/35 dark:text-amber-200">
          <Info aria-hidden="true" className="size-3.5 shrink-0" />
          <ul className="desktop-path min-w-0 space-y-1">
            {inventory.data.notes.map((note, index) => <li key={index}>{note}</li>)}
          </ul>
        </div>
      )}

      <div className="desktop-apps-grid">
        <section aria-label="已安装软件" aria-busy={inventory.kind === "loading"} className="desktop-apps-inventory min-w-0 bg-white dark:bg-[#1a202c]">
          <div className={cn("desktop-apps-columns border-b bg-[#f7f9fc] px-4 py-2 text-xs font-medium dark:bg-[#151a24]", sectionBorder, mutedText)}>
            {sortButton("name", "软件名称")}<span>发布者</span>{sortButton("sizeBytes", "登记大小", "justify-end")}
            {sortButton("installDate", "安装日期", "justify-end")}
          </div>
          <div className="desktop-apps-list">
            {inventory.kind === "loading" && <p role="status" className={cn("p-4 text-sm", mutedText)}>正在读取安装记录…</p>}
            {inventory.kind === "error" && <p role="alert" className="desktop-path p-4 text-sm text-red-800 dark:text-red-300">未能读取软件列表。{inventory.message}</p>}
            {inventory.kind === "ready" && rows.length === 0 && <p role="status" className={cn("p-4 text-sm", mutedText)}>{app.filter.trim() || app.source !== "all" ? "没有匹配的软件。" : "没有可读的安装记录。"}</p>}
            {!!rows.length && (
              <ul aria-label="软件列表">
                {rows.map((item) => (
                  <li key={item.id}>
                    <button
                      type="button" data-testid="apps-row" aria-pressed={item.id === row?.id}
                      onClick={() => void app.inspect(item)}
                      className={cn(
                        "desktop-apps-columns w-full items-center border-b px-4 py-2 text-left text-sm focus-visible:outline-offset-[-2px]", sectionBorder,
                        item.id === row?.id ? "bg-[#e9f1ff] text-[#15479a] dark:bg-[#1c304d] dark:text-blue-200" : "hover:bg-[#f3f6fb] dark:hover:bg-[#222c3c]",
                      )}
                    >
                      <span className="flex min-w-0 items-center gap-1.5"><AppIcon value={item.iconDataUrl} />
                        <span className="desktop-path min-w-0 font-medium">{item.name}</span>
                      </span>
                      <span className={cn("desktop-path min-w-0 text-xs", mutedText)}>{item.publisher || "未知"}</span>
                      <span className={cn("desktop-path min-w-0 text-right text-xs tabular-nums", mutedText)} title={formatExactDiskBytes(item.sizeBytes)}>{formatSize(item.sizeBytes)}</span>
                      <span className={cn("min-w-0 text-right text-xs tabular-nums", mutedText)}>{item.installDate ?? "未知"}</span>
                    </button>
                  </li>
                ))}
              </ul>
            )}
          </div>
        </section>

        <aside aria-label="软件详情" data-testid="apps-detail" className={cn("desktop-apps-detail min-w-0 border-t bg-[#f8fafc] p-4 dark:bg-[#151a24]", sectionBorder)}>
          {!row ? (
            <p className={cn("text-sm", mutedText)}>选择软件查看详情。</p>
          ) : (
            <div className="space-y-3">
              <h2 className="desktop-path text-base font-semibold">{row.name}</h2>
              <dl className="space-y-2 text-xs">
                <div><dt className={mutedText}>发布者</dt><dd className="desktop-path mt-0.5">{row.publisher || "未知"}</dd></div>
                <div><dt className={mutedText}>登记来源</dt><dd className="desktop-path mt-0.5 font-mono">{row.source}</dd></div>
                <div><dt className={mutedText}>版本</dt><dd className="desktop-path mt-0.5">{row.displayVersion ?? "未知"}</dd></div>
                <div><dt className={mutedText}>安装日期</dt><dd className="mt-0.5">{row.installDate ?? "未知"}</dd></div>
                {row.installLocation && !isStore && <div><dt className={mutedText}>登记安装位置</dt><dd className="desktop-path mt-0.5">{row.installLocation}</dd></div>}
                {inspection && <AppTarget inspection={inspection} />}
              </dl>
              {phase === "inspecting" && <p role="status" className={cn("text-sm", mutedText)}>正在核实卸载目标…</p>}
              {inspection && (
                <div className={cn("border-t pt-3 text-sm", sectionBorder)} role="status">
                  <p className="font-medium">{inspectionLabels[inspection.state]}</p>
                  {inspection.message && inspection.message !== inspectionLabels[inspection.state] && <p className={cn("desktop-path mt-1 text-xs", mutedText)}>{inspection.message}</p>}
                </div>
              )}
              {inspection && <AppRiskWarning inspection={inspection} />}
              {app.canConfirm && (
                <button type="button" data-testid="apps-action" onClick={app.askConfirmation} className={accentButton}>卸载选中软件</button>
              )}
              {hasFallback && (
                <button type="button" data-testid="apps-settings" disabled={phase === "settings"} onClick={() => void app.openSettings()} className={cn(secondaryButton, "whitespace-normal text-left")}>
                  打开 Windows 应用列表（备用入口）
                </button>
              )}
              {selection?.error && <p role="alert" className="desktop-path text-xs text-red-800 dark:text-red-300">{selection.error}</p>}

              {(phase === "submitting" || attempt) && (
                <div className={cn("space-y-2 rounded-lg border bg-white p-3 text-xs dark:bg-[#1a202c]", sectionBorder)}>
                  <div role="status" data-testid="apps-status">
                    {phase === "submitting" && <p className="font-medium">正在提交卸载请求…</p>}
                    {attempt && (
                      <>
                        <p className="font-semibold">{attemptLabels[attempt.state]}</p>
                        {attempt.message !== attemptLabels[attempt.state] && <p className={cn("desktop-path mt-1", mutedText)}>{attempt.message}</p>}
                      </>
                    )}
                  </div>
                  {attempt?.canCheck && (
                    <button type="button" data-testid="apps-check" disabled={phase === "checking"} onClick={() => void app.checkOriginalRecord()} className={cn(secondaryButton, "min-h-8 text-xs")}>
                      <RefreshCw aria-hidden="true" className={cn("size-3.5", phase === "checking" && "animate-spin motion-reduce:animate-none")} />
                      {phase === "checking" ? "正在核对…" : "检查卸载结果"}
                    </button>
                  )}
                  {check && (
                    <div data-testid="apps-check-result" role="status" className={cn("space-y-1 border-t pt-2", sectionBorder)}>
                      <p className="font-semibold">{(row.packageManaged ? storeCheckLabels : checkLabels)[check.state]}</p>
                      {check.message !== (row.packageManaged ? storeCheckLabels : checkLabels)[check.state] && <p className={cn("desktop-path", mutedText)}>{check.message}</p>}
                      {!row.packageManaged && <p className={mutedText}>不扫描残留文件，不统计释放空间。</p>}
                      {check.canInspectLocation && <div className="space-y-1">
                        <p className={mutedText}>原安装目录仍存在。</p>
                        <button type="button" data-testid="apps-inspect-location" className={cn(secondaryButton, "min-h-8 whitespace-normal text-left")}
                          disabled={phase !== "idle"} onClick={() => void app.inspectLocation()}>
                          在磁盘占用中查看原安装目录
                        </button>
                      </div>}
                    </div>
                  )}
                </div>
              )}
            </div>
          )}
        </aside>
      </div>

      {row && inspection && (
        <ConfirmDialog
          open={app.canConfirm && Boolean(selection?.confirming)}
          title={isStore ? `为当前用户移除「${row.name}」？` : isVendor ? `启动「${row.name}」的卸载程序？` : `由 Windows 卸载「${row.name}」？`}
          confirmLabel={isStore ? "移除应用" : isVendor ? "启动卸载程序" : "卸载"}
          tone="warning" defaultFocusCancel
          onCancel={app.cancelConfirmation} onConfirm={() => void app.submit()}
        >
          <div className="flex items-center gap-2.5">
            <AppIcon value={row.iconDataUrl} />
            <div className="min-w-0">
              <p data-testid="apps-confirm-name" className="desktop-path font-semibold">{row.name}</p>
              <p className={cn("desktop-path text-xs", mutedText)}>发布者：{row.publisher || "未知"}</p>
            </div>
          </div>
          <p className="mt-3">{isStore ? "Windows 将为当前用户移除该商店应用，应用的本机数据可能一并移除。" :
            isVendor ? "将打开软件自带的卸载程序，请按提示完成。" : "将向 Windows 提交卸载请求，请按提示完成。"}</p>
          {inspection.signature && <p className={cn("desktop-path mt-1 text-xs", mutedText)}>签名状态：{inspection.signature}</p>}
          {inspection.state === "windows" && inspection.message && (
            <p className={cn("desktop-path mt-1 text-xs", mutedText)}>{inspection.message}</p>
          )}
          {inspection.mayPrompt && <p className={cn("mt-3 text-xs", mutedText)}>Windows 可能要求管理员确认。请查看 Windows 确认窗口，无需用管理员身份重开 FolderLens。</p>}
          <div className="mt-3 empty:hidden"><AppRiskWarning inspection={inspection} /></div>
          <details data-testid="apps-confirm-technical" className={cn("mt-3 border-t pt-2", sectionBorder)}>
            <summary tabIndex={0} className="cursor-pointer rounded text-xs font-medium">查看技术细节</summary>
            <dl className="mt-2 space-y-2 text-xs">
              <AppTarget inspection={inspection} inDialog />
              <div><dt className={mutedText}>登记来源</dt><dd className="desktop-path mt-0.5 font-mono">{row.source}</dd></div>
            </dl>
          </details>
        </ConfirmDialog>
      )}
    </>
  );
}
