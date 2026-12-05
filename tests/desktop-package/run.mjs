// Drives only the shipped FolderLens.exe and a disposable local sample. No dev server, bundler or fake bridge.
import path from 'node:path';
import {tmpdir} from 'node:os';
import {fileURLToPath} from 'node:url';
import {randomUUID,createHash} from 'node:crypto';
import * as fs from 'node:fs/promises';
import net from 'node:net';
import {spawn,execFileSync} from 'node:child_process';
import {createRequire} from 'node:module';
import assert from 'node:assert/strict';
import {setTimeout as delay} from 'node:timers/promises';
const here=path.dirname(fileURLToPath(import.meta.url)), repo=path.resolve(here,'../..');
const {chromium}=createRequire(path.join(repo,'web/package.json'))('playwright-core');
const exe=path.resolve(process.argv[2]||path.join(repo,'release/FolderLens-Desktop-Pilot6-P2-02-win-x64-portable/FolderLens.exe'));
assert.equal(path.basename(exe).toLowerCase(),'folderlens.exe');
assert.match(await fs.readFile(path.join(path.dirname(exe),'folderlens-build.txt'),'utf8'),/4\.2\.7-preview\.6\.desktop\.6\s*\//u,
  'Select the published Pilot6 package; only that package uses the expected isolated QA data directory');
