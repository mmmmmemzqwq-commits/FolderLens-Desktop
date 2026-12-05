import { useId, useLayoutEffect, useMemo, useRef, useState, type MouseEvent } from "react";
import { Archive, FileClock, FolderOpen, RotateCcw, ScanSearch, Trash2 } from "lucide-react";
import { ConfirmDialog } from "./ConfirmDialog";
import { cn } from "@/lib/utils";
import type { DesktopBridge, Ticket } from "./bridge";
import { hostErrorMessage } from "./bridge";
import { accentButton, mutedText, primaryButton, secondaryButton, sectionBorder } from "./controls";
import { formatExactDiskBytes } from "./disk-values";
import { useDiskUnits } from "./disk-units";
import { TEMP_BATCH_LIMIT } from "./temp-protocol";
import type { TempAction, TempBatch, TempCategory, TempGroup, TempOutcome, TempRow, TempRows, TempSystemGroup } from "./temp-protocol";
import { TempAgePicker, TempGroupHeader, TempRunningGroup, TempSystemReadOnly, tempCategoryName, tempGroupIsRunning, type TempAge } from "./TempCategoryViews";
import { CleanupDailyExtras, CleanupLargeAppGuide, type CleanupDownloadPreview } from "./CleanupExtraViews";
import { DesktopSystemMaintenance } from "./DesktopSystemMaintenance";
import { CleanupAiBatchButton, CleanupRiskBadge, CleanupRiskDetails, legacyStageRisk, useCleanupRiskInsights } from "./CleanupRiskDetails";
import type { CleanupRecycle, CleanupRisk } from "./cleanup-protocol";
import { clampCleanupRisk } from "./cleanup-ai-protocol";
import "./temp-page.css";

type Section = "list" | "history" | "purge";
type Busy = "scan" | "list" | "history" | "prepare" | "cancel" | "systemSettings" | TempAction;
type Flight = { abandon: Set<() => void> };
type Confirmation = { action: TempAction; token: string; rows: TempRow[] };
const labels = { stage: "暂存", restore: "还原", purge: "永久删除" };
const stageHelp = "先移入安全暂存区（可还原），确认无误后再彻底删除才能腾出空间。";
const states = { success: "成功", skipped: "跳过", unverified: "待核实" };
const progress: Record<Busy, string> = {
  scan: "正在扫描日常清理项…", list: "正在读取暂存清单…", history: "正在读取本次会话记录…",
  prepare: "正在核验所选项目…", cancel: "正在取消…",
  systemSettings: "正在打开 Windows 存储感知…",
  stage: "正在逐项核验并暂存…", restore: "正在核验并还原…", purge: "正在核验并删除所选副本…",
};
const danger = cn(secondaryButton,
  "border-red-300 bg-red-50 text-red-800 hover:bg-red-100 dark:border-red-900 dark:bg-red-950/40 dark:text-red-300 dark:hover:bg-red-950");
const clock = new Intl.DateTimeFormat("zh-CN", {
  year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", second: "2-digit",
});
const when = (date: string) => clock.format(new Date(date));
const count = (batch: TempBatch, state: TempOutcome["status"]) => batch.items.filter((item) => item.status === state).length;
const tally = (batch: TempBatch) => {
  const unknown = count(batch, "unverified");
  return "成功 " + count(batch, "success") + " / 跳过 " + count(batch, "skipped") +
    (batch.action === "purge" || unknown > 0 ? " / 待核实 " + unknown : "");
};
const totalBytes = (rows: readonly { bytes: string }[]) => rows.reduce((sum, row) => sum + BigInt(row.bytes), 0n).toString();
const hasStageableBytes = (group: TempGroup) => group.canStage && group.eligibleCount > 0 && BigInt(group.eligibleBytes) > 0n;

