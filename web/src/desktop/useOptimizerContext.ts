import { useCallback, useEffect, useLayoutEffect, useRef, useState } from "react";
import {
  OPTIMIZER_ATTACHMENTS, type OptimizerAsk, type OptimizerAttachment, type OptimizerContextPreview, type OptimizerStatus,
} from "./ai-protocol";
import { hostErrorMessage, type DesktopBridge, type Ticket } from "./bridge";

export const optimizerAttachmentLabels = {
  disk: "磁盘摘要",
  startup: "开机启动摘要",
  apps: "软件列表摘要",
  network: "网络占用摘要",
  system: "系统概况",
} satisfies Record<OptimizerAttachment, string>;

type Approved = { boundTo: string; preview: OptimizerContextPreview };
const sameModules = (left: readonly OptimizerAttachment[], right: readonly OptimizerAttachment[]) =>
  left.length === right.length && left.every((module, index) => module === right[index]);

export function useOptimizerContext(bridge: DesktopBridge, status: OptimizerStatus | null, locked: boolean) {
  const boundTo = status?.configured ? JSON.stringify([status.revision, status.baseUrl, status.model]) : null;
  const [availability, setAvailability] = useState<{ boundTo: string; modules: OptimizerAttachment[] } | null>(null);
  const [selected, setSelected] = useState<OptimizerAttachment[]>([]);
  const [candidate, setCandidate] = useState<Approved | null>(null);
  const [approved, setApproved] = useState<Approved | null>(null);
  const [previewBusy, setPreviewBusy] = useState(false);
  const [error, setError] = useState("");
  const selectedRef = useRef<OptimizerAttachment[]>([]);
  const candidateRef = useRef<Approved | null>(null);
  const approvedRef = useRef<Approved | null>(null);
  const pending = useRef<Ticket<OptimizerContextPreview> | null>(null);
  const available = availability?.boundTo === boundTo ? availability.modules : null;
  const preview = candidate?.boundTo === boundTo && sameModules(candidate.preview.attachments, selected) ? candidate.preview : null;
  const ready = approved?.boundTo === boundTo && sameModules(approved.preview.attachments, selected);

  const forgetPreview = useCallback((revoke: boolean) => {
    const ticket = pending.current;
    const hadPreview = ticket !== null || candidateRef.current !== null || approvedRef.current !== null;
    pending.current = null;
    candidateRef.current = null;
    approvedRef.current = null;
    ticket?.abandon();
    setPreviewBusy(false);
    setCandidate(null);
    setApproved(null);
    setError("");
    if (revoke && hadPreview) {
      // The native operation revokes that view's previous preview, without reading more data.
      void bridge.request("optimizer.context.discard", {}, { timeoutMs: 2000 }).result.catch(() => {});
    }
  }, [bridge]);

  const clear = useCallback(() => {
    selectedRef.current = [];
    setSelected([]);
    forgetPreview(false);
  }, [forgetPreview]);

  useLayoutEffect(() => {
    clear();
    return () => {
      const ticket = pending.current;
      pending.current = null;
      ticket?.abandon();
      candidateRef.current = null;
      approvedRef.current = null;
      selectedRef.current = [];
    };
  }, [boundTo, clear]);

  useEffect(() => {
    if (!boundTo) return;
    let live = true;
    // Availability itself does not scan or sample anything. Older hosts may not recognize this
    // optional operation; it must not lock the ask lane or affect the original question flow.
    const request = bridge.request("optimizer.context.status", {}, { timeoutMs: 1500 });
    void request.result.then(value => {
      if (live) setAvailability({ boundTo, modules: value.available });
    }, () => {
      if (live) setAvailability(null);
    });
    return () => { live = false; request.abandon(); };
  }, [bridge, boundTo]);

  function setModule(module: OptimizerAttachment, checked: boolean) {
    if (!boundTo || locked || !available?.includes(module)) return;
    const current = selectedRef.current;
    if (current.includes(module) === checked) return;
    forgetPreview(true);
    const next = OPTIMIZER_ATTACHMENTS.filter(value => value === module ? checked : current.includes(value));
    selectedRef.current = next;
    setSelected(next);
  }

  async function requestPreview() {
    const attachments = selectedRef.current;
    if (locked || pending.current || !status?.configured || !boundTo || !attachments.length ||
      !attachments.every(module => available?.includes(module))) return;
    forgetPreview(true);
    const ticket = bridge.request("optimizer.context.preview", { revision: status.revision, attachments });
    pending.current = ticket;
    setPreviewBusy(true);
    try {
      const value = await ticket.result;
      if (pending.current !== ticket || !sameModules(attachments, selectedRef.current)) return;
      const next = { boundTo, preview: value };
      candidateRef.current = next;
      setCandidate(next);
    } catch (reason) {
      if (pending.current === ticket) setError(hostErrorMessage(reason));
    } finally {
      if (pending.current === ticket) {
        pending.current = null;
        setPreviewBusy(false);
      }
    }
  }

  function approve() {
    const value = candidateRef.current;
    if (!value || locked || value.boundTo !== boundTo || !sameModules(value.preview.attachments, selectedRef.current)) return;
    candidateRef.current = null;
    setCandidate(null);
    approvedRef.current = value;
    setApproved(value);
  }

  function askArgs(revision: string, question: string): OptimizerAsk | null {
    const attachments = selectedRef.current;
    if (!attachments.length) return { revision, question };
    const value = approvedRef.current;
    if (!boundTo || !value || pending.current || candidateRef.current || !status?.configured || revision !== status.revision ||
      value.boundTo !== boundTo || !sameModules(value.preview.attachments, attachments) ||
      !attachments.every(module => available?.includes(module))) return null;
    return { revision, question, attachments, contextHash: value.preview.contextHash };
  }

  return {
    available, selected, preview, previewBusy, ready, error, clear, setModule, requestPreview, approve, askArgs,
    cancelPreview: () => forgetPreview(true), consumePreview: () => forgetPreview(false),
  };
}
