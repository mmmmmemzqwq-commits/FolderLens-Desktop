import { cn } from "@/lib/utils";
import type { OptimizerToolTrace } from "./ai-protocol";
import { mutedText, sectionBorder } from "./controls";

const stateText: Record<OptimizerToolTrace["status"], string> = {
  ok: "已读取",
  partial: "部分读取",
  unavailable: "无法读取",
  rejected: "未执行",
  timeout: "读取超时",
};

export function OptimizerToolTraceCard({ trace }: { trace: readonly OptimizerToolTrace[] }) {
  if (!trace.length) return null;
  const observed = trace.filter(({ status }) => status === "ok" || status === "partial").length;
  return (
    <details data-testid="optimizer-tool-trace" className={cn("mt-3 min-w-0 border-t pt-2 text-xs", sectionBorder)}>
      <summary className="w-fit cursor-pointer rounded-sm font-medium">
        {observed ? `本轮 AI 只读查看了 ${observed} 项本机信息` : "本轮 AI 未读取到本机信息"}
        {trace.length > observed && ` · ${trace.length - observed} 项未取得结果`}
      </summary>
      <ul className="mt-2 space-y-2">
        {trace.map(({ tool, label, arguments: args, status, summary }, index) => (
          <li key={`${tool}-${index}`} data-testid="optimizer-tool-trace-item"
            className={cn("min-w-0 rounded-md border p-2", sectionBorder)}>
            <div className="flex flex-wrap items-baseline justify-between gap-x-2 gap-y-0.5">
              <strong>{label}</strong><span className={mutedText}>{stateText[status]}</span>
            </div>
            <p className={cn("ai-context-text mt-1", mutedText)}>
              参数：{args ? <bdi dir="auto">{args}</bdi> : "无"}
            </p>
            <p className="ai-context-text mt-0.5">{summary}</p>
          </li>
        ))}
      </ul>
    </details>
  );
}
