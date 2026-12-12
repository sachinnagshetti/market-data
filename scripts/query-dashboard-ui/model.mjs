export const CAPS = ['large','mid','small','micro','unknown'];
export const CAP_LABELS = {large:'Large cap',mid:'Mid cap',small:'Small cap',micro:'Micro cap',unknown:'Unknown cap'};
export const DEFAULT_THRESHOLDS = {large:5,mid:10,small:10,micro:15,unknown:10};
export const THRESHOLD_OPTIONS = [0,1,2,3,5,7.5,10,12.5,15,20,25,30,40,50,75,100];
export const PREFERENCES_KEY = 'dreamalpha.query-dashboard.v1';
export const number = value => value === null || value === undefined || value === '' ? null : Number.isFinite(Number(value)) ? Number(value) : null;
export function capGroup(value) {const cap=number(value);return cap===null||cap<=0?'unknown':cap>=100000?'large':cap>=20000?'mid':cap>=2000?'small':'micro';}
export function normalizeStock(row={}) {
  const cap=number(row.market_cap_inr_crore);
  const low=row.low_price??row.min_price??null,high=row.high_price??row.max_price??null;
  return {...row,instrument_id:row.instrument_id??row.id,symbol:String(row.symbol??''),name:String(row.name??row.company_name??''),exchange:String(row.exchange??''),market_cap_inr_crore:cap,
    cap_group:capGroup(cap),eligible:row.eligible??row.backfill_eligible??row.status!=='identity_hold',
    low_date:row.low_date??row.min_date??null,low_price:low,high_date:row.high_date??row.max_date??null,high_price:high,
    candles:row.candles??row.daily??[],coverage_status:row.coverage_status??row.status??'included'};
}
export function normalizeWeekly(data={}) {return {...data,companies:(data.companies??data.stocks??[]).map(normalizeStock),data_as_of:data.data_as_of??data.latest_candle_date??data.as_of_date??null,generated_at:data.generated_at??data.generated_at_utc??null};}
export function validDate(value) {if(typeof value!=='string'||!/^\d{4}-\d{2}-\d{2}$/.test(value))return false;const t=Date.parse(value+'T00:00:00Z');return Number.isFinite(t)&&new Date(t).toISOString().slice(0,10)===value;}
// Cross multiplication keeps an exact 10% move out of a strictly-above-10% screen.
function decimal(value) {
  const text=String(value??'').trim(),m=/^([+-]?)(\d+)(?:\.(\d*))?(?:e([+-]?\d+))?$/i.exec(text);
  if(!m||text.length>80)return null;
  const exponent=Number(m[4]??0);if(!Number.isInteger(exponent)||Math.abs(exponent)>30)return null;
  const scale=(m[3]??'').length-exponent;let numerator=BigInt(m[2]+(m[3]??''))*(m[1]==='-'?-1n:1n),denominator=1n;
  if(scale>=0)denominator=10n**BigInt(scale);else numerator*=10n**BigInt(-scale);
  return {n:numerator,d:denominator};
}
export function orderedMove(stock,weekFrom=null,weekTo=null) {
  if(!validDate(stock.low_date)||!validDate(stock.high_date)||stock.low_date>=stock.high_date)return null;
  if(weekFrom&&(stock.low_date<weekFrom||stock.high_date<weekFrom)||weekTo&&(stock.low_date>weekTo||stock.high_date>weekTo))return null;
  const low=number(stock.low_price),high=number(stock.high_price);if(low===null||high===null||low<=0||high<=0)return null;
  return 100*(high-low)/low;
}
export function matchesThreshold(stock,threshold,weekFrom=null,weekTo=null) {
  if(stock.eligible===false||['identity_hold','empty_history','insufficient_sessions'].includes(stock.coverage_status))return false;
  const move=orderedMove(stock,weekFrom,weekTo),limit=number(threshold);if(move===null||move<=0||limit===null||limit<0||limit>1000)return false;
  const low=decimal(stock.low_price),high=decimal(stock.high_price),target=decimal(threshold);if(!low||!high||!target)return false;
  return 100n*target.d*(high.n*low.d-low.n*high.d)>target.n*low.n*high.d;
}
export function filterMovers(stocks,{cap='large',threshold=5,search='',sort='move',weekFrom=null,weekTo=null}={}) {
  const query=String(search).trim().toLocaleLowerCase('en-IN');
  const rows=stocks.filter(row=>row.cap_group===cap&&matchesThreshold(row,threshold,weekFrom,weekTo)&&(!query||`${row.symbol} ${row.name} ${row.exchange}`.toLocaleLowerCase('en-IN').includes(query)));
  return rows.sort((a,b)=>sort==='name'?a.name.localeCompare(b.name)||a.symbol.localeCompare(b.symbol):sort==='cap'?(number(b.market_cap_inr_crore)??-1)-(number(a.market_cap_inr_crore)??-1)||a.symbol.localeCompare(b.symbol):orderedMove(b)-orderedMove(a)||a.symbol.localeCompare(b.symbol)||String(a.instrument_id).localeCompare(String(b.instrument_id)));
}
export function normalizeOrder(saved,available) {const ids=available.map(tile=>typeof tile==='string'?tile:tile.id);return [...new Set([...(Array.isArray(saved)?saved:[]).filter(id=>ids.includes(id)),...ids])];}
export function moveTile(order,id,targetIndex) {const next=order.filter(value=>value!==id);if(!order.includes(id))return [...order];next.splice(Math.max(0,Math.min(next.length,targetIndex)),0,id);return next;}
export function normalizePreferences(value={}) {
  if(!value||typeof value!=='object'||Array.isArray(value))value={};const thresholds={...DEFAULT_THRESHOLDS};
  for(const cap of CAPS){const n=number(value.thresholds?.[cap]);if(n!==null&&n>=0&&n<=1000)thresholds[cap]=n;}
  return {order:Array.isArray(value.order)?value.order.filter(id=>typeof id==='string'):[],thresholds,cap:CAPS.includes(value.cap)?value.cap:'large',search:typeof value.search==='string'?value.search.slice(0,200):'',sort:['move','name','cap'].includes(value.sort)?value.sort:'move'};
}
export function loadPreferences(storage) {try{return normalizePreferences(JSON.parse(storage.getItem(PREFERENCES_KEY)??'{}'));}catch{return normalizePreferences();}}
export function savePreferences(storage,value) {try{storage.setItem(PREFERENCES_KEY,JSON.stringify(normalizePreferences(value)));return true;}catch{return false;}}
export function csvText(rows) {return rows.map(row=>row.map(value=>{let s=String(value??'');if(/^[=+@\-\t\r]/.test(s))s="'"+s;return /[",\r\n]/.test(s)?'"'+s.replaceAll('"','""')+'"':s;}).join(',')).join('\r\n');}
export function moverCsv(rows) {return csvText([['Company','Symbol','Exchange','Cap group','Saved cap INR crore','Earlier low date','Earlier low','Later high date','Later high','Ordered rise percent','Coverage'],...rows.map(row=>[row.name,row.symbol,row.exchange,row.cap_group,row.market_cap_inr_crore,row.low_date,row.low_price,row.high_date,row.high_price,orderedMove(row),row.coverage_status])]);}
