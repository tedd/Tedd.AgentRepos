// Controls the page of a running app through the browser debugging port. Needs Node 22 or later, no packages.
// Usage: node cdp.mjs <port> < steps.json
// Steps: {wait}, {sleep}, {media:"light"|"dark"}, {hover}, {click}, {type}, {key}, {size:[width,height]}, {eval}, {shot:"file.png"}
const port = process.argv[2];
let src=''; for await (const c of process.stdin) src+=c;
const steps = JSON.parse(src);
import { writeFileSync } from 'node:fs';
const sleep = ms => new Promise(r=>setTimeout(r,ms));
let target;
for (let i=0;i<100 && !target;i++){ try { target=(await (await fetch(`http://127.0.0.1:${port}/json`)).json()).find(t=>t.type==='page'); } catch{} if(!target) await sleep(100); }
if(!target) { console.log(JSON.stringify({error:'no page target'})); process.exit(1); }
const ws = new WebSocket(target.webSocketDebuggerUrl);
await new Promise((ok,no)=>{ ws.onopen=ok; ws.onerror=e=>no(new Error('ws '+(e.message||'error'))); });
let id=0; const pend=new Map();
ws.onmessage=m=>{ const d=JSON.parse(m.data); if(d.id){ const p=pend.get(d.id); pend.delete(d.id); d.error?p.no(new Error(JSON.stringify(d.error))):p.ok(d.result);} };
const send=(method,params={})=>new Promise((ok,no)=>{ pend.set(++id,{ok,no}); ws.send(JSON.stringify({id,method,params})); });
const ev=async e=>{ const r=await send('Runtime.evaluate',{expression:e,awaitPromise:true,returnByValue:true}); if(r.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description||r.exceptionDetails.text); return r.result.value; };
const center=s=>ev(`(()=>{const e=document.querySelector(${JSON.stringify(s)});if(!e)return null;const r=e.getBoundingClientRect();return {x:r.x+r.width/2,y:r.y+r.height/2}})()`);
const wait=async(s,t=10000)=>{ const end=Date.now()+t; while(Date.now()<end){ if(await ev(`!!document.querySelector(${JSON.stringify(s)})`)) return true; await sleep(50);} throw new Error('timeout '+s); };
const out=[{url:target.url}];
for (const s of steps) { try {
  if (s.wait) out.push({wait:await wait(s.wait)});
  if (s.sleep) await sleep(s.sleep);
  if (s.media) await send('Emulation.setEmulatedMedia',{features:[{name:'prefers-color-scheme',value:s.media}]});
  if (s.hover||s.click) { const p=await center(s.hover||s.click); if(!p) throw new Error('missing '+(s.hover||s.click)); await send('Input.dispatchMouseEvent',{type:'mouseMoved',...p}); if(s.click){ await send('Input.dispatchMouseEvent',{type:'mousePressed',...p,button:'left',clickCount:1}); await send('Input.dispatchMouseEvent',{type:'mouseReleased',...p,button:'left',clickCount:1}); } }
  if (s.size) await send('Emulation.setDeviceMetricsOverride',{width:s.size[0],height:s.size[1],deviceScaleFactor:0,mobile:false});
  if (s.type !== undefined) await send('Input.insertText',{text:s.type});
  if (s.key) for (const type of ['keyDown','keyUp']) await send('Input.dispatchKeyEvent',{type,key:s.key,code:s.key,windowsVirtualKeyCode:{Enter:13,Escape:27,Tab:9,ArrowDown:40,ArrowUp:38,ArrowLeft:37,ArrowRight:39}[s.key]??0});
  if (s.eval) out.push({eval:await ev(s.eval)});
  if (s.shot) { const r=await send('Page.captureScreenshot',{format:'png'}); writeFileSync(s.shot,Buffer.from(r.data,'base64')); out.push({shot:s.shot}); }
} catch(e){ out.push({error:String(e.message||e),step:s}); } }
console.log(JSON.stringify(out,null,1)); ws.close();