export function DesktopTempPage({ bridge, onViewPath, onSettings }: {
  bridge: DesktopBridge; onViewPath: (path: string) => void; onSettings: () => void;
}) {
  const { formatSize } = useDiskUnits();
  const [area, setArea] = useState<"preview" | "system" | "advisor" | "recovery">("preview");
  const [section, setSection] = useState<Section>("list");
  const [age, setAge] = useState<TempAge>(1);
  const [preview, setPreview] = useState<TempRows | null>(null);
  const [scanStarted, setScanStarted] = useState(false);
  const [downloads, setDownloads] = useState<CleanupDownloadPreview | null>(null);
  const [bin, setBin] = useState<CleanupRecycle | null>(null);
  const [extrasBusy, setExtrasBusy] = useState(false);
  const [extraErrors, setExtraErrors] = useState<{ downloads: string | null; recycle: string | null }>({ downloads: null, recycle: null });
  const systemFlight = useRef<{ ticket: Ticket<{ groups: TempSystemGroup[] }> } | null>(null);
  const [systemReading, setSystemReading] = useState(false);
  const [systemError, setSystemError] = useState<string | null>(null);
  const [systemGroups, setSystemGroups] = useState<TempSystemGroup[] | null>(null);
  const [systemOpened, setSystemOpened] = useState(false);
  const [listing, setListing] = useState<TempRows | null>(null);
  const [batches, setBatches] = useState<TempBatch[]>([]);
  const [stageReport, setStageReport] = useState<TempBatch | null>(null);
  const [restoreReport, setRestoreReport] = useState<TempBatch | null>(null);
  const [skipsOnly, setSkipsOnly] = useState<string | null>(null);
  const [previewHighlight, setPreviewHighlight] = useState<string | null>(null);
  const [recoveryHighlight, setRecoveryHighlight] = useState<string | null>(null);
  const [previewChecks, setPreviewChecks] = useState<ReadonlySet<string>>(new Set());
  const [recoveryChecks, setRecoveryChecks] = useState<ReadonlySet<string>>(new Set());
  const [confirm, setConfirm] = useState<Confirmation | null>(null);
  const [busy, setBusy] = useState<Busy | null>(null);
  const [error, setError] = useState<string | null>(null);
  const flight = useRef<Flight | null>(null);
  const confirmation = useRef<Confirmation | null>(null);
  const trigger = useRef<HTMLButtonElement | null>(null);
  const restoreFocus = useRef(false);
  const focusResult = useRef(false);
  const results = useRef<HTMLElement | null>(null);
  const captureResult = (element: HTMLElement | null) => { results.current = element; };

  useLayoutEffect(() => () => {
    const pending = flight.current;
    flight.current = null;
    pending?.abandon.forEach(abandon => abandon());
    confirmation.current = null;
    // Also revoked synchronously by the host when it changes the active view.
    void bridge.request("temp.clear", {}).result.catch(() => {});
  }, [bridge]);
  useLayoutEffect(() => {
    if (busy || confirm) return;
    if (restoreFocus.current) {
      restoreFocus.current = false;
      if (trigger.current?.isConnected) trigger.current.focus({ preventScroll: true });
    }
    if (focusResult.current && results.current) {
      focusResult.current = false;
      results.current.focus();
    }
  }, [busy, confirm, section]);

  useLayoutEffect(() => {
    if (area !== "system") return;
    readSystem();
    return () => {
      const work = systemFlight.current;
      systemFlight.current = null;
      if (work) {
        work.ticket.abandon();
        void bridge.request("host.cancel", { requestId: work.ticket.id }).result.catch(() => {});
      }
    };
  }, [area, bridge]);

  const previewRows = preview?.rows ?? [];
  const recoveryRows = listing?.rows ?? [];
  const stageableGroups = new Set(preview?.groups?.filter(hasStageableBytes).map(group => group.category));
  const stageablePreview = previewRows.filter(row => !preview?.groups || (row.category !== undefined && stageableGroups.has(row.category)));
  const selectedPreview = stageablePreview.filter(row => previewChecks.has(row.id));
  const selectedRecovery = recoveryRows.filter((row) => recoveryChecks.has(row.id));
  const blocked = busy !== null || confirm !== null || extrasBusy;
  const visibleBatches = batches.filter((batch) => section === "purge"
    ? batch.action === "purge" : skipsOnly === null || batch.id === skipsOnly);

  function run(kind: Busy, use: (work: Flight) => Promise<void>, fails?: string) {
    if (flight.current || confirmation.current || extrasBusy) return;
    const work: Flight = { abandon: new Set() };
    flight.current = work;
    setBusy(kind);
    setError(null);
    void (async () => {
      try {
        await use(work);
      } catch (cause) {
        if (flight.current === work) setError(fails ?? hostErrorMessage(cause));
      } finally {
        if (flight.current === work) {
          flight.current = null;
          setBusy(null);
        }
      }
    })();
  }

  async function receipt<T>(work: Flight, ticket: Ticket<T>): Promise<T> {
    work.abandon.add(ticket.abandon);
    try { return await ticket.result; }
    finally { work.abandon.delete(ticket.abandon); }
  }

  function clearPreviewSelection() {
    setPreviewHighlight(null);
    setPreviewChecks(new Set());
  }

  function clearRecoverySelection() {
    setRecoveryHighlight(null);
    setRecoveryChecks(new Set());
  }

  async function scanCaches(work: Flight) {
    try {
      const value = await receipt(work, bridge.request("temp.scan", age === 1 ? {} : { ageDays: age }, { timeoutMs: 0 }));
      if (flight.current === work) setPreview(value);
    } catch (cause) {
      if (flight.current === work) setError(hostErrorMessage(cause));
    }
  }

  function scan(includeManual = true) {
    run("scan", async (work) => {
      clearPreviewSelection();
      setPreview(null);
      if (!includeManual) { await scanCaches(work); return; }
      setScanStarted(true);
      setDownloads(null);
      setBin(null);
      setExtraErrors({ downloads: null, recycle: null });
      const extras = async () => {
        // Cleanup extras use one host lane; the independent cache scan can overlap
        // both of these observations without widening native concurrency.
        try {
          const value = await receipt(work, bridge.request("cleanup.downloads.list", {}, { timeoutMs: 25_000 }));
          if (flight.current === work) setDownloads(value);
        } catch (cause) {
          if (flight.current === work) setExtraErrors(previous => ({ ...previous, downloads: hostErrorMessage(cause) }));
        }
        if (flight.current !== work) return;
        try {
          const value = await receipt(work, bridge.request("cleanup.recycle.stats", {}, { timeoutMs: 25_000 }));
          if (flight.current === work) setBin(value);
        } catch (cause) {
          if (flight.current === work) setExtraErrors(previous => ({ ...previous, recycle: hostErrorMessage(cause) }));
        }
      };
      await Promise.all([scanCaches(work), extras()]);
    });
  }

  function changeAge(next: TempAge) {
    if (next === age || blocked) return;
    setAge(next);
    setError(null);
    clearPreviewSelection();
    setPreview(null);
  }

  function showSystem() {
    if (blocked) return;
    setError(null);
    setArea("system");
  }

  function readSystem() {
    if (systemFlight.current) return;
    setSystemGroups(null);
    setSystemError(null);
    setSystemOpened(false);
    const work = { ticket: bridge.request("temp.system.stats", {}, { timeoutMs: 25_000 }) };
    systemFlight.current = work;
    setSystemReading(true);
    void work.ticket.result.then(value => {
      if (systemFlight.current === work) setSystemGroups(value.groups);
    }).catch(cause => {
      if (systemFlight.current === work) setSystemError(hostErrorMessage(cause));
    }).finally(() => {
      if (systemFlight.current !== work) return;
      systemFlight.current = null;
      setSystemReading(false);
    });
  }

  function openSystemSettings() {
    if (area !== "system") return;
    run("systemSettings", async work => {
      setSystemOpened(false);
      const value = await receipt(work, bridge.request("temp.system.settings", {}));
      if (flight.current === work && value.opened) setSystemOpened(true);
    });
  }

  async function readListing(work: Flight) {
    clearRecoverySelection();
    setListing(null);
    const value = await receipt(work, bridge.request("temp.list", {}));
    if (flight.current === work) setListing(value);
  }

  function openRecovery(next: Section, batchId: string | null = null) {
    run(next === "list" ? "list" : "history", async (work) => {
      setArea("recovery");
      setSection(next);
      setSkipsOnly(batchId);
      if (next === "list") await readListing(work);
      else {
        const history = await receipt(work, bridge.request("temp.history", {}));
        if (flight.current === work) {
          if (batchId !== null) focusResult.current = true;
          setBatches(history.batches);
        }
      }
    });
  }

  function showPreview() {
    if (blocked) return;
    setError(null);
    setArea("preview");
  }

  function toggle(id: string, isCopy: boolean) {
    if (blocked || !(isCopy ? recoveryRows : stageablePreview).some(row => row.id === id)) return;
    (isCopy ? setRecoveryChecks : setPreviewChecks)((current) => {
      const next = new Set(current);
      if (next.has(id)) next.delete(id);
      else if (next.size < TEMP_BATCH_LIMIT) next.add(id);
      return next;
    });
  }

  function selectRecoveryAll(select: boolean) {
    if (area !== "recovery" || section !== "list" || blocked) return;
    setError(null);
    setRecoveryChecks(new Set(select ? recoveryRows.slice(0, TEMP_BATCH_LIMIT).map(row => row.id) : []));
  }

  function toggleGroup(group: TempGroup, select: boolean) {
    if (area !== "preview" || blocked || !hasStageableBytes(group)) return;
    const ids = stageablePreview.filter(row => row.category === group.category).map(row => row.id);
    const next = new Set(previewChecks);
    for (const id of ids) {
      if (select) next.add(id); else next.delete(id);
    }
    if (next.size > TEMP_BATCH_LIMIT) {
      setError("一次最多处理 3500 项，请先取消其他勾选。");
      return;
    }
    setError(null);
    setPreviewChecks(next);
  }

  function prepare(action: TempAction, rows: TempRow[], event: MouseEvent<HTMLButtonElement>) {
    if (!rows.length) return;
    if (action === "stage" && (area !== "preview" || rows.some(row => !stageablePreview.includes(row)))) return;
    trigger.current = event.currentTarget;
    if (rows.length > TEMP_BATCH_LIMIT) {
      setError("一次最多处理 3500 项，请减少勾选。");
      return;
    }
    run("prepare", async (work) => {
      const { token } = await receipt(work, bridge.request("temp.prepare", { action, ids: rows.map((row) => row.id) }));
      if (flight.current !== work) return;
      const next = { action, token, rows };
      confirmation.current = next;
      setConfirm(next);
    });
  }

  function cancel() {
    const saved = confirmation.current;
    if (!saved) return;
    confirmation.current = null;
    setConfirm(null);
    restoreFocus.current = true;
    run("cancel", async (work) => { await receipt(work, bridge.request("temp.cancel", { token: saved.token })); });
  }

  function submit() {
    const saved = confirmation.current;
    if (!saved) return;
    confirmation.current = null;
    setConfirm(null);
    run(saved.action, async (work) => {
      // Retire the submitted IDs before waiting. A lost response is not permission to retry.
      clearRecoverySelection();
      setListing(null);
      if (saved.action === "stage") {
        clearPreviewSelection();
        setStageReport(null);
        const retired = new Set(saved.rows.map((row) => row.id));
        setPreview(value => value && !value.groups ? { ...value, rows: value.rows.filter(row => !retired.has(row.id)) } : null);
      } else if (saved.action === "restore") {
        setStageReport(null);
        setRestoreReport(null);
        clearPreviewSelection();
        setPreview(null);
      } else {
        setStageReport(null);
        setSkipsOnly(null);
        setSection("purge");
      }
      let batch: TempBatch;
      try {
        ({ batch } = await receipt(work, bridge.request("temp.commit", { token: saved.token }, { timeoutMs: 0 })));
        if (batch.action !== saved.action || batch.items.length !== saved.rows.length ||
          batch.items.some((item, index) => item.id !== saved.rows[index]?.id))
          throw new Error("Unexpected confirmation receipt.");
      } catch {
        if (flight.current === work) setError("未能确认操作结果，请查看本次会话记录。");
        return;
      }
      if (flight.current !== work) return;
      setBatches((current) => [batch, ...current.filter((old) => old.id !== batch.id)]);
      focusResult.current = true;
      if (batch.action === "stage") setStageReport(batch);
      else if (batch.action === "restore") {
        setRestoreReport(batch);
        await readListing(work);
      }
    });
  }

  const selected = area === "preview" ? selectedPreview : selectedRecovery;
  const exactTotal = totalBytes(selected);
  const foundBytes = totalBytes(stageablePreview);
  const incomplete = Boolean(preview?.issue || preview?.groups?.some(group => group.quality !== "complete"));
  const stagedBytes = stageReport ? totalBytes(stageReport.items.filter(item => item.status === "success")) : "0";
  const preparingTitle = confirm?.action === "restore"
    ? "还原所选 " + confirm.rows.length + " 个暂存副本到原位置？"
    : confirm?.action === "purge" ? "永久删除所选 " + confirm.rows.length + " 个暂存副本？"
      : "将所选 " + (confirm?.rows.length ?? 0) + " 个文件移入暂存区？";

  return (
    <CleanupRiskDetails bridge={bridge} scope={area} onSettings={onSettings}>
    <section data-testid="temp-page" className="temp-page flex min-w-0 flex-1 flex-col">
      <div className="flex min-h-0 min-w-0 flex-1 flex-col" inert={confirm !== null}>
        <header className={cn("temp-bar border-b bg-white dark:bg-[#1a202c]", sectionBorder)}>
          <div className="flex min-w-0 flex-wrap items-center gap-x-4 gap-y-2">
            <h1 className="flex items-center gap-2 text-base font-semibold"><FileClock aria-hidden="true" className="size-5 text-[#0f62fe] dark:text-blue-400" />深度清理</h1>
            <div className="flex flex-wrap gap-1.5" aria-label="清理范围" role="group">
              <button type="button" data-testid="temp-section-l1" className={area === "preview" ? accentButton : secondaryButton}
                aria-pressed={area === "preview"} disabled={blocked} onClick={showPreview}>日常与软件清理</button>
              <button type="button" data-testid="temp-section-l2" className={area === "system" ? accentButton : secondaryButton}
                aria-pressed={area === "system"} disabled={blocked} onClick={showSystem}>系统深度瘦身</button>
              <button type="button" data-testid="cleanup-advisor-tab" className={area === "advisor" ? accentButton : secondaryButton}
                aria-pressed={area === "advisor"} disabled={blocked} onClick={() => { setError(null); setArea("advisor"); }}>大户专治指引</button>
              <button type="button" data-testid="temp-recovery" className={area === "recovery" ? accentButton : secondaryButton}
                aria-pressed={area === "recovery"} disabled={blocked} onClick={() => openRecovery("list")}>
                <FolderOpen aria-hidden="true" className="size-4" />暂存区与记录
              </button>
            </div>
          </div>
        </header>

        {area === "preview" && (
          <div className={cn("temp-bar border-b bg-white dark:bg-[#1a202c]", sectionBorder)}>
            <TempAgePicker value={age} busy={blocked} onChange={changeAge} />
            <button type="button" data-testid="temp-scan" className={primaryButton} disabled={blocked} onClick={() => scan()}>
              <ScanSearch aria-hidden="true" className="size-4" />一键扫描
            </button>
          </div>
        )}
        {area === "recovery" && (
          <div className={cn("temp-bar border-b bg-white dark:bg-[#1a202c]", sectionBorder)}>
            <div className="flex flex-wrap gap-1.5" role="group" aria-label="暂存区视图">
              <button type="button" data-testid="temp-preview" className={secondaryButton} disabled={blocked}
                onClick={showPreview}>返回日常清理</button>
              {([["list", "暂存清单", "temp-list"], ["history", "本次会话记录", "temp-history"],
                ["purge", "永久删除结果", "temp-delete-results"]] as const).map(([next, name, id]) => (
                <button type="button" key={next} data-testid={id} aria-pressed={section === next}
                  disabled={blocked} className={section === next ? accentButton : secondaryButton}
                  onClick={() => openRecovery(next)}>{name}</button>
              ))}
            </div>
            {section === "list" && (
              <div role="group" aria-label="暂存清单勾选" className="flex flex-wrap gap-1.5">
                <button type="button" data-testid="temp-recovery-select-all" className={secondaryButton}
                  disabled={blocked || !recoveryRows.length} onClick={() => selectRecoveryAll(true)}>全选</button>
                <button type="button" data-testid="temp-recovery-clear-all" className={secondaryButton}
                  disabled={blocked || !selectedRecovery.length} onClick={() => selectRecoveryAll(false)}>取消全选</button>
                <button type="button" className={secondaryButton} disabled={blocked}
                  onClick={() => openRecovery("list")}>刷新清单</button>
              </div>
            )}
            {section === "history" && skipsOnly && <button type="button" className={secondaryButton} disabled={blocked}
              onClick={() => setSkipsOnly(null)}>显示全部记录</button>}
          </div>
        )}

        {busy && <p role="status" className={cn("px-4 py-2 text-sm", mutedText)}>{progress[busy]}</p>}
        {error && <p role="alert" className="temp-issue">{error}</p>}
        {area === "preview" && !preview && !busy && !error && (
          <p className={cn("px-4 py-5 text-sm", mutedText)}>{stageReport ? "再次扫描可查看当前可暂存的文件。" : "扫描缓存、旧安装包与回收站，不会移动或删除文件。"}</p>
        )}
        {area === "system" && (
          <>
            <DesktopSystemMaintenance bridge={bridge} disabled={blocked} />
            <TempSystemReadOnly groups={systemGroups} busy={blocked || systemReading} onRead={readSystem} onOpen={openSystemSettings} />
            {systemError && <p role="alert" className="temp-issue">{systemError}</p>}
            {systemOpened && <p role="status" className={cn("px-4 py-2 text-sm", mutedText)}>已请求打开 Windows 存储感知。</p>}
          </>
        )}
        {area === "advisor" && <CleanupLargeAppGuide bridge={bridge} onViewPath={onViewPath} />}
        {area === "preview" && stageReport && (
          <div ref={captureResult} tabIndex={-1} className={cn("temp-bar temp-staged-banner border-b bg-blue-50/65 dark:bg-blue-950/30", sectionBorder)}>
            <div>
              <p role="status" className="text-sm">
                {count(stageReport, "success") > 0 ? "已安全移入暂存区" : "未移入暂存区"}（{tally(stageReport)}）。尚未释放磁盘空间。
              </p>
              {count(stageReport, "success") > 0 && <p className={cn("text-xs", mutedText)}>
                暂存文件可还原。确认无异常后，勾选不再需要的副本，再确认永久删除。
              </p>}
            </div>
            <div className="flex flex-wrap gap-1.5">
              {count(stageReport, "success") > 0 && (
                <button type="button" data-testid="temp-stage-open-recovery" className={accentButton} disabled={blocked}
                  title={`暂存副本逻辑大小：${formatExactDiskBytes(stagedBytes)}`} onClick={() => openRecovery("list")}>前往彻底释放 {formatSize(stagedBytes)} →</button>
              )}
              {stageReport.items.some((item) => item.status !== "success") && (
                <button type="button" data-testid="temp-skips" className={secondaryButton} disabled={blocked}
                  onClick={() => openRecovery("history", stageReport.id)}>查看本次跳过项</button>
              )}
            </div>
          </div>
        )}
        {area === "recovery" && section === "list" && restoreReport && (
          <div ref={captureResult} tabIndex={-1} className={cn("temp-bar border-b bg-blue-50/65 dark:bg-blue-950/30", sectionBorder)}>
            <p role="status" data-testid="temp-restore-result" className="text-sm">还原完成 · {tally(restoreReport)}</p>
            {restoreReport.items.some((item) => item.status !== "success") && (
              <button type="button" data-testid="temp-restore-skips" className={secondaryButton} disabled={blocked}
                onClick={() => openRecovery("history", restoreReport.id)}>查看本次跳过项</button>
            )}
          </div>
        )}

        {area === "preview" && (preview || scanStarted) && <div className="temp-daily-flow">
          {preview && <>
            <section data-testid="temp-overview" aria-label="扫描总览" className="temp-overview">
              <div className="min-w-0 space-y-1">
                {stageablePreview.length ? <h2 className="text-base font-semibold tabular-nums"
                  title={formatExactDiskBytes(foundBytes, { quality: incomplete ? "partial" : "complete" })}>
                  共发现可清理 {formatSize(foundBytes, { quality: incomplete ? "partial" : "complete" })}（{stageablePreview.length} 项）
                </h2> : <h2 className="text-base font-semibold">{incomplete ? "未发现已核验的可清理项；统计不完整。" : "没有可清理的缓存项。"}</h2>}
                <p className={cn("text-xs", mutedText)}>{stageHelp}</p>
              </div>
              <div className="flex min-w-0 flex-wrap items-center gap-2">
                <RecommendButton rows={stageablePreview} groups={preview.groups} busy={blocked}
                  onSelect={ids => { if (!blocked) { setError(null); setPreviewChecks(new Set(ids)); } }} />
                <button type="button" data-testid="temp-clear-selection" className={secondaryButton} disabled={blocked || !selectedPreview.length}
                  onClick={() => { setError(null); setPreviewChecks(new Set()); }}>取消全选</button>
                <button type="button" data-testid="temp-stage" className={primaryButton} title={formatExactDiskBytes(exactTotal)}
                  disabled={blocked || !selectedPreview.length} onClick={(event) => prepare("stage", selectedPreview, event)}>
                  <Archive aria-hidden="true" className="size-4" />安全清理所选（{formatSize(exactTotal)}）
                </button>
                <CleanupAiBatchButton ids={selectedPreview.map(row => row.id)} disabled={blocked} />
                {!!selectedPreview.length && <span className={cn("text-xs", mutedText)}>已勾选 {selectedPreview.length} 项</span>}
              </div>
            </section>
            <Rows data={preview} checks={previewChecks} highlight={previewHighlight} busy={blocked}
              onHighlight={setPreviewHighlight} onCheck={(id) => toggle(id, false)} onGroup={toggleGroup} onRefresh={() => scan(false)} recovery={false} />
          </>}
          {scanStarted && <CleanupDailyExtras bridge={bridge} disabled={busy !== null || confirm !== null} downloads={downloads} bin={bin}
            onDownloads={setDownloads} onBin={setBin} onBusy={setExtrasBusy} readErrors={extraErrors} />}
        </div>}
        {area === "recovery" && section === "list" && listing && (
          <>
            {recoveryRows.length > TEMP_BATCH_LIMIT && (
              <p id="temp-recovery-selection-limit" data-testid="temp-recovery-selection-limit" className={cn("px-4 py-2 text-xs", mutedText)}>
                一次最多处理 3500 项；全选仅勾选清单前 3500 项。
              </p>
            )}
            <Rows data={listing} checks={recoveryChecks} highlight={recoveryHighlight} busy={blocked}
              onHighlight={setRecoveryHighlight} onCheck={(id) => toggle(id, true)} onSelectAll={selectRecoveryAll} recovery />
            <footer className={cn("temp-bar border-t bg-white dark:bg-[#1a202c]", sectionBorder)}>
              <button type="button" data-testid="temp-restore" className={secondaryButton}
                disabled={blocked || !selectedRecovery.length} onClick={(event) => prepare("restore", selectedRecovery, event)}>
                <RotateCcw aria-hidden="true" className="size-4" />还原所选…
              </button>
              <div className="flex flex-wrap items-center gap-2.5">
                <span className={cn("text-xs", mutedText)} title={formatExactDiskBytes(exactTotal)}>已勾选 {selectedRecovery.length} 项 · {formatSize(exactTotal)}</span>
                <button type="button" data-testid="temp-purge" className={danger} disabled={blocked || !selectedRecovery.length}
                  onClick={(event) => prepare("purge", selectedRecovery, event)}>
                  <Trash2 aria-hidden="true" className="size-4" />永久删除所选…
                </button>
              </div>
            </footer>
          </>
        )}
        {area === "recovery" && section !== "list" && (
          <div ref={captureResult} tabIndex={-1} className="temp-records flex flex-1 flex-col gap-2.5 p-4"
            aria-label={section === "purge" ? "永久删除结果" : "本次会话记录"}>
            {section === "history" && <p className={cn("text-xs", mutedText)}>关闭 FolderLens 后清空。</p>}
            {!visibleBatches.length && !busy && <p className={cn("text-sm", mutedText)}>{section === "purge" ? "尚未执行永久删除。" : "暂无操作记录。"}</p>}
            {visibleBatches.map((batch) => <RecordCard key={batch.id} batch={batch} showPurge={section === "purge"} skipsOnly={skipsOnly !== null} />)}
          </div>
        )}
      </div>

      <ConfirmDialog open={confirm !== null} title={preparingTitle} confirmLabel={"确认" + labels[confirm?.action ?? "stage"]}
        tone={confirm?.action === "purge" ? "danger" : "primary"} defaultFocusCancel onCancel={cancel} onConfirm={submit}>
        {confirm && (
          <div className="space-y-3">
            <p>{confirm.action === "stage" ? stageHelp : confirm.action === "restore"
              ? "原位置已有同名文件时跳过，不覆盖。" : "不进入回收站，不可还原。"}</p>
            <ul className="divide-y divide-[#dce2ea] rounded-lg border border-[#dce2ea] dark:divide-[#2a3342] dark:border-[#2a3342]">
              {confirm.rows.map((row) => (
                <li key={row.id} className="temp-confirm-row px-3 py-2">
                  <div className="flex flex-wrap items-start justify-between gap-x-2 text-xs">
                    <strong>{row.name}</strong><span className="tabular-nums" title={formatExactDiskBytes(row.bytes)}>{formatSize(row.bytes)}</span>
                  </div>
                  <code className={cn("text-xs", mutedText)}>{row.path}</code>
                  {row.category && <div className={cn("text-xs", mutedText)}>{tempCategoryName(row.category)}</div>}
                  {confirm.action !== "stage" && <div className={cn("text-xs", mutedText)}>暂存于 {when(row.time)}</div>}
                </li>
              ))}
            </ul>
          </div>
        )}
      </ConfirmDialog>
    </section>
    </CleanupRiskDetails>
  );
}

