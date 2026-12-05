// Ordinary-user acceptance for the SHIPPED EXE. Two disposable loopback listeners and a random acceptance profile only.
import assert from 'node:assert/strict';
import { randomUUID, createHash } from 'node:crypto';
import { spawn, execFileSync } from 'node:child_process';
import http from 'node:http';
import net from 'node:net';
import os from 'node:os';
import fs from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';
import { setTimeout as sleep } from 'node:timers/promises';
const here=path.dirname(fileURLToPath(import.meta.url)), repo=path.resolve(here,'../..');
const {chromium}=createRequire(path.join(repo,'web/package.json'))('playwright-core');
if(!process.argv[2] || !process.argv[3]) throw Error('node tests/ai-package/run.mjs <published-directory> <new-evidence-dir>');
const rt=await fs.realpath(process.argv[2]), exe=path.join(rt,'FolderLens.exe'), out=path.resolve(process.argv[3]);
assert.match(await fs.readFile(path.join(rt,'folderlens-build.txt'),'utf8'), /4\.2\.7-preview\.6\.desktop\.6\s*\//);
await fs.mkdir(out,{recursive:false});
const guid=randomUUID().replaceAll('-',''), profileBase=path.join(process.env.LOCALAPPDATA,'FolderLens-Desktop-Pilot6-P2-02','test-profiles');
const fixture=path.join(profileBase,guid), configFile=path.join(fixture,'ai-provider.bin');
const key='fl-qa-'+randomUUID().replaceAll('-',''), model='fixture-optimizer', alternateModel='fixture-optimizer-v2', calls=[], modelCalls=[], autoCalls=[], cleanupCalls=[], clientErrors=[];
let expectedModel=model;
const first='磁盘空间快用完了，我想找出哪个文件夹占用最多。';
const second='和上次扫描有什么不同？我只想先看结果。';
const urgent='我的机械硬盘反复异响，读取文件时卡死。';
const secret='我的验证码是654321。';
const reply1Title='先检查分布';
const reply1Prefix='### '+reply1Title+'\n\n';
const reply1Tail='1. 比较同一目录中的**子文件夹大小**。\n2. 暂时不删文件。';
const reply1=reply1Prefix+reply1Tail;
const reply2='可以对比同一位置两次扫描的字节差。未改动，待观察。';
const toolsReply='### 核对范围\n\n把 sfc 和 ms-settings:notifications 作为已有描述。';
const autoQuestion='请看看合成样本目录的占用，先核对哪些文件比较大。';
const autoAnswer='合成目录中较大的项目已核对。先查看文件用途，不改动文件。';
const autoName='Sample report.bin', autoPrivate='id_rsa', autoId='fixture.tool:folder_1', autoTool='inspect_folder_sizes';
const catalog=['get_processes_and_network','get_system_overview','get_temp_summary',autoTool,'list_installed_apps','list_startup_items'];
const autoFixtureBase=path.join(repo,'artifacts');
let mode='ok', pendingResponse, pendingAutoResponse, fixtureFirstWrite=0, proc, cdp, page, diagnosticRoot, autonomousRoot;
const hash=async f=>createHash('sha256').update(await fs.readFile(f)).digest('hex');
const evidence={case:'Pilot6 API and optimization agent',started:new Date().toISOString(),dllSHA256:await hash(path.join(rt,'FolderLens.dll')),exeSHA256:await hash(exe),steps:[],service:'ephemeral loopback only; synthetic key and model',cloudRequests:0};
const mark=(name,detail={})=>{evidence.steps.push({name,...detail});console.log('PASS '+name)};
const listen=async s=>{await new Promise((ok,bad)=>s.once('error',bad).listen(0,'127.0.0.1',ok));return s.address().port;};
const debugPort=async()=>{const s=net.createServer();const p=await listen(s);await new Promise(r=>s.close(r));return p;};
const until=async(fn,label,ms=12500)=>{const end=Date.now()+ms;let err;do{try{const v=await fn();if(v)return v;}catch(e){err=e;}await sleep(90);}while(Date.now()<end);throw Error('Wait failed: '+label+(err?' ('+err.message+')':''));};
let cross=0;
const alternative=http.createServer((req,res)=>{cross++;res.writeHead(404);res.end();});
const altPort=await listen(alternative);
function reply(res,text,reason='stop'){
 if(res.destroyed||res.writableEnded)return;
 res.writeHead(200,{'Content-Type':'application/json'});
 res.end(JSON.stringify({choices:[{finish_reason:reason,message:{role:'assistant',content:text}}]}));
}
function frame(res,content,reason=null){
 if(res.destroyed||res.writableEnded)return;
 const delta=content===null?{}:{content};
 res.write('data: '+JSON.stringify({choices:[{index:0,delta,finish_reason:reason}]})+'\n\n');
}
function endSse(res,tail=null,reason='stop'){
 if(res.destroyed||res.writableEnded)return;
 if(tail!==null)frame(res,tail);
 frame(res,null,reason);
 res.end('data: [DONE]\n\n');
}
function startSse(res,text){
 res.writeHead(200,{'Content-Type':'text/event-stream; charset=utf-8','Cache-Control':'no-cache'});
 frame(res,text);fixtureFirstWrite=performance.now();
}
const server=http.createServer(async(req,res)=>{
 try {
   let raw='';for await(const part of req){raw+=part.toString('utf8');if(raw.length>650000)throw Error('Oversized fixture request');}
   assert.equal(req.headers.authorization,'Bearer '+key);
   if(req.method==='GET'){
     assert.equal(req.url,'/v1/models');assert.equal(raw,'');
     modelCalls.push({mode});
     if(mode==='reject'){res.writeHead(401);res.end('fixture-body-never-shown');return;}
     if(mode==='redirect'){res.writeHead(307,{Location:'http://127.0.0.1:'+altPort+'/other'});res.end();return;}
     res.writeHead(200,{'Content-Type':'application/json'});
     res.end(JSON.stringify({object:'list',data:[{id:model},{id:alternateModel},{id:alternateModel},{id:key}]}));return;
   }
   assert.equal(req.url,'/v1/chat/completions');assert.equal(req.method,'POST');
   const data=JSON.parse(raw), messages=data.messages;assert.equal(data.model,expectedModel);
   if(mode==='cleanup-risk'){
     assert.equal(data.stream,false);assert.equal(data.tools,undefined);
     assert.deepEqual(messages.map(x=>x.role),['system','user']);
     assert.ok(!raw.includes(key)&&!raw.includes(secret)&&!raw.includes('private-fixture-7521'),'private or unrelated disk information reached risk fixture');
     const received=JSON.parse(messages[1].content);
     assert.deepEqual(received.map(x=>x.id),['item1','item2','item3','item4']);
     for(const item of received) assert.ok(Object.keys(item).every(k=>!/(path|directory|contents?|command)/i.test(k)));
     cleanupCalls.push(received.length);
     const items=received.map(x=>({id:x.id,riskLevel:'low',whatIsIt:'这是显卡/游戏相关系统组件的资料。',
       whyRisk:'用途未知时不应改动。',recommendation:'核对用途后，可以清理。'}));
     reply(res,'以下为这批项目的说明：\n\n```json\n'+JSON.stringify({items})+'\n```\n\n请根据本机提示核对。');
     return;
   }
   if(mode==='autonomous'){
     assert.ok(!raw.includes(key)&&!raw.includes(secret)&&!raw.includes(urgent),'sensitive or high-risk text reached tool server');
     assert.equal(data.stream,false);assert.equal(data.tool_choice,'auto');
     assert.deepEqual(data.tools.map(x=>x.function.name).sort(),catalog);
     const constraints=new Set(['additionalProperties','minLength','maxLength','minimum','maximum']);
     assert.ok(data.tools.every(x=>x.type==='function'&&x.function.parameters.type==='object'&&
       !Object.keys(x.function.parameters).some(k=>constraints.has(k))&&
       Object.values(x.function.parameters.properties).every(p=>!Object.keys(p).some(k=>constraints.has(k)))));
     assert.deepEqual(data.tools.find(x=>x.function.name==='get_system_overview').function.parameters,{type:'object',properties:{}});
     assert.ok(autonomousRoot,'fixture has not been created');
     const toolCall={id:autoId,type:'function',function:{name:autoTool,arguments:JSON.stringify({path:autonomousRoot,topN:2})}};
     if(autoCalls.length===0){
       assert.deepEqual(messages.map(x=>x.role),['system','user']);
       assert.ok(messages[1].content===autoQuestion&&!raw.includes(autoName),'first autonomous request must not send local samples');
       autoCalls.push({stage:'request'});
       res.writeHead(200,{'Content-Type':'application/json'});
       res.end(JSON.stringify({choices:[{finish_reason:'tool_calls',message:{role:'assistant',content:null,tool_calls:[toolCall]}}]}));
       return;
     }
     assert.equal(autoCalls.length,1,'unexpected autonomous round');
     assert.deepEqual(messages.map(x=>x.role),['system','user','assistant','tool']);
     assert.equal(Object.hasOwn(messages[2],'content'),false,'tool-only assistant turn omits empty content');
     assert.deepEqual(messages[2].tool_calls,[toolCall]);
     const output=messages[3];
     assert.equal(output.tool_call_id,autoId);
     const bytes=Buffer.byteLength(output.content,'utf8');
     assert.ok(bytes>0&&bytes<=4096&&output.content.startsWith('【本机只读观测数据】')&&
       output.content.endsWith('【本机只读观测数据结束】'),'tool reply failed framing or byte bounds');
     assert.ok(output.content.includes(autoName)&&output.content.includes('逻辑字节=5931')&&
       output.content.includes('部分统计'),'expected fixture byte count and partial quality');
     assert.ok(!output.content.includes(autoPrivate)&&!output.content.includes('encoded synthetic private fixture'),
       'skipped private metadata or contents reached the provider');
     autoCalls.push({stage:'tool',bytes});
     pendingAutoResponse=res;return;
   }
   const ask=messages[0].role==='system';
   assert.equal(data.stream,ask);assert.equal(data.tools,undefined);
   assert.ok(messages.every(x=>Object.keys(x).sort().join(',')==='content,role'));
   assert.ok(!raw.includes(key));assert.ok(!messages.some(x=>x.content.includes(secret)));
   calls.push({messages,mode});
   if(mode==='reject'){res.writeHead(401);res.end('fixture-provider-secret-'+key);return;}
   if(mode==='redirect'){res.writeHead(307,{Location:'http://127.0.0.1:'+altPort+'/other'});res.end();return;}
   if(mode==='stream-first'){startSse(res,reply1Prefix);pendingResponse=res;return;}
   if(mode==='stream-cancel'){startSse(res,'这是一条独立的待核查建议。\n\n');pendingResponse=res;return;}
   if(mode==='stream-drop'){startSse(res,'先记录 CPU 使用率。\n\n');res.end();return;} // no [DONE] or finish
   if(mode==='key-echo'){
     startSse(res,'先记录发生时间。\n\n');
     frame(res,key.slice(0,20));frame(res,key.slice(20)+'\n\n');
     endSse(res);return;
   }
   if(mode==='moderate'){reply(res,toolsReply);return;}
   if(mode==='rejected-output'){
     startSse(res,'先记录现象。\n\n');
     frame(res,'<script>inert sample</script>');
     endSse(res);return;
   }
   const user=messages.at(-1).content;
   reply(res,user===second?reply2:ask?'先记录发生时间和可重复的现象。':'OK',user===second?'length':'stop');
 } catch(e) {clientErrors.push(e.message.replaceAll(key,'[redacted fixture]'));if(!res.headersSent)res.writeHead(422);res.end();}
});
const port=await listen(server), baseUrl='http://127.0.0.1:'+port+'/v1';
const T=x=>page.getByTestId(x);
async function sizeForReview(w,h){
 const state=win('size',['-Width',String(w),'-Height',String(h)]);
 let observed;
 let dims;
 try{
   dims=await until(async()=>{
     observed=await page.evaluate(()=>({width:innerWidth,height:innerHeight,overflow:document.documentElement.scrollWidth>innerWidth}));
     return Math.abs(observed.width-w)<=2&&Math.abs(observed.height-h)<=2&&observed;
   },'actual review client size');
 }catch(error){
   let native;
   try{native=win('info')}catch{}
   throw Error('Expected '+w+'×'+h+' CSS pixels; actual '+JSON.stringify(observed)+'; native '+JSON.stringify(native),{cause:error});
 }
 assert.equal(dims.overflow,false);return {...dims,dpi:state.dpi};
}
const win=(action,more=[])=>JSON.parse(execFileSync(process.env.PILOT_PWSH||'pwsh.exe',
 ['-NoProfile','-File',path.join(repo,'tests/desktop-package/window.ps1'),'-OwnerPid',String(proc.pid),'-Exe',exe,'-Action',action,...more],
 {encoding:'utf8',windowsHide:true,timeout:22000}).trim());
async function boot(){
 const p=await debugPort();
 // This is the interactive WinForms app under test; Shown starts WebView2. Helper subprocesses remain hidden.
 proc=spawn(exe,['--acceptance-profile',guid],{cwd:rt,stdio:'ignore',windowsHide:false,
   env:{...process.env,WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS:'--remote-debugging-address=127.0.0.1 --remote-debugging-port='+p}});
 const version=await until(async()=>{if(proc.exitCode!==null)throw Error('EXE exited'); const r=await fetch('http://127.0.0.1:'+p+'/json/version');return r.ok&&r.json();},'own WebView',25000);
 cdp=await chromium.connectOverCDP(version.webSocketDebuggerUrl);
 page=await until(()=>cdp.contexts().flatMap(c=>c.pages()).find(t=>t.url()==='https://folderlens.example/desktop.html'),'shipping page');
 page.setDefaultTimeout(9000);await T('home-memory').waitFor();assert.equal(win('info').admin,false);
}
async function approveDiskAttachment(){
 const choice=T('optimizer-attachment-disk'); await choice.check();
 await T('optimizer-context-preview').click();
 const dialog=page.getByRole('dialog',{name:'预览将发送的脱敏摘要'});
 await dialog.waitFor();
 assert.equal(await dialog.getByRole('button',{name:'取消',exact:true}).evaluate(x=>x===document.activeElement),true);
 assert.match(await T('optimizer-context-summary').innerText(),/磁盘摘要.*扫描位置与磁盘容量/s);
 assert.equal(await T('optimizer-context-text').isVisible(),false);
 await dialog.getByText('查看将发送的完整脱敏原文',{exact:true}).click();
 await T('optimizer-context-text').waitFor();
 const text=await T('optimizer-context-text').textContent();
 await dialog.getByRole('button',{name:'使用此摘要',exact:true}).click();
 await dialog.waitFor({state:'hidden'});
 return text;
}
async function closeHost(){
 if(!proc)return;
 try{if(proc.exitCode===null){win('close');await until(()=>proc.exitCode!==null,'owned EXE exit',9000);}}
 finally{if(proc.exitCode===null)proc.kill();try{await cdp?.close();}catch{}proc=null;page=null;cdp=null;}
}
async function openAi(){await T('nav-optimizer').click();await T('optimizer-question').waitFor();}
async function openConfig(){await T('nav-settings').click();await T('ai-base-url').waitFor();}
async function ask(text){await T('optimizer-question').fill(text);await T('optimizer-send').click();}
async function confirm(buttonName){const d=page.getByRole('dialog');await d.waitFor();const cancel=d.getByRole('button',{name:'取消',exact:true});assert.ok(await cancel.evaluate(x=>x===document.activeElement));await d.getByRole('button',{name:buttonName,exact:true}).click();await d.waitFor({state:'hidden'});}
async function clearChat(){await T('optimizer-clear').click();await confirm('确认清空');await until(async()=>await T('optimizer-turn').count()===0,'empty conversation');}
async function probe(name){await T('ai-config-test').click();await confirm(name);}
async function openDiagnosticConsent(){
 await T('ai-diagnostic-mode').click();
 const d=page.getByRole('dialog',{name:'开启自主诊断（只读）？'});
 await d.waitFor();
 assert.equal(await d.getByRole('button',{name:'取消',exact:true}).evaluate(x=>x===document.activeElement),true);
 assert.equal(await T('ai-diagnostic-endpoint').textContent(),baseUrl);
 assert.match(await d.innerText(),/不读取文件内容/);
 assert.equal(await T('ai-diagnostic-redact').isChecked(),true);
 return d;
}
async function verifyAutoFixture(){
 const names=(await fs.readdir(autonomousRoot)).sort();
 assert.deepEqual(names,[autoName,autoPrivate].sort());
 return Promise.all(names.map(async name=>{
   const file=path.join(autonomousRoot,name), st=await fs.lstat(file);
   assert.ok(st.isFile()&&!st.isSymbolicLink(),'autonomous fixture entries must be ordinary files');
   return {name, size:st.size, sha256:await hash(file), mode:st.mode, mtimeMs:st.mtimeMs};
 }));
}
async function cleanProfile(){
 if(!/^[0-9a-f]{32}$/.test(guid))throw Error('Wrong fixture');
 let real;try{real=await fs.realpath(fixture);}catch(e){if(e.code==='ENOENT')return;throw e;}
 const b=await fs.realpath(profileBase);
 assert.equal(path.relative(b,real),guid);assert.equal((await fs.lstat(fixture)).isSymbolicLink(),false);
 await fs.rm(real,{recursive:true,force:false,maxRetries:20,retryDelay:400});
}
try{
 await boot();await openAi();assert.match(await T('optimizer-send').innerText(),/本地/);assert.equal(calls.length,0);
 await T('ai-diagnostic-mode').filter({hasText:'隐私模式（不自动读取）'}).waitFor();
 assert.equal(await T('ai-diagnostic-mode').isDisabled(),true,'unconfigured default does not allow enabling diagnostics');
 await ask('磁盘空间快用完了，我想先弄清原因。');
 const offlineAnswer=T('optimizer-answer').filter({hasText:'本机离线建议 · 未读取设备、未改动'});
 await offlineAnswer.waitFor();
 const offlineSteps=(await offlineAnswer.innerText()).split('\n').map(line=>line.trim()).filter(line=>/^[1-3]\. /.test(line));
 assert.equal(offlineSteps.length,3);assert.match(offlineSteps[1],/最大的几个子项/);
 assert.equal(calls.length,0);assert.equal(modelCalls.length,0);
 const offlineTool=T('optimizer-open-tool');await offlineTool.waitFor();
 assert.equal(await offlineTool.innerText(),'打开磁盘占用');
 assert.equal(await T('optimizer-page').count(),1,'offline advice must not navigate by itself');
 await offlineTool.click();await T('disk-manual-path').waitFor();
 assert.equal(await T('disk-row').count(),0);assert.equal(calls.length,0);
 await openAi();
 await ask(urgent);await T('optimizer-answer').filter({hasText:/停止|暂停/}).waitFor();
 assert.match(await T('optimizer-turn').last().innerText(),/本地分流/);assert.equal(calls.length,0);
 assert.equal(await T('optimizer-open-tool').count(),0);
 await clearChat();
 mark('未配置时提供三步离线建议；手动打开磁盘页不扫描。硬盘风险仍本地保全且撤下跳转；全过程零网络请求');
 const startupQuestion='开机后电脑很卡，想看看哪些软件开机自启了。';
 const startupExample=page.locator('[aria-label="问题示例"]').getByRole('button').nth(1);
 assert.equal(await startupExample.innerText(),startupQuestion);
 await startupExample.click();
 assert.equal(await T('optimizer-question').inputValue(),startupQuestion);
 assert.equal(await T('optimizer-turn').count(),0,'sample only pre-fills the composer');
 await T('optimizer-send').click();
 const startupAnswer=T('optimizer-answer').filter({hasText:'设置 → AI 助手配置'});
 await startupAnswer.waitFor();
 const startupText=await startupAnswer.innerText();
 assert.doesNotMatch(startupText,/设置 → API 配置/);
 const startupSteps=startupText.split('\n').map(line=>line.trim()).filter(line=>/^[1-3]\. /.test(line));
 assert.deepEqual(startupSteps.map(line=>line[0]),['1','2','3']);assert.match(startupSteps[1],/开机启动.*只看已开启/);
 const startupTool=T('optimizer-open-tool');await startupTool.waitFor();assert.equal(await startupTool.innerText(),'打开开机启动');
 assert.equal(await T('optimizer-page').count(),1,'guidance must not navigate on its own');
 assert.equal(calls.length+modelCalls.length,0);
 await startupTool.click();await T('startup-view').waitFor();
 assert.equal(calls.length+modelCalls.length,0);
 await openAi();await clearChat();
 mark('第 2 个内置示例只预填；实际宿主返回三步开机慢建议、新设置路径和手动开机启动入口，零网络请求');
 await T('optimizer-settings').click();await T('ai-base-url').waitFor();
 await T('ai-diagnostic-mode').filter({hasText:'隐私模式（不自动读取）'}).waitFor();
 assert.equal(await T('ai-diagnostic-mode').isDisabled(),true);
 assert.equal(await T('ai-models').isDisabled(),true);
 for(const [preset,address,recommended] of [
   ['deepseek','https://api.deepseek.com/v1','deepseek-chat'],['openai','https://api.openai.com/v1','gpt-4.1-mini'],
   ['qwen','https://dashscope.aliyuncs.com/compatible-mode/v1','qwen-plus'],['ollama','http://127.0.0.1:11434/v1',''],
   ['lm-studio','http://127.0.0.1:1234/v1',''],
 ]){
   await T('ai-preset').selectOption(preset);
   assert.equal(await T('ai-base-url').inputValue(),address);
   assert.equal(await T('ai-model').inputValue(),recommended);
 }
 assert.equal(calls.length+modelCalls.length,0);
 await T('ai-preset').selectOption('custom');
 await T('ai-base-url').fill(baseUrl);await T('ai-key').fill(key);
 assert.equal(await T('ai-model').inputValue(),'');
 await T('ai-config-save').click();await T('ai-config-status').filter({hasText:'待选择模型'}).waitFor();
 assert.equal(calls.length+modelCalls.length,0);assert.equal(await T('ai-key').inputValue(),'');
 assert.equal(await T('ai-config-test').isDisabled(),true);
 const partialBytes=await fs.readFile(configFile);assert.ok(partialBytes.length>32&&!partialBytes.includes(Buffer.from(key))&&!partialBytes.includes(Buffer.from(key,'utf16le')));
 evidence.settingsWindow=await sizeForReview(900,600);
 await T('ai-models').click();await confirm('取消');assert.equal(modelCalls.length,0);
 await T('ai-models').click();
 await page.getByRole('dialog').getByText('GET '+baseUrl+'/models',{exact:true}).waitFor();
 await confirm('确认获取');await T('ai-models-list').waitFor();
 assert.equal(modelCalls.length,1);
 assert.deepEqual(await T('ai-models-list').locator('option').evaluateAll(nodes=>nodes.map(n=>n.value)),['',model,alternateModel]);
 await T('ai-models-list').selectOption(alternateModel);assert.equal(await T('ai-model').inputValue(),alternateModel);
 await T('ai-models-list').selectOption(model);
 await T('ai-model-unsaved').filter({hasText:'保存配置'}).waitFor();
 assert.equal(await T('ai-config-test').isDisabled(),true);
 assert.equal(calls.length,0);assert.equal(modelCalls.length,1);
 assert.deepEqual(await fs.readFile(configFile),partialBytes,'choosing a model does not save it');
 await T('ai-config-save').click();await T('ai-config-status').filter({hasText:'API 配置已保存'}).waitFor();
 const bytes=await fs.readFile(configFile);assert.ok(bytes.length>32&&!bytes.includes(Buffer.from(key))&&!bytes.includes(Buffer.from(key,'utf16le'))&&!bytes.includes(Buffer.from(model)));
 assert.equal(calls.length,0);assert.equal(modelCalls.length,1);
 await T('ai-config-test').click();await confirm('取消');assert.equal(calls.length,0);
 await probe('确认测试');await T('ai-config-status').filter({hasText:/连接成功|测试通过/}).waitFor();
 assert.equal(calls.length,1);assert.equal(calls[0].messages.length,1);
 mark('空模型保存零请求、密钥不回填且加密；选择到保存前禁用测试，保存后明确确认才发一条短消息',{testMessageLength:calls[0].messages[0].content.length});
 await page.screenshot({path:path.join(out,'01-api-settings.png'),animations:'disabled'});
 mark('预设推荐可编辑、本机预设留空；预设与取消不发请求，确认后单次 GET 已保存端点，去重且拒绝 Key，选择仅填草稿');
 await T('ai-config-back').click();await T('optimizer-question').waitFor();await T('optimizer-base-url').filter({hasText:baseUrl}).waitFor();
 mode='stream-first';pendingResponse=null;
 await page.emulateMedia({reducedMotion:'reduce'});
 await ask(first);
 await until(()=>pendingResponse,'fixture first SSE frame');
 await T('optimizer-stream').getByRole('heading',{name:reply1Title}).waitFor();
 const firstPreviewMs=Math.round(performance.now()-fixtureFirstWrite);
 assert.equal(await T('optimizer-turn').count(),0);
 assert.equal(await T('optimizer-stream-cursor').evaluate(el=>getComputedStyle(el).animationName),'none');
 endSse(pendingResponse,reply1Tail);
 await T('optimizer-answer').getByRole('heading',{name:reply1Title}).waitFor();
 await T('optimizer-stream').waitFor({state:'hidden'});
 assert.deepEqual(await T('optimizer-answer').locator('ol li').allTextContents(),['比较同一目录中的子文件夹大小。','暂时不删文件。']);
 assert.equal(await T('optimizer-answer').locator('strong').innerText(),'子文件夹大小');
 assert.equal(await T('optimizer-answer').locator('a,img,script,iframe,button').count(),0);
 mode='ok';
 const sent=calls.at(-1).messages;assert.equal(calls.length,2);assert.equal(sent[0].role,'system');assert.equal(sent.at(-1).content,first);
 assert.ok(sent[0].content.includes('Windows 电脑优化与流氓软件治理'));assert.ok(sent[0].content.includes('# 性能、开机与硬件判断'));
 assert.ok(!sent[0].content.includes('# 浏览器通知、捆绑软件与复发入口')&&!sent[0].content.includes('# 安全保全、扫描与系统恢复'));
 assert.ok(!sent.some(m=>m.content.includes(urgent)));
 const tool=T('optimizer-open-tool');await tool.waitFor();await tool.click();await T('disk-manual-path').waitFor();
 assert.equal(await T('disk-row').count(),0);assert.equal(calls.length,2);
 await openAi();await T('optimizer-answer').getByRole('heading',{name:reply1Title}).waitFor();
 await ask(second);await T('optimizer-answer').filter({hasText:reply2}).waitFor();
 await T('optimizer-answer').filter({hasText:'回复达到模型输出上限，可继续追问展开'}).waitFor();
 assert.equal(calls.length,3);assert.deepEqual(calls.at(-1).messages.slice(1).map(x=>[x.role,x.content]),[['user',first],['assistant',reply1],['user',second]]);
 evidence.optimizerWindow=await sizeForReview(1280,800);
 await page.screenshot({path:path.join(out,'02-optimizer.png'),animations:'disabled'});
 mark('先收到原生 SSE 预览、再通过安全 Markdown 渲染最终；JSON length 留下提示，追问保留上下文',{modelTurns:2,firstPreviewMs});
 await T('optimizer-question').fill('下一轮的未发送草稿');
 await T('optimizer-settings').click();await T('ai-model').waitFor();
 await T('ai-model').fill(alternateModel);
 await T('ai-config-save').click();await T('ai-config-status').filter({hasText:'已保存'}).waitFor();
 assert.equal(calls.length,3);assert.equal(modelCalls.length,1);
 expectedModel=alternateModel;
 await T('ai-config-back').click();await T('optimizer-question').waitFor();
 assert.equal(await T('optimizer-question').inputValue(),'下一轮的未发送草稿');
 assert.equal(await T('optimizer-turn').count(),2);
 await T('optimizer-model').filter({hasText:alternateModel}).waitFor();
 await ask('我想记录开机慢的时刻。');
 await T('optimizer-answer').filter({hasText:'先记录发生时间和可重复的现象'}).waitFor();
 assert.deepEqual(calls.at(-1).messages.slice(1).map(x=>x.content),[first,reply1,second,reply2,'我想记录开机慢的时刻。']);
 assert.ok(!calls.at(-1).messages.some(x=>x.content.includes('回复达到模型输出上限')));
 mark('同地址换模型保留会话和草稿；仅发送已核准内容，不把本地截断提示传给服务');
 mode='moderate';
 await ask('我想先了解哪些已有迹象值得记录。');
 const moderate=T('optimizer-answer').filter({hasText:'ms-settings:notifications'});
 await moderate.getByRole('heading',{name:'核对范围'}).waitFor();
 await moderate.getByText('助手不会自动执行任何系统操作，如需核查请自行谨慎确认').waitFor();
 assert.equal(await moderate.locator('a,button').count(),0);
 mode='ok';
 mark('正常系统工具术语保留并附提示，不呈现可点击入口');
 const n=calls.length;
 await ask(secret);await T('optimizer-answer').filter({hasText:/疑似凭据/}).waitFor();
 assert.equal(calls.length,n);assert.ok(!(await T('optimizer-page').innerText()).includes('654321'));assert.equal(await T('optimizer-question').inputValue(),'');
 await ask(urgent);await T('optimizer-answer').filter({hasText:/存储故障/}).waitFor();assert.equal(calls.length,n);
 assert.equal(await T('optimizer-open-tool').count(),0);
 await clearChat();mark('配置 API 后，明确的存储危急和疑似凭据仍只在本地处理，不把此前的紧急内容拼入云对话');
 mode='stream-cancel';pendingResponse=null;await ask('我想聊一下开机慢。');await until(()=>pendingResponse,'pending local HTTP request');
 await T('optimizer-stream').filter({hasText:'这是一条独立的待核查建议'}).waitFor();
 await T('optimizer-cancel').click();await until(async()=>!(await T('optimizer-question').isDisabled()),'cancel response');
 const once=calls.length;endSse(pendingResponse,'不应出现在对话中的延迟回复');
 await T('optimizer-stream').waitFor({state:'hidden'});await sleep(200);
 assert.equal(await T('optimizer-turn').count(),0);assert.equal(calls.length,once);mode='ok';
 mark('取消正在流式输出的请求后预览立即清除；迟到回复未入历史、无自动重试');
 // Observe only a boolean, never store/reprint any raw reply payload or synthetic credential.
 await page.evaluate(parts=>{
   let echoed=false;
   window.chrome.webview.addEventListener('message',({data})=>{
     const serialized=JSON.stringify(data)??'';
     if(parts.some(part=>serialized.includes(part))) echoed=true;
   });
   window.p0KeyEchoed=()=>echoed;
 },[key.slice(0,20),key.slice(20)]);
 for(const [failure, expectedNotice] of [
   ['stream-drop',/回复流未正常结束/],['reject',/验证失败/],['redirect',/重定向/],['key-echo',/未返回可用/],
 ]){
   mode=failure;
   const prior=calls.length;
   await ask('请帮我判断登录后变慢的时点。');
   await T('optimizer-status').filter({hasText:expectedNotice}).waitFor();
   await T('optimizer-stream').waitFor({state:'hidden'});
   assert.equal(await T('optimizer-turn').count(),0);
   assert.equal(calls.length,prior+1);
   const body=await T('optimizer-page').innerText();
   assert.ok(!body.includes(key.slice(0,20))&&!body.includes(key.slice(20)));
 }
 assert.equal(cross,0);
 assert.equal(await page.evaluate(()=>window.p0KeyEchoed()),false,'no fragment was ever emitted to WebView');
 mark('断流、401、重定向、跨事件 Key 回显分别作废本轮，无重试或跨地址请求');
 mode='rejected-output';
 await ask('如何描述卡顿时的窗口反应？');
 await T('optimizer-answer').filter({hasText:'在线回复未采用'}).waitFor();
 assert.equal(await T('optimizer-page').locator('script,iframe').count(),0);
 assert.ok(!(await T('optimizer-page').innerText()).includes('inert sample'));
 await T('optimizer-stream').waitFor({state:'hidden'});
 mark('危险标签未渲染，安全本机建议替换流式预览');
 mode='ok';
 await clearChat();
 await T('optimizer-attachment-disk').waitFor();
 assert.equal(await T('optimizer-attachment-disk').isDisabled(),true,'entry neither reads disk nor enables an unavailable snapshot');
 const user=os.userInfo().username, hostName=os.hostname();
 diagnosticRoot=await fs.mkdtemp(path.join(os.tmpdir(),'FolderLens-diag-'));
 const disk=path.join(diagnosticRoot,user,hostName);
 const childName='FolderLens-QA-5931.bin', denyName='token=private-fixture-7521.txt';
 await fs.mkdir(disk,{recursive:true});
 await fs.writeFile(path.join(disk,childName),Buffer.alloc(5931));
 await fs.writeFile(path.join(disk,denyName),Buffer.alloc(7));
 await T('nav-disk').click();
 await T('disk-manual-path').fill(disk);await T('disk-scan-path').click();
 await T('disk-row').filter({hasText:childName}).waitFor();
 await openAi();
 assert.equal(await T('optimizer-attachment-disk').isChecked(),false);
 const beforePreview=calls.length;
 const sanitized=await approveDiskAttachment();
 assert.equal(calls.length,beforePreview,'preview must not contact the service');
 assert.match(sanitized,/<USER>/);
 if(hostName.toLowerCase()!==user.toLowerCase())assert.match(sanitized,/<HOST>/);
 assert.ok(sanitized.includes(childName)&&sanitized.includes('5931')&&sanitized.includes('[已脱敏]'));
 for(const hidden of [user,hostName,'private-fixture-7521']){
   assert.ok(!sanitized.toLowerCase().includes(hidden.toLowerCase()),'private source string reached preview');
 }
 const bound=Buffer.byteLength(sanitized,'utf8');assert.ok(bound>0&&bound<=8192);
 await ask('我想看当前扫描中应该先核对哪些占用。');
 await T('optimizer-turn-attachments').filter({hasText:'磁盘摘要'}).waitFor();
 assert.equal(calls.length,beforePreview+1);
 const payload=calls.at(-1).messages.at(-1).content;
 const prefix='\n\n[本轮用户主动附带的脱敏诊断摘要]\n';
 assert.ok(payload.includes(prefix));
 assert.equal(payload.slice(payload.indexOf(prefix)+prefix.length),sanitized,'sent bytes must equal the complete preview');
 assert.equal(await T('optimizer-attachment-disk').isChecked(),false);
 const unselected='下一步我想先记录观察时间。';
 await ask(unselected);await until(()=>calls.length===beforePreview+2,'unselected follow-up');
 await until(async()=>await T('optimizer-turn').count()===2,'follow-up turn');
 assert.deepEqual(calls.at(-1).messages.map(x=>x.role),['system','user']);
 assert.equal(calls.at(-1).messages.at(-1).content,unselected);
 assert.ok(!calls.at(-1).messages.some(x=>x.content.includes(childName)));
 const beforeBlock=calls.length;
 await approveDiskAttachment();await ask(secret);
 await T('optimizer-answer').filter({hasText:'发现疑似凭据'}).waitFor();
 assert.equal(await T('optimizer-turn').last().getByTestId('optimizer-turn-attachments').count(),0);
 await approveDiskAttachment();await ask(urgent);
 await T('optimizer-answer').filter({hasText:'存储故障'}).waitFor();
 assert.equal(await T('optimizer-turn').last().getByTestId('optimizer-turn-attachments').count(),0);
 assert.equal(calls.length,beforeBlock);
 mark('手动磁盘快照预览零请求、逐字匹配请求、路径和字段脱敏；未勾选不重带，高危和凭据拦截不外发',
   {utf8Bytes:bound,previewRequests:0,blockedRequests:0,followupAttached:false});
 await clearChat();
 // Real cleanup-risk UI with a single consent in the normal privacy-mode provider.
 // Static system descriptors only: the published acceptance profile still cannot launch maintenance tools.
 const privacyBytes=await fs.readFile(configFile);
 const riskRaw=(items)=>page.evaluate(ids=>new Promise((resolve,reject)=>{
   const id=crypto.randomUUID(), web=window.chrome.webview;
   const timeout=setTimeout(()=>{web.removeEventListener('message',receive);reject(new Error('Risk RPC did not reply'));},5000);
   function receive(e){if(e.data?.id!==id)return;clearTimeout(timeout);web.removeEventListener('message',receive);resolve(e.data);}
   web.addEventListener('message',receive);
   web.postMessage({v:1,id,op:'cleanup.ai.assess',args:{revision:'invalid',items:ids}});
 }),items);
 assert.equal((await riskRaw(['winsxs.cleanup'])).kind,'error','not a temp view');
 await T('nav-temp').click();await T('temp-section-l2').click();
 await T('cleanup-ai-system').waitFor();
 assert.equal((await riskRaw(['0'.repeat(32)])).kind,'error','unissued opaque ID');
 assert.deepEqual(cleanupCalls,[]);
 const riskConsent=page.getByRole('dialog',{name:'将元数据发送给 AI？'});
 mode='cleanup-risk';
 const riskWindowCount=win('info').visibleWindows;
 await T('cleanup-ai-system').click();await riskConsent.waitFor();
 assert.equal(await T('cleanup-ai-endpoint').textContent(),baseUrl);
 assert.ok(await riskConsent.getByRole('button',{name:'取消',exact:true}).evaluate(x=>x===document.activeElement));
 await riskConsent.getByRole('button',{name:'取消',exact:true}).click();
 await until(()=>T('cleanup-ai-system').isEnabled(),'Web risk cancel settled');
 assert.deepEqual(cleanupCalls,[]);
 await T('cleanup-ai-system').click();await riskConsent.waitFor();
 await riskConsent.getByRole('button',{name:'确认发送',exact:true}).click();
 await T('cleanup-ai-status').filter({hasText:'已判别 4 项'}).waitFor();
 assert.equal(win('info').visibleWindows,riskWindowCount,'one Web approval suffices, no native modal');
 assert.deepEqual(cleanupCalls,[4]);
 const winsxsBadge=T('maintenance-winsxs').getByTestId('cleanup-risk-badge');
 await winsxsBadge.click();
 await T('cleanup-risk-detail').getByText('这是显卡/游戏相关系统组件的资料。',{exact:true}).waitFor();
 // The host normalizes the full-width comma before checking and displaying advice.
 await T('cleanup-risk-detail').getByText('核对用途后,可以清理。',{exact:true}).waitFor();
 assert.doesNotMatch(await T('cleanup-risk-detail').innerText(),/以下为这批项目的说明|请根据本机提示核对/);
 await T('cleanup-risk-detail').getByRole('button',{name:'关闭'}).click();
 const hibernateBadge=T('maintenance-hibernate').getByTestId('cleanup-risk-badge');
 assert.match(await hibernateBadge.innerText(),/中风险/);
 await hibernateBadge.click();await T('cleanup-ai-raised').waitFor();
 await T('cleanup-risk-detail').getByRole('button',{name:'关闭'}).click();
 await T('cleanup-ai-system').click();
 await T('cleanup-ai-status').filter({hasText:'未重复发送'}).waitFor();
 assert.equal(await riskConsent.count(),0,'fully cached result need not ask to send again');
 assert.deepEqual(cleanupCalls,[4]);
 assert.ok(privacyBytes.equals(await fs.readFile(configFile)),'manual risk judgement must not change provider opt-in');
 mark('隐私模式批量风险判别仅一次 Web 确认；取消零请求，同批兼容回复与被降级的休眠风险分别处理，重复只读缓存',
   {requests:cleanupCalls.length,items:cleanupCalls[0],webCancelSent:0,nativeModal:false,implicitOptIn:false});
 mode='ok';await openAi();
 const privacy=T('ai-diagnostic-mode').filter({hasText:'隐私模式（不自动读取）'});
 const enabled=T('ai-diagnostic-mode').filter({hasText:'自主诊断（只读）'});
 const bytesBefore=await fs.readFile(configFile);
 const beforeConsent=[calls.length,modelCalls.length,autoCalls.length];
 const windowsBeforeConsent=win('info').visibleWindows;
 const webConsent=await openDiagnosticConsent();
 await T('ai-diagnostic-redact').uncheck();
 await T('ai-diagnostic-unredacted').waitFor();
 await webConsent.getByRole('button',{name:'取消',exact:true}).click();
 await webConsent.waitFor({state:'hidden'});
 assert.equal(win('info').visibleWindows,windowsBeforeConsent,'browser cancellation must not open a native dialog');
 assert.ok(bytesBefore.equals(await fs.readFile(configFile)),'browser cancellation must not rewrite config');
 let consent=await openDiagnosticConsent();
 await consent.getByRole('button',{name:'继续确认',exact:true}).click();
 const nativeCancel=win('diagnosticsCancel',['-Match',baseUrl]);
 assert.equal(nativeCancel.title,'确认 AI 自主只读诊断');
 await consent.waitFor({state:'hidden'});
 await privacy.waitFor();await until(()=>privacy.isEnabled(),'native cancellation settles');
 assert.ok(bytesBefore.equals(await fs.readFile(configFile)),'native cancellation must not rewrite config');
 consent=await openDiagnosticConsent();
 await consent.getByRole('button',{name:'继续确认',exact:true}).click();
 const nativeAccept=win('diagnosticsAccept',['-Match',baseUrl]);
 assert.equal(nativeAccept.title,'确认 AI 自主只读诊断');
 await enabled.waitFor();await T('optimizer-autonomous-scope').waitFor();
 await T('optimizer-attachments').waitFor({state:'hidden'});
 assert.ok(!bytesBefore.equals(await fs.readFile(configFile)),'confirmed opt-in must persist');
 assert.deepEqual([calls.length,modelCalls.length,autoCalls.length],beforeConsent);
 mark('默认隐私；网页与原生分别取消均不保存，原生默认取消，双重确认仅改配置不访问服务');

 await fs.mkdir(autoFixtureBase,{recursive:true});
 autonomousRoot=await fs.mkdtemp(path.join(autoFixtureBase,'AI tool fixture '));
 await fs.writeFile(path.join(autonomousRoot,autoName),Buffer.alloc(5931));
 await fs.writeFile(path.join(autonomousRoot,autoPrivate),'encoded synthetic private fixture');
 const filesBefore=await verifyAutoFixture();
 const nativeProgress=await page.evaluateHandle(()=>{
   let requestId;
   const states=[];
   const observe=({data})=>{
     if(data?.kind!=='progress'||!data.tool)return;
     if(states.length>=3)return;
     requestId??=data.id;
     if(data.v!==1||typeof requestId!=='string'||data.id!==requestId||
        Object.keys(data).sort().join(',')!=='id,kind,tool,v'){
       states.push('invalid');return;
     }
     const keys=Object.keys(data.tool).join(',');
     states.push(keys==='label'&&data.tool.label==='目录占用'?'read':
       keys==='phase'&&data.tool.phase==='waiting'?'waiting':'invalid');
   };
   window.chrome.webview.addEventListener('message',observe);
   return {states,stop:()=>window.chrome.webview.removeEventListener('message',observe)};
 });
 mode='autonomous';
 await ask(autoQuestion);
 await until(()=>pendingAutoResponse,'observed native tool result and waiting for final model reply');
 const toolProgress=T('optimizer-tool-progress');
 const waiting=toolProgress.filter({hasText:'正在等待 AI 回复…'});
 await waiting.waitFor();
 assert.equal((await waiting.innerText()).trim(),'正在等待 AI 回复…');
 assert.deepEqual(await nativeProgress.evaluate(x=>x.states),['read','waiting'],'native progress must report read then waiting, without tool data');
 assert.equal(await toolProgress.filter({hasText:'正在只读查看：目录占用…'}).count(),0,'read label must not linger after results have been sent');
 assert.equal(await T('optimizer-cancel').isEnabled(),true);
 assert.equal(await T('optimizer-tool-trace').count(),0,'trace only belongs to the completed turn');
 assert.equal(await T('optimizer-stream').count(),0,'autonomous runs do not stream unreviewed model text');
 reply(pendingAutoResponse,autoAnswer);pendingAutoResponse=null;
 await T('optimizer-answer').filter({hasText:autoAnswer}).waitFor();
 await toolProgress.waitFor({state:'hidden'});
 const trace=T('optimizer-tool-trace'), traceSummary=trace.locator('summary'), traceItem=trace.getByTestId('optimizer-tool-trace-item');
 await traceSummary.filter({hasText:'本轮 AI 只读查看了 1 项本机信息'}).waitFor();
 assert.equal(await trace.evaluate(x=>x.open),false);
 assert.equal(await traceItem.isVisible(),false);
 await traceSummary.click();
 await traceItem.waitFor();
 const visibleTrace=await traceItem.innerText();
 assert.match(visibleTrace,/目录占用/);
 assert.match(visibleTrace,/部分/);
 assert.ok(!visibleTrace.includes(autoPrivate)&&!visibleTrace.includes(key),'trace must not surface private file or key');
 assert.deepEqual(await verifyAutoFixture(),filesBefore,'read-only diagnostics must not change fixture files');
 assert.deepEqual(autoCalls.map(x=>x.stage),['request','tool']);
 mark('真实包先发只读工具进度，再显示等待 AI；回复后轨迹默认折叠，仅合成文件元数据外发，文件未改动',
   {toolRequests:autoCalls.length,toolResults:1,toolResultBytes:autoCalls[1].bytes,readThenWait:true,fixtureFileCount:filesBefore.length,modifiedFiles:0});

 const beforeAutonomousBlock=[calls.length,modelCalls.length,autoCalls.length];
 await ask(urgent);
 await T('optimizer-turn').last().getByTestId('optimizer-answer').filter({hasText:'存储故障'}).waitFor();
 assert.equal(await T('optimizer-turn').last().getByTestId('optimizer-tool-trace').count(),0);
 await ask(secret);
 await T('optimizer-turn').last().getByTestId('optimizer-answer').filter({hasText:'发现疑似凭据'}).waitFor();
 assert.equal(await T('optimizer-turn').last().getByTestId('optimizer-tool-trace').count(),0);
 assert.equal(await T('optimizer-tool-progress').count(),0);
 assert.deepEqual(await nativeProgress.evaluate(x=>x.states),['read','waiting'],'locally blocked questions must not report a tool event');
 await nativeProgress.evaluate(x=>x.stop());
 await nativeProgress.dispose();
 assert.deepEqual([calls.length,modelCalls.length,autoCalls.length],beforeAutonomousBlock);
 await openConfig();
 await enabled.waitFor();
 await enabled.click();
 await page.getByRole('dialog',{name:'管理自主诊断（只读）'}).waitFor();
 await T('ai-diagnostic-privacy').click();
 await privacy.waitFor();
 await openAi();
 await privacy.waitFor();
 await T('optimizer-autonomous-scope').waitFor({state:'hidden'});
 await T('optimizer-attachments').waitFor();
 assert.equal(await T('optimizer-attachment-disk').isChecked(),false);
 assert.deepEqual([calls.length,modelCalls.length,autoCalls.length],beforeAutonomousBlock);
 mode='ok';
 // Changing diagnostic modes must not itself lift a live storage-protection latch.
 const carriedRisk='我想记录上面报告的异常时间。';
 await ask(carriedRisk);
 const riskTurn=T('optimizer-turn').filter({hasText:carriedRisk});
 await riskTurn.getByTestId('optimizer-answer').filter({hasText:'存储故障'}).waitFor();
 assert.deepEqual([calls.length,modelCalls.length,autoCalls.length],beforeAutonomousBlock);
 await clearChat();
 const privacyQuestion='我现在想先记录上面的问题发生时间。';
 await ask(privacyQuestion);
 await until(()=>calls.length===beforeAutonomousBlock[0]+1,'privacy mode answer after leaving diagnostics');
 await T('optimizer-turn').last().getByTestId('optimizer-answer').filter({hasText:'先记录发生时间'}).waitFor();
 assert.ok(calls.at(-1).messages.every(x=>!x.content.includes(autoName)&&!x.content.includes('【本机只读观测数据】')),
   'a subsequent privacy request must not carry previous tool results');
 mark('自主模式仍拦截高风险和凭据、无工具请求；在设置切回隐私模式恢复手动勾选，不复用工具结果',
   {blockedRequests:0,manualRestored:true,toolResultsReused:false});
 await closeHost();await boot();await openConfig();
 assert.equal(await T('ai-base-url').inputValue(),baseUrl);assert.equal(await T('ai-model').inputValue(),alternateModel);assert.equal(await T('ai-key').inputValue(),'');
 await openAi();assert.equal(await T('optimizer-turn').count(),0);assert.equal(await T('optimizer-question').inputValue(),'');
 await openConfig();mode='reject';const pre=calls.length;await probe('确认测试');await T('ai-config-status').filter({hasText:/API Key|验证失败/}).waitFor();
 assert.equal(calls.length,pre+1);assert.ok(!(await page.locator('body').innerText()).includes(key));
 mode='redirect';await probe('确认测试');await T('ai-config-status').filter({hasText:/重定向/}).waitFor();assert.equal(cross,0);
 mark('同一用户重启后配置可用、会话不落盘；401 不显示服务端原文，重定向不转发 Key');
 const beforeClear=calls.length;
 await T('ai-config-remove').click();await confirm('取消');assert.equal(await T('ai-base-url').inputValue(),baseUrl);
 await T('ai-config-remove').click();await confirm('确认移除');await until(async()=>await T('ai-base-url').inputValue()==='','config cleared');
 await openAi();assert.match(await T('optimizer-send').innerText(),/本地/);assert.equal(calls.length,beforeClear);
 mark('移除配置默认取消；确认移除后恢复仅本地，不联系原服务');
 assert.deepEqual(clientErrors,[]);evidence.ok=true;
}catch(e){evidence.ok=false;evidence.error=String(e.stack||e.message).replaceAll(key,'[fixture redacted]');console.error(evidence.error);process.exitCode=1;}
finally{
 try{await closeHost();}catch(e){evidence.closeError=String(e.message).replaceAll(key,'[redacted]');process.exitCode=1;}
 try{await cleanProfile();evidence.fixtureRemoved=true;}catch(e){evidence.cleanupError=String(e.message).replaceAll(key,'[redacted]');process.exitCode=1;}
 if(diagnosticRoot)try{
   const owned=await fs.realpath(diagnosticRoot), tempRoot=await fs.realpath(os.tmpdir());
   assert.ok(/^FolderLens-diag-[A-Za-z0-9]{6}$/.test(path.relative(tempRoot,owned)));
   await fs.rm(owned,{recursive:true,force:false,maxRetries:8,retryDelay:200});
   evidence.diagnosticFixtureRemoved=true;
 }catch(e){evidence.diagnosticCleanupError='Diagnostic fixture cleanup did not complete.';process.exitCode=1;}
 if(autonomousRoot)try{
   const owned=await fs.realpath(autonomousRoot), base=await fs.realpath(autoFixtureBase);
   assert.ok(/^AI tool fixture [A-Za-z0-9]{6}$/.test(path.relative(base,owned)));
   assert.equal((await fs.lstat(autonomousRoot)).isSymbolicLink(),false);
   await fs.rm(owned,{recursive:true,force:false,maxRetries:8,retryDelay:200});
   evidence.autonomousFixtureRemoved=true;
 }catch(e){evidence.autonomousCleanupError='Autonomous fixture cleanup did not complete.';process.exitCode=1;}
 for(const s of [server,alternative]){s.closeAllConnections();await new Promise(r=>s.close(r));}
 evidence.totalFixtureRequests=calls.length+modelCalls.length+autoCalls.length;evidence.chatRequests=calls.length;
 evidence.autonomousRequests=autoCalls.length;evidence.autonomousToolResults=autoCalls.filter(x=>x.stage==='tool').length;
 evidence.modelListRequests=modelCalls.length;evidence.redirectTargetRequests=cross;evidence.ended=new Date().toISOString();
 await fs.writeFile(path.join(out,'result.json'),JSON.stringify(evidence,null,2));console.log('Report:',out);
}
