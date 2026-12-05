import { useEffect, useState, type ReactNode } from "react";
import { Activity, ArrowRight, FileClock, HardDrive, MemoryStick, Power } from "lucide-react";
import { cn } from "@/lib/utils";
import type { DesktopBridge } from "./bridge";
import { mutedText, secondaryButton, sectionBorder } from "./controls";
import { useDiskUnits } from "./disk-units";
import { formatExactDiskBytes } from "./disk-values";
import type { HomeDrive, HomeOverview } from "./home-protocol";

export type HomeTarget =
  | { page: "disk"; root?: string }
  | { page: "startup"; enabledOnly: true }
  | { page: "temp" | "uninstall" | "network" | "optimizer" };

const surface = cn("min-w-0 rounded-xl border bg-white dark:bg-[#1a202c]", sectionBorder);
const sceneLink = cn(secondaryButton, "min-h-8 gap-1.5 px-2.5 text-xs");

function UsageBar({ label, value, warm = false }: { label: string; value: number; warm?: boolean }) {
  return (
    <div role="progressbar" aria-label={label} aria-valuemin={0} aria-valuemax={100} aria-valuenow={value}
      className="mt-2 h-1.5 w-full overflow-hidden rounded-full bg-slate-100 dark:bg-slate-700">
      <div style={{ width: value + "%" }} className={cn("h-full rounded-full",
        warm ? "bg-amber-600 dark:bg-amber-400" : "bg-[#0f62fe] dark:bg-blue-400")} />
    </div>
  );
}

function DriveCard({ drive, onOpen }: { drive: HomeDrive; onOpen: () => void }) {
  const { formatSize } = useDiskUnits();
  const free = drive.freeBytes === null ? null : BigInt(drive.freeBytes);
  const total = drive.totalBytes === null ? null : BigInt(drive.totalBytes);
  const known = free !== null && total !== null;
  const used = known ? Number((total - free) * 1000n / total) / 10 : 0;
  const low = known && free * 100n < total * 15n;
  const letter = drive.root.slice(0, 2);
  return (
    <li data-testid="home-drive" className={cn(surface, "p-3")}>
      <div className="flex flex-wrap items-center justify-between gap-x-2 gap-y-1">
        <button type="button" onClick={onOpen} aria-label={`查看 ${letter} 的磁盘占用`}
          className="flex max-w-full items-center gap-1.5 rounded text-left text-sm font-semibold text-[#0f62fe] hover:underline dark:text-blue-300">
          <HardDrive className="size-4 shrink-0" aria-hidden="true" />
          <bdi dir="ltr" className="shrink-0">{letter}</bdi>
          {drive.label && <bdi className="min-w-0 break-all font-medium">{drive.label}</bdi>}
          <ArrowRight className="size-3.5 shrink-0" aria-hidden="true" />
        </button>
        {drive.isSystem && <span className={cn("shrink-0 text-xs", mutedText)}>系统盘</span>}
      </div>
      {known ? (
        <>
          <UsageBar label={`${letter} 已用容量`} value={used} warm={low} />
          <div className={cn("mt-2 flex flex-wrap items-baseline justify-between gap-x-2 text-xs tabular-nums", mutedText)}>
            <span title={`可用 ${formatExactDiskBytes(drive.freeBytes)} / 共 ${formatExactDiskBytes(drive.totalBytes)}`}>
              可用 {formatSize(drive.freeBytes)} / 共 {formatSize(drive.totalBytes)}
            </span>
            {low && <span data-testid="home-space-low" className="text-amber-800 dark:text-amber-300">空间偏紧</span>}
          </div>
        </>
      ) : <p className={cn("mt-2 text-xs", mutedText)}>容量未知</p>}
    </li>
  );
}

function Scene({ title, icon, children }: { title: string; icon: ReactNode; children: ReactNode }) {
  return (
    <article data-testid="home-scene" className={cn(surface, "flex flex-col items-start justify-between gap-2.5 p-3")}>
      <h3 className="flex items-start gap-2 text-sm font-semibold">{icon}<span>{title}</span></h3>
      <div className="flex flex-wrap gap-1.5">{children}</div>
    </article>
  );
}

