import fs from 'node:fs/promises';
import path from 'node:path';
import os from 'node:os';
import crypto from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { spawn } from 'node:child_process';
import { enrichCompanies } from './green-weeks-enrichment.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const queriesRoot = path.join(root, 'Data', 'Queries');
const args = process.argv.slice(2);
const arg = name => { const i=args.indexOf(name); return i<0 ? undefined : args[i+1]; };
for(let i=0;i<args.length;i+=2) if(!['--config','--dll','--from-query','--past-metric','--future-metric'].includes(args[i]) || !args[i+1]) throw new Error('Usage: node scripts/green-weeks-query.mjs [--config query-config.json] [--dll built-application.dll] [--from-query previous-query-directory] [--past-metric price_range|ordered_drawdown] [--future-metric ending_return|peak_from_signal_close]');
if(arg('--config') && arg('--from-query')) throw new Error('Use either --config or --from-query.');
const hash = buffer => crypto.createHash('sha256').update(buffer).digest('hex');
const receipt = async filename => { const data=await fs.readFile(filename); return {path:path.resolve(filename),bytes:data.length,sha256:hash(data)}; };
const write = async (filename,value) => { const temp=filename+'.partial'; await fs.writeFile(temp,JSON.stringify(value,null,2)+'\n',{flag:'wx'}); await fs.rename(temp,filename); };
const ist = new Intl.DateTimeFormat('en-CA',{timeZone:'Asia/Kolkata',year:'numeric',month:'2-digit',day:'2-digit',hour:'2-digit',minute:'2-digit',second:'2-digit',hourCycle:'h23'});
const now = new Date();
const parts=Object.fromEntries(ist.formatToParts(now).filter(p=>p.type!=='literal').map(p=>[p.type,p.value]));
const stamp=`${parts.year}-${parts.month}-${parts.day}_${parts.hour}-${parts.minute}-${parts.second}-IST`;
await fs.mkdir(queriesRoot,{recursive:true});
let queryDir,queryId;
const allocatorPath=path.join(queriesRoot,'.query-allocator.lock');
let allocator;
try{allocator=await fs.open(allocatorPath,'wx');}catch(e){if(e.code==='EEXIST')throw new Error('Another query owns the numbering lock. Inspect '+allocatorPath+' before retrying.');throw e;}
try {
  await allocator.writeFile(JSON.stringify({pid:process.pid,created_at_utc:now.toISOString()}));
  let next=1+Math.max(0,...(await fs.readdir(queriesRoot)).map(n=>Number(/^query-(\d+)-/.exec(n)?.[1]??0)));
  while(true){queryId=`query-${String(next).padStart(3,'0')}-${stamp}`;queryDir=path.join(queriesRoot,queryId);try{await fs.mkdir(queryDir);break;}catch(e){if(e.code!=='EEXIST')throw e;next++;}}
} finally {await allocator.close();await fs.unlink(allocatorPath);}
console.log('Prepared new immutable query folder: '+queryDir);
await write(path.join(queryDir,'status.json'),{status:'preparing',query_id:queryId,created_at_utc:now.toISOString()});
try {
  const previous=arg('--from-query') ? path.resolve(arg('--from-query')) : null;
  let config=previous ? JSON.parse(await fs.readFile(path.join(previous,'query.json'),'utf8')) : arg('--config') ? JSON.parse(await fs.readFile(path.resolve(arg('--config')),'utf8')) : {};
  const pastMetric=arg('--past-metric')??config.past_metric??'price_range';
  if(!['price_range','ordered_drawdown'].includes(pastMetric))throw new Error('Unsupported past-price metric.');
  const drawdown=pastMetric==='ordered_drawdown';
  const futureMetric=arg('--future-metric')??config.future_metric??'ending_return';
  if(!['ending_return','peak_from_signal_close'].includes(futureMetric))throw new Error('Unsupported future-price metric.');
  const peak=futureMetric==='peak_from_signal_close';
  if(drawdown&&arg('--past-metric'))config={...config,title:'Four green weeks after historical maximum falls',user_request:'Use the maximum fall from an earlier high to a strictly later low during the previous 3, 6 and 12 calendar months, measured as 100*(earlier high-later low)/earlier high. Group past falls into separate 0–10%, 10–20%, 20–30%, 30–40%, 40–50% and >50% bands. Keep four consecutive green weekly candles and future ending-return targets after 3 months, 6 months and 1 year, starting at the next trading session open after week four. Include all downloaded stocks and saved cap/Unknown cohorts. Preserve Query1 and reuse its verified frozen prices without SQL or new downloads. Check maximum-fall nesting: one-year fall cannot be smaller than six-month fall for complete nested windows.'};
  if(arg('--future-metric'))config={...config,title:peak?'Four green weeks: highest future price versus week-four close':'Four green weeks: ending return from next-session open',user_request:peak?'User confirmed: max future high in the given period versus week-four close. Compute 100*(highest daily high strictly after the fourth green weekly candle through its 3/6/12-calendar-month anniversary / fourth-week closing price - 1). Do not include the signal-day high or sessions after the anniversary. Use separate future gain bands 0–10%, above10–20%, above20–30%, above30–40%, above40–50%, above50%; exactly zero separately and no gaps for fractional returns. Retain ordered past-maximum-fall bands and all downloaded/cap cohorts; preserve earlier studies and frozen input prices.':'Use the closing return after 3/6/12 calendar months from the next-session opening price, with separate gain/loss bands and the inherited past conditions.'};
  config={title:'Four consecutive green weeks',signal_from:'2024-03-01',signal_to:'2026-09-30',snapshot_from:'2023-12-05',snapshot_to:'2026-12-04',bootstrap_draws:2000,bootstrap_seed:602026,...config,
    past_metric:pastMetric,
    future_metric:futureMetric,
    query_id:queryId,created_at_utc:now.toISOString(),created_at_ist:`${parts.year}-${parts.month}-${parts.day}T${parts.hour}:${parts.minute}:${parts.second}+05:30`,
    ...(previous ? {replay_of:path.basename(previous)} : {}),
    user_request:config.user_request ?? 'Analyse all downloaded Zerodha companies for four consecutive green weekly candles, with the full trailing low-to-high price range at most 10/20/30/40/50 percent over 3/6/12 months, and next-session entry followed by 3/6/12-month ending returns. Include path upside/downside, Large/Mid/Small/Micro/Unknown saved-cap cohorts, historical frequencies and comparison baseline. Signals 1 March 2024 through 30 September 2026. Save each query and its UI locally in a separately numbered IST timestamped folder; do not publish.',
    definitions:{green_week:'Monday-Friday first session open < last session close',signal:'Once per adjacent completed green streak at week four',lookbacks_months:[3,6,12],...(drawdown?{drawdown_band_edges_pct:[0,10,20,30,40,50,100],past_drawdown:'Maximum 100*(earlier daily high-later daily low)/earlier daily high; peak date strictly before trough date; zero if no positive ordered fall; no same-day ordering assumed',past_bands:'[0,10],(10,20],(20,30],(30,40],(40,50],(50,100]; mutually exclusive'}:{range_limits_pct:[10,20,30,40,50],past_range:'100*(max daily high - min daily low)/min daily low; ending at signal'}),holding_months:[3,6,12],reference:peak?'Fourth green weekly candle closing price':'Next exchange session opening price',entry:'First observed exchange session strictly after the signal',exit:peak?'No assumed trade exit: highest daily high strictly after signal through signal plus horizon calendar months inclusive; last observed session on/before anniversary':'First exchange session on/after entry plus calendar horizon',future_gain_formula:peak?'100*(maximum future daily high / signal close - 1)':'100*(exit close / entry open - 1)',future_gain_bands:'(0,10],(10,20],(20,30],(30,40],(40,50],>50; exactly zero separately; fractional values included',return_bins:'(0,5],(5,10],...,(195,200],>200; same loss magnitudes; zero separate',caps:'large>=100000;mid>=20000;small>=2000;micro>0;unknown otherwise; INR crore',publication:'local only'}};
  for(const name of ['signal_from','signal_to','snapshot_from','snapshot_to']) if(!/^\d{4}-\d{2}-\d{2}$/.test(config[name]) || !Number.isFinite(Date.parse(config[name]))) throw new Error('Invalid '+name);
  if(previous){config.source_query_directory=previous;if((drawdown&&arg('--past-metric'))||arg('--future-metric')){config.derived_from_query=path.basename(previous);delete config.replay_of;}}
  await write(path.join(queryDir,'query.json'),config);
  const question=(drawdown&&arg('--past-metric'))||arg('--future-metric')?config.user_request:previous ? await fs.readFile(path.join(previous,'query.txt'),'utf8') : config.user_request;
  await fs.writeFile(path.join(queryDir,'query.txt'),question+'\n',{flag:'wx'});
  let sources=[];
  if(previous){
    const previousManifest=JSON.parse(await fs.readFile(path.join(previous,'manifest.json'),'utf8'));
    for(const item of previousManifest.files){
      const candidate=path.resolve(previous,item.path);
      if(!candidate.startsWith(previous+path.sep))throw new Error('Invalid prior manifest path.');
      const bytes=await fs.readFile(candidate);
      if(bytes.length!==item.bytes||hash(bytes)!==item.sha256)throw new Error('Previous query artifact changed: '+item.path);
    }
    const oldSnapshot=JSON.parse(await fs.readFile(path.join(previous,'snapshot.json'),'utf8'));
    const priorBytes=await fs.readFile(path.join(previous,'candles.csv.gz'));
    if(hash(priorBytes)!==oldSnapshot.gzip_sha256) throw new Error('Previous frozen snapshot hash mismatch.');
    for(const file of ['companies.json','enrichment-review.json','sources.json','candles.csv.gz','snapshot.json']) await fs.copyFile(path.join(previous,file),path.join(queryDir,file));
    await fs.cp(path.join(previous,'sources'),path.join(queryDir,'sources'),{recursive:true,errorOnExist:true,force:false});
    sources=JSON.parse(await fs.readFile(path.join(previous,'sources.json'),'utf8'));
    for(const source of sources){
      const candidate=path.resolve(previous,source.frozen_copy);
      if(!candidate.startsWith(path.join(previous,'sources')+path.sep))throw new Error('Invalid frozen source path.');
      const bytes=await fs.readFile(candidate);
      if(bytes.length!==source.bytes||hash(bytes)!==source.sha256)throw new Error('Frozen provenance source changed: '+source.frozen_copy);
    }
    // A replay preserves source receipts; its configuration and source selection are checked again in .NET.
  } else {
    const enrichment=await enrichCompanies({universePath:path.join(root,'Data','Stocks','nse-bse-companies-current.json'),screenerPath:'D:/Dream Alpha/TijoriFinance/Data/Tijori screener queries/market-capitalization-greater-than-500/latest.json',rawPath:'D:/Dream Alpha/TijoriFinance/.work/screeners/2026-12-05T18-55-55-027Z/source.json',referenceDir:path.join(root,'Data','Stocks','reference','20261205')});
    await write(path.join(queryDir,'companies.json'),enrichment.companies);
    await write(path.join(queryDir,'enrichment-review.json'),{stats:enrichment.stats,...enrichment.review});
    sources=enrichment.sources;
    for(const extra of ['Data/Backfills/completion-20231205_20241203/status.json','Data/Backfills/completion-20241204_20251204/status.json','Data/Backfills/completion-20261205/status.json']) sources.push(await receipt(path.join(root,extra)));
    await fs.mkdir(path.join(queryDir,'sources'));
    for(const source of sources){
      const data=await fs.readFile(source.path);
      if(hash(data)!==source.sha256)throw new Error('Source changed before provenance freeze: '+source.path);
      source.frozen_copy=path.posix.join('sources',source.sha256.slice(0,12)+'-'+path.basename(source.path));
      await fs.writeFile(path.join(queryDir,source.frozen_copy),data,{flag:'wx'});
    }
    await write(path.join(queryDir,'sources.json'),sources);
  }
  const dll=path.resolve(arg('--dll')??path.join(root,'.work',peak?'green-weeks-peak-build':drawdown?'green-weeks-drawdown-build':'green-weeks-build','bin','KiteConnectSample','release','KiteConnectSample.dll'));
  await fs.access(dll);
  const codeFiles=['KiteConnectSample/Analysers/GreenWeeksEngine.cs','KiteConnectSample/Analysers/GreenWeeksQueryRunner.cs','KiteConnectSample/Program.cs','KiteConnectSample/KiteConnectSample.csproj','scripts/green-weeks-query.mjs','scripts/green-weeks-enrichment.mjs','scripts/green-weeks-report.mjs','scripts/green-weeks-verify.mjs'];
  const implementation=[];
  await fs.mkdir(path.join(queryDir,'implementation'));
  for(const file of codeFiles){const r=await receipt(path.join(root,file));implementation.push(r);await fs.copyFile(r.path,path.join(queryDir,'implementation',path.basename(file)));}
  implementation.push(await receipt(dll));
  await write(path.join(queryDir,'implementation.json'),implementation);
  await fs.writeFile(path.join(queryDir,'status.json'),JSON.stringify({status:'snapshot_and_analysis',query_id:queryId,updated_at_utc:new Date().toISOString()},null,2));
  const sdk=path.join(process.env.LOCALAPPDATA??path.join(os.homedir(),'AppData','Local'),'DreamAlpha','dotnet');
  const exitCode=await new Promise((resolve,reject)=>{const child=spawn(path.join(sdk,'dotnet.exe'),[dll,'--analyse-green-weeks',queryDir],{cwd:root,stdio:'inherit',windowsHide:true,env:{...process.env,DOTNET_ROOT:sdk,DOTNET_CLI_TELEMETRY_OPTOUT:'1'}});child.on('error',reject);child.on('exit',resolve);});
  if(exitCode!==0)throw new Error('Analysis process exited '+exitCode+'; retained folder contains failure evidence.');
  await fs.cp(path.join(root,'scripts','green-weeks-ui'),path.join(queryDir,'ui'),{recursive:true,errorOnExist:true,force:false});
  const {finishQuery}=await import('./green-weeks-report.mjs');
  await finishQuery(queryDir);
  await fs.writeFile(path.join(queryDir,'status.json'),JSON.stringify({status:'completed',query_id:queryId,completed_at_utc:new Date().toISOString(),local_path:'/'+queryId+'/ui/index.html'},null,2)+'\n');
  console.log('Completed local study: http://127.0.0.1:8791/'+queryId+'/ui/index.html');
} catch(error) {
  await fs.writeFile(path.join(queryDir,'status.json'),JSON.stringify({status:'failed',query_id:queryId,updated_at_utc:new Date().toISOString(),error:error.message},null,2)+'\n');
  throw error;
}
