import test from 'node:test';
import assert from 'node:assert/strict';
import {webcrypto} from 'node:crypto';
import {istWeekKey,isCurrentIstWeek,safeCitationUrl,responseError,cacheIdentity,reviewCacheKey,completedCacheRecord,createReviewCache,consumeReviewStream,appendCitedReport,createAiReview,reviewProgressText,supportedEffortChoices,defaultEffortChoice,safeRequestDiagnostics,MODEL_PREFERENCE_PREFIX,EFFORT_PREFERENCE_PREFIX} from './ai-review.mjs';

const context={provider:'OpenAI',modelId:'gpt-research',billingRoute:'chatgpt_allowance',profileId:'profile-a',weekKey:'2026-12-07',effort:'high',promptVersion:'1',toolsVersion:'1'};
const report={text:'Evidence says ₹100 → ₹110.\nExact original second line.',citations:[{url:'https://example.com/filing',title:'Filing',startIndex:0,endIndex:8}],requestedModelId:'gpt-research',actualModelId:'gpt-research-2026',billingRoute:'chatgpt_allowance',provider:'OpenAI',completedAt:'2026-12-12T01:00:00Z',requestId:'request-1',effort:'high',profileId:'profile-a'};
test('current-week gate changes at Monday midnight IST, including UTC Sunday',()=>{
  assert.equal(istWeekKey(new Date('2026-12-13T18:29:59Z')),'2026-12-07');
  assert.equal(istWeekKey(new Date('2026-12-13T18:30:00Z')),'2026-12-14');
  assert.equal(isCurrentIstWeek('2026-12-07','2026-12-11',new Date('2026-12-12T00:00:00Z')),true);
  assert.equal(isCurrentIstWeek('2026-11-30','2026-12-04',new Date('2026-12-12T00:00:00Z')),false);
  assert.equal(isCurrentIstWeek('2026-12-07','2026-12-14',new Date('2026-12-12T00:00:00Z')),false);
});
test('cache key varies with exact prompt, account, route, model, week and tool settings',async()=>{
  const key=await reviewCacheKey('Why?\n',context,webcrypto);
  assert.match(key,/^[a-f0-9]{64}$/);
  assert.notEqual(key,await reviewCacheKey('Why?',context,webcrypto));
  for(const field of Object.keys(context))assert.notEqual(key,await reviewCacheKey('Why?\n',{...context,[field]:context[field]+'-changed'},webcrypto),field);
  assert.equal(cacheIdentity('Why?',{...context,token:'private'}),cacheIdentity('Why?',context));
});
test('completed cache preserves exact report text but whitelists metadata and safe sources',()=>{
  const saved=completedCacheRecord({...report,accessToken:'secret',citations:[...report.citations,{url:'javascript:alert(1)',title:'unsafe'}]},'Exact prompt',{...context,apiKey:'secret'});
  assert.equal(saved.report.text,report.text);
  assert.equal(saved.report.actualModelId,report.actualModelId);
  assert.equal(saved.report.billingRoute,'chatgpt_allowance');
  assert.equal(saved.report.citations.length,1);
  assert.doesNotMatch(JSON.stringify(saved),/secret|accessToken|apiKey/);
  assert.throws(()=>completedCacheRecord({text:'   '},'prompt',context),/Only completed/);
  assert.throws(()=>completedCacheRecord({...report,billingRoute:'api'},'prompt',context),/cache identity/);
  assert.throws(()=>completedCacheRecord({...report,effort:'low'},'prompt',context),/cache identity/);
  assert.throws(()=>completedCacheRecord({...report,provider:'OtherProvider'},'prompt',context),/cache identity/);
});
test('API errors support nested host errors and flat gateway errors without object coercion',()=>{
  const nested=responseError({error:{code:'credentials_expired',message:'Reconnect your account.'}});
  assert.equal(nested.message,'Reconnect your account.');assert.equal(nested.code,'credentials_expired');
  const flat=responseError({error:'gateway_error',message:'Backend unavailable.',code:'upstream_failed'});
  assert.equal(flat.message,'Backend unavailable.');assert.equal(flat.code,'upstream_failed');
  assert.equal(responseError({error:'Plain rejection'}).message,'Plain rejection');
  for(const value of [null,undefined,{}, {error:{unexpected:true}},{message:{unexpected:true}}])assert.equal(responseError(value,'Request rejected.').message,'Request rejected.');
});
function memoryIndexedDB(){
  const records=new Map();let exists=false;
  const db={objectStoreNames:{contains:()=>exists},createObjectStore(){exists=true;},transaction(_name,mode){const tx={objectStore(){return {get(key){const request={};queueMicrotask(()=>{request.result=records.get(key);request.onsuccess?.();});return request;},put(value,key){if(mode!=='readwrite')throw new Error('readonly');queueMicrotask(()=>{records.set(key,structuredClone(value));tx.oncomplete?.();});}};}};return tx;}};
  return {records,open(){const request={};queueMicrotask(()=>{request.result=db;if(!exists)request.onupgradeneeded?.();request.onsuccess?.();});return request;}};
}
test('IndexedDB cache stores completed reports and rejects partial records',async()=>{
  const idb=memoryIndexedDB(),cache=createReviewCache(idb);
  assert.equal(await cache.get('not-here'),null);
  await assert.rejects(cache.put('partial',{version:1,report:{text:''}}),/Incomplete/);
  await cache.put('complete',completedCacheRecord(report,'Question',context));
  assert.deepEqual((await cache.get('complete')).report,completedCacheRecord(report,'Question',context).report);
  await assert.rejects(createReviewCache(null).get('key'),/unavailable/);
});
function streamed(text,chunkBytes=1){const bytes=new TextEncoder().encode(text);let offset=0;return {body:new ReadableStream({pull(controller){if(offset>=bytes.length){controller.close();return;}controller.enqueue(bytes.slice(offset,offset+=chunkBytes));}})};}
test('stream reader retains UTF-8 across split SSE CRLF packets',async()=>{
  const events=[];await consumeReviewStream(streamed('data: '+JSON.stringify({type:'delta',text:'₹ → café'})+'\r\n\r\ndata: '+JSON.stringify({type:'completed',report})+'\r\n\r\n'),event=>events.push(event));
  assert.equal(events[0].text,'₹ → café');assert.deepEqual(events[1].report,report);
});
test('failed or truncated streams are explicit and never completed',async()=>{
  await assert.rejects(consumeReviewStream(streamed('data: {"type":"delta","text":"partial"}\n\n'),()=>{}),/ended before completion/);
  await assert.rejects(consumeReviewStream(streamed('data: {"type":"error","code":"quota","message":"Allowance unavailable"}\n\n'),()=>{}),/Allowance unavailable/);
  await assert.rejects(consumeReviewStream(streamed('data: {broken}\n\n'),()=>{}),/unreadable/);
});
class DomNode{
  constructor(tag){this.tagName=tag;this.children=[];this.attributes={};this.listeners={};this.value='';this.scrollHeight=0;this.scrollTop=0;this.clientHeight=0;}
  append(...children){this.children.push(...children);}
  replaceChildren(...children){this.children=[...children];}
  setAttribute(key,value){this.attributes[key]=value;if(key==='id')this.id=value;}
  addEventListener(key,value){this.listeners[key]=value;}
  set textContent(value){this.children=[String(value)];}
  get textContent(){return this.children.map(c=>typeof c==='object'?c.textContent:String(c)).join('');}
  querySelector(tag){return descend(this).find(n=>n.tagName===tag);}
  scrollIntoView(){this.didScroll=true;}
  focus(){this.didFocus=true;}
}
function descend(node){return [node,...node.children.filter(c=>c&&typeof c==='object').flatMap(descend)];}
function fakeDocument(){return {createElement:tag=>new DomNode(tag),createTextNode:text=>{const n=new DomNode('#text');n.textContent=text;return n;}};}
test('report renderer keeps untrusted HTML as text and restricts clickable citations',()=>{
  const document=fakeDocument(),container=new DomNode('div');
  appendCitedReport(document,container,{text:'<img src=x onerror=alert(1)> source',citations:[{url:'https://exchange.test/a',title:'<script>bad</script>',startIndex:28,endIndex:34},{url:'javascript:alert(1)'},{url:'data:text/html,bad'},{url:'https://user:password@host/'}]});
  assert.match(container.textContent,/<img src=x/);
  const anchors=descend(container).filter(n=>n.tagName==='a');assert.equal(anchors.length,2);
  for(const anchor of anchors){assert.equal(anchor.attributes.href,'https://exchange.test/a');assert.equal(anchor.attributes.rel,'noopener noreferrer');}
  assert.equal(descend(container).some(n=>n.tagName==='img'||n.tagName==='script'),false);
  for(const url of ['javascript:x','data:text/plain,x','file:///a','https://x:y@host/a','not a URL'])assert.equal(safeCitationUrl(url),null);
});
function mockUi({remembered=false,weekFrom='2026-12-07',onReviews,allowanceOnlyConfirmed=true,uiOptions={},modelRows,sharedStorage}={}){
  const calls=[],storage=sharedStorage??new Map(),document=fakeDocument(),idb=memoryIndexedDB();
  if(remembered)storage.set(MODEL_PREFERENCE_PREFIX+'chatgpt_allowance:profile-a','gpt-research');
  const window={listeners:{},localStorage:{getItem:key=>storage.get(key),setItem:(key,value)=>storage.set(key,value)},addEventListener(key,fn){this.listeners[key]=fn;},removeEventListener(key){delete this.listeners[key];},matchMedia:()=>({matches:true})};
  const model={id:7,modelId:'gpt-research',displayName:'GPT Research',isCurrent:true,canResearch:true,supportedReasoningEfforts:['high']};
  const fetchImpl=async(url,options={})=>{
    calls.push({url,options});
    if(url==='/api/ai/reviews')return onReviews?onReviews(options):new Response('data: '+JSON.stringify({type:'completed',report})+'\n\n',{headers:{'Content-Type':'text/event-stream'}});
    let body;if(url==='/api/ai/status')body={connections:{chatgpt_allowance:{connected:true,profileId:'profile-a',label:'My ChatGPT',allowanceOnlyConfirmed},api:{connected:false}}};
    else if(url.startsWith('/api/ai/models?'))body={models:modelRows??[model,{id:8,modelId:'image-only',displayName:'Image only',canResearch:false,disabledReason:'No web research',isCurrent:true}],profileId:'profile-a'};
    else if(url==='/api/ai/session')body={csrfToken:'local-csrf'};
    else if(url==='/api/ai/review-preview'){const request=JSON.parse(options.body);const selected=(modelRows??[model]).find(m=>m.id===request.modelRowId);body={prompt:'Why did Test Limited (NSE:TEST) move this week from ₹100 to ₹110?',requestFingerprint:'sealed',cacheContext:{...context,modelId:selected?.modelId??context.modelId,effort:request.effort??'high'},eligible:true};}
    else body={};
    return new Response(JSON.stringify(body),{headers:{'Content-Type':'application/json'}});
  };
  const ui=createAiReview({document,window,weekly:{query_id:'query-007',week_from:weekFrom,week_to:weekFrom==='2026-12-07'?'2026-12-11':'2026-12-04'},row:{instrument_id:'1',name:'Test Limited',symbol:'TEST'},fetchImpl,cryptoImpl:webcrypto,indexedDBImpl:idb,now:()=>new Date('2026-12-12T00:00:00Z'),...uiOptions});
  return {ui,calls,storage,idb,document,window};
}
const settle=()=>new Promise(resolve=>setImmediate(resolve));
async function waitUntil(predicate){for(let i=0;i<100;i++){if(predicate())return;await new Promise(resolve=>setTimeout(resolve,1));}throw new Error('Mock UI did not reach the expected state.');}

