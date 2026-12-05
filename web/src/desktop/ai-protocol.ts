import { normalizeAiBaseUrl, normalizeAiModel } from "./ai-config-values.ts";

type EmptyArgs = Record<string, never>;
type RevisionArgs = { revision: string };
type DiagnosticFlags = { autoDiagnose: boolean; redactLocalNames: boolean };
export type AiToolProtocol = "auto" | "chat" | "responses";
export const isAiToolProtocol = (value: unknown): value is AiToolProtocol =>
  value === "auto" || value === "chat" || value === "responses";
export type AiSettingsInfo = RevisionArgs & Partial<DiagnosticFlags> & {
  baseUrl: string;
  model: string;
  hasKey: boolean;
  configured: boolean;
  canListModels?: boolean; // Older v1 hosts only allow discovery after the model has been saved.
  protocol?: AiToolProtocol;
};
export type AiConfigWrite = RevisionArgs & {
  baseUrl: string;
  model: string;
  protocol?: AiToolProtocol;
} & ({ keyAction: "keep" | "remove"; key?: never } | { keyAction: "set"; key: string });
export type AiDiagnosticsWrite = RevisionArgs & DiagnosticFlags;

export const OPTIMIZER_QUESTION_LIMIT = 4000;
export const OPTIMIZER_REDACTED_QUESTION = "［疑似凭据，内容未保留］";
export const OPTIMIZER_TOOLS = {
  disk: "打开磁盘占用",
  temp: "打开临时文件",
  startup: "打开开机启动",
  network: "打开网络占用",
  uninstall: "打开软件卸载",
} as const;
export type OptimizerTool = keyof typeof OPTIMIZER_TOOLS;
export const OPTIMIZER_ATTACHMENTS = ["disk", "startup", "apps", "network", "system"] as const;
export type OptimizerAttachment = (typeof OPTIMIZER_ATTACHMENTS)[number];
export type OptimizerContextPreview = {
  contextHash: string;
  attachments: OptimizerAttachment[];
  text: string;
  utf8Bytes: number;
};
export type OptimizerAsk = RevisionArgs & { question: string } & (
  { attachments?: never; contextHash?: never } | { attachments: OptimizerAttachment[]; contextHash: string }
);
const diagnosticTools = ["get_system_overview", "inspect_folder_sizes", "get_temp_summary", "list_startup_items",
  "list_installed_apps", "get_processes_and_network"] as const;
const diagnosticStatuses = ["ok", "partial", "unavailable", "rejected", "timeout"] as const;
export type OptimizerToolTrace = {
  tool: (typeof diagnosticTools)[number]; label: string; arguments: string;
  status: (typeof diagnosticStatuses)[number]; summary: string;
};
export type OptimizerToolProgress = { label: string } | { phase: "waiting" };
const diagnosticProgressLabels = ["电脑概况", "目录占用", "临时文件统计", "开机启动", "已安装软件", "进程与网络概况"] as const;
export type OptimizerTurn = { question: string; answer: string; source: "local" | "model"; attachments?: OptimizerAttachment[]; toolTrace?: OptimizerToolTrace[] };
export type OptimizerStatus = RevisionArgs & Partial<DiagnosticFlags> & {
  baseUrl: string;
  model: string;
  configured: boolean;
  skill: string;
  turns: OptimizerTurn[];
  notice?: string | null;
  suggestedView?: OptimizerTool | null;
};

export type AiProtocol = {
  "ai.config.get": [EmptyArgs, AiSettingsInfo];
  "ai.config.save": [AiConfigWrite, AiSettingsInfo];
  "ai.config.clear": [RevisionArgs, AiSettingsInfo];
  "ai.config.diagnostics": [AiDiagnosticsWrite, AiSettingsInfo];
  "ai.config.test": [RevisionArgs, { tested: true; message: string }];
  "ai.config.models": [RevisionArgs, { models: string[] }];
  "optimizer.status": [EmptyArgs, OptimizerStatus];
  "optimizer.ask": [OptimizerAsk, OptimizerStatus];
  "optimizer.reset": [EmptyArgs, OptimizerStatus];
  "optimizer.context.status": [EmptyArgs, { available: OptimizerAttachment[] }];
  "optimizer.context.preview": [RevisionArgs & { attachments: OptimizerAttachment[] }, OptimizerContextPreview];
  "optimizer.context.discard": [EmptyArgs, { discarded: true }];
};

