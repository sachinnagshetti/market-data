import test from 'node:test';
import assert from 'node:assert/strict';
import http from 'node:http';
import {spawn} from 'node:child_process';
import {once} from 'node:events';
import {fileURLToPath} from 'node:url';
import path from 'node:path';

test('launcher refuses restart while a review is active before building or touching any process',{skip:process.platform!=='win32'},async t=>{
  const root=fileURLToPath(new URL('../',import.meta.url)),requests=[];
  const server=http.createServer((req,res)=>{requests.push(req.url);res.setHeader('Content-Type','application/json');
    res.end(JSON.stringify(req.url==='/health.json'?{service:'DreamAlpha.GreenWeeks.Local',root:path.join(root,'Data/Queries'),aiReviews:1}:{reviewInProgress:true}));});
  server.listen(0,'127.0.0.1');await once(server,'listening');t.after(()=>new Promise(resolve=>{server.closeAllConnections();server.close(resolve);}));
  const child=spawn('powershell.exe',['-NoLogo','-NoProfile','-File',path.join(root,'scripts/Start-GreenWeeksDashboard.ps1'),'-Port',String(server.address().port),'-Restart','-NoBrowser'],{windowsHide:true,stdio:['ignore','pipe','pipe'],signal:AbortSignal.timeout(15000)});
  let output='';child.stdout.on('data',data=>output+=data);child.stderr.on('data',data=>output+=data);
  const [code]=await once(child,'exit');assert.notEqual(code,0);assert.match(output,/An AI review is in progress/);assert.deepEqual(requests,['/health.json','/api/ai/status']);
});
