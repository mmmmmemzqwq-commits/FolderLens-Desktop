import { ArrowRight, ArrowUp, Settings, Sparkles, Trash2 } from "lucide-react";
import { useCallback, useEffect, useLayoutEffect, useRef, useState, type FormEvent } from "react";
import { AiDiagnosticModeControl, useAiDiagnosticMode } from "./AiDiagnosticModeControl";
import { ConfirmDialog } from "./ConfirmDialog";
import { cn } from "@/lib/utils";
import { isUnavailableAiRevision } from "./ai-config-values";
import { OPTIMIZER_ATTACHMENTS, OPTIMIZER_QUESTION_LIMIT, OPTIMIZER_REDACTED_QUESTION, OPTIMIZER_TOOLS, type OptimizerContextPreview, type OptimizerStatus, type OptimizerTool, type OptimizerTurn } from "./ai-protocol";
import { hostErrorMessage, type DesktopBridge } from "./bridge";
import { mutedText, primaryButton, secondaryButton, sectionBorder } from "./controls";
import { OptimizerMarkdown } from "./OptimizerMarkdown";
import { OptimizerToolTraceCard } from "./OptimizerToolTraceCard";
import { describeOptimizerContext } from "./optimizer-context-summary";
import { CancelledByHostError } from "./request-lane";
import { AI_REQUEST_TIMEOUT, aiBusyMessage, aiToolProgress, useAiLane } from "./useAiLane";
import { optimizerAttachmentLabels, useOptimizerContext } from "./useOptimizerContext";
import "./ai.css";

const examples = [
  "电脑突然重启，还看到过蓝屏。",
  "开机后电脑很卡，想看看哪些软件开机自启了。",
  "磁盘空间快用完了，我想先弄清原因。",
];
const cancelledMessage = "已取消等待，不会撤回已发送的内容。";
// Guard against inconsistent status replies: an arbitrary local protection or
// online fallback must not acquire a tool button. The allowlisted page still
// comes only from the native status, never from the reply text.
const isOfflineGuidance = (turn: OptimizerTurn | undefined) => turn?.source === "local" &&
  turn.answer.startsWith("本机离线建议 · 未读取设备、未改动\n\n");
const attachmentHelp = {
  disk: "请先在「磁盘占用」中扫描。",
  startup: "请先在「开机启动」中读取列表。",
  apps: "请先在「软件卸载」中读取列表。",
  network: "请先在「网络占用」中采样。",
  system: "系统概况当前不可用。",
};