const record = (value: unknown): value is Record<string, unknown> =>
  typeof value === "object" && value !== null && !Array.isArray(value);
const fields = (value: Record<string, unknown>, names: readonly string[]) =>
  Object.keys(value).every(key => names.includes(key));
const exact = (value: Record<string, unknown>, names: readonly string[]) =>
  Object.keys(value).length === names.length && fields(value, names);
const text = (value: unknown, limit: number, emptyAllowed = false): value is string =>
  typeof value === "string" && value.length <= limit && (emptyAllowed || value.trim().length > 0);
export function isOptimizerPreview(value: unknown): value is string {
  return text(value, 3200) && !/[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f]/u.test(value);
}
export function isOptimizerToolProgress(value: unknown): value is OptimizerToolProgress {
  return record(value) && ((exact(value, ["label"]) && diagnosticProgressLabels.some(label => value.label === label)) ||
    (exact(value, ["phase"]) && value.phase === "waiting"));
}
const metadata = ["baseUrl", "model", "configured", "revision"] as const;
const flags = ["autoDiagnose", "redactLocalNames"] as const;
const utf8 = new TextEncoder();
const isAttachment = (value: unknown): value is OptimizerAttachment => OPTIMIZER_ATTACHMENTS.some(module => module === value);

function validAttachments(value: unknown, nonempty = true, canonical = true): value is OptimizerAttachment[] {
  if (!Array.isArray(value) || value.length > OPTIMIZER_ATTACHMENTS.length || (nonempty && value.length === 0) ||
    !value.every(isAttachment) || new Set(value).size !== value.length) return false;
  return !canonical || value.every((module, index) => index === 0 ||
    OPTIMIZER_ATTACHMENTS.indexOf(module) > OPTIMIZER_ATTACHMENTS.indexOf(value[index - 1]));
}

function validMetadata(data: Record<string, unknown>) {
  return typeof data.configured === "boolean" && text(data.revision, 160) &&
    text(data.baseUrl, 2048, true) && (data.baseUrl === "" || !!normalizeAiBaseUrl(data.baseUrl)) &&
    text(data.model, 200, true) && (!data.configured || (!!data.baseUrl && !!data.model.trim()));
}

function validFlags(data: Record<string, unknown>, required = false) {
  if (!required && flags.every(key => !Object.hasOwn(data, key))) return true;
  return typeof data.autoDiagnose === "boolean" && typeof data.redactLocalNames === "boolean" &&
    (data.autoDiagnose || data.redactLocalNames);
}

function validTrace(value: unknown) {
  const label = (item: unknown, limit: number, allowEmpty = false) => text(item, limit, allowEmpty) &&
    utf8.encode(item).length <= limit && !/[\u0000-\u001f\u007f-\u009f]/u.test(item);
  return Array.isArray(value) && value.length >= 1 && value.length <= 6 && value.every(row =>
    record(row) && exact(row, ["tool", "label", "arguments", "status", "summary"]) &&
    diagnosticTools.some(tool => tool === row.tool) && diagnosticStatuses.some(status => status === row.status) &&
    label(row.label, 80) && label(row.arguments, 512, true) && label(row.summary, 1024));
}

function isOptimizerTurn(turn: unknown) {
  return record(turn) && fields(turn, ["question", "answer", "source", "attachments", "toolTrace"]) &&
    text(turn.question, OPTIMIZER_QUESTION_LIMIT) && text(turn.answer, 3200) &&
    (turn.source === "local" || turn.source === "model") &&
    (!Object.hasOwn(turn, "attachments") || (turn.question !== OPTIMIZER_REDACTED_QUESTION && validAttachments(turn.attachments))) &&
    (!Object.hasOwn(turn, "toolTrace") || (!Object.hasOwn(turn, "attachments") &&
      turn.question !== OPTIMIZER_REDACTED_QUESTION && validTrace(turn.toolTrace)));
}

