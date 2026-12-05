import { useCallback, useEffect, useLayoutEffect, useRef, useState, useSyncExternalStore } from "react";
import { Activity, FileClock, HardDrive, House, PackageX, Power, Settings, Sparkles, X } from "lucide-react";
import { LiquidGlass } from "@/components/ui/liquid-glass";
import { cn } from "@/lib/utils";
import { hostErrorMessage } from "./desktop/bridge";
import type { DesktopBridge, DesktopView } from "./desktop/bridge";
import { DesktopDiskPage, type DiskPrefill } from "./desktop/DesktopDiskPage";
import { DesktopHomePage, type HomeTarget } from "./desktop/DesktopHomePage";
import { DesktopUninstallPage } from "./desktop/DesktopUninstallPage";

import { DesktopTempPage } from "./desktop/DesktopTempPage";
import { DesktopStartupPage } from "./desktop/DesktopStartupPage";
import { DesktopNetworkPage } from "./desktop/DesktopNetworkPage";
import { DesktopAiSettingsPage } from "./desktop/DesktopAiSettingsPage";
import { DesktopOptimizerPage } from "./desktop/DesktopOptimizerPage";
import { isDarkTheme, isDesktopTheme, type DesktopTheme } from "./desktop/theme";
import { DEFAULT_SIZE_UNIT, isSizeUnit, SIZE_UNIT_LABELS, type SizeUnit } from "./desktop/disk-values";
import { DiskUnitContext } from "./desktop/disk-units";

const systemAppearance = "(prefers-color-scheme: dark)";
const readSystemDark = () => window.matchMedia(systemAppearance).matches;
function subscribeToSystemAppearance(onChange: () => void) {
  const query = window.matchMedia(systemAppearance);
  query.addEventListener("change", onChange);
  return () => query.removeEventListener("change", onChange);
}

const NAV_ITEMS = [
  { id: "home", label: "首页", icon: House },
  { id: "disk", label: "磁盘占用", icon: HardDrive },
  { id: "temp", label: "深度清理", icon: FileClock },
  { id: "startup", label: "开机启动", icon: Power },
  { id: "uninstall", label: "软件卸载", icon: PackageX },
  { id: "network", label: "网络占用", icon: Activity },
  { id: "optimizer", label: "AI 优化", icon: Sparkles },
] as const;

