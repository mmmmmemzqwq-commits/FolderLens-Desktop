// Integrated React -> trusted WebView bridge -> real coordinator and recognition -> harmless OS boundaries.
// Not a browser mock: the fixture host loads the release FolderLens.dll and wwwroot verbatim.
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import * as fs from 'node:fs/promises';
import {createRequire} from 'node:module';
import {randomUUID,createHash} from 'node:crypto';
import {spawn,execFileSync} from 'node:child_process';
import {setTimeout as sleep} from 'node:timers/promises';
import net from 'node:net';
import assert from 'node:assert/strict';
const here=path.dirname(fileURLToPath(import.meta.url)),repo=path.resolve(here,'../..');
const {chromium}=createRequire(path.join(repo,'web/package.json'))('playwright-core');
const distro=path.resolve(process.argv[2]||path.join(repo,'release/FolderLens-Desktop-Pilot6-P2-02-win-x64-portable'));
const evidence=path.resolve(process.argv[3]||path.join(repo,'artifacts/pilot6/modules-e2e'));
const pwsh=process.env.PILOT_PWSH||'pwsh.exe',id=randomUUID().replaceAll('-','');
const base=path.join(repo,'artifacts/pilot6/module-fixtures'),root=path.join(base,id),host=path.join(root,'host'),exe=path.join(host,'FolderLens.Pilot3Fixture.exe');
const profileBase=path.join(process.env.LOCALAPPDATA,'FolderLens-Desktop-Pilot6-P2-02/test-profiles');
const h=async f=>createHash('sha256').update(await fs.readFile(f)).digest('hex');
async function until(fn,label,limit=15000){let last;const end=Date.now()+limit;while(Date.now()<end){try{const x=await fn();if(x)return x;}catch(e){last=e;}await sleep(75);}throw Error('Timed out: '+label+(last?' / '+last.message:''));}
const freePort=async()=>{const s=net.createServer();await new Promise((ok,bad)=>s.listen(0,'127.0.0.1',ok).on('error',bad));const p=s.address().port;await new Promise(ok=>s.close(ok));return p;};
const events=async()=>fs.readFile(path.join(root,'events.txt'),'utf8').then(v=>v.trim().split(/\r?\n/)).catch(e=>{if(e.code==='ENOENT')return [];throw e});
const count=async kind=>(await events()).filter(v=>v===kind).length;
async function removeOwn(parent){
 const expected=path.join(parent,id);let real;try{real=await fs.realpath(expected);}catch(e){if(e.code==='ENOENT')return;throw e}
 const p=await fs.realpath(parent);if(path.relative(p,real)!==id||!/^[a-f0-9]{32}$/.test(id))throw Error('Refusing cleanup outside the unique test tree');
 await fs.rm(real,{recursive:true,force:false,maxRetries:8,retryDelay:300});
}
const proof={started:new Date().toISOString(),scope:'synthetic classified LocalAppData and Windows storage; in-memory startup and network; fixture-only recycle read and storage settings sink',steps:[]};
let proc=null,browser=null,page=null;
const T=s=>page.getByTestId(s);
const mark=(name,data={})=>{proof.steps.push({name,...data});console.log('PASS '+name)};
const windowAction=(a,more=[])=>JSON.parse(execFileSync(pwsh,['-NoProfile','-File',path.join(repo,'tests/desktop-package/window.ps1'),'-OwnerPid',String(proc.pid),'-Exe',exe,'-Action',a,...more],{encoding:'utf8',timeout:22000,windowsHide:true}).trim());
const shot=async name=>page.screenshot({path:path.join(evidence,name+'.png'),animations:'disabled'});
const labels={disk:'磁盘占用',temp:'深度清理',startup:'开机启动',network:'网络占用',uninstall:'软件卸载'};
const localData=path.join(root,'Fixture Local'),data=path.join(localData,'Temp'),nested=path.join(data,'child','nested');
const restorePath=path.join(nested,'可还原.tmp'),purgePath=path.join(data,'可删除.tmp');
const windows=path.join(root,'Fixture Windows'),chromeData=path.join(localData,'Google','Chrome','User Data'),browserDir=path.join(chromeData,'Default');
const extraProfileFiles=[
 [path.join(chromeData,'Profile 55','Code Cache','js','f_profile55'),43],
 [path.join(chromeData,'Profile 0','GPUCache','f_profile0'),53],
 [path.join(chromeData,'Profile 55','Code Cache','Cookies-journal'),1901],
 [path.join(chromeData,'Profile 1.5','GPUCache','f_non_profile'),1902],
];
const protectedFiles={
 crash:path.join(localData,'CrashDumps','样本崩溃.dmp'),
 cache:path.join(browserDir,'Cache','Cache_Data','f_000002'),
 history:path.join(browserDir,'History'),
 young:path.join(data,'刚写入.tmp'),
 fourDays:path.join(data,'四天日志.log'),
 ignored:path.join(data,'ignored','忽略.txt'),
};
const measuredFiles=[
 path.join(windows,'SoftwareDistribution','Download','fixture.update'),
 path.join(windows,'ServiceProfiles','NetworkService','AppData','Local','Microsoft','Windows','DeliveryOptimization','Cache','fixture.delivery'),
];
const facts=async files=>Promise.all(files.map(async f=>{const s=await fs.stat(f);return {sha256:await h(f),bytes:s.size,mtime:s.mtimeMs};}));
const assertUnchanged=async (files,before)=>assert.deepEqual(await facts(files),before,'read-only fixture data changed');
async function treeFacts(scope){
 const tree=[];
 async function visit(directory){
   const children=(await fs.readdir(directory,{withFileTypes:true})).sort((a,b)=>a.name.localeCompare(b.name));
   for(const child of children){
     const absolute=path.join(directory,child.name),relative=path.relative(scope,absolute);
     if(child.isDirectory()){tree.push({relative,dir:true});await visit(absolute);}
     else{assert.ok(child.isFile(),'unexpected non-file in private fixture');tree.push({relative,...(await facts([absolute]))[0]});}
   }
 }
 await visit(scope);return tree;
}
const exists=f=>fs.access(f).then(()=>true,()=>false);
const nav=async key=>{await T('nav-'+key).click();await page.getByRole('main',{name:labels[key],exact:true}).waitFor();assert.equal(await T('nav-'+key).getAttribute('aria-current'),'page');};
const row=(id,name)=>T(id).filter({hasText:name});
const modal=async(test,label)=>{await T(test).click();const d=page.getByRole('dialog');await d.waitFor();await until(()=>page.evaluate(()=>document.activeElement?.textContent?.trim()==='取消'),'Cancel is focused');return d.getByRole('button',{name:label,exact:true})};
async function oneWindow(){assert.equal(windowAction('info').visibleWindows,1,'a migrated page must not create another top-level window');}
await fs.mkdir(evidence,{recursive:true});
try{
 assert.equal(await exists(root),false);const setup=execFileSync(pwsh,['-NoProfile','-File',path.join(here,'Setup-Fixture.ps1'),'-Id',id,'-Distribution',distro],{cwd:repo,encoding:'utf8',windowsHide:true,timeout:120000});await fs.writeFile(path.join(evidence,'setup.txt'),setup);
 for(const [fixture,size] of extraProfileFiles){
   await fs.mkdir(path.dirname(fixture),{recursive:true});await fs.writeFile(fixture,Buffer.alloc(size,0x42),{flag:'wx'});
   const old=new Date(Date.now()-9*86400000);await fs.utimes(fixture,old,old);
 }
 proof.dllSHA256=await h(path.join(distro,'FolderLens.dll'));assert.equal(await h(path.join(host,'FolderLens.dll')),proof.dllSHA256);
 proof.resources={};for(const rel of ['desktop.html',...(await fs.readdir(path.join(distro,'wwwroot/assets'))).map(f=>'assets/'+f)]){
 const hash=await h(path.join(distro,'wwwroot',rel));assert.equal(await h(path.join(host,'wwwroot',rel)),hash);proof.resources[rel]=hash;}
 const port=await freePort();proc=spawn(exe,[id],{cwd:host,windowsHide:false,stdio:'ignore',env:{...process.env,WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS:'--remote-debugging-address=127.0.0.1 --remote-debugging-port='+port}});
 const version=await until(async()=>{if(proc.exitCode!==null)throw Error('fixture exited '+proc.exitCode);const r=await fetch('http://127.0.0.1:'+port+'/json/version');return r.ok&&r.json()},'test WebView',24000);browser=await chromium.connectOverCDP(version.webSocketDebuggerUrl);
 page=await until(()=>browser.contexts().flatMap(c=>c.pages()).find(p=>p.url()==='https://folderlens.example/desktop.html'),'real local host');
 page.setDefaultTimeout(9000);await T('home-memory').waitFor();const sz=windowAction('size',['-Width','900','-Height','600']);await until(()=>page.evaluate(()=>Math.abs(innerWidth-900)<3),'900 by 600');assert.equal(sz.admin,false);await oneWindow();
 assert.equal(await count('startup.read')+await count('network.read'),0);mark('普通权限、同一发布 DLL 和本地网页；首页不读取启动项、不启动网络采样',{dpi:sz.dpi,engine:version.Browser});
 await page.evaluate(()=>{
   window.__modulesQa=[];
   window.chrome.webview.addEventListener('message',e=>{
     if(e.data?.kind!=='ok')return;
     const value=e.data.data;
     if(value?.groups||value?.batch||value?.rows?.some(row=>row.modern)||value?.opened===true)window.__modulesQa.push(value);
   });
 });
 // Requests with an invalid scope or unsupported payload must not reach even our fixture sinks.
 async function raw(op,args) { return page.evaluate(({op,args})=>new Promise((done,reject)=>{
   const port=window.chrome.webview,id=crypto.randomUUID(),timer=setTimeout(()=>{port.removeEventListener('message',on);reject(Error('no reply'))},3500);
   function on(e){if(e.data.id!==id)return;clearTimeout(timer);port.removeEventListener('message',on);done(e.data)}
   port.addEventListener('message',on);port.postMessage({v:1,id,op,args});
 }),{op,args});}
 async function denied(op,args){assert.equal((await raw(op,args)).kind,'error');}
 await denied('startup.list',{});await denied('native.open',{module:'network'});assert.equal(await count('startup.read'),0);
 const filesToKeep=[...Object.values(protectedFiles),...extraProfileFiles.map(([fixture])=>fixture)],protectedBefore=await facts(filesToKeep),measuredBefore=await facts(measuredFiles),windowsBefore=await treeFacts(windows);
 const settingsEvent='temp.system.settings:ms-settings:storagesense';
 await denied('temp.system.stats',{});await denied('temp.system.settings',{});
 assert.equal(await count('temp.system.stats')+await count(settingsEvent),0);
 await nav('temp');await T('temp-page').waitFor();await oneWindow();
 assert.equal(await T('temp-row').count(),0);
 assert.equal(await T('temp-section-l1').textContent(),'日常与软件清理');
 assert.equal(await T('temp-section-l2').textContent(),'系统深度瘦身');
 await T('temp-section-l2').click();
 await until(async()=>await T('temp-system-row').count()===2,'automatically show only synthetic update cache estimates');
 assert.equal(await count('temp.system.stats'),1,'opening L2 must read the fixed system metadata exactly once');
 assert.equal(await count(settingsEvent),0,'opening L2 must not launch settings');
 assert.equal(await T('temp-stage').count()+await T('temp-purge').count(),0);
 await denied('temp.system.stats',{path:windows});await denied('temp.system.settings',{target:'ms-settings:appsfeatures'});
 await denied('temp.system.delete',{});assert.equal(await count('temp.system.stats'),1);assert.equal(await count(settingsEvent),0);
 assert.equal(await page.locator('[data-testid="temp-system-row"][data-category="recycle"]').count(),0);
 const systemReply=await until(()=>page.evaluate(()=>window.__modulesQa.find(x=>x.groups?.some(g=>g.category==='recycle'))),'system wire reply');
 assert.deepEqual(Object.keys(systemReply),['groups']);
 const systemGroups=Object.fromEntries(systemReply.groups.map(g=>[g.category,g]));
 assert.deepEqual(Object.keys(systemGroups).sort(),['deliveryOptimization','recycle','windowsUpdate']);
 for(const [key,expected] of Object.entries({recycle:'3000123',deliveryOptimization:'291',windowsUpdate:'503'})){
   const g=systemGroups[key];
   assert.deepEqual(Object.keys(g).sort(),['bytes','category','quality','reason','riskMeta','sourcePath']);
   assert.deepEqual(Object.keys(g.riskMeta).sort(),['localImpact','localRecommendation','localWhatIsIt','localWhyRisk','minRisk','reversible']);
   assert.equal(g.riskMeta.reversible,'readonly','risk details must not confer system mutation authority');
   assert.equal(g.riskMeta.minRisk,key==='recycle'?'high':'medium');
   for(const field of ['localImpact','localRecommendation','localWhatIsIt','localWhyRisk'])
     assert.match(g.riskMeta[field],/^[^\r\n]{1,1024}$/u);
   assert.equal(g.bytes,expected);assert.equal(g.quality,'complete');
   if(key==='recycle') assert.equal(g.sourcePath,null);
   else assert.ok(g.sourcePath.startsWith(windows+path.sep),'size came from outside the private Windows fixture');
 }
 assert.equal(await count('temp.system.stats'),1);assert.equal(await count(settingsEvent),0);
 assert.equal(await T('temp-check').count()+await T('temp-stage').count()+await T('temp-purge').count(),0,'L2 exposes selection or deletion');
 await assertUnchanged(measuredFiles,measuredBefore);assert.deepEqual(await treeFacts(windows),windowsBefore);
 await T('temp-system-settings').click();await until(async()=>await count(settingsEvent)===1,'fixed storage settings fixture sink');
 await page.getByText('已请求打开 Windows 存储感知。',{exact:true}).waitFor();await oneWindow();
 await assertUnchanged(measuredFiles,measuredBefore);assert.deepEqual(await treeFacts(windows),windowsBefore);
 await shot('00-temp-system-readonly');
 mark('L2 自动读取固定只读状态，只展示两类更新缓存，不打开设置；拒绝自带路径、目标及删除动作，存储感知只到测试接收端',{
   recycleBytes:systemGroups.recycle.bytes,deliveryBytes:systemGroups.deliveryOptimization.bytes,updateBytes:systemGroups.windowsUpdate.bytes});
 await T('temp-section-l1').click();assert.equal(await T('temp-row').count(),0);
 await T('temp-recovery').click();await until(()=>T('temp-restore').count(),'direct access to recovery');assert.equal(await T('temp-row').count(),0);
 await T('temp-preview').click();assert.equal(await T('temp-row').count(),0);
 const age=T('temp-age-days'),group=k=>page.locator(`[data-testid="temp-group"][data-category="${k}"]`);
 assert.equal(await age.inputValue(),'1');
 await denied('temp.scan',{ageDays:2});
 await age.selectOption('3');assert.equal(await T('temp-row').count(),0,'changing age must not start a scan');
 async function expandCacheGroups(){
   await T('temp-overview').waitFor();assert.equal(await T('temp-row').count(),0,'file details collapse by default');
   for(const item of await T('temp-group').all()) await item.getByTestId('temp-group-toggle').click();
 }
 await T('temp-scan').click();await expandCacheGroups();await row('temp-row','四天日志.log').waitFor();assert.equal(await T('temp-row').count(),4);
 await age.selectOption('7');assert.equal(await T('temp-row').count(),0,'age invalidates the prior preview');
 await T('temp-scan').click();await expandCacheGroups();
 await until(async()=>(await T('temp-row').count())===3,'two old Temp files and one old crash dump');
 const trow=n=>row('temp-row',n),choose=n=>trow(n).getByRole('button',{name:n,exact:true}).click();
 const checked=()=>page.locator('[data-testid="temp-check"]:checked').count();
 const chrome=page.locator('[data-testid="temp-running-group"][data-category="chromeCache"]'),user=group('userTemp'),crash=group('crashDumps');
 await chrome.waitFor();
 assert.match(await chrome.getByTestId('temp-browser-running-guidance').innerText(),/后台运行.*完全关闭.*重新扫描/s);
 const chromeSummary=await until(()=>page.evaluate(()=>window.__modulesQa.find(x=>x.groups?.some(g=>g.category==='chromeCache'))?.groups.find(g=>g.category==='chromeCache')),'classified Chromium aggregate');
 assert.deepEqual([chromeSummary.sourcePath,chromeSummary.bytes,chromeSummary.eligibleCount,chromeSummary.canStage],[chromeData,'407',0,false]);
 assert.equal(chromeSummary.blockedByRunning,true);
 assert.match(chromeSummary.assessId,/^[a-f0-9]{32}$/u);
 await denied('temp.prepare',{action:'stage',ids:[chromeSummary.assessId]});
 assert.equal(await chrome.getByTestId('temp-check').count()+await chrome.getByTestId('temp-group-select').count(),0);
 assert.equal(await trow('f_000002').count()+await trow('History').count()+await trow('忽略.txt').count()+
   await trow('f_profile55').count()+await trow('f_profile0').count()+await trow('f_non_profile').count(),0);
 assert.equal(await checked(),0,'scanning must not check any file');
 await choose('可还原.tmp');assert.ok(await T('temp-stage').isDisabled());
 await user.getByTestId('temp-group-select').click();assert.equal(await checked(),2);
 assert.equal(await crash.getByTestId('temp-check').isChecked(),false,'group select crossed into CrashDumps');
 await user.getByTestId('temp-group-select').uncheck();assert.equal(await checked(),0);assert.ok(await T('temp-stage').isDisabled());
 for(const name of ['可还原.tmp','可删除.tmp'])await trow(name).getByRole('checkbox').check();
 const wanted=await h(restorePath),purgeWanted=await h(purgePath);await modal('temp-stage','确认暂存');
 await page.getByRole('dialog').getByText('先移入安全暂存区（可还原），确认无误后再彻底删除才能腾出空间。',{exact:true}).waitFor();
 await page.keyboard.press('Escape');assert.ok(await exists(restorePath)&&await exists(purgePath));
 await (await modal('temp-stage','确认暂存')).click();await until(async()=>!(await exists(restorePath))&&!(await exists(purgePath)),'both selected sandbox files moved');
 await page.getByText(/已安全移入暂存区.*成功 2.*尚未释放磁盘空间/).waitFor();
 await page.getByText('再次扫描可查看当前可暂存的文件。',{exact:true}).waitFor();
 assert.equal(await T('temp-row').count(),0,'stage retires the stale grouped result');
 await assertUnchanged(filesToKeep,protectedBefore);await shot('01-temp-staged');
 await T('temp-stage-open-recovery').click();await until(async()=>await T('temp-row').count()===2,'guide opens existing recovery without a mutation');
 assert.equal(await checked(),0);assert.ok(await T('temp-restore').isDisabled()&&await T('temp-purge').isDisabled());
 assert.ok(!(await exists(restorePath))&&!(await exists(purgePath)));
 mark('L1：默认不扫描、不勾选；年龄改为三天才出现四天日志；浏览器运行时只统计；分类勾选不跨组，确认才移动两份且撤销旧预览');
 await nav('disk');await nav('temp');await T('temp-recovery').click();await until(async()=>await T('temp-row').count()===2,'staged files across navigation');
 await fs.writeFile(restorePath,'simulated name conflict',{flag:'wx'});
 await choose('可还原.tmp');await T('temp-detail').waitFor();
 assert.equal(await checked(),0);assert.ok(await T('temp-restore').isDisabled()&&await T('temp-purge').isDisabled(),'row highlight authorizes neither action');
 await T('temp-recovery-all-check').click();assert.equal(await checked(),2);
 await T('temp-recovery-clear-all').click();assert.equal(await checked(),0);
 await T('temp-recovery-select-all').click();assert.equal(await checked(),2);
 const confirmRestore=await modal('temp-restore','确认还原');
 assert.match(await page.getByRole('dialog').innerText(),/还原所选 2 个暂存副本.*原位置已有同名文件时跳过/s);
 await confirmRestore.click();
 await T('temp-restore-result').filter({hasText:'还原完成 · 成功 1 / 跳过 1'}).waitFor();
 assert.equal(await h(purgePath),purgeWanted);
 assert.equal(await fs.readFile(restorePath,'utf8'),'simulated name conflict');
 await T('temp-restore-skips').click();
 await page.getByText(/目标已存在.*不覆盖/).first().waitFor();
 assert.equal(await page.getByText('可删除.tmp · 成功',{exact:true}).count(),0,'other successful items do not appear in the skipped view');
 await T('temp-list').click();await until(async()=>await T('temp-row').count()===1,'only conflicted copy remained staged');
 assert.equal(await checked(),0,'refresh requires new explicit selection');
 await fs.rename(restorePath,path.join(data,'我新建的冲突.txt'));
 await fs.rmdir(nested);await fs.rmdir(path.join(data,'child'));assert.equal(await exists(nested),false);
 await trow('可还原.tmp').getByRole('checkbox').check();await(await modal('temp-restore','确认还原')).click();
 await until(()=>exists(restorePath),'restored only under a verified recreated nested parent');assert.equal(await h(restorePath),wanted);
 await T('temp-restore-result').filter({hasText:'还原完成 · 成功 1 / 跳过 0'}).waitFor();
 const purgeExtra=path.join(data,'批量永久删除.tmp');
 await fs.writeFile(purgeExtra,Buffer.alloc(79,0x42),{flag:'wx'});
 const old=new Date(Date.now()-9*24*60*60*1000);await fs.utimes(purgeExtra,old,old);
 assert.equal((await fs.stat(purgePath)).size,1209,'original purge fixture preserves its exact bytes');
 await T('temp-preview').click();await T('temp-scan').click();await expandCacheGroups();await trow('批量永久删除.tmp').waitFor();
 assert.equal(await checked(),0);
 await trow('可删除.tmp').getByRole('checkbox').check();await trow('批量永久删除.tmp').getByRole('checkbox').check();
 await(await modal('temp-stage','确认暂存')).click();
 await T('temp-stage-open-recovery').click();await until(async()=>await T('temp-row').count()===2,'two new staging copies');
 const stagedFiles=path.join(localData,'FolderLens-Desktop-Pilot6-P2-02','Recovery-v1');
 const afterStage=await treeFacts(stagedFiles);
 await T('temp-recovery-select-all').click();await modal('temp-purge','确认永久删除');await page.keyboard.press('Escape');
 await until(async()=>await T('temp-purge').isEnabled(),'cancel returns without purging');
 assert.deepEqual(await treeFacts(stagedFiles),afterStage,'cancelling purge has no disk effect');
 const confirmPurge=await modal('temp-purge','确认永久删除');
 assert.match(await page.getByRole('dialog').innerText(),/永久删除所选 2 个暂存副本.*不进入回收站，不可还原/s);
 await confirmPurge.click();await T('temp-processing').waitFor();const result=await T('temp-processing').innerText();assert.match(result,/成功 2/);
 const net=await T('temp-space-delta').innerText();assert.match(net,/净变化/);assert.ok(!(await exists(purgePath))&&!(await exists(purgeExtra)));
 const receipt=await until(()=>page.evaluate(()=>window.__modulesQa.find(x=>x.batch?.action==='purge')?.batch),'purge receipt');
 assert.deepEqual(receipt.items.map(({name,bytes,status})=>({name,bytes,status})).sort((a,b)=>a.bytes.localeCompare(b.bytes)),
   [{name:'可删除.tmp',bytes:'1209',status:'success'},{name:'批量永久删除.tmp',bytes:'79',status:'success'}]);
 assert.equal(receipt.selectedBytes,'1288');
 assert.ok(receipt.deltaBytes===null?receipt.measurementNote?.length:/^-?\d+$/.test(receipt.deltaBytes));
 await assertUnchanged(filesToKeep,protectedBefore);await assertUnchanged(measuredFiles,measuredBefore);assert.deepEqual(await treeFacts(windows),windowsBefore);
 await shot('02-temp-purge');mark('暂存引导只打开清单；统一全选和批量还原包含同名跳过；跳转只显示本批跳过项；单条原位还原 SHA-256 一致；取消永久删除无变更，再确认只删除两个所选的暂存副本',
   {originalBytes:923,purgedLogicalBytes:1288,deltaBytes:receipt.deltaBytes,measurementNote:receipt.measurementNote});
 await nav('startup');await T('startup-view').waitFor();await until(async()=>await T('startup-row').count()===2,'two in-memory startup entries');await oneWindow();
 const srow=n=>row('startup-row',n);await srow('未识别样本').click();await T('startup-settings').waitFor();assert.equal(await T('startup-toggle').count(),0);assert.match(await T('startup-detail').innerText(),/未核实/);
 await srow('样本托盘').click();await modal('startup-toggle','确认关闭自启');await page.keyboard.press('Escape');assert.equal(await count('startup.apply'),0);
 await fs.writeFile(path.join(root,'simulate-mismatch'),'1',{flag:'wx'});await(await modal('startup-toggle','确认关闭自启')).click();
 await until(async()=>(await count('startup.apply'))===1,'mismatch written only in memory');await T('startup-result').waitFor();const mismatch=await T('startup-result').innerText();
 assert.match(mismatch,/未|仍|不一致/);assert.doesNotMatch(mismatch,/已确认关闭|已核实关闭/);
 await fs.rename(path.join(root,'simulate-mismatch'),path.join(root,'mismatch-finished'));await T('startup-refresh').click();await until(async()=>await T('startup-row').count()===2&&await T('startup-refresh').isEnabled(),'refresh after mismatch');
 await srow('样本托盘').click();await modal('startup-toggle','确认关闭自启');await shot('03-startup-confirm');await page.getByRole('dialog').getByRole('button',{name:'确认关闭自启',exact:true}).click();
 await until(async()=>await count('startup.apply')===2,'sample setting written');await until(async()=>await T('startup-toggle').isVisible()&&(await T('startup-toggle').innerText()).includes('开启'),'observed Disabled state');
 assert.ok(await count('startup.read')>=4);assert.equal(await count('settings'),0);mark('开机启动：未知项不可改，取消零写入；模拟写入但读回仍开，没有误报；第二次样本变更读回为关闭');
 // Preserve the preceding classic-only regression, then ask the same release
 // bridge to read three synthetic modern observations (no runtime enumeration).
 await fs.writeFile(path.join(root,'enable-modern-startup'),'1',{flag:'wx'});
 await T('startup-refresh').click();await until(async()=>await T('startup-row').count()===5,'five classic and modern startup entries');
 const modern=await until(()=>page.evaluate(()=>window.__modulesQa.find(value=>value.rows?.filter(row=>row.modern).length===3)?.rows
   .filter(row=>row.modern)),'projected modern startup inventory');
 assert.deepEqual(modern.map(r=>r.modern.kind).sort(),['msix','service','task']);
 assert.ok(modern.every(r=>/^[a-f0-9]{32}$/.test(r.id)&&!r.canChange&&r.reason));
 const m=Object.fromEntries(modern.map(r=>[r.modern.kind,r]));
 assert.equal(m.msix.status,'unknown','manifest default is not an observed active or disabled state');
 const sourceFilter=T('startup-source-filter'),stateFilter=T('startup-state-filter'),search=T('startup-search');
 const filtered=async(n,label)=>until(async()=>await T('startup-row').count()===n,label);
 const readsBeforeFilters=await count('startup.read'),writesBeforeModern=await count('startup.apply.attempt');
 await sourceFilter.selectOption('classic');await filtered(2,'classic source filter');
 await sourceFilter.selectOption('all');await stateFilter.selectOption('readonly');await filtered(4,'read-only state filter');
 await sourceFilter.selectOption('task');await filtered(1,'intersection of source and read-only state');
 await stateFilter.selectOption('disabled');await page.getByText('没有匹配的启动项。',{exact:true}).waitFor();
 await stateFilter.selectOption('enabled');await filtered(1,'enabled task filter');await stateFilter.selectOption('readonly');
 await search.fill('does-not-match');await page.getByText('没有匹配的启动项。',{exact:true}).waitFor();
 await search.fill('archivefixture');await filtered(1,'case-insensitive task path search');
 assert.equal(await count('startup.read'),readsBeforeFilters,'filters unexpectedly performed a native reread');
 assert.deepEqual(await raw('startup.settings',{id:m.task.id}).then(reply=>reply.data),{id:m.task.id,opened:false},
   'an unselected row opened a handoff');

 const cases=[
   ['task','archivefixture','任务计划程序','taskschd.msc',/任务路径.*QA.*ArchiveFixture/s,/开机.*登录/s,/QA Signed Publisher/],
   ['service','qafixtureservice','Windows 服务','services.msc',/服务名.*QAFixtureService/s,/自动（延迟）/,/QA Signed Publisher/],
   ['msix','qa package publisher','Windows 启动设置','ms-settings:startupapps',/包及启动项.*QA.Fixture_msix.*FixtureStartup/s,/不代表实际状态/,/QA Package Publisher/],
 ];
 for(const [kind,query,helper,destination,location,trigger,publisher] of cases){
   await sourceFilter.selectOption(kind);await search.fill(query);await filtered(1,'find modern fixture '+kind);
   const fixture=m[kind],other=modern.find(r=>r.id!==fixture.id);
   await srow(fixture.name).click();
   const detail=T('startup-detail');await detail.getByRole('heading',{name:fixture.name,exact:true}).waitFor();
   const button=T('startup-settings');await button.waitFor();
   assert.equal(await T('startup-toggle').count(),0,'read-only startup row displayed a toggle');
   const body=await detail.innerText();assert.match(body,location);assert.match(body,trigger);assert.match(body,publisher);
   assert.match(await button.innerText(),new RegExp(helper));
   const deniedPrepare=await raw('startup.prepare',{id:fixture.id});
   assert.equal(deniedPrepare.kind,'ok');assert.equal(deniedPrepare.data.state,'blocked');assert.equal(deniedPrepare.data.confirmation,null);
   assert.deepEqual(await raw('startup.settings',{id:other.id}).then(reply=>reply.data),{id:other.id,opened:false},
     'selection cannot lend authority to another current row');
   await denied('startup.settings',{id:fixture.id,target:'arbitrary-target'});
   assert.equal(await count('startup.settings:'+destination),0,'invalid settings request reached the fixture');
   await button.click();
   await until(async()=>await count('startup.settings:'+destination)===1,'fixed and explicit '+kind+' handoff');
   const reply=await until(()=>page.evaluate(id=>window.__modulesQa.find(value=>value.id===id&&value.opened===true),fixture.id),'successful exact settings reply');
   assert.deepEqual(reply,{id:fixture.id,opened:true});await oneWindow();
 }
 const handoffs=(await events()).filter(line=>line.startsWith('startup.settings:'));
 assert.deepEqual(handoffs,['startup.settings:taskschd.msc','startup.settings:services.msc','startup.settings:ms-settings:startupapps']);
 assert.equal(await count('startup.apply.attempt'),writesBeforeModern,'modern row reached the writer');
 assert.equal(await count('startup.apply'),2);await shot('03a-modern-startup');
 await nav('disk');await denied('startup.settings',{id:m.msix.id});
 await nav('startup');await filtered(5,'modern startup reopened with new ids');
 assert.deepEqual(await raw('startup.settings',{id:m.msix.id}).then(reply=>reply.data),{id:m.msix.id,opened:false},
   'an old row id reused after navigation');
 assert.deepEqual((await events()).filter(line=>line.startsWith('startup.settings:')),handoffs);
 mark('现代启动项：搜索和双筛选不重读；任务、服务、MSIX 无开关或确认令牌；仅当前选中项可交接给固定系统工具，离页作废',
   {sources:modern.map(r=>r.modern.kind),fixtureHandoffs:handoffs.map(x=>x.slice('startup.settings:'.length)),writerCallsForModern:0});
 await T('theme-toggle').selectOption('dark');await nav('network');await T('network-page').waitFor();await until(async()=>(await count('network.read'))>=2,'sampling twice');await oneWindow();
 const nr=page.locator('[data-testid^="network-row-"]').filter({hasText:'样本进程'});await nr.click();assert.match(await nr.innerText(),/3 个/);assert.match(await nr.innerText(),/未知/);
 await T('network-copy-summary').click();await until(async()=>(await events()).some(e=>e.startsWith('copy:')),'sample clipboard received');
 await T('network-open-folder').click();await until(async()=>(await count('folder'))===1,'verified folder fake boundary');
 assert.equal(await count('network.helper.request'),0,'opening the network page cannot request elevation');
 await T('network-adapter').selectOption({label:'QA 以太网'});
 await until(async()=>await T('network-machine-down').innerText()==='456 B/s','selected NIC replaces machine rate only');
 assert.match(await nr.innerText(),/3 个/);
 const searchBefore=await count('network.read');
 await T('network-search').fill('no fixture matches');
 await until(async()=>await nr.count()===0,'search filters the rendered process');
 await until(async()=>await count('network.read')>searchBefore,'search does not stop the run');
 await T('network-search').fill('4242');await nr.waitFor();
 const confirmRates=async (cancel=false)=>{
   await T('network-enable-rates').click();const dialog=page.getByRole('dialog');await dialog.waitFor();
   await until(()=>page.evaluate(()=>document.activeElement?.textContent?.trim()==='取消'),'default focus is cancel');
   await dialog.getByRole('button',{name:cancel?'取消':'继续并请求管理员确认',exact:true}).click();
 };
 await confirmRates(true);assert.equal(await count('network.helper.request'),0,'local cancel never reaches OS boundary');
 await confirmRates();await until(async()=>await count('network.helper.request')===1,'explicit consent reaches fixture helper');
 await until(async()=>/已取消管理员确认/.test(await T('network-elevation-status').innerText()),'cancelled consent stays honest');
 await confirmRates();await until(async()=>await count('network.helper.request')===2,'rate enable after second explicit consent');
 await T('network-row-cumulative').waitFor();await nr.click();
 await T('network-observed-since').waitFor();
 assert.match(await T('network-observed-since').getAttribute('datetime'),/^2026-12-01T00:00:00/);
 assert.match(await T('network-detail-cumulative').innerText(),/累计上传 19\.53 KB/);
 assert.equal(await T('network-detail-cumulative').locator('[title="20,000 字节"]').count(),1);
 await T('network-sort-total').click();
 await shot('04a-network-rates');
 await T('network-pause').click();await until(async()=>(await count('network.end'))===1,'pause disposes feed');const stopped=await count('network.read');await sleep(1400);assert.equal(await count('network.read'),stopped);
 assert.equal(await count('network.helper.closed'),1);
 await T('network-resume').click();await until(async()=>await count('network.begin')===2,'resume acquired new feed');await shot('04-network-dark');
 await confirmRates();await until(async()=>await count('network.helper.request')===3,'fresh view first simulated approval cancelled');
 await until(async()=>/已取消管理员确认/.test(await T('network-elevation-status').innerText()),'fresh view displays cancelled');
 await confirmRates();await until(async()=>await count('network.helper.request')===4 &&
   await T('network-mode').innerText()==='进程速率视图','fresh view has a helper before leaving');
 await nav('disk');await until(async()=>(await count('network.end'))===2,'leave disposes feed');const finalN=await count('network.read');await sleep(1500);assert.equal(await count('network.read'),finalN);
 assert.equal(await count('network.helper.closed'),2);
 mark('网络占用：整机有采样、TCP 只给连接数；复制及打开目录只到样本接收端；暂停和离页停止采样');
 mark('网络排查：网卡切换不动进程清单，PID 搜索不停止采样；默认取消、模拟管理员取消及确认后只读计数；辅助会话在暂停及离页回收',
   {helperRequests:await count('network.helper.request'),helperCloses:await count('network.helper.closed'),actualUacShown:false});
 assert.equal(await count('settings-uninstall'),0);proof.ok=true;
}catch(e){
 proof.ok=false; proof.error=e.stack||e.message;console.error(proof.error);
 if(page){try{proof.lastUI=(await page.locator('body').innerText({timeout:1000})).replaceAll(root,'<fixture>').slice(-2500);await shot('failure');}catch{}}
 try{proof.hostError=await fs.readFile(path.join(root,'qa-error.txt'),'utf8')}catch{} process.exitCode=1;
}finally{
 if(proc){try{if(proc.exitCode===null){windowAction('close');await until(()=>proc.exitCode!==null,'owned test process exit',8500);}}catch{if(proc.exitCode===null)proc.kill()}}
 try{await browser?.close()}catch{}
 try{proof.events=(await events()).filter(e=>!e.startsWith('copy:'));await removeOwn(base);await removeOwn(profileBase);proof.cleanup=true;}catch(e){proof.cleanup=false;proof.cleanupError=e.message;process.exitCode=1}
 proof.ended=new Date().toISOString();await fs.writeFile(path.join(evidence,'result.json'),JSON.stringify(proof,null,2));console.log('Evidence:',evidence);
}
