import { Activity, ArrowDown, ArrowDownUp, ArrowUp, Copy, FolderOpen, Pause, Play, Shield } from "lucide-react";
import { useEffect, useMemo, useState } from "react";
import { cn } from "@/lib/utils";
import type { DesktopBridge } from "./bridge";
import { ConfirmDialog } from "./ConfirmDialog";
import { mutedText, secondaryButton, sectionBorder } from "./controls";
import { NoviceHint } from "./NoviceHint";
import type { NetworkPoint, NetworkRow } from "./network-protocol";
import {
  activeNetworkOrder, buildNetworkSeries, filterNetworkRows, formatExactNetworkBytes, formatNetworkBytes,
  formatNetworkRate, formatTcpConnections, nearestNetworkPoint, orderNetworkRows, type NetworkSort, type NetworkSortColumn,
} from "./network-values";
import { processNoviceHint } from "./novice-hints";
import { useDesktopNetwork } from "./useDesktopNetwork";
import { useDiskUnits } from "./disk-units";
import "./network.css";

const modeName = { traffic: "进程速率视图", tcp: "TCP 连接视图", unavailable: "进程列表不可用" };
const observedFormat = new Intl.DateTimeFormat("zh-CN", { dateStyle: "short", timeStyle: "medium" });
const recentFormat = new Intl.NumberFormat("zh-CN", { maximumFractionDigits: 1 });
const columns = [
  { key: "name", label: "进程", className: "min-w-24 pl-3 pr-1", align: "left" },
  { key: "pid", label: "PID", className: "w-14 px-1", align: "right" },
  { key: "up", label: "上传", className: "w-19 px-1", align: "right" },
  { key: "down", label: "下载", className: "w-19 px-1", align: "right" },
  { key: "total", label: "累计流量", className: "w-29 px-1", align: "right" },
  { key: "tcp", label: "已建立 TCP", className: "w-23 pl-1 pr-3", align: "right" },
] as const;

