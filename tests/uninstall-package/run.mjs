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
const evidence=path.resolve(process.argv[3]||path.join(repo,'artifacts/pilot6/uninstall-e2e'));
const pwsh=process.env.PILOT_PWSH||'pwsh.exe',id=randomUUID().replaceAll('-','');
const base=path.join(repo,'artifacts/pilot6/ui-fixtures'),root=path.join(base,id),host=path.join(root,'host'),exe=path.join(host,'FolderLens.Pilot2Fixture.exe');
const samples=path.join(root,'自选 安装位置'),statFile=path.join(root,'actions.ndjson');
const profileBase=path.join(process.env.LOCALAPPDATA,'FolderLens-Desktop-Pilot6-P2-02/test-profiles');
const h=async f=>createHash('sha256').update(await fs.readFile(f)).digest('hex');
async function until(fn,label,limit=15000){let last;const end=Date.now()+limit;while(Date.now()<end){try{const x=await fn();if(x)return x;}catch(e){last=e;}await sleep(75);}throw Error('Timed out: '+label+(last?' / '+last.message:''));}
const freePort=async()=>{const s=net.createServer();await new Promise((ok,bad)=>s.listen(0,'127.0.0.1',ok).on('error',bad));const p=s.address().port;await new Promise(ok=>s.close(ok));return p;};
async function actions(){try{return (await fs.readFile(statFile,'utf8')).trim().split('\n').filter(Boolean).map(x=>JSON.parse(x));}catch(e){if(e.code==='ENOENT')return [];throw e;}}
async function count(type){return (await actions()).filter(x=>x.action===type).length;}
const mode=(key,state)=>fs.writeFile(path.join(root,'outcome-'+key+'.txt'),state);
const getArgs=async d=>{const files=(await fs.readdir(path.join(samples,d))).filter(x=>/^argv-.*\.txt$/.test(x));if(files.length!==1)return null;
 const lines=(await fs.readFile(path.join(samples,d,files[0]),'utf8')).replace(/^\uFEFF/,'').trimEnd().split(/\r?\n/);return {n:+lines[0],exe:lines[1],args:lines.slice(2)};};
