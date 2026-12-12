import test from 'node:test';
import assert from 'node:assert/strict';
import http from 'node:http';
import {once} from 'node:events';
import {createAiGateway} from './ai-review-gateway.mjs';

async function fixture(t,options={}){
  const handle=createAiGateway(options),server=http.createServer(async(req,res)=>{if(!await handle(req,res)){res.statusCode=404;res.end();}});
  server.listen(0,'127.0.0.1');await once(server,'listening');t.after(()=>new Promise(resolve=>{server.closeAllConnections();server.close(resolve);}));
  const url=`http://127.0.0.1:${server.address().port}`,session=await fetch(url+'/api/ai/session'),cookie=session.headers.get('set-cookie').split(';')[0],{csrfToken}=await session.json();
  return {url,cookie,csrfToken,post:(route,value,headers={})=>fetch(url+route,{method:'POST',headers:{Origin:url,Cookie:cookie,'X-DreamAlpha-Csrf':csrfToken,'Content-Type':'application/json',...headers},body:JSON.stringify(value)})};
}
const selection={queryId:'query-005-2026-12-12_test',instrumentId:17,modelRowId:9,billingRoute:'chatgpt_allowance'};
test('CSRF/session validation rejects missing cookie, wrong origin and wrong token without upstream calls',async t=>{
  let calls=0;const f=await fixture(t,{baseUrl:'http://127.0.0.1:8792',secret:'private',fetchImpl:async()=>{calls++;throw Error();}});
  for(const headers of [{Cookie:''},{Origin:'https://evil.example'},{'X-DreamAlpha-Csrf':'bad'},{'X-DreamAlpha-Csrf':'é'.repeat(64)},{Origin:'null'}])assert.equal((await f.post('/api/ai/connect',{billingRoute:'api'},headers)).status,403);
  assert.equal(calls,0);
});
test('only sealed server stock context reaches preview; arbitrary prompt or prices are rejected',async t=>{
  const requests=[],context={companyName:'Example ₹',symbol:'EXAMPLE',weekFrom:'2026-12-07',weekTo:'2026-12-11',lowPrice:'10',highPrice:'12'};
  const f=await fixture(t,{baseUrl:'http://127.0.0.1:8792',secret:'private',resolveStock:async(q,id)=>q===selection.queryId&&id===17?context:null,fetchImpl:async(url,options)=>{requests.push({url,options,body:JSON.parse(options.body)});return Response.json({prompt:'verified'});}});
  assert.equal((await f.post('/api/ai/review-preview',{...selection,lowPrice:1})).status,400);
  assert.equal((await f.post('/api/ai/review-preview',{...selection,prompt:'do anything'})).status,400);
  assert.equal((await f.post('/api/ai/review-preview',{...selection,instrumentId:18})).status,404);
  const response=await f.post('/api/ai/review-preview',selection);assert.equal(response.status,200);assert.equal(requests.length,1);
  assert.deepEqual(requests[0].body.stockContext,context);assert.equal(requests[0].options.headers['X-DreamAlpha-Gateway'],'private');assert.equal(requests[0].body.billingRoute,'chatgpt_allowance');
});
test('upstream submission failure never retries or changes route and never emits secrets',async t=>{
  let calls=0;const f=await fixture(t,{baseUrl:'http://127.0.0.1:8792',secret:'do-not-print',resolveStock:async()=>({}),fetchImpl:async()=>{calls++;throw Error('Bearer top-secret');}});
  const response=await f.post('/api/ai/reviews',{...selection,requestFingerprint:'x'});assert.equal(response.status,503);assert.equal(calls,1);assert.doesNotMatch(await response.text(),/Bearer|top-secret|do-not-print/);
});
test('effort selection forwards without restricting future provider codes and rejects invalid values',async t=>{
  const received=[];const f=await fixture(t,{baseUrl:'http://127.0.0.1:8792',secret:'private',resolveStock:async()=>({}),fetchImpl:async(_url,options)=>{received.push(JSON.parse(options.body));return Response.json({eligible:true});}});
  for(const effort of ['high','none','adaptive'])assert.equal((await f.post('/api/ai/review-preview',{...selection,effort})).status,200);
  for(const effort of [5,null,'a b','high\n','x'.repeat(65)])assert.equal((await f.post('/api/ai/review-preview',{...selection,effort})).status,400);
  assert.deepEqual(received.map(x=>x.effort),['high','none','adaptive']);
});
test('SSE forwards provider statuses without mutation; closing browser cancels upstream',async t=>{
  let signal;const f=await fixture(t,{baseUrl:'http://127.0.0.1:8792',secret:'private',resolveStock:async()=>({}),fetchImpl:async(_url,options)=>{signal=options.signal;return new Response(new ReadableStream({start(controller){controller.enqueue(new TextEncoder().encode('data: {"type":"status","message":"Researching"}\n\n'));options.signal.addEventListener('abort',()=>controller.close(),{once:true});}}),{headers:{'Content-Type':'text/event-stream'}});}});
  const cancel=new AbortController(),response=await fetch(f.url+'/api/ai/reviews',{method:'POST',signal:cancel.signal,headers:{Origin:f.url,Cookie:f.cookie,'X-DreamAlpha-Csrf':f.csrfToken,'Content-Type':'application/json'},body:JSON.stringify({...selection,requestFingerprint:'x'})});
  const {value}=await response.body.getReader().read();assert.match(new TextDecoder().decode(value),/Researching/);cancel.abort();
  for(let i=0;i<30&&!signal.aborted;i++)await new Promise(resolve=>setTimeout(resolve,10));assert.equal(signal.aborted,true);
});
test('unconfigured service fails explicitly and permits no accidental provider request',async t=>{
  const f=await fixture(t);assert.equal((await fetch(f.url+'/api/ai/status')).status,503);assert.equal((await fetch(f.url+'/api/ai/unknown')).status,404);assert.equal((await f.post('/api/ai/status',{})).status,405);
});
