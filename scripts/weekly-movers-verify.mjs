import fs from 'node:fs/promises';
import path from 'node:path';
import crypto from 'node:crypto';
import {gunzipSync} from 'node:zlib';
import {fileURLToPath} from 'node:url';
import {capGroup,parseCsv} from './green-weeks-enrichment.mjs';

const hash=b=>crypto.createHash('sha256').update(b).digest('hex');
const read=async file=>JSON.parse((await fs.readFile(file,'utf8')).replace(/^\uFEFF/,''));
const close=(a,b)=>Number.isFinite(a)&&Number.isFinite(b)&&Math.abs(a-b)<=Math.max(1e-8,Math.abs(b)*1e-10);
export function orderedMoveBruteForce(daily){
  const rows=[...daily].sort((a,b)=>a.date.localeCompare(b.date));let best=null;
  for(let j=1;j<rows.length;j++)for(let i=0;i<j;i++){
    if(rows[i].date>=rows[j].date)throw new Error('Dates must be distinct and strictly ordered.');
    const pct=100*(Number(rows[j].high)/Number(rows[i].low)-1);
    if(!best||pct>best.move_pct+1e-10)best={move_pct:pct,min_date:rows[i].date,min_price:Number(rows[i].low),max_date:rows[j].date,max_price:Number(rows[j].high)};
  }return best;
}
export async function verifyWeeklyQuery(directory){
  const [config,companies,summary,snapshot]=await Promise.all(['query.json','companies.json','summary.json','snapshot.json'].map(f=>read(path.join(directory,f))));
  const packed=await fs.readFile(path.join(directory,'candles.csv.gz'));
  if(hash(packed)!==snapshot.gzip_sha256)throw new Error('Candle snapshot hash differs from its receipt.');
  if(hash(await fs.readFile(path.join(directory,'companies.json')))!==snapshot.companies_sha256)throw new Error('Company snapshot hash differs from its receipt.');
  const rows=parseCsv(gunzipSync(packed).toString('utf8'));const byId=new Map();const keys=new Set();
  for(const raw of rows){
    const row={date:raw.date,open:Number(raw.open),high:Number(raw.high),low:Number(raw.low),close:Number(raw.close)},id=Number(raw.instrument_id),key=id+':'+row.date;
    if(keys.has(key))throw new Error('Duplicate candle '+key);keys.add(key);
    if(row.date<config.snapshot_from||row.date>config.snapshot_to||[0,6].includes(new Date(row.date+'T00:00:00Z').getUTCDay()))throw new Error('Candle outside the requested weekdays.');
    if(![row.open,row.high,row.low,row.close].every(x=>Number.isFinite(x)&&x>0)||row.low>Math.min(row.open,row.close)||row.high<Math.max(row.open,row.close))throw new Error('Invalid OHLC '+key);
    if(!byId.has(id))byId.set(id,[]);byId.get(id).push(row);
  }
  if(rows.length!==snapshot.row_count||rows.length!==summary.candle_count)throw new Error('Snapshot and result counts differ.');
  if(summary.week_from!==config.snapshot_from||summary.week_to!==config.snapshot_to)throw new Error('Result week differs from the frozen config.');
  if(summary.stocks.length!==companies.length)throw new Error('Missing company outcome.');
  const stocks=new Map(summary.stocks.map(s=>[s.instrument_id,s]));if(stocks.size!==companies.length)throw new Error('Duplicate stock outcomes.');
  let comparisons=0,candidates=0,held=0;const statuses={};
  for(const company of companies){
    const result=stocks.get(company.instrument_id);if(!result)throw new Error('Missing outcome '+company.instrument_id);
    if(result.symbol!==company.symbol||result.exchange!==company.exchange||result.cap_group!==capGroup(company.market_cap_inr_crore))throw new Error('Company/cap identity differs.');
    const daily=(byId.get(company.instrument_id)??[]).sort((a,b)=>a.date.localeCompare(b.date));
    if(result.daily.length!==daily.length||result.candle_count!==daily.length)throw new Error('Stock candle count differs.');
    for(let i=0;i<daily.length;i++)for(const field of ['date','open','high','low','close'])if(field==='date'?result.daily[i][field]!==daily[i][field]:!close(Number(result.daily[i][field]),daily[i][field]))throw new Error('Stock/raw daily mismatch.');
    const expected=orderedMoveBruteForce(daily);comparisons+=daily.length*(daily.length-1)/2;
    if(!company.backfill_eligible){held++;if(result.status!=='identity_hold'||result.is_candidate)throw new Error('Held identity became a match.');}
    if(!expected){if(result.move_pct!==null||result.is_candidate)throw new Error('Insufficient sessions received a movement.');}
    else{
      for(const field of ['move_pct','min_price','max_price'])if(!close(Number(result[field]),expected[field]))throw new Error(`Ordered-pair mismatch ${company.symbol}/${field}`);
      for(const field of ['min_date','max_date'])if(result[field]!==expected[field])throw new Error('Ordered pair date differs '+company.symbol);
      if(!(result.min_date<result.max_date))throw new Error('Same-day movement was admitted.');
      const candidate=company.backfill_eligible&&expected.move_pct>0;if(result.is_candidate!==candidate)throw new Error('Candidate eligibility differs.');
    }
    if(result.is_candidate)candidates++;statuses[result.status]=(statuses[result.status]??0)+1;
  }
  return {producer:'DreamAlpha.WeeklyMovers.IndependentVerification/v1',status:'passed',verified_at_utc:new Date().toISOString(),week_from:config.snapshot_from,week_to:config.snapshot_to,companies:companies.length,candles:rows.length,ordered_pairs_checked:comparisons,positive_candidates:candidates,identity_holds:held,statuses,checks:['Frozen SHA256 and source counts','Every raw OHLC and company identity','Independent exhaustive strictly ordered Low/High pairs','Date/price attribution and cap boundaries','Insufficient histories and identity holds remain explicit'],limitations:['Observed saved sessions, not independently certified exchange completeness.','Saved cap classification is a snapshot, not historical or official AMFI ranking.']};
}
if(process.argv[1]&&path.resolve(process.argv[1])===fileURLToPath(import.meta.url)){const result=await verifyWeeklyQuery(path.resolve(process.argv[2]));console.log(JSON.stringify(result,null,2));}
