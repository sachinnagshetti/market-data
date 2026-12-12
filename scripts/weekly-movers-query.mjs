import fs from 'node:fs/promises';
import path from 'node:path';
import os from 'node:os';
import crypto from 'node:crypto';
import {spawn} from 'node:child_process';
import {fileURLToPath} from 'node:url';
import {enrichCompanies} from './green-weeks-enrichment.mjs';
import {verifyWeeklyQuery} from './weekly-movers-verify.mjs';

const root=path.resolve(path.dirname(fileURLToPath(import.meta.url)),'..');
const hash=b=>crypto.createHash('sha256').update(b).digest('hex');
const read=async file=>JSON.parse((await fs.readFile(file,'utf8')).replace(/^\uFEFF/,''));
const write=async(file,data)=>{await fs.writeFile(file,JSON.stringify(data,null,2)+'\n',{flag:'wx'});};
export function weekBounds(asOf){
  if(!/^\d{4}-\d{2}-\d{2}$/.test(asOf))throw new Error('Use an explicit yyyy-MM-dd date.');
  const date=new Date(asOf+'T00:00:00Z');if(!Number.isFinite(+date)||date.toISOString().slice(0,10)!==asOf)throw new Error('Invalid date.');
  const monday=new Date(date);monday.setUTCDate(date.getUTCDate()-((date.getUTCDay()+6)%7));
  const friday=new Date(monday);friday.setUTCDate(monday.getUTCDate()+4);
  return {from:monday.toISOString().slice(0,10),to:new Date(Math.min(+date,+friday)).toISOString().slice(0,10)};
}
async function savedCapSources(){
  const library=path.join(root,'Data/Queries');
  const entries=(await fs.readdir(library)).filter(n=>/^query-\d+-/.test(n)).sort((a,b)=>b.localeCompare(a,undefined,{numeric:true}));
  for(const name of entries){
    const directory=path.join(library,name);let state,manifest,sources;
    try{[state,manifest,sources]=await Promise.all(['status.json','manifest.json','sources.json'].map(f=>read(path.join(directory,f))));}catch{continue;}
    if(state.status!=='completed')continue;
    const compact=sources.find(s=>s.path?.includes('Tijori screener queries')&&path.basename(s.path)==='latest.json');
    const raw=sources.find(s=>s.path?.includes('screeners')&&path.basename(s.path)==='source.json');
    if(!compact||!raw)continue;
    const selected=[];
    for(const entry of [compact,raw]){
      const file=path.resolve(directory,entry.frozen_copy??'');
      if(!file.startsWith(path.join(directory,'sources')+path.sep))throw new Error('Saved cap source leaves its frozen source folder.');
      const seal=manifest.files.find(f=>f.path===entry.frozen_copy);const bytes=await fs.readFile(file);
      if(!seal||seal.sha256!==entry.sha256||hash(bytes)!==seal.sha256||bytes.length!==seal.bytes)throw new Error('Saved cap source hash differs from its completed query seal.');
      selected.push(file);
    }
    return {screenerPath:selected[0],rawPath:selected[1],sourceQuery:name};
  }
  throw new Error('No verified saved cap snapshot was found.');
}
async function enumerate(directory,prefix=''){
  let out=[];for(const item of await fs.readdir(path.join(directory,prefix),{withFileTypes:true})){const rel=path.posix.join(prefix,item.name);if(item.isSymbolicLink())throw new Error('Query seal does not permit links.');if(item.isDirectory())out.push(...await enumerate(directory,rel));else if(!['status.json','manifest.json'].includes(rel)){const data=await fs.readFile(path.join(directory,rel));out.push({path:rel,bytes:data.length,sha256:hash(data)});}}
  return out.sort((a,b)=>a.path.localeCompare(b.path));
}
export async function createWeeklyQuery(options={}){
  const asOf=options.asOf;const bounds=weekBounds(asOf);const current=await read(path.join(root,'.work/active-daily-backfill.json'));const plan=await read(current.plan_path);
  const universePath=path.resolve(plan.universe_path);const universeBytes=await fs.readFile(universePath);const universeReceipt=await read(universePath+'.manifest.json');
  if(hash(universeBytes)!==universeReceipt.output_sha256||hash(universeBytes)!==plan.universe_sha256)throw new Error('Active universe hash failed.');
  const base=JSON.parse(universeBytes);const sourceRows=universeReceipt.sources??[];
  const refSource=sourceRows.find(s=>path.basename(s.Path??s.path??'')==='nse-equities.csv');
  if(!refSource)throw new Error('Current universe lacks its saved official reference.');
  const referenceDir=path.dirname(refSource.Path??refSource.path);
  const caps=await savedCapSources();
  const enrichment=enrichCompanies({universePath,referenceDir,screenerPath:caps.screenerPath,rawPath:caps.rawPath});
  if(enrichment.companies.length!==base.length||enrichment.companies.some((c,i)=>c.instrument_id!==base[i].instrument_id||c.isin!==base[i].isin||c.backfill_eligible!==base[i].backfill_eligible))throw new Error('Saved cap enrichment changed company membership/eligibility.');
  const queryRoot=path.join(root,'Data/Queries');await fs.mkdir(queryRoot,{recursive:true});
  const now=new Date();const parts=Object.fromEntries(new Intl.DateTimeFormat('en-CA',{timeZone:'Asia/Kolkata',year:'numeric',month:'2-digit',day:'2-digit',hour:'2-digit',minute:'2-digit',second:'2-digit',hourCycle:'h23'}).formatToParts(now).filter(p=>p.type!=='literal').map(p=>[p.type,p.value]));
  const stamp=`${parts.year}-${parts.month}-${parts.day}_${parts.hour}-${parts.minute}-${parts.second}-IST`;
  const lockPath=path.join(queryRoot,'.query-allocator.lock');let lock,queryId,dir;
  try{lock=await fs.open(lockPath,'wx');}catch(e){if(e.code==='EEXIST')throw new Error('Another query owns the allocator. Inspect it before retrying.');throw e;}
  try{await lock.writeFile(JSON.stringify({pid:process.pid,created_at_utc:now.toISOString()}));let next=1+Math.max(0,...(await fs.readdir(queryRoot)).map(n=>Number(/^query-(\d+)-/.exec(n)?.[1]??0)));for(;;next++){queryId=`query-${String(next).padStart(3,'0')}-${stamp}`;dir=path.join(queryRoot,queryId);try{await fs.mkdir(dir);break;}catch(e){if(e.code!=='EEXIST')throw e;}}}finally{await lock.close();await fs.unlink(lockPath);}
  const status=async state=>fs.writeFile(path.join(dir,'status.json'),JSON.stringify({query_id:queryId,updated_at_utc:new Date().toISOString(),...state},null,2)+'\n');
  await status({status:'preparing'});
  try{
    const dll=path.resolve(options.dll??path.join(root,'.work/query-dashboard-build/bin/KiteConnectSample/release/KiteConnectSample.dll'));
    const config={query_id:queryId,query_type:'weekly-movers',type:'weekly-movers',title:"This week's top movers",created_at_utc:now.toISOString(),created_at_ist:`${parts.year}-${parts.month}-${parts.day}T${parts.hour}:${parts.minute}:${parts.second}+05:30`,as_of_date:asOf,week_from:bounds.from,week_to:bounds.to,snapshot_from:bounds.from,snapshot_to:bounds.to,cap_snapshot_source_query:caps.sourceQuery,default_thresholds:{large:5,mid:10,small:10,micro:15,unknown:10},user_request:'Find this week\'s stock low-to-later-high moves beyond adjustable cap-specific percentages. The low date must be strictly earlier than the high date. Large5%, mid10%, small10%, micro15%; keep unknown caps separate.',definitions:{formula:'Maximum100*(laterDailyHigh/earlierDailyLow-1) over strictly ordered different trading dates',same_day:'Excluded because daily OHLC does not establish intraday order',week:'Monday through Friday, bounded by the requested saved-data cutoff',threshold:'Strictly greater than the selected percentage',cap_basis:'Saved attributed INRcrore snapshot; large>=100000,mid>=20000,small>=2000,micro>0; unknown is separate',price_basis:'Provider daily OHLC with no added corporate-action adjustment; observed saved sessions, not certified exchange-session completeness'}};
    await write(path.join(dir,'query.json'),config);await fs.writeFile(path.join(dir,'query.txt'),config.user_request+'\n',{flag:'wx'});
    await write(path.join(dir,'companies.json'),enrichment.companies);await write(path.join(dir,'enrichment-review.json'),{stats:enrichment.stats,...enrichment.review});
    const sources=[...enrichment.sources];for(const filename of [universePath+'.manifest.json',universePath+'.review.json',current.plan_path,path.join(plan.workflow_directory,'status.json')]){const data=await fs.readFile(filename);sources.push({path:filename,bytes:data.length,sha256:hash(data)});}
    await fs.mkdir(path.join(dir,'sources'));for(const source of sources){const data=await fs.readFile(source.path);if(hash(data)!==source.sha256)throw new Error('Source changed while freezing provenance.');source.frozen_copy='sources/'+source.sha256.slice(0,16)+'-'+path.basename(source.path);await fs.writeFile(path.join(dir,source.frozen_copy),data,{flag:'wx'});}await write(path.join(dir,'sources.json'),sources);
    await fs.mkdir(path.join(dir,'implementation'));const implementation=[];
    for(const relative of ['scripts/weekly-movers-query.mjs','scripts/weekly-movers-verify.mjs','scripts/green-weeks-enrichment.mjs','KiteConnectSample/Analysers/WeeklyMoversEngine.cs','KiteConnectSample/Analysers/WeeklyMoversQueryRunner.cs']){const data=await fs.readFile(path.join(root,relative));const saved='implementation/'+path.basename(relative);await fs.writeFile(path.join(dir,saved),data,{flag:'wx'});implementation.push({path:relative,frozen_copy:saved,bytes:data.length,sha256:hash(data)});}
    const dllBytes=await fs.readFile(dll);implementation.push({path:dll,bytes:dllBytes.length,sha256:hash(dllBytes)});await write(path.join(dir,'implementation.json'),implementation);
    await status({status:'snapshot_and_analysis'});const sdk=path.join(process.env.LOCALAPPDATA??path.join(os.homedir(),'AppData/Local'),'DreamAlpha/dotnet');
    const exitCode=await new Promise((resolve,reject)=>{const child=spawn(path.join(sdk,'dotnet.exe'),[dll,'--analyse-weekly-movers',dir],{cwd:root,stdio:'inherit',windowsHide:true,env:{...process.env,DOTNET_ROOT:sdk,DOTNET_CLI_TELEMETRY_OPTOUT:'1'}});child.on('error',reject);child.on('exit',resolve);});if(exitCode!==0)throw new Error('Weekly analysis exited '+exitCode+'. Evidence retained.');
    const verification=await verifyWeeklyQuery(dir);await write(path.join(dir,'verification.json'),verification);
    const summary=await read(path.join(dir,'summary.json'));const fields=['instrument_id','symbol','name','exchange','cap_group','market_cap_inr_crore','status','move_pct','min_date','min_price','max_date','max_price','candle_count'];const quote=v=>{const s=v==null?'':String(v);return /[",\r\n]/.test(s)?'"'+s.replaceAll('"','""')+'"':s;};
    await fs.writeFile(path.join(dir,'movers.csv'),fields.join(',')+'\n'+summary.stocks.map(s=>fields.map(f=>quote(s[f])).join(',')).join('\n')+'\n',{flag:'wx'});
    await fs.writeFile(path.join(dir,'findings.md'),`# This week's top movers\n\nSaved week: ${bounds.from} through ${bounds.to}.\n\n${verification.companies} company outcomes; ${verification.candles} saved candles; ${verification.positive_candidates} positive ordered moves; ${verification.identity_holds} identity holds. Every pair was independently recomputed.\n\nLow must be on a strictly earlier date than High. Thresholds are interactive and strictly greater than the selected percentage. Market caps are attributed saved snapshots, not live valuation or official cap ranks. Partial/empty histories remain explicit.\n`,{flag:'wx'});
    const manifest={producer:'DreamAlpha.WeeklyMovers.Query/v1',query_id:queryId,created_at_ist:config.created_at_ist,query_type:'weekly-movers',status:'completed',files:await enumerate(dir)};await write(path.join(dir,'manifest.json'),manifest);await status({status:'completed',local_path:'/#/weekly-movers',completed_at_utc:new Date().toISOString()});
    console.log('Completed verified weekly query: '+dir);return {queryId,directory:dir,verification};
  }catch(error){await status({status:'failed',error:error.message});throw error;}
}
async function main(){const args=process.argv.slice(2),options={};for(let i=0;i<args.length;i+=2){if(!['--as-of','--dll'].includes(args[i])||!args[i+1])throw new Error('Usage: node scripts/weekly-movers-query.mjs --as-of yyyy-MM-dd [--dll application.dll]');options[args[i]==='--as-of'?'asOf':'dll']=args[i+1];}if(!options.asOf){const now=new Date();const today=new Intl.DateTimeFormat('en-CA',{timeZone:'Asia/Kolkata',year:'numeric',month:'2-digit',day:'2-digit'}).format(now);const yesterday=new Date(today+'T00:00:00Z');yesterday.setUTCDate(yesterday.getUTCDate()-1);options.asOf=yesterday.toISOString().slice(0,10);}await createWeeklyQuery(options);}
if(process.argv[1]&&path.resolve(process.argv[1])===fileURLToPath(import.meta.url))main().catch(e=>{console.error(e.message);process.exitCode=1;});