export default function DesktopApp({ bridge }: { bridge: DesktopBridge | null }) {
  const [theme, setTheme] = useState<DesktopTheme>("system");
  const [sizeUnit, setSizeUnit] = useState<SizeUnit>(DEFAULT_SIZE_UNIT);
  const themeRevision = useRef(0);
  const sizeRevision = useRef(0);
  const writingSizeUnit = useRef(false);
  const [sizeUnitPending, setSizeUnitPending] = useState(false);
  const systemDark = useSyncExternalStore(subscribeToSystemAppearance, readSystemDark);
  const dark = isDarkTheme(theme, systemDark);
  const [page, setPage] = useState<DesktopView>("home");
  const [opening, setOpening] = useState<DesktopView | null>(null);
  const [settingsFrom, setSettingsFrom] = useState<DesktopView>("home");
  const [optimizerDraft, setOptimizerDraft] = useState("");
  const [diskVisited, setDiskVisited] = useState(false);
  const [diskPrefill, setDiskPrefill] = useState<DiskPrefill | null>(null);
  const [startupEnabledOnly, setStartupEnabledOnly] = useState(false);
  const changingView = useRef(false);
  const uncertainView = useRef(false);
  const [toast, setToast] = useState<{ text: string; error: boolean } | null>(null);
  const notify = useCallback((text: string, error = false) => setToast({ text, error }), []);

  useLayoutEffect(() => {
    document.documentElement.classList.toggle("dark", dark);
  }, [dark]);

  useEffect(() => {
    if (!bridge) return;
    const revision = themeRevision.current;
    const unitsRevision = sizeRevision.current;
    const ticket = bridge.request("desktop.prefs.get", {}, { timeoutMs: 3_000 });
    let active = true;
    void ticket.result.then(saved => {
      if (!active) return;
      if (themeRevision.current === revision) setTheme(saved.theme);
      if (sizeRevision.current === unitsRevision) setSizeUnit(saved.sizeUnit ?? DEFAULT_SIZE_UNIT);
    }).catch(() => { /* Optional presentation state must not block the workspace. */ });
    return () => { active = false; ticket.abandon(); };
  }, [bridge]);

  function changeTheme(next: string) {
    if (!isDesktopTheme(next)) return;
    const revision = ++themeRevision.current;
    setTheme(next);
    if (bridge) void bridge.request("desktop.prefs.set", { theme: next }, { timeoutMs: 3_000 }).result.catch(error => {
      if (themeRevision.current === revision) notify(hostErrorMessage(error), true);
    });
  }

  async function changeSizeUnit(next: string) {
    if (!bridge || !isSizeUnit(next) || sizeUnit === next || writingSizeUnit.current) return;
    writingSizeUnit.current = true;
    ++sizeRevision.current;
    setSizeUnitPending(true);
    try {
      const saved = await bridge.request("desktop.prefs.set", { sizeUnit: next }, { timeoutMs: 3_000 }).result;
      if (saved.sizeUnit === next) setSizeUnit(next);
    } catch (error) {
      notify(hostErrorMessage(error), true);
    } finally {
      writingSizeUnit.current = false;
      setSizeUnitPending(false);
    }
  }
  useEffect(() => {
    if (!toast) return;
    const timer = window.setTimeout(() => setToast(null), toast.error ? 9000 : 4500);
    return () => window.clearTimeout(timer);
  }, [toast]);

  async function navigate(next: DesktopView, context?: { disk?: DiskPrefill; startupEnabledOnly?: boolean }) {
    if (!bridge || changingView.current || (next === page && !uncertainView.current)) return;
    changingView.current = true;
    setOpening(next);
    try {
      // The host revokes outstanding approvals and stops background sampling before acknowledging.
      await bridge.request("desktop.view", { page: next }).result;
      uncertainView.current = false;
      if (next === "settings" && page !== "settings") setSettingsFrom(page);
      if (next === "disk") {
        setDiskVisited(true);
        setDiskPrefill(context?.disk ?? null);
      }
      if (next === "startup") setStartupEnabledOnly(context?.startupEnabledOnly === true);
      setPage(next);
    } catch (error) {
      uncertainView.current = true;
      notify(hostErrorMessage(error), true);
    } finally {
      changingView.current = false;
      setOpening(null);
    }
  }

  function openFromHome(target: HomeTarget) {
    if (target.page === "disk") {
      void navigate("disk", target.root ? { disk: { path: target.root, source: "home" } } : undefined);
    } else if (target.page === "startup") {
      void navigate("startup", { startupEnabledOnly: target.enabledOnly });
    } else void navigate(target.page);
  }

  return (
    <div className="relative flex h-full flex-col bg-[#f3f5f8] text-[#141923] dark:bg-[#12161e] dark:text-slate-100">
      <header className="desktop-header flex min-h-10 shrink-0 select-none items-center justify-between gap-3 border-b border-[#dce2ea] px-3.5 dark:border-[#242d3c]">
        <div className="flex items-center gap-2.5">
          <LiquidGlass
            radius={7} scale={16} aberration={3} bevelDepth={6} frost={0.25} tint={0.28}
            className="flex size-6 items-center justify-center border border-[#0f62fe]/35 bg-[#0f62fe]/15 text-[#0f62fe] dark:border-blue-400/40 dark:text-blue-300"
          >
            <HardDrive aria-hidden="true" className="size-3.5" />
          </LiquidGlass>
          <span className="text-xs font-semibold tracking-tight">FolderLens</span>
        </div>
        <div className="flex items-center gap-2">
          <button
            type="button" data-testid="nav-settings"
            onClick={() => void navigate("settings")}
            disabled={!bridge || opening !== null}
            aria-label="设置"
            aria-current={page === "settings" ? "page" : undefined}
            aria-busy={opening === "settings" || undefined}
            className={cn(
              "inline-flex min-h-7 items-center gap-1.5 rounded-md border px-2.5 text-xs font-medium disabled:opacity-55",
              page === "settings"
                ? "border-blue-300 bg-blue-50 text-[#0f62fe] dark:border-blue-800 dark:bg-blue-950/60 dark:text-blue-300"
                : "border-[#cbd5e1] bg-white text-[#1e293b] hover:bg-slate-100 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-100 dark:hover:bg-slate-700",
            )}
          >
            <Settings aria-hidden="true" className="size-3.5" />
            设置
          </button>
          <select
            data-testid="theme-toggle" aria-label="外观" value={theme}
            onChange={event => changeTheme(event.currentTarget.value)}
            className="min-h-7 rounded-md border border-[#cbd5e1] bg-white px-2 text-xs font-medium text-[#1e293b] hover:bg-slate-100 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-100 dark:hover:bg-slate-700"
          >
            <option value="system">跟随系统</option>
            <option value="light">浅色</option>
            <option value="dark">深色</option>
          </select>
        </div>
      </header>

      <div className="desktop-body flex min-h-0 flex-1 flex-col">
        <nav aria-label="FolderLens 主导航" className="desktop-nav shrink-0 items-center gap-1 overflow-x-auto border-b border-[#dce2ea] bg-[#eef2f7] p-2 dark:border-[#242d3c] dark:bg-[#151a24]">
          {NAV_ITEMS.map(({ id, label, icon: Icon }) => {
            const active = id === page;
            return (
              <button
                key={id} type="button" data-testid={"nav-" + id}
                onClick={() => void navigate(id)}
                aria-current={active ? "page" : undefined}
                aria-busy={opening === id || undefined}
                disabled={(!bridge && id !== "home") || opening !== null}
                className={cn(
                  "relative flex min-h-9 shrink-0 items-center gap-2.5 rounded-lg px-3 py-2 text-left text-sm transition-colors disabled:opacity-55",
                  active
                    ? "bg-white font-semibold text-[#0f62fe] shadow-xs dark:bg-[#1e2636] dark:text-blue-400"
                    : "font-medium text-[#334155] hover:bg-white/70 dark:text-slate-300 dark:hover:bg-slate-800/70 dark:hover:text-white",
                )}
              >
                {active && <span aria-hidden="true" className="desktop-nav-indicator absolute top-2 bottom-2 left-0.5 w-[3px] rounded-full bg-[#0f62fe] dark:bg-blue-400" />}
                <Icon aria-hidden="true" className="size-4 shrink-0" />
                {label}
              </button>
            );
          })}
        </nav>

        <DiskUnitContext.Provider value={sizeUnit}>
        <main aria-label={page === "settings" ? "设置" : NAV_ITEMS.find((item) => item.id === page)?.label} aria-busy={opening !== null} inert={opening !== null} className="desktop-surface flex min-h-0 min-w-0 flex-1 flex-col">
          {page === "home" && <DesktopHomePage bridge={bridge} onOpen={openFromHome} />}
          {diskVisited && (
            <div className={cn("min-h-0 min-w-0 flex-1 flex-col", page === "disk" ? "flex" : "hidden")}>
              <DesktopDiskPage bridge={bridge} onNotify={notify} active={page === "disk"} prefill={diskPrefill} />
            </div>
          )}
          {page === "temp" && bridge && <DesktopTempPage bridge={bridge}
            onSettings={() => void navigate("settings")}
            onViewPath={path => { void navigate("disk", { disk: { path, source: "home" } }); }} />}
          {page === "startup" && bridge && <DesktopStartupPage bridge={bridge} initialEnabledOnly={startupEnabledOnly} />}
          {page === "network" && bridge && <DesktopNetworkPage bridge={bridge} />}
          {page === "uninstall" && bridge && <DesktopUninstallPage bridge={bridge}
            onLocation={path => navigate("disk", { disk: { path, source: "uninstall" } })} />}
          {page === "optimizer" && bridge && (
            <DesktopOptimizerPage bridge={bridge} draft={optimizerDraft} onDraft={setOptimizerDraft} openSettings={() => void navigate("settings")} openTool={tool => void navigate(tool)} />
          )}
          {page === "settings" && bridge && (
            <DesktopAiSettingsPage bridge={bridge} fromOptimizer={settingsFrom === "optimizer"} openOptimizer={() => void navigate("optimizer")}
              displaySettings={
                <div className="flex flex-wrap items-center gap-x-5 gap-y-2 text-sm">
                  <label className="flex min-w-0 flex-wrap items-center gap-x-3 gap-y-1">
                    <span className="font-medium">应用外观</span>
                    <select data-testid="settings-appearance" value={theme}
                      className="min-h-8 max-w-full rounded-md border border-[#cbd5e1] bg-white px-2 text-xs dark:border-slate-600 dark:bg-slate-900"
                      onChange={event => changeTheme(event.currentTarget.value)}>
                      <option value="system">跟随系统</option>
                      <option value="light">浅色</option>
                      <option value="dark">深色</option>
                    </select>
                  </label>
                  <label className="flex min-w-0 flex-wrap items-center gap-x-3 gap-y-1">
                    <span className="font-medium">容量显示单位</span>
                    <select data-testid="size-unit-select" value={sizeUnit} disabled={sizeUnitPending}
                      className="min-h-8 max-w-full rounded-md border border-[#cbd5e1] bg-white px-2 text-xs dark:border-slate-600 dark:bg-slate-900"
                      onChange={event => void changeSizeUnit(event.currentTarget.value)}>
                      <option value="binary">{SIZE_UNIT_LABELS.binary}</option>
                      <option value="decimal">{SIZE_UNIT_LABELS.decimal}</option>
                    </select>
                  </label>
                </div>
              } />
          )}
        </main>
        </DiskUnitContext.Provider>
      </div>

      {toast && (
        <div role={toast.error ? "alert" : "status"} className="absolute bottom-3 left-3 z-40 max-w-[calc(100%-1.5rem)]">
          <LiquidGlass
            radius={12} scale={22} aberration={4} bevelDepth={10} frost={0.6} tint={dark ? 0.14 : 0.72}
            className="max-w-md border border-slate-300/80 shadow-lg dark:border-slate-600/80"
            contentClassName="flex items-start gap-2.5 bg-white/75 px-3.5 py-2.5 text-xs text-[#141923] dark:bg-slate-900/80 dark:text-slate-100"
          >
            <span className="break-all leading-relaxed">{toast.text}</span>
            <button type="button" aria-label="关闭提示" onClick={() => setToast(null)} className="shrink-0 rounded p-0.5 text-slate-600 hover:bg-slate-200/70 dark:text-slate-300 dark:hover:bg-slate-700">
              <X aria-hidden="true" className="size-3.5" />
            </button>
          </LiquidGlass>
        </div>
      )}
    </div>
  );
}