function NetworkChart({ title, points, testId, empty, paused }: {
  title: string; points: NetworkPoint[]; testId: string; empty: string; paused: boolean;
}) {
  const down = buildNetworkSeries(points, "downBps");
  const up = buildNetworkSeries(points, "upBps");
  const hasData = down.length + up.length > 0;
  const peak = hasData ? Math.max(0, ...[...down, ...up].flat().map(point => point.bps)) : null;
  const max = peak && peak > 0 ? peak : 1;
  const position = (age: number, bps: number): [number, number] => [5 + ((60 - age) / 60) * 590, 92 - (bps / max) * 80];
  const [pointer, setPointer] = useState<number | null>(null);
  const [keyboard, setKeyboard] = useState<number | null>(null);
  const cursor = pointer ?? keyboard;
  const point = cursor === null ? null : nearestNetworkPoint(points, cursor);
  const readAge = point?.ageSeconds ?? cursor;
  const cursorX = readAge === null ? null : position(readAge, 0)[0];
  return (
    <div>
      <div className={cn("mb-0.5 flex justify-end text-[11px] tabular-nums", mutedText)} data-testid={testId + "-peak"}>
        峰值 {formatNetworkRate(peak)}
      </div>
      <div className="relative rounded-md" role="group" tabIndex={0}
        data-testid={testId + "-control"} aria-label={title + "，左右方向键查看读数"}
        onFocus={() => setKeyboard(points.at(-1)?.ageSeconds ?? 0)}
        onBlur={() => setKeyboard(null)}
        onKeyDown={event => {
          const age = keyboard ?? points.at(-1)?.ageSeconds ?? 0;
          switch (event.key) {
            case "ArrowLeft": case "ArrowDown": setKeyboard(Math.min(60, age + 1)); break;
            case "ArrowRight": case "ArrowUp": setKeyboard(Math.max(0, age - 1)); break;
            case "Home": setKeyboard(60); break;
            case "End": setKeyboard(0); break;
            default: return;
          }
          event.preventDefault();
          setPointer(null);
        }}>
        <svg
          viewBox="0 0 600 100" preserveAspectRatio="none"
          className="network-chart w-full rounded-md border border-slate-200 bg-slate-50 dark:border-slate-700 dark:bg-slate-900/60"
          data-testid={testId} role="img"
          aria-label={hasData ? title + "，下载实线，上传虚线，缺样本断开" : title + "，" + empty}
          onPointerMove={event => {
            const rect = event.currentTarget.getBoundingClientRect();
            if (rect.width <= 0) return;
            const x = (event.clientX - rect.left) / rect.width * 600;
            setPointer(Math.min(60, Math.max(0, (595 - x) / 590 * 60)));
          }}
          onPointerLeave={() => setPointer(null)}
        >
          {[12, 52, 92].map((y) => (
            <line key={y} x1={5} x2={595} y1={y} y2={y} stroke="currentColor"
              vectorEffect="non-scaling-stroke" className="text-slate-200 dark:text-slate-700" />
          ))}
          {(["download", "upload"] as const).flatMap((direction) =>
            (direction === "download" ? down : up).map((segment, index) => {
              const coordinates = segment.map((point) => position(point.ageSeconds, point.bps));
              const color = direction === "download"
                ? "text-blue-700 dark:text-blue-400" : "text-amber-700 dark:text-amber-300";
              if (coordinates.length === 1) {
                const [cx, cy] = coordinates[0];
                return <line key={direction + index} data-direction={direction} x1={cx - 0.35} x2={cx + 0.35} y1={cy} y2={cy}
                  strokeWidth="3.5" strokeLinecap="round" className={color} stroke="currentColor" vectorEffect="non-scaling-stroke" />;
              }
              return <path key={direction + index} data-direction={direction}
                d={"M " + coordinates.map(([x, y]) => x.toFixed(2) + " " + y.toFixed(2)).join(" L ")}
                fill="none" stroke="currentColor" strokeDasharray={direction === "upload" ? "5 4" : undefined}
                strokeWidth="2.2" strokeLinejoin="round" strokeLinecap="round" vectorEffect="non-scaling-stroke" className={color} />;
            }),
          )}
          {cursorX !== null && <line x1={cursorX} x2={cursorX} y1={5} y2={96} stroke="currentColor"
            strokeDasharray="3 3" vectorEffect="non-scaling-stroke" className="text-slate-500 dark:text-slate-400" />}
        </svg>
        {!hasData && <span aria-hidden="true" className={cn("pointer-events-none absolute inset-0 grid place-items-center text-sm", mutedText)}>{empty}</span>}
      </div>
      {readAge !== null && (
        <div data-testid={testId + "-readout"} aria-live={pointer === null ? "polite" : "off"}
          className={cn("network-readout rounded bg-slate-100 px-1.5 py-0.5 text-[11px] tabular-nums dark:bg-slate-800", mutedText)}>
          <span>{readAge < 0.05 ? "0 秒前" : recentFormat.format(readAge) + " 秒前"}</span>
          <span>下载 {formatNetworkRate(point?.downBps ?? null)}</span>
          <span>上传 {formatNetworkRate(point?.upBps ?? null)}</span>
        </div>
      )}
      <div className={cn("mt-1 flex flex-wrap items-center justify-between gap-x-2 gap-y-1 text-[11px]", mutedText)}>
        <span>60 秒前</span>
        <span className="flex flex-wrap items-center justify-center gap-x-3 gap-y-1">
          <span className="inline-flex items-center gap-1.5">
            <i aria-hidden="true" className="w-4 border-t-2 border-blue-700 dark:border-blue-400" />下载
          </span>
          <span className="inline-flex items-center gap-1.5">
            <i aria-hidden="true" className="w-4 border-t-2 border-dashed border-amber-700 dark:border-amber-300" />上传
          </span>
        </span>
        <span>{paused ? "暂停前" : "现在"}</span>
      </div>
    </div>
  );
}

