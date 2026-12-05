// Product DLL + wwwroot unchanged; real File ID, NTFS, Shell RecycleItem.
// Only synthetic GUID samples. Clipboard writes and Explorer calls are isolated.
import assert from 'node:assert/strict';
import { spawn, execFileSync } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import * as fs from 'node:fs/promises';
import { createRequire } from 'node:module';
import net from 'node:net';
import path from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url)), repo = path.resolve(here, '../..');
const { chromium } = createRequire(path.join(repo, 'web', 'package.json'))('playwright-core');
const [distribution, output, mode] = process.argv.slice(2);
if (!distribution || !output || (mode && mode !== '--preview-only'))
  throw Error('Usage: node tests/files-package/run.mjs <package directory> <new evidence directory> [--preview-only]');
const distro = path.resolve(distribution), evidence = path.resolve(output);
const pwsh = process.env.PILOT_PWSH || 'pwsh.exe', id = randomUUID().replaceAll('-', '');
const root = path.join(repo, 'artifacts/pilot6/file-fixtures', id);
const hostDir = path.join(root, 'host'), exe = path.join(hostDir, 'FolderLens.Pilot4Fixture.exe');
const proof = { id, started: new Date().toISOString(), package: distro,
  mode: mode ?? 'real-windows-recycle',
  scope: 'Unique GUID fixture files only; Clipboard and Explorer simulated; no Recycle Bin enumeration or clearing', steps: [] };
const ps = (script, args, timeout = 120_000) => execFileSync(pwsh, ['-NoProfile', '-File', path.join(here, script), ...args],
  { cwd: repo, encoding: 'utf8', windowsHide: true, timeout });
const exists = f => fs.access(f).then(() => true, () => false);
const h = async f => createHash('sha256').update(await fs.readFile(f)).digest('hex');
const readJson = async f => JSON.parse((await fs.readFile(f, 'utf8')).replace(/^\uFEFF/, ''));
const events = async () => fs.readFile(path.join(root, 'events.jsonl'), 'utf8')
  .then(s => s.trim().split(/\r?\n/).filter(Boolean).map(l => JSON.parse(l)))
  .catch(e => { if (e.code === 'ENOENT') return []; throw e; });
const collected = async kind => (await events()).filter(e => e.kind === kind).map(e => e.payload);
const port = async () => {
  const socket = net.createServer();
  await new Promise((yes, no) => socket.listen(0, '127.0.0.1', yes).once('error', no));
  const result = socket.address().port;
  await new Promise((yes, no) => socket.close(e => e ? no(e) : yes()));
  return result;
};
async function until(fn, label, duration = 15_000) {
  let e;
  const expiry = Date.now() + duration;
  while (Date.now() < expiry) {
    try { const result = await fn(); if (result) return result; }
    catch (error) { e = error; }
    await sleep(55);
  }
  throw Error('Timed out: ' + label, { cause: e });
}
function mark(name, details = {}) {
  proof.steps.push({ name, ...details });
  console.log('PASS ' + name);
}