const stamp=randomUUID().replaceAll('-',''), report=path.resolve(process.argv[3]||path.join(repo,'artifacts/pilot6/packaged-'+stamp.slice(0,8)));
// Keep file fixtures outside the checked-out source tree: the product intentionally protects its own program/project.
const ownedBase=path.join(tmpdir(),'FolderLens-Pilot6-Desktop-Fixtures'), owned=path.join(ownedBase,stamp), fixture=path.join(owned,'样本');
const profileBase=path.join(process.env.LOCALAPPDATA,'FolderLens-Desktop-Pilot6-P2-02/test-profiles'), profile=path.join(profileBase,stamp);
const which=process.env.PILOT_PWSH||'pwsh.exe';
const port=async()=>{const s=net.createServer();await new Promise((res,rej)=>s.listen(0,'127.0.0.1',res).on('error',rej));const p=s.address().port;await new Promise(r=>s.close(r));return p;};
const hash=async file=>createHash('sha256').update(await fs.readFile(file)).digest('hex');
async function until(fn,ms=15000,label='condition'){const end=Date.now()+ms;let last;while(Date.now()<end){try{let x=await fn();if(x)return x;}catch(e){last=e;}await delay(120);}throw Error('Timed out: '+label+(last?' / '+last.message:''));}
let proc,cdp,page;const steps=[];
const prefs=path.join(profile,'ui-prefs.json'), placement=path.join(profile,'window-placement.json');
const emptyDotnetRoot=path.join(owned,'intentionally-absent-dotnet');
const webDark=()=>page.locator('html').evaluate(el=>el.classList.contains('dark'));
const proof={started:new Date().toISOString(),exe,exeSHA256:await hash(exe),hostSHA256:await hash(path.join(path.dirname(exe),'FolderLens.dll')),profile:stamp,steps};
const mark=(name,details={})=>{steps.push({name,...details});console.log('PASS '+name);};
const win=(action,more=[])=>JSON.parse(execFileSync(which,['-NoProfile','-File',path.join(here,'window.ps1'),'-OwnerPid',String(proc.pid),'-Exe',exe,'-Action',action,...more],{encoding:'utf8',windowsHide:true,timeout:22000}).trim());
async function boot(){
 const p=await port(), started=performance.now();const existing=await fs.access(path.join(profile,'space-baseline.bin')).then(()=>true,()=>false);
 proc=spawn(exe,['--acceptance-profile',stamp],{cwd:path.dirname(exe),windowsHide:false,stdio:'ignore',env:{...process.env,DOTNET_ROOT:emptyDotnetRoot,DOTNET_ROOT_X64:emptyDotnetRoot,WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS:'--remote-debugging-address=127.0.0.1 --remote-debugging-port='+p}});
 const metadata=await until(async()=>{if(proc.exitCode!==null)throw Error('EXE exited '+proc.exitCode);const r=await fetch('http://127.0.0.1:'+p+'/json/version');return r.ok&&r.json();},25000,'own WebView diagnostics');
 cdp=await chromium.connectOverCDP(metadata.webSocketDebuggerUrl);page=await until(()=>cdp.contexts().flatMap(c=>c.pages()).find(x=>x.url()==='https://folderlens.example/desktop.html'),15000,'packaged local page');
 page.setDefaultTimeout(10000);
 await page.getByRole('main',{name:'首页',exact:true}).waitFor();
 assert.equal(await page.getByTestId('nav-home').getAttribute('aria-current'),'page');
 assert.equal(await page.getByTestId('disk-manual-path').count(),0,'disk tool is not opened at launch');
 await page.getByTestId('home-memory').waitFor();
 await page.evaluate(()=>{window.__pilotQA=[];window.chrome.webview.addEventListener('message',e=>window.__pilotQA.push(e.data));});
 const checkScope=steps.length===0;
 const overviewReply=async(args,extra={})=>{
   const id=randomUUID();
   await page.evaluate(({id,args,extra})=>window.chrome.webview.postMessage({v:1,id,op:'home.overview',args,...extra}),{id,args,extra});
   return until(()=>page.evaluate(id=>window.__pilotQA.find(m=>m.id===id),id),8000,'home overview boundary');
 };
 const diskInfoReply=async(args,extra={})=>{
   const id=randomUUID();
   await page.evaluate(({id,args,extra})=>window.chrome.webview.postMessage({v:1,id,op:'disk.info',args,...extra}),{id,args,extra});
   return until(()=>page.evaluate(id=>window.__pilotQA.find(m=>m.id===id),id),8000,'disk shortcut boundary');
 };
 if(checkScope){
   assert.equal((await diskInfoReply({})).kind,'error','home must not be able to read any personal shortcut path');
   const overview=(await overviewReply({}));assert.equal(overview.kind,'ok');
   assert.deepEqual(Object.keys(overview.data).sort(),['drives','memory','windowsName']);
   assert.ok(overview.data.drives.length>=1 && overview.data.drives.length<=26);
   for(const d of overview.data.drives){
     assert.match(d.root,/^[A-Z]:\\$/u);
     assert.deepEqual(Object.keys(d).sort(),['freeBytes','isSystem','label','root','totalBytes']);
   }
   assert.equal(overview.data.drives.filter(d=>d.isSystem).length,1,'actual system volume is identified');
   assert.match(overview.data.memory.totalBytes,/^\d+$/u);
   assert.ok(Number.isInteger(overview.data.memory.usedPercent) && overview.data.memory.usedPercent<=100);
   assert.equal((await overviewReply({path:'C:\\'})).kind,'error');
   assert.equal((await overviewReply({},{extra:true})).kind,'error');
   assert.equal(await page.getByTestId('disk-row').count(),0);
   await page.getByTestId('home-scene-disk').click();
   const systemRoot=overview.data.drives.find(d=>d.isSystem).root;
   assert.equal(await page.getByTestId('disk-manual-path').inputValue(),systemRoot);
   await until(async()=>await page.getByTestId('disk-scan-system-empty').innerText()===('查看 '+systemRoot[0]+' 盘占用'),
     8000,'system selected on the blank card');
   assert.equal((await overviewReply({})).kind,'error');
   mark('real host default home exposes bounded read-only overview; rejects unknown fields and out-of-view requests; disk link only prefills');
   assert.equal((await diskInfoReply({path:fixture})).kind,'error');
   assert.equal((await diskInfoReply({},{extra:true})).kind,'error');
   const shortcuts=await diskInfoReply({});
   assert.equal(shortcuts.kind,'ok');
   assert.deepEqual(Object.keys(shortcuts.data).sort(),['fixedRoots','freeBytes','knownFolders','systemRoot','totalBytes']);
   const {fixedRoots,knownFolders}=shortcuts.data;
   assert.ok(fixedRoots.length>0 && fixedRoots.length<=26 && new Set(fixedRoots).size===fixedRoots.length &&
     fixedRoots.every(root=>/^[A-Z]:\\$/.test(root)));
   assert.ok(knownFolders.length<=3 && new Set(knownFolders.map(row=>row.kind)).size===knownFolders.length &&
     knownFolders.every(row=>['downloads','desktop','documents'].includes(row.kind) &&
       fixedRoots.includes(row.path.slice(0,3)) && row.path.length>3));
   const root=page.getByTestId('disk-shortcut-root').first();
   await root.click();assert.equal(await page.getByTestId('disk-manual-path').inputValue(),fixedRoots[0]);
   if(knownFolders.length){
     await page.getByTestId('disk-shortcut-'+knownFolders[0].kind).click();
     assert.ok(await page.getByTestId('disk-manual-path').inputValue()===knownFolders[0].path,
       'click only prefills the returned local personal folder');
     await page.getByTestId('disk-scan-prefill-empty').waitFor();
     assert.match(await page.getByTestId('disk-scan-system-empty').innerText(),/^改为查看 [A-Z] 盘占用$/);
   }
   assert.equal(await page.getByTestId('disk-progress').count()+await page.getByTestId('disk-current-path').count(),0);
   mark('real disk-only shortcut reply rejects home and arbitrary parameters; shortcut clicks only prefill',
     {fixedRootCount:fixedRoots.length,knownFolderCount:knownFolders.length});
 }else await page.getByTestId('nav-disk').click();
 await page.getByTestId('disk-manual-path').waitFor();
 await until(()=>page.getByTestId('disk-scan-system').isEnabled(),13000,'native system disk info');
 const native=win('info'), localRuntime=path.relative(path.dirname(exe),native.coreclr).toLowerCase();
 assert.ok(localRuntime==='coreclr.dll'||/^runtime[\\/]shared[\\/]microsoft\.netcore\.app[\\/][^\\/]+[\\/]coreclr\.dll$/.test(localRuntime),
   'CoreCLR must be loaded from the extracted package, not a global installation: '+native.coreclr);
 assert.equal(native.admin,false,'acceptance requires a standard user');assert.equal(await page.getByTestId('disk-row').count(),0);
 assert.equal(await page.getByTestId('disk-progress').count(),0);assert.equal(await page.getByTestId('disk-current-path').count(),0);
 assert.doesNotMatch(await page.locator('body').innerText(),/模拟写入|模拟回执|自适应视口|模拟净变化/);
 mark(existing?'restarted with empty view and saved baseline':'first launch empty, local UI, no automatic scan',{pid:proc.pid,dpi:native.dpi,coreclr:native.coreclr,standardUser:!native.admin,engine:metadata.Browser,url:page.url(),launchToReadyMs:Math.round(performance.now()-started)});
}
async function shutdown(){if(!proc)return;try{if(proc.exitCode===null){win('close'); await until(()=>proc.exitCode!==null,9000,'owned EXE exit');}}finally{if(proc.exitCode===null)proc.kill();try{await cdp?.close();}catch{}proc=null;cdp=null;page=null;}}
const T=id=>page.getByTestId(id);
async function waitRoot(){await until(async()=>await T('disk-current-path').count()&&await T('disk-current-path').innerText()===fixture&&await T('disk-row').count()===3,13000,'three real rows');}
async function scan(){await T('disk-manual-path').fill(fixture);await T('disk-scan-path').click();await waitRoot();}
async function screenshot(name){await page.screenshot({path:path.join(report,name+'.png'),animations:'disabled'});}
async function size(w,h){const v=win('size',['-Width',String(w),'-Height',String(h)]);const css=await until(async()=>{const d=await page.evaluate(()=>({w:innerWidth,h:innerHeight,scale:devicePixelRatio,overflow:document.documentElement.scrollWidth>innerWidth,nav:getComputedStyle(document.querySelector('nav')).flexDirection}));return Math.abs(d.w-w)<=2&&Math.abs(d.h-h)<=2&&d;},9000,'actual client '+w+'x'+h);assert.equal(css.overflow,false);return {...css,systemDpi:v.dpi};}
const textFile=async(name,bytes)=>{await fs.mkdir(path.dirname(name),{recursive:true});const f=await fs.open(name,'wx');try{await f.truncate(bytes);}finally{await f.close();}};
async function ownCleanup(base,leaf){
 if(!/^[0-9a-f]{32}$/i.test(leaf))throw Error('Invalid cleanup ID');
 let r;try{r=await fs.realpath(path.join(base,leaf));}catch(e){if(e.code==='ENOENT')return;throw e;}
 const root=await fs.realpath(base);if(!r.toLowerCase().startsWith(root.toLowerCase()+path.sep)||path.relative(root,r).toLowerCase()!==leaf.toLowerCase())throw Error('Refusing cleanup outside named fixture');
 await fs.rm(r,{recursive:true,force:false,maxRetries:8,retryDelay:350});
}
await fs.mkdir(report,{recursive:true});
try{
 assert.equal(await fs.access(profile).then(()=>true,()=>false),false);
 await textFile(path.join(fixture,'安装包样本.dat'),8*1048576);await textFile(path.join(fixture,'B','原始-7MiB.dat'),7*1048576);
 await textFile(path.join(fixture,'A','内层','原始-3MiB.dat'),3*1048576);
 await boot();const firstPid=proc.pid;const regular=await size(1280,800);
 const appearance=T('theme-toggle');assert.equal(await appearance.inputValue(),'system');
 for (const colorScheme of ['dark','light']) {
   await page.emulateMedia({colorScheme});
   await until(async()=>await webDark()===(colorScheme==='dark'),8000,'system resolves '+colorScheme);
 }
 mark('default system appearance responds to system theme changes');
 await T('nav-settings').click();await T('update-check').waitFor();
 const aboutReply=async(op,args,extra={})=>{
   const id=randomUUID();
   await page.evaluate(({id,op,args,extra})=>window.chrome.webview.postMessage({v:1,id,op,args,...extra}),{id,op,args,extra});
   return until(()=>page.evaluate(id=>window.__pilotQA.find(m=>m.id===id),id),8000,'settings boundary');
 };
 for(const id of ['settings-display','settings-ai','settings-about']) await T(id).waitFor();
 await until(async()=>await T('settings-current-version').innerText()==='4.2.7-preview.6',10000,'shipped version');
 assert.equal(await T('settings-data-directory').innerText(),'%LOCALAPPDATA%\\FolderLens-Desktop-Pilot6-P2-02\\test-profiles\\'+stamp);
 assert.equal(await T('settings-appearance').inputValue(),'system');
 assert.equal((await aboutReply('settings.about.get',{},{extra:true})).kind,'error');
 assert.equal((await aboutReply('settings.about.openDataDirectory',{path:fixture})).kind,'error');
 assert.ok(!(await T('update-status').allInnerTexts()).some(Boolean),'entering Settings must not show an update result');
 const updateReplies=()=>page.evaluate(()=>window.__pilotQA.filter(m=>m.data?.state==='unconfigured'&&
   Object.hasOwn(m.data,'currentVersion')&&Object.hasOwn(m.data,'canOpenReleasePage')));
 assert.equal((await updateReplies()).length,0);
 await T('update-check').click();await until(async()=>await T('update-status').innerText()==='未配置更新源',10000,'manual update result');
 assert.equal(await T('update-open-release').count(),0);
 const [update]=await updateReplies();assert.deepEqual(update?.data,{state:'unconfigured',currentVersion:'4.2.7-preview.6',
   latestVersion:null,notes:null,canOpenReleasePage:false});
 const unit=()=>T('size-unit-select');assert.equal(await unit().inputValue(),'binary');
 await unit().selectOption('decimal');
 await until(async()=>JSON.parse(await fs.readFile(prefs,'utf8')).sizeUnit==='decimal',8000,'unit setting saved by native host');
 const rejectPrefId=randomUUID();
 await page.evaluate(id=>window.chrome.webview.postMessage({v:1,id,op:'desktop.prefs.set',
   args:{sizeUnit:'binary',extra:'must reject'}}),rejectPrefId);
 await until(()=>page.evaluate(id=>window.__pilotQA.some(m=>m.id===id&&m.kind==='error'),rejectPrefId),8000,'native rejected unknown preference field');
 assert.equal(JSON.parse(await fs.readFile(prefs,'utf8')).sizeUnit,'decimal');
 await unit().selectOption('binary');
 await until(async()=>JSON.parse(await fs.readFile(prefs,'utf8')).sizeUnit==='binary',8000,'binary setting restored');
 await T('nav-disk').click();await T('disk-manual-path').waitFor();
 assert.equal((await aboutReply('settings.about.get',{})).kind,'error');
 assert.equal((await aboutReply('settings.about.openDataDirectory',{})).kind,'error');
 mark('real Settings shows native version and symbolic isolated data directory; rejects wrong view, parameters and envelope extras');
 mark('packaged default does not check automatically, reports unconfigured on manual RPC, and offers no external link');
 mark('native prefs accept sizeUnit only, persist the value and reject extra fields');
 // Native picker Cancel creates no scan. Picking the fixture starts the later scan with no extra web click.
 await T('disk-choose-folder').click();const dismissed=win('dismissPicker');await until(()=>T('disk-choose-folder').isEnabled());assert.equal(await T('disk-row').count(),0);
 await T('disk-manual-path').fill(' '+fixture+' ');
 assert.equal(await T('disk-scan-prefill-empty').innerText(),'扫描此位置');
 assert.equal(await T('disk-row').count(),0,'prefilling the empty state must not scan');
 await T('disk-scan-prefill-empty').click();await waitRoot();
 mark('blank-state primary target scans only the explicitly selected fixture; known location selection never scans');
 const baselinePageCount=await page.evaluate(()=>window.__pilotQA.filter(x=>x.data?.scanId).length);
 await T('disk-choose-folder').click();const chosen=win('pick',['-Fixture',fixture]);
 await until(()=>page.evaluate(n=>window.__pilotQA.filter(x=>x.data?.scanId).length>n,baselinePageCount),12000,'picking returns a freshly scanned page');await waitRoot();
 const rows=await T('disk-row').allInnerTexts();assert.match(rows[0],/安装包样本.dat[\s\S]*8\.00 MB/);assert.match(rows[1],/B[\s\S]*7\.00 MB/);assert.match(rows[2],/A[\s\S]*3\.00 MB/);
 assert.equal(await T('disk-row').first().locator('td[title="8,388,608 字节"]').count(),1);
 mark('real Windows folder picker: cancel does nothing, choosing scans immediately',{dialog:chosen.title,cancelDialog:dismissed.title});
 mark('ranking: largest file and largest child are distinct',{rows,regular});
 await screenshot('01-ranking-1280x800');
 await T('disk-compare').click();await T('disk-compare-panel').waitFor();await until(async()=>/尚未|记住|没有.*记录/.test(await T('disk-compare-panel').innerText()));await T('disk-ranking').click();
 await page.getByRole('button',{name:'A',exact:true}).click();await T('disk-enter').click();
 await until(async()=>(await T('disk-current-path').innerText())===path.join(fixture,'A'));await T('disk-up').click();await waitRoot();
 const sampleButton=page.getByRole('button',{name:'安装包样本.dat',exact:true}),sampleFile=path.join(fixture,'安装包样本.dat');
 await sampleButton.click();await T('disk-locate').click();
 await until(async()=>(await sampleButton.getAttribute('aria-current'))==='location',10000,'target is located in app');
 await waitRoot();assert.equal(await sampleButton.getAttribute('aria-pressed'),'true');
 assert.deepEqual(await T('disk-row').getByRole('button').all().then(async rows=>Promise.all(rows.map(r=>r.getAttribute('aria-label')))).then(names=>names.sort()),
   ['A','B','安装包样本.dat'].sort(),'locating keeps the whole containing directory');
 await T('disk-root').click();await page.getByRole('table',{name:'占用排行'}).waitFor();await waitRoot();
 mark('drilled down and up; located a data file in the full containing directory; returned to ranking');
 await page.getByRole('button',{name:'A',exact:true}).click();
 const toChild=performance.now();await T('disk-enter').click();await T('disk-cache-note').waitFor();
 assert.equal(await T('disk-current-path').innerText(),path.join(fixture,'A'));
 const uiCacheMs=Math.round(performance.now()-toChild);
 const refreshFixture=path.join(fixture,'A','刷新样本.dat');
 await textFile(refreshFixture,5);
 assert.equal(await T('disk-row').filter({hasText:'刷新样本.dat'}).count(),0,'the cached list reflects the observed scan');
 await T('disk-refresh').click();await T('disk-row').filter({hasText:'刷新样本.dat'}).waitFor();
 assert.equal(await T('disk-cache-note').count(),0);
 assert.equal(await T('disk-current-path').innerText(),path.join(fixture,'A'));
 await fs.unlink(refreshFixture); // exact synthetic file created above
 await T('disk-refresh').click();await T('disk-row').filter({hasText:'刷新样本.dat'}).waitFor({state:'hidden'});
 await T('disk-root').click();await waitRoot();
 await T('disk-types').click();await T('disk-category').filter({hasText:'其他'}).click();
 await T('disk-top-row').filter({hasText:'安装包样本.dat'}).getByTestId('disk-top-locate').click();
 await sampleButton.waitFor();
 await until(async()=>await sampleButton.getAttribute('aria-current')==='location',10000,'largest file scoped live locate');
 assert.equal(await T('disk-current-path').innerText(),fixture);
 await screenshot('01b-top-located');
 mark('cached drilldown and explicit local refresh, category filter, opaque Top-file ID resolves only to a revalidated row',{uiCacheMs});

 // The test process has no file-clipboard lease. No copy/cut/paste or real recycle is performed.
 const sourceBefore=await fs.stat(sampleFile), sampleHash=await hash(sampleFile);
 const recycleDialog=page.getByRole('dialog',{name:'移入回收站',exact:true});
 for(const [index,method] of ['button','Escape'].entries()){
   const prior=await page.evaluate(()=>window.__pilotQA.filter(m=>m.kind==='ok'&&m.data?.state==='cancelled'&&m.data.message==='已取消，未修改文件。').length);
   await sampleButton.click();
   if(index===0) await T('disk-file-more').click();
   else await sampleButton.press('Shift+F10');
   await T('disk-file-recycle').click();
   await recycleDialog.waitFor();
   assert.match(await recycleDialog.innerText(),/可还原.*非永久删除/);
   await recycleDialog.getByText(sampleFile,{exact:true}).waitFor();
   const cancel=recycleDialog.getByRole('button',{name:'取消',exact:true});
   assert.ok(await cancel.evaluate(el=>el===document.activeElement),'never focus the destructive default');
   if(method==='Escape') await page.keyboard.press('Escape');
   else await cancel.click();
   await recycleDialog.waitFor({state:'hidden'});
   await until(()=>page.evaluate(n=>window.__pilotQA.filter(m=>m.kind==='ok'&&m.data?.state==='cancelled'&&m.data.message==='已取消，未修改文件。').length===n+1,prior),
     10000,'native cancel acknowledgement');
   assert.equal(await hash(sampleFile),sampleHash);
   const after=await fs.stat(sampleFile);
   assert.equal(after.size,sourceBefore.size);
   assert.equal(after.mtimeMs,sourceBefore.mtimeMs);
   await waitRoot();
 }
 mark('real EXE: file details and keyboard menu each open a verified recycle offer, then cancel and keep the original',
   {methods:['button','Escape'],unchangedSHA256:sampleHash,noCopyCutPasteOrRecycleCommit:true});
 await T('disk-remember').click();await until(async()=>await T('disk-notice').count()&&/已记住/.test(await T('disk-notice').innerText()));
 const record=path.join(profile,'space-snapshots-v1.bin'),saved=await hash(record);
 assert.equal(await fs.access(path.join(profile,'space-baseline.bin')).then(()=>true,()=>false),false,'modern save does not overwrite a legacy file');
 await T('nav-temp').click();await T('temp-scan').waitFor();
 assert.equal(await T('nav-temp').getAttribute('aria-current'),'page');assert.equal(win('info').visibleWindows,1);
 assert.equal(await T('temp-row').count(),0);await T('nav-disk').click();await T('disk-compare').click();
 await T('disk-compare-panel').waitFor();
 const snapshots=()=>T('disk-snapshot-select');
 const firstSnapshot=await until(async()=>await snapshots().inputValue(),10000,'saved snapshot still selected after view change');
 assert.match(firstSnapshot,/^[0-9a-f]{32}$/);
 assert.equal(await hash(record),saved);
 mark('temp is in the main window, no automatic scan; disk snapshot is retained',{recordHash:saved});
 // Real small window and default-focus delete dialog before a restart; Esc must not write the library.
 const compact=await size(900,600);assert.notEqual(compact.nav,regular.nav);await T('theme-toggle').selectOption('dark');await until(()=>page.locator('html').evaluate(n=>n.classList.contains('dark')));
 const snapshotDialog=()=>page.getByRole('dialog',{name:'删除这条快照？'});
 await T('disk-snapshot-delete').click();await snapshotDialog().waitFor();
 assert.equal(await page.evaluate(()=>document.activeElement?.textContent?.trim()),'取消');await screenshot('02-compact-delete-dark');
 await page.keyboard.press('Escape');await snapshotDialog().waitFor({state:'hidden'});assert.equal(await hash(record),saved);
 assert.equal(await snapshots().inputValue(),firstSnapshot);
 mark('compact client, dark theme, cancel is default; Esc preserved the selected snapshot',{compact});
 await until(async()=>JSON.parse(await fs.readFile(prefs,'utf8')).theme==='dark',8000,'native theme file saved');
 const normal=win('info').bounds;
 await shutdown();await textFile(path.join(fixture,'A','新增-2MiB.dat'),2*1048576);
 await boot();assert.notEqual(proc.pid,firstPid);
 assert.deepEqual(win('info').bounds,normal,'restored normal window bounds without forcing a resize');
 await until(async()=>await T('theme-toggle').inputValue()==='dark'&&await webDark(),8000,'explicit dark restored before resize');
 await page.emulateMedia({colorScheme:'light'});assert.equal(await webDark(),true);
 mark('explicit dark and 900×600 normal placement persisted across EXE restart',{bounds:normal});
 await scan();
 await T('disk-compare').click();const panel=T('disk-compare-panel');await panel.waitFor();
 await until(async()=>await snapshots().inputValue()===firstSnapshot,10000,'same snapshot after EXE restart');
 await until(async()=>/\+2\.00 MB/.test(await panel.innerText()),10000,'positive canonical delta');
 const delta=await page.evaluate(()=>window.__pilotQA.flatMap(x=>x.data?.rows??[]).find(x=>x.name==='A'&&x.delta==='2097152'));
 assert.ok(delta);assert.equal(delta.before,'3145728');assert.equal(delta.after,'5242880');
 const row=await panel.getByRole('row').filter({hasText:/\+2\.00 MB/}).innerText();assert.match(row,/A/);await screenshot('03-restart-plus-2MiB');
 assert.equal(await panel.locator('td[title="+2,097,152 字节"]').count(),1);
 mark('exact change computed by native backend after full EXE restart',{row,before:delta.before,after:delta.after,delta:delta.delta});
 // A bad manual path cannot become a fake completed scan or replace the previous baseline.
 await T('disk-ranking').click();await T('disk-manual-path').fill(path.join(fixture,'并不存在'));await T('disk-scan-path').click();
 await T('disk-retry').waitFor();const err=await T('disk-notice').innerText();assert.equal(await hash(record),saved);
 assert.equal(await T('disk-current-path').innerText(),fixture);mark('nonexistent folder: retry available, previous successful result retained',{notice:err});
 await scan();await T('disk-remember').click();
 await until(async()=>await hash(record)!==saved);
 await T('disk-compare').click();await panel.waitFor();
 const snapshotIds=()=>snapshots().locator('option').evaluateAll(nodes=>nodes.map(node=>node.value).filter(Boolean));
 const ids=await until(async()=>{const list=await snapshotIds();return list.length===2&&list;},10000,'two selectable timestamps');
 assert.ok(ids.includes(firstSnapshot));
 const secondSnapshot=ids.find(id=>id!==firstSnapshot);
 await snapshots().selectOption(firstSnapshot);
 await until(async()=>/\+2\.00 MB/.test(await panel.innerText()),10000,'older snapshot keeps its exact delta');
 await snapshots().selectOption(secondSnapshot);
 await panel.getByText('没有发现占用变化。',{exact:true}).waitFor();
 assert.equal(await snapshots().inputValue(),secondSnapshot);
 assert.equal(await panel.getByRole('row').count(),0,'unchanged entries must not be reported as differences');
 assert.equal(await page.evaluate(id=>window.__pilotQA.some(m=>m.kind==='ok'&&m.data?.snapshotId===id&&
   m.data.state==='ready'&&m.data.rows.length===0),secondSnapshot),true,'verified native result belongs to the selected newer snapshot');
 await snapshots().selectOption(firstSnapshot);
 await until(async()=>/\+2\.00 MB/.test(await panel.innerText()),10000,'explicitly selected older snapshot for deletion');
 const beforeDelete=await hash(record);
 await T('disk-snapshot-delete').click();await snapshotDialog().waitFor();
 await snapshotDialog().getByRole('button',{name:'删除快照',exact:true}).click();
 await until(async()=>await hash(record)!==beforeDelete&&(await snapshotIds()).length===1,10000,'only selected snapshot removed');
 assert.deepEqual(await snapshotIds(),[secondSnapshot]);
 assert.equal(await snapshots().inputValue(),'','deleting does not silently switch the comparison');
 mark('two timestamps compare independently; confirmed deletion removes only the chosen snapshot');
 // A real directory tree provides enough work to observe cancellation; no timer or mocked backend.
 const tree=path.join(owned,'取消样本');await fs.mkdir(tree);
 await Promise.all(Array.from({length:16},async(_,d)=>{const dir=path.join(tree,'组-'+d);await fs.mkdir(dir);for(let i=0;i<250;i++)await fs.mkdir(path.join(dir,String(i)));}));
 await T('disk-ranking').click();await T('disk-manual-path').fill(tree);await T('disk-scan-path').click();
 await T('disk-cancel').waitFor();assert.equal(await page.getByRole('progressbar').getAttribute('aria-valuenow'),null);await T('disk-cancel').click();await T('disk-retry').waitFor();
 assert.match(await T('disk-notice').innerText(),/取消/);assert.equal(await T('disk-current-path').innerText(),fixture);
 await T('disk-retry').click();await until(async()=>await T('disk-current-path').innerText()===tree&&await T('disk-row').count()===16,20000,'retry completed actual tree');
 mark('cancelled an actual 4,000-directory traversal, retained old ranking; retry completed all 16 groups');
 await T('nav-startup').click();await T('startup-view').waitFor();
 await until(()=>page.evaluate(()=>window.__pilotQA.some(m=>m.kind==='ok' && Array.isArray(m.data?.rows) && Array.isArray(m.data?.notes))),25000,'read the actual startup inventory');
 assert.equal(win('info').visibleWindows,1);mark('startup inventory read in the main window; no changes submitted');
 await T('nav-network').click();await T('network-page').waitFor();
 const samples=await until(()=>page.evaluate(()=>{const a=window.__pilotQA.filter(m=>Array.isArray(m.data?.machineTrend)); if(a.length<2)return false;
 const s=a.at(-1).data;return {mode:s.mode,machineHasRates:typeof s.downBps==='number'&&typeof s.upBps==='number',trendLength:s.machineTrend.length,
   processRatesUnknown:s.rows.every(r=>r.upBps===null&&r.downBps===null),canRequestElevation:s.canRequestElevation,elevationReason:s.elevationReason??null};}),22000,'two passive machine readings');
 assert.equal(samples.mode,'tcp');assert.ok(samples.machineHasRates&&samples.processRatesUnknown);assert.equal(win('info').visibleWindows,1);
 assert.equal(samples.canRequestElevation,false,'isolated package must not offer elevation from its unprotected extraction location');
 if(samples.elevationReason!==null){
   assert.equal(samples.elevationReason,'untrustedLocation');
   await T('network-untrusted-location').waitFor();
 }
 assert.equal(await T('network-enable-rates').count(),0);
 await T('nav-disk').click();await T('disk-manual-path').waitFor();await delay(450);
 const n=await page.evaluate(()=>window.__pilotQA.filter(m=>Array.isArray(m.data?.machineTrend)).length);
 await delay(2200);assert.equal(await page.evaluate(()=>window.__pilotQA.filter(m=>Array.isArray(m.data?.machineTrend)).length),n);
 mark('passive Windows network sample, TCP-only process rates unknown; no second window, sampling stops on page exit',samples);
 await T('nav-settings').click();await unit().selectOption('decimal');
 await until(async()=>JSON.parse(await fs.readFile(prefs,'utf8')).sizeUnit==='decimal',8000,'decimal persisted before restart');
 await T('nav-disk').click();await T('disk-manual-path').waitFor();
 win('maximize');await until(()=>win('info').maximized,12000,'owned window maximized');
 await shutdown();
 const savedPlacement=JSON.parse(await fs.readFile(placement,'utf8'));
 assert.deepEqual(savedPlacement,{version:1,...normal,maximized:true});
 await boot();assert.equal(win('info').maximized,true,'maximized state retained on restart');
 win('restore');await until(()=>!win('info').maximized,12000,'owned window normal');
 assert.deepEqual(win('info').bounds,normal,'maximized launch preserves the normal restore rect');
 mark('maximized restart retained the earlier normal placement',{bounds:normal});
 await T('nav-settings').click();
 await until(async()=>await unit().inputValue()==='decimal',8000,'persisted decimal loaded after real EXE restart');
 assert.equal(await T('theme-toggle').inputValue(),'dark','size-only writes preserved appearance');
 mark('decimal preference and existing theme both restored after EXE restart');
 await shutdown();
 await fs.writeFile(placement,JSON.stringify({version:1,x:30000,y:30000,width:normal.width,height:normal.height,maximized:true}));
 await boot();const safe=win('info'),{bounds:b,work:w}=safe;
 assert.equal(safe.maximized,false);
 assert.ok(b.x>=w.x&&b.y>=w.y&&b.x+b.width<=w.x+w.width&&b.y+b.height<=w.y+w.height);
 assert.ok(Math.abs((b.x-w.x)*2+b.width-w.width)<=4&&Math.abs((b.y-w.y)*2+b.height-w.height)<=4);
 mark('offscreen saved rectangle falls back to centered normal window',{bounds:b,work:w});
 await shutdown();proof.ok=true;
}catch(e){
 proof.ok=false;proof.error=e.stack||e.message;console.error(proof.error);
 if(page)try{proof.failedView=await page.getByRole('main').getAttribute('aria-label',{timeout:2000});}catch{}
 process.exitCode=1;
}finally{
 try{await shutdown();}catch(e){proof.closeError=e.message;}
 try{await ownCleanup(ownedBase,stamp);await ownCleanup(profileBase,stamp);proof.fixtureAndProfileRemoved=true;}catch(e){proof.cleanupMessage=e.message;process.exitCode=1;}
 proof.ended=new Date().toISOString();await fs.writeFile(path.join(report,'package-e2e.json'),JSON.stringify(proof,null,2));console.log('Report:',report);
}
