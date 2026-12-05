import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { cn } from "@/lib/utils";
import { ConfirmDialog } from "./ConfirmDialog";
import { CleanupRiskBadge, installerRisk, largeAppRisk, recycleRisk } from "./CleanupRiskDetails";
import { CLEANUP_DOWNLOAD_BATCH_LIMIT, type CleanupAdvisor, type CleanupDownload, type CleanupDownloadResult,
  type CleanupRecycle, type CleanupRecycleResult } from "./cleanup-protocol";
import { hostErrorMessage, type DesktopBridge, type Ticket } from "./bridge";
import { mutedText, secondaryButton, sectionBorder } from "./controls";
import { formatExactDiskBytes } from "./disk-values";
import { useDiskUnits } from "./disk-units";

const panel = cn("min-w-0 space-y-2 border-t px-4 py-3", sectionBorder);
const dangerButton = cn(secondaryButton, "border-red-300 text-red-800 dark:border-red-900 dark:text-red-300");
const stamp = new Intl.DateTimeFormat("zh-CN", { dateStyle: "medium", timeStyle: "short" });
const defaultTimeout = { timeoutMs: 25_000 };
const actionTimeout = { timeoutMs: 150_000 };
type Pending = { kind: "recycle"; token: string } | { kind: "downloads"; token: string; rows: CleanupDownload[] };

function useCleanupWork(bridge: DesktopBridge) {
  const [working, setWorking] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const live = useRef(false);
  const inFlight = useRef(false);
  const active = useRef<Ticket<unknown> | null>(null);
  useEffect(() => {
    live.current = true;
    return () => { live.current = false; active.current?.abandon(); };
  }, []);

  async function receipt<T>(ticket: Ticket<T>): Promise<T> {
    active.current = ticket;
    try { return await ticket.result; }
    finally { if (active.current === ticket) active.current = null; }
  }
  function run<T>(request: () => Ticket<T>, apply: (data: T) => void) {
    if (inFlight.current) return;
    inFlight.current = true;
    setWorking(true); setError(null);
    void (async () => {
      try {
        const data = await receipt(request());
        if (live.current) apply(data);
      } catch (failure) { if (live.current) setError(hostErrorMessage(failure)); }
      finally { inFlight.current = false; if (live.current) setWorking(false); }
    })();
  }
  const revoke = (token: string) => { void bridge.request("cleanup.cancel", { token }).result.catch(() => {}); };
  return { working, error, run, revoke };
}

export type CleanupDownloadPreview = { rows: CleanupDownload[]; issue: string | null };