test('completed reports render rich content and retain exact original Markdown without another request',async()=>{
  const text='# Weekly investigation\n\n## Evidence\nA **material** move.\n\n| Date | Change |\n| --- | ---: |\n| 9 Dec | +5% |\n';
  const f=mockUi({remembered:true,onReviews:()=>new Response('data: '+JSON.stringify({type:'completed',report:{...report,text}})+'\n\n')});
  await settle();await settle();await f.ui.action.listeners.click();
  assert.equal(descend(f.ui.slot).find(n=>n.tagName==='h1').textContent,'Weekly investigation');
  assert.equal(descend(f.ui.slot).filter(n=>n.tagName==='table').length,1);
  assert.equal([...f.idb.records.values()][0].report.text,text);
  const response=descend(f.ui.slot).find(n=>n.attributes['aria-label']==='AI investigation response');
  const view=descend(f.ui.slot).find(n=>n.attributes['aria-label']==='Response display');
  view.value='original';view.listeners.change();assert.equal(response.textContent,text);
  view.value='formatted';view.listeners.change();assert.equal(descend(response).some(n=>n.tagName==='strong'),true);
  const expand=descend(f.ui.slot).find(n=>n.tagName==='button'&&n.textContent==='Expand report');expand.listeners.click();assert.match(response.className,/ai-response-expanded/);assert.equal(expand.attributes['aria-expanded'],'true');
  expand.listeners.click();assert.equal(response.className,'ai-response');
  assert.equal(f.calls.filter(c=>c.url==='/api/ai/reviews').length,1);f.ui.dispose();
});

