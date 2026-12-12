import test from 'node:test';
import assert from 'node:assert/strict';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import {once} from 'node:events';
import {createHash} from 'node:crypto';
import {mkdtemp,mkdir,writeFile,readFile,rm,symlink} from 'node:fs/promises';
import {createResearchServer} from './green-weeks-server.mjs';

const hash=bytes=>createHash('sha256').update(bytes).digest('hex');
const week={week_from:'2026-12-07',week_to:'2026-12-11',latest_candle_date:'2026-12-11'};
const stock={instrument_id:12,symbol:'EXAMPLE',name:'Example Industries',exchange:'NSE',cap_group:'large',market_cap_inr_crore:150000,move_pct:10,min_price:100,min_date:'2026-12-07',max_price:110,max_date:'2026-12-09',daily:[{date:'2026-12-07',open:101,high:105,low:100,close:104},{date:'2026-12-09',open:107,high:110,low:106,close:109}]};
async function fixture(t,aiGateway){
 const base=await mkdtemp(path.join(os.tmpdir(),'dream-alpha-dashboard-')),root=path.join(base,'Queries'),assets=path.join(base,'dashboard');
 await mkdir(root);await mkdir(assets);await writeFile(path.join(assets,'index.html'),'<!doctype html><html><head><title>Query dashboard</title><link rel="stylesheet" href="/dashboard/styles.css"><script type="module" src="/dashboard/app.mjs"></script></head><body><main id="app">Queries</main></body></html>');
 for(const name of ['styles.css','app.mjs','model.mjs'])await writeFile(path.join(assets,name),name==='styles.css'?'body{color:teal}':'export const ok=true;');
 for(const type of ['green-weeks','weekly-movers']){await writeFile(path.join(assets,type+'.html'),`<!doctype html><title>${type} own page</title><a href="/">Back to all queries</a><link rel="stylesheet" href="/dashboard/${type}.css"><main>${type} independent content</main>`);await writeFile(path.join(assets,type+'.css'),`body{--query-page:${type}}`);}
 await writeFile(path.join(assets,'private.json'),'not public');
 const server=await createResearchServer({root,assets,aiGateway});server.listen(0,'127.0.0.1');await once(server,'listening');
 t.after(async()=>{await new Promise(resolve=>server.close(resolve));const safe=path.resolve(base);assert.ok(safe.startsWith(path.resolve(os.tmpdir())+path.sep));await rm(safe,{recursive:true,force:true});});
 return{root,assets,base,url:`http://127.0.0.1:${server.address().port}`};
}
async function saveQuery(f,id,{type='green-weeks',title='Saved <research>',state='completed',summary={cells:[]},verified=true,range=week}={}){
 const directory=path.join(f.root,id);await mkdir(path.join(directory,'ui'),{recursive:true});
 const query={title,type,query_type:type,...range,as_of_date:range.week_to},body=type==='weekly-movers'?{producer:'DreamAlpha.WeeklyMovers/v1',...range,stocks:[stock],...summary}:summary;
 const files={'query.json':JSON.stringify(query),'summary.json':JSON.stringify(body),'verification.json':JSON.stringify({status:verified?'passed':'failed'}),'coverage.json':JSON.stringify({total:1}), 'movers.csv':'symbol,move_pct\nEXAMPLE,10\n'};
 for(const [name,text]of Object.entries(files))await writeFile(path.join(directory,name),text);
 await writeFile(path.join(directory,'manifest.json'),JSON.stringify({query_id:id,files:Object.entries(files).map(([name,text])=>({path:name,bytes:Buffer.byteLength(text),sha256:hash(Buffer.from(text))}))}));
 await writeFile(path.join(directory,'status.json'),JSON.stringify({status:state}));await writeFile(path.join(directory,'ui/index.html'),'<!doctype html><h1>Native saved research</h1>');return directory;
}
function raw(url,requestPath,{method='GET',headers={}}={}){return new Promise((resolve,reject)=>{const target=new URL(url),request=http.request({hostname:target.hostname,port:target.port,path:requestPath,method,headers:{Host:target.host,...headers}},response=>{let body='';response.on('data',chunk=>body+=chunk);response.on('end',()=>resolve({status:response.statusCode,body,headers:response.headers}));});request.on('error',reject);request.end();});}

