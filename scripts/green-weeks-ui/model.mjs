export const CAP_GROUPS = ['All','Large','Mid','Small','Micro','Unknown'];
export const LOOKBACKS = [3,6,12];
export const THRESHOLDS = [10,20,30,40,50];
export const HORIZONS = [3,6,12];
export function pastMetric(query={},cells=[]){return query.past_metric??query.config?.past_metric??cells.find(c=>c.past_metric)?.past_metric??'price_range';}
export function conditionChoices(query={},cells=[]){
  const metric=pastMetric(query,cells),drawdown=metric==='ordered_drawdown';
  const thresholds=drawdown?[10,20,30,40,50,100]:THRESHOLDS;
  return thresholds.map(threshold=>{
    const cell=cells.find(c=>+c.threshold_pct===threshold),lower=drawdown?(cell?.past_band_lower_pct??(threshold===100?50:threshold-10)):null;
    return {threshold,threshold_pct:threshold,past_metric:metric,past_band_lower_pct:lower,past_band_upper_pct:drawdown?(cell?.past_band_upper_pct??threshold):null,past_band_label:drawdown?(cell?.past_band_label??(threshold===100?'>50%':`${lower}–${threshold}%`)):`At most ${threshold}%`};
  });
}
export function matchesPastCondition(past,condition={}){
  if(past?.status!=='complete')return false;
  const threshold=+(condition.threshold_pct??condition.threshold),drawdown=condition.past_metric==='ordered_drawdown'||(condition.past_metric===undefined&&Number.isFinite(past.max_drawdown_pct));
  if(!drawdown)return Number.isFinite(past.range_pct)&&past.range_pct>=0&&past.range_pct<=threshold;
  const value=past.max_drawdown_pct,lower=condition.past_band_lower_pct??(threshold===100?50:threshold-10),upper=condition.past_band_upper_pct??threshold;
  return Number.isFinite(value)&&value>=0&&(lower===0?value>=0:value>lower)&&value<=upper;
}
export const GAIN_TARGETS = [10,20,30,40,50,50].map((target,index)=>({target,strict:index===5}));
export function gainTargetLabel(index){const item=GAIN_TARGETS[index];return item?`${item.strict?'More than':'At least'} ${item.target}% gain`:'';}
export function matchesGainTarget(value,target,strict=false){return Number.isFinite(value)&&Number.isFinite(target)&&(strict?value>target:value>=target);}
export const CAP_DESCRIPTIONS = {
  All:'All downloaded companies with a verified identity, including those without a known market cap.',
  Large:'Saved market cap ≥ ₹1,00,000 crore. Custom analysis group.',
  Mid:'Saved market cap ₹20,000–<₹1,00,000 crore. Custom analysis group.',
  Small:'Saved market cap ₹2,000–<₹20,000 crore. Custom analysis group.',
  Micro:'Saved positive market cap below ₹2,000 crore, including values below ₹500 crore. Custom analysis group.',
  Unknown:'No attributable saved market cap, or an unresolved cap identity. Price histories are still included.'
};
export function bucketIndex(value) {
  if (!Number.isFinite(value) || value === 0) return -1;
  return Math.min(40,Math.max(0,Math.ceil(Math.abs(value)/5)-1));
}
export function bucketLabel(index){return index===40?'>200%':`${index*5}–${(index+1)*5}%`;}
export function returnBandIndex(value){
  if(!Number.isFinite(value)||value===0)return -1;
  return Math.min(5,Math.floor(bucketIndex(value)/2));
}
export function returnBucketLabel(index,view='detail'){
  return view==='bands'?(index===5?'Above 50%':`${index===0?'':'Above '}${index*10}–${(index+1)*10}%`):bucketLabel(index);
}
export function histogramBands(cell,view='bands'){
  const gain=cell?.gain_bins??Array(41).fill(0),loss=cell?.loss_bins??Array(41).fill(0);
  if(view==='detail')return {gain:[...gain],loss:[...loss],labels:gain.map((_,i)=>bucketLabel(i))};
  const aggregate=values=>Array.from({length:6},(_,i)=>i===5?values.slice(10).reduce((a,b)=>a+b,0):(values[i*2]??0)+(values[i*2+1]??0));
  return {gain:aggregate(gain),loss:aggregate(loss),labels:Array.from({length:6},(_,i)=>returnBucketLabel(i,'bands'))};
}
export function cellKey(cap,lookback,threshold,horizon){return `${cap}|${lookback}|${threshold}|${horizon}`;}
export function capName(value){const s=String(value??'Unknown').toLowerCase();return CAP_GROUPS.find(c=>c.toLowerCase()===s)??'Unknown';}
export function includedCompanyCounts(companies,coverage){
  if(!Array.isArray(coverage?.companies))return null;
  const includedIds=new Set(coverage.companies.filter(c=>c.status==='included').map(c=>c.instrument_id));
  const included=new Map(companies.filter(c=>includedIds.has(c.instrument_id)).map(c=>[c.instrument_id,c]));
  const counts=Object.fromEntries(CAP_GROUPS.map(c=>[c,0]));
  counts.All=included.size;
  for(const company of included.values())counts[capName(company.cap_group)]++;
  return counts;
}
export function capSnapshotDetails(company,queryCreatedAt){
  const value=company?.market_cap_inr_crore,metadata=company?.market_cap_metadata??{};
  if(!Number.isFinite(value)||value<=0)return {known:false,value:null,status_label:'Unknown',is_older:false,captured_at_ist:null,age_days:null,valuation_date_label:'Valuation date unknown'};
  const captured=new Date(metadata.captured_at??''),created=new Date(queryCreatedAt??'');
  const capturedValid=Number.isFinite(+captured),createdValid=Number.isFinite(+created);
  const isOlder=metadata.is_older_saved_value===true||String(metadata.status??'').includes('older_saved');
  const formatter=new Intl.DateTimeFormat('en-IN',{day:'numeric',month:'short',year:'numeric',hour:'2-digit',minute:'2-digit',hourCycle:'h23',timeZone:'Asia/Kolkata'});
  const observation=metadata.observation_date?new Date(`${String(metadata.observation_date).slice(0,10)}T12:00:00Z`):null;
  return {known:true,value,status_label:isOlder?'Older saved value':'Saved screener value',is_older:isOlder,captured_at_ist:capturedValid?formatter.format(captured)+' IST':null,age_days:capturedValid&&createdValid?Math.floor((+created-+captured)/86400000):null,valuation_date_label:observation&&Number.isFinite(+observation)?'Valuation date '+new Intl.DateTimeFormat('en-IN',{day:'numeric',month:'short',year:'numeric',timeZone:'Asia/Kolkata'}).format(observation):'Valuation date unknown'};
}
export function selectEvents(events,selection){
  return events.filter(e=>{
    if(selection.cap!=='All'&&capName(e.cap_group)!==selection.cap)return false;
    const lookback=e.lookbacks?.[String(selection.lookback)];
    const outcome=e.outcomes?.[String(selection.horizon)];
    if(!matchesPastCondition(lookback,selection))return false;
    if(outcome?.status!=='mature'||!Number.isFinite(outcome.return_pct))return false;
    if(selection.mode==='target')return matchesGainTarget(outcome.return_pct,selection.target,selection.strict);
    if(selection.sign==='zero')return outcome.return_pct===0;
    const index=selection.view==='bands'?returnBandIndex(outcome.return_pct):bucketIndex(outcome.return_pct);
    return (selection.sign==='gain'?outcome.return_pct>0:outcome.return_pct<0)&&index===selection.bucket;
  });
}
// Targets use exact serialized returns: a rounded histogram cannot distinguish
// an exact 10% return from a return just below 10% in the same display bucket.
export function buildTargetCells(events,cells){
  const result=new Map();
  for(const cell of cells){
    const cap=capName(cell.cap_group),lookback=+cell.lookback_months,threshold=+cell.threshold_pct,horizon=+cell.horizon_months;
    const counts=Array(6).fill(0),years=new Map();let mature_count=0;
    for(const event of events){
      if(cap!=='All'&&capName(event.cap_group)!==cap)continue;
      const past=event.lookbacks?.[String(lookback)],outcome=event.outcomes?.[String(horizon)];
      if(!matchesPastCondition(past,cell)||outcome?.status!=='mature'||!Number.isFinite(outcome.return_pct))continue;
      mature_count++;
      const year=String(event.signal_date??'').slice(0,4);if(!years.has(year))years.set(year,{year,mature_count:0,counts:Array(6).fill(0),stocks:new Set()});
      const annual=years.get(year);annual.mature_count++;annual.stocks.add(event.instrument_id);
      GAIN_TARGETS.forEach(({target,strict},index)=>{if(matchesGainTarget(outcome.return_pct,target,strict)){counts[index]++;annual.counts[index]++;}});
    }
    result.set(cellKey(cap,lookback,threshold,horizon),{mature_count,counts,rates:counts.map(count=>mature_count?100*count/mature_count:null),years:[...years.values()].sort((a,b)=>a.year.localeCompare(b.year)).map(({stocks,...year})=>({...year,unique_stocks:stocks.size}))});
  }
  return result;
}
export function csvText(rows,columns){
  const encode=x=>{let s=x===null||x===undefined?'':String(x);if(/^[=+@\-]/.test(s)&&typeof x!=='number')s=`'${s}`;return /[",\r\n]/.test(s)?`"${s.replaceAll('"','""')}"`:s;};
  return '\uFEFF'+[columns.map(c=>encode(c.label??c.key)).join(','),...rows.map(r=>columns.map(c=>encode(typeof c.value==='function'?c.value(r):r[c.key])).join(','))].join('\r\n');
}
export function normalizedCells(summary){return Array.isArray(summary)?summary:summary?.cells??[];}
export function normalizedEvents(events){return Array.isArray(events)?events:events?.events??[];}
export function isLimited(cell){return cell?.limited_evidence??((cell?.mature_count??0)<30||(cell?.unique_stocks??0)<10);}