test('opening saved text is local only, safely formatted and never promoted to the completed cache',async()=>{
  const f=mockUi();await settle();await settle();
  const file=descend(f.ui.controls).find(n=>n.attributes.type==='file');
  const text='# Recovered response\n\n**Exact original** ₹ data.\n<script>literal</script>\n';
  file.files=[{name:'previous-report.md',size:Buffer.byteLength(text),text:async()=>text}];await file.listeners.change();
  assert.equal(descend(f.ui.slot).find(n=>n.tagName==='h1').textContent,'Recovered response');
  assert.match(f.ui.slot.textContent,/Opened saved response — no AI request was made/);
  assert.equal(descend(f.ui.slot).some(n=>n.tagName==='script'),false);
  assert.equal(f.calls.filter(c=>c.options.method==='POST').length,0);assert.equal(f.idb.records.size,0);
  const view=descend(f.ui.slot).find(n=>n.attributes['aria-label']==='Response display');view.value='original';view.listeners.change();
  assert.equal(descend(f.ui.slot).find(n=>n.attributes['aria-label']==='AI investigation response').textContent,text);
  file.files=[{name:'too-big.txt',size:5*1024*1024+1,text:async()=>{throw new Error('Must not read an oversized file');}}];await file.listeners.change();
  assert.match(f.ui.controls.textContent,/smaller than 5 MB/);assert.equal(descend(f.ui.slot).find(n=>n.attributes['aria-label']==='AI investigation response').textContent,text);f.ui.dispose();
});

