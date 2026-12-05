import { useEffect, useRef, useState } from "react";
import { hostErrorMessage } from "./bridge";
import type { DesktopBridge, Ticket } from "./bridge";
import type { NetworkCopyField, NetworkSnapshot } from "./network-protocol";

type Run = {
  viewId: string;
  retired: boolean;
  timer: number | undefined;
  waiting: Ticket<NetworkSnapshot> | null;
  revision: number;
  adapter: Ticket<NetworkSnapshot> | null;
  elevation: Ticket<unknown> | null;
};

export function useDesktopNetwork(bridge: DesktopBridge) {
  const [sampling, setSampling] = useState(true);
  const [snapshot, setSnapshot] = useState<NetworkSnapshot | null>(null);
  const [error, setError] = useState("");
  const [selection, setSelection] = useState<string | null>(null);
  const [inspectionRevision, setInspectionRevision] = useState(0);
  const [folder, setFolder] = useState<{ id: string; canOpen: boolean; message: string } | null>(null);
  const [actionStatus, setActionStatus] = useState("");
  const [actionBusy, setActionBusy] = useState(false);
  const [adapterBusy, setAdapterBusy] = useState(false);
  const [adapterStatus, setAdapterStatus] = useState("");
  const [elevationBusy, setElevationBusy] = useState(false);
  const [elevationStatus, setElevationStatus] = useState("");
  const [elevationReason, setElevationReason] = useState<"untrustedLocation" | null>(null);
  const selectionRef = useRef<string | null>(null);
  const actionRef = useRef<Ticket<unknown> | null>(null);
  const runRef = useRef<Run | null>(null);
  const snapshotRef = useRef<NetworkSnapshot | null>(null);

  const selected = snapshot?.rows.find((row) => row.id === selection) ?? null;
  const selectedId = selected?.id;
  const activeViewId = sampling && snapshot ? snapshot.viewId : undefined;
  const folderState = folder?.id === selectedId ? folder : null;

  function clearAction() {
    const abandoned = actionRef.current;
    actionRef.current = null;
    abandoned?.abandon();
    setActionStatus("");
    setActionBusy(false);
  }

  function select(id: string | null) {
    if (id === null && selectionRef.current === null) return;
    selectionRef.current = id;
    if (id !== null) setInspectionRevision((value) => value + 1);
    clearAction();
    setFolder(null);
    setSelection(id);
  }

  function publish(next: NetworkSnapshot | null) {
    snapshotRef.current = next;
    setSnapshot(next);
    if (next?.mode !== "tcp") setElevationReason(null);
    const selectedNow = selectionRef.current;
    if (selectedNow && !next?.rows.some(row => row.id === selectedNow)) {
      selectionRef.current = null;
      setSelection(null);
      setFolder(null);
      clearAction();
    }
  }

  // Ref identity prevents a settled request from a former run from being applied.
  async function changeAdapter(adapterId: string | null) {
    const run = runRef.current;
    const current = snapshotRef.current;
    if (!run || !current || run.viewId !== current.viewId || run.adapter || run.elevation ||
      (adapterId !== null && !current.adapters?.some(adapter => adapter.id === adapterId)) ||
      (current.adapterId ?? null) === adapterId) return;
    run.revision++;
    const ticket = bridge.request("network.adapter", { viewId: run.viewId, adapterId });
    run.adapter = ticket;
    setAdapterBusy(true);
    setAdapterStatus("");
    try {
      const value = await ticket.result;
      if (runRef.current === run && run.adapter === ticket) publish(value);
    } catch (reason) {
      if (runRef.current === run && run.adapter === ticket) setAdapterStatus(hostErrorMessage(reason));
    } finally {
      if (runRef.current === run && run.adapter === ticket) {
        run.adapter = null;
        setAdapterBusy(false);
      }
    }
  }

  async function enableRates() {
    const run = runRef.current;
    const frame = snapshotRef.current;
    if (!run || run.adapter || run.elevation || frame?.viewId !== run.viewId || frame.canRequestElevation !== true || frame.mode !== "tcp") return;
    const preparation = bridge.request("network.prepareRates", { viewId: run.viewId });
    run.elevation = preparation;
    setElevationBusy(true);
    setElevationStatus("");
    try {
      const { token } = await preparation.result;
      if (runRef.current !== run || run.elevation !== preparation) return;
      if (!token || snapshotRef.current?.mode !== "tcp" || snapshotRef.current.canRequestElevation !== true) {
        setElevationStatus("目前无法请求管理员确认，保留当前采样视图。");
        return;
      }
      const handoff = bridge.request("network.enableRates", { viewId: run.viewId, token }, { timeoutMs: 120_000 });
      run.elevation = handoff;
      const result = await handoff.result;
      if (runRef.current === run && run.elevation === handoff) {
        setElevationReason(snapshotRef.current?.mode === "tcp" ? result.reason ?? null : null);
        setElevationStatus(result.message || (result.state === "started" ? "采集请求已启动，等待采样。" :
          result.state === "cancelled" ? "已取消，继续使用 TCP 连接视图。" : "无法启用进程速率，继续使用 TCP 连接视图。"));
      }
    } catch (reason) {
      if (runRef.current === run) setElevationStatus(hostErrorMessage(reason));
    } finally {
      if (runRef.current === run) {
        run.elevation = null;
        setElevationBusy(false);
      }
    }
  }

  useEffect(() => {
    if (!sampling) return;
    const run: Run = {
      viewId: window.crypto.randomUUID().replaceAll("-", ""),
      retired: false, timer: undefined, waiting: null, revision: 0, adapter: null, elevation: null,
    };
    runRef.current = run;

    function retire() {
      if (run.retired) return;
      run.retired = true;
      if (runRef.current === run) runRef.current = null;
      if (run.timer !== undefined) window.clearTimeout(run.timer);
      run.waiting?.abandon();
      run.adapter?.abandon();
      run.elevation?.abandon();
      const pendingAction = actionRef.current;
      actionRef.current = null;
      pendingAction?.abandon();
      void bridge.request("network.stop", { viewId: run.viewId }).result.catch(() => {});
    }

    async function read(start: boolean) {
      const op = start ? "network.start" : "network.sample";
      const revision = run.revision;
      const adapterChanging = run.adapter !== null;
      run.waiting = bridge.request(op, { viewId: run.viewId });
      try {
        const next = await run.waiting.result;
        if (run.retired) return;
        if (revision === run.revision && !adapterChanging && !run.adapter) publish(next);
        run.timer = window.setTimeout(() => void read(false), 1000);
      } catch (reason) {
        if (run.retired) return;
        if (revision !== run.revision || adapterChanging || run.adapter) {
          run.timer = window.setTimeout(() => void read(false), 1000);
          return;
        }
        retire();
        publish(null);
        setAdapterBusy(false);
        setElevationBusy(false);
        setError(hostErrorMessage(reason));
        setSampling(false);
      } finally {
        run.waiting = null;
      }
    }

    void read(true);
    return retire;
  }, [bridge, sampling]);

  useEffect(() => {
    if (!activeViewId || !selectedId) return;
    let current = true;
    const inspection = bridge.request("network.inspect", { viewId: activeViewId, id: selectedId });
    void inspection.result.then((answer) => {
      if (current && selectionRef.current === selectedId && runRef.current?.viewId === activeViewId) setFolder(answer);
    }, (reason: unknown) => {
      if (current && selectionRef.current === selectedId && runRef.current?.viewId === activeViewId)
        setFolder({ id: selectedId, canOpen: false, message: hostErrorMessage(reason) });
    });
    return () => { current = false; inspection.abandon(); };
  }, [bridge, activeViewId, selectedId, inspectionRevision]);

  async function action(field?: NetworkCopyField) {
    if (!activeViewId || !selectedId || actionRef.current || (!field && !folderState?.canOpen)) return;
    const args = { viewId: activeViewId, id: selectedId };
    const ticket = field ? bridge.request("network.copy", { ...args, field }) : bridge.request("network.openFolder", args);
    actionRef.current = ticket;
    setActionBusy(true);
    setActionStatus("");
    const stillSelected = () => actionRef.current === ticket && runRef.current?.viewId === activeViewId
      && selectionRef.current === selectedId;
    try {
      const answer = await ticket.result;
      if (!stillSelected()) return;
      setActionStatus(answer.message);
      if ("opened" in answer && !answer.opened) setFolder({ id: selectedId, canOpen: false, message: "" });
    } catch (reason) {
      if (!stillSelected()) return;
      setActionStatus(hostErrorMessage(reason));
      if (!field) setFolder({ id: selectedId, canOpen: false, message: "" });
    } finally {
      if (stillSelected()) {
        actionRef.current = null;
        setActionBusy(false);
      }
    }
  }

  function toggle() {
    clearAction();
    setAdapterBusy(false);
    setAdapterStatus("");
    setElevationBusy(false);
    setElevationStatus("");
    setElevationReason(null);
    if (!sampling) { select(null); publish(null); setError(""); }
    setSampling(!sampling);
  }

  return {
    snapshot, sampling, error, selected, select, toggle, folder: folderState, action, actionBusy, actionStatus,
    changeAdapter, adapterBusy, adapterStatus, enableRates, elevationBusy, elevationStatus, elevationReason,
  };
}
