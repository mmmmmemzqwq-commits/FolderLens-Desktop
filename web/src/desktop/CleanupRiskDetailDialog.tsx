import { useId, useLayoutEffect, useRef } from "react";
import { secondaryButton } from "./controls";
import type { CleanupRisk } from "./cleanup-protocol";
import { clampCleanupRisk, type CleanupAiInsight } from "./cleanup-ai-protocol";

export type CleanupRiskDetail = { name: string; risk: CleanupRisk; assessId?: string; size?: string };
export const cleanupRiskLevel = { low: "低风险", medium: "中风险", high: "高风险" } as const;
const reversibility = { stage: "暂存可还原", recycle: "回收站清空前可还原", toggle: "操作可撤回",
  permanent: "不可还原", readonly: "仅查看，不做改动" } as const;

export function CleanupRiskDetailDialog({ detail, insight, pending, notice, onAssess, onStop, onClose, restoreFocus }: {
  detail: CleanupRiskDetail; insight?: CleanupAiInsight; pending: string | null; notice: string | null;
  onAssess: () => void; onStop: () => void; onClose: () => void; restoreFocus: () => void;
}) {
  const dialog = useRef<HTMLDialogElement>(null);
  const closeButton = useRef<HTMLButtonElement>(null);
  const titleId = useId();
  const focusBack = useRef(restoreFocus);
  useLayoutEffect(() => { focusBack.current = restoreFocus; }, [restoreFocus]);
  useLayoutEffect(() => {
    const modal = dialog.current;
    modal?.showModal();
    closeButton.current?.focus();
    return () => { modal?.close(); focusBack.current(); };
  }, []);

  const risk = detail.risk;
  const effective = insight ? clampCleanupRisk(risk.minRisk, insight.riskLevel) : risk.minRisk;
  const raised = insight && (insight.raised || effective !== insight.riskLevel);
  const safeInsight = raised ? undefined : insight;
  return <dialog ref={dialog} aria-labelledby={titleId} data-testid="cleanup-risk-detail"
    className="m-auto max-h-[88vh] w-[min(32rem,calc(100%-2rem))] overflow-y-auto rounded-xl border border-slate-300 bg-white p-5 text-slate-900 backdrop:bg-slate-950/50 dark:border-slate-600 dark:bg-[#1a202c] dark:text-slate-100"
    onCancel={event => { event.preventDefault(); onClose(); }}>
    <h2 id={titleId} className="break-all text-base font-semibold">{detail.name} · {insight && "✨ "}{cleanupRiskLevel[effective]}</h2>
    <p className="mt-1 text-sm">{detail.size && `${detail.size} · `}{reversibility[risk.reversible]}</p>
    {raised && <p data-testid="cleanup-ai-raised" className="mt-2 text-sm">已按本机规则保留{cleanupRiskLevel[effective]}，以下为本机说明。</p>}
    {safeInsight && <p className="mt-2 text-sm">AI 解读；影响与还原方式以本机规则为准。</p>}
    <dl className="mt-4 space-y-3 break-words text-sm">
      {([["这是什么", safeInsight?.whatIsIt ?? risk.localWhatIsIt], ["为什么有风险", safeInsight?.whyRisk ?? risk.localWhyRisk],
        ["影响", risk.localImpact], ["建议", safeInsight?.recommendation ?? risk.localRecommendation]] as const).map(([label, value]) =>
        <div key={label}><dt className="font-semibold">{label}</dt><dd>{value}</dd></div>)}
    </dl>
    {(notice || pending) && <p role="status" data-testid="cleanup-ai-detail-status" className="mt-3 text-sm">{pending ?? notice}</p>}
    <div className="mt-4 flex flex-wrap justify-end gap-2">
      {detail.assessId && !insight && !pending && <button type="button" className={secondaryButton}
        data-testid="cleanup-ai-detail" onClick={onAssess}>✨ 让 AI 结合我的电脑详细解读此项</button>}
      {pending && <button type="button" className={secondaryButton} data-testid="cleanup-ai-stop" onClick={onStop}>取消等待</button>}
      <button ref={closeButton} type="button" className={secondaryButton} onClick={onClose}>关闭</button>
    </div>
  </dialog>;
}
