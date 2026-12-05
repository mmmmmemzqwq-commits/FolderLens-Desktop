import { useCallback, useLayoutEffect, useRef, useState } from "react";
import type { AiProtocol, OptimizerToolProgress } from "./ai-protocol";
import type { DesktopBridge } from "./bridge";
import { RequestLane, type BusyState } from "./request-lane";

export const AI_REQUEST_TIMEOUT = 130_000;

export function useAiLane(bridge: DesktopBridge) {
  const current = useRef<RequestLane<keyof AiProtocol> | null>(null);
  const [busy, setBusy] = useState<BusyState | null>(null);

  const end = useCallback(() => {
    const old = current.current;
    current.current = null;
    if (old) {
      void old.cancel();
      old.dispose();
    }
  }, []);

  const replace = useCallback(() => {
    end();
    const next = new RequestLane<keyof AiProtocol>(bridge, value => {
      if (current.current === next) setBusy(value);
    });
    current.current = next;
    setBusy(null);
    return next;
  }, [bridge, end]);

  useLayoutEffect(() => {
    replace();
    return end;
  }, [end, replace]);

  return { current, busy, replace };
}

export function aiBusyMessage(busy: BusyState): string {
  return busy.cancelNotice ?? (busy.phase === "waiting" ? busy.label : "正在取消等待…");
}

export function aiToolProgress(busy: BusyState | null): OptimizerToolProgress | undefined {
  return busy?.phase === "waiting" ? busy.toolProgress : undefined;
}
