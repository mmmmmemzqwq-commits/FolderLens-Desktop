import assert from "node:assert/strict";
import test from "node:test";
import { createDesktopBridge, DESKTOP_URL } from "../../web/src/desktop/bridge.ts";
import { isFileReply as verify } from "../../web/src/desktop/files-protocol.ts";

const key = n => n.toString(16).padStart(32, "0");
const scanId = key(10);
const next = key(11);
const token = key(20);
const target = { scanId, id: scanId + ".0" };
const approval = { scanId, token };
const path = "D:\\Pilot4-fixture";
const sourcePath = path + "\\装置.exe";
const done = { state: "done", message: "已复制路径。", canPaste: false };
const prepare = { state: "confirm", token, kind: "recycle", sourcePath, destinationPath: null, message: "待确认。", canPaste: false };
const page = {
  scanId: next, rootPath: path, path,
  rows: [{ id: next + ".0", name: "大文件", fullPath: path + "\\大文件", kind: "file", bytes: "9007199254740993", quality: "complete", status: "完整", canBrowse: false, canLocate: true }],
  notice: "", volumeFreeBytes: null, volumeTotalBytes: "9300000000000", locatedId: null,
  rootBytes: "9007199254740993", rootQuality: "partial",
};
const commit = { ...done, page, refreshRequired: false };

test("file replies use page and row IDs only, without a launch or permanent delete operation", () => {
  for (const op of ["files.copy", "files.cut", "files.copyPath"])
    assert.equal(verify(op, target, done), true, op);
  for (const current of ["root", "current"])
    assert.equal(verify("files.open", { scanId, target: current }, done), true, current);
  assert.equal(verify("files.open", { ...target, target: "row" }, done), true);
  assert.equal(verify("files.status", { scanId }, { scanId, canPaste: false }), true);
  assert.equal(verify("files.status", { scanId }, { scanId: next, canPaste: false }), false);
  assert.equal(verify("files.status", { scanId }, { scanId, canPaste: "false" }), false);
  assert.equal(verify("files.cut", { ...target, path: sourcePath }, done), false);
  assert.equal(verify("files.open", { scanId, target: "row" }, done), false);
  assert.equal(verify("files.open", { ...target, target: "current" }, done), false);
  assert.equal(verify("files.open", { ...target, target: "run" }, done), false);
  assert.equal(verify("files.purge", target, done), false);
  assert.equal(verify("files.copy", target, { ...done, state: "confirm" }), false);
});

test("paste and recycle prepare separate, cancelable approvals bound to the requested action", () => {
  const paste = { ...prepare, kind: "crossVolumeMove", destinationPath: "E:\\", canPaste: true };
  assert.equal(verify("files.recycle", target, prepare), true);
  assert.equal(verify("files.paste", { scanId }, paste), true);
  assert.equal(verify("files.paste", { scanId }, { ...paste, kind: "paste" }), true);
  assert.equal(verify("files.paste", { scanId, path: "E:\\" }, paste), false);
  assert.equal(verify("files.recycle", target, paste), false);
  assert.equal(verify("files.recycle", target, { ...prepare, destinationPath: path }), false);
  assert.equal(verify("files.paste", { scanId }, { ...paste, destinationPath: null }), false);
  assert.equal(verify("files.paste", { scanId }, { ...paste, canPaste: false }), false);
  assert.equal(verify("files.recycle", target, { ...prepare, token: "file-approval" }), false);
  const cancel = { ...done, state: "cancelled" };
  assert.equal(verify("files.cancel", approval, cancel), true);
  assert.equal(verify("files.cancel", approval, done), false);
  assert.equal(verify("files.cancel", { ...approval, token: "bad" }, cancel), false);
  assert.equal(verify("files.cancel", { ...approval, id: target.id }, cancel), false);
});

test("every commit accounts for refresh and keeps exact byte strings", () => {
  assert.equal(verify("files.commit", approval, commit), true);
  assert.equal(verify("files.commit", approval, { ...commit, state: "notCompleted" }), true);
  assert.equal(verify("files.commit", approval, { ...commit, page: null, refreshRequired: true }), true);
  assert.equal(verify("files.commit", approval, { ...commit, page: null }), false);
  assert.equal(verify("files.commit", approval, { ...commit, refreshRequired: true }), false);
  for (const invalid of [
    { ...page, scanId }, { ...page, locatedId: "old" },
    { ...page, rows: [page.rows[0], page.rows[0]] },
    { ...page, rootBytes: 9007199254740992 }, { ...page, rootQuality: "unknown" },
    { ...page, rootBytes: null }, { ...page, volumeFreeBytes: "-1" },
    { ...page, rows: [{ ...page.rows[0], bytes: "0", quality: "unknown" }] },
  ]) assert.equal(verify("files.commit", approval, { ...commit, page: invalid }), false);
});

test("P1 disk analysis is view and category bound; reject positional and unbounded payloads", async () => {
  const fixture = new EventTarget();
  let data;
  fixture.postMessage = req => queueMicrotask(() => fixture.dispatchEvent(new MessageEvent("message", {
    data: {v:1,id:req.id,kind:"ok",data}
  })));
  const bridge = createDesktopBridge(DESKTOP_URL, fixture);
  const top = {id:"top-one",name:"clip.mp4",fullPath:"C:\\Demo\\clip.mp4",bytes:"9007199254740993",category:"video",canLocate:true};
  const args = {scanId:"page-one",category:"video"};
  const good = {scanId:args.scanId,category:"video",quality:"partial",topFiles:[top],categories:[{category:"video",bytes:top.bytes,fileCount:"1"}]};
  const snapshot = {id:"point-one",path:"C:\\Demo",savedAt:"2026-01-01T00:00:00.0000000+00:00",readOnly:false};
  try {
    data=good;
    assert.deepEqual(await bridge.request("disk.analysis", args).result,good);
    for(const invalid of [{...good,scanId:"wrong"},{...good,category:"audio"},{...good,topFiles:[top,top]},
      {...good,topFiles:[{...top,bytes:9007199254740992}]},{...good,categories:[{category:"unknown",bytes:"12",fileCount:"1"}]}]){
      data=invalid;
      await assert.rejects(bridge.request("disk.analysis",args).result,/数据格式/);
    }
    data={snapshots:[snapshot]};
    assert.deepEqual(await bridge.request("disk.snapshots.list",{scanId:args.scanId}).result,data);
    data={snapshot,token:"confirmation"};
    assert.deepEqual(await bridge.request("disk.snapshots.prepareDelete",{scanId:args.scanId,snapshotId:snapshot.id}).result,data);
    await assert.rejects(bridge.request("disk.snapshots.prepareDelete",{scanId:args.scanId,snapshotId:"different"}).result,/数据格式/);
    data={deleted:true,path:snapshot.path};
    await assert.rejects(bridge.request("disk.snapshots.delete",{scanId:args.scanId,snapshotId:snapshot.id,token:"confirmation"}).result,/数据格式/);
  } finally { bridge.dispose(); }
});
