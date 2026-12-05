const queryOperations = ["compactos.query", "hibernate.status"] as const;
const actions = ["winsxs.analyze", "winsxs.cleanup", "compactos.enable", "compactos.disable",
  "hibernate.off", "hibernate.reduced", "hibernate.on"] as const;
const outcomes = ["completed", "unverified", "rebootRequired", "denied", "failed", "unavailable", "untrustedLocation", "cancelled"] as const;
const compactStates = ["enabled", "disabled", "unknown"] as const;
const presenceStates = ["present", "absent", "unknown"] as const;
const hibernateModes = ["unknown", "none", "full", "reduced"] as const;

export type MaintenanceQuery = typeof queryOperations[number];
export type MaintenanceAction = typeof actions[number];
type MaintenanceOutcome = typeof outcomes[number];
export type MaintenanceSnapshot = {
  component: { estimatedBytes: string | null; recommended: boolean | null };
  compactOs: typeof compactStates[number];
  hibernate: { state: typeof presenceStates[number]; bytes: string | null; battery: typeof presenceStates[number];
    mode: typeof hibernateModes[number] };
};
export type MaintenanceResult = { token: string; operation: MaintenanceAction; outcome: MaintenanceOutcome;
  status: MaintenanceSnapshot; deltaBytes: string | null; exitCode: number | null };
export type MaintenanceProtocol = {
  "maintenance.query": [{ operation: MaintenanceQuery }, { operation: MaintenanceQuery; status: MaintenanceSnapshot }];
  "maintenance.prepare": [{ operation: MaintenanceAction }, { operation: MaintenanceAction; token: string }];
  "maintenance.commit": [{ token: string }, MaintenanceResult];
  "maintenance.cancel": [{ token: string }, { token: string; cancelled: boolean }];
  "maintenance.stopWaiting": [{ requestId: string }, { stopped: boolean }];
};

const within = (values: readonly string[], input: unknown) => typeof input === "string" && values.includes(input);
const shape = (value: unknown, ...keys: string[]): value is Record<string, unknown> =>
  typeof value === "object" && value !== null && !Array.isArray(value) &&
  Object.keys(value).length === keys.length && keys.every(key => Object.hasOwn(value, key));
const tokenId = (value: unknown): value is string => typeof value === "string" && /^[0-9a-f]{32}$/u.test(value);
const requestId = (value: unknown): value is string => typeof value === "string" &&
  /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/iu.test(value);
const bytes = (value: unknown): boolean => typeof value === "string" && /^(?:0|[1-9]\d{0,19})$/u.test(value) &&
  BigInt(value) <= 18446744073709551615n;
const signedBytes = (value: unknown): boolean => bytes(value) ||
  typeof value === "string" && value.startsWith("-") && value !== "-0" && bytes(value.slice(1));
const exitCode = (value: unknown): boolean => typeof value === "number" && Number.isInteger(value) &&
  value >= -2147483648 && value <= 2147483647;

function snapshot(value: unknown): value is MaintenanceSnapshot {
  if (!shape(value, "component", "compactOs", "hibernate") || !within(compactStates, value.compactOs)) return false;
  const { component, hibernate } = value;
  return shape(component, "estimatedBytes", "recommended") &&
    (component.estimatedBytes === null || bytes(component.estimatedBytes)) &&
    (component.recommended === null || typeof component.recommended === "boolean") &&
    shape(hibernate, "state", "bytes", "battery", "mode") && within(presenceStates, hibernate.state) &&
    within(presenceStates, hibernate.battery) && within(hibernateModes, hibernate.mode) &&
    (hibernate.bytes === null || hibernate.state === "present" && bytes(hibernate.bytes)) &&
    (hibernate.mode === "unknown" || (hibernate.state === "present" ? hibernate.mode !== "none" :
      hibernate.state === "absent" && hibernate.mode === "none"));
}

function confirmsCompletion(operation: unknown, observed: MaintenanceSnapshot): boolean {
  switch (operation) {
    case "winsxs.analyze": return observed.component.estimatedBytes !== null && observed.component.recommended !== null;
    case "winsxs.cleanup": return true; // DISM's exit status is not a promise of space freed.
    case "compactos.enable": return observed.compactOs === "enabled";
    case "compactos.disable": return observed.compactOs === "disabled";
    case "hibernate.on": return observed.hibernate.state === "present";
    case "hibernate.off": return observed.hibernate.state === "absent";
    case "hibernate.reduced": return observed.hibernate.state === "present" && observed.hibernate.mode === "reduced";
    default: return false;
  }
}

export function isMaintenanceReply(op: string, args: unknown, value: unknown): boolean {
  switch (op) {
    case "maintenance.query":
      return shape(args, "operation") && within(queryOperations, args.operation) &&
        shape(value, "operation", "status") && value.operation === args.operation && snapshot(value.status);
    case "maintenance.prepare":
      return shape(args, "operation") && within(actions, args.operation) &&
        shape(value, "operation", "token") && value.operation === args.operation && tokenId(value.token);
    case "maintenance.commit":
      return shape(args, "token") && tokenId(args.token) &&
        shape(value, "token", "operation", "outcome", "status", "deltaBytes", "exitCode") &&
        value.token === args.token && within(actions, value.operation) && within(outcomes, value.outcome) &&
        snapshot(value.status) && (value.deltaBytes === null || signedBytes(value.deltaBytes)) &&
        (value.exitCode === null || exitCode(value.exitCode)) &&
        (value.outcome !== "untrustedLocation" ||
          value.operation === "winsxs.analyze" && value.deltaBytes === null && value.exitCode === null) &&
        (value.outcome !== "completed" || value.exitCode === 0 && confirmsCompletion(value.operation, value.status));
    case "maintenance.cancel":
      return shape(args, "token") && tokenId(args.token) && shape(value, "token", "cancelled") &&
        value.token === args.token && typeof value.cancelled === "boolean";
    case "maintenance.stopWaiting":
      return shape(args, "requestId") && requestId(args.requestId) && shape(value, "stopped") &&
        typeof value.stopped === "boolean";
    default:
      return false;
  }
}
