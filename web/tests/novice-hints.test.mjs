import assert from "node:assert/strict";
import test from "node:test";
import { diskNoviceHint, NOVICE_HINT_NOTICE, processNoviceHint } from "../src/desktop/novice-hints.ts";

const entry = (name, fullPath, kind = "folder") => ({ name, fullPath, kind });

test("disk explanations require exact basename, matching actual parent, and the right item kind", () => {
  assert.equal(diskNoviceHint(entry("wInDoWs", "c:\\Windows"), "C:\\")?.title, "Windows 系统目录");
  assert.equal(diskNoviceHint(entry("PROGRAM FILES (X86)", "C:\\Program Files (x86)"), "c:\\")?.title, "已安装的软件（32 位）");
  assert.equal(diskNoviceHint(entry("Downloaded Games", "C:\\Users\\A\\Downloaded Games"), "C:\\Users\\A"), null);
  assert.match(diskNoviceHint(entry("Downloads", "D:\\Users\\资料 样本\\Downloads"), "d:\\users\\资料 样本")?.description, /下载/);
  assert.match(diskNoviceHint(entry("APPDATA", "C:\\Users\\Sam\\APPDATA"), "C:\\Users\\sam\\")?.description, /配置/);
  assert.match(diskNoviceHint(entry("PAGEFILE.SYS", "C:\\pagefile.sys", "file"), "C:\\")?.description, /虚拟内存/);
  for (const [row, parent] of [
    [entry("Windows", "C:\\Archive\\Windows"), "C:\\Archive"],
    [entry("Windows", "D:\\Windows"), "C:\\"],
    [entry("Windows", "C:\\FakeName"), "C:\\"],
    [entry("Windows Backup", "C:\\Windows Backup"), "C:\\"],
    [entry("Windows", "C:\\Windows", "file"), "C:\\"],
    [entry("pagefile.sys", "C:\\pagefile.sys"), "C:\\"],
    [entry("hiberfil.sys", "C:\\Users\\Sam\\hiberfil.sys", "file"), "C:\\Users\\Sam"],
    [entry("Downloads", "C:\\Downloads"), "C:\\"],
    [entry("Desktop", "C:\\Archive\\Users\\Sam\\Desktop"), "C:\\Archive\\Users\\Sam"],
    [entry("Documents", "C:\\Users\\Sam\\OneDrive\\Documents"), "C:\\Users\\Sam\\OneDrive"],
    [entry("Desktop", "C:\\Users\\Sam\\Desktop"), "C:\\Users\\Pat"],
    [entry("Desktop", "C:\\Users\\Sam.\\Desktop"), "C:\\Users\\Sam."],
    [entry("Desktop", "C:\\Users\\CON\\Desktop"), "C:\\Users\\CON"],
    [entry("Windows", "\\\\other\\C$\\Windows"), "\\\\other\\C$"],
    [entry("Windows", "\\\\?\\C:\\Windows"), "\\\\?\\C:\\"],
    [entry("Windows", "C:/Windows"), "C:/"],
    [entry("Windows", "C:\\Archive\\..\\Windows"), "C:\\"],
    [entry("Windows", "C:\\\\Windows"), "C:\\"],
    [entry("Windows", "C:Windows"), "C:\\"],
    [entry("Windows", "C:\\Windows:stream"), "C:\\"],
    [entry("Windows ", "C:\\Windows "), "C:\\"],
    [entry("__proto__", "C:\\__proto__"), "C:\\"],
  ]) assert.equal(diskNoviceHint(row, parent), null, JSON.stringify([row, parent]));
});

test("process and startup entries match an entire known name without interpreting paths or commands", () => {
  assert.equal(NOVICE_HINT_NOTICE, "常见名称参考，请结合实际路径与发布者判断");
  const known = ["svchost.exe", "OneDrive", "SecurityHealthSystray", "msedge.exe", "CHROME.EXE", "WeChat.exe", "QQ.exe",
    "Steam.exe", "Delivery Optimization", "Windows Update", "Windows Defender", "任务计划程序", "Microsoft Teams"];
  for (const name of known) {
    const hint = processNoviceHint(name);
    assert.ok(hint?.title && hint.description && hint.caution, name);
    assert.ok(Object.isFrozen(hint));
  }
  for (const name of ["svchost.exe.old", "notchrome.exe", "chrome.exe --flag", "chrome.exe\n", " chrome.exe",
    "\"chrome.exe\"", "C:\\Chrome\\chrome.exe", "chrome.exe:stream", "ＣＨＲＯＭＥ.exe",
    "chrome\u200d.exe", "__proto__", "constructor", "toString", "No Known Example"])
    assert.equal(processNoviceHint(name), null, name);
});