test('AI preview resolves only verified canonical extrema and refuses altered saved input',async t=>{
 const submissions=[];const f=await fixture(t,{baseUrl:'http://127.0.0.1:8792',secret:'private',fetchImpl:async(_url,options)=>{submissions.push(JSON.parse(options.body));return Response.json({prompt:'approved'});}});
 const id='query-005-ai-preview';const directory=await saveQuery(f,id,{type:'weekly-movers'});
 const session=await fetch(f.url+'/api/ai/session'),cookie=session.headers.get('set-cookie').split(';')[0],{csrfToken}=await session.json();
 const send=()=>fetch(f.url+'/api/ai/review-preview',{method:'POST',headers:{Origin:f.url,Cookie:cookie,'X-DreamAlpha-Csrf':csrfToken,'Content-Type':'application/json'},body:JSON.stringify({queryId:id,instrumentId:12,modelRowId:1,billingRoute:'chatgpt_allowance'})});
 assert.equal((await send()).status,200);assert.deepEqual(submissions[0].stockContext,{queryId:id,instrumentId:12,companyName:'Example Industries',symbol:'EXAMPLE',exchange:'NSE',weekFrom:week.week_from,weekTo:week.week_to,lowPrice:'100',highPrice:'110'});
 assert.doesNotMatch(JSON.stringify(submissions[0].stockContext),/daily|market_cap|announcements|portfolio/);
 await writeFile(path.join(directory,'summary.json'),JSON.stringify({...week,stocks:[{...stock,min_price:1}]}));assert.equal((await send()).status,404);assert.equal(submissions.length,1);
 for(const pathname of ['/api/ai/../reviews','/api/ai/%2e%2e/reviews','/api/ai/%00/status','/api/ai/%2fstatus'])assert.ok([400,403].includes((await raw(f.url,pathname)).status),pathname);
});