function RecommendButton({ rows, groups, busy, onSelect }: {
  rows: readonly TempRow[]; groups?: readonly TempGroup[]; busy: boolean; onSelect: (ids: string[]) => void;
}) {
  const insights = useCleanupRiskInsights();
  const categories = new Map(groups?.map(group => [group.category, group]) ?? []);
  const low = rows.filter(row => {
    const group = row.category ? categories.get(row.category) : undefined;
    const risk = row.riskMeta ?? group?.riskMeta ?? legacyStageRisk;
    const assessment = insights.get(row.id);
    const categoryAssessment = group?.assessId ? insights.get(group.assessId) : undefined;
    return risk.minRisk === "low" && risk.reversible === "stage" && group?.riskMeta?.minRisk !== "medium" &&
      group?.riskMeta?.minRisk !== "high" &&
      (!assessment || clampCleanupRisk(risk.minRisk, assessment.riskLevel) === "low") &&
      (!categoryAssessment || categoryAssessment.riskLevel === "low");
  });
  return <button type="button" data-testid="temp-select-recommended" className={secondaryButton} disabled={busy || low.length === 0}
    onClick={() => onSelect(low.slice(0, TEMP_BATCH_LIMIT).map(row => row.id))}>勾选全部低风险推荐项</button>;
}