test('an incomplete stream retains its full final partial text in the formatted viewer without caching',async()=>{
  const text='# Partial investigation\n\n**Still incomplete**\n';
  const f=mockUi({remembered:true,onReviews:()=>new Response('data: '+JSON.stringify({type:'delta',text:text.slice(0,12)})+'\n\ndata: '+JSON.stringify({type:'delta',text:text.slice(12)})+'\n\n')});
  await settle();await settle();await f.ui.action.listeners.click();
  assert.equal(descend(f.ui.slot).find(n=>n.tagName==='h1').textContent,'Partial investigation');
  assert.match(f.ui.slot.textContent,/Incomplete — not cached/);assert.equal(f.idb.records.size,0);
  const view=descend(f.ui.slot).find(n=>n.attributes['aria-label']==='Response display');view.value='original';view.listeners.change();
  assert.equal(descend(f.ui.slot).find(n=>n.attributes['aria-label']==='AI investigation response').textContent,text);assert.equal(f.calls.filter(c=>c.url==='/api/ai/reviews').length,1);f.ui.dispose();
});

test('effort catalogue uses each model list and provider-specific codes with a high default',()=>{
  const gpt={supportedReasoningEfforts:['low','medium','high','max']};assert.equal(defaultEffortChoice(gpt),'high');
  const other={effortLevels:[{code:'adaptive',displayName:'Adaptive',sortOrder:1,isDefault:true},{code:'quick',displayName:'Quick',sortOrder:0,isDefault:false}]};
  assert.deepEqual(supportedEffortChoices(other).map(x=>x.code),['quick','adaptive']);assert.equal(defaultEffortChoice(other),'adaptive');
  assert.equal(defaultEffortChoice({supportedReasoningEfforts:['none','medium']}),'medium');
});

