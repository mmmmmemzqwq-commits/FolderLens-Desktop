import { ChevronDown, ExternalLink } from "lucide-react";
import { useLayoutEffect } from "react";
import { cn } from "@/lib/utils";
import { mutedText, primaryButton, secondaryButton, sectionBorder } from "./controls";
import { CleanupRiskBadge, legacyReadRisk, legacyStageRisk, useCleanupAiInvalidation } from "./CleanupRiskDetails";
import { formatExactDiskBytes } from "./disk-values";
import { useDiskUnits } from "./disk-units";
import type { TempAgeDays, TempCategory, TempGroup, TempSystemGroup } from "./temp-protocol";

export type TempAge = TempAgeDays;
const names = {
  userTemp: "应用临时文件",
  crashDumps: "程序崩溃记录",
  thumbnails: "Windows 缩略图缓存",
  edgeCache: "Edge 缓存",
  chromeCache: "Chrome 缓存",
  firefoxCache: "Firefox 缓存",
  windowsReports: "Windows 错误报告",
  shaderCaches: "显卡着色器缓存",
  appCaches: "常见软件缓存",
  developerCaches: "开发者缓存",
} satisfies Record<TempCategory, string>;

export const tempCategoryName = (category: TempCategory) => names[category];

const sourceNotes = {
  userTemp: "软件留下的临时文件和日志，保留最近 1 天的内容。",
  crashDumps: "排查闪退时可能用到，保留最近 1 天的记录。",
  thumbnails: "文件预览图，不是原文件；系统占用时跳过。",
  edgeCache: "可重新生成的网页缓存，不含书签和登录信息。",
  chromeCache: "可重新生成的网页缓存，不含书签和登录信息。",
  firefoxCache: "可重新生成的网页缓存，不含书签和登录信息。",
  windowsReports: "记录 Windows 错误，仍在排查故障时请保留。",
  shaderCaches: "游戏或软件会重新生成；下次打开时可能稍慢。",
  appCaches: "软件留下的纯缓存，使用中的文件会跳过。",
  developerCaches: "npm、pip 等下载的缓存，离线安装时可能要用。",
} satisfies Record<TempCategory, string>;

const systemNames = {
  recycle: "回收站",
  deliveryOptimization: "传递优化缓存",
  windowsUpdate: "Windows 更新下载缓存",
} satisfies Record<TempSystemGroup["category"], string>;
const systemSpace = "Windows 系统空间（交由系统清理）";

export function TempAgePicker({ value, busy, onChange }: { value: TempAge; busy: boolean; onChange: (value: TempAge) => void }) {
  return (
    <label className={cn("flex flex-wrap items-center gap-2 text-xs", mutedText)}>
      <span>缓存最后写入</span>
      <select data-testid="temp-age-days" value={value} disabled={busy}
        className="min-h-8 max-w-full rounded-md border border-slate-300 bg-white px-2 text-sm dark:border-slate-600 dark:bg-slate-900"
        onChange={event => {
          const next = Number(event.currentTarget.value);
          if (next === 0 || next === 1 || next === 3 || next === 7) onChange(next);
        }}>
        <option value={0}>不限时间（仍保留新临时文件和崩溃记录）</option>
        <option value={1}>至少 1 天前</option>
        <option value={3}>至少 3 天前</option>
        <option value={7}>至少 7 天前</option>
      </select>
    </label>
  );
}

export function TempGroupHeader({ group, open, toggleId, selected, busy, onToggle, onSelect }: {
  group: TempGroup; open: boolean; toggleId: string; selected: number; busy: boolean;
  onToggle: () => void; onSelect: (checked: boolean) => void;
}) {
  const { formatSize } = useDiskUnits();
  const name = names[group.category];
  const all = selected === group.eligibleCount;
  return (
    <div className="temp-group-heading">
      <input type="checkbox" data-testid="temp-group-select" className="mt-1 size-4 shrink-0 accent-[#0f62fe]"
        ref={element => { if (element) element.indeterminate = selected > 0 && !all; }}
        aria-label={name + "全选"} disabled={busy} checked={all} onChange={event => onSelect(event.currentTarget.checked)} />
      <div className="min-w-0 space-y-1">
        <div className="flex flex-wrap items-center gap-x-2 gap-y-1">
          <h3 className="text-sm font-semibold">{name}</h3>
          <CleanupRiskBadge name={name} risk={group.riskMeta ?? legacyStageRisk}
            assessId={group.assessId} size={formatSize(group.eligibleBytes)} />
        </div>
        <p className={cn("text-xs", mutedText)}>{sourceNotes[group.category]}</p>
      </div>
      <div className="temp-group-facts">
        <p className="text-sm font-semibold tabular-nums" title={formatExactDiskBytes(group.eligibleBytes)}>
          {formatSize(group.eligibleBytes)} <span className={cn("text-xs font-normal", mutedText)}>· {group.eligibleCount} 项</span>
        </p>
        {(group.lockedCount > 0 || group.skippedCount > 0) && (
          <p className={cn("text-xs tabular-nums", mutedText)}>
            {group.lockedCount > 0 && `锁定 ${group.lockedCount} 项`}{group.lockedCount > 0 && group.skippedCount > 0 && " · "}
            {group.skippedCount > 0 && `其他跳过 ${group.skippedCount} 项`}
          </p>
        )}
        <button type="button" data-testid="temp-group-toggle" aria-expanded={open} aria-controls={toggleId}
          className="inline-flex min-h-7 items-center gap-1 justify-self-end rounded-sm text-xs font-medium" onClick={onToggle}>
          {open ? "收起文件明细" : "展开文件明细"}<ChevronDown aria-hidden="true" className={cn("size-3.5", open && "rotate-180")} />
        </button>
      </div>
    </div>
  );
}

