import { useLayoutEffect, useRef, useState, type ReactNode } from "react";
import { cn } from "@/lib/utils";
import { ConfirmDialog } from "./ConfirmDialog";
import { CleanupAiBatchButton, CleanupRiskBadge, useCleanupAiInvalidation } from "./CleanupRiskDetails";
import { CLEANUP_AI_SYSTEM_IDS } from "./cleanup-ai-protocol";
import { hostErrorMessage, type DesktopBridge, type Ticket } from "./bridge";
import type { CleanupRisk } from "./cleanup-protocol";
import { mutedText, secondaryButton, sectionBorder } from "./controls";
import { formatExactDiskBytes } from "./disk-values";
import { useDiskUnits } from "./disk-units";
import type { MaintenanceAction, MaintenanceQuery, MaintenanceResult, MaintenanceSnapshot } from "./maintenance-protocol";

type ActionCopy = { label: string; command: string; effect: string; undo: string };
const actionCopy: Record<MaintenanceAction, ActionCopy> = {
  "winsxs.analyze": { label: "分析组件存储", command: "dism.exe /Online /Cleanup-Image /AnalyzeComponentStore",
    effect: "让 Windows 读取组件存储报告，不清理文件。", undo: "只读，无需还原。" },
  "winsxs.cleanup": { label: "清理已取代组件", command: "dism.exe /Online /Cleanup-Image /StartComponentCleanup",
    effect: "由 Windows 移除已被取代的组件，不使用 /ResetBase。请等 Windows 更新完成后再继续。",
    undo: "不可从 FolderLens 暂存区还原。" },
  "compactos.enable": { label: "开启系统压缩", command: "compact.exe /CompactOS:always",
    effect: "无损压缩 Windows 系统文件，可能暂时增加 CPU 和磁盘负载；不压缩个人文件。", undo: "可用「关闭系统压缩」解压。" },
  "compactos.disable": { label: "关闭系统压缩", command: "compact.exe /CompactOS:never",
    effect: "解压 Windows 系统文件，可能需要更多系统盘空间。", undo: "可再开启系统压缩。" },
  "hibernate.off": { label: "关闭休眠文件", command: "powercfg.exe /hibernate off",
    effect: "关闭休眠可能同时影响快速启动。关机或没电时，未保存的工作可能丢失。", undo: "可再开启休眠文件。" },
  "hibernate.reduced": { label: "精简休眠文件", command: "powercfg.exe /h /type reduced",
    effect: "精简文件只支持快速启动，不支持将工作状态保存到磁盘后休眠。", undo: "要恢复完整休眠，请另用 Windows 电源管理工具；这里的「开启」不保证切回完整模式。" },
  "hibernate.on": { label: "开启休眠文件", command: "powercfg.exe /hibernate on",
    effect: "允许 Windows 创建休眠文件，会占用系统盘空间。文件存在不代表完整休眠可用。", undo: "可再关闭休眠文件。" },
};

const winsxsRisk: CleanupRisk = { minRisk: "low", reversible: "permanent", localWhatIsIt: "Windows 更新和维护需要的组件存储。",
  localWhyRisk: "只能由 Windows 处理；手动删除可能使系统无法维护。",
  localImpact: actionCopy["winsxs.cleanup"].effect, localRecommendation: "先分析；不要根据估算预期能释放同样多的空间。" };
const compactRisk: CleanupRisk = { minRisk: "low", reversible: "toggle", localWhatIsIt: "Windows 自带的系统文件无损压缩。",
  localWhyRisk: "压缩和解压可能需要较长时间，解压需要更多可用空间。",
  localImpact: "仅改变 Windows 系统文件的压缩状态，不处理个人文件。", localRecommendation: "先读取状态。需要恢复时，选择相反的操作。" };
const hibernateRisk: CleanupRisk = { minRisk: "medium", reversible: "toggle", localWhatIsIt: "Windows 用来保存休眠状态或支持快速启动的文件。",
  localWhyRisk: "关闭或精简会影响休眠；笔记本电池耗尽时更需要这项保护。",
  localImpact: "改变休眠文件和可用的电源功能，不会删除个人文件。", localRecommendation: "有电池的电脑建议保留完整休眠。" };
const unknown: MaintenanceSnapshot = { component: { estimatedBytes: null, recommended: null }, compactOs: "unknown",
  hibernate: { state: "unknown", bytes: null, battery: "unknown", mode: "unknown" } };
