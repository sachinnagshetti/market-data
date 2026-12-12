// Presentation only: the provider's original Markdown and annotation offsets stay unchanged.
// Build a restricted Markdown subset with DOM nodes; never interpret provider HTML.
export function safeReportUrl(value){
  try{const url=new URL(value);return (url.protocol==='https:'||url.protocol==='http:')&&!url.username&&!url.password?url.href:null;}catch{return null;}
}

function element(document,tag,props={}){
  const node=document.createElement(tag);
  for(const[key,value]of Object.entries(props)){if(value!=null)node.setAttribute(key,String(value));}
  return node;
}
function appendText(document,parent,text){if(text)parent.append(document.createTextNode(text));}
function link(document,url,title){return element(document,'a',{href:url,target:'_blank',rel:'noopener noreferrer',...(title?{title}: {})});}
function linesOf(text){
  const lines=[];let offset=0;
  while(offset<text.length){let end=offset;while(end<text.length&&text[end]!=='\r'&&text[end]!=='\n')end++;lines.push({text:text.slice(offset,end),offset});if(text[end]==='\r'&&text[end+1]==='\n')offset=end+2;else offset=end+1;}
  return lines;
}
function isBoundary(text,index){return index<=0||index>=text.length||!(text.charCodeAt(index-1)>=0xD800&&text.charCodeAt(index-1)<=0xDBFF&&text.charCodeAt(index)>=0xDC00&&text.charCodeAt(index)<=0xDFFF);}
function citationState(report,text){
  const sources=new Map(),ranges=[];
  for(const entry of Array.isArray(report?.citations)?report.citations:[]){
    const url=safeReportUrl(entry?.url);if(!url)continue;
    if(!sources.has(url))sources.set(url,{url,title:typeof entry.title==='string'&&entry.title.trim()?entry.title:new URL(url).hostname});
    const start=entry.startIndex,end=entry.endIndex;
    if(Number.isInteger(start)&&Number.isInteger(end)&&start>=0&&end>start&&end<=text.length&&isBoundary(text,start)&&isBoundary(text,end))ranges.push({start,end,url,title:typeof entry.title==='string'?entry.title:''});
  }
  ranges.sort((a,b)=>a.start-b.start||a.end-b.end);
  const accepted=[];let end=0;
  for(const range of ranges){if(range.start<end)continue;accepted.push(range);end=range.end;}
  return {sources:[...sources.values()],ranges:accepted};
}