const runningBrowserPrefix = "浏览器正在运行，仅统计。请先关闭浏览器后再暂存。";
export const tempGroupIsRunning = (group: TempGroup) => group.blockedByRunning === true;

export function TempRunningGroup({ group, busy, onRefresh }: { group: TempGroup; busy: boolean; onRefresh: () => void }) {
  const chromium = group.category === "edgeCache" || group.category === "chromeCache";
  const reason = chromium && group.reason?.startsWith(runningBrowserPrefix)
    ? group.reason.slice(runningBrowserPrefix.length).trim() : group.reason;
  return <li data-testid="temp-running-group" data-category={group.category} className="temp-card flex flex-wrap items-center justify-between gap-2">
    <div className="min-w-0">
      <h3 className="text-sm font-semibold">{names[group.category]}</h3>
      {chromium ? <p data-testid="temp-browser-running-guidance" className="temp-group-reason">
        检测到浏览器正在后台运行。请完全关闭后重新扫描。
        {group.category === "edgeCache" && "可从托盘退出 Edge，或在 Edge 设置中关闭「启动增强」。"}
      </p> : <p className="temp-group-reason">退出相关软件后重新检测。</p>}
      {reason && <p className={cn("text-xs", mutedText)}>{reason}</p>}
    </div>
    <button type="button" className={secondaryButton} data-testid="temp-running-refresh" disabled={busy}
      aria-label={`重新检测：${names[group.category]}（会刷新缓存扫描）`} onClick={onRefresh}>重新检测</button>
  </li>;
}

export function TempSystemReadOnly({ groups, busy, onRead, onOpen }: {
  groups: TempSystemGroup[] | null; busy: boolean; onRead: () => void; onOpen: () => void;
}) {
  const { formatSize } = useDiskUnits();
  const invalidateRisk = useCleanupAiInvalidation();
  useLayoutEffect(() => { invalidateRisk(["update.delivery", "deliveryOptimization", "windowsUpdate", "recycle"]); }, [groups, invalidateRisk]);
  return (
    <section aria-label={systemSpace} className="min-w-0 flex-1">
      <div className={cn("temp-bar border-b", sectionBorder)}>
        <div className="space-y-1">
          <div className="flex flex-wrap items-center gap-2">
            <h2 className="text-sm font-semibold">更新与传递优化</h2>
            <CleanupRiskBadge name="更新与传递优化" risk={legacyReadRisk} assessId="update.delivery" />
          </div>
          <p className={cn("text-xs", mutedText)}>交由 Windows 官方工具处理，FolderLens 不直接改动系统目录。</p>
        </div>
        <div className="flex flex-wrap gap-1.5">
          <button type="button" data-testid="temp-system-scan" className={primaryButton} disabled={busy} onClick={onRead}>刷新更新占用</button>
          <button type="button" data-testid="temp-system-settings" className={secondaryButton} disabled={busy} onClick={onOpen}>
            <ExternalLink aria-hidden="true" className="size-4" />打开 Windows 存储感知
          </button>
        </div>
      </div>
      {groups === null ? busy && <p role="status" className={cn("px-4 py-3 text-sm", mutedText)}>正在读取更新缓存占用…</p> : (
        <ul className="temp-system-list">
          {groups.filter(group => group.category !== "recycle").map(group => (
            <li key={group.category} data-testid="temp-system-row" data-category={group.category} className={cn("temp-system-item border-b", sectionBorder)}>
              <div className="min-w-0 space-y-1">
                <h2 className="text-sm font-semibold">{systemNames[group.category]}</h2>
                <CleanupRiskBadge name={systemNames[group.category]} risk={group.riskMeta ?? legacyReadRisk}
                  assessId={group.category} size={formatSize(group.bytes)} />
                {group.sourcePath && <code className={cn("desktop-path block text-xs", mutedText)}>{group.sourcePath}</code>}
                {group.reason && <p className="temp-group-reason">{group.reason}</p>}
              </div>
              <strong className="text-sm font-semibold tabular-nums" title={formatExactDiskBytes(group.bytes, { quality: group.quality })}>
                {group.quality === "unknown" ? "未知" : "估算 " + formatSize(group.bytes, { quality: group.quality })}
              </strong>
            </li>
          ))}
          {groups.every(group => group.category === "recycle") && <li className={cn("px-4 py-5 text-sm", mutedText)}>未返回更新缓存数据。</li>}
        </ul>
      )}
    </section>
  );
}