export function DesktopHomePage({ bridge, onOpen }: { bridge: DesktopBridge | null; onOpen: (target: HomeTarget) => void }) {
  const [overview, setOverview] = useState<HomeOverview | null>(null);
  const [failed, setFailed] = useState(false);
  const [attempt, setAttempt] = useState(0);
  const { formatSize } = useDiskUnits();
  useEffect(() => {
    if (!bridge) return;
    let active = true;
    const ticket = bridge.request("home.overview", {}, { timeoutMs: 6_000 });
    void ticket.result.then(
      value => { if (active) setOverview(value); },
      () => { if (active) setFailed(true); },
    );
    return () => { active = false; ticket.abandon(); };
  }, [bridge, attempt]);

  if (!bridge) return (
    <div className="flex flex-1 items-center justify-center p-5">
      <div role="alert" data-testid="host-connection-error" className={cn(surface, "w-full max-w-md p-6")}>
        <h1 className="font-semibold">未连接到桌面宿主</h1>
        <p className={cn("mt-1.5 text-sm", mutedText)}>请从 FolderLens 桌面应用重新打开。</p>
      </div>
    </div>
  );

  const systemDrive = overview?.drives.find(drive => drive.isSystem);
  const memory = overview?.memory;
  const symbol = "size-4 shrink-0 text-slate-500 dark:text-slate-400";
  return (
    <div data-testid="home-page" className="min-h-0 flex-1 overflow-y-auto px-4 py-4 sm:px-5">
      <div className="mx-auto max-w-5xl space-y-4">
        <section aria-labelledby="home-overview-title">
          <div className="mb-2 flex flex-wrap items-baseline justify-between gap-x-3 gap-y-1">
            <h1 id="home-overview-title" className="text-base font-semibold">电脑概况</h1>
            <span data-testid="home-windows" className={cn("text-xs", mutedText)}>
              {overview?.windowsName ?? (overview || failed ? "Windows 版本未知" : "")}
            </span>
          </div>
          {!overview && !failed && <p role="status" className={cn("py-2 text-sm", mutedText)}>正在读取电脑概况…</p>}
          {failed && <div className={cn(surface, "flex flex-wrap items-center gap-2.5 p-3 text-sm")}>
            <p role="status">暂时无法读取电脑概况。</p>
            <button type="button" className={sceneLink} onClick={() => { setFailed(false); setAttempt(attempt + 1); }}>重试</button>
          </div>}
          {overview && (
            <div className="grid grid-cols-[minmax(0,1fr)] items-start gap-2.5 min-[720px]:grid-cols-[minmax(0,2fr)_minmax(0,1fr)]">
              <ul aria-label="本机固定磁盘" className="grid gap-2.5 min-[1024px]:grid-cols-2">
                {overview.drives.map(drive => <DriveCard key={drive.root} drive={drive} onOpen={() => onOpen({ page: "disk", root: drive.root })} />)}
                {!overview.drives.length && <li className={cn(surface, "p-3 text-sm", mutedText)}>本机磁盘容量未知</li>}
              </ul>
              <section data-testid="home-memory" aria-label="物理内存" className={cn(surface, "p-3")}>
                <h2 className="flex items-center gap-1.5 text-sm font-semibold">
                  <MemoryStick className={symbol} aria-hidden="true" />物理内存
                </h2>
                <div className={cn("mt-2 flex flex-wrap justify-between gap-x-2 text-xs tabular-nums", mutedText)}>
                  <span title={formatExactDiskBytes(memory?.totalBytes ?? null)}>总量 {formatSize(memory?.totalBytes ?? null)}</span>
                  <span>已用 {memory?.usedPercent == null ? "未知" : <span>{memory.usedPercent}%</span>}</span>
                </div>
                {memory?.usedPercent != null && <UsageBar label="物理内存占用" value={memory.usedPercent} />}
              </section>
            </div>
          )}
        </section>

        <section aria-labelledby="home-scenes-title">
          <h2 id="home-scenes-title" className="mb-2 text-base font-semibold">你现在想解决什么问题？</h2>
          <div className="grid gap-2.5 min-[680px]:grid-cols-2">
            <Scene title="系统盘快满了，找出什么最占空间" icon={<HardDrive className={symbol} aria-hidden="true" />}>
              <button type="button" data-testid="home-scene-disk" className={sceneLink}
                onClick={() => onOpen({ page: "disk", root: systemDrive?.root })}>打开磁盘占用</button>
            </Scene>
            <Scene title="电脑开机慢，刚进桌面就卡" icon={<Power className={symbol} aria-hidden="true" />}>
              <button type="button" data-testid="home-scene-startup" className={sceneLink}
                onClick={() => onOpen({ page: "startup", enabledOnly: true })}>查看已开启的启动项</button>
            </Scene>
            <Scene title="整理临时文件，卸载不用的软件" icon={<FileClock className={symbol} aria-hidden="true" />}>
              <button type="button" className={sceneLink} onClick={() => onOpen({ page: "temp" })}>打开临时文件</button>
              <button type="button" className={sceneLink} onClick={() => onOpen({ page: "uninstall" })}>打开软件卸载</button>
            </Scene>
            <Scene title="网速变慢，或遇到弹窗和报错" icon={<Activity className={symbol} aria-hidden="true" />}>
              <button type="button" className={sceneLink} onClick={() => onOpen({ page: "network" })}>打开网络占用</button>
              <button type="button" className={sceneLink} onClick={() => onOpen({ page: "optimizer" })}>打开 AI 优化</button>
            </Scene>
          </div>
        </section>
      </div>
    </div>
  );
}
