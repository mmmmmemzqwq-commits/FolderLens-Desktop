import { createContext, useCallback, useContext, useLayoutEffect, useRef, useState, type ReactNode } from "react";
import type { DesktopBridge, Ticket } from "./bridge";
import type { CleanupRisk } from "./cleanup-protocol";
import { CLEANUP_AI_LIMIT, clampCleanupRisk, type CleanupAiInsight } from "./cleanup-ai-protocol";
import { ConfirmDialog } from "./ConfirmDialog";
import { CleanupRiskDetailDialog, cleanupRiskLevel, type CleanupRiskDetail } from "./CleanupRiskDetailDialog";
import { secondaryButton } from "./controls";

const dot = { low: "bg-emerald-600", medium: "bg-amber-500", high: "bg-red-600" } as const;

export const legacyStageRisk: CleanupRisk = { minRisk: "medium", reversible: "stage", localWhatIsIt: "此前核验的临时或暂存文件。",
  localWhyRisk: "程序可能仍需要它。", localImpact: "暂存可还原，不会释放磁盘空间；还原时遇到同名文件会跳过。",
  localRecommendation: "不确定就先保留。" };
export const legacyReadRisk: CleanupRisk = { minRisk: "medium", reversible: "readonly", localWhatIsIt: "本机占用统计。",
  localWhyRisk: "系统或软件可能仍依赖这些文件。", localImpact: "这里只统计，不修改文件。",
  localRecommendation: "如需处理，使用 Windows 或软件自带的功能。" };
export const recycleRisk: CleanupRisk = { minRisk: "high", reversible: "permanent", localWhatIsIt: "各驱动器的 Windows 回收站。",
  localWhyRisk: "可能还有需要找回的文件。", localImpact: "清空后项目无法从回收站还原。",
  localRecommendation: "先核对回收站，只在确认都不再需要时清空。" };
export const installerRisk: CleanupRisk = { minRisk: "medium", reversible: "recycle", localWhatIsIt: "超过 30 天未写入的旧安装包。",
  localWhyRisk: "以后重新安装或修复软件可能用到它。", localImpact: "移入 Windows 回收站，不会卸载已安装的软件。",
  localRecommendation: "确认不再需要后再单独勾选。" };
export const largeAppRisk: CleanupRisk = { minRisk: "high", reversible: "readonly", localWhatIsIt: "微信或 QQ 在电脑保存的本机数据。",
  localWhyRisk: "直接删除可能丢失聊天记录和附件。", localImpact: "FolderLens 只统计逻辑大小，不读取文件内容，不移动文件。",
  localRecommendation: "先备份，再使用软件自己的存储管理或迁移功能。" };

type Offer = { kind: "send"; revision: string; baseUrl: string; ids: string[] } | { kind: "settings" };
type Flight = { ticket: Ticket<unknown>; sent: boolean; ids: readonly string[] };
const emptyInsights: ReadonlyMap<string, CleanupAiInsight> = new Map();
const RiskContext = createContext({ open: (_detail: CleanupRiskDetail, _trigger: HTMLButtonElement) => {},
  assess: (_ids: readonly string[]) => {}, invalidate: (_ids: readonly string[]) => {}, insights: emptyInsights, busy: false });
export function useCleanupAiInvalidation() { return useContext(RiskContext).invalidate; }
export function useCleanupRiskInsights() { return useContext(RiskContext).insights; }