test('dashboard shell/assets and native study links share read-only origin',async t=>{
 const f=await fixture(t);const id='query-001-test';await saveQuery(f,id);const home=await fetch(f.url+'/');assert.equal(home.status,200);const html=await home.text();assert.match(html,/\/dashboard\/app.mjs/);assert.match(html,/Saved &lt;research&gt;/);assert.match(html,new RegExp('/'+id+'/ui/index.html'));assert.match(home.headers.get('content-security-policy'),/script-src 'self'/);assert.equal((await fetch(f.url+'/dashboard/index.html')).status,200);
 for(const name of ['styles.css','app.mjs','model.mjs']){const response=await fetch(f.url+'/dashboard/'+name);assert.equal(response.status,200);assert.match(response.headers.get('content-type'),name==='styles.css'?/text\/css/:/javascript/);}
 const head=await fetch(f.url+'/dashboard/app.mjs',{method:'HEAD'});assert.equal(head.status,200);assert.equal(await head.text(),'');assert.equal((await fetch(f.url+`/${id}/ui/index.html`)).status,200);
});
test('dashboard groups all green studies and discovers other query tiles without restart',async t=>{
 const f=await fixture(t);for(const number of [1,2,3])await saveQuery(f,`query-00${number}-green`);
 let response=await (await fetch(f.url+'/api/dashboard')).json();assert.deepEqual(response.tiles.map(tile=>tile.id),['weekly-movers','green-weeks']);assert.equal(response.tiles.find(tile=>tile.id==='green-weeks').count,3);assert.equal(response.tiles.find(tile=>tile.id==='weekly-movers').ready,false);
 await saveQuery(f,'query-004-other',{type:'other-study',title:'Another saved question'});response=await (await fetch(f.url+'/api/dashboard')).json();assert.equal(response.tiles.at(-1).title,'Another saved question');assert.equal(response.queries.length,4);assert.ok(!response.queries.some(query=>'payload'in query));
});
test('weekly movers returns canonical evidence plus frontend aliases only after verification',async t=>{
 const f=await fixture(t),id='query-004-weekly';await saveQuery(f,id,{type:'weekly-movers'});const result=await (await fetch(f.url+'/api/weekly-movers')).json();assert.equal(result.query_id,id);assert.deepEqual(result.stocks,[stock]);assert.deepEqual(result.companies,result.stocks);assert.equal(result.week_from,week.week_from);assert.equal(result.data_as_of,week.latest_candle_date);assert.equal(result.verification.status,'passed');assert.equal(result.files.movers,`/${id}/movers.csv`);
 const items=await (await fetch(f.url+'/api/queries')).json();assert.equal(items[0].type,'weekly-movers');assert.equal(items[0].ready,true);assert.equal(items[0].url,'/weekly-movers/');const redirect=await fetch(f.url+'/'+id,{redirect:'manual'});assert.equal(redirect.status,302);assert.equal(redirect.headers.get('location'),'/weekly-movers/');assert.equal((await fetch(f.url+`/${id}/movers.csv`)).status,200);
});
test('weekly selection excludes failed, unverified, changed and malformed newer results',async t=>{
 const f=await fixture(t),good='query-001-good';await saveQuery(f,good,{type:'weekly-movers'});
 await saveQuery(f,'query-002-failed',{type:'weekly-movers',state:'failed'});await saveQuery(f,'query-003-unverified',{type:'weekly-movers',verified:false});const changed=await saveQuery(f,'query-004-changed',{type:'weekly-movers'});await writeFile(path.join(changed,'summary.json'),JSON.stringify({...week,stocks:[]}));await saveQuery(f,'query-005-malformed',{type:'weekly-movers',summary:{stocks:[null]}});
 const result=await (await fetch(f.url+'/api/weekly-movers')).json();assert.equal(result.query_id,good);const items=await (await fetch(f.url+'/api/queries')).json();assert.deepEqual(items.filter(item=>item.ready).map(item=>item.id),[good]);
});
test('weekly selection uses latest covered week ahead of an older replay with a higher query number',async t=>{
 const f=await fixture(t);await saveQuery(f,'query-001-current',{type:'weekly-movers'});const oldRange={week_from:'2026-11-30',week_to:'2026-12-04',latest_candle_date:'2026-12-04'},oldStock={...stock,min_date:'2026-11-30',max_date:'2026-12-02'};await saveQuery(f,'query-999-old-replay',{type:'weekly-movers',range:oldRange,summary:{stocks:[oldStock]}});assert.equal((await (await fetch(f.url+'/api/weekly-movers')).json()).query_id,'query-001-current');
});
test('no completed verified weekly output yields clear 404 rather than invented rows',async t=>{
 const f=await fixture(t);await saveQuery(f,'query-001-weekly',{type:'weekly-movers',summary:{stocks:null}});const response=await fetch(f.url+'/api/weekly-movers');assert.equal(response.status,404);const body=await response.json();assert.equal(body.error,'weekly_movers_not_ready');assert.deepEqual(body.stocks,[]);assert.equal((await fetch(f.url+'/api/weekly-movers',{method:'HEAD'})).status,404);
});
test('weekly gate rejects same-day extrema, invalid calendar dates, missing price evidence and nonfinite values',async t=>{
 const f=await fixture(t);let number=1;for(const item of [{...stock,max_date:stock.min_date},{...stock,min_date:'2026-13-01'},{...stock,min_price:null},{...stock,move_pct:'10'}])await saveQuery(f,`query-00${number++}-bad`,{type:'weekly-movers',summary:{stocks:[item]}});assert.equal((await fetch(f.url+'/api/weekly-movers')).status,404);
});
test('dashboard APIs retain Host, method, private-asset and traversal restrictions',async t=>{
 const f=await fixture(t);for(const route of ['/api/dashboard','/api/weekly-movers','/dashboard/app.mjs']){assert.equal((await raw(f.url,route,{method:'POST'})).status,405);assert.equal((await raw(f.url,route,{headers:{Host:'outside.example'}})).status,403);}
 for(const route of ['/dashboard/private.json','/dashboard/unknown.mjs'])assert.equal((await fetch(f.url+route)).status,404);
 for(const route of ['/dashboard/../private.json','/dashboard/%2e%2e/private.json','/dashboard/..%2fprivate.json'])assert.ok([400,403].includes((await raw(f.url,route)).status));
});

