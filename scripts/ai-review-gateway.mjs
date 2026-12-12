import {randomBytes, createHmac, timingSafeEqual} from 'node:crypto';

const METHODS = new Map([
  ['/api/ai/status','GET'], ['/api/ai/models','GET'],
  ['/api/ai/connect','POST'], ['/api/ai/api-credentials','POST'],
  ['/api/ai/allowance-policy','POST'], ['/api/ai/models/refresh','POST'],
  ['/api/ai/review-preview','POST'], ['/api/ai/reviews','POST'],
]);
const COOKIE='dreamalpha_ai_session';
const validRoute=value=>value==='chatgpt_allowance'||value==='api';
const same=(a,b)=>typeof a==='string'&&typeof b==='string'&&/^[a-f0-9]{64}$/.test(a)&&a.length===b.length&&timingSafeEqual(Buffer.from(a),Buffer.from(b));
function json(res,status,value){res.statusCode=status;res.setHeader('Content-Type','application/json; charset=utf-8');res.end(JSON.stringify(value));}
async function body(req){
  if(!/^application\/json(?:;|$)/i.test(req.headers['content-type']??''))throw Object.assign(Error(),{status:415,code:'json_required'});
  let size=0;const parts=[];for await(const part of req){size+=part.length;if(size>16384)throw Object.assign(Error(),{status:413,code:'request_too_large'});parts.push(part);}
  let value;try{value=JSON.parse(Buffer.concat(parts).toString('utf8'));}catch{throw Object.assign(Error(),{status:400,code:'invalid_json'});}
  if(!value||typeof value!=='object'||Array.isArray(value))throw Object.assign(Error(),{status:400,code:'invalid_json'});
  return value;
}
export function createAiGateway({baseUrl,secret,resolveStock,fetchImpl=fetch}={}){
  if(baseUrl){const url=new URL(baseUrl);if(url.protocol!=='http:'||url.hostname!=='127.0.0.1'||url.username||url.password||url.pathname!=='/')throw Error('AI service must use an uncredentialled loopback HTTP origin');}
  const sessionKey=randomBytes(32);
  const session=req=>String(req.headers.cookie??'').split(';').map(x=>x.trim()).find(x=>x.startsWith(COOKIE+'='))?.slice(COOKIE.length+1);
  const csrf=id=>createHmac('sha256',sessionKey).update(id).digest('hex');
  return async function handle(req,res){
    const url=new URL(req.url,'http://'+req.headers.host),route=url.pathname;
    if(!route.startsWith('/api/ai/'))return false;
    res.setHeader('Cache-Control','no-store');
    if(route==='/api/ai/session'&&req.method==='GET'){
      const old=session(req),id=/^[A-Za-z0-9_-]{43}$/.test(old??'')?old:randomBytes(32).toString('base64url');
      res.setHeader('Set-Cookie',`${COOKIE}=${id}; Path=/api/ai; HttpOnly; SameSite=Strict`);
      json(res,200,{csrfToken:csrf(id)});return true;
    }
    if(!METHODS.has(route)){json(res,404,{error:'ai_route_not_found'});return true;}
    if(METHODS.get(route)!==req.method){res.setHeader('Allow',METHODS.get(route));json(res,405,{error:'method_not_allowed'});return true;}
    let value;
    try{
      if(req.method==='POST'){
        let origin;try{origin=new URL(req.headers.origin);}catch{}
        const id=session(req);
        if(!origin||origin.protocol!=='http:'||origin.host!==req.headers.host||!['127.0.0.1','localhost'].includes(origin.hostname)||!id||!same(req.headers['x-dreamalpha-csrf'],csrf(id))){json(res,403,{error:'ai_origin_or_csrf_rejected'});return true;}
        value=await body(req);
        if(route==='/api/ai/review-preview'||route==='/api/ai/reviews'){
          if(!validRoute(value.billingRoute)||!Number.isSafeInteger(value.instrumentId)||value.instrumentId<=0||!Number.isSafeInteger(value.modelRowId)||value.modelRowId<=0||typeof value.queryId!=='string')throw Object.assign(Error(),{status:400,code:'invalid_review_request'});
          if(Object.keys(value).some(k=>!['queryId','instrumentId','modelRowId','billingRoute','effort','requestFingerprint'].includes(k)))throw Object.assign(Error(),{status:400,code:'unapproved_review_context'});
          if(value.effort!==undefined&&(typeof value.effort!=='string'||!/^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$/.test(value.effort)))throw Object.assign(Error(),{status:400,code:'invalid_effort'});
          const stockContext=await resolveStock(value.queryId,value.instrumentId);
          if(!stockContext)throw Object.assign(Error(),{status:404,code:'saved_stock_not_found'});
          value={...value,stockContext};
        }
      }
      if(!baseUrl||!secret){json(res,503,{error:'ai_backend_unavailable',message:'Start the dashboard with its AI host to connect ChatGPT.'});return true;}
      const controller=new AbortController(),timer=setTimeout(()=>controller.abort(),31*60*1000);
      const abort=()=>{if(!res.writableEnded)controller.abort();};res.once('close',abort);req.once('aborted',abort);
      try{
        const upstream=new URL(route+url.search,baseUrl);
        const reply=await fetchImpl(upstream,{method:req.method,headers:{'X-DreamAlpha-Gateway':secret,...(value?{'Content-Type':'application/json'}:{})},...(value?{body:JSON.stringify(value)}:{}),signal:controller.signal,redirect:'error'});
        res.statusCode=reply.status;
        const type=reply.headers.get('content-type')??'application/json';
        res.setHeader('Content-Type',type.startsWith('text/event-stream')?'text/event-stream; charset=utf-8':'application/json; charset=utf-8');
        if(type.startsWith('text/event-stream')){res.setHeader('X-Accel-Buffering','no');res.flushHeaders();}
        if(reply.body)for await(const chunk of reply.body){if(controller.signal.aborted)break;if(!res.write(chunk))await new Promise(resolve=>{res.once('drain',resolve);res.once('close',resolve);});}
        res.end();
      }finally{clearTimeout(timer);res.off('close',abort);req.off('aborted',abort);}
    }catch(error){
      if(!res.headersSent)json(res,error.status??503,{error:error.code??'ai_service_interrupted',message:'The AI request could not complete. It was not automatically resubmitted.'});
      else res.end();
    }
    return true;
  };
}
