import { ArrowRight, Settings } from "lucide-react";
import { useCallback, useEffect, useLayoutEffect, useRef, useState, type FormEvent, type ReactNode } from "react";
import { AiDiagnosticModeControl, useAiDiagnosticMode } from "./AiDiagnosticModeControl";
import { ConfirmDialog } from "./ConfirmDialog";
import { DesktopAboutSection } from "./DesktopAboutSection";
import { cn } from "@/lib/utils";
import { AI_PRESETS, aiPresetFor, isUnavailableAiRevision, normalizeAiBaseUrl, normalizeAiModel } from "./ai-config-values";
import { isAiToolProtocol, type AiConfigWrite, type AiSettingsInfo, type AiToolProtocol } from "./ai-protocol";
import { hostErrorMessage, type DesktopBridge } from "./bridge";
import { mutedText, primaryButton, secondaryButton, sectionBorder } from "./controls";
import { CancelledByHostError } from "./request-lane";
import { AI_REQUEST_TIMEOUT, aiBusyMessage, useAiLane } from "./useAiLane";
import "./ai.css";

type Feedback = { text: string; error?: boolean };
const blank: { baseUrl: string; model: string; key: string; protocol: AiToolProtocol } = {
  baseUrl: "", model: "", key: "", protocol: "auto",
};

