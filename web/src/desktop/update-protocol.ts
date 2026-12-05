export type UpdateResult = { currentVersion: string } & (
  { state: "unconfigured"; latestVersion: null; notes: null; canOpenReleasePage: false } |
  { state: "current"; latestVersion: string; notes: null; canOpenReleasePage: false } |
  { state: "available"; latestVersion: string; notes: string; canOpenReleasePage: true }
);

export type UpdateProtocol = {
  "settings.update.check": [Record<string, never>, UpdateResult];
  "settings.update.openReleasePage": [Record<string, never>, { opened: true }];
};

const numeric = /^(?:0|[1-9][0-9]*)$/;
const digits = /^[0-9]+$/;
const identifier = /^[0-9A-Za-z-]+$/;

export function isReleaseVersion(value: unknown): value is string {
  if (typeof value !== "string" || value.length === 0 || value.length > 128 || /[^0-9A-Za-z.+-]/.test(value)) return false;
  const [precedence, metadata, extra] = value.split("+");
  if (extra !== undefined || (metadata !== undefined && !metadata.split(".").every(part => identifier.test(part)))) return false;
  const split = precedence.indexOf("-");
  const core = (split === -1 ? precedence : precedence.slice(0, split)).split(".");
  const pre = split === -1 ? [] : precedence.slice(split + 1).split(".");
  return core.length === 3 && core.every(part => numeric.test(part)) &&
    pre.every(part => identifier.test(part) && (!digits.test(part) || numeric.test(part)));
}

export function isUpdateReply(op: keyof UpdateProtocol, args: object, data: Record<string, unknown>): boolean {
  if (Object.keys(args).length !== 0) return false;
  if (op === "settings.update.openReleasePage") return Object.keys(data).length === 1 && data.opened === true;
  if (Object.keys(data).length !== 5 || !isReleaseVersion(data.currentVersion)) return false;
  if (data.state === "unconfigured")
    return data.latestVersion === null && data.notes === null && data.canOpenReleasePage === false;
  if (!isReleaseVersion(data.latestVersion)) return false;
  if (data.state === "current") return data.notes === null && data.canOpenReleasePage === false;
  return data.state === "available" && data.canOpenReleasePage === true && typeof data.notes === "string" &&
    data.notes.length <= 4096 && !/[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f-\u009f]/.test(data.notes);
}