async function removeOwn(parent){
 const expected=path.join(parent,id);let real;try{real=await fs.realpath(expected);}catch(e){if(e.code==='ENOENT')return;throw e}
 const p=await fs.realpath(parent);if(path.relative(p,real)!==id||!/^[a-f0-9]{32}$/.test(id))throw Error('Refusing cleanup outside the unique test tree');
 await fs.rm(real,{recursive:true,force:false,maxRetries:8,retryDelay:300});
}
const proof={started:new Date().toISOString(),realInstalledApplicationsSubmitted:0,boundaries:'synthetic registrations, signer facts, Windows menu/consent/receipt and MSIX deployment; only two purpose-built ordinary-user recorders may run',steps:[]};
let proc=null,browser=null,page=null;
const T=s=>page.getByTestId(s);
const mark=(name,data={})=>{proof.steps.push({name,...data});console.log('PASS '+name)};
const windowAction=(a,more=[])=>JSON.parse(execFileSync(pwsh,['-NoProfile','-File',path.join(repo,'tests/desktop-package/window.ps1'),'-OwnerPid',String(proc.pid),'-Exe',exe,'-Action',a,...more],{encoding:'utf8',timeout:22000,windowsHide:true}).trim());
const shot=async name=>page.screenshot({path:path.join(evidence,name+'.png'),animations:'disabled'});
const select=async name=>{await T('apps-row').filter({hasText:name}).click();await until(async()=>await T('apps-detail').innerText().then(s=>s.includes(name)),name);};
const confirm=async label=>{await T('apps-action').click();const d=page.getByRole('dialog');await d.waitFor();assert.equal(await page.evaluate(()=>document.activeElement.textContent.trim()),'取消');return {d,go:d.getByRole('button',{name:label,exact:true})};};
const check=async state=>{await T('apps-check').click();await until(async()=>await T('apps-check-result').count()&&(await T('apps-check-result').innerText()).includes(state),state);};
await fs.mkdir(evidence,{recursive:true});let failure;
try{
 assert.equal(await fs.access(root).then(()=>true,()=>false),false);
 assert.notEqual(path.parse(root).root.toLowerCase(),path.parse(process.env.SystemRoot).root.toLowerCase(),'this cross-drive acceptance needs a non-system drive');
 const setup=execFileSync(pwsh,['-NoProfile','-File',path.join(here,'Setup-Pilot2Fixture.ps1'),'-Id',id,'-Distribution',distro],{encoding:'utf8',windowsHide:true,timeout:120000});
 await fs.writeFile(path.join(evidence,'setup.txt'),setup);
 proof.releaseExeHash=await h(path.join(distro,'FolderLens.exe'));proof.dllHash=await h(path.join(distro,'FolderLens.dll'));assert.equal(await h(path.join(host,'FolderLens.dll')),proof.dllHash);
 proof.resources={};for(const f of ['desktop.html',...(await fs.readdir(path.join(distro,'wwwroot/assets'))).map(x=>'assets/'+x)]){const sha=await h(path.join(distro,'wwwroot',f));assert.equal(await h(path.join(host,'wwwroot',f)),sha);proof.resources[f]=sha;}
 const port=await freePort();proc=spawn(exe,[id],{cwd:host,stdio:'ignore',windowsHide:false,env:{...process.env,WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS:'--remote-debugging-address=127.0.0.1 --remote-debugging-port='+port}});
 const ver=await until(async()=>{const res=await fetch('http://127.0.0.1:'+port+'/json/version');return res.ok&&res.json();},'fixture WebView',24000);
 browser=await chromium.connectOverCDP(ver.webSocketDebuggerUrl);
 page=await until(()=>browser.contexts().flatMap(c=>c.pages()).find(p=>p.url()==='https://folderlens.example/desktop.html'),'shipped local origin');
 page.setDefaultTimeout(10000);await T('nav-uninstall').waitFor();assert.equal(await count('list'),0);
 const win=windowAction('size',['-Width','900','-Height','600']);assert.equal(win.admin,false);
 await until(()=>page.evaluate(()=>Math.abs(innerWidth-900)<=2),'real compact view');
 mark('actual WebView2, shipping assembly/resources, ordinary user, no inventory on home',{engine:ver.Browser,dpi:win.dpi,width:900,height:600});
 await T('nav-uninstall').click();await until(async()=>await T('apps-row').count()===7,'synthetic classic and MSIX registrations');
 assert.equal(await count('list'),1);
 const docs='腾讯文档 3.12.7', music='网易云音乐',admin='雷神加速器',missing='网易云游戏';
 for(const [key, ascending, descending] of [['sizeBytes',[docs,music],[music,docs]],['installDate',[docs,music],[music,docs]]]){
  const sort = T('apps-sort-'+key); await sort.press('Enter');
  assert.ok((await T('apps-row').nth(0).innerText()).includes(ascending[0]));
  assert.ok((await T('apps-row').nth(1).innerText()).includes(ascending[1]));
  await sort.press('Enter');
  assert.ok((await T('apps-row').nth(0).innerText()).includes(descending[0]));
  assert.ok((await T('apps-row').nth(1).innerText()).includes(descending[1]));
 }
 mark('按精确大小及日期升降序，未知在有效值后');
 const missingPath=path.join(samples,'Cloud Gaming','unins000.exe');
 await select(docs);await T('apps-action').waitFor();
 await T('apps-filter').fill(missing);await until(async()=>await T('apps-action').count()===0,'filter immediately discarded old action');
 await select(missing);await until(async()=>await T('apps-path').innerText()===missingPath,'specific missing path');assert.equal(await T('apps-action').count(),0);
 assert.match(await T('apps-detail').innerText(),/找不到|不存在|缺失/);assert.equal(await count('settings'),0);
 await shot('01-missing');mark('网易云游戏：筛除旧选择；只读核实实际缺少的文件，无卸载按钮或自动系统跳转',{missing:'Cloud Gaming/unins000.exe'});
 await T('apps-filter').fill('');await select(docs);await T('apps-action').waitFor();
 const docsPath=path.join(samples,'TencentDocs','Uninstall TencentDocs.exe');assert.equal(await T('apps-path').innerText(),docsPath);
 let modal=await confirm('启动卸载程序');assert.ok(!(await modal.d.innerText()).includes(docsPath));assert.ok(!(await modal.d.innerText()).includes('/allusers'));
 assert.match(await modal.d.innerText(),/将打开软件自带的卸载程序/);
 await modal.d.getByText('查看技术细节',{exact:true}).click();
 assert.ok((await modal.d.innerText()).includes(docsPath));assert.ok((await modal.d.innerText()).includes('/allusers'));
 await modal.d.getByRole('button',{name:'取消',exact:true}).click();assert.equal(await count('started'),0);
 modal=await confirm('启动卸载程序');await shot('02-vendor-confirm');
 await modal.go.evaluate(el=>{el.click();el.click()});await until(async()=>/已启动卸载程序/.test(await T('apps-status').innerText()),'only started');
 const args=await until(()=>getArgs('TencentDocs'),'safe recorder received arguments');assert.equal(args.n,1);assert.deepEqual(args.args,['/allusers']);assert.equal(args.exe.toLowerCase(),docsPath.toLowerCase());
 await check('安装记录仍在');await mode('docs','removed');await check('安装记录已移除');
 assert.equal(await count('started'),1);mark('腾讯文档：带空格的登记路径、单个 /allusers 原样进入独立无害进程；双击只发一次；原登记读回',{argv:args.args,systemDrive:path.parse(process.env.SystemRoot).root,sampleDrive:path.parse(root).root,crossVolume:path.parse(root).root.toLowerCase()!==path.parse(process.env.SystemRoot).root.toLowerCase(),before:'安装记录仍在',after:'安装记录已移除'});
 await select(music);modal=await confirm('启动卸载程序');await modal.go.click();
 await until(async()=>/已启动卸载程序/.test(await T('apps-status').innerText()),'music starts');
 const ma=await until(()=>getArgs('CloudMusic'),'music recorder');assert.deepEqual(ma.args,[]);assert.equal(ma.n,0);await check('安装记录仍在');
 await mode('music','changed');await check('安装登记已变化');await mode('music','unknown');await check('无法核实安装记录');
 mark('网易云音乐：无参数进程退出不等于已卸载；仍在、登记已变化、读不到分别反馈',{argv:ma.args});
 assert.equal(await T('apps-inspect-location').count(),0);
 await mode('music','removed');await check('安装记录已移除');
 const calls = await page.evaluateHandle(()=>{
  const messages=[], port=window.chrome.webview, next=port.postMessage.bind(port);
  port.postMessage=(input)=>{messages.push(input.op); return next(input);};
  return messages;
 });
 await T('apps-inspect-location').click();
 await until(async()=>await T('disk-manual-path').inputValue()===path.join(samples,'CloudMusic'),'only prefill original folder');
 assert.match(await T('disk-uninstall-prefill').innerText(),/已为你填入原安装目录.*扫描.*残留文件/);
 assert.ok((await calls.jsonValue()).includes('apps.location'));
 assert.equal((await calls.jsonValue()).some(op=>op==='disk.scan'),false);
 mark('安装登记移除后仅预填核验的原目录，未发起磁盘扫描');
 await T('nav-uninstall').click();
 await select(admin);await T('apps-action').waitFor();modal=await confirm('卸载');assert.match(await modal.d.innerText(),/Windows/);
 assert.match(await modal.d.innerText(),/卸载程序不在标准 Program Files 目录；已核验数字签名和目录保护。/);
 assert.match(await modal.d.innerText(),/签名状态：FolderLens QA Publisher/);
 assert.ok(!(await modal.d.innerText()).includes(path.join(samples,'LeiGod_Acc','Uninstall.exe')));
 await modal.d.getByText('查看技术细节',{exact:true}).click();
 assert.ok((await modal.d.innerText()).includes(path.join(samples,'LeiGod_Acc','Uninstall.exe')));
 await modal.d.getByRole('button',{name:'取消',exact:true}).click();assert.equal(await count('system-requested'),0);await fs.writeFile(path.join(root,'system-receipt.txt'),'cancelled');
 modal=await confirm('卸载');await modal.go.click();await until(async()=>/取消/.test(await T('apps-status').innerText()),'simulated Windows cancel');assert.equal(await count('system-cancelled'),1);
 await T('apps-refresh').click();await select(admin);modal=await confirm('卸载');await shot('03-windows-confirm');
 await fs.writeFile(path.join(root,'system-receipt.txt'),'requested');await modal.go.evaluate(el=>{el.click();el.click()});
 await until(async()=>/已发出|已向 Windows 发出/.test(await T('apps-status').innerText()),'Windows submission receipt');assert.equal(await count('system-requested'),1);await check('安装记录仍在');
 await shot('04-requested-not-removed');await mode('admin','removed');await check('安装记录已移除');
 mark('雷神加速器：仅 Windows 通路接受的交互参数绑定唯一 remove；取消未提交，系统样本拒绝单列，重确认只发送一次',{windowsReceipt:'requested',presentBeforeRemoval:true,actualUacShown:false});
 await select('管理员直启测试项');await T('apps-action').waitFor();
 modal=await confirm('启动卸载程序');
 assert.match(await modal.d.innerText(),/非默认|Program Files/);
 assert.match(await modal.d.innerText(),/Windows 可能要求管理员确认/);
 assert.match(await modal.d.innerText(),/FolderLens QA Publisher/);
 await modal.d.getByRole('button',{name:'取消',exact:true}).click();assert.equal(await count('direct-uac-simulated'),0);
 modal=await confirm('启动卸载程序');await modal.go.evaluate(el=>{el.click();el.click()});
 await until(async()=>/已启动卸载程序/.test(await T('apps-status').innerText()),'simulated direct elevation receipt');
 assert.equal(await count('direct-uac-simulated'),1);assert.equal(await count('system-requested'),1);
 await check('安装记录仍在');
 mark('管理员直启样本：原生桥显示签名、目录和 UAC 提示；默认取消不发请求，单次确认只送到固定惰性 UAC 接收器',{actualUacShown:false});
 assert.equal(await count('settings'),0);assert.equal(await count('started'),2);assert.deepEqual((await actions()).filter(x=>x.action==='started').map(x=>x.sample),['docs','music']);
 assert.doesNotMatch(await T('apps-status').innerText(),/卸载成功|已卸载/);
 mark('no production uninstall or real OS confirmation; backup settings never invoked and disk page still reachable');
 await T('apps-source-store').click(); await until(async()=>await T('apps-row').count()===2,'Store source filter');
 await select('MSIX 测试阅读器'); await T('apps-action').waitFor();
 assert.match(await T('apps-detail').innerText(),/Microsoft Store \/ MSIX/);
 assert.match(await T('apps-detail').innerText(),/1\.2\.3\.4/);
 assert.equal(await T('apps-settings').count(),0);
 modal=await confirm('移除应用');
 assert.match(await modal.d.innerText(),/Windows 应用包签名类型已核对/);
 await modal.d.getByRole('button',{name:'取消',exact:true}).click();
 assert.equal(await count('store-requested'),0);
 modal=await confirm('移除应用');await modal.go.evaluate(el=>{el.click();el.click()});
 await until(async()=>await count('store-requested')===1,'exact Store removal receipt');
 assert.equal(await T('apps-check-result').count(),0);
 await check('当前用户仍安装此应用包');
 await mode('store','removed');await check('当前用户的应用包已移除');
 assert.equal(await T('apps-inspect-location').count(),0);
 mark('MSIX：只列商店应用，取消零提交，双击仅提交一次，查回当前用户状态，不提供残留扫描');
 await select('MSIX 受保护测试应用'); await T('apps-settings').waitFor();
 assert.equal(await T('apps-action').count(),0);
 await T('apps-settings').click(); await until(async()=>await count('settings')===1,'explicit Settings sink for protected MSIX');
 assert.equal(await count('started'),2);
 assert.equal(await count('store-requested'),1);
 mark('受保护 MSIX 不发出卸载请求；手动备用按钮仅打开 Windows 应用设置');
 proof.ok=true;
}catch(e){failure=e;proof.ok=false;proof.error=e.stack||e.message;console.error(proof.error);
 if(page){try{proof.lastUI=(await page.locator('body').innerText({timeout:1000})).slice(0,2600).replaceAll(root,'<fixture>');await shot('failure');}catch{}}
 try{proof.fixtureError=await fs.readFile(path.join(root,'fixture-error.txt'),'utf8')}catch{} process.exitCode=1;
}finally{
 if(proc){try{if(proc.exitCode===null){windowAction('close');await until(()=>proc.exitCode!==null,'owned fixture exit',7000);}}catch{if(proc.exitCode===null)proc.kill()}}
 try{await browser?.close()}catch{}
 try{proof.sinkCalls=await actions();await removeOwn(base);await removeOwn(profileBase);proof.cleanup=true}catch(e){proof.cleanup=false;proof.cleanupError=e.message;process.exitCode=1}
 proof.ended=new Date().toISOString();await fs.writeFile(path.join(evidence,'result.json'),JSON.stringify(proof,null,2));console.log('Evidence: '+evidence);
}