test('selected effort is frozen in request and remembered separately for each model',async()=>{
  const models=[{id:7,provider:'OpenAI',modelId:'gpt-research',displayName:'GPT Research',canResearch:true,isCurrent:true,supportedReasoningEfforts:['low','high','max'],defaultEffort:'high'},
    {id:9,provider:'OpenAI',modelId:'gpt-luna-fixture',displayName:'Luna',canResearch:true,isCurrent:true,supportedReasoningEfforts:['none','medium','high'],defaultEffort:'medium'}];
  const sharedStorage=new Map();const f=mockUi({remembered:true,modelRows:models,sharedStorage,onReviews:options=>new Response('data: '+JSON.stringify({type:'completed',report:{...report,effort:JSON.parse(options.body).effort}})+'\n\n')});
  await settle();await settle();const selects=descend(f.ui.controls).filter(n=>n.tagName==='select'),model=selects[1],effort=selects[2];assert.equal(effort.value,'high');
  effort.value='low';effort.listeners.change();await f.ui.action.listeners.click();assert.equal(JSON.parse(f.calls.find(x=>x.url==='/api/ai/reviews').options.body).effort,'low');assert.equal(f.idb.records.size,1);
  model.value='9';model.listeners.change();assert.equal(effort.value,'medium');effort.value='none';effort.listeners.change();
  model.value='7';model.listeners.change();assert.equal(effort.value,'low');
  f.ui.dispose();const next=mockUi({modelRows:models,sharedStorage});await settle();await settle();assert.equal(descend(next.ui.controls).filter(n=>n.tagName==='select')[2].value,'low');next.ui.dispose();
  assert.equal(sharedStorage.get(EFFORT_PREFERENCE_PREFIX+JSON.stringify(['chatgpt_allowance','profile-a','OpenAI','gpt-luna-fixture'])),'none');
});

test('diagnostics preserve request metadata and search counts while excluding private payloads',async()=>{
  const diagnostics={clientRequestId:'client-fixture',providerRequestId:'request-fixture',responseId:'response-fixture',outcome:'incomplete',totalEvents:503,distinctSearchCount:12,answerCharacterCount:448,lastEventType:'response.output_text.delta',eventCounts:{'response.web_search_call.completed':12,'response.output_text.delta':30,Authorization:2},accessToken:'SECRET',prompt:'PRIVATE',queries:['PRIVATE'],text:'PRIVATE'};
  const safe=safeRequestDiagnostics(diagnostics);assert.equal(safe.distinctSearchCount,12);assert.doesNotMatch(JSON.stringify(safe),/SECRET|PRIVATE|Authorization/);
  const f=mockUi({remembered:true,onReviews:()=>new Response('data: '+JSON.stringify({type:'diagnostics',diagnostics})+'\n\ndata: '+JSON.stringify({type:'delta',text:'partial'})+'\n\ndata: '+JSON.stringify({type:'error',code:'stream_interrupted',message:'Stream ended',diagnostics})+'\n\n')});
  await settle();await settle();await f.ui.action.listeners.click();const box=descend(f.ui.slot).find(n=>n.attributes['aria-label']==='Redacted request diagnostics');
  assert.match(box.textContent,/request-fixture/);assert.match(box.textContent,/"distinctSearchCount": 12/);assert.doesNotMatch(box.textContent,/SECRET|PRIVATE|Authorization/);assert.equal(f.idb.records.size,0);assert.equal(f.calls.filter(x=>x.url==='/api/ai/reviews').length,1);f.ui.dispose();
});

test('progress distinguishes elapsed time, actual provider events and local liveness without a percentage',()=>{
  const record={startedAtMs:1000,modelName:'Research model',effort:'max',lastProviderAtMs:null,lastStreamAtMs:null};
  assert.match(reviewProgressText(record,301000),/5m 00s elapsed.*Waiting for first public provider event.*Waiting for local stream/);
  record.lastProviderAtMs=61000;record.lastStreamAtMs=300000;
  assert.match(reviewProgressText(record,301000),/Last provider event 4m 00s ago.*Local stream update 1s ago/);
  assert.doesNotMatch(reviewProgressText(record,301000),/%|complete/i);
});