await fs.mkdir(evidence, { recursive: false });
let proc, browser, page, fixture;
let exited = false;
const T = id => page.getByTestId(id);
const D = () => page.getByRole('dialog');
const focused = () => page.evaluate(() => document.activeElement?.textContent?.trim());
async function shot(name) {
  const target = path.join(root, 'qa-capture-' + name + '.png');
  await fs.writeFile(path.join(root, 'qa-capture-' + name + '.request'), id, { flag: 'wx' });
  await until(() => exists(target), 'native WebView2 capture ' + name);
  const capture = await fs.readFile(target);
  assert.equal(capture.subarray(0, 8).toString('hex'), '89504e470d0a1a0a');
  assert.equal(capture.subarray(12, 16).toString(), 'IHDR');
  const width = capture.readUInt32BE(16), height = capture.readUInt32BE(20);
  await fs.writeFile(path.join(evidence, name + '.png'), capture);
  const record = await until(async () => (await collected('native-capture')).find(e => e.name === name), 'capture metadata');
  assert.deepEqual([record.width, record.height, record.zoomFactor], [900, 600, 1.5]);
  assert.deepEqual([width, height], [record.width, record.height], 'unscaled full native WebView2 screenshot');
  (proof.captures ??= []).push({ name: name + '.png', width, height, method: 'CoreWebView2.CapturePreviewAsync' });
}
const inViewport = locator => locator.evaluate(el => {
  const r = el.getBoundingClientRect();
  return r.left >= -1 && r.top >= -1 && r.right <= innerWidth + 1 && r.bottom <= innerHeight + 1 && r.width > 0 && r.height > 0;
});
function leaf(kind) { return path.basename(fixture.files[kind]); }
function row(kind) { return T('disk-row').getByRole('button', { name: leaf(kind), exact: true }); }
async function scan(folder) {
  await T('disk-manual-path').fill(folder);
  await T('disk-scan-path').click();
  await until(async () => await T('disk-current-path').count() && (await T('disk-current-path').textContent()) === folder &&
    await T('disk-scan-path').isEnabled(), 'scan ' + folder);
}
async function menuKeyboard(kind) {
  await row(kind).press('Shift+F10');
  await T('disk-file-menu').waitFor();
}
async function focusButton(label) {
  await until(async () => await focused() === label, 'focus ' + label);
}
async function approval(title, confirmLabel, source, destination = null) {
  const dialog = D();
  await dialog.getByRole('heading', { name: title, exact: true }).waitFor();
  await focusButton('取消');
  const content = await dialog.innerText();
  assert.ok(content.includes(source), 'confirmation displays exact source');
  if (destination) assert.ok(content.includes(destination), 'confirmation displays exact destination');
  const confirm = dialog.getByRole('button', { name: confirmLabel, exact: true });
  const cancelButton = dialog.getByRole('button', { name: '取消', exact: true });
  assert.ok(await inViewport(confirm), 'confirm button fully in zoomed viewport');
  assert.ok(await inViewport(cancelButton), 'cancel fully in zoomed viewport');
  const labels = await Promise.all([cancelButton, confirm].map(control => control.evaluate(el => {
    const bounds = el.getBoundingClientRect(), text = document.createRange();
    text.selectNodeContents(el);
    const textBounds = text.getBoundingClientRect();
    return {
      text: el.textContent?.trim(),
      focused: document.activeElement === el,
      noClipping: el.scrollWidth <= el.clientWidth + 1 && el.scrollHeight <= el.clientHeight + 1 &&
        textBounds.left >= bounds.left && textBounds.right <= bounds.right &&
        textBounds.top >= bounds.top && textBounds.bottom <= bounds.bottom,
    };
  })));
  assert.deepEqual(labels, [{ text: '取消', focused: true, noClipping: true },
    { text: confirmLabel, focused: false, noClipping: true }]);
  (proof.confirmationLabels ??= []).push({ title, labels });
  return content;
}
async function approve(label) {
  await page.keyboard.press('Tab');
  await focusButton(label);
  await page.keyboard.press('Enter');
  await D().waitFor({ state: 'hidden' });
}
async function cancel(key = 'Escape') {
  await page.keyboard.press(key);
  await D().waitFor({ state: 'hidden' });
  await page.getByText(/已取消，未修改文件/).waitFor();
}