function appendCitedText(state,parent,text,offset,annotations=true){
  if(!annotations){appendText(state.document,parent,text);return;}
  const end=offset+text.length;let cursor=offset;
  for(const citation of state.ranges){
    if(citation.end<=cursor)continue;if(citation.start>=end)break;
    const start=Math.max(cursor,citation.start),stop=Math.min(end,citation.end);
    appendText(state.document,parent,text.slice(cursor-offset,start-offset));
    const anchor=link(state.document,citation.url,citation.title);appendText(state.document,anchor,text.slice(start-offset,stop-offset));parent.append(anchor);cursor=stop;
  }
  appendText(state.document,parent,text.slice(cursor-offset));
}
function closingDelimiter(text,token,start){
  let next=start;
  while((next=text.indexOf(token,next))!==-1){let slashes=0;for(let i=next-1;i>=0&&text[i]==='\\';i--)slashes++;if(slashes%2===0&&next>start&&/\S/.test(text[next-1]))return next;next+=token.length;}
  return -1;
}
function linkEnd(text,start){
  let depth=0;
  for(let i=start;i<text.length;i++){
    if(text[i]==='\\'){i++;continue;}
    if(text[i]==='(')depth++;
    else if(text[i]===')'){if(depth===0)return i;depth--;}
  }
  return -1;
}
function destination(text){
  const value=text.trim();let url;
  if(value.startsWith('<')){const end=value.indexOf('>');if(end<1||value.slice(end+1).trim()&&!/^["'].*["']$/.test(value.slice(end+1).trim()))return null;url=value.slice(1,end);}
  else{const match=/^(\S+?)(?:\s+["'].*["'])?$/.exec(value);if(!match)return null;url=match[1];}
  return safeReportUrl(url.replace(/\\([()\\])/g,'$1'));
}
function inline(state,parent,text,offset,depth=0,annotations=true){
  if(depth>12){appendCitedText(state,parent,text,offset,annotations);return;}
  let cursor=0,plain=0;
  const flush=end=>{appendCitedText(state,parent,text.slice(plain,end),offset+plain,annotations);};
  while(cursor<text.length){
    const char=text[cursor];
    if(char==='\\'&&cursor+1<text.length&&/[!"#$%&'()*+,\-./:;<=>?@[\]\\^_`{|}~]/.test(text[cursor+1])){
      flush(cursor);appendCitedText(state,parent,text[cursor+1],offset+cursor+1,annotations);cursor+=2;plain=cursor;continue;
    }
    if(char==='`'){
      let length=1;while(text[cursor+length]==='`')length++;const token='`'.repeat(length),end=text.indexOf(token,cursor+length);
      if(end>=0){flush(cursor);const code=element(state.document,'code');appendCitedText(state,code,text.slice(cursor+length,end),offset+cursor+length,annotations);parent.append(code);cursor=end+length;plain=cursor;continue;}
    }
    // Images remain visible literal text and never cause network requests.
    if(char==='!'&&text[cursor+1]==='['){const close=text.indexOf('](',cursor+2);if(close>=0){const end=linkEnd(text,close+2);if(end>=0){cursor=end+1;continue;}}}
    if(char==='['){
      let close=cursor+1;while((close=text.indexOf(']',close))>=0&&text[close-1]==='\\')close++;
      if(close>=0&&text[close+1]==='('){const end=linkEnd(text,close+2),url=end>=0?destination(text.slice(close+2,end)):null;
        if(url){flush(cursor);const anchor=link(state.document,url);inline(state,anchor,text.slice(cursor+1,close),offset+cursor+1,depth+1,false);parent.append(anchor);cursor=end+1;plain=cursor;continue;}
      }
    }
    if(char==='<'){
      const end=text.indexOf('>',cursor+1),url=end>=0?safeReportUrl(text.slice(cursor+1,end)):null;
      if(url){flush(cursor);const anchor=link(state.document,url);appendText(state.document,anchor,text.slice(cursor+1,end));parent.append(anchor);cursor=end+1;plain=cursor;continue;}
    }
    let token,tag;
    if(text.startsWith('***',cursor)||text.startsWith('___',cursor)){token=text.slice(cursor,cursor+3);tag='strong-em';}
    else if(text.startsWith('**',cursor)||text.startsWith('__',cursor)){token=text.slice(cursor,cursor+2);tag='strong';}
    else if(text.startsWith('~~',cursor)){token='~~';tag='del';}
    else if(char==='*'||char==='_'){token=char;tag='em';}
    if(token&&/\S/.test(text[cursor+token.length]??'')&&!(token[0]==='_'&&/[\p{L}\p{N}]/u.test(text[cursor-1]??''))){
      const end=closingDelimiter(text,token,cursor+token.length);
      if(end>=0){flush(cursor);const node=element(state.document,tag==='strong-em'?'strong':tag),content=tag==='strong-em'?element(state.document,'em'):node;
        inline(state,content,text.slice(cursor+token.length,end),offset+cursor+token.length,depth+1,annotations);if(content!==node)node.append(content);parent.append(node);cursor=end+token.length;plain=cursor;continue;}
    }
    cursor++;
  }
  flush(text.length);
}
function marker(line){
  const match=/^([ \t]*)([-+*]|\d+[.)])([ \t]+)(.*)$/.exec(line.text);if(!match)return null;
  return {indent:match[1].replace(/\t/g,'    ').length,ordered:/\d/.test(match[2][0]),number:parseInt(match[2],10),prefix:match[1].length+match[2].length+match[3].length,text:match[4]};
}
function stripped(line,length){return {text:line.text.slice(length),offset:line.offset+length};}
function tableCells(line){
  const text=line.text;let first=0,last=text.length;while(first<last&&/\s/.test(text[first]))first++;while(last>first&&/\s/.test(text[last-1]))last--;
  if(text[first]==='|')first++;if(text[last-1]==='|'&&text[last-2]!=='\\')last--;
  const cells=[];let start=first,ticks=0;
  const push=end=>{let a=start,b=end;while(a<b&&/\s/.test(text[a]))a++;while(b>a&&/\s/.test(text[b-1]))b--;cells.push({text:text.slice(a,b),offset:line.offset+a});};
  for(let i=first;i<last;i++){
    if(text[i]==='\\'){i++;continue;}
    if(text[i]==='`'){let n=1;while(text[i+n]==='`')n++;if(ticks===0)ticks=n;else if(ticks===n)ticks=0;i+=n-1;continue;}
    if(text[i]==='|'&&ticks===0){push(i);start=i+1;}
  }
  push(last);return cells;
}
function tableDelimiter(line){const cells=tableCells(line);return line.text.includes('|')&&cells.length>0&&cells.every(cell=>/^:?-{3,}:?$/.test(cell.text))?cells:null;}
function isRule(text){return /^ {0,3}(?:(?:\*[ \t]*){3,}|(?:-[ \t]*){3,}|(?:_[ \t]*){3,})$/.test(text);}
function isStart(lines,index){
  const line=lines[index];if(!line)return false;
  return /^ {0,3}(?:#{1,6}[ \t]+|`{3,}|~{3,}|>)/.test(line.text)||isRule(line.text)||Boolean(marker(line))||Boolean(lines[index+1]&&line.text.includes('|')&&tableDelimiter(lines[index+1]));
}
function paragraph(state,parent,lines){
  const node=element(state.document,'p');
  lines.forEach((line,index)=>{const hard=/ {2,}$/.test(line.text)||/[^\\]\\$/.test(line.text),trim=hard?(line.text.endsWith('\\')?1:line.text.length-line.text.trimEnd().length):0;
    inline(state,node,line.text.slice(0,line.text.length-trim),line.offset);if(index<lines.length-1){if(hard)node.append(element(state.document,'br'));else appendText(state.document,node,'\n');}
  });parent.append(node);
}
function blocks(state,parent,lines,depth=0){
  if(depth>16){for(const line of lines)paragraph(state,parent,[line]);return;}
  let i=0;
  while(i<lines.length){
    const line=lines[i];if(!line.text.trim()){i++;continue;}
    const fence=/^ {0,3}(`{3,}|~{3,})(.*)$/.exec(line.text);
    if(fence){
      const pre=element(state.document,'pre'),code=element(state.document,'code'),language=fence[2].trim().split(/\s+/)[0];if(/^[A-Za-z0-9_+-]{1,32}$/.test(language))code.setAttribute('class','language-'+language);
      const content=[];i++;while(i<lines.length&&!new RegExp('^ {0,3}'+(fence[1][0]==='`'?'`':'~')+'{'+fence[1].length+',}[ \\t]*$').test(lines[i].text))content.push(lines[i++].text);
      appendText(state.document,code,content.join('\n'));pre.append(code);parent.append(pre);if(i<lines.length)i++;continue;
    }
    const heading=/^ {0,3}(#{1,6})[ \t]+(.*?)(?:[ \t]+#+[ \t]*)?$/.exec(line.text);
    if(heading){const node=element(state.document,'h'+heading[1].length),prefix=/^ {0,3}#{1,6}[ \t]+/.exec(line.text)[0].length;inline(state,node,heading[2],line.offset+prefix);parent.append(node);i++;continue;}
    if(lines[i+1]&&/^ {0,3}(=+|-+)[ \t]*$/.test(lines[i+1].text)){
      const node=element(state.document,lines[i+1].text.trim()[0]==='='?'h1':'h2');inline(state,node,line.text,line.offset);parent.append(node);i+=2;continue;
    }
    if(isRule(line.text)){parent.append(element(state.document,'hr'));i++;continue;}
    if(/^ {0,3}>/.test(line.text)){
      const quote=element(state.document,'blockquote'),parts=[];
      while(i<lines.length&&/^ {0,3}>/.test(lines[i].text)){const prefix=/^ {0,3}>[ \t]?/.exec(lines[i].text)[0].length;parts.push(stripped(lines[i++],prefix));}
      blocks(state,quote,parts,depth+1);parent.append(quote);continue;
    }
    const divider=lines[i+1]&&line.text.includes('|')?tableDelimiter(lines[i+1]):null;
    if(divider){
      const headers=tableCells(line),rows=[];i+=2;while(i<lines.length&&lines[i].text.trim()&&lines[i].text.includes('|'))rows.push(tableCells(lines[i++]));
      const width=Math.max(headers.length,...rows.map(row=>row.length)),scroll=element(state.document,'div',{class:'ai-table-scroll',tabindex:'0',role:'region','aria-label':'Research comparison table'}),table=element(state.document,'table',{class:'ai-report-table'}),head=element(state.document,'thead'),tr=element(state.document,'tr'),body=element(state.document,'tbody');
      for(let col=0;col<width;col++){const cell=element(state.document,'th',{scope:'col'}),source=headers[col];if(source)inline(state,cell,source.text,source.offset);const align=divider[col]?.text;if(align?.endsWith(':'))cell.setAttribute('class',align.startsWith(':')?'align-center':'align-right');tr.append(cell);}
      head.append(tr);table.append(head);
      for(const row of rows){const tr=element(state.document,'tr');for(let col=0;col<width;col++){const cell=element(state.document,'td'),source=row[col];if(source)inline(state,cell,source.text,source.offset);const align=divider[col]?.text;if(align?.endsWith(':'))cell.setAttribute('class',align.startsWith(':')?'align-center':'align-right');tr.append(cell);}body.append(tr);}
      table.append(body);scroll.append(table);parent.append(scroll);continue;
    }
    const first=marker(line);
    if(first){
      const list=element(state.document,first.ordered?'ol':'ul');if(first.ordered&&first.number!==1)list.setAttribute('start',first.number);
      while(i<lines.length){
        const item=marker(lines[i]);if(!item||item.indent!==first.indent||item.ordered!==first.ordered)break;
        const li=element(state.document,'li'),parts=[stripped(lines[i++],item.prefix)];let hadBlank=false;
        while(i<lines.length){
          const next=lines[i],nextMarker=marker(next),indent=/^[ \t]*/.exec(next.text)[0].length;
          if(nextMarker&&nextMarker.indent<=first.indent)break;
          if(!next.text.trim()){hadBlank=true;parts.push(next);i++;continue;}
          if(indent>first.indent){parts.push(stripped(next,Math.min(indent,item.prefix)));i++;continue;}
          if(!hadBlank&&!isStart(lines,i)){parts.push(next);i++;continue;}break;
        }
        blocks(state,li,parts,depth+1);list.append(li);
      }
      parent.append(list);continue;
    }
    const parts=[line];i++;while(i<lines.length&&lines[i].text.trim()&&!isStart(lines,i)&&!(lines[i+1]&&/^ {0,3}(=+|-+)[ \t]*$/.test(lines[i+1].text)))parts.push(lines[i++]);paragraph(state,parent,parts);
  }
}

export function renderReport(document,container,report){
  const text=String(report?.text??''),citations=citationState(report,text),state={document,...citations};
  const article=element(document,'article',{class:'ai-report'});blocks(state,article,linesOf(text));
  if(citations.sources.length){
    const sources=element(document,'section',{class:'ai-sources','aria-label':'Report sources'}),heading=element(document,'h3'),list=element(document,'ol');appendText(document,heading,'Sources');sources.append(heading);
    for(const source of citations.sources){const item=element(document,'li'),anchor=link(document,source.url);appendText(document,anchor,source.title);item.append(anchor);list.append(item);}sources.append(list);article.append(sources);
  }
  container.replaceChildren(article);return article;
}