function Cumulative({ row, details }: { row: NetworkRow; details?: boolean }) {
  const { unit } = useDiskUnits();
  const since = row.observedSince;
  if (since == null) return <span data-testid={details ? "network-detail-cumulative" : "network-row-cumulative"}>未知</span>;
  const up = row.sessionUpBytes;
  const down = row.sessionDownBytes;
  return (
    <div data-testid={details ? "network-detail-cumulative" : "network-row-cumulative"}
      className={cn("grid gap-0.5 tabular-nums", details ? "text-xs" : "text-[11px]")}>
      <span title={formatExactNetworkBytes(down)}>{details ? "累计下载 " : "↓ "}{formatNetworkBytes(down, unit)}</span>
      <span title={formatExactNetworkBytes(up)}>{details ? "累计上传 " : "↑ "}{formatNetworkBytes(up, unit)}</span>
      <time data-testid={details ? "network-observed-since" : undefined} dateTime={since}
        className={cn("break-words text-[10px]", mutedText)}>{details ? "统计起点 " : "起于 "}{observedFormat.format(new Date(since))}</time>
    </div>
  );
}

export function DesktopNetworkPage({ bridge }: { bridge: DesktopBridge }) {
  const network = useDesktopNetwork(bridge);
  const { snapshot, sampling, selected } = network;
  const hint = selected && processNoviceHint(selected.name);
  const unavailable = snapshot?.mode === "unavailable";
  const [search, setSearch] = useState("");
  const [sort, setSort] = useState<NetworkSort | null>(null);
  const [confirmView, setConfirmView] = useState<string | null>(null);
  const locationBlocked = snapshot?.mode === "tcp" &&
    (snapshot.elevationReason === "untrustedLocation" || network.elevationReason === "untrustedLocation");
  const canElevate = sampling && snapshot?.mode === "tcp" && snapshot.canRequestElevation === true && !locationBlocked;
  const showCumulative = snapshot?.canRequestElevation !== undefined || snapshot?.adapters !== undefined ||
    snapshot?.rows.some(row => row.sessionUpBytes !== undefined || row.sessionDownBytes !== undefined);
  const order = activeNetworkOrder(snapshot?.mode, sort);
  const rows = useMemo(() => orderNetworkRows(filterNetworkRows(snapshot?.rows ?? [], search), snapshot?.mode, sort),
    [snapshot?.rows, snapshot?.mode, search, sort]);
  useEffect(() => {
    if (confirmView !== null && (!canElevate || snapshot?.viewId !== confirmView)) setConfirmView(null);
  }, [canElevate, confirmView, snapshot?.viewId]);

  function chooseOrder(key: NetworkSortColumn) {
    setSort({ key, direction: order.key === key ? (order.direction === "ascending" ? "descending" : "ascending") :
      key === "name" || key === "pid" ? "ascending" : "descending" });
  }

  return (
    <div data-testid="network-page" className="network-page flex min-h-0 min-w-0 flex-1 flex-col bg-white dark:bg-[#1a202c]">
      <header className={cn("flex shrink-0 flex-wrap items-center justify-between gap-2 border-b px-4 py-2.5", sectionBorder)}>
        <div className="flex flex-wrap items-center gap-x-2.5 gap-y-1">
          <Activity aria-hidden="true" className="size-4 text-blue-700 dark:text-blue-400" />
          <h1 className="text-sm font-semibold">网络占用</h1>
          <span data-testid="network-mode" role="status" className={cn("rounded px-2 py-0.5 text-xs font-medium",
            !sampling || unavailable ? "bg-slate-100 text-slate-700 dark:bg-slate-800 dark:text-slate-200"
              : snapshot?.mode === "tcp"
                ? "bg-amber-100 text-amber-900 dark:bg-amber-950/60 dark:text-amber-200"
                : "bg-blue-50 text-blue-800 dark:bg-blue-950/60 dark:text-blue-200")}>
            {!sampling ? (network.error ? "采样已停止" : "已暂停") : snapshot ? modeName[snapshot.mode] : "正在采样"}
          </span>
        </div>
        <button type="button" className={cn(secondaryButton, "min-h-8 px-2.5 text-xs")}
          data-testid={sampling ? "network-pause" : "network-resume"} onClick={network.toggle}>
          {sampling ? <Pause aria-hidden="true" className="size-3.5" /> : <Play aria-hidden="true" className="size-3.5" />}
          {sampling ? "暂停采样" : "继续采样"}
        </button>
      </header>

      <section aria-labelledby="network-machine-heading" className={cn("shrink-0 border-b px-4 py-3", sectionBorder)}>
        <div className="mb-2 flex flex-wrap items-baseline justify-between gap-x-5 gap-y-1.5">
          <h2 id="network-machine-heading" className="text-sm font-semibold">整机 · 最近 60 秒</h2>
          {!!snapshot?.adapters && (
            <select data-testid="network-adapter" aria-label="整机网卡" disabled={!sampling || network.adapterBusy || network.elevationBusy}
              value={snapshot.adapterId ?? ""} className={cn("network-field", "max-w-full")}
              onChange={event => void network.changeAdapter(event.currentTarget.value || null)}>
              <option value="">全部活跃网卡</option>
              {snapshot.adapters.map(adapter => <option key={adapter.id} value={adapter.id}>{adapter.name}{adapter.isVirtual ? "（虚拟）" : ""}</option>)}
            </select>
          )}
          <div className="flex flex-wrap items-center gap-x-4 gap-y-1 text-sm tabular-nums">
            <span className="inline-flex items-center gap-1.5">
              <ArrowDown aria-hidden="true" className="size-4 text-blue-700 dark:text-blue-400" />
              <span className={cn("text-xs", mutedText)}>下载</span>
              <strong data-testid="network-machine-down">{formatNetworkRate(snapshot?.downBps ?? null)}</strong>
            </span>
            <span className="inline-flex items-center gap-1.5">
              <ArrowUp aria-hidden="true" className="size-4 text-amber-700 dark:text-amber-300" />
              <span className={cn("text-xs", mutedText)}>上传</span>
              <strong data-testid="network-machine-up">{formatNetworkRate(snapshot?.upBps ?? null)}</strong>
            </span>
          </div>
        </div>
        <NetworkChart title="整机最近 60 秒速率" points={snapshot?.machineTrend ?? []} testId="network-machine-trend"
          empty="暂无速率样本" paused={!sampling && !!snapshot} />
        {!!snapshot?.machineNote && <p data-testid="network-machine-note" className={cn("mt-1 text-xs", mutedText)}>{snapshot.machineNote}</p>}
        {network.adapterStatus && <p role="status" className={cn("mt-1 text-xs", mutedText)}>{network.adapterStatus}</p>}
      </section>

      {network.error && <p role="alert" className="shrink-0 border-b border-red-200 bg-red-50 px-4 py-2 text-sm text-red-800 dark:border-red-900 dark:bg-red-950/45 dark:text-red-200">
        {network.error}
      </p>}
      {snapshot?.appsNote && <p data-testid="network-apps-note" className={cn("shrink-0 border-b px-4 py-2 text-xs", sectionBorder,
        unavailable ? "bg-amber-50 text-amber-900 dark:bg-amber-950/35 dark:text-amber-200" : mutedText)}>
        {snapshot.appsNote}
      </p>}
      {locationBlocked ? (
        <div role="status" data-testid="network-untrusted-location"
          className="shrink-0 border-b border-amber-200 bg-amber-50 px-4 py-2 text-xs leading-relaxed text-amber-950 dark:border-amber-900/70 dark:bg-amber-950/35 dark:text-amber-100">
          <p className="font-semibold">当前只显示各软件的连接数</p>
          <p>便携版或仅为当前用户安装的位置通常不受系统保护。当前安装位置或运行环境未通过检查，未请求管理员授权，暂时只能查看各软件的 TCP 连接数。</p>
          <p>如需尝试查看实时网速，请使用安装版并选择「为所有用户安装」，再手动启用并确认。是否可用取决于 Windows 和安装环境。</p>
        </div>
      ) : (snapshot?.elevationNote || canElevate || network.elevationStatus) && (
        <div className={cn("flex flex-wrap items-center justify-between gap-2 border-b px-4 py-2", sectionBorder)}>
          <div className={cn("min-w-0 text-xs", mutedText)}>
            {snapshot?.elevationNote && snapshot.elevationNote !== network.elevationStatus && <p>{snapshot.elevationNote}</p>}
            {network.elevationStatus && <p role="status" data-testid="network-elevation-status">{network.elevationStatus}</p>}
          </div>
          {canElevate && (
            <button type="button" data-testid="network-enable-rates" disabled={network.elevationBusy || network.adapterBusy}
              className={cn(secondaryButton, "min-h-8 px-2 text-xs")} onClick={() => setConfirmView(snapshot!.viewId)}>
              <Shield aria-hidden="true" className="size-3.5 shrink-0" />
              {network.elevationBusy ? "等待管理员确认…" : "启用进程速率采集（需管理员确认）"}
            </button>
          )}
        </div>
      )}

      <div className="network-workspace">
        <section aria-label="进程列表" className="network-table">
          <div className={cn("flex min-w-0 flex-wrap items-center gap-2 border-b px-3 py-1.5", sectionBorder)}>
            <input type="search" aria-label="按进程名或 PID 搜索" data-testid="network-search" placeholder="进程名或 PID" maxLength={200}
              value={search} className="network-field min-w-[min(100%,10rem)] flex-1"
              onChange={event => {
                const next = event.currentTarget.value;
                if (selected && !filterNetworkRows([selected], next).length) network.select(null);
                setSearch(next);
              }} />
            {search.trim() && <span className={cn("text-xs tabular-nums", mutedText)}>{rows.length} / {snapshot?.rows.length ?? 0} 项</span>}
          </div>
          <div className="network-table-scroll">
            <table data-testid="network-rows" className={cn("w-full border-collapse text-left text-xs tabular-nums",
              showCumulative && "network-process-table")}>
              <thead className="sticky top-0 z-10 bg-slate-100 text-[#475569] dark:bg-[#151a24] dark:text-slate-300">
                <tr>
                  {columns.map(({ key, label, className, align }) => {
                    if (key === "total" && !showCumulative) return null;
                    const sorted = order.key === key;
                    const Icon = sorted ? order.direction === "ascending" ? ArrowUp : ArrowDown : ArrowDownUp;
                    return <th scope="col" key={key} className={cn(className, align === "right" && "text-right")}
                      aria-sort={sorted ? order.direction : undefined}>
                      <button type="button" data-testid={"network-sort-" + key}
                        className={cn("inline-flex min-h-8 items-center gap-1 whitespace-nowrap rounded px-0.5 font-medium", sorted && "text-blue-700 dark:text-blue-300")}
                        onClick={() => chooseOrder(key)}>
                        {label}<Icon aria-hidden="true" className="size-3 shrink-0" />
                      </button>
                    </th>;
                  })}
                </tr>
              </thead>
              <tbody>
                {rows.map((row) => (
                  <tr key={row.id} data-testid={"network-row-" + row.id} onClick={() => network.select(row.id)}
                    className={cn("cursor-pointer border-b border-slate-100 dark:border-slate-800",
                      selected?.id === row.id ? "bg-blue-100 dark:bg-blue-950/60" : "hover:bg-slate-50 dark:hover:bg-slate-800/65")}>
                    <th scope="row" className="min-w-0 py-1 pl-3 pr-1 font-medium">
                      <button type="button" aria-pressed={selected?.id === row.id}
                        className="min-h-7 rounded px-1 text-left break-all">
                        {row.name}
                      </button>
                    </th>
                    <td className="px-1.5 text-right">{row.pid}</td>
                    <td className="px-1.5 text-right">{formatNetworkRate(row.upBps)}</td>
                    <td className="px-1.5 text-right">{formatNetworkRate(row.downBps)}</td>
                    {showCumulative && <td className="px-1.5 py-1 text-right"><Cumulative row={row} /></td>}
                    <td className="px-1.5 pr-4 text-right">{formatTcpConnections(row.tcpConnections)}</td>
                  </tr>
                ))}
                {rows.length === 0 && <tr><td colSpan={showCumulative ? 6 : 5} className={cn("px-4 py-4", mutedText)}>
                  {snapshot ? (unavailable ? "无法列出进程" : search.trim() ? "没有匹配的进程" : "当前没有可列出的进程")
                    : sampling ? "正在读取进程列表…" : "无进程样本"}
                </td></tr>}
              </tbody>
            </table>
          </div>
        </section>
        <aside aria-labelledby="network-detail-heading" className={cn("network-detail border-t bg-slate-50 px-3.5 py-3 dark:bg-[#151a24]", sectionBorder)}>
          <h2 id="network-detail-heading" className="break-all text-sm font-semibold">{selected ? selected.name : "未选中进程"}</h2>
          {selected && (
            <div className="mt-1.5 space-y-2">
              <p className={cn("text-xs tabular-nums", mutedText)}>PID {selected.pid} · 已建立 TCP {formatTcpConnections(selected.tcpConnections)}</p>
              {hint && <NoviceHint hint={hint} />}
              {showCumulative && <div className="rounded border border-slate-200 px-2 py-1.5 text-xs dark:border-slate-700">
                <p className={cn("mb-0.5 font-medium", mutedText)}>本次观察累计</p>
                <Cumulative row={selected} details />
              </div>}
              <NetworkChart key={selected.id} title="选中进程最近 60 秒速率" points={selected.trend} testId="network-app-trend" empty="无进程速率样本"
                paused={!sampling} />
              {sampling && (
                <>
                  <div className="flex flex-wrap gap-1.5">
                    {([["name", "复制名称"], ["pid", "复制 PID"], ["summary", "复制本行摘要"]] as const).map(([field, label]) => (
                      <button type="button" key={field} data-testid={"network-copy-" + field} disabled={network.actionBusy}
                        className={cn(secondaryButton, "min-h-8 px-2 text-xs")} onClick={() => void network.action(field)}>
                        <Copy aria-hidden="true" className="size-3" />{label}
                      </button>
                    ))}
                    {network.folder?.canOpen && (
                      <button type="button" data-testid="network-open-folder" disabled={network.actionBusy}
                        className={cn(secondaryButton, "min-h-8 px-2 text-xs")} onClick={() => void network.action()}>
                        <FolderOpen aria-hidden="true" className="size-3.5" />打开程序所在文件夹
                      </button>
                    )}
                  </div>
                  {(!network.folder || network.folder.message) && <p data-testid="network-folder-status" className={cn("text-xs", mutedText)}>
                    {network.folder?.message ?? "正在核实程序所在文件夹…"}
                  </p>}
                  <div role="status" data-testid="network-action-status" className="break-words text-xs">{network.actionStatus}</div>
                </>
              )}
            </div>
          )}
        </aside>
      </div>
      <ConfirmDialog open={confirmView !== null && canElevate && snapshot?.viewId === confirmView}
        title="启用进程速率采集？" confirmLabel="继续并请求管理员确认" tone="warning" defaultFocusCancel
        onCancel={() => setConfirmView(null)} onConfirm={() => { setConfirmView(null); void network.enableRates(); }}>
        <p>仅受保护的安装位置支持此功能。可用时 Windows 会请求管理员确认；只采集进程速率，不更改网络设置。</p>
        <p className="mt-2">暂停或离开此页会停止采集。</p>
      </ConfirmDialog>
    </div>
  );
}