test('heartbeat updates liveness without replacing provider stage; focus preserves progress and cancellation clears timer',async()=>{
  let time=Date.parse('2026-12-12T00:00:00Z'),tick,sink;const cleared=[];
  const f=mockUi({remembered:true,uiOptions:{now:()=>new Date(time),setIntervalImpl:fn=>{tick=fn;return 42;},clearIntervalImpl:id=>cleared.push(id)},onReviews:options=>new Response(new ReadableStream({start(controller){sink=controller;options.signal.addEventListener('abort',()=>controller.error(new DOMException('Cancelled','AbortError')),{once:true});}}))});
  await settle();await settle();const running=f.ui.action.listeners.click();await waitUntil(()=>sink);
  const emit=value=>sink.enqueue(new TextEncoder().encode('data: '+JSON.stringify(value)+'\n\n'));
  time+=1000;emit({type:'status',message:'Researching provider sources',providerEventType:'response.web_search_call.searching'});await settle();
  time+=61000;emit({type:'heartbeat',elapsedSeconds:62});await settle();tick();
  const progress=descend(f.ui.slot).find(n=>n.attributes['data-testid']==='ai-review-progress');
  assert.match(progress.textContent,/1m 02s elapsed.*Last provider event 1m 01s ago.*Local stream update 0s ago/);
  f.window.listeners.focus();await settle();await settle();
  assert.match(f.ui.slot.textContent,/Researching provider sources/);
  const cancel=descend(f.ui.slot).find(n=>n.tagName==='button'&&n.textContent==='Cancel investigation');cancel.listeners.click();await running;
  assert.deepEqual(cleared,[42]);assert.equal(f.idb.records.size,0);assert.equal(f.calls.filter(x=>x.url==='/api/ai/reviews').length,1);f.ui.dispose();
});

