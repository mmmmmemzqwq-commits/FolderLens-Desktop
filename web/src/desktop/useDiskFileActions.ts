import { useCallback, useEffect, useLayoutEffect, useRef, useState } from "react";
import { hostErrorMessage, type DiskPage, type DiskRow, type HostArgs } from "./bridge";
import type { FileConfirmation } from "./files-protocol";
import type { RequestLane } from "./request-lane";

type Feedback = { message: string; tone: "success" | "info" | "error" };
type ApprovedTarget = FileConfirmation & {
  scanId: string; rootPath: string; currentPath: string; epoch: number;
};
type RowAction = "copy" | "cut" | "copyPath" | "recycle" | "open";
export type DiskFileAction = RowAction | "paste";
const actionLabel = {
  copy: "正在复制项目", cut: "正在剪切项目", copyPath: "正在复制路径", open: "正在打开资源管理器",
} as const;

export function canActOnRow(row: DiskRow) {
  return row.kind === "folder" ? row.canBrowse : row.canLocate;
}

export function useDiskFileActions({ active, lane, page, report, publish }: {
  active: boolean;
  lane: RequestLane | null;
  page: DiskPage | null;
  report: (feedback: Feedback | null) => void;
  publish: (page: DiskPage | null, root: string, feedback: Feedback) => void;
}) {
  // The menu is immediately usable. This is only the last host-reported
  // affordance; paste preparation and commit both verify the real clipboard.
  const [canPaste, setCanPaste] = useState(false);
  const [confirmation, setConfirmation] = useState<ApprovedTarget | null>(null);
  const approval = useRef<ApprovedTarget | null>(null);
  const epoch = useRef(0);
  const current = useRef({ active, scanId: page?.scanId });
  const scanId = page?.scanId;
  useLayoutEffect(() => { current.current = { active, scanId }; }, [active, scanId]);

  const takeApproval = useCallback(() => {
    const target = approval.current;
    if (target) {
      approval.current = null;
      setConfirmation(null);
    }
    return target;
  }, []);

  const cancelToken = useCallback((target: ApprovedTarget, explicit: boolean) => {
    const pending = lane?.run("files.cancel", { scanId: target.scanId, token: target.token }, {
      label: "正在取消文件操作", quiet: true,
    });
    if (!pending) return;
    void pending.then(
      data => {
        setCanPaste(data.canPaste);
        if (explicit) report({ message: data.message, tone: "info" });
      },
      (error: unknown) => { if (explicit) report({ message: hostErrorMessage(error), tone: "error" }); },
    );
  }, [lane, report]);

  const invalidate = useCallback(() => {
    epoch.current++;
    const target = takeApproval();
    if (target) cancelToken(target, false);
  }, [takeApproval, cancelToken]);
  useEffect(() => { if (!active) invalidate(); }, [active, invalidate]);

  function cancel() {
    const target = takeApproval();
    if (target) cancelToken(target, true);
  }

  function acceptSimple(pending: Promise<{ message: string; canPaste: boolean }> | null | undefined) {
    if (!pending) return;
    report(null);
    void pending.then(
      data => {
        setCanPaste(data.canPaste);
        report({ message: data.message, tone: "success" });
      },
      (error: unknown) => report({ message: hostErrorMessage(error), tone: "error" }),
    );
  }

  function open(target: "root" | "current" | "row", row?: DiskRow) {
    if (!active || !page || approval.current) return;
    const args: HostArgs<"files.open"> = target === "row"
      ? { scanId: page.scanId, target, id: row?.id ?? "" }
      : { scanId: page.scanId, target };
    if (target === "row" && (!row || !canActOnRow(row) || !page.rows.includes(row))) return;
    acceptSimple(lane?.run("files.open", args, { label: actionLabel.open }));
  }

  function prepare(action: "paste" | "recycle", row?: DiskRow) {
    if (!active || !page || approval.current || (action === "paste" && !canPaste)) return;
    const { scanId, rootPath, path: currentPath } = page;
    const pending = action === "recycle"
      ? row && canActOnRow(row) && page.rows.includes(row) && lane?.run("files.recycle", { scanId, id: row.id }, { label: "正在核对回收站目标" })
      : lane?.run("files.paste", { scanId }, { label: "正在核对粘贴目标" });
    if (!pending) return;
    report(null);
    const selectionEpoch = epoch.current;

    void pending.then(
      data => {
        const target = { ...data, scanId, rootPath, currentPath, epoch: selectionEpoch };
        setCanPaste(data.canPaste);
        const belongsToContext = current.current.active && current.current.scanId === scanId && epoch.current === selectionEpoch;
        const correctTarget = action === "recycle" ? data.sourcePath === row?.fullPath : data.destinationPath === currentPath;
        if (!belongsToContext || !correctTarget) {
          cancelToken(target, false);
          if (belongsToContext) report({ message: "文件操作目标与当前页面不一致，操作未提交。", tone: "error" });
          return;
        }
        approval.current = target;
        setConfirmation(target);
      },
      (error: unknown) => {
        if (action === "paste") setCanPaste(false);
        if (current.current.active && current.current.scanId === scanId && epoch.current === selectionEpoch)
          report({ message: hostErrorMessage(error), tone: "error" });
      },
    );
  }

  function run(action: DiskFileAction, row?: DiskRow) {
    if (action === "paste" || action === "recycle") { prepare(action, row); return; }
    if (action === "open") { open("row", row); return; }
    if (!active || !page || approval.current || !row || !canActOnRow(row) || !page.rows.includes(row)) return;
    acceptSimple(lane?.run(`files.${action}`, { scanId: page.scanId, id: row.id }, { label: actionLabel[action] }));
  }

  function submit() {
    // Invalidate synchronously: another click or key event must not reuse this token.
    const target = takeApproval();
    if (!target) return;
    if (!current.current.active || current.current.scanId !== target.scanId || epoch.current !== target.epoch) {
      cancelToken(target, false);
      return;
    }
    const pending = lane?.run("files.commit", { scanId: target.scanId, token: target.token }, {
      label: target.kind === "recycle" ? "正在移入回收站" : "正在粘贴", timeoutMs: 0,
    });
    if (!pending) { cancelToken(target, false); return; }
    report(null);
    const uncertain = (message: string) => {
      setCanPaste(false);
      publish(null, target.rootPath, { message: "未确认文件操作结果。" + message, tone: "error" });
    };
    void pending.then(data => {
      if (data.page && (data.page.rootPath !== target.rootPath || data.page.path !== target.currentPath)) {
        uncertain("返回的目录与本次操作不一致。");
        return;
      }
      setCanPaste(data.canPaste);
      publish(data.page, target.rootPath, { message: data.message, tone: data.state === "done" ? "success" : "error" });
    }, (error: unknown) => uncertain(hostErrorMessage(error)));
  }

  return { canPaste, confirmation, hasApproval: () => approval.current !== null, cancel, invalidate, open, run, submit };
}