export function DesktopAiSettingsPage({ bridge, fromOptimizer, openOptimizer, displaySettings }: {
  bridge: DesktopBridge;
  fromOptimizer: boolean;
  openOptimizer: () => void;
  displaySettings?: ReactNode;
}) {
  const heading = useRef<HTMLHeadingElement>(null);
  const { current: lane, busy } = useAiLane(bridge);
  const [config, setConfig] = useState<AiSettingsInfo | null>(null);
  const [draft, setDraft] = useState(blank);
  const [preset, setPreset] = useState("custom");
  const [models, setModels] = useState<string[]>([]);
  const [modelChosenFromList, setModelChosenFromList] = useState(false);
  const [feedback, setFeedback] = useState<Feedback | null>(null);
  const [dialog, setDialog] = useState<"test" | "models" | "remove" | null>(null);

  const apply = useCallback((value: AiSettingsInfo) => {
    setConfig(value);
    setDraft({ baseUrl: value.baseUrl, model: value.model, key: "", protocol: value.protocol ?? "auto" });
    setPreset(aiPresetFor(value.baseUrl)?.id ?? "custom");
    setModels([]);
    setModelChosenFromList(false);
  }, []);

  const read = useCallback(async () => {
    const current = lane.current;
    const request = current?.run("ai.config.get", {}, { label: "正在读取配置…" });
    if (!request) return;
    setFeedback(null);
    try {
      const value = await request;
      if (lane.current === current) apply(value);
    } catch (error) {
      if (lane.current === current) setFeedback({ text: hostErrorMessage(error), error: true });
    }
  }, [apply, lane]);

  useLayoutEffect(() => { heading.current?.focus({ preventScroll: true }); }, []);
  useEffect(() => { void read(); }, [read]);

  const parsedAddress = normalizeAiBaseUrl(draft.baseUrl);
  const sameAddress = !!parsedAddress && parsedAddress.baseUrl === config?.baseUrl;
  const unavailable = !!config && isUnavailableAiRevision(config.revision);
  const hasConfig = !!config && (!!config.baseUrl || !!config.model || config.hasKey || unavailable);
  const canGetModels = !!(config?.canListModels ?? config?.configured) && sameAddress && draft.key === "";
  const modelNeedsSave = modelChosenFromList && draft.model !== config?.model;
  const canTestSaved = !!config?.configured && !modelNeedsSave;
  const modelPlaceholder = AI_PRESETS.find(option => option.id === preset)?.defaultModel || "可留空，先保存接口";
  const clearsConversation = !!config?.baseUrl && !!parsedAddress && !sameAddress;
  const mode = useAiDiagnosticMode({ authority: config, lane, blocked: !!busy || dialog !== null,
    allowEscalation: sameAddress, apply: setConfig, feedback: setFeedback });

  function updateBaseUrl(baseUrl: string, selected = aiPresetFor(baseUrl)?.id ?? "custom", recommendedModel?: string) {
    setFeedback(null);
    setPreset(selected);
    const endpoint = (address: string) => normalizeAiBaseUrl(address)?.baseUrl ?? address.trim();
    if (endpoint(draft.baseUrl) !== endpoint(baseUrl)) setModels([]);
    if (recommendedModel !== undefined) setModelChosenFromList(false);
    setDraft(previous => {
      const sameDraftEndpoint = endpoint(previous.baseUrl) === endpoint(baseUrl);
      return {
        ...previous, baseUrl, key: sameDraftEndpoint ? previous.key : "",
        model: recommendedModel ?? previous.model,
        protocol: sameDraftEndpoint ? previous.protocol :
          endpoint(baseUrl) === config?.baseUrl ? (config.protocol ?? "auto") : "auto",
      };
    });
  }

  function selectPreset(id: string) {
    const selected = AI_PRESETS.find(option => option.id === id);
    if (selected) updateBaseUrl(selected.baseUrl, selected.id, selected.defaultModel);
    else setPreset("custom");
  }

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!config || busy || mode.dialog) return;
    const invalid = (text: string) => setFeedback({ text, error: true });
    if (!parsedAddress) return invalid("请输入有效接口地址。远端使用 HTTPS；HTTP 仅用于本机。地址中不要带账号、参数或片段。");
    const model = normalizeAiModel(draft.model);
    if (model === null) return invalid("请填写有效的模型 ID（最多 200 个字符），或留空先保存接口。");
    if (draft.key && (draft.key.length > 2048 || !/^[!-~]+$/.test(draft.key))) {
      return invalid("API Key 必须是无空格的英文可见字符。");
    }
    const hasSavedKeyForAddress = sameAddress && config.hasKey;
    if (!parsedAddress.loopback && !draft.key && !hasSavedKeyForAddress) return invalid("该远端接口需要 API Key，请填写此地址的 Key。");
    const protocol = draft.protocol !== "auto" || (sameAddress && config.protocol && config.protocol !== "auto")
      ? { protocol: draft.protocol } : {};
    const fields = { revision: config.revision, baseUrl: sameAddress ? config.baseUrl : parsedAddress.baseUrl, model, ...protocol };
    const args: AiConfigWrite = draft.key
      ? { ...fields, keyAction: "set", key: draft.key }
      : { ...fields, keyAction: sameAddress ? "keep" : "remove" };
    const current = lane.current;
    const request = current?.run("ai.config.save", args, { label: "正在保存配置…" });
    if (!request) return;
    // Do not retain the submitted value in form state, even if the host rejects it.
    setDraft(value => ({ ...value, key: "" }));
    setFeedback(null);
    try {
      const value = await request;
      if (lane.current !== current) return;
      apply(value);
      setFeedback({ text: value.configured ? "API 配置已保存。" :
        value.canListModels ? "接口已保存，待选择模型。" : "API 配置已保存，尚不能连接服务。" });
    } catch (error) {
      if (lane.current === current) setFeedback({ text: hostErrorMessage(error), error: true });
    }
  }

  async function testSaved() {
    setDialog(null);
    if (!config || !canTestSaved || busy || mode.dialog) return;
    const current = lane.current;
    const request = current?.run("ai.config.test", { revision: config.revision },
      { label: "正在测试已保存的连接…", cancellable: true, timeoutMs: AI_REQUEST_TIMEOUT });
    if (!request) return;
    setFeedback(null);
    try {
      const result = await request;
      if (lane.current === current) setFeedback({ text: result.message });
    } catch (error) {
      if (lane.current !== current) return;
      setFeedback(error instanceof CancelledByHostError
        ? { text: "已取消等待，不会撤回发出的测试内容。" }
        : { text: hostErrorMessage(error), error: true });
    }
  }

  async function getModels() {
    setDialog(null);
    if (!config || !canGetModels || busy || mode.dialog) return;
    const current = lane.current;
    const request = current?.run("ai.config.models", { revision: config.revision },
      { label: "正在获取模型列表…", cancellable: true, timeoutMs: AI_REQUEST_TIMEOUT });
    if (!request) return;
    setModels([]);
    setFeedback(null);
    try {
      const result = await request;
      if (lane.current !== current) return;
      setModels(result.models);
      if (result.models.length === 0) setFeedback({ text: "服务没有返回可用模型，可手动填写模型 ID。" });
    } catch (error) {
      if (lane.current !== current) return;
      setFeedback(error instanceof CancelledByHostError
        ? { text: "已取消等待。" }
        : { text: hostErrorMessage(error) + " 可手动填写模型 ID。", error: true });
    }
  }

  async function remove() {
    setDialog(null);
    if (!config || busy || mode.dialog) return;
    const current = lane.current;
    const request = current?.run("ai.config.clear", { revision: config.revision }, { label: "正在移除配置…" });
    if (!request) return;
    setFeedback(null);
    try {
      const value = await request;
      if (lane.current !== current) return;
      apply(value);
      setFeedback({ text: "API 配置已移除。" });
    } catch (error) {
      if (lane.current === current) setFeedback({ text: hostErrorMessage(error), error: true });
    }
  }

  return (
    <div data-testid="ai-settings-page" className="ai-page">
      <header className={cn("ai-page-header", sectionBorder)}>
        <div className="flex min-w-0 items-center gap-2">
          <Settings className="size-4 shrink-0 text-[#0f62fe] dark:text-blue-400" aria-hidden="true" />
          <h1 ref={heading} tabIndex={-1} className="text-sm font-semibold">设置</h1>
        </div>
        <button type="button" onClick={openOptimizer} data-testid="ai-config-back" className={cn(secondaryButton, "min-h-8 px-2.5 text-xs")}>
          {fromOptimizer ? "返回 AI 优化" : "打开 AI 优化"}
          <ArrowRight className="size-3.5" aria-hidden="true" />
        </button>
      </header>

      <div className="ai-column ai-settings-column">
        <section aria-labelledby="settings-display-heading" data-testid="settings-display" className={cn("mb-4 border-b pb-4", sectionBorder)}>
          <h2 id="settings-display-heading" className="mb-3 text-sm font-semibold">常规与显示</h2>
          {displaySettings}
        </section>
        <section aria-labelledby="settings-ai-heading" data-testid="settings-ai">
          <div className="mb-3 flex flex-wrap items-center justify-between gap-2">
            <h2 id="settings-ai-heading" className="text-sm font-semibold">AI 助手配置</h2>
            <AiDiagnosticModeControl mode={mode} />
          </div>
        {config && (
          <form autoComplete="off" noValidate onSubmit={save}>
            <fieldset disabled={!!busy || mode.dialog !== null} className="min-w-0 space-y-4">
              {unavailable && <p role="alert" className="text-sm text-amber-800 dark:text-amber-200">原配置无法读取，请重新填写并保存。</p>}
              <div className="space-y-1.5">
                <label htmlFor="ai-preset" className="block text-sm font-medium">服务商</label>
                <select id="ai-preset" data-testid="ai-preset" className="ai-field" value={preset}
                  onChange={event => selectPreset(event.currentTarget.value)}>
                  <option value="custom">自定义</option>
                  {AI_PRESETS.map(option => <option key={option.id} value={option.id}>{option.name}</option>)}
                </select>
              </div>
              <div className="space-y-1.5">
                <label htmlFor="ai-base-url" className="block text-sm font-medium">接口地址 (Base URL)</label>
                <input id="ai-base-url" data-testid="ai-base-url" className="ai-field" type="text" dir="ltr"
                  value={draft.baseUrl} onChange={event => updateBaseUrl(event.target.value)} maxLength={2048}
                  placeholder="https://api.example.com/v1" aria-describedby="ai-base-help"
                  inputMode="url" spellCheck={false} autoCapitalize="none" />
                <p id="ai-base-help" className={cn("text-xs leading-relaxed", mutedText)}>
                  按服务文档填写，保留 <code>/v1</code> 等路径。本机示例：<code>http://127.0.0.1:11434/v1</code>。
                </p>
              </div>
              <div className="space-y-1.5">
                <label htmlFor="ai-model" className="block text-sm font-medium">模型 ID</label>
                <input id="ai-model" data-testid="ai-model" className="ai-field" dir="ltr" type="text" value={draft.model}
                  onChange={event => { setFeedback(null); setModelChosenFromList(false); setDraft({ ...draft, model: event.target.value }); }}
                  maxLength={200} placeholder={modelPlaceholder} spellCheck={false} autoCapitalize="none"
                  aria-describedby={preset === "openai" ? "ai-model-tool-hint" : undefined} />
                {preset === "openai" && <p id="ai-model-tool-hint" data-testid="ai-model-tool-hint" className={cn("text-xs", mutedText)}>
                  自主诊断需要工具调用。账号可用时，推荐 <code>gpt-4.1-mini</code> 或 <code>gpt-4o</code>；<code>chatgpt-4o-latest</code> 不支持。
                </p>}
                {!!models.length && (
                  <>
                    <label htmlFor="ai-models-list" className="block text-sm font-medium">可用模型</label>
                    <select id="ai-models-list" data-testid="ai-models-list" className="ai-field" dir="ltr"
                      aria-describedby={modelNeedsSave ? "ai-model-unsaved" : undefined}
                      value={models.includes(draft.model) ? draft.model : ""}
                      onChange={event => {
                        const model = event.currentTarget.value;
                        if (models.includes(model)) {
                          setFeedback(null);
                          setModelChosenFromList(true);
                          setDraft(previous => ({ ...previous, model }));
                        }
                      }}>
                      <option value="" disabled>选择模型 ID</option>
                      {models.map(model => <option key={model} value={model}>{model}</option>)}
                    </select>
                  </>
                )}
                {modelNeedsSave && <p id="ai-model-unsaved" data-testid="ai-model-unsaved" role="status"
                  className={cn("text-xs", mutedText)}>请保存配置以启用此模型。</p>}
              </div>
              <div className="space-y-1.5">
                <label htmlFor="ai-tool-protocol" className="block text-sm font-medium">接口协议（自主诊断）</label>
                <select id="ai-tool-protocol" data-testid="ai-tool-protocol" className="ai-field"
                  aria-describedby="ai-tool-protocol-help" value={draft.protocol} onChange={event => {
                    const protocol = event.currentTarget.value;
                    if (isAiToolProtocol(protocol)) { setFeedback(null); setDraft(previous => ({ ...previous, protocol })); }
                  }}>
                  <option value="auto">自动（推荐）</option>
                  <option value="chat">Chat Completions</option>
                  <option value="responses">OpenAI Responses API</option>
                </select>
                <p id="ai-tool-protocol-help" className={cn("text-xs leading-relaxed", mutedText)}>
                  自动模式仅为 OpenAI 官方的推理模型切换接口；第三方网关只在确认支持时手动选择 Responses。普通对话不受影响。
                </p>
              </div>
              <div className="space-y-1.5">
                <div className="flex flex-wrap items-center gap-x-3 gap-y-1">
                  <label htmlFor="ai-key" className="text-sm font-medium">API Key</label>
                  <span id="ai-key-state" data-testid="ai-key-state" className={cn("text-xs", mutedText)}>
                    {config.hasKey ? (sameAddress ? "已保存" : "原地址已保存") : "未保存"}
                  </span>
                </div>
                <input id="ai-key" data-testid="ai-key" className="ai-field" dir="ltr" type="password"
                  value={draft.key} onChange={event => { setFeedback(null); setModels([]); setDraft({ ...draft, key: event.target.value }); }}
                  maxLength={2048} autoComplete="new-password" spellCheck={false} autoCapitalize="none"
                  aria-describedby="ai-key-state ai-key-help"
                  placeholder={config.hasKey && sameAddress ? "仅在替换时填写" : undefined} />
                <p id="ai-key-help" className={cn("text-xs leading-relaxed", mutedText)}>
                  {config.hasKey && !sameAddress ? "更换接口地址不会复用原来的 Key。" : "远端服务需要 Key，本机服务可留空。"}
                </p>
              </div>
              <div className={cn("flex flex-wrap items-center gap-2.5 border-t pt-4", sectionBorder)}>
                <button type="submit" data-testid="ai-config-save" className={primaryButton}
                  aria-describedby={clearsConversation ? "ai-save-effect" : undefined}>保存配置</button>
                <button type="button" data-testid="ai-config-test" className={secondaryButton} disabled={!canTestSaved}
                  onClick={() => setDialog("test")}>测试已保存连接</button>
                <button type="button" data-testid="ai-models" className={secondaryButton} disabled={!canGetModels}
                  onClick={() => setDialog("models")}>获取模型列表</button>
                {hasConfig && (
                  <button type="button" data-testid="ai-config-remove"
                    className="min-h-9 rounded-md px-2 text-sm font-medium text-red-700 hover:bg-red-50 dark:text-red-300 dark:hover:bg-red-950/45"
                    onClick={() => setDialog("remove")}>移除配置</button>
                )}
                {clearsConversation && <span id="ai-save-effect" className={cn("basis-full text-xs", mutedText)}>更换接口地址会清空 AI 会话并关闭自主诊断。</span>}
              </div>
            </fieldset>
          </form>
        )}
        <div className="mt-3 flex flex-wrap items-center gap-2">
          {(busy || feedback) && (
            <p data-testid="ai-config-status" role={!busy && feedback?.error ? "alert" : "status"}
              className={cn("ai-text text-sm", !busy && feedback?.error ? "text-red-700 dark:text-red-300" : mutedText)}>
              {busy ? aiBusyMessage(busy) : feedback?.text}
            </p>
          )}
          {busy?.cancellable && (
            <button type="button" data-testid="ai-config-test-cancel" className={secondaryButton} disabled={busy.phase !== "waiting"}
              onClick={() => void lane.current?.cancel()}>取消等待</button>
          )}
          {!busy && feedback?.error && (
            <button type="button" className={cn(secondaryButton, "min-h-8 text-xs")} onClick={() => void read()}>重新读取配置</button>
          )}
        </div>
        </section>
        <DesktopAboutSection bridge={bridge} />
      </div>
      <ConfirmDialog open={dialog === "test" && canTestSaved} title="测试已保存连接？" confirmLabel="确认测试"
        onCancel={() => setDialog(null)} onConfirm={() => void testSaved()}>
        <p>只发送一条测试内容，服务可能计费。</p>
        <dl className="mt-2 grid grid-cols-[auto_minmax(0,1fr)] gap-x-3 gap-y-1">
          <dt>接口地址</dt><dd className="ai-text"><bdi dir="ltr">{config?.baseUrl}</bdi></dd>
          <dt>模型 ID</dt><dd className="ai-text"><bdi dir="ltr">{config?.model}</bdi></dd>
        </dl>
      </ConfirmDialog>
      <ConfirmDialog open={dialog === "models" && canGetModels} title="获取模型列表？" confirmLabel="确认获取"
        onCancel={() => setDialog(null)} onConfirm={() => void getModels()}>
        <p>向已保存的接口发送一次只读请求，不发送排查对话。</p>
        <p className="ai-text mt-2"><bdi dir="ltr">GET {config?.baseUrl}/models</bdi></p>
      </ConfirmDialog>
      <ConfirmDialog open={dialog === "remove"} title="移除 API 配置？" confirmLabel="确认移除" tone="danger"
        onCancel={() => setDialog(null)} onConfirm={() => void remove()}>
        <p>移除接口地址、模型 ID 和 API Key，清空 AI 会话并关闭自主诊断。</p>
      </ConfirmDialog>
    </div>
  );
}
