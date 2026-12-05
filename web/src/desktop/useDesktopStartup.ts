import { useCallback, useEffect, useRef, useState } from "react";
import { hostErrorMessage } from "./bridge";
import type { DesktopBridge, Ticket } from "./bridge";
import type {
  StartupConfirmation, StartupInventory, StartupRow, StartupStatus, StartupSubmission,
} from "./startup-protocol";
import { startupManagementKind, startupTool } from "./startup-protocol";

type Phase = "loading" | "idle" | "selecting" | "preparing" | "confirming" | "readingBack" | "settings";
type Feedback = {
  state: StartupSubmission["state"] | "error" | "settings";
  message: string;
  observed?: StartupStatus;
};
type View = {
  inventory: StartupInventory | null;
  row: StartupRow | null;
  phase: Phase;
  confirmation: StartupConfirmation | null;
  feedback: Feedback | null;
};

const initial: View = { inventory: null, row: null, phase: "loading", confirmation: null, feedback: null };

export function useDesktopStartup(bridge: DesktopBridge) {
  const [view, setView] = useState<View>(initial);
  const current = useRef(view);
  const sequence = useRef(0);
  const ticket = useRef<{ abandon: () => void } | null>(null);

  const show = useCallback((next: View) => {
    current.current = next; // Lock duplicate clicks synchronously, before React commits.
    setView(next);
  }, []);

  const supersede = useCallback(() => {
    const stamp = ++sequence.current;
    ticket.current?.abandon();
    ticket.current = null;
    return stamp;
  }, []);

  const waitFor = useCallback(async <T,>(stamp: number, next: Ticket<T>) => {
    ticket.current = next;
    try { return await next.result; }
    finally { if (sequence.current === stamp) ticket.current = null; }
  }, []);

  const refresh = useCallback(async () => {
    const stamp = supersede();
    show(initial);
    try {
      const inventory = await waitFor(stamp, bridge.request("startup.list", {}));
      if (sequence.current === stamp) show({ ...initial, phase: "idle", inventory });
    } catch (error) {
      if (sequence.current === stamp) show({
        ...initial, phase: "idle", feedback: { state: "error", message: hostErrorMessage(error) },
      });
    }
  }, [bridge, show, supersede, waitFor]);

  useEffect(() => {
    void refresh();
    return () => {
      supersede();
      // This also works if the host already switched away and revoked the view.
      void bridge.request("startup.clear", {}).result.catch(() => {});
    };
  }, [bridge, refresh, supersede]);

  async function select(row: StartupRow, cancelling = false) {
    const previous = current.current;
    if (previous.phase === "loading" || previous.phase === "readingBack" || previous.phase === "settings") return;
    if (!cancelling && previous.row?.id === row.id && previous.phase === "idle") return;

    const stamp = supersede();
    show({ ...previous, row: cancelling ? row : null, phase: "selecting", feedback: null, confirmation: null });
    try {
      const selection = await waitFor(stamp, bridge.request("startup.select", { id: row.id }));
      if (sequence.current !== stamp) return;
      show({
        ...current.current,
        row: selection.selected ? row : null,
        phase: "idle",
        feedback: selection.selected ? null : { state: "stale", message: "启动项选择已变化，请刷新列表。" },
      });
    } catch (error) {
      if (sequence.current === stamp) show({
        ...current.current, row: null, phase: "idle", feedback: { state: "error", message: hostErrorMessage(error) },
      });
    }
  }

  async function prepare() {
    const snapshot = current.current;
    const row = snapshot.row;
    if (snapshot.phase !== "idle" || !row?.canChange || row.status === "unknown") return;

    const stamp = supersede();
    show({ ...snapshot, phase: "preparing", feedback: null });
    try {
      const prepared = await waitFor(stamp, bridge.request("startup.prepare", { id: row.id }));
      if (sequence.current !== stamp) return;
      if (prepared.state === "ready") {
        const auth = prepared.confirmation;
        if (auth.name !== row.name || auth.source !== row.source || auth.before !== row.status || auth.impact !== row.impact) {
          throw new Error("待确认的启动项与列表不一致，请刷新列表。");
        }
        show({ ...snapshot, phase: "confirming", confirmation: auth, feedback: null });
      } else {
        show({ ...snapshot, phase: "idle", feedback: { state: prepared.state, message: prepared.message } });
      }
    } catch (error) {
      if (sequence.current === stamp) show({
        ...snapshot, phase: "idle", feedback: { state: "error", message: hostErrorMessage(error) },
      });
    }
  }

  function cancel() {
    const state = current.current;
    if (state.phase === "confirming" && state.row) void select(state.row, true);
  }

  async function submit() {
    const snapshot = current.current;
    const { row, confirmation } = snapshot;
    if (snapshot.phase !== "confirming" || !row || !confirmation) return;

    const stamp = supersede();
    show({ ...snapshot, phase: "readingBack", confirmation: null, feedback: null });
    try {
      const receipt = await waitFor(stamp, bridge.request("startup.submit", { id: row.id, token: confirmation.token }));
      if (sequence.current !== stamp) return;
      const selected = receipt.inventory?.rows.find((entry) => entry.id === receipt.selectedId) ?? null;
      if (receipt.state === "verified" && (receipt.observed !== confirmation.after ||
        selected?.name !== confirmation.name || selected?.source !== confirmation.source ||
        selected.modern?.kind !== row.modern?.kind || selected.modern?.location !== row.modern?.location ||
        selected.modern?.programPath !== row.modern?.programPath || selected.modern?.publisher !== row.modern?.publisher)) {
        throw new Error("读回结果与确认项不一致。");
      }
      show({
        ...initial, phase: "idle", inventory: receipt.inventory, row: selected,
        feedback: { state: receipt.state, message: receipt.message, observed: receipt.observed },
      });
    } catch {
      if (sequence.current === stamp) show({
        ...initial, phase: "idle",
        feedback: { state: "notVerified", message: "未收到可核对的读回结果，请刷新列表。", observed: "unknown" },
      });
      // A timeout is not evidence that the item stayed unchanged. Never auto-submit or auto-retry.
    }
  }

  async function settings() {
    const snapshot = current.current;
    const row = snapshot.row;
    if (snapshot.phase !== "idle" || !row || (row.canChange && !startupManagementKind(row))) return;

    const stamp = supersede();
    show({ ...snapshot, phase: "settings", feedback: null });
    try {
      const { opened } = await waitFor(stamp, bridge.request("startup.settings", { id: row.id }));
      if (sequence.current !== stamp) return;
      const tool = startupTool(row);
      const target = tool.startsWith("Windows") ? " " + tool : tool;
      show({
        ...snapshot, phase: "idle", feedback: opened
          ? { state: "settings", message: "已请求打开" + target + "。" }
          : { state: "error", message: "未能打开" + target + "。" },
      });
    } catch (error) {
      if (sequence.current === stamp) show({
        ...snapshot, phase: "idle", feedback: { state: "error", message: hostErrorMessage(error) },
      });
    }
  }

  function refreshWhenIdle() {
    if (["idle", "selecting", "preparing"].includes(current.current.phase)) void refresh();
  }

  return { view, refresh: refreshWhenIdle, select, prepare, cancel, submit, settings };
}