type Feedback = { text: string; error?: boolean };
export function DesktopOptimizerPage({ bridge, openSettings, openTool, draft, onDraft }: {
  bridge: DesktopBridge;
  openSettings: () => void;
  openTool: (tool: OptimizerTool) => void;
  draft: string;
  onDraft: (draft: string) => void;
}) {
  const heading = useRef<HTMLHeadingElement>(null);
  const input = useRef<HTMLTextAreaElement>(null);
  const log = useRef<HTMLDivElement>(null);
  const bottomPinned = useRef(true);
  const { current: lane, busy, replace } = useAiLane(bridge);
  const [status, setStatus] = useState<OptimizerStatus | null>(null);
  const [pendingAnswer, setPendingAnswer] = useState(false);
  const [feedback, setFeedback] = useState<Feedback | null>(null);
  const [clearOpen, setClearOpen] = useState(false);
  const mode = useAiDiagnosticMode({ authority: status, lane, blocked: !!busy || clearOpen, feedback: setFeedback,
    apply: value => setStatus(previous => previous ? { ...previous, baseUrl: value.baseUrl, model: value.model,
      revision: value.revision, configured: value.configured, autoDiagnose: value.autoDiagnose,
      redactLocalNames: value.redactLocalNames, suggestedView: null, notice: null } : null) });
  const context = useOptimizerContext(bridge, mode.active ? null : status, !!busy || mode.dialog !== null);
  const waitingForAnswer = pendingAnswer && busy?.cancellable && busy.phase === "waiting";
  const showingStream = waitingForAnswer && !mode.active;
  const streamText = showingStream ? busy.progress : null;
  const toolProgress = waitingForAnswer && mode.active ? aiToolProgress(busy) : undefined;
  const toolProgressText = toolProgress && ("label" in toolProgress
    ? `正在只读查看：${toolProgress.label}…` : "正在等待 AI 回复…");

  const read = useCallback(async () => {
    const current = lane.current;
    const request = current?.run("optimizer.status", {}, { label: "正在读取会话…" });
    if (!request) return;
    setFeedback(null);
    try {
      const value = await request;
      if (lane.current !== current) return;
      setStatus(value);
      if (value.notice) setFeedback({ text: value.notice });
    } catch (error) {
      if (lane.current === current) setFeedback({ text: hostErrorMessage(error), error: true });
    }
  }, [lane]);

  useLayoutEffect(() => { heading.current?.focus({ preventScroll: true }); }, []);
  useEffect(() => { void read(); }, [read]);
  useLayoutEffect(() => {
    const container = log.current;
    if (container && bottomPinned.current) container.scrollTop = container.scrollHeight;
  }, [status?.turns, waitingForAnswer, streamText, toolProgressText]);

  async function ask(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const question = draft.trim();
    if (busy || mode.dialog || !status || !question || question.length > OPTIMIZER_QUESTION_LIMIT) return;
    const args = mode.active ? { revision: status.revision, question } : context.askArgs(status.revision, question);
    if (!args) {
      setFeedback({ text: "先预览并核对当前选择的脱敏摘要。" });
      return;
    }
    const current = lane.current;
    const request = current?.run("optimizer.ask", args,
      { label: "正在等待回复…", cancellable: true, timeoutMs: AI_REQUEST_TIMEOUT });
    if (!request) return;
    context.consumePreview();
    setPendingAnswer(true);
    setStatus({ ...status, suggestedView: null });
    setFeedback(null);
    try {
      const result = await request;
      if (lane.current !== current) return;
      context.clear();
      const revisionChanged = result.revision !== status.revision;
      setStatus(revisionChanged ? { ...result, suggestedView: null } : result);
      const last = result.turns.at(-1);
      const previous = status.turns.at(-1);
      const newTurn = !!last && (result.turns.length > status.turns.length || last.question !== previous?.question ||
        last.answer !== previous.answer || last.source !== previous.source);
      const answered = (!revisionChanged && !result.notice) || (newTurn && last?.source === "local");
      if (answered && (last?.question === question || last?.question === OPTIMIZER_REDACTED_QUESTION)) onDraft("");
      if (result.notice || revisionChanged) {
        setFeedback({ text: result.notice || "API 配置已变更。请检查接口地址和模型，再决定是否发送。" });
      }
    } catch (error) {
      if (lane.current !== current) return;
      setFeedback(error instanceof CancelledByHostError
        ? { text: cancelledMessage }
        : { text: hostErrorMessage(error), error: true });
    } finally {
      if (lane.current === current) setPendingAnswer(false);
    }
  }

  async function reset() {
    setClearOpen(false);
    if (!status || mode.dialog || (busy && !busy.cancellable)) return;
    context.clear();
    // Invalidate the in-flight UI reply and request host cancellation before resetting the session.
    const current = replace();
    setPendingAnswer(false);
    const request = current.run("optimizer.reset", {}, { label: "正在清空会话…" });
    if (!request) return;
    setFeedback(null);
    try {
      const value = await request;
      if (lane.current !== current) return;
      setStatus(value);
      onDraft("");
      setFeedback({ text: value.notice || "已清空会话。" });
    } catch (error) {
      if (lane.current === current) setFeedback({ text: hostErrorMessage(error), error: true });
    }
  }

  const configured = status?.configured === true;
  const turns = status?.turns ?? [];
  const latest = turns.at(-1);
  const canOpenTool = latest?.source === "model" || (!configured && isOfflineGuidance(latest));
  const suggestion = !busy && !status?.notice && canOpenTool ? status?.suggestedView : null;
  const toolNote = suggestion === "network" ? "打开后开始本机采样，不发给 AI。" :
    suggestion === "startup" || suggestion === "uninstall" ? "打开只读取本机列表，不发给 AI。" : "只打开工具，不会自动扫描。";
  return (
    <div data-testid="optimizer-page" className="ai-page ai-optimizer-page">
      <header className={cn("ai-page-header", sectionBorder)}>
        <div className="flex min-w-0 items-center gap-2">
          <Sparkles className="size-4 shrink-0 text-[#0f62fe] dark:text-blue-400" aria-hidden="true" />
          <h1 ref={heading} tabIndex={-1} className="text-sm font-semibold">AI 优化</h1>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          <AiDiagnosticModeControl mode={mode} buttonDisabled={context.previewBusy || context.preview !== null} />
          <button type="button" onClick={openSettings} data-testid="optimizer-settings" className={cn(secondaryButton, "min-h-8 px-2.5 text-xs")}>
            <Settings className="size-3.5" aria-hidden="true" /> API 设置
          </button>
          <button type="button" onClick={() => { context.cancelPreview(); setClearOpen(true); }} data-testid="optimizer-clear"
            disabled={!status || mode.dialog !== null || (busy ? !busy.cancellable || !pendingAnswer : turns.length === 0 && context.selected.length === 0)}
            className={cn(secondaryButton, "min-h-8 px-2.5 text-xs")}>
            <Trash2 className="size-3.5" aria-hidden="true" /> 清空会话
          </button>
        </div>
      </header>
      <div className="ai-transcript">
        <div ref={log} className="ai-log" role="log" aria-label="优化会话" aria-relevant="additions text"
          tabIndex={turns.length || waitingForAnswer ? 0 : undefined}
          onScroll={event => {
            const container = event.currentTarget;
            bottomPinned.current = container.scrollHeight - container.clientHeight - container.scrollTop <= 24;
          }}>
          {!!status && (
            <div className="ai-column py-4">
              {turns.length === 0 && !waitingForAnswer && (
                <div className="max-w-xl">
                  <h2 className="text-lg font-semibold tracking-tight">电脑遇到了什么问题？</h2>
                  <div className="mt-3 flex flex-wrap gap-2" aria-label="问题示例">
                    {examples.map(question => (
                      <button type="button" key={question} disabled={!!busy}
                        className={cn(secondaryButton, "min-h-8 shrink text-left text-xs")}
                        onClick={() => { setFeedback(null); onDraft(question); input.current?.focus(); }}>{question}</button>
                    ))}
                  </div>
                </div>
              )}
              {turns.map(({ question, answer, source, attachments, toolTrace }, index) => (
                <article key={index} data-testid="optimizer-turn" className="mb-5 flex flex-col items-start gap-2.5 last:mb-0">
                  <div className="max-w-[90%] self-end rounded-lg bg-blue-50 px-3.5 py-2 dark:bg-blue-950/50">
                    <p className={cn("mb-1 text-xs font-medium", mutedText)}>你的问题</p>
                    <p className="ai-text text-sm leading-relaxed">{question}</p>
                    {attachments?.length ? (
                      <p data-testid="optimizer-turn-attachments" className={cn("mt-1 break-words text-xs", mutedText)}>
                        本次已附带：{attachments.map(module => optimizerAttachmentLabels[module]).join("、")}
                      </p>
                    ) : null}
                  </div>
                  <div className={cn("max-w-full rounded-lg border px-3.5 py-2.5", sectionBorder)}>
                    {!isOfflineGuidance(turns[index]) && (
                      <p className={cn("mb-1 text-xs font-medium", mutedText)}>{source === "local" ? "本地分流" : "模型回复"}</p>
                    )}
                    {source === "model" ? (
                      <div data-testid="optimizer-answer" className="text-sm leading-relaxed"><OptimizerMarkdown text={answer} /></div>
                    ) : (
                      <p data-testid="optimizer-answer" className="ai-text text-sm leading-relaxed">{answer}</p>
                    )}
                    {toolTrace && <OptimizerToolTraceCard key={question + "\0" + answer} trace={toolTrace} />}
                    {suggestion && index === turns.length - 1 && (
                      <div className="mt-3 flex flex-wrap items-center gap-x-3 gap-y-1.5">
                        <button type="button" data-testid="optimizer-open-tool" className={cn(secondaryButton, "min-h-8 px-2.5 text-xs")}
                          onClick={() => openTool(suggestion)}>
                          {OPTIMIZER_TOOLS[suggestion]}
                          <ArrowRight aria-hidden="true" className="size-3.5" />
                        </button>
                        <span className={cn("text-xs", mutedText)}>{toolNote}</span>
                      </div>
                    )}
                  </div>
                </article>
              ))}
              {toolProgressText && (
                <div data-testid="optimizer-tool-progress" role="status" aria-atomic="true"
                  className={cn("mt-2 w-fit rounded-lg border px-3 py-2 text-sm", sectionBorder)}>
                  {toolProgressText}
                </div>
              )}
              {showingStream && (
                <div className="flex flex-col items-start" aria-live="off">
                  <div data-testid="optimizer-stream" className={cn("max-w-full rounded-lg border px-3.5 py-2.5 text-sm leading-relaxed", sectionBorder)}>
                    <p className={cn("mb-1 text-xs font-medium", mutedText)}>回复预览</p>
                    {streamText && <OptimizerMarkdown text={streamText} />}
                    <span className="ai-stream-cursor" data-testid="optimizer-stream-cursor" aria-hidden="true" />
                  </div>
                </div>
              )}
            </div>
          )}
        </div>
      </div>

      <div className={cn("ai-composer shrink-0 border-t bg-slate-50/65 dark:bg-[#151a24]", sectionBorder)}>
        <div className="ai-column ai-composer-content py-2.5">
          {(feedback || busy) && (
            <div className="mb-2 flex flex-wrap items-center gap-2">
              <p data-testid="optimizer-status" role={!busy && feedback?.error ? "alert" : "status"}
                className={cn("ai-text text-xs", !busy && feedback?.error ? "text-red-700 dark:text-red-300" : mutedText)}>
                {busy ? aiBusyMessage(busy) : feedback?.text}
              </p>
              {!busy && feedback?.error && (
                <button type="button" className={cn(secondaryButton, "min-h-7 text-xs")} onClick={() => void read()}>重新读取会话</button>
              )}
            </div>
          )}
          {status && (
            <form onSubmit={ask}>
              <div className="flex items-baseline justify-between gap-2">
                <label htmlFor="optimizer-question" className="text-sm font-medium">{turns.length ? "继续追问" : "描述问题"}</label>
                {!configured && <span className={cn("text-xs", mutedText)}>
                  {isUnavailableAiRevision(status.revision) ? "API 配置不可用" : "API 未配置"}，可获取本地建议
                </span>}
              </div>
              <p id="optimizer-scope" className={cn("mt-0.5 text-xs leading-relaxed", mutedText)}>
                {mode.active ? <span data-testid="optimizer-autonomous-scope">自主只读诊断已开启 · 按需查看本机信息，不读文件内容、不改动系统。</span>
                  : configured ? "不自动读取本机；你可以附带脱敏摘要。" : "只提供建议，不会读取你的文件或进程，也不会替你操作。"}
              </p>
              {configured && !mode.active && context.available !== null && (
                <fieldset data-testid="optimizer-attachments" className="mt-2 min-w-0">
                  <legend className={cn("mb-1 text-xs", mutedText)}>附带本机脱敏摘要（可选）</legend>
                  <div className="flex min-w-0 flex-wrap items-center gap-1.5">
                    {OPTIMIZER_ATTACHMENTS.map(module => {
                      const unavailable = !context.available?.includes(module);
                      return (
                        <label key={module} className={cn("ai-attachment-chip", unavailable && "ai-attachment-disabled")}
                          title={unavailable ? attachmentHelp[module] : undefined}>
                          <input type="checkbox" data-testid={"optimizer-attachment-" + module}
                            checked={context.selected.includes(module)} disabled={!!busy || mode.dialog !== null || unavailable}
                            aria-describedby={unavailable ? "optimizer-attachment-help-" + module : undefined}
                            onChange={event => context.setModule(module, event.currentTarget.checked)} />
                          <span>{optimizerAttachmentLabels[module]}</span>
                          {unavailable && <span id={"optimizer-attachment-help-" + module} className="sr-only">{attachmentHelp[module]}</span>}
                        </label>
                      );
                    })}
                    {context.selected.length > 0 && (
                      <>
                        <button type="button" data-testid="optimizer-context-preview" disabled={!!busy || mode.dialog !== null || context.previewBusy}
                          onClick={() => void context.requestPreview()} className={cn(secondaryButton, "min-h-7 px-2 text-xs")}>
                          {context.previewBusy ? "正在生成预览…" : "预览将发送内容"}
                        </button>
                        {context.ready && <span className={cn("text-xs", mutedText)}>已核对</span>}
                      </>
                    )}
                  </div>
                  {context.error && <p role="alert" className="mt-1 break-words text-xs text-red-700 dark:text-red-300">{context.error}</p>}
                </fieldset>
              )}
              <textarea ref={input} id="optimizer-question" data-testid="optimizer-question" className="ai-field ai-question mt-1.5"
                value={draft} onChange={event => { setFeedback(null); onDraft(event.target.value); }}
                disabled={!!busy || mode.dialog !== null} maxLength={OPTIMIZER_QUESTION_LIMIT} placeholder="什么时候开始？你看到了什么？"
                rows={2} aria-describedby={configured ? "optimizer-scope optimizer-destination" : "optimizer-scope"} />
              <div className="ai-composer-actions mt-1.5">
                <div className={cn("min-w-0 text-xs leading-relaxed", mutedText)} id={configured ? "optimizer-destination" : undefined}>
                  {configured && (
                    <>
                      <p>{mode.active ? "需要模型时，本条问题和按需查看的本机信息将发给：" :
                        context.selected.length ? "需要模型时，点「发送」会把本条问题、所选脱敏摘要和本会话近期的模型问答发给：" :
                        "需要模型时，点「发送」会把本条问题和本会话近期的模型问答发给："}</p>
                      <p className="break-all"><bdi dir="ltr" data-testid="optimizer-base-url">{status.baseUrl}</bdi>
                        {" ・模型 "}<bdi dir="ltr" data-testid="optimizer-model">{status.model}</bdi></p>
                    </>
                  )}
                </div>
                <div className="flex shrink-0 flex-wrap items-center justify-end gap-2">
                  {busy?.cancellable && (
                    <button type="button" onClick={() => void lane.current?.cancel()} disabled={busy.phase !== "waiting"}
                      className={secondaryButton} data-testid="optimizer-cancel">取消等待</button>
                  )}
                  <button type="submit" data-testid="optimizer-send"
                    disabled={!!busy || mode.dialog !== null || !draft.trim() || (!mode.active && context.selected.length > 0 && !context.ready)} className={primaryButton}>
                    <ArrowUp className="size-4" aria-hidden="true" />
                    {configured ? "发送" : "获取本地建议"}
                  </button>
                </div>
              </div>
            </form>
          )}
        </div>
      </div>
      <ConfirmDialog open={context.preview !== null} title="预览将发送的脱敏摘要" confirmLabel="使用此摘要"
        defaultFocusCancel onCancel={context.cancelPreview} onConfirm={context.approve}>
        {context.preview && <OptimizerAttachmentPreview preview={context.preview} />}
      </ConfirmDialog>
      <ConfirmDialog open={clearOpen} title="清空会话？" confirmLabel="确认清空" tone="warning"
        onCancel={() => setClearOpen(false)} onConfirm={() => void reset()}>
        <p>清除本会话的问题和回复。已发出的内容不会撤回。</p>
      </ConfirmDialog>
    </div>
  );
}

