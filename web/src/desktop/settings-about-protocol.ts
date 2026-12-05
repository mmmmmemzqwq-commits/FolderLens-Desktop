import { isReleaseVersion } from "./update-protocol.ts";

export type SettingsAboutInfo = { version: string; dataDirectory: string };

export type SettingsAboutProtocol = {
  "settings.about.get": [Record<string, never>, SettingsAboutInfo];
  "settings.about.openDataDirectory": [Record<string, never>, { opened: true }];
};

const productDirectory = /^%LOCALAPPDATA%\\FolderLens(?:-[A-Za-z0-9]+)*(?:\\test-profiles\\[a-f0-9]{32})?$/;

export function isSettingsAboutReply(op: keyof SettingsAboutProtocol, args: object, data: Record<string, unknown>): boolean {
  if (Object.keys(args).length !== 0) return false;
  if (op === "settings.about.openDataDirectory") return Object.keys(data).length === 1 && data.opened === true;
  const path = data.dataDirectory;
  return Object.keys(data).length === 2 && isReleaseVersion(data.version) &&
    typeof path === "string" && path.length <= 160 && path === path.trim() && productDirectory.test(path);
}