export function CleanupRiskDetails({ children, bridge, scope, onSettings }: {
  children: ReactNode; bridge: DesktopBridge; scope: string; onSettings: () => void;
}) {
  const [detail, setDetail] = useState<CleanupRiskDetail | null>(null);
  const [offer, setOffer] = useState<Offer | null>(null);
  const [busy, setBusy] = useState(false);
  const [notice, setNotice] = useState<string | null>(null);
  const [cache, setCache] = useState<ReadonlyMap<string, CleanupAiInsight>>(emptyInsights);
  const cacheRef = useRef(cache);
  const revision = useRef<string | null>(null);
  const flight = useRef<Flight | null>(null);
  const offerRef = useRef<Offer | null>(null);
  const trigger = useRef<HTMLButtonElement | null>(null);

  const revoke = useCallback(() => {
    const active = flight.current;
    flight.current = null;
    if (!active) return;
    active.ticket.abandon();
    if (active.sent) void bridge.request("host.cancel", { requestId: active.ticket.id }).result.catch(() => {});
  }, [bridge]);
  function replaceCache(next: ReadonlyMap<string, CleanupAiInsight>) {
    cacheRef.current = next;
    setCache(next);
  }
  const invalidate = useCallback((ids: readonly string[]) => {
    const current = cacheRef.current;
    if (ids.some(id => current.has(id))) {
      const kept = new Map(current);
      ids.forEach(id => kept.delete(id));
      cacheRef.current = kept;
      setCache(kept);
    }
    const pending = offerRef.current;
    const active = flight.current;
    if (pending?.kind === "send" && ids.some(id => pending.ids.includes(id))) {
      offerRef.current = null;
      setOffer(null);
      setNotice("系统状态已更新，请重新选择要判别的项目。");
    }
    if (active?.sent && ids.some(id => active.ids.includes(id))) {
      revoke(); setBusy(false);
      setNotice("系统状态已更新，已取消等待旧结果。已送达服务商的请求无法撤回。");
    }
  }, [revoke]);
  useLayoutEffect(() => {
    setDetail(null); setOffer(null); setBusy(false); setNotice(null); replaceCache(emptyInsights);
    revision.current = null;
    return () => { offerRef.current = null; revoke(); };
  }, [revoke, scope]);

  function request<T>(ticket: Ticket<T>, sent: boolean, accept: (reply: T) => void, ids: readonly string[] = []) {
    const active = { ticket, sent, ids };
    flight.current = active;
    setBusy(true);
    void ticket.result.then(value => {
      if (flight.current === active) accept(value);
    }).catch(() => {
      if (flight.current === active) setNotice("AI 判别暂不可用，仍显示本机说明。");
    }).finally(() => {
      if (flight.current === active) { flight.current = null; setBusy(false); }
    });
  }

  function begin(ids: readonly string[]) {
    if (flight.current || offerRef.current || ids.length === 0) return;
    if (ids.length > CLEANUP_AI_LIMIT) { setNotice("每次最多判别 20 项，请减少勾选。"); return; }
    setNotice(null);
    request(bridge.request("cleanup.ai.config", {}), false, config => {
      const previous = revision.current;
      revision.current = config.revision;
      if (previous !== config.revision || !config.configured) replaceCache(emptyInsights);
      const selected = config.configured && config.baseUrl ? {
        kind: "send" as const, revision: config.revision, baseUrl: config.baseUrl,
        ids: ids.filter(id => !cacheRef.current.has(id)),
      } : { kind: "settings" as const };
      if (selected.kind === "send" && selected.ids.length === 0) {
        setNotice("已显示本次会话的 AI 判别结果，未重复发送。");
        return;
      }
      if (selected.kind === "settings") setNotice("未配置 AI，仍可查看本机说明。");
      offerRef.current = selected;
      setOffer(selected);
    });
  }

  function discardOffer() { offerRef.current = null; setOffer(null); }
  function confirm() {
    const active = offerRef.current;
    if (!active || flight.current) return;
    discardOffer();
    if (active.kind === "settings") { onSettings(); return; }
    // The host owns the provider deadline; cancellation still invalidates this ticket.
    request(bridge.request("cleanup.ai.assess", { revision: active.revision, items: active.ids }, { timeoutMs: 0 }), true,
      reply => {
        if (reply.status === "local") { setNotice(reply.message ?? "未取得 AI 判别，仍显示本机说明。"); return; }
        const next = new Map([...cacheRef.current, ...reply.items.map(item => [item.id, item] as const)]);
        while (next.size > 200) { const first = next.keys().next(); if (first.done) break; next.delete(first.value); }
        replaceCache(next);
        setNotice(reply.message ?? `已判别 ${reply.items.length} 项。`);
      }, active.ids);
  }
  function stop() {
    const sent = flight.current?.sent;
    revoke(); setBusy(false);
    setNotice(sent ? "已取消等待。已送达服务商的请求无法撤回。" : null);
  }
  function open(next: CleanupRiskDetail, element: HTMLButtonElement) {
    trigger.current = element;
    if (!flight.current) setNotice(null);
    setDetail(next);
  }

  const pendingText = busy ? flight.current?.sent ? "正在等待 AI 判别…" : "正在核对 AI 配置…" : null;

  return <RiskContext.Provider value={{ open, assess: begin, invalidate, insights: cache, busy: busy || offer !== null }}>
    {children}
    {!detail && (busy || notice) && <div className="flex shrink-0 flex-wrap items-center justify-between gap-2 border-t border-slate-300 bg-white px-4 py-2 text-sm dark:border-slate-600 dark:bg-[#1a202c]" data-testid="cleanup-ai-status">
      <span role="status">{pendingText ?? notice}</span>
      {busy ? <button type="button" className={secondaryButton} data-testid="cleanup-ai-stop" onClick={stop}>取消等待</button>
        : <button type="button" className={secondaryButton} onClick={() => setNotice(null)}>关闭提示</button>}
    </div>}
    {detail && !offer && <CleanupRiskDetailDialog detail={detail} insight={detail.assessId ? cache.get(detail.assessId) : undefined}
      pending={pendingText} notice={notice} onAssess={() => { if (detail.assessId) begin([detail.assessId]); }} onStop={stop}
      onClose={() => { if (busy) stop(); setDetail(null); }} restoreFocus={() => {
        if (trigger.current?.isConnected) trigger.current.focus({ preventScroll: true });
      }} />}
    {offer && <ConfirmDialog open title={offer.kind === "send" ? "将元数据发送给 AI？" : "尚未配置 AI 助手"}
      confirmLabel={offer.kind === "send" ? "确认发送" : "打开 AI 助手配置"} onCancel={discardOffer} onConfirm={confirm} defaultFocusCancel>
      {offer.kind === "send" ? <div className="space-y-2 text-sm">
        <p>接收服务：<code data-testid="cleanup-ai-endpoint" className="break-all">{offer.baseUrl}</code></p>
        <p>仅发送这 {offer.ids.length} 项的名称、大小、分类及诊断所需元数据（如最后修改天数、规则来源或电池状态），不读文件内容。不会执行清理。</p>
        <p>取消等待不会撤回已送达服务商的请求。</p>
      </div> : <p>可继续查看本机内置风险说明；如需 AI 解读，请到「设置 → AI 助手配置」。</p>}
    </ConfirmDialog>}
  </RiskContext.Provider>;
}

