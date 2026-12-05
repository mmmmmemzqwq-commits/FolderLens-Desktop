import { useLayoutEffect, useRef, useState } from "react";
import type { AiProtocol, AiSettingsInfo } from "./ai-protocol";
import { ConfirmDialog } from "./ConfirmDialog";
import { hostErrorMessage } from "./bridge";
import { secondaryButton } from "./controls";
import { CancelledByHostError, type RequestLane } from "./request-lane";
import { AI_REQUEST_TIMEOUT } from "./useAiLane";
import { cn } from "@/lib/utils";

type Authority = Pick<AiSettingsInfo, "revision" | "baseUrl" | "configured" | "autoDiagnose" | "redactLocalNames">;
type Lane = RequestLane<keyof AiProtocol>;
type Feedback = { text: string; error?: boolean };

export function useAiDiagnosticMode({ authority, lane, blocked, allowEscalation = true, apply, feedback }: {
  authority: Authority | null;
  lane: { current: Lane | null };
  blocked: boolean;
  allowEscalation?: boolean;
  apply: (value: AiSettingsInfo) => void;
  feedback: (value: Feedback | null) => void;
}) {
  const [intent, setIntent] = useState<{ binding: string; redact: boolean } | null>(null);
  const pending = useRef<{ binding: string; lane: Lane } | null>(null);
  const supported = typeof authority?.autoDiagnose === "boolean" && typeof authority.redactLocalNames === "boolean";
  const optedIn = supported && authority.autoDiagnose === true;
  const active = optedIn && authority.configured;
  const mayEscalate = supported && authority.configured && allowEscalation;
  const mayManage = optedIn || mayEscalate;
  const binding = JSON.stringify([authority?.revision, authority?.baseUrl, supported, optedIn,
    authority?.redactLocalNames, mayEscalate]);
  const dialog = intent?.binding === binding && mayManage ? intent : null;

  useLayoutEffect(() => {
    if (pending.current && pending.current.binding !== binding) {
      const previous = pending.current;
      pending.current = null;
      // The operation's saved destination changed while the native confirmation was pending.
      void previous.lane.cancel();
    }
    setIntent(previous => previous?.binding === binding ? previous : null);
  }, [binding]);
  useLayoutEffect(() => () => { pending.current = null; }, []);

  function open() {
    if (blocked || !mayManage || pending.current) return;
    setIntent({ binding, redact: authority?.redactLocalNames !== false });
  }

  function setRedact(redact: boolean) {
    if (!blocked && dialog && (redact || mayEscalate)) setIntent({ binding, redact });
  }

  async function submit(autoDiagnose: boolean) {
    if (blocked || !authority || !dialog || !mayManage || pending.current) return;
    const redactLocalNames = autoDiagnose ? dialog.redact : true;
    const escalation = autoDiagnose && (!optedIn || (authority.redactLocalNames === true && !redactLocalNames));
    if ((escalation && !mayEscalate) || (autoDiagnose === optedIn && redactLocalNames === authority.redactLocalNames)) return;
    const owner = lane.current;
    if (!owner) return;
    const request = owner.run("ai.config.diagnostics", { revision: authority.revision, autoDiagnose, redactLocalNames }, {
      label: escalation ? "正在等待 Windows 确认…" : "正在更新诊断模式…", cancellable: true, timeoutMs: AI_REQUEST_TIMEOUT,
    });
    if (!request) return;
    const job = { binding, lane: owner };
    pending.current = job;
    setIntent(null);
    feedback(null);
    try {
      const value = await request;
      if (pending.current !== job || lane.current !== owner) return;
      // A valid reply from the former endpoint cannot alter the current view or its draft.
      if (value.baseUrl !== authority.baseUrl) {
        feedback({ text: "AI 接口已变更，请重新读取后再设置。", error: true });
        return;
      }
      if (value.revision === authority.revision) {
        feedback({ text: "诊断模式未更改。" });
        return;
      }
      apply(value);
      feedback({ text: "诊断模式已更新。" });
    } catch (error) {
      if (pending.current !== job || lane.current !== owner) return;
      feedback(error instanceof CancelledByHostError
        ? { text: "诊断模式更新已取消。" }
        : { text: hostErrorMessage(error), error: true });
    } finally {
      if (pending.current === job) pending.current = null;
    }
  }

  return {
    authority, optedIn, active, mayManage, mayEscalate, blocked, dialog,
    open, setRedact, submit, dismiss: () => setIntent(null),
  };
}

export function AiDiagnosticModeControl({ mode, buttonDisabled = false }: {
  mode: ReturnType<typeof useAiDiagnosticMode>; buttonDisabled?: boolean;
}) {
  const { authority, active, optedIn, mayManage, mayEscalate, blocked, dialog } = mode;
  const requiresNative = !optedIn || (authority?.redactLocalNames === true && dialog?.redact === false);
  return (
    <>
      <button type="button" data-testid="ai-diagnostic-mode" aria-haspopup="dialog"
        disabled={blocked || !mayManage || buttonDisabled} onClick={mode.open}
        className={cn(secondaryButton, "min-h-8 px-2.5 text-xs", active &&
          "border-blue-200 bg-blue-50 text-blue-800 dark:border-blue-800 dark:bg-blue-950/50 dark:text-blue-100")}>
        {active ? "自主诊断（只读）" : optedIn ? "自主诊断未运行" : "隐私模式（不自动读取）"}
      </button>
      <ConfirmDialog open={dialog !== null} defaultFocusCancel tone="warning"
        title={optedIn ? "管理自主诊断（只读）" : "开启自主诊断（只读）？"}
        confirmLabel={requiresNative ? "继续确认" : "保存遮盖设置"}
        confirmDisabled={blocked || !dialog || (requiresNative ? !mayEscalate : dialog.redact === authority?.redactLocalNames)}
        onCancel={mode.dismiss} onConfirm={() => void mode.submit(true)}>
        {dialog && (
          <div className="space-y-3">
            {optedIn && !active && <p>接口尚未配置，自主诊断未运行。</p>}
            <p>AI 可按需查看磁盘和目录体积、临时文件统计、启动项、已安装软件、进程和网络概况。</p>
            <p>这些本机信息将发给当前接口。更换接口地址会关闭自主诊断。</p>
            <p className="break-all"><bdi dir="ltr" data-testid="ai-diagnostic-endpoint">{authority?.baseUrl}</bdi></p>
            <p>不读取文件内容，不删除、卸载或修改系统。</p>
            <label className="flex items-start gap-2">
              <input type="checkbox" className="mt-1" data-testid="ai-diagnostic-redact" checked={dialog.redact}
                disabled={blocked || (dialog.redact && !mayEscalate)} onChange={event => mode.setRedact(event.currentTarget.checked)} />
              <span>隐藏 Windows 用户名与电脑名（脱敏）</span>
            </label>
            {!dialog.redact && <p data-testid="ai-diagnostic-unredacted" className="text-amber-800 dark:text-amber-200">
              服务商可能看到真实目录路径、用户名与电脑名。常见密钥和凭据仍会被遮盖。
            </p>}
            {optedIn && (
              <button type="button" data-testid="ai-diagnostic-privacy" className={cn(secondaryButton, "min-h-8 text-xs")}
                disabled={blocked} onClick={() => void mode.submit(false)}>切回隐私模式</button>
            )}
          </div>
        )}
      </ConfirmDialog>
    </>
  );
}