function Rows({ data, checks, highlight, busy, recovery, onHighlight, onCheck, onGroup, onRefresh, onSelectAll }: {
  data: TempRows; checks: ReadonlySet<string>; highlight: string | null; busy: boolean; recovery: boolean;
  onHighlight: (id: string) => void; onCheck: (id: string) => void;
  onGroup?: (group: TempGroup, select: boolean) => void;
  onRefresh?: () => void;
  onSelectAll?: (select: boolean) => void;
}) {
  const { formatSize } = useDiskUnits();
  const selected = data.rows.find((row) => row.id === highlight);
  const groupsId = useId();
  const [expanded, setExpanded] = useState<ReadonlySet<TempCategory>>(new Set());
  const groups = recovery ? undefined : data.groups;
  const byGroup = useMemo(() => {
    const mapped = new Map<TempCategory, TempRow[]>();
    for (const row of data.rows) {
      if (!row.category) continue;
      const rows = mapped.get(row.category);
      if (rows) rows.push(row); else mapped.set(row.category, [row]);
    }
    return mapped;
  }, [data.rows]);
  const rowsClass = "divide-y divide-[#edf1f6] bg-white dark:divide-[#232c3b] dark:bg-[#1a202c]";
  const capped = recovery && data.rows.length > TEMP_BATCH_LIMIT;
  const allChecked = recovery && checks.size > 0 && data.rows.slice(0, TEMP_BATCH_LIMIT).every(row => checks.has(row.id));
  const someChecked = recovery && checks.size > 0 && !allChecked;

  function toggleGroupOpen(category: TempCategory) {
    setExpanded(previous => {
      const next = new Set(previous);
      if (next.has(category)) next.delete(category); else next.add(category);
      return next;
    });
  }

  function rowElement(row: TempRow) {
    return (
      <tr key={row.id} data-testid="temp-row" onClick={() => { if (!busy) onHighlight(row.id); }}
        className={cn(highlight === row.id ? "bg-blue-50 dark:bg-blue-950/50" : "hover:bg-slate-50 dark:hover:bg-slate-800/60", !busy && "cursor-pointer")}>
        <td onClick={(e) => e.stopPropagation()}>
          <input type="checkbox" data-testid="temp-check" className="size-4 accent-[#0f62fe]"
            aria-label={(recovery ? "勾选暂存副本 " : "勾选暂存 ") + row.name} checked={checks.has(row.id)}
            disabled={busy || (checks.size >= TEMP_BATCH_LIMIT && !checks.has(row.id))} onChange={() => onCheck(row.id)} />
        </td>
        <td><button type="button" aria-pressed={highlight === row.id} disabled={busy}
          className="temp-file-button text-left font-medium" onClick={(e) => { e.stopPropagation(); onHighlight(row.id); }}>{row.name}</button></td>
        <td className="text-right text-xs tabular-nums" title={formatExactDiskBytes(row.bytes)}>{formatSize(row.bytes)}</td>
        <td className={cn("text-xs tabular-nums", mutedText)}>{when(row.time)}</td>
      </tr>
    );
  }

  function table(list: readonly TempRow[], detail: TempRow | undefined, inCard = false) {
    return <div className={cn("temp-grid", inCard && "temp-card-grid")}>
        <div className={inCard || !recovery ? "temp-table-flow" : "temp-table-scroll"}>
          <table className="temp-table w-full text-left text-sm" aria-label={recovery ? "暂存清单" : "临时文件预览"}>
            <thead className="bg-[#f4f6f9] text-xs text-[#526074] dark:bg-[#151a24] dark:text-slate-400">
              <tr><th scope="col" className="temp-check-col">
                {recovery ? <input type="checkbox" data-testid="temp-recovery-all-check" className="size-4 accent-[#0f62fe]"
                  ref={element => { if (element) element.indeterminate = someChecked; }}
                  aria-label={allChecked ? "取消全选暂存副本" : "全选暂存副本"}
                  aria-describedby={capped ? "temp-recovery-selection-limit" : undefined}
                  checked={allChecked} disabled={busy || !data.rows.length}
                  onChange={event => onSelectAll?.(event.currentTarget.checked)} /> : <span className="sr-only">勾选</span>}
              </th>
                <th scope="col">名称</th><th scope="col" className="temp-size-col text-right">逻辑大小</th>
                <th scope="col" className="temp-time-col">{recovery ? "暂存时间" : "最后写入"}</th></tr>
            </thead>
            <tbody className={rowsClass}>
                {list.map(rowElement)}
                {!list.length && <tr><td colSpan={4} className={cn("text-center text-sm", mutedText)}>
                  {data.issue ? "没有可处理的项目。" : recovery ? "暂存清单为空。" : "没有符合范围的临时文件。"}
                </td></tr>}
            </tbody>
          </table>
        </div>
        {detail && (
          <aside data-testid="temp-detail" aria-label="文件详情" className={cn("temp-item-detail bg-[#fafbfd] p-3 dark:bg-[#151a24]", sectionBorder)}>
            <h3 className="mb-1 text-sm font-semibold">{detail.name}</h3>
            <p className={cn("text-xs", mutedText)}>{recovery ? "原位置" : "完整路径"}</p>
            <code className="text-xs">{detail.path}</code>
            {detail.category && <p className={cn("mt-1 text-xs", mutedText)}>{tempCategoryName(detail.category)}</p>}
            <p className={cn("mt-1 text-xs tabular-nums", mutedText)}>{formatExactDiskBytes(detail.bytes)}</p>
            <div className="mt-2"><CleanupRiskBadge name={detail.name} risk={detail.riskMeta ?? legacyStageRisk}
              assessId={recovery ? undefined : detail.id} size={formatSize(detail.bytes)} /></div>
          </aside>
        )}
      </div>;
  }

  const scanGroups = (groups ?? []).filter(hasStageableBytes).sort((left, right) => {
    const a = BigInt(left.eligibleBytes), b = BigInt(right.eligibleBytes);
    return a === b ? 0 : a > b ? -1 : 1;
  });
  const running = (groups ?? []).filter(tempGroupIsRunning);
  const inactive = (groups ?? []).filter(group => !hasStageableBytes(group) && !tempGroupIsRunning(group));
  return <>
    {data.issue && <p role="alert" className="temp-issue">{data.issue}</p>}
    {groups === undefined ? table(data.rows, selected) : <>
      {scanGroups.length > 0 && <section className="space-y-2" aria-label="当前可清理">
        <h2 className="text-sm font-semibold">当前可清理</h2>
        {scanGroups.map(group => {
          const rows = byGroup.get(group.category) ?? [];
          const open = expanded.has(group.category);
          const groupId = groupsId + "-" + group.category;
          const count = rows.filter(row => checks.has(row.id)).length;
          return <article key={group.category} data-testid="temp-group" data-category={group.category} className="temp-card">
            <TempGroupHeader group={group} open={open} toggleId={groupId} selected={count} busy={busy}
              onToggle={() => toggleGroupOpen(group.category)} onSelect={checked => onGroup?.(group, checked)} />
            <div id={groupId} hidden={!open}>
              {open && <>
                {group.reason && !tempGroupIsRunning(group) && <p className="temp-group-reason pb-2">{group.reason}</p>}
                {table(rows, selected?.category === group.category ? selected : undefined, true)}
              </>}
            </div>
          </article>;
        })}
      </section>}
      {running.length > 0 && <section className="space-y-2" aria-label="程序运行中暂不可清理">
        <h2 className="text-sm font-semibold">程序运行中暂不可清理</h2>
        <ul className="space-y-2">{running.map(group => <TempRunningGroup key={group.category}
          group={group} busy={busy} onRefresh={() => onRefresh?.()} />)}</ul>
      </section>}
      {inactive.length > 0 && <details data-testid="temp-empty-sources" className={cn("text-xs", mutedText)}>
        <summary className="cursor-pointer">另有 {inactive.length} 个来源无可清理项，点击查看</summary>
        <ul className="mt-1 space-y-1 pl-4">{inactive.map(group => <li key={group.category}>
          <strong>{tempCategoryName(group.category)}</strong>{group.reason ? ` — ${group.reason}` : group.quality === "unknown" ? " — 未能读取" : null}
        </li>)}</ul>
      </details>}
    </>}
  </>;
}