function OptimizerAttachmentPreview({ preview }: { preview: OptimizerContextPreview }) {
  const { items, truncated } = describeOptimizerContext(preview);
  return (
    <div className="min-w-0 space-y-2">
      <div data-testid="optimizer-context-summary" className={cn("space-y-1.5 rounded-md border bg-slate-50 p-3 dark:bg-slate-900", sectionBorder)}>
        <p className="font-semibold">将附带</p>
        <ul className="space-y-1">
          {items.map(({ module, contents }) => (
            <li key={module}>
              <strong className="font-medium">{optimizerAttachmentLabels[module]}</strong>
              {contents.length > 0 && <span className={mutedText}>：{contents.join("、")}</span>}
            </li>
          ))}
        </ul>
        {truncated && <p className={cn("text-xs", mutedText)}>部分条目超出长度限制，未附带。</p>}
        <p className={cn("text-xs", mutedText)}>识别到的用户名和电脑名会被遮盖；发送前请核对原文。</p>
      </div>
      <p data-testid="optimizer-context-bytes" className={cn("text-xs tabular-nums", mutedText)}>
        {preview.utf8Bytes} 字节 · 仅用于下一次发送
      </p>
      <details>
        <summary className="w-fit cursor-pointer rounded-sm font-medium">查看将发送的完整脱敏原文</summary>
        <pre data-testid="optimizer-context-text" tabIndex={0} aria-label="脱敏摘要原文"
          className={cn("ai-context-text mt-2 rounded-md border bg-slate-50 p-2 text-xs dark:bg-slate-900", sectionBorder)}>
          {preview.text}
        </pre>
      </details>
    </div>
  );
}