export function CleanupDailyExtras({ bridge, disabled, downloads, bin, onDownloads, onBin, onBusy, readErrors }: {
  bridge: DesktopBridge; disabled: boolean; downloads: CleanupDownloadPreview | null; bin: CleanupRecycle | null;
  onDownloads: (value: CleanupDownloadPreview | null) => void; onBin: (value: CleanupRecycle | null) => void;
  onBusy: (value: boolean) => void; readErrors: { downloads: string | null; recycle: string | null };
}) {
  const { formatSize } = useDiskUnits();
  const { working, error, run, revoke } = useCleanupWork(bridge);
  const [selection, setSelection] = useState<ReadonlySet<string>>(new Set());
  const [downloadDetail, setDownloadDetail] = useState<string | null>(null);
  const [downloadResult, setDownloadResult] = useState<CleanupDownloadResult[] | null>(null);
  const [binResult, setBinResult] = useState<CleanupRecycleResult | null>(null);
  const [pending, setPending] = useState<Pending | null>(null);
  const grant = useRef<Pending | null>(null);
  const trigger = useRef<HTMLButtonElement | null>(null);

  useLayoutEffect(() => {
    onBusy(working || pending !== null);
    return () => onBusy(false);
  }, [onBusy, working, pending]);
  useLayoutEffect(() => {
    if (downloads) { setSelection(new Set()); setDownloadResult(null); setDownloadDetail(null); }
    if (bin) setBinResult(null);
  }, [downloads, bin]);
  useEffect(() => () => { if (grant.current) void bridge.request("cleanup.cancel", { token: grant.current.token }).result.catch(() => {}); }, [bridge]);
  const blocked = disabled || working || pending !== null;

  function offer(next: Pending) { grant.current = next; setPending(next); }
  function dismiss() {
    const before = grant.current;
    grant.current = null; setPending(null);
    if (before) revoke(before.token);
    requestAnimationFrame(() => trigger.current?.focus({ preventScroll: true }));
  }
  function confirm() {
    const action = grant.current;
    if (!action) return;
    grant.current = null; setPending(null);
    if (action.kind === "recycle") {
      onBin(null); setBinResult(null);
      run(() => bridge.request("cleanup.recycle.commit", { token: action.token }, actionTimeout), setBinResult);
    } else {
      setDownloadResult(null); setSelection(new Set()); onDownloads(null); onBin(null); setBinResult(null);
      run(() => bridge.request("cleanup.downloads.commit", { token: action.token }, actionTimeout), result => {
        if (result.items.length !== action.rows.length || !action.rows.every((row, index) => result.items[index]?.id === row.id))
          throw new Error("安装包回执与所选项目不一致，请刷新清单。");
        setDownloadResult(result.items);
      });
    }
  }

  return <>
    <section className="space-y-2" aria-label="需手动确认项" inert={pending !== null}>
      <h2 className="text-sm font-semibold">需手动确认项</h2>
      {error && <p role="alert" className="temp-issue">{error}</p>}
      <section className="temp-card space-y-2" aria-label="下载目录旧安装包">
        <div className="flex flex-wrap items-center gap-2">
          <h3 className="text-sm font-semibold">下载目录旧安装包（30 天前）</h3>
          <CleanupRiskBadge name="下载目录旧安装包" risk={installerRisk} />
          {downloads && !downloads.issue && <span className={cn("ml-auto text-xs tabular-nums", mutedText)}>{downloads.rows.length} 项</span>}
        </div>
        {readErrors.downloads && <p role="status" className="temp-group-reason">{readErrors.downloads}</p>}
        {downloads?.issue && <p role="status" className="temp-group-reason">{downloads.issue}</p>}
        {downloads && downloads.rows.length > 0 && <details data-testid="cleanup-downloads-detail">
          <summary className={cn("cursor-pointer text-xs font-medium", mutedText)}>查看安装包</summary>
          <ul className="divide-y divide-slate-200 dark:divide-slate-700">
            {downloads.rows.map(row => <li key={row.id} data-testid="cleanup-downloads-row" className="flex flex-wrap items-center gap-x-2 gap-y-1 py-1.5">
              <input type="checkbox" aria-label={`勾选安装包 ${row.name}`} checked={selection.has(row.id)}
                disabled={blocked || selection.size >= CLEANUP_DOWNLOAD_BATCH_LIMIT && !selection.has(row.id)}
                onChange={event => { const checked = event.currentTarget.checked; setSelection(current => {
                  const next = new Set(current); if (checked) next.add(row.id); else next.delete(row.id); return next; }); }} />
              <button type="button" className="min-w-0 flex-1 break-all text-left text-sm font-medium"
                aria-expanded={downloadDetail === row.id} onClick={() => setDownloadDetail(previous => previous === row.id ? null : row.id)}>
                {row.name}
              </button>
              <span className="text-xs tabular-nums" title={formatExactDiskBytes(row.bytes)}>{formatSize(row.bytes)}</span>
              <time className={cn("text-xs", mutedText)} dateTime={row.time}>{stamp.format(new Date(row.time))}</time>
              {downloadDetail === row.id && <div className="w-full space-y-1 pl-5" data-testid="cleanup-downloads-row-detail">
                <code className="desktop-path block text-xs">{row.path}</code>
                <CleanupRiskBadge name={row.name} risk={row.riskMeta ?? installerRisk} assessId={row.id} size={formatSize(row.bytes)} />
              </div>}
            </li>)}
          </ul>
          <div className="flex flex-wrap items-center justify-between gap-2">
            <span className={cn("text-xs", mutedText)}>已勾选 {selection.size} 项 · 每次最多 {CLEANUP_DOWNLOAD_BATCH_LIMIT} 项</span>
            <button type="button" data-testid="cleanup-downloads-move" className={secondaryButton} disabled={blocked || !selection.size}
              onClick={event => { trigger.current = event.currentTarget;
                const rows = downloads.rows.filter(row => selection.has(row.id));
                run(() => bridge.request("cleanup.downloads.prepare", { ids: rows.map(row => row.id) }), data => offer({ kind: "downloads", token: data.token, rows }));
              }}>移入回收站…</button>
          </div>
        </details>}
        {downloadResult && <div role="status" data-testid="cleanup-downloads-result" className="space-y-1 text-sm">
          <p>已移入回收站 {downloadResult.filter(item => item.status === "success").length} 项 · 跳过 {downloadResult.filter(item => item.status === "skipped").length} 项 · 未核验 {downloadResult.filter(item => item.status === "unverified").length} 项</p>
          {downloadResult.filter(item => item.status !== "success").map(item => <p key={item.id}>{item.detail}</p>)}
        </div>}
      </section>

      <section className="temp-card space-y-2" aria-label="Windows 回收站">
        <div className="flex flex-wrap items-center gap-2">
          <h3 className="text-sm font-semibold">Windows 回收站</h3><CleanupRiskBadge name="清空回收站" risk={recycleRisk} />
          {bin && <p data-testid="cleanup-recycle-stats" className="ml-auto text-xs tabular-nums" title={bin.bytes === null ? undefined : formatExactDiskBytes(bin.bytes)}>
            {bin.count === null ? "未知" : `${bin.count} 项 · ${formatSize(bin.bytes)}`}</p>}
        </div>
        {readErrors.recycle && <p role="status" className="temp-group-reason">{readErrors.recycle}</p>}
        {bin && <button type="button" data-testid="cleanup-recycle-empty" className={dangerButton} disabled={blocked || !bin.count}
          onClick={event => { trigger.current = event.currentTarget;
            run(() => bridge.request("cleanup.recycle.prepare", {}), data => offer({ kind: "recycle", token: data.token })); }}>清空回收站…</button>}
        {binResult && <div role="status" data-testid="cleanup-recycle-result" className="text-sm">
          <p>处理状态：{binResult.message}</p>
          <p>系统盘可用空间净变化：{binResult.deltaBytes === null ? "未知" : formatExactDiskBytes(binResult.deltaBytes, { signed: true })}</p>
        </div>}
      </section>
    </section>
    <ConfirmDialog open={pending !== null} title={pending?.kind === "downloads" ? "将所选旧安装包移入回收站？" : "永久清空回收站？"}
      confirmLabel={pending?.kind === "downloads" ? "确认移入回收站" : "确认清空"} tone={pending?.kind === "downloads" ? "warning" : "danger"}
      onCancel={dismiss} onConfirm={confirm} defaultFocusCancel>
      {pending?.kind === "downloads" ? <>
        <p>不会运行安装包或卸载软件。回收站清空前，这些文件可以还原。</p>
        <ul className="mt-2 list-disc break-all pl-5">{pending.rows.map(row => <li key={row.id}>{row.name}</li>)}</ul>
      </> : <p>这会永久清空所有驱动器的回收站，项目不可还原。继续后还须在 Windows 确认。</p>}
    </ConfirmDialog>
  </>;
}