test('the safe report renderer is a served dashboard module with the existing origin restrictions',async t=>{
 const f=await fixture(t);await writeFile(path.join(f.assets,'report-markdown.mjs'),'export const renderer=true;');
 const response=await fetch(f.url+'/dashboard/report-markdown.mjs');assert.equal(response.status,200);assert.match(response.headers.get('content-type'),/javascript/);assert.equal(await response.text(),'export const renderer=true;');
 assert.equal((await raw(f.url,'/dashboard/report-markdown.mjs',{method:'POST'})).status,405);assert.equal((await raw(f.url,'/dashboard/report-markdown.mjs',{headers:{Host:'outside.example'}})).status,403);
});
test('query pages have separate HTML and CSS entrypoints while the parent remains the tile shell',async t=>{
 const f=await fixture(t);const home=await (await fetch(f.url+'/')).text();assert.match(home,/Query dashboard/);assert.doesNotMatch(home,/weekly-movers independent content|green-weeks independent content/);
 for(const type of ['green-weeks','weekly-movers']){
  for(const route of [`/${type}`,`/${type}/`,`/dashboard/${type}.html`]){const response=await fetch(f.url+route);assert.equal(response.status,200);assert.match(response.headers.get('content-type'),/text\/html/);const body=await response.text();assert.match(body,new RegExp(type+' own page'));assert.match(body,/Back to all queries/);}
  const head=await fetch(f.url+`/${type}/`,{method:'HEAD'});assert.equal(head.status,200);assert.equal(await head.text(),'');const css=await fetch(f.url+`/dashboard/${type}.css`);assert.equal(css.status,200);assert.match(css.headers.get('content-type'),/text\/css/);
  assert.equal((await raw(f.url,`/${type}/`,{method:'POST'})).status,405);assert.equal((await raw(f.url,`/${type}/`,{headers:{Host:'outside.example'}})).status,403);
 }
 const tiles=(await (await fetch(f.url+'/api/dashboard')).json()).tiles;assert.equal(tiles.find(tile=>tile.id==='green-weeks').url,'/green-weeks/');assert.equal(tiles.find(tile=>tile.id==='weekly-movers').url,'/weekly-movers/');assert.equal((await fetch(f.url+'/dashboard/unapproved.html')).status,404);
});
test('dashboard asset links and query metadata cannot read outside allowed roots',async t=>{
 const f=await fixture(t),outside=path.join(f.base,'outside.json');await writeFile(outside,JSON.stringify({title:'Secret title'}));const id='query-001-linked',directory=await saveQuery(f,id);await rm(path.join(directory,'query.json'));try{await symlink(outside,path.join(directory,'query.json'));}catch(error){if(['EPERM','EACCES'].includes(error.code)){t.skip('File symlink privilege unavailable');return;}throw error;}
 assert.deepEqual(await (await fetch(f.url+'/api/queries')).json(),[]);assert.ok(!(await (await fetch(f.url+'/')).text()).includes('Secret title'));await rm(path.join(f.assets,'model.mjs'));await symlink(outside,path.join(f.assets,'model.mjs'));assert.equal((await fetch(f.url+'/dashboard/model.mjs')).status,403);
});