const hibernateMode = { unknown: "未知", none: "未启用", full: "完整", reduced: "精简（仅快速启动）" } as const;
const stoppedNote = "已停止等待。Windows 工具可能仍在运行，不会强制结束或自动重试。";
const batteryWarning = "检测到电池：笔记本电脑建议保留完整休眠，谨慎关闭或精简。";
const outcomeText: Record<MaintenanceResult["outcome"], string> = {
  completed: "已完成。", unverified: "Windows 工具已退出，但未能核实操作后的状态。",
  rebootRequired: "Windows 报告需要重新启动，结果待核实。", denied: "Windows 管理员授权未通过。",
  failed: "Windows 工具报告操作未完成。", unavailable: "无法安全核验或启动 Windows 官方工具。",
  untrustedLocation: "当前安装位置或运行环境未通过安全校验，未请求 Windows 管理员授权。便携版或仅为当前用户安装时，请选择「为所有用户安装」并装到受保护的 Program Files，或在可信安装中以管理员身份运行后再分析。",
  cancelled: "操作已取消。",
};

type Grant = { operation: MaintenanceAction; token: string };
type Flight = { kind: "query" | "prepare" | "commit"; ticket: Ticket<unknown> };
const maintenanceRiskId = (operation: MaintenanceAction | MaintenanceQuery) => operation.startsWith("winsxs.") ? "winsxs.cleanup"
  : operation.startsWith("compactos.") ? "compactos.enable" : "hibernate.off";