export function CleanupAiBatchButton({ ids, disabled, system = false }: {
  ids: readonly string[]; disabled?: boolean; system?: boolean;
}) {
  const { assess, busy } = useContext(RiskContext);
  const capped = ids.length > CLEANUP_AI_LIMIT;
  return <>
    <button type="button" className={secondaryButton} data-testid={system ? "cleanup-ai-system" : "cleanup-ai-selected"}
      disabled={disabled || busy || ids.length === 0 || capped} title={capped ? "每次最多判别 20 项" : undefined}
      onClick={() => assess(ids)}>{system ? "✨ AI 判别系统项" : "✨ AI 判别所选风险"}</button>
    {capped && <span className="text-xs" data-testid="cleanup-ai-limit">每次最多判别 20 项，请减少勾选。</span>}
  </>;
}

export function CleanupRiskBadge({ name, risk, assessId, size }: CleanupRiskDetail) {
  const { open, insights } = useContext(RiskContext);
  const insight = assessId ? insights.get(assessId) : undefined;
  const level = insight ? clampCleanupRisk(risk.minRisk, insight.riskLevel) : risk.minRisk;
  return <button type="button" data-testid="cleanup-risk-badge" aria-haspopup="dialog"
    aria-label={`${insight ? "AI 已判别，" : ""}${cleanupRiskLevel[level]}，查看详情`} aria-description={name}
    className="inline-flex min-h-7 shrink-0 items-center gap-1 rounded-full border border-slate-300 px-2 text-xs font-medium hover:bg-slate-100 focus-visible:outline-2 focus-visible:outline-blue-600 dark:border-slate-600 dark:hover:bg-slate-800"
    onClick={event => { event.stopPropagation(); open({ name, risk, assessId, size }, event.currentTarget); }}>
    {insight && <span aria-hidden="true">✨</span>}
    <span className={`size-2 shrink-0 rounded-full ${dot[level]}`} aria-hidden="true" />{cleanupRiskLevel[level]}
  </button>;
}
