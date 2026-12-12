// Browser-only review UI. Credentials and inference routing belong to the local backend.
import {renderReport} from './report-markdown.mjs';
export const MODEL_PREFERENCE_PREFIX='dreamalpha.ai-model.v1:';
export const EFFORT_PREFERENCE_PREFIX='dreamalpha.ai-effort.v1:';
export const BILLING_LABELS={chatgpt_allowance:'ChatGPT weekly allowance',api:'API credits & billing'};
let activeReview=null;
const activityListeners=new Set();
function notifyActivity(){for(const fn of activityListeners)fn();}

export function reviewProgressText(review,nowMs=Date.now()){
  const elapsed=Math.max(0,Math.floor((nowMs-review.startedAtMs)/1000));
  const duration=value=>value<60?`${value}s`:`${Math.floor(value/60)}m ${String(value%60).padStart(2,'0')}s`;
  const ago=value=>duration(Math.max(0,Math.floor((nowMs-value)/1000)))+' ago';
  return `${duration(elapsed)} elapsed · ${review.modelName}${review.effort?' · '+review.effort+' effort':''} · `+
    (review.lastProviderAtMs!=null?`Last provider event ${ago(review.lastProviderAtMs)}`:'Waiting for first public provider event')+' · '+
    (review.lastStreamAtMs!=null?`Local stream update ${ago(review.lastStreamAtMs)}`:'Waiting for local stream')+
    (review.diagnostics?` · Distinct web calls: ${review.diagnostics.distinctSearchCount??0} · Answer characters: ${review.diagnostics.answerCharacterCount??0}`:'');
}

export function supportedEffortChoices(model){
  const rows=Array.isArray(model?.effortLevels)?model.effortLevels:[];
  const values=rows.length?rows.map(row=>({code:row.code,displayName:row.displayName||row.code,isDefault:row.isDefault===true,sortOrder:row.sortOrder??0})):(model?.supportedReasoningEfforts??[]).map((code,sortOrder)=>({code,displayName:code,isDefault:code===model?.defaultEffort,sortOrder}));
  return values.filter(row=>typeof row.code==='string'&&row.code.length>0).sort((a,b)=>a.sortOrder-b.sortOrder);
}
export function defaultEffortChoice(model){const levels=supportedEffortChoices(model);return levels.find(row=>row.isDefault)?.code??(levels.some(row=>row.code==='high')?'high':levels.some(row=>row.code==='medium')?'medium':levels[0]?.code??'');}
export function safeRequestDiagnostics(value){
  if(!value||typeof value!=='object'||Array.isArray(value))return null;
  const fields=['clientRequestId','providerRequestId','responseId','requestedModelId','actualModelId','effort','billingRoute','httpStatus','httpVersion','contentType','startedAt','completedAt','elapsedMs','timeToFirstEventMs','timeToFirstTextMs','totalEvents','lastEventType','lastSequenceNumber','duplicateSequenceCount','outOfOrderSequenceCount','distinctSearchCount','answerCharacterCount','sawDoneMarker','terminalEventType','incompleteReason','outcome','errorCode','providerErrorCode','receiptWriteError','receiptRelativePath','receiptStatus','trackingTruncated'];
  const clean={};for(const key of fields){const v=value[key];if(v===null||typeof v==='boolean'||typeof v==='number'&&Number.isFinite(v))clean[key]=v;else if(typeof v==='string')clean[key]=v.slice(0,512);}
  if(value.eventCounts&&typeof value.eventCounts==='object'&&!Array.isArray(value.eventCounts))clean.eventCounts=Object.fromEntries(Object.entries(value.eventCounts).filter(([k,v])=>/^(response\.[A-Za-z0-9_.]+|error)$/.test(k)&&k.length<=128&&Number.isSafeInteger(v)&&v>=0).slice(0,256));
  return Object.keys(clean).length?clean:null;
}

