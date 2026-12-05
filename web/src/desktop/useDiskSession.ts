import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import { hostErrorMessage } from "./bridge";
import type {
  DesktopBridge, DiskAnalysis, DiskCategory, DiskCompare, DiskInfo, DiskPage, DiskRemember, DiskRow, DiskSnapshot, HostArgs,
} from "./bridge";
import { CancelledByHostError, RequestLane } from "./request-lane";
import type { BusyState } from "./request-lane";
import { rankDiskRows } from "./disk-values";
import { useDiskFileActions } from "./useDiskFileActions";

type PageOperation = "disk.scan" | "disk.root" | "disk.up" | "disk.enter" | "disk.refresh" | "disk.locate" | "disk.locateTop";
type ActionFeedback = {
  message: string;
  tone: "success" | "info" | "error";
  retry?: { label: string; run: () => void };
};

const pageActions = {
  "disk.scan": { label: "正在扫描", retryLabel: "重新扫描此位置" },
  "disk.root": { label: "正在读取总览", retryLabel: "重试返回总览" },
  "disk.up": { label: "正在读取上一级", retryLabel: "重试打开上一级" },
  "disk.enter": { label: "正在读取目录", retryLabel: "重试进入文件夹" },
  "disk.locate": { label: "正在定位文件", retryLabel: "重试查看所在位置" },
  "disk.locateTop": { label: "正在定位文件", retryLabel: "重试查看所在位置" },
  "disk.refresh": { label: "正在刷新当前目录", retryLabel: "重试刷新当前目录" },
} as const;

type Baseline = NonNullable<DiskRemember["baseline"]>;
type Replace = { message: string; scanId: string; baseline: Baseline | null };
type SnapshotApproval = { scanId: string; snapshot: DiskSnapshot; token: string };
type View = "ranking" | "compare" | "top" | "types";
const snapshotPathKey = (path: string) => path.replace(/[\\/]+$/, "").toLowerCase();

