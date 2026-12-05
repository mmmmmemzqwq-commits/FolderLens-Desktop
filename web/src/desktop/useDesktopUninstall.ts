import { useCallback, useLayoutEffect, useRef, useState } from "react";
import { hostErrorMessage } from "./bridge";
import type { AppAttempt, AppCheck, AppInspection, AppInventory, AppRecord, DesktopBridge } from "./bridge";
import { sortApplications, type AppSortKey, type SortDirection } from "./app-sort";

type Inventory = { kind: "loading" } | { kind: "ready"; data: AppInventory } | { kind: "error"; message: string };
export type AppSourceFilter = "all" | "desktop" | "store";
type Selection = {
  row: AppRecord;
  phase: "inspecting" | "submitting" | "checking" | "settings" | "location" | "idle";
  inspection: AppInspection | null;
  confirming: boolean;
  attempt: AppAttempt | null;
  check: Omit<AppCheck, "id"> | null;
  error: string | null;
};

function matches(row: AppRecord, filter: string, source: AppSourceFilter) {
  if (source !== "all" && (source === "store") !== (row.packageManaged === true)) return false;
  const needle = filter.trim().toLocaleLowerCase();
  return row.name.toLocaleLowerCase().includes(needle) || row.publisher.toLocaleLowerCase().includes(needle);
}

function confirmable(detail: Selection | null): detail is Selection & { inspection: AppInspection & { token: string } } {
  const inspection = detail?.inspection;
  return detail?.phase === "idle" && !!inspection?.token &&
    (detail.row.packageManaged ? inspection.state === "store" :
      !!inspection.path && (inspection.state === "vendor" || inspection.state === "windows"));
}