export function istWeekKey(now=new Date()){
  const values=Object.fromEntries(new Intl.DateTimeFormat('en-CA',{timeZone:'Asia/Kolkata',year:'numeric',month:'2-digit',day:'2-digit'}).formatToParts(now).map(p=>[p.type,p.value]));
  const day=new Date(`${values.year}-${values.month}-${values.day}T00:00:00Z`);
  day.setUTCDate(day.getUTCDate()-(day.getUTCDay()+6)%7);return day.toISOString().slice(0,10);
}
export function isCurrentIstWeek(from,to,now=new Date()){
  const key=istWeekKey(now),end=new Date(key+'T00:00:00Z');end.setUTCDate(end.getUTCDate()+6);
  return from===key&&typeof to==='string'&&to>=key&&to<=end.toISOString().slice(0,10);
}
export function safeCitationUrl(value){try{const u=new URL(value);return ['https:','http:'].includes(u.protocol)&&!u.username&&!u.password?u.href:null;}catch{return null;}}
export function responseError(value,fallback='AI request failed.'){
  const nested=value?.error&&typeof value.error==='object'?value.error:null;
  const message=[value?.message,nested?.message,typeof value?.error==='string'?value.error:null].find(item=>typeof item==='string'&&item.trim());
  const code=[value?.code,nested?.code].find(item=>typeof item==='string');
  return Object.assign(new Error(message||fallback),{code,diagnostics:safeRequestDiagnostics(value?.diagnostics??nested?.diagnostics)});
}
export function cacheIdentity(prompt,context={}){
  // Fixed fields: no authentication tokens or mutable account display labels.
  return JSON.stringify([String(prompt),context.provider,context.modelId,context.billingRoute,context.profileId,context.weekKey,context.effort,context.promptVersion,context.toolsVersion]);
}
export async function reviewCacheKey(prompt,context,cryptoImpl=globalThis.crypto){
  if(!cryptoImpl?.subtle)throw new Error('Browser hashing is unavailable.');
  const digest=await cryptoImpl.subtle.digest('SHA-256',new TextEncoder().encode(cacheIdentity(prompt,context)));
  return Array.from(new Uint8Array(digest),n=>n.toString(16).padStart(2,'0')).join('');
}
export function completedCacheRecord(report,prompt,context){
  if(!report||typeof report.text!=='string'||!report.text.trim()||!report.completedAt)throw new Error('Only completed reports can be cached.');
  if(report.provider!==context.provider||report.billingRoute!==context.billingRoute||report.profileId!==context.profileId||report.requestedModelId!==context.modelId||report.effort!==context.effort)throw new Error('The completed report does not match its cache identity.');
  return {version:1,prompt,context:{provider:context.provider,modelId:context.modelId,billingRoute:context.billingRoute,profileId:context.profileId,weekKey:context.weekKey,effort:context.effort,promptVersion:context.promptVersion,toolsVersion:context.toolsVersion},report:{text:report.text,citations:(Array.isArray(report.citations)?report.citations:[]).filter(c=>safeCitationUrl(c.url)).map(c=>({url:safeCitationUrl(c.url),title:String(c.title??''),startIndex:c.startIndex,endIndex:c.endIndex})),requestedModelId:report.requestedModelId,actualModelId:report.actualModelId,billingRoute:report.billingRoute,provider:report.provider,completedAt:report.completedAt,requestId:report.requestId,effort:report.effort,profileId:report.profileId}};
}
export function createReviewCache(indexedDBImpl=globalThis.indexedDB){
  let opening;
  const open=()=>opening??=(new Promise((resolve,reject)=>{
    if(!indexedDBImpl){reject(new Error('Browser cache is unavailable.'));return;}
    const request=indexedDBImpl.open('dreamalpha-ai-reviews',1);
    request.onupgradeneeded=()=>{if(!request.result.objectStoreNames.contains('reviews'))request.result.createObjectStore('reviews');};
    request.onsuccess=()=>resolve(request.result);request.onerror=()=>reject(new Error('Browser cache could not be opened.'));request.onblocked=()=>reject(new Error('Browser cache is blocked by another tab.'));
  }));
  return {
    async get(key){const db=await open();return new Promise((resolve,reject)=>{const tx=db.transaction('reviews','readonly'),request=tx.objectStore('reviews').get(key);request.onsuccess=()=>resolve(request.result??null);request.onerror=()=>reject(new Error('Browser cache could not be read.'));});},
    async put(key,record){if(record?.version!==1||!record.report?.text)throw new Error('Incomplete reports are not cached.');const clean=completedCacheRecord(record.report,record.prompt,record.context);const db=await open();return new Promise((resolve,reject)=>{const tx=db.transaction('reviews','readwrite');tx.objectStore('reviews').put(clean,key);tx.oncomplete=()=>resolve();tx.onerror=tx.onabort=()=>reject(new Error('The report could not be cached.'));});}
  };
}