const advisorNames = { wechat: "微信（WeChat Files）", wechatNew: "微信（xwechat_files）", qq: "QQ（Tencent Files）" } as const;

export function CleanupLargeAppGuide({ bridge, onViewPath }: { bridge: DesktopBridge; onViewPath: (path: string) => void }) {
  const { formatSize } = useDiskUnits();
  const { working, error, run } = useCleanupWork(bridge);
  const [rows, setRows] = useState<CleanupAdvisor[] | null>(null);
  return <section className={panel} aria-label="大户专治指引">
    <div className="flex flex-wrap items-center gap-2">
      <h2 className="text-sm font-semibold">微信与 QQ 本机数据</h2>
      <CleanupRiskBadge name="微信与 QQ 本机数据" risk={largeAppRisk} />
      <button type="button" data-testid="cleanup-advisor-read" className={cn(secondaryButton, "ml-auto")} disabled={working}
        onClick={() => run(() => bridge.request("cleanup.advisor.list", {}, defaultTimeout), data => setRows(data.rows))}>查看微信与 QQ 占用</button>
    </div>
    <p className={cn("text-xs", mutedText)}>可能包含聊天记录和附件，不建议手动删除整个目录。</p>
    {working && <p role="status" className="text-sm">正在统计本机目录…</p>}
    {error && <p role="alert" className="temp-issue">{error}</p>}
    {rows && <ul className="divide-y divide-slate-200 dark:divide-slate-700">
      {rows.map(row => <li key={row.id} data-testid="cleanup-advisor-row" className="space-y-1 py-2">
        <div className="flex flex-wrap items-center gap-2">
          <h3 className="text-sm font-semibold">{advisorNames[row.id]}</h3>
          <CleanupRiskBadge name={advisorNames[row.id]} risk={row.riskMeta ?? largeAppRisk}
            assessId={row.assessId} size={formatSize(row.bytes, { quality: row.quality })} />
          <span className="ml-auto text-sm tabular-nums" title={formatExactDiskBytes(row.bytes, { quality: row.quality })}>
            {formatSize(row.bytes, { quality: row.quality })}</span>
        </div>
        {row.path && <code className="desktop-path block text-xs">{row.path}</code>}
        {row.reason && <p className="temp-group-reason">{row.reason}</p>}
        {row.path !== null && <button type="button" data-testid="cleanup-advisor-disk" className={secondaryButton}
          onClick={() => { if (row.path !== null) onViewPath(row.path); }}>在磁盘占用中查看</button>}
      </li>)}
    </ul>}
    <div className="grid gap-3 text-sm sm:grid-cols-2">
      <div><h3 className="font-semibold">微信</h3><ol className="mt-1 list-decimal space-y-1 pl-5">
        <li>手机版聊天可用微信「聊天记录管理 → 备份与恢复」备份到电脑；迁移前先确认资料另有备份。</li>
        <li>在微信 4.x 的「设置 → 账号和存储 → 存储位置」核对目录。能改位置时按微信提示迁移，不混用新旧目录。</li>
        <li>打开几条聊天和附件核对，确认无误后再用微信内的管理功能清理不需要的缓存。</li>
      </ol></div>
      <div><h3 className="font-semibold">QQ</h3><ol className="mt-1 list-decimal space-y-1 pl-5">
        <li>先在 QQ 中确认重要记录和附件已另存；有备份或导出功能时优先用应用内功能。</li>
        <li>在当前版本的 QQ 设置中核对保存位置；若找不到迁移选项，先查询腾讯客服，不手动搬目录。</li>
        <li>核对记录和文件都能打开，再在 QQ 内清理不需要的缓存。</li>
      </ol></div>
    </div>
  </section>;
}
