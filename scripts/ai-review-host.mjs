import {spawn} from 'node:child_process';
import {randomBytes} from 'node:crypto';
import {access} from 'node:fs/promises';
import net from 'node:net';
import path from 'node:path';

async function occupied(port){return new Promise(resolve=>{const socket=net.createConnection({host:'127.0.0.1',port});const done=value=>{socket.destroy();resolve(value);};socket.once('connect',()=>done(true));socket.once('error',()=>done(false));socket.setTimeout(800,()=>done(true));});}

// Only the dashboard CLI starts a host. Exported test servers remain side-effect free.
export async function startManagedAiHost({root,dashboardPort,env=process.env,spawnImpl=spawn,port=8792}={}){
  const dll=env.DREAMALPHA_AI_HOST_DLL;
  const unavailable=message=>{process.stderr.write(`AI reviews unavailable: ${message}\n`);return {gateway:{},stop(){}};};
  if(!dll)return unavailable('use scripts/Start-MarketDataDashboard.ps1 to build and start the AI host.');
  try{await access(dll);}catch{return unavailable('the configured host has not been built.');}
  if(await occupied(port))return unavailable('its loopback port is already occupied; no existing process was stopped.');
  const secret=randomBytes(32).toString('base64url');
  const executable=env.DREAMALPHA_DOTNET_EXE||'dotnet';
  const child=spawnImpl(executable,[path.resolve(dll)],{cwd:path.resolve(root),windowsHide:true,stdio:['ignore','pipe','pipe'],env:{...env,
    ASPNETCORE_URLS:`http://127.0.0.1:${port}`,DREAMALPHA_AI_ROOT:path.resolve(root),DREAMALPHA_AI_HOST_SECRET:secret,
    DREAMALPHA_AI_PARENT_PID:String(process.pid),DREAMALPHA_AI_PARENT_START_MS:String(Math.round(Date.now()-process.uptime()*1000)),
    DREAMALPHA_AI_DASHBOARD_ORIGIN:`http://127.0.0.1:${dashboardPort}`}});
  let stopped=false,failed=false;child.once('error',()=>{failed=true;});
  child.once('exit',()=>{failed=true;});
  // ASP.NET logs are intentionally discarded: callback query strings and provider data must not reach dashboard logs.
  child.stdout?.resume();child.stderr?.resume();
  const stop=()=>{if(!stopped){stopped=true;if(child.exitCode===null)child.kill();}};
  for(let i=0;i<80&&!failed;i++){
    try{const reply=await fetch(`http://127.0.0.1:${port}/health.json`,{headers:{'X-DreamAlpha-Gateway':secret},signal:AbortSignal.timeout(400)});
      if(reply.ok&&(await reply.json()).service==='DreamAlpha.AiHost')return {gateway:{baseUrl:`http://127.0.0.1:${port}`,secret},stop};
    }catch{}
    await new Promise(resolve=>setTimeout(resolve,125));
  }
  stop();return unavailable('the private AI host did not become ready. Saved research remains available.');
}