function RecordCard({ batch, showPurge, skipsOnly }: { batch: TempBatch; showPurge: boolean; skipsOnly: boolean }) {
  const { formatSize } = useDiskUnits();
  const risk: CleanupRisk = batch.action === "purge" ? { minRisk: "high", reversible: "permanent",
    localWhatIsIt: "对暂存副本执行永久删除。", localWhyRisk: "副本可能还有用。", localImpact: "不进入回收站，不可还原。",
    localRecommendation: "确认副本不再需要时才永久删除。" } : legacyStageRisk;
  return (
    <article className={cn("rounded-lg border bg-white px-3.5 py-3 text-sm dark:bg-[#1a202c]", sectionBorder)}>
      <div className="mb-1 flex flex-wrap items-baseline justify-between gap-x-4">
        <h2 className="font-semibold">{labels[batch.action]}{showPurge ? "结果" : ""}</h2>
        <CleanupRiskBadge name={labels[batch.action] + "记录"} risk={risk} />
        <time className={cn("text-xs tabular-nums", mutedText)} dateTime={batch.time}>{when(batch.time)}</time>
      </div>
      {showPurge ? (
        <>
          <p data-testid="temp-processing">处理状态：{tally(batch)} · 所选逻辑大小 <span title={formatExactDiskBytes(batch.selectedBytes)}>{formatSize(batch.selectedBytes)}</span></p>
          <p data-testid="temp-space-delta">操作前后磁盘可用空间净变化：{batch.deltaBytes === null
            ? "无法测得 · " + batch.measurementNote : formatExactDiskBytes(batch.deltaBytes, { signed: true })}</p>
        </>
      ) : <p>{tally(batch)}</p>}
      <ul className={cn("mt-2 space-y-1.5 text-xs", mutedText)}>
        {batch.items.filter((item) => skipsOnly || showPurge ? item.status !== "success" : true).map((item) => (
          <li key={item.id} className="temp-outcome">
            <strong>{item.name} · {states[item.status]}</strong>
            <CleanupRiskBadge name={item.name} risk={risk} />
            <p>{item.detail}</p>
          </li>
        ))}
      </ul>
    </article>
  );
}
