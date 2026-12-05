/** UI validation only: the desktop host revalidates before saving or sending anything. */
export function normalizeAiBaseUrl(input: string): { baseUrl: string; loopback: boolean } | null {
  const value = input.trim();
  const authority = /^https?:\/\/([^/]+)/i.exec(value)?.[1];
  if (!authority || value.length > 2048 || /[\s\\?#\u0000-\u0020\u007f]/u.test(value) || authority.includes("@")) return null;
  let url: URL;
  try { url = new URL(value); } catch { return null; }
  const host = authority.replace(/:\d+$/, "").toLowerCase();
  const loopback = host === "localhost" || (host.startsWith("[") && url.hostname === "[::1]") ||
    (/^127(?:\.(?:0|[1-9]\d{0,2})){3}$/.test(host) && host === url.hostname) ||
    (url.protocol === "https:" && (host === "localhost." || /^\[::ffff:7f[0-9a-f]{2}:[0-9a-f]{1,4}\]$/.test(url.hostname)));
  if (url.port === "0" || (url.protocol === "http:" && !loopback)) return null;

  const suffix = "/chat/completions";
  let path = url.pathname.replace(/\/+$/, "");
  if (path.endsWith(suffix)) {
    path = path.slice(0, -suffix.length).replace(/\/+$/, "");
    if (path.endsWith(suffix)) return null;
  }
  const baseUrl = url.origin + path;
  return baseUrl.length <= 2048 ? { baseUrl, loopback } : null;
}

export function isUnavailableAiRevision(revision: string): boolean {
  return revision === "unavailable" || revision.startsWith("invalid-");
}

export function normalizeAiModel(input: string): string | null {
  if (input.length > 200 || /[\u0000-\u001f\u007f-\u009f]/u.test(input)) return null;
  if (input === "") return "";
  const trimmed = input.replace(/^\p{White_Space}+|\p{White_Space}+$/gu, "");
  return trimmed.trim() ? trimmed : null;
}

export const AI_PRESETS = [
  { id: "deepseek", name: "DeepSeek 官方", baseUrl: "https://api.deepseek.com/v1", defaultModel: "deepseek-chat" },
  { id: "openai", name: "OpenAI 官方", baseUrl: "https://api.openai.com/v1", defaultModel: "gpt-4.1-mini" },
  { id: "qwen", name: "通义千问兼容模式", baseUrl: "https://dashscope.aliyuncs.com/compatible-mode/v1", defaultModel: "qwen-plus" },
  { id: "ollama", name: "本机 Ollama", baseUrl: "http://127.0.0.1:11434/v1", defaultModel: "" },
  { id: "lm-studio", name: "本机 LM Studio", baseUrl: "http://127.0.0.1:1234/v1", defaultModel: "" },
] as const;

export function aiPresetFor(baseUrl: string) {
  const normalized = normalizeAiBaseUrl(baseUrl)?.baseUrl;
  return AI_PRESETS.find(preset => preset.baseUrl === normalized);
}
