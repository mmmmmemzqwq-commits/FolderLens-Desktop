import { useEffect, useRef, useState } from "react";
import { ExternalLink, RefreshCw, Search, TriangleAlert } from "lucide-react";
import { ConfirmDialog } from "./ConfirmDialog";
import { cn } from "@/lib/utils";
import type { DesktopBridge } from "./bridge";
import { mutedText, primaryButton, secondaryButton, sectionBorder } from "./controls";
import { NoviceHint } from "./NoviceHint";
import { processNoviceHint } from "./novice-hints";
import { startupManagementKind, startupTool, type StartupKind, type StartupRow, type StartupStatus } from "./startup-protocol";
import { useDesktopStartup } from "./useDesktopStartup";
import "./startup.css";

const statusText: Record<StartupStatus, string> = {
  enabled: "已开启",
  disabled: "已关闭",
  unknown: "未知",
};

const attributionText: Record<StartupRow["attribution"], string> = {
  verified: "已核实",
  inferred: "推测",
  unverified: "未核实",
};

function StatusBadge({ row }: { row: StartupRow }) {
  const manual = row.status === "disabled" && row.modern?.kind === "service" && row.modern.triggers.includes("手动");
  return <span className={cn("startup-state", "startup-state--" + row.status, manual && "startup-state--manual")}>
    {statusText[row.status]}{manual ? " · 手动" : ""}
  </span>;
}

type ManagementKind = ReturnType<typeof startupManagementKind>;
function actionLabels(kind: ManagementKind, enable: boolean) {
  if (kind === "service") return enable
    ? { button: "恢复自动启动…", title: "恢复此服务的自动启动？", confirm: "确认恢复自动" }
    : { button: "取消开机自启（设为手动）…", title: "将此服务设为手动启动？", confirm: "确认设为手动" };
  if (kind === "task") return enable
    ? { button: "启用此计划任务…", title: "启用此计划任务？", confirm: "确认启用任务" }
    : { button: "禁用此计划任务…", title: "禁用此计划任务？", confirm: "确认禁用任务" };
  return enable
    ? { button: "开启开机自启", title: "开启开机自启？", confirm: "确认开启自启" }
    : { button: "关闭开机自启", title: "关闭开机自启？", confirm: "确认关闭自启" };
}

function transitionLabel(status: StartupStatus, kind: ManagementKind) {
  return statusText[status] + (kind === "service" && status !== "unknown" ? (status === "enabled" ? " · 自动" : " · 手动") : "");
}

function readonlyExplanation(row: StartupRow): string {
  switch (row.modern?.kind) {
    case "task": return "此项由 Windows 任务计划程序管理，为防止误操作，请按需在系统工具中查看。";
    case "service": return "此项由 Windows 服务管理，为防止误操作，请按需在系统工具中查看。";
    case "msix": return "此项在应用中登记，实际开关状态请按需在 Windows 启动设置中核对。";
    default: return row.status === "unknown" ? "这里无法确认此项是否随开机启动，可按需打开 Windows 启动设置核对。"
      : "此项不能在这里修改，可按需打开 Windows 启动设置核对。";
  }
}
type StateFilter = "all" | "enabled" | "disabled" | "readonly";
const filterControl = "h-8 min-w-0 rounded-md border border-slate-300 bg-white px-2 text-xs dark:border-slate-600 dark:bg-slate-900";