test('malformed streaming data cancels its reader and aborts transport without a retry or cache',async()=>{
  let cancelled=false,requestSignal;
  const f=mockUi({remembered:true,onReviews:options=>{requestSignal=options.signal;return new Response(new ReadableStream({start(controller){controller.enqueue(new TextEncoder().encode('data: {invalid}\n\n'));},cancel(){cancelled=true;}}));}});
  await settle();await settle();await f.ui.action.listeners.click();
  assert.equal(cancelled,true);assert.equal(requestSignal.aborted,true);assert.match(f.ui.slot.textContent,/unreadable data/);assert.equal(f.idb.records.size,0);assert.equal(f.calls.filter(x=>x.url==='/api/ai/reviews').length,1);f.ui.dispose();
});
test('stock UI defaults weekly allowance and requires model choice without starting inference',async()=>{
  const {ui,calls}=mockUi();await settle();await settle();
  const selects=descend(ui.controls).filter(n=>n.tagName==='select');
  assert.equal(selects[0].value,'chatgpt_allowance');assert.equal(selects[1].value,'');
  await ui.action.listeners.click();
  assert.match(ui.slot.textContent,/Choose an eligible research model/);
  assert.equal(calls.some(c=>c.url==='/api/ai/reviews'),false);
  assert.equal(descend(ui.slot).find(n=>n.tagName==='textarea').readOnly,true);
  ui.dispose();
});
test('review sends sealed IDs, caches completion, and replay shows original model and billing without inference',async()=>{
  const {ui,calls,idb}=mockUi({remembered:true});await settle();await settle();
  await ui.action.listeners.click();
  assert.equal(calls.filter(c=>c.url==='/api/ai/reviews').length,1);
  const request=calls.find(c=>c.url==='/api/ai/reviews');
  assert.deepEqual(JSON.parse(request.options.body),{queryId:'query-007',instrumentId:'1',modelRowId:7,billingRoute:'chatgpt_allowance',effort:'high',requestFingerprint:'sealed'});
  assert.equal(request.options.headers['X-DreamAlpha-Csrf'],'local-csrf');
  assert.equal(idb.records.size,1);
  await ui.action.listeners.click();
  assert.equal(calls.filter(c=>c.url==='/api/ai/reviews').length,1);
  assert.match(ui.slot.textContent,/Served from browser cache/);
  assert.match(ui.slot.textContent,/gpt-research-2026/);
  assert.match(ui.slot.textContent,/Original billing route: ChatGPT weekly allowance/);
  const refresh=descend(ui.slot).find(n=>n.tagName==='button'&&n.textContent==='Refresh review');await refresh.listeners.click();
  assert.equal(calls.filter(c=>c.url==='/api/ai/reviews').length,2);
  ui.dispose();
});
test('older week is disabled and cannot send a prompt',async()=>{
  const {ui,calls}=mockUi({remembered:true,weekFrom:'2026-11-30'});await settle();await ui.action.listeners.click();
  assert.equal(ui.action.disabled,true);assert.equal(calls.some(c=>c.url==='/api/ai/review-preview'||c.url==='/api/ai/reviews'),false);ui.dispose();
});
test('weekly allowance policy must be confirmed before inference',async()=>{
  const {ui,calls,idb}=mockUi({remembered:true,allowanceOnlyConfirmed:false});await settle();await settle();await ui.action.listeners.click();
  assert.equal(calls.some(c=>c.url==='/api/ai/reviews'),false);assert.equal(idb.records.size,0);
  assert.match(ui.slot.textContent,/Confirm that extra-credit spending is disabled/);ui.dispose();
});
test('quota error has no automatic retry, fallback or partial cache',async()=>{
  const {ui,calls,idb}=mockUi({remembered:true,onReviews:()=>new Response('data: {"type":"delta","text":"partial"}\n\ndata: {"type":"error","code":"quota","message":"Weekly quota exceeded"}\n\n')});
  await settle();await settle();await ui.action.listeners.click();
  assert.equal(calls.filter(c=>c.url==='/api/ai/reviews').length,1);assert.equal(idb.records.size,0);
  assert.equal(JSON.parse(calls.find(c=>c.url==='/api/ai/reviews').options.body).billingRoute,'chatgpt_allowance');
  assert.match(ui.slot.textContent,/Weekly quota exceeded.*not be retried automatically/s);ui.dispose();
});
test('nested non-OK inference errors display their message without retry or cache',async()=>{
  const {ui,calls,idb}=mockUi({remembered:true,onReviews:()=>new Response(JSON.stringify({error:{code:'allowance_exhausted',message:'Weekly allowance has been exhausted.'}}),{status:429,headers:{'Content-Type':'application/json'}})});
  await settle();await settle();await ui.action.listeners.click();
  assert.match(ui.slot.textContent,/Weekly allowance has been exhausted/);assert.doesNotMatch(ui.slot.textContent,/\[object Object\]/);
  assert.equal(calls.filter(c=>c.url==='/api/ai/reviews').length,1);assert.equal(idb.records.size,0);ui.dispose();
});
test('one active review can be cancelled without caching or duplicate request',async()=>{
  const {ui,calls,idb}=mockUi({remembered:true,onReviews:options=>new Promise((_resolve,reject)=>{options.signal.addEventListener('abort',()=>reject(new DOMException('Cancelled','AbortError')),{once:true});})});
  await settle();await settle();const running=ui.action.listeners.click();await waitUntil(()=>calls.some(c=>c.url==='/api/ai/reviews'));
  assert.equal(ui.action.disabled,true);await ui.action.listeners.click();
  assert.equal(calls.filter(c=>c.url==='/api/ai/reviews').length,1);
  const cancel=descend(ui.slot).find(n=>n.tagName==='button'&&n.textContent==='Cancel investigation');assert.equal(cancel.disabled,false);cancel.listeners.click();await running;
  assert.equal(idb.records.size,0);assert.match(ui.slot.textContent,/Investigation cancelled/);assert.equal(ui.action.disabled,false);ui.dispose();
});
test('navigation keeps the active request cancellable without starting another',async()=>{
  const first=mockUi({remembered:true,onReviews:options=>new Promise((_resolve,reject)=>options.signal.addEventListener('abort',()=>reject(new DOMException('Cancelled','AbortError')),{once:true}))});
  await settle();await settle();const running=first.ui.action.listeners.click();await waitUntil(()=>first.calls.some(c=>c.url==='/api/ai/reviews'));first.ui.dispose();
  const next=mockUi({remembered:true});await settle();await settle();assert.equal(next.ui.action.disabled,true);
  const cancel=descend(next.ui.controls).find(n=>n.tagName==='button'&&n.textContent==='Cancel active investigation');assert.equal(cancel.hidden,false);cancel.listeners.click();await running;
  assert.equal(first.idb.records.size,0);assert.equal(next.ui.action.disabled,false);assert.equal(cancel.hidden,true);next.ui.dispose();
});