// SSE packets can be split at any byte boundary, including UTF-8 and CRLF.
export async function consumeReviewStream(response,onEvent){
  if(!response.body?.getReader)throw new Error('Streaming responses are unavailable in this browser.');
  const reader=response.body.getReader(),decoder=new TextDecoder();let buffer='',complete=false;
  const packet=text=>{
    const data=text.split(/\r?\n/).filter(line=>line.startsWith('data:')).map(line=>line.slice(5).replace(/^ /,'')).join('\n');
    if(!data||data==='[DONE]')return;
    let item;try{item=JSON.parse(data);}catch{throw new Error('The research stream contained unreadable data.');}
    if(item.type==='error')throw Object.assign(new Error(item.message||'The investigation could not finish.'),{code:item.code,diagnostics:safeRequestDiagnostics(item.diagnostics)});
    onEvent(item);if(item.type==='completed')complete=true;
  };
  try{
    while(true){const {value,done}=await reader.read();buffer+=decoder.decode(value??new Uint8Array(),{stream:!done});let match;while((match=/\r?\n\r?\n/.exec(buffer))){packet(buffer.slice(0,match.index));buffer=buffer.slice(match.index+match[0].length);}if(done)break;}
    if(buffer.trim())packet(buffer);
  }finally{if(!complete)try{await reader.cancel();}catch{}reader.releaseLock();}
  if(!complete)throw new Error('The response stream ended before completion. It was not cached and will not be retried automatically.');
}

function make(document,tag,props={},...children){
  const node=document.createElement(tag);
  for(const [key,value]of Object.entries(props)){if(value===undefined||value===null)continue;if(key==='class')node.className=value;else if(key==='text')node.textContent=value;else if(key==='value')node.value=value;else if(key==='disabled'||key==='hidden'||key==='readOnly'||key==='checked')node[key]=Boolean(value);else if(key.startsWith('on'))node.addEventListener(key.slice(2).toLowerCase(),value);else node.setAttribute(key,String(value));}
  for(const child of children.flat()){if(child===null||child===undefined)continue;node.append(typeof child==='object'?child:document.createTextNode(String(child)));}return node;
}
export function appendCitedReport(document,container,report){
  renderReport(document,container,report);
}