export function DesktopStartupPage({ bridge, initialEnabledOnly = false }: { bridge: DesktopBridge; initialEnabledOnly?: boolean }) {
  const actions = useDesktopStartup(bridge);
  const { inventory, row: selected, phase, confirmation, feedback } = actions.view;
  const [query, setQuery] = useState("");
  const [sourceFilter, setSourceFilter] = useState<"all" | StartupKind>("all");
  const [stateFilter, setStateFilter] = useState<StateFilter>(initialEnabledOnly ? "enabled" : "all");
  const needle = query.trim().toLocaleLowerCase();
  function matches(entry: StartupRow) {
    return (sourceFilter === "all" || sourceFilter === (entry.modern?.kind ?? "classic")) &&
      (stateFilter === "all" || (stateFilter === "readonly" ? !entry.canChange : entry.status === stateFilter)) &&
      [entry.name, entry.software, entry.source, entry.modern?.publisher ?? "", entry.modern?.location ?? ""]
        .some(value => value.toLocaleLowerCase().includes(needle));
  }
  const displayed = inventory?.rows.filter(matches) ?? [];
  const row = selected && matches(selected) ? selected : null;
  const managed = startupManagementKind(row);
  const nativeTarget = row?.modern?.kind === "service" || row?.modern?.kind === "task";
  const signatureUnverified = nativeTarget && (row?.attribution !== "verified" || !row?.modern?.publisher);
  const otherPlans = row?.modern?.kind === "task" && row.modern.triggers.includes("其他计划");
  const nextAction = actionLabels(managed, row?.status === "disabled");
  const confirmAction = actionLabels(managed, confirmation?.after === "enabled");
  const hint = row && processNoviceHint(row.name);
  const title = useRef<HTMLHeadingElement>(null);
  const detailTitle = useRef<HTMLHeadingElement>(null);
  const loading = phase === "loading";
  const readingBack = phase === "readingBack";
  const rowLocked = readingBack || phase === "settings";

  useEffect(() => {
    if (feedback?.observed !== undefined && document.activeElement === document.body)
      (detailTitle.current ?? title.current)?.focus({ preventScroll: true });
  }, [feedback]);

  return (
    <div data-testid="startup-view" className="startup-view flex min-w-0 flex-1 flex-col">
      <div className={cn("flex shrink-0 flex-wrap items-center justify-between gap-2 border-b bg-white px-4 py-3 dark:bg-[#1a202c]", sectionBorder)}>
        <h1 ref={title} tabIndex={-1} className="text-base font-semibold">开机启动</h1>
        <button type="button" data-testid="startup-refresh" className={secondaryButton}
          disabled={loading || rowLocked || phase === "confirming"} onClick={actions.refresh}>
          <RefreshCw className="size-3.5" aria-hidden="true" />刷新列表
        </button>
      </div>

      <div className={cn("flex shrink-0 flex-wrap gap-2 border-b bg-white px-4 py-2 dark:bg-[#1a202c]", sectionBorder)}>
        <label className="relative flex min-w-[min(100%,178px)] flex-1 items-center sm:max-w-[280px]">
          <span className="sr-only">搜索启动项</span>
          <Search className={cn("pointer-events-none absolute left-2 size-3.5", mutedText)} aria-hidden="true" />
          <input type="search" data-testid="startup-search" value={query} onChange={event => setQuery(event.currentTarget.value)}
            disabled={phase !== "idle"} className={cn(filterControl, "w-full pl-7")} placeholder="搜索启动项" />
        </label>
        <select data-testid="startup-source-filter" aria-label="按来源筛选" className={filterControl} value={sourceFilter}
          disabled={phase !== "idle"} onChange={event => setSourceFilter(event.currentTarget.value as "all" | StartupKind)}>
          <option value="all">全部来源</option><option value="classic">经典自启</option><option value="task">计划任务</option>
          <option value="msix">MSIX 启动项</option><option value="service">自启服务</option>
        </select>
        <select data-testid="startup-state-filter" aria-label="按状态筛选" className={filterControl} value={stateFilter}
          disabled={phase !== "idle"} onChange={event => setStateFilter(event.currentTarget.value as StateFilter)}>
          <option value="all">全部状态</option><option value="enabled">已开启</option>
          <option value="disabled">已关闭</option><option value="readonly">只读</option>
        </select>
      </div>

      {inventory && inventory.notes.length > 0 && (
        <div role="status" aria-label="启动项读取范围"
          className="max-h-[18vh] shrink-0 overflow-auto border-b border-amber-200 bg-amber-50 px-4 py-2 text-xs text-amber-900 dark:border-amber-900 dark:bg-amber-950/45 dark:text-amber-200">
          <ul className="desktop-path list-disc space-y-1 pl-4">
            {inventory.notes.map((note, i) => <li key={i}>{note}</li>)}
          </ul>
        </div>
      )}

      <div className="startup-layout">
        <section aria-label="启动项列表" aria-busy={loading}
          className="startup-inventory min-w-0 bg-white dark:bg-[#1a202c]">
          <div className={cn("startup-columns border-b bg-[#f7f9fc] text-xs font-medium dark:bg-[#151a24]", sectionBorder, mutedText)} aria-hidden="true">
            <span>启动项</span><span>所属软件</span><span>来源</span><span>自启状态</span>
          </div>
          <div className="startup-list">
            {loading && <p role="status" className={cn("p-4 text-sm", mutedText)}>正在读取启动项…</p>}
            {inventory?.rows.length === 0 && (
              <p role="status" className={cn("p-4 text-sm", mutedText)}>
                {inventory.notes.length ? "没有可读的启动项。" : "未发现启动项。"}
              </p>
            )}
            {inventory && inventory.rows.length > 0 && displayed.length === 0 && (
              <p role="status" className={cn("p-4 text-sm", mutedText)}>没有匹配的启动项。</p>
            )}
            {displayed.length > 0 && (
              <ul className="divide-y divide-[#edf1f6] dark:divide-[#293344]">
                {displayed.map((entry) => (
                  <li key={entry.id}>
                    <button type="button" data-testid="startup-row" aria-pressed={entry.id === row?.id}
                      aria-disabled={rowLocked || undefined} onClick={() => void actions.select(entry)}
                      className={cn(
                        "startup-columns min-h-10 w-full text-left text-xs aria-disabled:cursor-wait",
                        entry.id === row?.id
                          ? "bg-[#e8f1ff] dark:bg-blue-950/55"
                          : "hover:bg-[#f4f7fb] dark:hover:bg-[#242c3b]",
                      )}>
                      <span className="truncate text-sm font-medium" title={entry.name}>{entry.name}</span>
                      <span className="truncate" title={entry.software}>{entry.software}</span>
                      <span className={cn("truncate", mutedText)} title={entry.source}>{entry.source}</span>
                      <StatusBadge row={entry} />
                    </button>
                  </li>
                ))}
              </ul>
            )}
          </div>
        </section>

        <aside aria-label="启动项详情" aria-busy={readingBack || phase === "selecting" || phase === "preparing"}
          className={cn("startup-detail border-t bg-[#f9fafc] p-4 dark:bg-[#151a24]", sectionBorder)}>
          {row ? (
            <div data-testid="startup-detail" className="space-y-4 text-sm">
              <div>
                <h2 ref={detailTitle} tabIndex={-1} className="desktop-path mb-1.5 text-base font-semibold">{row.name}</h2>
                <StatusBadge row={row} />
                {row.defaultEnabled && row.status === "enabled" && (
                  <p className={cn("mt-1.5 text-xs", mutedText)}>系统默认随开机启动，暂未被单独关闭过</p>
                )}
              </div>
              <dl className="space-y-3 text-xs">
                <div className="min-w-0">
                  <dt className={mutedText}>来源</dt>
                  <dd className="desktop-path mt-1">{row.source}</dd>
                </div>
                {row.modern && <>
                  <div><dt className={mutedText}>{row.modern.kind === "task" ? "任务路径" : row.modern.kind === "service" ? "服务名" : "包及启动项"}</dt>
                    <dd className="desktop-path mt-1">{row.modern.location}</dd></div>
                  <div><dt className={mutedText}>触发条件</dt><dd className="desktop-path mt-1">{row.modern.triggers.join("、")}</dd></div>
                  <div><dt className={mutedText}>目标程序</dt><dd className="desktop-path mt-1">{row.modern.programPath ?? "未知"}</dd></div>
                  <div><dt className={mutedText}>发布者</dt><dd className="desktop-path mt-1">{row.modern.publisher ?? "未知"}</dd></div>
                </>}
                <div className="min-w-0">
                  <dt className={mutedText}>归属依据（{attributionText[row.attribution]}）</dt>
                  {row.attribution !== "unverified" && <dd className="desktop-path mt-1 font-medium">{row.software}</dd>}
                  <dd className="desktop-path mt-1 whitespace-pre-wrap leading-normal">{row.evidence}</dd>
                </div>
              </dl>
              {hint && <NoviceHint hint={hint} />}
              {managed && (
                <div data-testid="startup-risk-warning" role="note" className="flex gap-2 rounded-md border border-amber-300 bg-amber-50 p-2.5 text-xs leading-relaxed text-amber-950 dark:border-amber-700 dark:bg-amber-950/45 dark:text-amber-100">
                  <TriangleAlert aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
                  <p>{managed === "service" ? "设为手动" : "禁用任务"}可能影响该软件的后台运行或更新。不确定用途时建议保留。
                    {managed === "service" ? "重开 FolderLens 后，若服务登记未变化，仍可在本页恢复自动启动。" : "之后可在这里重新启用任务。"}</p>
                </div>
              )}
              {!managed && (signatureUnverified || otherPlans) && (
                <div data-testid="startup-readonly-caution" role="note" className="space-y-1 text-xs text-amber-900 dark:text-amber-200">
                  {signatureUnverified && <p>未核实目标程序的数字签名。</p>}
                  {otherPlans && <p>此任务包含其他触发计划；在 Windows 中禁用整个任务也会停用这些计划。</p>}
                </div>
              )}
              {row.canChange && (
                <button type="button" data-testid="startup-toggle" aria-disabled={phase !== "idle" || undefined}
                  onClick={() => void actions.prepare()} className={cn(primaryButton, "w-full whitespace-normal text-center aria-disabled:cursor-wait aria-disabled:opacity-60")}>
                  {nextAction.button}
                </button>
              )}
              {(!row.canChange || managed) && (
                <div className="space-y-2 border-t border-amber-200 pt-3 dark:border-amber-900/70">
                  {!row.canChange && <>
                    <p data-testid="startup-readonly-explanation" className="text-xs leading-relaxed">{readonlyExplanation(row)}</p>
                    <details key={row.id} data-testid="startup-technical-details" className={cn("text-xs", mutedText)}>
                      <summary className="cursor-pointer">查看技术细节</summary>
                      <p data-testid="startup-reason" className="desktop-path mt-1 text-amber-900 dark:text-amber-200">{row.reason}</p>
                    </details>
                  </>}
                  <button type="button" data-testid="startup-settings" aria-disabled={phase !== "idle" || undefined}
                    onClick={() => void actions.settings()} className={cn(secondaryButton, "max-w-full flex-wrap whitespace-normal aria-disabled:cursor-wait aria-disabled:opacity-60")}>
                    <ExternalLink className="size-3.5 shrink-0" aria-hidden="true" />打开{startupTool(row).startsWith("Windows") ? " " : ""}{startupTool(row)}
                  </button>
                </div>
              )}
            </div>
          ) : inventory && inventory.rows.length > 0 && (
            <p className={cn("text-sm", mutedText)}>
              {phase === "selecting" ? "正在选择启动项…" : "选择一项查看归属依据。"}
            </p>
          )}
        </aside>
      </div>

      {readingBack && (
        <p data-testid="startup-reading-back" role="status" className={cn("shrink-0 border-t px-4 py-2 text-sm", sectionBorder)}>
          读回状态…
        </p>
      )}
      {feedback && (
        <p data-testid="startup-result" data-state={feedback.state} data-observed={feedback.observed}
          role={feedback.state === "error" ? "alert" : "status"} className={cn(
            "desktop-path max-h-[20vh] shrink-0 overflow-auto border-t px-4 py-2 text-xs",
            feedback.state === "verified"
              ? "border-emerald-200 bg-emerald-50 text-emerald-900 dark:border-emerald-900 dark:bg-emerald-950/45 dark:text-emerald-200"
              : feedback.state === "settings"
                ? sectionBorder
                : "border-amber-200 bg-amber-50 text-amber-900 dark:border-amber-900 dark:bg-amber-950/45 dark:text-amber-200",
          )}>
          {feedback.message}
        </p>
      )}

      <ConfirmDialog
        open={phase === "confirming" && confirmation !== null}
        title={confirmAction.title}
        confirmLabel={confirmAction.confirm}
        tone={managed ? "warning" : "primary"}
        defaultFocusCancel
        onCancel={actions.cancel}
        onConfirm={() => void actions.submit()}
      >
        {confirmation && (
          <div className="space-y-3 text-xs">
            <dl className={cn("space-y-2 rounded-lg border bg-[#f7f9fc] p-3 dark:bg-slate-900", sectionBorder)}>
              <div>
                <dt className={mutedText}>启动项</dt>
                <dd className="desktop-path font-medium">{confirmation.name}</dd>
              </div>
              <div>
                <dt className={mutedText}>来源</dt>
                <dd className="desktop-path">{confirmation.source}</dd>
              </div>
              {managed && row?.modern && <>
                <div>
                  <dt className={mutedText}>{managed === "service" ? "服务名" : "任务路径"}</dt>
                  <dd className="desktop-path">{row.modern.location}</dd>
                </div>
                <div>
                  <dt className={mutedText}>目标程序</dt>
                  <dd className="desktop-path">{row.modern.programPath}</dd>
                </div>
              </>}
              <div>
                <dt className={mutedText}>状态变更</dt>
                <dd data-testid="startup-confirm-transition" className="mt-0.5 font-semibold">
                  {transitionLabel(confirmation.before, managed)} → {transitionLabel(confirmation.after, managed)}
                </dd>
              </div>
            </dl>
            <p className="desktop-path">{confirmation.impact}</p>
            {managed && <p className="font-medium text-amber-900 dark:text-amber-200">可能影响后台运行或更新，并弹出 Windows 管理员确认（UAC）。</p>}
            <p className={mutedText}>不会卸载软件或结束正在运行的程序。</p>
          </div>
        )}
      </ConfirmDialog>
    </div>
  );
}