export function isAiReply(op: string, data: unknown, args?: unknown): boolean {
  if (!record(data)) return false;
  switch (op) {
    case "ai.config.get":
    case "ai.config.save":
    case "ai.config.diagnostics":
    case "ai.config.clear": {
      const diagnostics = op === "ai.config.diagnostics";
      if (!fields(data, [...metadata, ...flags, "hasKey", "canListModels", "protocol"]) || !validMetadata(data) ||
          (Object.hasOwn(data, "protocol") && !isAiToolProtocol(data.protocol)) ||
          !validFlags(data, diagnostics) || typeof data.hasKey !== "boolean" ||
          typeof data.baseUrl !== "string" || typeof data.model !== "string" || normalizeAiModel(data.model) !== data.model) return false;
      if (op === "ai.config.save" && record(args) && Object.hasOwn(args, "protocol") &&
          (!isAiToolProtocol(args.protocol) || data.protocol !== args.protocol)) return false;
      if (diagnostics && !(record(args) && exact(args, ["revision", ...flags]) && text(args.revision, 160) &&
          typeof args.autoDiagnose === "boolean" && typeof args.redactLocalNames === "boolean" &&
          (args.autoDiagnose || args.redactLocalNames) &&
          (args.revision === data.revision || flags.every(flag => data[flag] === args[flag])))) return false;
      const canList = !!data.baseUrl && (data.hasKey || normalizeAiBaseUrl(data.baseUrl)?.loopback === true);
      return data.configured === (canList && data.model !== "") &&
        (!Object.hasOwn(data, "canListModels") || data.canListModels === canList) &&
        (op !== "ai.config.clear" || (!data.configured && !data.hasKey && data.baseUrl === "" && data.model === "" &&
          data.autoDiagnose !== true && (data.protocol === undefined || data.protocol === "auto")));
    }
    case "ai.config.test":
      return fields(data, ["tested", "message"]) && data.tested === true && text(data.message, 1000);
    case "ai.config.models": {
      const models = data.models;
      return fields(data, ["models"]) && Array.isArray(models) && models.length <= 300 &&
        models.every(id => text(id, 200) && id === id.trim() && !/[\u0000-\u001f\u007f-\u009f]/u.test(id)) &&
        new Set(models).size === models.length;
    }
    case "optimizer.context.status":
      return record(args) && exact(args, []) && exact(data, ["available"]) && validAttachments(data.available, false, false);
    case "optimizer.context.discard":
      return record(args) && exact(args, []) && exact(data, ["discarded"]) && data.discarded === true;
    case "optimizer.context.preview":
      return record(args) && exact(args, ["revision", "attachments"]) && text(args.revision, 160) &&
        validAttachments(args.attachments) && exact(data, ["contextHash", "attachments", "text", "utf8Bytes"]) &&
        typeof data.contextHash === "string" && /^[0-9a-f]{64}$/u.test(data.contextHash) &&
        validAttachments(data.attachments) && data.attachments.length === args.attachments.length &&
        data.attachments.every((value, index) => value === (args.attachments as OptimizerAttachment[])[index]) &&
        text(data.text, 8192) && !/[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f-\u009f]/u.test(data.text) &&
        typeof data.utf8Bytes === "number" && data.utf8Bytes >= 1 && data.utf8Bytes <= 8192 &&
        utf8.encode(data.text).length === data.utf8Bytes;
    case "optimizer.status":
    case "optimizer.ask":
    case "optimizer.reset":
      return fields(data, [...metadata, ...flags, "skill", "turns", "notice", "suggestedView"]) &&
        validMetadata(data) && validFlags(data) && text(data.skill, 200) &&
        (data.notice == null || text(data.notice, 1000, true)) &&
        Array.isArray(data.turns) && data.turns.length <= 12 && data.turns.every(isOptimizerTurn) &&
        (data.suggestedView == null || (typeof data.suggestedView === "string" && Object.hasOwn(OPTIMIZER_TOOLS, data.suggestedView))) &&
        (op !== "optimizer.reset" || (data.turns.length === 0 && data.suggestedView == null));
    default:
      return false;
  }
}
