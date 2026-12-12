import test from 'node:test';
import assert from 'node:assert/strict';
import {renderReport,safeReportUrl} from './report-markdown.mjs';

class Node {
  constructor(tag){this.tagName=tag;this.children=[];this.attributes={};}
  append(...children){this.children.push(...children);}
  replaceChildren(...children){this.children=[...children];}
  setAttribute(key,value){this.attributes[key]=String(value);}
  set textContent(value){this.children=[String(value)];}
  get textContent(){return this.children.map(child=>typeof child==='object'?child.textContent:String(child)).join('');}
  set innerHTML(_value){throw new Error('Provider HTML must never be interpreted.');}
}
const document={createElement:tag=>new Node(tag),createTextNode:text=>{const node=new Node('#text');node.textContent=text;return node;}};
const descendants=node=>[node,...node.children.filter(x=>x&&typeof x==='object').flatMap(descendants)];
function view(text,citations=[]){const container=new Node('div'),report={text,citations};const original=structuredClone(report);renderReport(document,container,report);assert.deepEqual(report,original,'rendering must not mutate saved provider content');return {container,all:descendants(container),byTag:tag=>descendants(container).filter(node=>node.tagName===tag)};}

test('semantic report renders headings, paragraphs, bold, italics and inline code',()=>{
  const f=view('# Weekly investigation\n\n## Executive explanation\nA **material** move with *limited evidence*, ***combined emphasis*** and `NSE:TEST`.\n\nAnother paragraph.');
  assert.deepEqual(f.byTag('h1').map(n=>n.textContent),['Weekly investigation']);
  assert.deepEqual(f.byTag('h2').map(n=>n.textContent),['Executive explanation']);
  assert.equal(f.byTag('p').length,2);assert.equal(f.byTag('strong')[0].textContent,'material');assert.equal(f.byTag('em')[0].textContent,'limited evidence');
  assert.equal(f.byTag('strong')[1].textContent,'combined emphasis');assert.equal(f.byTag('code')[0].textContent,'NSE:TEST');
  assert.doesNotMatch(f.container.textContent,/# |\*\*|`/);
});

test('ordered, unordered and nested lists preserve all item text and start numbers',()=>{
  const f=view('3. First finding\n4. Second **finding**\n   - Nested source\n   - Next source\n\n- Another catalyst\n- Counter-evidence\n\nFinal paragraph.');
  assert.equal(f.byTag('ol')[0].attributes.start,'3');assert.equal(f.byTag('ul').length,2);assert.equal(f.byTag('li').length,6);
  for(const value of ['First finding','Second finding','Nested source','Next source','Another catalyst','Counter-evidence','Final paragraph.'])assert.match(f.container.textContent,new RegExp(value));
});

test('GFM tables scroll accessibly and render aligned headers and inline content',()=>{
  const f=view('| Date | Evidence | Effect |\n| :--- | --- | ---: |\n| 7 Dec | **Contract** | +5% |\n| 8 Dec | [Filing](https://exchange.test/filing) | Mixed |');
  assert.equal(f.byTag('table').length,1);assert.equal(f.byTag('th').length,3);assert.equal(f.byTag('td').length,6);
  const scroll=f.all.find(node=>node.attributes.class==='ai-table-scroll');assert.equal(scroll.attributes.tabindex,'0');assert.equal(scroll.attributes.role,'region');
  assert.equal(f.byTag('th')[2].attributes.class,'align-right');assert.equal(f.byTag('strong')[0].textContent,'Contract');assert.equal(f.byTag('a')[0].attributes.href,'https://exchange.test/filing');
});

test('table splitting respects escaped pipes, code pipes, uneven rows and Unicode',()=>{
  const f=view('| Fact | Value |\n| --- | --- |\n| A\\|B | `x|y` |\n| ₹ café 😀 | 值 | Extra original cell |');
  assert.equal(f.byTag('th').length,3);assert.equal(f.byTag('td').length,6);
  assert.deepEqual(f.byTag('td').map(n=>n.textContent),['A|B','x|y','','₹ café 😀','值','Extra original cell']);
});

test('quotes, rules and fenced code are readable without interpreting code HTML',()=>{
  const f=view('> **Evidence caveat**\n> Not all price movement has an identifiable cause.\n\n---\n\n```html\n<img src=x onerror=alert(1)>\n**literal code**\n```');
  assert.equal(f.byTag('blockquote').length,1);assert.equal(f.byTag('hr').length,1);assert.equal(f.byTag('pre').length,1);
  assert.equal(f.byTag('code')[0].attributes.class,'language-html');assert.equal(f.byTag('code')[0].textContent,'<img src=x onerror=alert(1)>\n**literal code**');
  assert.equal(f.byTag('img').length,0);assert.equal(f.byTag('script').length,0);
});

test('untrusted HTML, unsafe Markdown links and images are inert visible text',()=>{
  const f=view('<script>alert(1)</script> <img src=x onerror=alert(1)>\n\n[unsafe](javascript:alert(1)) [data](data:text/html,bad) [private](https://user:pass@host/) ![image](https://tracking.test/image.png)');
  assert.equal(f.byTag('script').length,0);assert.equal(f.byTag('img').length,0);assert.equal(f.byTag('a').length,0);
  assert.match(f.container.textContent,/<script>alert\(1\)<\/script>/);assert.match(f.container.textContent,/https:\/\/tracking.test\/image.png/);
});

test('safe links, escaped destinations and angle autolinks use secure new-window attributes',()=>{
  const f=view('[**Exchange filing**](https://exchange.test/report\\(1\\).pdf "Official") and <https://company.test/release>.');
  assert.equal(f.byTag('a').length,2);assert.equal(f.byTag('strong')[0].textContent,'Exchange filing');
  assert.equal(f.byTag('a')[0].attributes.href,'https://exchange.test/report(1).pdf');
  for(const anchor of f.byTag('a')){assert.equal(anchor.attributes.target,'_blank');assert.equal(anchor.attributes.rel,'noopener noreferrer');}
  for(const value of ['javascript:x','data:text/html,a','file:///C:/a','https://user:secret@host/','relative/file','//example.com/a'])assert.equal(safeReportUrl(value),null);
});

test('original UTF-16 citation ranges survive headings, formatting and table cells',()=>{
  const text='# ₹ 😀 Weekly\r\n\r\n**Confirmed catalyst** and counter-evidence.\r\n\r\n| Fact | Source |\r\n| --- | --- |\r\n| Contract | Official filing |';
  const start=text.indexOf('Confirmed'),end=start+'Confirmed catalyst'.length,cell=text.indexOf('Official filing');
  const f=view(text,[{url:'https://exchange.test/a',title:'Exchange',startIndex:start,endIndex:end},{url:'https://company.test/b',title:'Company',startIndex:cell,endIndex:cell+'Official filing'.length}]);
  const rangeLinks=f.byTag('a').filter(a=>a.textContent==='Confirmed catalyst'||a.textContent==='Official filing');
  assert.equal(rangeLinks.length,2);assert.equal(f.byTag('strong')[0].children[0].tagName,'a');assert.equal(f.byTag('td')[1].children[0].tagName,'a');
  assert.equal(f.all.filter(n=>n.attributes.class==='ai-sources').length,1);assert.equal(f.byTag('a').length,4);
});

test('cross-format citations split safely and overlapping/invalid ranges retain deduplicated sources',()=>{
  const text='A **confirmed** fact and another fact.';
  const f=view(text,[{url:'https://source.test/a',title:'Source A',startIndex:0,endIndex:20},{url:'https://source.test/b',title:'Source B',startIndex:2,endIndex:12},{url:'https://source.test/a',title:'Duplicate A',startIndex:-1,endIndex:500},{url:'javascript:alert(1)',title:'Unsafe',startIndex:0,endIndex:1}]);
  assert.match(f.container.textContent,/A confirmed fact and another fact\./);assert.equal(f.byTag('a').some(a=>descendants(a).slice(1).some(n=>n.tagName==='a')),false);
  const sources=f.all.find(n=>n.attributes.class==='ai-sources');assert.equal(descendants(sources).filter(n=>n.tagName==='li').length,2);
  assert.equal(f.byTag('a').some(a=>a.attributes.href.startsWith('javascript:')),false);
});

test('annotation links do not nest inside explicit Markdown links',()=>{
  const text='See [the **official** filing](https://exchange.test/a).';
  const f=view(text,[{url:'https://second.test/b',title:'Annotation',startIndex:0,endIndex:text.length}]);
  assert.equal(f.byTag('a').some(a=>descendants(a).slice(1).some(n=>n.tagName==='a')),false);assert.equal(f.byTag('strong')[0].textContent,'official');
  assert.match(f.container.textContent,/the official filing/);
});

test('malformed ranges cannot split surrogate pairs, and unknown syntax remains text',()=>{
  const text='😀 TEST_BSE [[unclosed **marker and `code\n\nPlain end.';
  const f=view(text,[{url:'https://source.test/a',title:'Source',startIndex:1,endIndex:2},{url:'https://source.test/b',title:'Second',startIndex:3,endIndex:9999}]);
  assert.match(f.container.textContent,/😀 TEST_BSE \[\[unclosed \*\*marker and `code/);assert.equal(f.byTag('a').length,2);
  assert.equal(f.byTag('p').length,2);
});

test('setext headings and explicit Markdown hard breaks are supported',()=>{
  const f=view('Investigation\n============\n\nFirst line  \nSecond line\\\nThird line\nsoft continuation');
  assert.equal(f.byTag('h1')[0].textContent,'Investigation');assert.equal(f.byTag('br').length,2);assert.match(f.byTag('p')[0].textContent,/Third line\nsoft continuation/);
});

test('an unclosed code fence preserves its full remaining content',()=>{
  const f=view('```text\nA <script> is literal.\nUnfinished **emphasis');assert.equal(f.byTag('pre').length,1);assert.equal(f.byTag('code')[0].textContent,'A <script> is literal.\nUnfinished **emphasis');
});

test('rendering replaces previous presentation without changing report data',()=>{
  const container=new Node('div');container.append(new Node('old'));const report={text:'## Latest\n\nComplete result.',citations:[]};renderReport(document,container,report);renderReport(document,container,report);
  assert.equal(container.children.length,1);assert.equal(descendants(container).filter(n=>n.tagName==='h2').length,1);assert.equal(report.text,'## Latest\n\nComplete result.');
});

test('a complete investigation layout keeps long narrative, two tables and numbered gaps readable',()=>{
  const text='# Example Limited: weekly investigation\r\n\r\n**Research cut-off:** Saturday, **12 December**.  \r\n**Week examined:** the current week. ([Company](https://company.test/releases))\r\n\r\n## Executive explanation\r\n\r\n**The immediate catalyst remains uncertain.**\r\n\r\n- **Existing background:** a previously disclosed development.\r\n- **Trading participation:** an observed increase.\r\n\r\n### Reconstructed path\r\n\r\n| Date | Price | Volume |\r\n|---|---:|---:|\r\n| Monday | ₹100.00 | 1,000 |\r\n| Tuesday | **₹110.00** | 2,000 |\r\n\r\n## 1. Sourced timeline\r\n\r\n| When | Development | Limitation |\r\n|---|---|---|\r\n| **Earlier month** | Original filing | Not a new catalyst. ([Filing](https://exchange.test/filing.pdf#page=2)) |\r\n\r\n## 2. Remaining gaps\r\n\r\n1. **Original exchange data**, required for validation.\r\n2. **Exact timestamps**, still unresolved.\r\n\r\n**Assessment:** no single event establishes causality.';
  const f=view(text);
  assert.equal(f.byTag('h1').length,1);assert.equal(f.byTag('h2').length,3);assert.equal(f.byTag('h3').length,1);assert.equal(f.byTag('table').length,2);
  assert.equal(f.byTag('th').length,6);assert.equal(f.byTag('td').length,9);assert.equal(f.byTag('ul').length,1);assert.equal(f.byTag('ol').length,1);
  assert.equal(f.byTag('a').length,2);assert.equal(f.byTag('br').length,1);assert.match(f.container.textContent,/no single event establishes causality\./);
});