export function createAiReview({document,window,weekly,row,fetchImpl=globalThis.fetch,cryptoImpl=globalThis.crypto,indexedDBImpl=globalThis.indexedDB,now=()=>new Date(),setIntervalImpl=globalThis.setInterval,clearIntervalImpl=globalThis.clearInterval}){
  const $=(tag,props,...children)=>make(document,tag,props,...children),cache=createReviewCache(indexedDBImpl);
  let disposed=false,route='chatgpt_allowance',models=[],profileId=null,status={},csrfPromise,loadVersion=0,section=null,promptBox,responseBox,resultNote,statusLine,progressLine,diagnosticsDetails,diagnosticsBox,latestDiagnostics=null,refreshButton,cancelButton,currentModel=null,displayedReport=null,viewMode,expandButton,expanded=false,lastPaintAt=0;
  const isCurrent=isCurrentIstWeek(weekly.week_from,weekly.week_to,now());
  const slot=$('div',{class:'ai-review-slot','data-testid':'ai-review-slot'});
  const action=$('button',{type:'button',class:'button primary ai-review-button','data-testid':'get-ai-review',disabled:!isCurrent,onclick:()=>run(false)},'Get AI review');
  const billing=$('select',{id:`ai-billing-${row.instrument_id}`,'aria-label':'AI billing route',onchange:()=>{route=billing.value;loadConnection();}},
    $('option',{value:'chatgpt_allowance'},BILLING_LABELS.chatgpt_allowance),$('option',{value:'api'},BILLING_LABELS.api));
  billing.value='chatgpt_allowance';
  const model=$('select',{id:`ai-model-${row.instrument_id}`,'aria-label':'AI research model',onchange:()=>{currentModel=models.find(m=>String(m.id)===model.value)??null;try{if(currentModel&&profileId)window.localStorage.setItem(MODEL_PREFERENCE_PREFIX+route+':'+profileId,currentModel.modelId);}catch{}loadEffortChoices();updateControls();}});
  const effort=$('select',{id:`ai-effort-${row.instrument_id}`,'aria-label':'AI reasoning effort',onchange:()=>{try{if(currentModel&&profileId)window.localStorage.setItem(effortPreferenceKey(),effort.value);}catch{}}});
  const connectionLine=$('p',{class:'ai-connection-status',role:'status'},'Checking AI connection…');
  const connect=$('button',{type:'button',class:'button quiet',onclick:connectChatGpt},'Connect ChatGPT');
  const refreshModels=$('button',{type:'button',class:'button quiet',onclick:async()=>{try{await post('/api/ai/models/refresh',{billingRoute:route});await loadConnection();}catch(e){connectionLine.textContent=e.message;}}},'Refresh models');
  const savedFile=$('input',{type:'file',accept:'.md,.txt,text/plain,text/markdown',hidden:true,'aria-label':'Open a saved AI response',onchange:async()=>{
    const file=savedFile.files?.[0];if(!file)return;
    try{
      if(activeReview)throw new Error('Wait for the active investigation before opening a saved response.');
      if(file.size>5*1024*1024)throw new Error('Choose a text response smaller than 5 MB.');
      const text=await file.text();if(disposed)return;if(activeReview)throw new Error('An investigation started while the file was loading.');
      if(!text.trim())throw new Error('The saved response is empty.');
      showSection();displayedReport={text,citations:[]};paintReport();responseBox.scrollTop=0;
      promptBox.value='No new prompt was sent. The original prompt is not included in this text file.';
      latestDiagnostics=null;diagnosticsDetails.hidden=true;diagnosticsBox.textContent='';progressLine.textContent='';
      statusLine.textContent='Opened saved response — no AI request was made.';
      resultNote.textContent=`Local file: ${file.name} · Original text retained · Not added to the completed-review cache.`;
    }catch(e){connectionLine.textContent=e.message;}finally{savedFile.value='';}
  }});
  const openSaved=$('button',{type:'button',class:'button quiet ai-open-saved',onclick:()=>savedFile.click?.()},'Open saved response');
  const keyInput=$('input',{type:'password',autocomplete:'off',spellcheck:'false','aria-label':'OpenAI API key'});
  const saveKey=$('button',{type:'button',class:'button quiet',onclick:async()=>{try{if(!keyInput.value?.trim())throw new Error('Enter the API key in this local field.');await post('/api/ai/api-credentials',{apiKey:keyInput.value,label:'OpenAI API'});await loadConnection();}catch(e){connectionLine.textContent=e.message;}finally{keyInput.value='';}}},'Save protected API key');
  const apiSetup=$('details',{class:'ai-api-setup',hidden:true},$('summary',{},'Configure API credentials'),$('p',{},'API credits and billing are separate from the weekly allowance.'),keyInput,saveKey);
  const allowanceCheck=$('input',{type:'checkbox',onchange:async()=>{try{await post('/api/ai/allowance-policy',{confirmed:allowanceCheck.checked});await loadConnection();}catch(e){allowanceCheck.checked=false;connectionLine.textContent=e.message;}}});
  const allowancePolicy=$('div',{class:'ai-allowance-policy'},$('label',{},allowanceCheck,' I have disabled extra-credit spending for apps in ChatGPT settings.'),$('a',{href:'https://chatgpt.com/',target:'_blank',rel:'noopener noreferrer'},'Open ChatGPT settings'),$('small',{},'Confirm this for allowance-only use. The app cannot read your remaining weekly balance.'));
  const activeLine=$('p',{class:'ai-connection-status',role:'status',hidden:true});
  const cancelActive=$('button',{type:'button',class:'button quiet',hidden:true,onclick:()=>activeReview?.controller.abort()},'Cancel active investigation');
  const controls=$('section',{class:'ai-review-controls','aria-label':'AI review configuration'},$('div',{class:'field'},$('label',{for:billing.id??`ai-billing-${row.instrument_id}`},'Billing'),billing),$('div',{class:'field ai-model-field'},$('label',{for:model.id??`ai-model-${row.instrument_id}`},'Model'),model),$('div',{class:'field ai-effort-field'},$('label',{for:effort.id??`ai-effort-${row.instrument_id}`},'Effort'),effort),connect,refreshModels,openSaved,savedFile,connectionLine,allowancePolicy,apiSetup,activeLine,cancelActive);
  if(!isCurrent){connectionLine.textContent='New investigations are available only for the current IST week. Refresh the saved weekly screen first.';action.title=connectionLine.textContent;}
  const onFocus=()=>{if(!disposed)loadConnection();};window.addEventListener?.('focus',onFocus);
  activityListeners.add(updateControls);

  async function json(url,options={}){if(!fetchImpl)throw new Error('The AI backend is unavailable.');const response=await fetchImpl(url,{cache:'no-store',...options});let value;try{value=await response.json();}catch{throw new Error('The local AI backend response could not be read.');}if(!response.ok)throw responseError(value);return value;}
  const csrf=()=>csrfPromise??=json('/api/ai/session').then(value=>{if(typeof value.csrfToken!=='string')throw new Error('The local request session is unavailable.');return value.csrfToken;}).catch(e=>{csrfPromise=null;throw e;});
  async function post(url,body,options={}){const token=await csrf();return json(url,{method:'POST',headers:{'Content-Type':'application/json','X-DreamAlpha-Csrf':token},body:JSON.stringify(body),...options});}
  function effortPreferenceKey(){return EFFORT_PREFERENCE_PREFIX+JSON.stringify([route,profileId,currentModel?.provider??'OpenAI',currentModel?.modelId]);}
  function loadEffortChoices(){
    const levels=supportedEffortChoices(currentModel);effort.replaceChildren();
    for(const item of levels)effort.append($('option',{value:item.code},item.displayName));
    let remembered;try{remembered=window.localStorage.getItem(effortPreferenceKey());}catch{}
    effort.value=levels.some(item=>item.code===remembered)?remembered:defaultEffortChoice(currentModel);
    if(!levels.length){effort.append($('option',{value:''},'Choose a model first'));effort.value='';}
  }
  function showDiagnostics(value){const safe=safeRequestDiagnostics(value);if(!safe)return;latestDiagnostics=safe;if(diagnosticsBox&&!disposed){diagnosticsBox.textContent=JSON.stringify(safe,null,2);diagnosticsDetails.hidden=false;}}
  function paintReport(){
    if(!responseBox||!displayedReport)return;
    if(viewMode.value==='original')responseBox.textContent=displayedReport.text;
    else appendCitedReport(document,responseBox,displayedReport);
  }
  function showSection(){
    if(!section){
      const heading=$('h2',{tabindex:'-1'},'AI review');
      promptBox=$('textarea',{class:'ai-prompt',readOnly:true,rows:5,'aria-label':'Generated AI review prompt'});
      responseBox=$('div',{class:'ai-response',role:'region',tabindex:'0','aria-label':'AI investigation response','aria-readonly':'true'});
      viewMode=$('select',{'aria-label':'Response display',onchange:()=>{paintReport();responseBox.scrollTop=0;}},$('option',{value:'formatted'},'Formatted report'),$('option',{value:'original'},'Original Markdown'));viewMode.value='formatted';
      expandButton=$('button',{type:'button',class:'button quiet','aria-expanded':'false',onclick:()=>{expanded=!expanded;responseBox.className='ai-response'+(expanded?' ai-response-expanded':'');expandButton.textContent=expanded?'Compact report':'Expand report';expandButton.setAttribute('aria-expanded',String(expanded));}},'Expand report');
      const responseToolbar=$('div',{class:'ai-response-toolbar'},$('span',{class:'ai-response-label'},'Response'),$('div',{class:'ai-response-tools'},viewMode,expandButton));
      statusLine=$('p',{class:'ai-review-status',role:'status','aria-live':'polite'});
      progressLine=$('p',{class:'ai-review-progress','data-testid':'ai-review-progress','aria-live':'off'});
      diagnosticsBox=$('pre',{class:'ai-diagnostics','aria-label':'Redacted request diagnostics',tabindex:'0'});
      diagnosticsDetails=$('details',{class:'ai-diagnostics-details',hidden:true},$('summary',{},'Request diagnostics'),diagnosticsBox);
      resultNote=$('p',{class:'ai-result-note','data-testid':'ai-result-provenance'});
      refreshButton=$('button',{type:'button',class:'button quiet',onclick:()=>run(true)},'Refresh review');
      cancelButton=$('button',{type:'button',class:'button quiet',disabled:true,onclick:()=>activeReview?.controller.abort()},'Cancel investigation');
      section=$('section',{class:'ai-review-section','aria-label':'Stock AI review','data-testid':'ai-review-section'},$('div',{class:'ai-review-heading'},heading,$('div',{class:'ai-review-actions'},refreshButton,cancelButton)),$('label',{},'Prompt',promptBox),responseToolbar,responseBox,statusLine,progressLine,resultNote,diagnosticsDetails);slot.append(section);
    }
    const reduce=window.matchMedia?.('(prefers-reduced-motion: reduce)')?.matches;
    section.scrollIntoView?.({behavior:reduce?'auto':'smooth',block:'start'});section.querySelector?.('h2')?.focus?.({preventScroll:true});
    return section;
  }
  function updateControls(){
    const busy=Boolean(activeReview);billing.disabled=busy;model.disabled=busy||!models.length;effort.disabled=busy||!currentModel||!supportedEffortChoices(currentModel).length;connect.disabled=busy;refreshModels.disabled=busy;saveKey.disabled=busy;allowanceCheck.disabled=busy;openSaved.disabled=busy;
    action.disabled=!isCurrent||busy;
    activeLine.hidden=!busy;cancelActive.hidden=!busy;if(busy)activeLine.textContent=`Investigation running for ${activeReview.company}. ${reviewProgressText(activeReview,now().getTime())}. It continues if you open another stock.`;
    if(refreshButton)refreshButton.disabled=busy||!isCurrent;
    if(cancelButton)cancelButton.disabled=!busy;
    if(busy&&progressLine&&!disposed)progressLine.textContent=reviewProgressText(activeReview,now().getTime())+'. Connection updates show local liveness, not a completion percentage.';
  }
  async function loadConnection(){
    const version=++loadVersion;currentModel=null;model.replaceChildren($('option',{value:''},'Choose a model…'));model.value='';models=[];loadEffortChoices();updateControls();
    try{
      const fresh=await json('/api/ai/status');if(disposed||version!==loadVersion)return;status=fresh;
      const connection=status.connections?.[route]??{};profileId=connection.profileId??null;
      connect.hidden=route!=='chatgpt_allowance'||connection.connected===true;apiSetup.hidden=route!=='api';allowancePolicy.hidden=route!=='chatgpt_allowance'||!connection.connected;allowanceCheck.checked=connection.allowanceOnlyConfirmed===true;
      connectionLine.textContent=!isCurrent?'New investigations are available only for the current IST week.':connection.connected?`${connection.label||'OpenAI'} connected · ${BILLING_LABELS[route]}`:route==='chatgpt_allowance'?'Connect ChatGPT to use your weekly allowance.':'Configure an API key to use API credits & billing.';
      // Last-good catalogues can still support reading a browser-cached report.
      const catalogue=await json('/api/ai/models?billingRoute='+encodeURIComponent(route));if(disposed||version!==loadVersion)return;
      models=Array.isArray(catalogue.models)?catalogue.models:[];profileId=catalogue.profileId??profileId;
      for(const m of models){const enabled=m.canResearch===true&&m.isCurrent!==false;model.append($('option',{value:String(m.id),disabled:!enabled},`${m.displayName||m.modelId}${enabled?'':' — '+(m.disabledReason||'Not available for research')}`));}
      let remembered;try{remembered=window.localStorage.getItem(MODEL_PREFERENCE_PREFIX+route+':'+profileId);}catch{}
      currentModel=models.find(m=>m.modelId===remembered&&m.canResearch===true&&m.isCurrent!==false)??null;
      if(currentModel)model.value=String(currentModel.id);
      loadEffortChoices();
      if(catalogue.stale&&models.length)connectionLine.textContent+=' · Refresh the model catalogue before a new review';
      if(connection.connected&&!models.length)connectionLine.textContent+=' · Refresh models to discover available models';
      updateControls();
    }catch(e){if(disposed||version!==loadVersion)return;connectionLine.textContent=e.message;updateControls();}
  }
  async function connectChatGpt(){
    try{const {authorizationUrl}=await post('/api/ai/connect',{billingRoute:'chatgpt_allowance'});const u=new URL(authorizationUrl);if(u.protocol!=='https:'||u.hostname!=='auth.openai.com')throw new Error('The sign-in URL is not an approved OpenAI destination.');const popup=window.open?.(u.href,'_blank','noopener,noreferrer');connectionLine.replaceChildren(document.createTextNode('Complete sign-in and consent in the OpenAI page, then refresh models. '),$('a',{href:u.href,target:'_blank',rel:'noopener noreferrer'},popup?'Open sign-in again':'Open sign-in'));}catch(e){connectionLine.textContent=e.message;}
  }
  function provenance(report,fromCache,notCached=false){const name=report.actualModelId||report.requestedModelId||currentModel?.modelId||'Not reported';return `${fromCache?'Served from browser cache':'Generated now'} · Original model: ${name} · Original billing route: ${BILLING_LABELS[report.billingRoute]??report.billingRoute??'Not reported'} · Thinking: ${report.effort||'Thorough'} · Generated: ${report.completedAt||'Not reported'}${notCached?' · Not cached':''}`;}
  async function run(force){
    showSection();if(!isCurrent){statusLine.textContent='This saved snapshot is not from the current IST week. No request was sent.';return;}
    if(activeReview){statusLine.textContent=`An investigation for ${activeReview.company} is already running. Cancel it or wait before starting another.`;return;}
    if(!currentModel){statusLine.textContent='Choose an eligible research model first. Your choice is remembered for this account and billing route.';return;}
    const selected={...currentModel},selectedRoute=route,selectedProfile=profileId,selectedEffort=effort.value;
    if(!supportedEffortChoices(selected).some(item=>item.code===selectedEffort)){statusLine.textContent='Choose a supported reasoning effort first.';return;}
    let key=null,preview,cacheWarning=false,completed=false,report=null;
    const controller=new AbortController(),running={controller,company:row.name||row.symbol,modelName:selected.displayName||selected.modelId,effort:selectedEffort,startedAtMs:now().getTime(),lastProviderAtMs:null,lastStreamAtMs:null};activeReview=running;notifyActivity();
    const progressTimer=setIntervalImpl(()=>{if(activeReview===running)notifyActivity();},1000);progressTimer?.unref?.();
    responseBox.replaceChildren();displayedReport=null;lastPaintAt=0;resultNote.textContent='';latestDiagnostics=null;diagnosticsDetails.hidden=true;diagnosticsBox.textContent='';statusLine.textContent='Preparing the stock question…';
    const request={queryId:weekly.query_id??weekly.id,instrumentId:row.instrument_id,modelRowId:selected.id,billingRoute:selectedRoute,effort:selectedEffort};
    try{
      preview=await post('/api/ai/review-preview',request,{signal:controller.signal});if(disposed&&controller.signal.aborted)return;
      promptBox.value=preview.prompt??'';
      if(preview.cacheContext?.effort!==selectedEffort)throw new Error('The preview reasoning effort changed. Choose the effort and preview again.');notifyActivity();
      if(typeof preview.prompt!=='string'||!preview.cacheContext)throw new Error('The preview did not provide a canonical prompt.');
      if(preview.cacheContext.billingRoute!==selectedRoute||String(preview.cacheContext.modelId)!==String(selected.modelId)||preview.cacheContext.profileId!==selectedProfile)throw new Error('The preview identity changed. Refresh models before sending a request.');
      try{key=await reviewCacheKey(preview.prompt,preview.cacheContext,cryptoImpl);if(!force){const saved=await cache.get(key);if(saved?.version===1&&saved.prompt===preview.prompt&&cacheIdentity(saved.prompt,saved.context)===cacheIdentity(preview.prompt,preview.cacheContext)&&saved.report?.text){report=completedCacheRecord(saved.report,saved.prompt,saved.context).report;completed=true;if(!disposed){displayedReport=report;paintReport();responseBox.scrollTop=0;statusLine.textContent='Completed — no inference request was made.';resultNote.textContent=provenance(report,true);}return;}}}catch{cacheWarning=true;}
      if(preview.eligible===false)throw new Error(preview.disabledReason||'This connection cannot run the investigation.');
      const connection=status.connections?.[selectedRoute]??{};
      if(!connection.connected)throw new Error(selectedRoute==='chatgpt_allowance'?'Connect ChatGPT before running a new review.':'Configure API credentials before running a new review.');
      if(selectedRoute==='chatgpt_allowance'&&!connection.allowanceOnlyConfirmed)throw new Error('Confirm that extra-credit spending is disabled in ChatGPT settings before using weekly allowance.');
      statusLine.textContent='Starting detailed research…';const token=await csrf();
      const response=await fetchImpl('/api/ai/reviews',{method:'POST',headers:{'Content-Type':'application/json','X-DreamAlpha-Csrf':token},body:JSON.stringify({...request,requestFingerprint:preview.requestFingerprint}),signal:controller.signal,cache:'no-store'});
      if(!response.ok){let body;try{body=await response.json();}catch{}throw responseError(body,'The research request was rejected. No automatic billing fallback was attempted.');}
      let streamed='';
      await consumeReviewStream(response,event=>{
        running.lastStreamAtMs=now().getTime();
        if(event.type==='diagnostics'){const previous=running.diagnostics?.totalEvents??0;showDiagnostics(event.diagnostics);running.diagnostics=latestDiagnostics;if((latestDiagnostics?.totalEvents??0)>previous)running.lastProviderAtMs=running.lastStreamAtMs;}
        if(event.providerEventType||event.type==='delta'||event.type==='completed')running.lastProviderAtMs=running.lastStreamAtMs;
        notifyActivity();
        if(event.type==='status'&&!disposed)statusLine.textContent=String(event.message??'Researching…');
        if(event.type==='delta'){streamed+=String(event.text??'');displayedReport={text:streamed,citations:[]};if(!disposed&&(!lastPaintAt||now().getTime()-lastPaintAt>=120)){const following=responseBox.scrollHeight-responseBox.scrollTop-responseBox.clientHeight<60;paintReport();lastPaintAt=now().getTime();if(following)responseBox.scrollTop=responseBox.scrollHeight;}}
        if(event.type==='completed'){report=event.report;completed=true;}
      });
      if(!completed||!report?.text)throw new Error('The investigation did not return a completed report.');
      if(report.billingRoute!==selectedRoute||report.profileId!==selectedProfile||report.requestedModelId!==selected.modelId||report.effort!==preview.cacheContext.effort)throw new Error('The completed report identity does not match the requested billing route, model and effort.');
      const saved=completedCacheRecord(report,preview.prompt,preview.cacheContext);let stored=false;
      if(key)try{await cache.put(key,saved);stored=true;}catch{cacheWarning=true;}
      if(!disposed){displayedReport=report;paintReport();responseBox.scrollTop=0;statusLine.textContent='Investigation completed.';resultNote.textContent=provenance(report,false,!stored||cacheWarning);}
    }catch(e){showDiagnostics(e.diagnostics);if(!disposed){paintReport();statusLine.textContent=controller.signal.aborted?'Investigation cancelled. Partial responses are not cached.':`${e.message} This request will not be retried automatically.`;resultNote.textContent='Incomplete — not cached. Any usage already consumed cannot be undone.';}}
    finally{clearIntervalImpl(progressTimer);controller.abort();if(activeReview===running)activeReview=null;notifyActivity();}
  }
  // Configuration discovery does not send a research prompt.
  if(fetchImpl)void loadConnection();else{connectionLine.textContent='The AI backend is unavailable.';model.append($('option',{value:''},'Connect an AI account'));}
  return {controls,action,slot,dispose(){disposed=true;activityListeners.delete(updateControls);window.removeEventListener?.('focus',onFocus);}};
}