export function useDesktopUninstall(bridge: DesktopBridge, onLocation: (path: string) => Promise<void>) {
  const [inventory, setInventory] = useState<Inventory>({ kind: "loading" });
  const [filter, setFilter] = useState("");
  const [source, setSource] = useState<AppSourceFilter>("all");
  const [sort, setSort] = useState<{ key: AppSortKey; direction: SortDirection }>({ key: "name", direction: "ascending" });
  const [selection, setSelection] = useState<Selection | null>(null);
  const listGeneration = useRef(0);
  const selectionGeneration = useRef(0);
  const current = useRef<Selection | null>(null);
  const publish = useCallback((next: Selection | null) => {
    current.current = next;
    setSelection(next);
  }, []);

  const clear = useCallback(() => {
    ++selectionGeneration.current;
    publish(null);
    // Queue the invalidation ahead of the next operation, not behind any stale read.
    return bridge.request("apps.clear", {}).result;
  }, [bridge, publish]);

  const load = useCallback(async (clearFirst: boolean) => {
    const generation = ++listGeneration.current;
    setInventory({ kind: "loading" });
    try {
      const cleared = clearFirst ? clear() : null;
      const request = bridge.request("apps.list", {}).result;
      const [data] = await Promise.all([request, cleared]);
      if (listGeneration.current === generation) setInventory({ kind: "ready", data });
    } catch (error) {
      if (listGeneration.current === generation) setInventory({ kind: "error", message: hostErrorMessage(error) });
    }
  }, [bridge, clear]);

  useLayoutEffect(() => {
    void load(false);
    return () => {
      ++listGeneration.current;
      ++selectionGeneration.current;
      current.current = null;
      // Layout cleanup posts before the next open can request an inventory.
      void bridge.request("apps.clear", {}).result.catch(() => {});
    };
  }, [bridge, load]);

  function updateFilter(value: string) {
    setFilter(value);
    if (current.current && !matches(current.current.row, value, source)) void clear().catch(() => {});
  }

  function updateSource(value: AppSourceFilter) {
    setSource(value);
    if (current.current && !matches(current.current.row, filter, value)) void clear().catch(() => {});
  }

  async function inspect(row: AppRecord) {
    const before = current.current;
    if (before?.row.id === row.id && (before.phase !== "idle" || before.confirming)) return;
    const cleared = clear();
    const generation = selectionGeneration.current;
    const next: Selection = { row, phase: "inspecting", inspection: null, confirming: false, attempt: null, check: null, error: null };
    publish(next);
    try {
      const [inspection] = await Promise.all([bridge.request("apps.inspect", { id: row.id }).result, cleared]);
      if (selectionGeneration.current === generation) publish({ ...next, phase: "idle", inspection, attempt: inspection.attempt });
    } catch (error) {
      if (selectionGeneration.current === generation) publish({ ...next, phase: "idle", error: hostErrorMessage(error) });
    }
  }

  function askConfirmation() {
    const detail = current.current;
    if (confirmable(detail)) publish({ ...detail, confirming: true });
  }

  function cancelConfirmation() {
    const detail = current.current;
    if (detail?.confirming) publish({ ...detail, confirming: false });
  }

  async function submit() {
    const detail = current.current;
    if (!confirmable(detail) || !detail.confirming) return;
    const generation = selectionGeneration.current;
    const { row, inspection } = detail;
    const pending: Selection = {
      ...detail, phase: "submitting", confirming: false, attempt: null, check: null, error: null,
      inspection: { ...inspection, token: null },
    };
    // Consume the token and lock the action immediately, before React commits.
    publish(pending);
    let attempt: AppAttempt;
    try {
      attempt = await bridge.request("apps.submit", { id: row.id, token: inspection.token }).result;
    } catch {
      // A read-only check asks the host whether it has the original attempt; a lost reply is not proof either way.
      attempt = { state: "uncertain", message: row.packageManaged ?
        "未收到桌面宿主回执。可检查原应用包，请勿重复提交。" :
        "未收到桌面宿主回执。请查看是否有 Windows 确认窗口，不要重复提交。", canCheck: true };
    }
    if (selectionGeneration.current === generation) publish({ ...pending, phase: "idle", attempt });
  }

  async function checkOriginalRecord() {
    const detail = current.current;
    if (!detail?.attempt?.canCheck || detail.phase !== "idle" || detail.confirming) return;
    const generation = selectionGeneration.current;
    publish({ ...detail, phase: "checking", check: null, error: null });
    let check: Selection["check"];
    try {
      check = await bridge.request("apps.check", { id: detail.row.id }).result;
    } catch (error) {
      check = { state: "unknown", message: hostErrorMessage(error) };
    }
    if (selectionGeneration.current === generation) publish({ ...detail, check, error: null });
  }

  async function openSettings() {
    const detail = current.current;
    if (!detail || detail.phase !== "idle" || detail.confirming || confirmable(detail)) return;
    const generation = selectionGeneration.current;
    publish({ ...detail, phase: "settings", error: null });
    let error: string | null = null;
    try {
      if (!(await bridge.request("apps.settings", {}).result).opened) error = "未能打开 Windows 应用列表。";
    } catch (cause) {
      error = hostErrorMessage(cause);
    }
    if (selectionGeneration.current === generation) publish({ ...detail, error });
  }

  async function inspectLocation() {
    const detail = current.current;
    if (!detail?.check?.canInspectLocation || detail.phase !== "idle") return;
    const generation = selectionGeneration.current;
    publish({ ...detail, phase: "location", error: null });
    try {
      const { path } = await bridge.request("apps.location", { id: detail.row.id }).result;
      if (selectionGeneration.current !== generation) return;
      if (!path) {
        publish({ ...detail, check: { state: "removed", message: detail.check.message }, error: "原安装目录已变化或无法安全读取。" });
        return;
      }
      await onLocation(path);
      if (selectionGeneration.current === generation) publish(detail);
    } catch (error) {
      if (selectionGeneration.current === generation) publish({ ...detail, error: hostErrorMessage(error) });
    }
  }

  return {
    inventory, filter, source, selection, sort,
    rows: inventory.kind === "ready"
      ? sortApplications(inventory.data.rows.filter((row) => matches(row, filter, source)), sort.key, sort.direction) : [],
    canConfirm: confirmable(selection),
    changeSort: (key: AppSortKey) => setSort(state => ({
      key, direction: state.key === key && state.direction === "ascending" ? "descending" : "ascending",
    })),
    updateFilter, updateSource, refresh: () => void load(true), inspect, askConfirmation, cancelConfirmation, submit,
    checkOriginalRecord, openSettings, inspectLocation,
  };
}
