import test from 'node:test';
import assert from 'node:assert/strict';
import {readFile} from 'node:fs/promises';
import vm from 'node:vm';
import * as model from './model.mjs';

// The native variadic DOM method stringifies null/undefined; reproduce that
// behavior so optional component placeholders cannot silently pass this check.
class DomNode {
  constructor(tag='div',namespaceURI='http://www.w3.org/1999/xhtml'){this.tagName=tag;this.namespaceURI=namespaceURI;this.children=[];this.attributes={};this.dataset={};}
  append(...children){this.children.push(...children.map(child=>child instanceof DomNode?child:String(child)));}
  replaceChildren(...children){this.children=children.map(child=>child instanceof DomNode?child:String(child));}
  setAttribute(name,value){this.attributes[name]=String(value);}
  addEventListener(){}
  set textContent(value){this.children=[String(value)];}
  get textContent(){return this.children.map(child=>child instanceof DomNode?child.textContent:String(child)).join('');}
  set innerHTML(_value){this.children=[];}
}
function descendants(node){return [node,...node.children.filter(child=>child instanceof DomNode).flatMap(descendants)];}
async function stockView(status){
  const root=new DomNode('main'),announcer=new DomNode();
  const document={querySelector:selector=>selector==='#app'?root:announcer,createElement:tag=>new DomNode(tag),createElementNS:(namespace,tag)=>new DomNode(tag,namespace),createTextNode:text=>{const node=new DomNode('#text');node.textContent=text;return node;}};
  const createAiReview=()=>({controls:new DomNode('section'),action:new DomNode('button'),slot:new DomNode('div'),dispose(){}});
  const context=vm.createContext({...model,createAiReview,document,Node:DomNode,window:{localStorage:{getItem(){return null;},setItem(){}}},Intl,weeklyData:{week_from:'2026-12-07',week_to:'2026-12-11',latest_candle_date:'2026-12-11',stocks:[{instrument_id:1,symbol:'TEST',name:'Test Limited',exchange:'NSE',eligible:true,status,market_cap_inr_crore:120000,min_date:'2026-12-07',min_price:100,max_date:'2026-12-11',max_price:110,expected_sessions:5,missing_dates:status==='partial_history'?['2026-12-09']:[],daily:[{date:'2026-12-07',open:101,high:104,low:100,close:102},{date:'2026-12-11',open:105,high:110,low:104,close:109}]}]}});
  const source=(await readFile(new URL('./app.mjs',import.meta.url),'utf8')).replace(/^import[^\n]*\n/gm,'').replace(/\ninit\(\);\s*$/,'\n');
  vm.runInContext(source,context);
  vm.runInContext("state.weekly=normalizeWeekly(weeklyData);renderStock('1');",context);
  return root;
}
test('included stock detail renders chart and OHLC table without a literal null placeholder',async()=>{
  const root=await stockView('included');
  assert.equal(root.children.some(child=>typeof child==='string'),false,'top-level children must be actual UI nodes, not stringified placeholders');
  assert.doesNotMatch(root.textContent,/\bnull\b|\bundefined\b/);
  assert.ok(descendants(root).some(node=>node.attributes['data-testid']==='daily-prices'),'daily OHLC table remains present');
  assert.ok(descendants(root).some(node=>node.attributes.class==='price-chart'),'price chart remains present');
  assert.match(root.textContent,/Test Limited/);
});
test('partial stock detail retains its missing-date notice and surrounding detail content',async()=>{
  const root=await stockView('partial_history');
  assert.match(root.textContent,/Partial history: missing saved observations on 9 Dec 2026/);
  assert.ok(descendants(root).some(node=>node.attributes['data-testid']==='daily-prices'));
  assert.doesNotMatch(root.textContent,/\bnull\b|\bundefined\b/);
});