export function DesktopSystemMaintenance({ bridge, disabled }: { bridge: DesktopBridge; disabled: boolean }) {
  const { formatSize } = useDiskUnits();
  const invalidateRisk = useCleanupAiInvalidation();
  const [snapshot, setSnapshot] = useState(unknown);
  const [confirmation, setConfirmation] = useState<Grant | null>(null);
  const [busy, setBusy] = useState<Flight["kind"] | null>(null);
  const [progress, setProgress] = useState("");
  const [result, setResult] = useState<MaintenanceResult | null>(null);
  const [stopped, setStopped] = useState(false);
  const [stopping, setStopping] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const flight = useRef<Flight | null>(null);
  const grant = useRef<Grant | null>(null);
  const stoppingFlight = useRef<Flight | null>(null);
  const trigger = useRef<HTMLButtonElement | null>(null);

  useLayoutEffect(() => () => {
    const work = flight.current;
    flight.current = null;
    if (work?.kind === "commit") {
      if (stoppingFlight.current !== work)
        void bridge.request("maintenance.stopWaiting", { requestId: work.ticket.id }).result.catch(() => {});
      work.ticket.abandon();
    } else if (work?.kind === "query") {
      work.ticket.abandon();
      void bridge.request("host.cancel", { requestId: work.ticket.id }).result.catch(() => {});
    }
    stoppingFlight.current = null;
    // A late prepare can still be observed by begin() and revoked by token.
    if (grant.current) void bridge.request("maintenance.cancel", { token: grant.current.token }).result.catch(() => {});
    grant.current = null;
  }, [bridge]);

  useLayoutEffect(() => {
    // Both read-only queries share the native maintenance lane; the second
    // follows the first receipt. Never prepare or launch a privileged action.
    query("compactos.query", () => query("hibernate.status"));
  }, [bridge]);

  useLayoutEffect(() => {
    if (busy || confirmation) return;
    const element = trigger.current;
    trigger.current = null;
    if (element?.isConnected) element.focus({ preventScroll: true });
  }, [busy, confirmation]);

  function begin<T>(kind: Flight["kind"],
    request: (publish: (message: string) => void) => Ticket<T>,
    apply: (value: T, work: Flight) => void,
    discard?: (value: T) => void, completed?: () => void) {
    if (flight.current || grant.current) return;
    let work: Flight;
    const ticket = request((message) => {
      if (flight.current === work && stoppingFlight.current !== work) setProgress(message);
    });
    flight.current = work = { kind, ticket };
    setBusy(kind);
    setError(null);
    void ticket.result.then(value => {
      if (flight.current === work) apply(value, work);
      else discard?.(value);
    }).catch(cause => {
      if (flight.current === work) setError(hostErrorMessage(cause));
    }).finally(() => {
      if (flight.current !== work) return;
      flight.current = null;
      if (stoppingFlight.current === work) stoppingFlight.current = null;
      setStopping(false);
      setBusy(null);
      completed?.();
    });
  }

  function query(operation: MaintenanceQuery, completed?: () => void) {
    begin("query", () => bridge.request("maintenance.query", { operation }), reply => {
      invalidateRisk([maintenanceRiskId(operation)]);
      setSnapshot(reply.status);
    }, undefined, completed);
  }

  function revoke(token: string) { void bridge.request("maintenance.cancel", { token }).result.catch(() => {}); }

  function prepare(operation: MaintenanceAction, button: HTMLButtonElement) {
    if (flight.current || grant.current || disabled) return;
    trigger.current = button;
    begin("prepare", () => bridge.request("maintenance.prepare", { operation }), reply => {
      grant.current = reply;
      setConfirmation(reply);
    }, reply => revoke(reply.token));
  }

  function cancelConfirmation() {
    const issued = grant.current;
    grant.current = null;
    setConfirmation(null);
    if (issued) revoke(issued.token);
  }

  function commit() {
    const issued = grant.current;
    if (!issued || flight.current) return;
    grant.current = null;
    setConfirmation(null);
    setResult(null);
    setStopped(false);
    setProgress("正在等待 Windows 确认…");
    invalidateRisk([maintenanceRiskId(issued.operation)]);
    setSnapshot(previous => issued.operation.startsWith("winsxs.") ? { ...previous, component: unknown.component }
      : issued.operation.startsWith("compactos.") ? { ...previous, compactOs: "unknown" }
        : { ...previous, hibernate: { ...unknown.hibernate, battery: previous.hibernate.battery } });
    begin("commit", publish => bridge.request("maintenance.commit", { token: issued.token }, { onProgress: publish, timeoutMs: 0 }), (reply, work) => {
      if (reply.operation !== issued.operation) throw new Error("Windows 操作回执与本次确认不一致。请手动读取状态核对。");
      if (reply.outcome === "cancelled" && stoppingFlight.current === work) setStopped(true);
      else {
        invalidateRisk([maintenanceRiskId(reply.operation)]);
        setSnapshot(reply.status);
        setResult(reply);
      }
    });
  }

  function stopWaiting() {
    const work = flight.current;
    if (!work || work.kind !== "commit" || stoppingFlight.current) return;
    stoppingFlight.current = work;
    setStopping(true);
    setError(null);
    void bridge.request("maintenance.stopWaiting", { requestId: work.ticket.id }).result.then(reply => {
      if (flight.current !== work) return;
      if (!reply.stopped) {
        setError("未能确认停止等待，仍在等待 Windows 回执。");
        return;
      }
      flight.current = null;
      work.ticket.abandon();
      setStopped(true);
      setBusy(null);
    }).catch(cause => {
      if (flight.current === work) setError(hostErrorMessage(cause));
    }).finally(() => {
      if (stoppingFlight.current !== work) return;
      stoppingFlight.current = null;
      if (flight.current === work || flight.current === null) setStopping(false);
    });
  }

  const blocked = disabled || busy !== null || confirmation !== null;
  const action = (operation: MaintenanceAction) => (
    <button type="button" data-testid={`maintenance-${operation.replace(".", "-")}`} className={secondaryButton} disabled={blocked}
      onClick={event => prepare(operation, event.currentTarget)}>{actionCopy[operation].label}…</button>
  );
  const command = confirmation === null ? null : actionCopy[confirmation.operation];
  const powerChange = confirmation?.operation === "hibernate.off" || confirmation?.operation === "hibernate.reduced";
  const { component, compactOs, hibernate } = snapshot;
  const analysedUnknown = result?.operation === "winsxs.analyze" && result.outcome === "unverified" &&
    result.status.component.estimatedBytes === null && result.status.component.recommended === null;
  const showDelta = result && result.outcome !== "cancelled" && result.outcome !== "denied" &&
    result.outcome !== "unavailable" && result.outcome !== "untrustedLocation";
  const pendingRead = busy === "query" ? "读取中…" : "未知";
  const analysisEmpty = component.estimatedBytes === null && component.recommended === null && result?.operation !== "winsxs.analyze";

  return <>
    <div className="min-w-0 space-y-3 px-4 py-3" inert={confirmation !== null}>
      <CleanupAiBatchButton system ids={CLEANUP_AI_SYSTEM_IDS} disabled={blocked} />
      {busy && <div data-testid="maintenance-progress" className={cn("sticky top-0 z-10 flex flex-wrap items-center gap-2 rounded-md border bg-white p-2 text-sm dark:bg-[#1a202c]", sectionBorder)}>
        <p role="status">{busy === "commit" ? progress : busy === "query" ? "正在读取 Windows 状态…" : "正在准备确认…"}</p>
        {busy === "commit" && <button type="button" data-testid="maintenance-stop-waiting" className={secondaryButton} disabled={stopping}
          onClick={stopWaiting}>取消等待</button>}
      </div>}
      <div className="grid min-w-0 gap-3 xl:grid-cols-3">
        <MaintenanceCard id="maintenance-winsxs" name="WinSxS 组件存储" risk={winsxsRisk} assessId="winsxs.cleanup"
          size={formatSize(component.estimatedBytes)}>
          {analysisEmpty ? <p className={cn("text-sm", mutedText)}>分析后显示额外占用和 Windows 清理建议。</p> : <>
            <p className="text-sm">组件存储额外占用估算：<span title={formatExactDiskBytes(component.estimatedBytes)}>{formatSize(component.estimatedBytes)}</span></p>
            <p className="text-sm">Windows 建议清理：{component.recommended === null ? "未知" : component.recommended ? "是" : "否"}</p>
          </>}
          <div className="flex flex-wrap gap-2">{action("winsxs.analyze")}{action("winsxs.cleanup")}</div>
        </MaintenanceCard>
        <MaintenanceCard id="maintenance-compactos" name="CompactOS 无损压缩" risk={compactRisk} assessId="compactos.enable">
          <p className="text-sm" data-testid="maintenance-compactos-state">系统压缩：<span>{compactOs === "enabled" ? "已开启" : compactOs === "disabled" ? "已关闭" : pendingRead}</span></p>
          <div className="flex flex-wrap gap-2">
            <button type="button" data-testid="maintenance-compactos-query" className={secondaryButton} disabled={blocked}
              onClick={() => query("compactos.query")}>读取压缩状态</button>
            {action("compactos.enable")}{action("compactos.disable")}
          </div>
        </MaintenanceCard>
        <MaintenanceCard id="maintenance-hibernate" name="休眠文件管理" risk={hibernateRisk} assessId="hibernate.off"
          size={formatSize(hibernate.bytes)}>
          <p className="text-sm">休眠文件：<span title={formatExactDiskBytes(hibernate.bytes)}>{hibernate.state === "absent" ? "未检测到" :
            hibernate.state === "present" ? `存在 · ${formatSize(hibernate.bytes)}` : pendingRead}</span></p>
          <p className="text-sm" data-testid="maintenance-hibernate-mode">休眠模式：<span>{hibernate.mode === "unknown" ? pendingRead : hibernateMode[hibernate.mode]}</span></p>
          {hibernate.battery === "present" ? <div data-testid="maintenance-battery-warning"><p className="temp-group-reason">{batteryWarning}</p></div>
            : <p className={cn("text-sm", mutedText)}>电池：{hibernate.battery === "absent" ? "未检测到" : pendingRead}</p>}
          <div className="flex flex-wrap gap-2">
            <button type="button" data-testid="maintenance-hibernate-status" className={secondaryButton} disabled={blocked}
              onClick={() => query("hibernate.status")}>读取休眠文件与电池</button>
            {action("hibernate.off")}{action("hibernate.reduced")}{action("hibernate.on")}
          </div>
        </MaintenanceCard>
      </div>
      {error && <p className="temp-issue" role="alert">{error}</p>}
      {(stopped || result) && <div data-testid="maintenance-result" role="status" className={cn("space-y-1 border-t pt-3 text-sm", sectionBorder)}>
        {stopped ? <p>{stoppedNote}</p> : result && <>
          <p>{actionCopy[result.operation].label}：{analysedUnknown ? "未能回读 Windows 工具报告，估算与是否建议清理保持未知。" : outcomeText[result.outcome]}
            {result.outcome === "failed" && result.exitCode !== null ? `（退出代码 ${result.exitCode}）` : ""}</p>
          {showDelta && <p data-testid="maintenance-delta">系统盘可用空间净变化：<span title={formatExactDiskBytes(result.deltaBytes, { signed: true })}>
            {formatSize(result.deltaBytes, { signed: true })}</span></p>}
        </>}
      </div>}
    </div>
    {command && <ConfirmDialog open title={`确认${command.label}？`} confirmLabel="继续到 Windows 确认" defaultFocusCancel
      tone={confirmation?.operation === "winsxs.cleanup" ? "danger" : "warning"} onCancel={cancelConfirmation} onConfirm={commit}>
      <div className="space-y-2">
        <code className="block break-words">{command.command}</code>
        <p>{command.effect}</p>
        <p>{command.undo}</p>
        {powerChange && <p className="temp-group-reason">{hibernate.battery === "present" ? batteryWarning :
          hibernate.battery === "unknown" ? "未核验电池状态。如果是笔记本电脑，建议先读取电池状态并保留完整休眠。" : null}</p>}
        <p>继续后还须在 Windows 原生确认，并通过管理员授权。</p>
      </div>
    </ConfirmDialog>}
  </>;
}

function MaintenanceCard({ id, name, risk, assessId, size, children }: {
  id: string; name: string; risk: CleanupRisk; assessId: string; size?: string; children: ReactNode;
}) {
  return <section aria-label={name} data-testid={id} className={cn("min-w-0 space-y-2 rounded-lg border p-3", sectionBorder)}>
    <div className="flex flex-wrap items-center gap-2">
      <h2 className="text-sm font-semibold">{name}</h2>
      <CleanupRiskBadge name={name} risk={risk} assessId={assessId} size={size} />
    </div>
    {children}
  </section>;
}
