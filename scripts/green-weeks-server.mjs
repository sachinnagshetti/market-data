import http from 'node:http';
import {createReadStream} from 'node:fs';
import {createHash} from 'node:crypto';
import {readdir,readFile,realpath,stat} from 'node:fs/promises';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {createAiGateway} from './ai-review-gateway.mjs';
import {startManagedAiHost} from './ai-review-host.mjs';

const here=path.dirname(fileURLToPath(import.meta.url));
const DEFAULT_ROOT=path.resolve(here,'../Data/Queries');
const DEFAULT_ASSETS=path.join(here,'query-dashboard-ui');
const ASSETS=new Set(['index.html','styles.css','app.mjs','model.mjs','ai-review.mjs','report-markdown.mjs','green-weeks.html','weekly-movers.html','green-weeks.css','weekly-movers.css']);
const QUERY=/^query-\d{3,}-[A-Za-z0-9_.+-]+$/;
const TYPES={'.html':'text/html; charset=utf-8','.css':'text/css; charset=utf-8','.mjs':'text/javascript; charset=utf-8','.js':'text/javascript; charset=utf-8','.json':'application/json; charset=utf-8','.csv':'text/csv; charset=utf-8','.md':'text/plain; charset=utf-8','.txt':'text/plain; charset=utf-8','.svg':'image/svg+xml','.gz':'application/gzip'};
const ROOT_FILES=new Set(['query.json','manifest.json','status.json','companies.json','events.json','summary.json','coverage.json','findings.md','events.csv','outcomes.csv','cells.csv','histograms.csv','companies.csv','company-coverage.csv','returns.csv','summary.csv','verification.json','candles.csv.gz','query.txt','snapshot.json','enrichment-review.json','implementation.json','sources.json','raw-verification.json','movers.csv']);
const escape=s=>String(s??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const within=(root,candidate)=>candidate===root||candidate.startsWith(root+path.sep);
const object=value=>value!==null&&typeof value==='object'&&!Array.isArray(value);
const digest=bytes=>createHash('sha256').update(bytes).digest('hex');
const calendarDate=value=>typeof value==='string'&&/^\d{4}-\d{2}-\d{2}$/.test(value)&&Number.isFinite(Date.parse(value+'T00:00:00Z'))&&new Date(value+'T00:00:00Z').toISOString().slice(0,10)===value;
function queryType(query){const kind=String(query?.query_type??query?.type??'green-weeks').trim().toLowerCase().replaceAll('_','-');return kind==='weekly-movers'?'weekly-movers':kind==='green-weeks'||kind.startsWith('green-week')?'green-weeks':kind||'green-weeks';}
async function contained(root,file){const resolved=await realpath(file);if(!within(root,resolved))throw Object.assign(new Error('Path escapes its allowed root.'),{code:'EOUTSIDE'});return resolved;}
async function readDocument(root,file){try{const bytes=await readFile(await contained(root,file));return{data:JSON.parse(bytes.toString('utf8').replace(/^\uFEFF/,'')),bytes};}catch(error){if(error.code==='EOUTSIDE')throw error;return{data:null,bytes:null};}}
function sealedFile(manifest,name,bytes){if(!Array.isArray(manifest?.files)||!bytes)return false;const entries=manifest.files.filter(file=>file.path===name);return entries.length===1&&entries[0].bytes===bytes.length&&entries[0].sha256===digest(bytes);}
function weeklyPayload(id,query,summary,manifest,verification,documents){
  if(!object(summary)||!Array.isArray(summary.stocks)||(verification?.status??verification?.Status)!=='passed')return null;
  for(const name of ['query.json','summary.json','verification.json'])if(!sealedFile(manifest,name,documents[name]?.bytes))return null;
  const from=summary.week_from??query?.week_from??query?.snapshot_from,to=summary.week_to??query?.week_to??query?.snapshot_to;
  if(!calendarDate(from)||!calendarDate(to)||from>to)return null;
  for(const stock of summary.stocks){if(!object(stock)||!Number.isSafeInteger(stock.instrument_id)||stock.instrument_id<=0||typeof stock.symbol!=='string'||typeof stock.name!=='string')return null;if(stock.move_pct!=null&&(!Number.isFinite(stock.move_pct)||!calendarDate(stock.min_date)||!calendarDate(stock.max_date)||stock.min_date>=stock.max_date||stock.min_date<from||stock.max_date>to||![stock.min_price,stock.max_price].every(price=>typeof price==='number'&&Number.isFinite(price)&&price>0)))return null;}
  return{...summary,query_id:id,title:query?.title??'This week’s top movers',week_from:from,week_to:to,as_of_date:query?.as_of_date??query?.as_of??to,data_as_of:summary.latest_candle_date??summary.data_as_of??null,generated_at:summary.generated_at_utc??summary.generated_at??query?.created_at_ist??null,companies:summary.stocks,verification:{status:verification.status??verification.Status},files:Object.fromEntries(['query.json','summary.json','coverage.json','verification.json','manifest.json','movers.csv'].map(file=>[file.split('.')[0],`/${id}/${file}`]))};
}
async function queries(root){
  const entries=await readdir(root,{withFileTypes:true});const result=[];
  for(const entry of entries){if(!entry.isDirectory()||!QUERY.test(entry.name))continue;const full=path.join(root,entry.name),resolved=await realpath(full);if(!within(root,resolved))continue;
    let docs;try{docs=await Promise.all(['query.json','manifest.json','summary.json','status.json','verification.json'].map(file=>readDocument(root,path.join(full,file))));}catch(error){if(error.code==='EOUTSIDE')continue;throw error;}
    const [query,manifest,summary,status,verification]=docs.map(doc=>doc.data),type=queryType(query);let ready=false,payload=null;
    if(type==='weekly-movers'){payload=status?.status==='completed'&&object(manifest)?weeklyPayload(entry.name,query,summary,manifest,verification,Object.fromEntries(['query.json','manifest.json','summary.json','status.json','verification.json'].map((file,index)=>[file,docs[index]]))):null;ready=Boolean(payload);}
    else try{ready=status?.status==='completed'&&(await stat(await contained(root,path.join(full,'ui/index.html')))).isFile()&&object(summary)&&object(manifest);}catch{}
    const savedStatus=status?.status??manifest?.status??'incomplete';
    result.push({id:entry.name,title:query?.title??(type==='weekly-movers'?'This week’s top movers':'Four consecutive green weeks'),type,status:savedStatus,signal_from:query?.signal_from??query?.config?.signal_from??summary?.signal_from,signal_to:query?.signal_to??query?.config?.signal_to??summary?.signal_to,created_at_ist:manifest?.created_at_ist??query?.created_at_ist??null,ready,url:type==='weekly-movers'?'/weekly-movers/':`/${encodeURIComponent(entry.name)}/ui/index.html`,week_from:payload?.week_from??query?.week_from??query?.snapshot_from,week_to:payload?.week_to??query?.week_to??query?.snapshot_to,payload});
  }return result.sort((a,b)=>b.id.localeCompare(a.id,undefined,{numeric:true}));
}
function gallery(items){
  const cards=items.map(q=>`<article><div class="card-top"><span>${escape(q.id)}</span><span class="status">${escape(q.status)}</span></div><h2>${escape(q.title)}</h2><p>${q.signal_from?`${escape(q.signal_from)} to ${escape(q.signal_to)}`:'See saved query definitions'}</p>${q.ready?`<a class="open" href="${q.url}">Explore saved study</a>`:'<span class="pending">Results are not yet ready</span>'}</article>`).join('');
  return `<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>Saved research queries · Dream Alpha</title><style>:root{font-family:Segoe UI,Arial,sans-serif;color:#20384b;background:#f4f7fa;font-size:16px;line-height:1.6}*{box-sizing:border-box}body{margin:0}header{background:#132b42;color:white;padding:23px max(24px,calc((100vw - 1200px)/2));display:flex;justify-content:space-between;gap:20px}header strong{font-size:20px}header span{font-size:13px;color:#c5d9e3}main{max-width:1200px;margin:44px auto;padding:0 24px}h1{font-size:38px;color:#132b42;line-height:1.2;letter-spacing:-.03em;margin:0 0 12px}main>p{color:#5c6f7e;max-width:760px;margin:0 0 33px}.grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(310px,1fr));gap:22px}article{background:white;border:1px solid #dce5ea;border-radius:14px;padding:24px}.card-top{display:flex;justify-content:space-between;gap:12px;font-size:12px;color:#607485}.status{color:#087d78}h2{font-size:22px;line-height:1.35;margin:22px 0 12px;color:#132b42}article p{font-size:14px;color:#5c6f7e}.open{display:inline-block;background:#132b42;color:white;padding:9px 15px;border-radius:7px;text-decoration:none;font-size:14px;margin-top:10px}.open:focus-visible{outline:3px solid #e6a336;outline-offset:3px}.pending{font-size:13px;color:#5c6f7e}.empty{padding:30px;background:#fff;border-radius:14px;border:1px solid #dce5ea}footer{margin-top:40px;font-size:12px;color:#637c8c}@media(max-width:600px){h1{font-size:30px}header{padding:18px 24px}header span{font-size:11px}main{margin-top:29px}}</style></head><body><header><strong>Dream Alpha</strong><span>Local research notebook · No publication</span></header><main><h1>Your saved research queries</h1><p>Each study preserves its question, definitions, frozen input references, results and interactive charts. Exploring a chart does not change the saved query.</p><section class="grid" aria-label="Saved queries">${cards||'<div class="empty">No saved queries yet. Run the local analysis command to create Query 1.</div>'}</section><footer>Saved queries stay on this computer.</footer></main></body></html>`;
}
const publicQueries=items=>items.map(({payload,...item})=>item);
function latestWeekly(items){return items.filter(item=>item.type==='weekly-movers'&&item.ready&&item.payload).sort((a,b)=>b.payload.week_to.localeCompare(a.payload.week_to)||b.id.localeCompare(a.id,undefined,{numeric:true}))[0]?.payload??null;}
function dashboard(items){
  const green=items.filter(item=>item.type==='green-weeks'),weekly=items.filter(item=>item.type==='weekly-movers'),latest=latestWeekly(items);
  const tiles=[{id:'weekly-movers',type:'weekly-movers',title:'This week’s top movers',description:'Find the largest low-to-later-high moves this week, grouped by saved market cap.',count:weekly.length,ready:Boolean(latest),url:'/weekly-movers/',week_from:latest?.week_from??null,week_to:latest?.week_to??null,data_as_of:latest?.data_as_of??null},{id:'green-weeks',type:'green-weeks',title:'Four green weeks',description:'Open all saved four-week candle studies, comparisons and supporting details.',count:green.length,ready:green.some(item=>item.ready),url:'/green-weeks/'}];
  for(const item of items.filter(item=>!['green-weeks','weekly-movers'].includes(item.type)))tiles.push({id:item.id,type:'saved-query',title:item.title,description:'Open this saved query and its recorded results.',count:1,ready:item.ready,url:item.url});
  return{tiles,queries:publicQueries(items),as_of:latest?.data_as_of??null,weekly_movers:{ready:Boolean(latest),week_from:latest?.week_from??null,week_to:latest?.week_to??null,data_as_of:latest?.data_as_of??null}};
}
async function dashboardHtml(directory,items){
  try{
    const root=await realpath(directory),html=await readFile(await contained(root,path.join(root,'index.html')),'utf8');
    const fallback=`<noscript><section aria-label="Saved query links"><h2>Saved research queries</h2><p>Enable JavaScript for draggable query tiles and filters.</p><ul>${items.map(item=>`<li>${item.ready?`<a href="${escape(item.url)}">${escape(item.title)}</a>`:`${escape(item.title)} — ${escape(item.status)}`}</li>`).join('')}</ul></section></noscript>`;
    return html.includes('<!--QUERY_CATALOGUE_FALLBACK-->')?html.replace('<!--QUERY_CATALOGUE_FALLBACK-->',fallback):html.replace('</body>',fallback+'</body>');
  }catch(error){if(error.code==='ENOENT')return gallery(items);throw error;}
}
async function serveFile(res,file,head){const info=await stat(file);if(!info.isFile())throw Object.assign(new Error('File not found'),{code:'ENOENT'});res.statusCode=200;res.setHeader('Content-Type',TYPES[path.extname(file)]??'application/octet-stream');res.setHeader('Content-Length',info.size);if(head){res.end();return;}const stream=createReadStream(file);stream.on('error',()=>res.destroy());stream.pipe(res);}
function commonHeaders(res){res.setHeader('X-Content-Type-Options','nosniff');res.setHeader('Referrer-Policy','no-referrer');res.setHeader('Cache-Control','no-store');res.setHeader('Content-Security-Policy',"default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; connect-src 'self'; object-src 'none'; base-uri 'self'; frame-ancestors 'none'");res.setHeader('X-Frame-Options','DENY');}
function send(res,code,text,type='text/plain; charset=utf-8',head=false){res.statusCode=code;res.setHeader('Content-Type',type);res.setHeader('Content-Length',Buffer.byteLength(text));res.end(head?undefined:text);}
export async function createResearchServer(options={}){
  const root=await realpath(path.resolve(options.root??DEFAULT_ROOT));
  const assets=path.resolve(options.assets??DEFAULT_ASSETS);
  const ai=createAiGateway({...options.aiGateway,resolveStock:async(queryId,instrumentId)=>{
    if(typeof queryId!=='string'||!QUERY.test(queryId))return null;
    const saved=(await queries(root)).find(item=>item.id===queryId&&item.ready&&item.type==='weekly-movers');
    const stock=saved?.payload?.companies?.find(row=>row.instrument_id===instrumentId);
    if(!stock||stock.eligible===false||stock.move_pct==null||!Number.isFinite(stock.min_price)||!Number.isFinite(stock.max_price)||stock.min_price<=0||stock.max_price<=0)return null;
    return {queryId,instrumentId,companyName:stock.name||stock.symbol,symbol:stock.symbol,exchange:stock.exchange,weekFrom:saved.payload.week_from,weekTo:saved.payload.week_to,lowPrice:String(stock.min_price),highPrice:String(stock.max_price)};
  }});
  const server=http.createServer(async(req,res)=>{
    commonHeaders(res);const head=req.method==='HEAD';
    if(!/^(localhost|127\.0\.0\.1)(:\d+)?$/i.test(req.headers.host??'')){send(res,403,'A loopback Host header is required.',undefined,head);return;}
    if((req.url??'').startsWith('/api/ai/')){
      const raw=(req.url??'').split('?')[0];let decoded;
      try{decoded=decodeURIComponent(raw);}catch{send(res,400,'Invalid path encoding.',undefined,head);return;}
      if(/[\\\0]/.test(raw)||/%(?:2f|5c|00)/i.test(raw)||decoded.split('/').some(s=>s==='.'||s==='..'||s.startsWith('.'))){send(res,400,'Invalid AI path.',undefined,head);return;}
      try{await ai(req,res);}catch{if(!res.headersSent)send(res,503,'AI service unavailable.',undefined,head);else res.end();}return;
    }
    if(req.method!=='GET'&&!head){res.setHeader('Allow','GET, HEAD');send(res,405,'Read-only server: only GET and HEAD are supported.');return;}
    try{
      const raw=(req.url??'/').split('?')[0];if(/[\\\0]/.test(raw)||/%(?:2f|5c|00)/i.test(raw)){send(res,400,'Invalid path.',undefined,head);return;}
      let decoded;try{decoded=decodeURIComponent(raw);}catch{send(res,400,'Invalid path encoding.',undefined,head);return;}
      const segments=decoded.split('/').filter(Boolean);if(segments.some(s=>s==='.'||s==='..'||s.startsWith('.'))){send(res,403,'Path is outside the saved query directory.',undefined,head);return;}
      if(decoded==='/health.json'){send(res,200,JSON.stringify({service:'DreamAlpha.GreenWeeks.Local',root,...(options.aiGateway?{aiReviews:1}:{})}),'application/json; charset=utf-8',head);return;}
      if(decoded==='/'||decoded==='/index.html'||decoded==='/dashboard/index.html'){send(res,200,await dashboardHtml(assets,await queries(root)),'text/html; charset=utf-8',head);return;}
      if(['/green-weeks','/green-weeks/','/weekly-movers','/weekly-movers/'].includes(decoded)){
        const assetRoot=await realpath(assets),name=decoded.startsWith('/green-weeks')?'green-weeks.html':'weekly-movers.html';await serveFile(res,await contained(assetRoot,path.join(assetRoot,name)),head);return;
      }
      if(segments[0]==='dashboard'){
        if(segments.length!==2||!ASSETS.has(segments[1])){send(res,404,'Dashboard asset not found.',undefined,head);return;}
        const assetRoot=await realpath(assets);await serveFile(res,await contained(assetRoot,path.join(assetRoot,segments[1])),head);return;
      }
      if(decoded==='/api/queries'){send(res,200,JSON.stringify(publicQueries(await queries(root))),'application/json; charset=utf-8',head);return;}
      if(decoded==='/api/dashboard'){send(res,200,JSON.stringify(dashboard(await queries(root))),'application/json; charset=utf-8',head);return;}
      if(decoded==='/api/weekly-movers'){const result=latestWeekly(await queries(root));send(res,result?200:404,JSON.stringify(result??{error:'weekly_movers_not_ready',message:'No completed, verified weekly movers query is saved yet.',companies:[],stocks:[]}),'application/json; charset=utf-8',head);return;}
      if(!QUERY.test(segments[0]??'')){send(res,404,'Saved query not found.',undefined,head);return;}
      if(segments.length===1){const item=(await queries(root)).find(query=>query.id===segments[0]);if(!item){send(res,404,'Saved query not found.',undefined,head);return;}res.statusCode=302;res.setHeader('Location',item.url);res.end();return;}
      if(segments[1]==='ui'){
        if(segments.length===2||decoded.endsWith('/'))segments.push('index.html');
        if(segments.length!==3||!['index.html','styles.css','app.mjs','model.mjs'].includes(segments[2])){send(res,404,'Asset not found.',undefined,head);return;}
      }else if(segments.length!==2||!ROOT_FILES.has(segments[1])){send(res,404,'Saved output not found.',undefined,head);return;}
      const target=path.resolve(root,...segments);if(!within(root,target)){send(res,403,'Path is outside the saved query directory.',undefined,head);return;}
      const resolved=await realpath(target);if(!within(root,resolved)){send(res,403,'Links outside the saved query directory are not served.',undefined,head);return;}
      await serveFile(res,resolved,head);
    }catch(error){if(!res.headersSent)send(res,error.code==='EOUTSIDE'?403:['ENOENT','ENOTDIR'].includes(error.code)?404:500,error.code==='EOUTSIDE'?'Links outside the allowed directory are not served.':['ENOENT','ENOTDIR'].includes(error.code)?'Saved output not found.':'The saved output could not be read.',undefined,head);else res.destroy();}
  });
  server.researchRoot=root;return server;
}
async function main(){
  let root=DEFAULT_ROOT,port=8791;const args=process.argv.slice(2);
  for(let i=0;i<args.length;i++){if(args[i]==='--root'&&args[i+1])root=path.resolve(args[++i]);else if(args[i]==='--port'&&/^\d+$/.test(args[i+1]??''))port=Number(args[++i]);else throw new Error('Usage: node scripts/green-weeks-server.mjs [--root <Queries directory>] [--port 8791]');}
  if(port<1||port>65535)throw new Error('Port must be between 1 and 65535.');
  const managed=await startManagedAiHost({root:path.dirname(path.dirname(root)),dashboardPort:port});
  process.once('exit',()=>managed.stop());
  try{
    const server=await createResearchServer({root,aiGateway:managed.gateway});server.on('error',error=>{managed.stop();process.stderr.write(error.code==='EADDRINUSE'?`Port ${port} is already in use. Verify the existing /health.json or choose --port.\n`:`Local dashboard error: ${error.message}\n`);process.exitCode=1;});
    const stop=()=>{server.close();server.closeAllConnections();managed.stop();};process.once('SIGINT',stop);process.once('SIGTERM',stop);
    server.listen(port,'127.0.0.1',()=>process.stdout.write(`Dream Alpha local research: http://127.0.0.1:${port}/\nSaved queries: ${server.researchRoot}\n`));
  }catch(error){managed.stop();throw error;}
}
if(process.argv[1]&&path.resolve(process.argv[1])===fileURLToPath(import.meta.url))main().catch(error=>{process.stderr.write(`${error.message}\n`);process.exitCode=1;});
