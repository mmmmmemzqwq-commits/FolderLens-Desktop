import type { CleanupRisk } from "./cleanup-protocol.ts";

export const CLEANUP_AI_LIMIT = 20;
export const CLEANUP_AI_SYSTEM_IDS = ["winsxs.cleanup", "compactos.enable", "hibernate.off", "update.delivery"] as const;
const fixedIds = [...CLEANUP_AI_SYSTEM_IDS, "recycle", "deliveryOptimization", "windowsUpdate"];
const levels = { low: 0, medium: 1, high: 2 } as const;
type RiskLevel = CleanupRisk["minRisk"];
export const clampCleanupRisk = (local: RiskLevel, judged: RiskLevel): RiskLevel => levels[judged] < levels[local] ? local : judged;
export type CleanupAiConfig = { revision: string; configured: boolean; baseUrl: string | null };
export type CleanupAiInsight = { id: string; riskLevel: RiskLevel; whatIsIt: string; whyRisk: string; recommendation: string; raised: boolean };
export type CleanupAiReply = { revision: string; status: "ok" | "local"; items: CleanupAiInsight[]; message: string | null };
export type CleanupAiProtocol = {
  "cleanup.ai.config": [Record<string, never>, CleanupAiConfig];
  "cleanup.ai.assess": [{ revision: string; items: string[] }, CleanupAiReply];
};

const shape = (value: unknown, ...keys: string[]): value is Record<string, unknown> =>
  typeof value === "object" && value !== null && !Array.isArray(value) && Object.keys(value).length === keys.length &&
  keys.every(key => Object.hasOwn(value, key));
const text = (value: unknown, limit: number): value is string => typeof value === "string" && value.length <= limit &&
  value.trim().length > 0 && !/[\p{Cc}\p{Cf}]/u.test(value);
const revision = (value: unknown): value is string => typeof value === "string" && /^[a-zA-Z0-9_-]{1,160}$/u.test(value);
const id = (value: unknown): value is string => typeof value === "string" && (fixedIds.includes(value) || /^[a-f0-9]{32}$/u.test(value));
const unique = (values: readonly string[]) => new Set(values).size === values.length;
const ids = (value: unknown): value is string[] => Array.isArray(value) && value.length >= 1 && value.length <= CLEANUP_AI_LIMIT &&
  value.every(id) && unique(value);

function endpoint(value: unknown): value is string {
  if (!text(value, 2048) || value.trim() !== value || /[\\\s]/u.test(value) || /^[a-z]+:\/\/[^/]*@/iu.test(value)) return false;
  try {
    const url = new URL(value);
    return !url.username && !url.password && !url.search && !url.hash && !!url.hostname &&
      (url.protocol === "https:" || url.protocol === "http:" &&
        (["localhost", "[::1]"].includes(url.hostname) || /^127(?:\.\d{1,3}){3}$/u.test(url.hostname)));
  } catch { return false; }
}

function insight(value: unknown): value is CleanupAiInsight {
  return shape(value, "id", "riskLevel", "whatIsIt", "whyRisk", "recommendation", "raised") &&
    id(value.id) && (value.riskLevel === "low" || value.riskLevel === "medium" || value.riskLevel === "high") &&
    text(value.whatIsIt, 120) && text(value.whyRisk, 160) && text(value.recommendation, 100) && typeof value.raised === "boolean";
}

export function isCleanupAiReply(op: string, args: unknown, value: unknown): boolean {
  if (op === "cleanup.ai.config") {
    return shape(args) && shape(value, "revision", "configured", "baseUrl") && revision(value.revision) &&
      typeof value.configured === "boolean" && (endpoint(value.baseUrl) || !value.configured && value.baseUrl === null);
  }
  if (op !== "cleanup.ai.assess" || !shape(args, "revision", "items") || !revision(args.revision) || !ids(args.items) ||
    !shape(value, "revision", "status", "items", "message") || value.revision !== args.revision || !Array.isArray(value.items)) return false;
  if (value.status === "local") return value.items.length === 0 && text(value.message, 512);
  if (value.status !== "ok" || value.items.length !== args.items.length || !value.items.every(insight) ||
    value.message !== null && !text(value.message, 512)) return false;
  const expected = new Set(args.items);
  return value.items.every(item => expected.delete(item.id)) && expected.size === 0;
}