try {
  const setup = ps('Setup-Fixture.ps1', ['-Id', id, '-Distribution', distro]);
  await fs.writeFile(path.join(evidence, 'setup.txt'), setup);
  fixture = await readJson(path.join(root, 'fixture.json'));
  await fs.copyFile(path.join(root, 'fixture.json'), path.join(evidence, 'fixture.json'));
  const assets = ['desktop.html', ...(await fs.readdir(path.join(distro, 'wwwroot/assets'))).sort().map(name => 'assets/' + name)];
  proof.dllSHA256 = await h(path.join(distro, 'FolderLens.dll'));
  assert.equal(await h(path.join(hostDir, 'FolderLens.dll')), proof.dllSHA256, 'fixture loads exact packaged product DLL');
  proof.resources = {};
  for (const file of assets) {
    const key = 'wwwroot/' + file;
    const digest = await h(path.join(distro, key));
    assert.equal(await h(path.join(hostDir, key)), digest, 'fixture loads exact packaged ' + file);
    proof.resources[file] = digest;
  }
  const grantedPort = await port();
  proc = spawn(exe, [id], { cwd: hostDir, windowsHide: false, stdio: 'ignore', env: {
    ...process.env, WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS: '--remote-debugging-address=127.0.0.1 --remote-debugging-port=' + grantedPort,
  } });
  proc.once('exit', () => { exited = true; });
  proc.once('error', error => { proof.launchError = error.message; });
  const version = await until(async () => {
    if (exited || proof.launchError) return null;
    const res = await fetch('http://127.0.0.1:' + grantedPort + '/json/version');
    return res.ok ? res.json() : null;
  }, 'isolated WebView2 CDP', 25_000);
  browser = await chromium.connectOverCDP(version.webSocketDebuggerUrl);
  page = await until(() => browser.contexts().flatMap(c => c.pages()).find(p => p.url() === 'https://folderlens.example/desktop.html'),
    'release HTML inside native WebView2');
  page.setDefaultTimeout(9_000);
  proof.engine = version.Browser;
  await page.evaluate(() => {
    const capture = window.__fileQa = [];
    const append = e => { if (capture.length < 160) capture.push({ ms: Math.round(performance.now()), ...e }); };
    for (const eventName of ['keydown', 'click']) document.addEventListener(eventName, event => {
      const control = event.target?.closest?.('button');
      if (event.type === 'click' || ['Shift', 'F10', 'Enter', 'Escape', 'End', 'Home', 'ArrowDown', 'Tab'].includes(event.key))
        append({ kind: event.type, key: event.key, label: control?.textContent?.trim(),
          testId: control?.dataset?.testid, ariaDisabled: control?.getAttribute('aria-disabled'), disabled: control?.disabled });
    }, { capture: true });
    window.chrome.webview.addEventListener('message', event => {
      const response = event.data;
      append({ kind: 'bridge-response', status: response.kind, state: response.data?.state,
        scope: response.data?.kind, canPaste: response.data?.canPaste, error: response.kind === 'error' ? response.message : undefined });
    });
  });
  const actual = await until(async () => (await collected('native-view')).at(-1), 'actual native size and zoom');
  assert.deepEqual([actual.width, actual.height, actual.zoomFactor], [900, 600, 1.5]);
  const viewport = await until(async () => {
    const s = await page.evaluate(() => ({ width: innerWidth, height: innerHeight, devicePixelRatio }));
    return s.width < 740 && Math.abs(s.width * s.devicePixelRatio - actual.width) < 12 &&
      Math.abs(s.height * s.devicePixelRatio - actual.height) < 12 ? s : null;
  }, 'CSS dimensions consistent with native 150% zoom');
  mark('同一包的 DLL 与网页，原生客户区 900×600、WebView2 ZoomFactor 1.5', { actual, viewport });

  await T('home-memory').waitFor();
  await T('nav-disk').click();
  await scan(fixture.source);
  await menuKeyboard('recycle');
  assert.ok(await inViewport(T('disk-file-menu')), 'row context menu within native zoomed viewport');
  await focusButton('复制');
  await page.keyboard.press('ArrowDown');
  await focusButton('剪切');
  await page.keyboard.press('Escape');
  await T('disk-file-menu').waitFor({ state: 'hidden' });
  assert.equal(await row('recycle').evaluate(el => el === document.activeElement), true, 'escape returns to the same row');
  await menuKeyboard('recycle');
  await page.keyboard.press('End');
  await focusButton('移入回收站…');
  await page.keyboard.press('Enter');
  const recyclePreview = await approval('移入回收站', '移入回收站', fixture.files.recycle);
  assert.match(recyclePreview, /可还原.*非永久删除/);
  await shot('01-recycle-cancel-focus');
  await cancel('Enter');
  assert.ok(await exists(fixture.files.recycle));
  assert.equal((await collected('windows-recycle')).length, 0);
  mark('Shift+F10、方向键、End、Escape 与默认取消；普通回收取消不触碰样本');

  await row('same').click();
  await T('disk-copy-path').click();
  await until(async () => (await collected('fake-copy-path')).at(-1)?.path === fixture.files.same, 'isolated copy path');
  await T('disk-open-explorer').click();
  const explorer = await until(async () => (await collected('fake-explorer')).at(-1), 'isolated explorer');
  assert.deepEqual(explorer, { folder: fixture.source, selection: fixture.files.same });
  await T('disk-file-more').press('Space');
  await T('disk-file-menu').waitFor();
  assert.ok(await inViewport(T('disk-file-menu')));
  await page.keyboard.press('Home');
  await focusButton('复制');
  await page.keyboard.press('Enter');
  await until(async () => (await collected('fake-clipboard-put')).some(e => e.source === fixture.files.same && !e.move), 'clipboard copy');
  await scan(fixture.same);
  await T('disk-paste-current').click();
  await approval('粘贴到当前目录', '确认粘贴', fixture.files.same, fixture.same);
  const sameTarget = path.join(fixture.same, leaf('same'));
  assert.equal(await exists(sameTarget), false);
  await approve('确认粘贴');
  await row('same').waitFor();
  assert.equal(await h(sameTarget), await h(fixture.files.same));
  mark('详情菜单键盘复制、打开文件所在目录并选中（注入）；同卷粘贴真实保存完整字节', { sha256: await h(sameTarget) });

  await scan(fixture.source);
  await row('cross').click({ button: 'right' });
  await T('disk-file-menu').waitFor();
  assert.ok(await inViewport(T('disk-file-menu')));
  await T('disk-file-cut').click();
  await until(async () => (await collected('fake-clipboard-put')).some(e => e.source === fixture.files.cross && e.move), 'clipboard cut');
  const crossExpected = await h(fixture.files.cross), crossTarget = path.join(fixture.cross, leaf('cross'));
  await scan(fixture.cross);
  await T('disk-paste-current').click();
  const crossPreview = await approval('跨盘移动', '确认跨盘移动', fixture.files.cross, fixture.cross);
  assert.match(crossPreview, /先复制并核验.*源项移入源盘回收站.*不会立即腾出同等可用空间/s);
  await shot('02-cross-volume-confirm');
  await cancel();
  assert.ok(await exists(fixture.files.cross));
  assert.equal(await exists(crossTarget), false);
  mark('C→H 跨卷说明先复制核验、源盘回收站和不立即释放等量空间；取消不动两卷');
  if (!mode) {
    await T('disk-paste-current').click();
    await approval('跨盘移动', '确认跨盘移动', fixture.files.cross, fixture.cross);
    await approve('确认跨盘移动');
    await row('cross').waitFor();
    await page.getByText(/原件在 Windows 回收站/).waitFor();
    assert.equal(await h(crossTarget), crossExpected);
    assert.equal(await exists(fixture.files.cross), false);
    assert.ok((await collected('fake-clipboard-finish')).some(e => e.original === fixture.files.cross));
    mark('C→H 实际跨卷剪切：核验后目标完整、原件进入源卷 Windows 回收站', { sha256: crossExpected });

    await scan(fixture.source);
    await menuKeyboard('recycle');
    await page.keyboard.press('End');
    await page.keyboard.press('Enter');
    await approval('移入回收站', '移入回收站', fixture.files.recycle);
    await approve('移入回收站');
    await page.getByText(/已移到 Windows 回收站，可在回收站中选择还原/).waitFor();
    assert.equal(await exists(fixture.files.recycle), false);
    const recycled = await collected('windows-recycle');
    assert.equal(recycled.length, 1);
    assert.equal(recycled[0].original, fixture.files.recycle);
    assert.equal(recycled[0].succeeded, 1);
    assert.equal(recycled[0].skipped, 0);
    await shot('03-verified-recycle');
    mark('普通回收确认后仅本次指定样本确实进入 Windows 回收站，生产观察句柄匹配 NTFS File ID');
  }
  proof.ok = true;
} catch (error) {
  proof.ok = false;
  proof.error = error.stack;
  console.error(error);
  if (error.stdout) await fs.writeFile(path.join(evidence, 'setup-error.txt'), String(error.stdout));
  if (page) {
    try {
      proof.lastUI = (await page.locator('body').innerText({ timeout: 1_000 })).slice(-4_000);
      proof.webTrace = await page.evaluate(() => window.__fileQa);
      await shot('failure');
    }
    catch {}
  }
  process.exitCode = 1;
} finally {
  if (proc && !exited && proc.pid) {
    try {
      await fs.writeFile(path.join(root, 'qa-close.marker'), id, { flag: 'wx' });
      await until(() => exited, 'own host closed', 7_000);
    } catch { if (!exited) proc.kill(); }
  }
  try { await browser?.close(); } catch {}
  proof.hostExitCode = proc?.exitCode ?? null;
  try {
    const recorded = await events();
    const log = path.join(root, 'events.jsonl');
    if (await exists(log)) await fs.copyFile(log, path.join(evidence, 'host-events.jsonl')); // preserve exact 64-bit NTFS IDs
    if (await exists(path.join(root, 'qa-error.txt')))
      await fs.copyFile(path.join(root, 'qa-error.txt'), path.join(evidence, 'qa-error.txt'));
    proof.leftInWindowsRecycleBin = recorded.filter(e =>
      (e.kind === 'windows-recycle' && e.payload.succeeded === 1) || e.kind === 'fake-clipboard-finish')
      .map(e => e.payload.original);
    if (await exists(path.join(root, 'qa.marker'))) {
      const cleanup = ps('Cleanup-Fixture.ps1', ['-Id', id]);
      await fs.writeFile(path.join(evidence, 'cleanup.txt'), cleanup);
    }
    proof.cleanedLiveFixtures = true;
  } catch (error) {
    proof.cleanedLiveFixtures = false;
    proof.cleanupError = error.message;
    process.exitCode = 1;
  }
  proof.ended = new Date().toISOString();
  await fs.writeFile(path.join(evidence, 'result.json'), JSON.stringify(proof, null, 2));
  console.log('Evidence:', evidence);
}
