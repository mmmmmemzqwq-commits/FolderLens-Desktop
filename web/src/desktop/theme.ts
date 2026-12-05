export const desktopThemes = ["system", "light", "dark"] as const;
export type DesktopTheme = (typeof desktopThemes)[number];

export function isDesktopTheme(value: unknown): value is DesktopTheme {
  return typeof value === "string" && desktopThemes.some(theme => theme === value);
}

export function isDarkTheme(theme: DesktopTheme, systemIsDark: boolean): boolean {
  return theme === "dark" || (theme === "system" && systemIsDark);
}