export function useDiskSession(bridge: DesktopBridge | null, active: boolean) {
  const [info, setInfo] = useState<DiskInfo | null>(null);
  const [infoError, setInfoError] = useState<string | null>(null);
  const [infoTry, setInfoTry] = useState(0);
  const [busy, setBusy] = useState<BusyState | null>(null);
  const lane = useMemo(() => bridge ? new RequestLane(bridge, setBusy) : null, [bridge]);
  useEffect(() => () => lane?.dispose(), [lane]);

  useEffect(() => {
    if (!bridge || !active) {
      setInfo(null);
      setInfoError(null);
      return;
    }
    const ticket = bridge.request("disk.info", {});
    let live = true;
    void ticket.result.then(
      (value) => { if (live) setInfo(value); },
      (error: unknown) => { if (live) setInfoError(hostErrorMessage(error)); },
    );
    return () => {
      live = false;
      ticket.abandon();
    };
  }, [bridge, active, infoTry]);

  const [manualPath, setManualPath] = useState("");
  const [page, setPage] = useState<DiskPage | null>(null);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [view, setView] = useState<View>("ranking");
  const [analysis, setAnalysis] = useState<DiskAnalysis | null>(null);
  const [analysisCategory, setAnalysisCategory] = useState<DiskCategory | null>(null);
  const [comparison, setComparison] = useState<DiskCompare | null>(null);
  const [snapshots, setSnapshots] = useState<DiskSnapshot[] | null>(null);
  const [snapshotId, setSnapshotId] = useState<string | null>(null);
  const [snapshotDelete, setSnapshotDelete] = useState<SnapshotApproval | null>(null);
  const snapshotDeleteRef = useRef<SnapshotApproval | null>(null);
  const activePage = useRef({ active, scanId: page?.scanId, rootPath: page?.rootPath });
  const [baseline, setBaseline] = useState<Baseline | null>(null);
  const [replace, setReplace] = useState<Replace | null>(null);
  const replaceRef = useRef<Replace | null>(null);
  const [feedback, setFeedback] = useState<ActionFeedback | null>(null);
  const [retained, setRetained] = useState(false);
  const [fileResultVersion, setFileResultVersion] = useState(0);
  const rows = useMemo(() => rankDiskRows(page?.rows ?? []), [page]);
  const selected = rows.find((row) => row.id === selectedId) ?? null;
  const files = useDiskFileActions({ active, lane, page, report: setFeedback, publish: publishFileResult });

  useLayoutEffect(() => {
    activePage.current = { active, scanId: page?.scanId, rootPath: page?.rootPath };
    if (!active) cancelSnapshotDelete();
  }, [active, page?.scanId, page?.rootPath]);

  function isActivePage(scanId: string) {
    return activePage.current.active && activePage.current.scanId === scanId;
  }

  function hasApproval() {
    return files.hasApproval() || replaceRef.current !== null || snapshotDeleteRef.current !== null;
  }

  function cancelSnapshotDelete() {
    snapshotDeleteRef.current = null;
    setSnapshotDelete(null);
  }

  function cancelReplace() {
    replaceRef.current = null;
    setReplace(null);
  }

  function publishPage(data: DiskPage | null) {
    setPage(data);
    setSelectedId(data?.locatedId ?? null);
    setView("ranking");
    setComparison(null);
    setAnalysis(null);
    setAnalysisCategory(null);
    setSnapshots(null);
    setSnapshotId(null);
    cancelSnapshotDelete();
    cancelReplace();
  }

  function publishFileResult(data: DiskPage | null, root: string, result: ActionFeedback) {
    publishPage(data);
    setRetained(false);
    setFileResultVersion(version => version + 1);
    setFeedback(data ? result : {
      ...result,
      retry: { label: "重新扫描此位置", run: () => scan(root) },
    });
  }

  function requestPage<O extends PageOperation>(op: O, args: HostArgs<O>, path: string) {
    const action = pageActions[op];
    const pending = lane?.run(op, args, { label: action.label, path, cancellable: true, timeoutMs: 0 });
    if (!pending) return;
    files.invalidate();
    setFeedback(null);
    if (op === "disk.scan") {
      setRetained(page !== null);
      setSelectedId(null);
      setView("ranking");
      setComparison(null);
    }
    void pending.then(
      (data) => {
        publishPage(data);
        if (op === "disk.scan" || op === "disk.refresh") setRetained(false);
      },
      (error: unknown) => {
        setFeedback({
          message: op === "disk.scan" && error instanceof CancelledByHostError ? "扫描已取消，未生成完整排行。" : hostErrorMessage(error),
          tone: error instanceof CancelledByHostError ? "info" : "error",
          retry: { label: action.retryLabel, run: () => requestPage(op, args, path) },
        });
      },
    );
  }

  function scan(path: string) {
    const target = path.trim();
    if (!target || hasApproval()) return;
    setManualPath(target);
    requestPage("disk.scan", { path: target }, target);
  }

  function chooseFolder() {
    if (hasApproval()) return;
    const pending = lane?.run("dialog.chooseFolder", {}, { label: "正在选择文件夹", timeoutMs: 0 });
    if (!pending) return;
    setFeedback(null);
    void pending.then(
      ({ path }) => { if (path !== null) scan(path); },
      (error: unknown) => setFeedback({ message: hostErrorMessage(error), tone: "error", retry: { label: "重新选择文件夹", run: chooseFolder } }),
    );
  }

  function navigate(op: "disk.root" | "disk.up") {
    if (!page || hasApproval()) return;
    requestPage(op, { scanId: page.scanId }, op === "disk.root" ? page.rootPath : page.path);
  }

  function openRow(row: DiskRow) {
    if (!page || hasApproval() || !page.rows.includes(row)) return;
    if (row.kind === "folder" && row.canBrowse)
      requestPage("disk.enter", { scanId: page.scanId, id: row.id }, row.fullPath);
    else if (row.kind === "file" && row.canLocate)
      requestPage("disk.locate", { scanId: page.scanId, id: row.id }, row.fullPath);
  }

  function refresh() {
    if (!page || page.fromCache === undefined || hasApproval()) return;
    requestPage("disk.refresh", { scanId: page.scanId }, page.path);
  }

  function openTop(row: DiskAnalysis["topFiles"][number]) {
    if (!page || view !== "top" || !row.canLocate || hasApproval() ||
      analysis?.scanId !== page.scanId || !analysis.topFiles.includes(row)) return;
    requestPage("disk.locateTop", { scanId: page.scanId, id: row.id }, row.fullPath);
  }

  function showAnalysis(nextView: "top" | "types", category: DiskCategory | null = null) {
    if (!page || page.fromCache === undefined || hasApproval() || busy) return;
    const { scanId } = page;
    files.invalidate();
    setView(nextView);
    setAnalysisCategory(category);
    setFeedback(null);
    if (analysis?.scanId === scanId && analysis.category === category) return;
    setAnalysis(null);
    const pending = lane?.run("disk.analysis", category === null ? { scanId } : { scanId, category },
      { label: "正在读取分析" });
    if (!pending) return;
    void pending.then(data => {
      if (!isActivePage(scanId)) return;
      setAnalysis(data);
    }, (error: unknown) => {
      if (!isActivePage(scanId)) return;
      setFeedback({ message: hostErrorMessage(error), tone: "error", retry: { label: "重试读取分析", run: () => showAnalysis(nextView, category) } });
    });
  }

  function compareSnapshot(scanId: string, snapshot: DiskSnapshot) {
    const pending = lane?.run("disk.snapshots.compare", { scanId, snapshotId: snapshot.id }, { label: "正在读取对比" });
    if (!pending) return;
    setSnapshotId(snapshot.id);
    setComparison(null);
    setFeedback(null);
    void pending.then(data => {
      if (isActivePage(scanId)) setComparison(data);
    }, (error: unknown) => {
      if (!isActivePage(scanId)) return;
      setFeedback({ message: hostErrorMessage(error), tone: "error",
        retry: { label: "重试比较", run: () => compareSnapshot(scanId, snapshot) } });
    });
  }

  function loadSnapshots(scanId: string, preferred: string | null, initial: boolean) {
    const pending = lane?.run("disk.snapshots.list", { scanId }, { label: "正在读取快照" });
    if (!pending) return;
    void pending.then(({ snapshots: values }) => {
      if (!isActivePage(scanId)) return;
      const root = snapshotPathKey(activePage.current.rootPath ?? "");
      const ordered = values.filter(value => snapshotPathKey(value.path) === root)
        .sort((a, b) => Date.parse(b.savedAt) - Date.parse(a.savedAt));
      const chosen = ordered.find(value => value.id === preferred) ?? (initial && preferred === null ? ordered[0] : undefined);
      setSnapshots(ordered);
      setSnapshotId(chosen?.id ?? null);
      if (preferred && !chosen) setComparison(null);
      if (initial && chosen) compareSnapshot(scanId, chosen);
    }, (error: unknown) => {
      if (!isActivePage(scanId)) return;
      setSnapshots(null);
      setFeedback({ message: hostErrorMessage(error), tone: "error",
        retry: { label: "重试读取快照", run: () => loadSnapshots(scanId, preferred, initial) } });
    });
  }

  function selectSnapshot(id: string) {
    const record = snapshots?.find(snapshot => snapshot.id === id);
    if (!page || !record || view !== "compare" || hasApproval() || !active) return;
    compareSnapshot(page.scanId, record);
  }

  function saveSnapshot(scanId: string) {
    const pending = lane?.run("disk.snapshots.save", { scanId }, { label: "正在保存快照" });
    if (!pending) return;
    setFeedback(null);
    void pending.then(({ snapshot }) => {
      if (!isActivePage(scanId)) return;
      setBaseline(snapshot);
      setFeedback({ message: "已记住本次占用。", tone: "success" });
      loadSnapshots(scanId, snapshotId, false);
    }, (error: unknown) => {
      if (isActivePage(scanId)) setFeedback({ message: hostErrorMessage(error), tone: "error" });
    });
  }

  function prepareSnapshotDelete() {
    const selected = snapshots?.find(snapshot => snapshot.id === snapshotId);
    if (!page || !selected || selected.readOnly || view !== "compare" || hasApproval() || !active) return;
    const { scanId } = page;
    const pending = lane?.run("disk.snapshots.prepareDelete", { scanId, snapshotId: selected.id },
      { label: "正在核对快照" });
    if (!pending) return;
    setFeedback(null);
    void pending.then(({ snapshot, token }) => {
      if (!isActivePage(scanId)) return;
      if (snapshot.id !== selected.id || snapshot.path !== selected.path || snapshot.savedAt !== selected.savedAt || snapshot.readOnly) {
        setFeedback({ message: "快照已经变化，请重新选择。", tone: "error" });
        return;
      }
      const approval = { scanId, snapshot, token };
      snapshotDeleteRef.current = approval;
      setSnapshotDelete(approval);
    }, (error: unknown) => {
      if (isActivePage(scanId)) setFeedback({ message: hostErrorMessage(error), tone: "error" });
    });
  }

  function deleteSnapshot() {
    const approval = snapshotDeleteRef.current;
    cancelSnapshotDelete();
    if (!approval || !isActivePage(approval.scanId) || snapshotId !== approval.snapshot.id) return;
    const { scanId, snapshot, token } = approval;
    const pending = lane?.run("disk.snapshots.delete", { scanId, snapshotId: snapshot.id, token },
      { label: "正在删除快照" });
    if (!pending) return;
    void pending.then(() => {
      if (!isActivePage(scanId)) return;
      setComparison(null);
      setSnapshotId(null);
      setBaseline(previous => previous?.path === snapshot.path && previous.savedAt === snapshot.savedAt ? null : previous);
      setFeedback({ message: "已删除快照。", tone: "success" });
      loadSnapshots(scanId, null, false);
    }, (error: unknown) => {
      if (isActivePage(scanId)) setFeedback({ message: hostErrorMessage(error), tone: "error" });
    });
  }

  function compare() {
    if (!page || hasApproval() || busy) return;
    if (page.fromCache !== undefined) {
      files.invalidate();
      setView("compare");
      setComparison(null);
      setFeedback(null);
      loadSnapshots(page.scanId, snapshotId, true);
      return;
    }
    const pending = lane?.run("disk.compare", { scanId: page.scanId }, { label: "正在读取对比" });
    if (!pending) return;
    files.invalidate();
    setView("compare");
    setComparison(null);
    setFeedback(null);
    void pending.then(data => {
      setComparison(data);
      if (data.baseline !== undefined) setBaseline(data.baseline);
    }, (error: unknown) => setFeedback({
      message: hostErrorMessage(error), tone: "error", retry: { label: "重试比较", run: compare },
    }));
  }

  function saveBaseline(scanId: string, overwrite: boolean) {
    if (page?.scanId !== scanId || files.hasApproval() || (overwrite ? replaceRef.current?.scanId !== scanId : replaceRef.current !== null)) return;
    if (page.fromCache !== undefined && !overwrite) {
      if (!snapshotDeleteRef.current && active) saveSnapshot(scanId);
      return;
    }
    const pending = lane?.run("disk.remember", { scanId, replace: overwrite }, { label: "正在处理记录" });
    if (!pending) return;
    cancelReplace();
    setFeedback(null);
    void pending.then(
      (data) => {
        if (data.baseline !== undefined) setBaseline(data.baseline);
        if (data.state === "replaceRequired") {
          const target = { scanId, message: data.message, baseline: data.baseline ?? null };
          replaceRef.current = target;
          setReplace(target);
          return;
        }
        setComparison(null);
        setView("ranking");
        setFeedback({ message: data.message || "已记住本次占用。", tone: "success" });
      },
      (error: unknown) => setFeedback({ message: hostErrorMessage(error), tone: "error" }),
    );
  }

  function selectRow(id: string) {
    if (selectedId === id || !page?.rows.some(row => row.id === id)) return;
    files.invalidate();
    setSelectedId(id);
  }

  function clearSelection() {
    if (selectedId !== null) {
      files.invalidate();
      setSelectedId(null);
    }
  }

  return {
    info, infoError,
    retryInfo: () => { setInfo(null); setInfoError(null); setInfoTry((attempt) => attempt + 1); },
    busy, page, rows, selected, view, comparison, baseline, feedback, manualPath, replace, files, retained, fileResultVersion,
    analysis, analysisCategory, snapshots, snapshotId, snapshotDelete,
    setManualPath, selectRow, clearSelection, showRanking: () => setView("ranking"), scan, chooseFolder,
    navigate, openRow, refresh, openTop, showAnalysis, compare, saveBaseline, cancelReplace, selectSnapshot, prepareSnapshotDelete,
    deleteSnapshot, cancelSnapshotDelete, cancelRequest: () => { void lane?.cancel(); },
  };
}
