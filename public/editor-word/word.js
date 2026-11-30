// Small ZIP reader/writer. No external dependency; original compressed members are preserved.
const enc=new TextEncoder(),dec=new TextDecoder('utf-8',{fatal:true})
const WORD='http://schemas.openxmlformats.org/wordprocessingml/2006/main'
const DRAW='http://schemas.openxmlformats.org/drawingml/2006/main'
const REL='http://schemas.openxmlformats.org/officeDocument/2006/relationships'
const table=Uint32Array.from({length:256},(_,i)=>{let n=i;for(let j=0;j<8;j++)n=n&1?0xedb88320^(n>>>1):n>>>1;return n>>>0})
export function crc32(bytes){let c=0xffffffff;for(const x of bytes)c=table[(c^x)&255]^(c>>>8);return (c^0xffffffff)>>>0}
const view=a=>new DataView(a.buffer,a.byteOffset,a.byteLength)
function fail(s){throw new Error(s)}
export function readZip(input){
 const b=new Uint8Array(input),v=view(b)
 if(b.length<22||b.length>40_000_000)fail('Arquivo Word vazio ou acima de 40 MB.')
 let end=-1
 for(let i=b.length-22;i>=Math.max(0,b.length-65557);i--)if(v.getUint32(i,true)===0x06054b50&&i+22+v.getUint16(i+20,true)===b.length){end=i;break}
 if(end<0||v.getUint16(end+4,true)||v.getUint16(end+6,true))fail('Arquivo ZIP inválido ou dividido.')
 const count=v.getUint16(end+10,true),size=v.getUint32(end+12,true),offset=v.getUint32(end+16,true)
 if(count>3000||offset+size!==end||count===65535)fail('Formato ZIP não suportado.')
 let p=offset,total=0;const entries=new Map()
 for(let i=0;i<count;i++){
  if(p+46>end||v.getUint32(p,true)!==0x02014b50)fail('Diretório ZIP inválido.')
  const flags=v.getUint16(p+8,true),method=v.getUint16(p+10,true),crc=v.getUint32(p+16,true),compressed=v.getUint32(p+20,true),uncompressed=v.getUint32(p+24,true),n=v.getUint16(p+28,true),extra=v.getUint16(p+30,true),comment=v.getUint16(p+32,true),loc=v.getUint32(p+42,true)
  if((flags&1)||![0,8].includes(method)||p+46+n+extra+comment>end||loc+30>offset||v.getUint32(loc,true)!==0x04034b50)fail('Word protegido ou ZIP incompatível.')
  const name=dec.decode(b.subarray(p+46,p+46+n))
  if(!name||entries.has(name)||name.startsWith('/')||name.includes('\\')||name.split('/').includes('..')||/vbaProject\.bin$/i.test(name))fail('Pacote Word não suportado.')
  const start=loc+30+v.getUint16(loc+26,true)+v.getUint16(loc+28,true)
  total+=uncompressed
  if(start+compressed>offset||total>200_000_000)fail('Pacote Word excede o limite de segurança.')
  entries.set(name,{name,method,crc,compressed:b.subarray(start,start+compressed),uncompressed,time:v.getUint16(p+12,true),date:v.getUint16(p+14,true),external:v.getUint32(p+38,true)})
  p+=46+n+extra+comment
 }
 if(p!==end||!entries.has('[Content_Types].xml')||!entries.has('word/document.xml'))fail('Selecione um arquivo .docx válido.')
 return entries
}
export async function member(entries,name,limit=12_000_000){
 const e=entries.get(name);if(!e||e.uncompressed>limit)fail('Componente do Word indisponível: '+name)
 let bytes=e.compressed
 if(e.method===8){
  const reader=new Blob([bytes]).stream().pipeThrough(new DecompressionStream('deflate-raw')).getReader(),parts=[];let size=0
  for(;;){const r=await reader.read();if(r.done)break;size+=r.value.length;if(size>limit||size>e.uncompressed){await reader.cancel();fail('Componente Word acima do limite.')}parts.push(r.value)}
  bytes=new Uint8Array(size);let p=0;for(const part of parts){bytes.set(part,p);p+=part.length}
 }
 if(bytes.length!==e.uncompressed||crc32(bytes)!==e.crc)fail('Componente Word corrompido: '+name)
 return bytes
}
export function replaceMember(entries,name,bytes){
 const old=entries.get(name);if(!old)fail('Componente ausente.')
 entries.set(name,{...old,method:0,compressed:bytes,uncompressed:bytes.length,crc:crc32(bytes)})
}
export function writeZip(entries){
 const chunks=[],dirs=[];let offset=0,centralSize=0
 for(const e of entries.values()){
  const n=enc.encode(e.name),h=new Uint8Array(30+n.length),c=new Uint8Array(46+n.length),a=view(h),d=view(c),size=e.compressed.length
  a.setUint32(0,0x04034b50,true);a.setUint16(4,20,true);a.setUint16(6,0x800,true);a.setUint16(8,e.method,true);a.setUint16(10,e.time,true);a.setUint16(12,e.date,true);a.setUint32(14,e.crc,true);a.setUint32(18,size,true);a.setUint32(22,e.uncompressed,true);a.setUint16(26,n.length,true);h.set(n,30)
  d.setUint32(0,0x02014b50,true);d.setUint16(4,20,true);d.setUint16(6,20,true);d.setUint16(8,0x800,true);d.setUint16(10,e.method,true);d.setUint16(12,e.time,true);d.setUint16(14,e.date,true);d.setUint32(16,e.crc,true);d.setUint32(20,size,true);d.setUint32(24,e.uncompressed,true);d.setUint16(28,n.length,true);d.setUint32(38,e.external,true);d.setUint32(42,offset,true);c.set(n,46)
  chunks.push(h,e.compressed);dirs.push(c);offset+=h.length+size;centralSize+=c.length
 }
 const end=new Uint8Array(22),d=view(end);d.setUint32(0,0x06054b50,true);d.setUint16(8,entries.size,true);d.setUint16(10,entries.size,true);d.setUint32(12,centralSize,true);d.setUint32(16,offset,true)
 return new Blob([...chunks,...dirs,end],{type:'application/vnd.openxmlformats-officedocument.wordprocessingml.document'})
}
export const norm=s=>String(s||'').normalize('NFD').replace(/[\u0300-\u036f]/g,'').trim().toLowerCase()
const kids=(e,n)=>Array.from(e.children).filter(c=>c.namespaceURI===WORD&&c.localName===n)
const nodes=(e,n)=>Array.from(e.getElementsByTagNameNS(WORD,n))
export const txt=e=>e?nodes(e,'t').map(x=>x.textContent).join(' ').replace(/\s+/g,' ').trim():''
function rows(t){return kids(t,'tr').map(r=>kids(r,'tc'))}
function cell(t,r,c){const x=rows(t)[r]?.[c];if(!x)fail('Modelo de tabela inesperado.');return x}
function val(t,r,c){return txt(cell(t,r,c))}
function setText(e,value){
 if(txt(e)===String(value).replace(/\s+/g,' ').trim())return;
 const t=nodes(e,'t')
 if(t.length){t[0].textContent=String(value);t[0].setAttributeNS('http://www.w3.org/XML/1998/namespace','xml:space','preserve');t.slice(1).forEach(n=>n.textContent='')}
 else{const p=e.localName==='p'?e:kids(e,'p')[0];if(!p)fail('Célula sem parágrafo Word.')
  const r=e.ownerDocument.createElementNS(WORD,'w:r'),n=e.ownerDocument.createElementNS(WORD,'w:t');n.textContent=String(value);n.setAttributeNS('http://www.w3.org/XML/1998/namespace','xml:space','preserve');r.append(n);p.append(r)}
}
const set=(t,r,c,v)=>setText(cell(t,r,c),v)
const int=s=>{const m=String(s).match(/\d[\d.]*/);return m?Number(m[0].replace(/\./g,'')):NaN}
export const fmt=n=>Number(n).toLocaleString('pt-BR')
export function parseXml(bytes){
 const text=dec.decode(bytes);if(/<!DOCTYPE|<!ENTITY/i.test(text))fail('XML não permitido.')
 const d=new DOMParser().parseFromString(text,'application/xml')
 if(d.getElementsByTagName('parsererror').length)fail('XML inválido no Word.')
 return d
}
function limits(s){
 const ns=String(s).match(/\d[\d.]*/g)?.map(x=>Number(x.replace(/\./g,'')))||[]
 return /acima|mais de/i.test(s)?[ns[0]+1,Infinity]:ns.length===1?[ns[0],ns[0]]:ns
}
function rangeFor(s,n){const r=limits(s);return r.length===2&&n>=r[0]&&n<=r[1]}
export function plan(record){
 const n=Number(record.qty),b=Number(record.boxes)
 if(!Number.isSafeInteger(n)||n<=0||!Number.isSafeInteger(b)||b<=0)return null
 const row=record.ranges.find(x=>rangeFor(x[0],n)),i=record.boxRanges.findIndex(x=>rangeFor(x,b))
 if(!row||i<0)return null
 return {sample:int(row[1]),acRe:row[2],boxes:int(record.boxValues[i])}
}
function getResult(row){const found=row.slice(3,6).map((c,i)=>txt(c)?['C','NC','NA'][i]:'').filter(Boolean);return found.length===1?found[0]:''}
function extractOriginal(note){
 const r=note.match(/(\d[\d.]*)\s*un\.\s*destinadas?\s*[àa]\s*retenção/i)
 const na=note.match(/NA\s*\(([^)]+)\)/i)
 const extra=note.replace(/Inspeção conforme nos itens aplicáveis\.\s*/i,'').replace(/Itens?\s+[\d\s,e]+\s*:\s*NA\s*\([^)]+\)\.?\s*/i,'').replace(/Recebidas\s+[\d.]+\s*un\.;?\s*[\d.]+\s*un\.\s*destinadas?\s*[àa]\s*retenção,\s*restando\s+[\d.]+\s*un\.\s*(?:\([^)]*\))?\.?\s*/i,'').trim()
 return {retention:r?int(r[1]):null,na:na?.[1]||'',extra}
}
export async function readDocument(file){
 const archive=readZip(await file.arrayBuffer()),xml=parseXml(await member(archive,'word/document.xml')),body=nodes(xml,'body')[0]
 if(!body)fail('Documento principal inválido.')
 const elems=Array.from(body.children),records=[]
 for(let i=0;i<elems.length;i++){
  const e=elems[i];if(e.localName!=='tbl'||norm(val(e,0,0))!=='identificacao')continue
  const ts=[];let j=i+1
  for(;j<elems.length;j++){const t=elems[j];if(t.localName==='tbl'){if(norm(val(t,0,0))==='identificacao')break;ts.push(t)}}
  const [sampling,ranges,boxes,check,result,...photoTables]=ts
  if(!sampling||!ranges||!boxes||!check||!result||!norm(val(sampling,0,0)).includes('plano de amostragem')||norm(val(check,0,0))!=='verificacoes'||norm(val(result,0,0))!=='resultado da inspecao')fail('Este modelo não possui as tabelas esperadas de inspeção. Utilize o Word de referência.')
  const checks=rows(check).slice(2).map(r=>({label:txt(r[1]),type:txt(r[2]),original:getResult(r)}))
  if(!checks.length||checks.some(c=>!c.label))fail('Checklist inválido no documento.')
  const note=val(result,4,1),original=extractOriginal(note),decision=val(result,1,1)
  let title=null;for(let z=i-1;z>=0&&elems[z].localName!=='tbl';z--)if(norm(txt(elems[z]))==='registro de inspecao'){title=elems[z];break}
  const photos=photoTables.filter(t=>norm(val(t,0,0)).startsWith('fotos da inspecao'))
  const photoCount=photos.reduce((sum,t)=>sum+t.getElementsByTagNameNS(DRAW,'blip').length,0)
  const ref=val(e,2,3)
  records.push({id:records.length,ref,sku:val(e,1,3),name:val(e,1,1),client:val(e,2,1),nf:val(e,3,1),lot:val(e,3,3),material:val(e,4,1),capacity:val(e,4,3),origin:val(e,5,1),transport:val(e,5,3),qty:int(val(e,6,1)),pack:val(e,6,3),boxes:int(val(e,7,1)),arrival:val(e,7,3),date:val(e,8,1),level:val(sampling,1,1),ranges:rows(ranges).slice(1).map(r=>r.map(txt)),boxRanges:rows(boxes)[0].slice(1).map(txt),boxValues:rows(boxes)[1].slice(1).map(txt),checks,results:checks.map(()=>''),inspector:val(result,2,1),rt:val(result,3,1),retention:null,na:'',extra:'',decision:'',photoCount,original:{...original,decisionText:decision,decision:/\(\s*X\s*\)\s*APROVADO/i.test(decision)?'aprovado':/\(\s*X\s*\)\s*REPROVADO/i.test(decision)?'reprovado':'',note},refs:{ident:e,sampling,check,result,title,photos}})
 }
 if(!records.length)fail('Nenhum registro de inspeção encontrado no Word.')
 if(records.length>20)fail('Limite de 20 registros neste teste.')
 if(new Set(records.map(r=>r.checks.map(c=>c.label+'|'+c.type).join('\n'))).size!==1)fail('Este teste aceita registros com a mesma IT e checklist.')
 if(records.some(r=>!plan(r)||!r.sku||!r.ref))fail('Algum registro tem identificação ou plano incompleto.')
 for(const r of records){r.original.snapshot={qty:r.qty,boxes:r.boxes,lot:r.lot,nf:r.nf,date:r.date,pack:r.pack};}
 const rels=archive.has('word/_rels/document.xml.rels')?parseXml(await member(archive,'word/_rels/document.xml.rels')):null
 const images=new Map()
 if(rels)for(const x of rels.documentElement.children){const path=x.getAttribute('Target')||'',id=x.getAttribute('Id');if(id&&/^media\/[^/\\]+\.(?:jpg|jpeg|png|gif|webp)$/i.test(path)&&x.getAttribute('TargetMode')!=='External')images.set(id,'word/'+path)}
 return {archive,xml,records,images,fileName:file.name}
}
export function reproduce(r){r.signatures={};r.results=r.checks.map(c=>c.original);r.retention=r.original.retention;r.na=r.original.na;r.extra=r.original.extra;r.decision=r.original.decision}
export function clearResults(r){r.results=r.checks.map(()=> '');r.retention=null;r.na='';r.extra='';r.decision=''}
export function pending(r){
 const p=[];if(!plan(r))p.push('Plano de amostragem')
 if(!r.lot.trim()||!r.nf.trim()||!r.date.trim()||!r.arrival.trim()||!r.pack.trim())p.push('Identificação')
 if(r.results.some(x=>!['C','NC','NA'].includes(x)))p.push('Verificações')
 if(r.results.includes('NA')&&!r.na.trim())p.push('Justificativa NA')
 if(r.results.includes('NC')&&!r.extra.trim())p.push('Registro da não conformidade')
 if(r.retention===null||!Number.isSafeInteger(r.retention)||r.retention<0||r.retention>r.qty)p.push('Retenção')
 if(!r.inspector.trim()||!r.rt.trim())p.push('Responsáveis')
 if(!['aprovado','reprovado'].includes(r.decision))p.push('Decisão')
 return p
}
export function observation(r){
 const original=r.original;
 if(original?.snapshot&&Object.entries(original.snapshot).every(([k,v])=>r[k]===v)&&r.results.every((v,i)=>v===r.checks[i].original)&&r.retention===original.retention&&r.na===original.na&&r.extra===original.extra&&r.decision===original.decision)return original.note;
 const na=r.results.flatMap((v,i)=>v==='NA'?[i+1]:[])
 const nc=r.results.flatMap((v,i)=>v==='NC'?[i+1]:[])
 return [nc.length?'Não conformidade: itens '+nc.join(', ')+'.':'Inspeção conforme nos itens aplicáveis.',na.length?'Itens '+na.join(' e ')+': NA ('+r.na.trim()+').':'',r.extra.trim(),'Recebidas '+fmt(r.qty)+' un.; '+fmt(r.retention)+' un. destinadas à retenção, restando '+fmt(r.qty-r.retention)+' un.'].filter(Boolean).join(' ')
}
export async function templateAreas(model){
 const body=nodes(model.xml,'body')[0],first=model.records[0].refs.ident,children=Array.from(body.children);
 const boundary=children.indexOf(model.records[0].refs.title||first);
 const headerParts=[...model.archive.keys()].filter(n=>/^word\/(header|footer)\d+\.xml$/.test(n));
 const parts=[];
 for(const path of headerParts){const xml=parseXml(await member(model.archive,path));parts.push({path,xml});}
 const fields=(els)=>els.flatMap(el=>(el.localName==='p'?[el]:nodes(el,'p')).filter(p=>txt(p)&&!nodes(p,'drawing').length&&!nodes(p,'instrText').length&&!nodes(p,'fldChar').length&&!nodes(p,'fldSimple').length).map(p=>({node:p,text:txt(p)})));
 const heading=parts.flatMap(p=>fields([p.xml.documentElement]).map(f=>({...f,part:p})));
 const booklet=fields(children.slice(0,boundary));
 const record=model.records[0];
 const registration=record.checks.map((x,i)=>({index:i,text:x.label,type:x.type}));
 return {parts,heading,booklet,registration};
}
export function editTemplateText(model,area,index,value){
 const a=model.areas,field=a[area]?.[index];if(!field)fail('Campo não localizado.');
 if(area==='registration'){
  if(!value.trim())fail('O requisito não pode ficar vazio.');
  for(const r of model.records){r.checks[index].label=value;r.checks[index].original='';set(r.refs.check,index+2,1,value);r.results[index]='';r.decision='';r.signatures={};}
 }else{setText(field.node,value);field.text=value;if(field.part)field.part.dirty=true;for(const r of model.records){r.decision='';r.signatures={};}}
}
function newMember(archive,name,bytes){
 if(archive.has(name))fail('Componente duplicado: '+name);
 archive.set(name,{name,method:0,crc:crc32(bytes),compressed:bytes,uncompressed:bytes.length,time:0,date:33,external:0});
}
const PKG='http://schemas.openxmlformats.org/package/2006/relationships', CT='http://schemas.openxmlformats.org/package/2006/content-types';
const WP='http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing', PIC='http://schemas.openxmlformats.org/drawingml/2006/picture';
function element(doc,ns,name,attrs={},children=[]){const el=doc.createElementNS(ns,name);for(const [k,v] of Object.entries(attrs))el.setAttribute(k,String(v));for(const ch of children)el.append(ch);return el;}
function insertSignature(target,id,number,signature){
 const d=target.ownerDocument,E=(ns,n,a={},c=[])=>element(d,ns,n,a,c);
 const cx= Math.round(Math.min(1100000,330000*signature.width/signature.height)), cy=Math.round(cx*signature.height/signature.width);
 const blip=E(DRAW,'a:blip');blip.setAttributeNS(REL,'r:embed',id);
 const shape=E(PIC,'pic:pic',{},[
 E(PIC,'pic:nvPicPr',{},[E(PIC,'pic:cNvPr',{id:0,name:'Assinatura'}),E(PIC,'pic:cNvPicPr')]),
 E(PIC,'pic:blipFill',{},[blip,E(DRAW,'a:stretch',{},[E(DRAW,'a:fillRect')])]),
 E(PIC,'pic:spPr',{},[E(DRAW,'a:xfrm',{},[E(DRAW,'a:off',{x:0,y:0}),E(DRAW,'a:ext',{cx,cy})]),E(DRAW,'a:prstGeom',{prst:'rect'},[E(DRAW,'a:avLst')])])
 ]);
 const inline=E(WP,'wp:inline',{distT:0,distB:0,distL:0,distR:0},[E(WP,'wp:extent',{cx,cy}),E(WP,'wp:docPr',{id:number,name:'Assinatura '+number}),E(DRAW,'a:graphic',{},[E(DRAW,'a:graphicData',{uri:PIC},[shape])])]);
 const p=E(WORD,'w:p',{},[E(WORD,'w:r',{},[E(WORD,'w:drawing',{},[inline])])]);target.append(p);
}
async function addSignatures(model,copy){
 const signed=model.records.flatMap(r=>['inspector','rt'].flatMap(role=>r.signatures?.[role]?[{r,role,signature:r.signatures[role]}]:[]));
 if(!signed.length)return;
 const relPath='word/_rels/document.xml.rels',ctPath='[Content_Types].xml';
 const rels=parseXml(await member(copy,relPath)),types=parseXml(await member(copy,ctPath));
 let n=Math.max(0,...Array.from(model.xml.getElementsByTagNameNS(WP,'docPr')).map(x=>Number(x.getAttribute('id'))||0));
 const existing=new Set(Array.from(rels.documentElement.children).map(x=>x.getAttribute('Id')));
 for(const {r,role,signature} of signed){
  const ext=signature.type==='image/png'?'png':'jpg';let id,path;
  do{n++;id='rIdSgqSignature'+n;path='word/media/sgq-signature-'+n+'.'+ext;}while(existing.has(id)||copy.has(path));
  newMember(copy,path,signature.bytes);
  rels.documentElement.append(element(rels,PKG,'Relationship',{Id:id,Type:REL+'/image',Target:path.slice(5)}));
  if(!Array.from(types.documentElement.children).some(x=>x.getAttribute('Extension')===ext))types.documentElement.append(element(types,CT,'Default',{Extension:ext,ContentType:signature.type}));
  insertSignature(cell(r.refs.result,role==='inspector'?2:3,1),id,n,signature);
 }
 replaceMember(copy,relPath,enc.encode(new XMLSerializer().serializeToString(rels)));
 replaceMember(copy,ctPath,enc.encode(new XMLSerializer().serializeToString(types)));
}
export async function generate(model){
 if(model.records.some(r=>pending(r).length))fail('Conclua as pendências antes de gerar o Word.')
 for(const r of model.records){
  const {ident,sampling,check,result}=r.refs,p=plan(r)
  // Preserve annex title; the filename identifies the exported document as a test.
  set(ident,1,1,r.name);set(ident,1,3,r.sku);set(ident,2,1,r.client);set(ident,2,3,r.ref);set(ident,3,1,r.nf);set(ident,3,3,r.lot)
  set(ident,4,1,r.material);set(ident,4,3,r.capacity);set(ident,5,1,r.origin);set(ident,5,3,r.transport);set(ident,6,1,fmt(r.qty)+' un.');set(ident,6,3,r.pack);set(ident,7,1,fmt(r.boxes));set(ident,7,3,r.arrival);set(ident,8,1,r.date)
  set(sampling,1,1,r.level);set(sampling,2,1,fmt(p.sample)+' unidades');set(sampling,2,3,p.boxes+' caixas')
  r.results.forEach((x,i)=>['C','NC','NA'].forEach((key,j)=>set(check,i+2,j+3,x===key?'X':'')))
  set(result,1,1,r.decision===r.original.decision?r.original.decisionText:(r.decision==='aprovado'?'( X ) APROVADO          (   ) REPROVADO':'(   ) APROVADO          ( X ) REPROVADO'))
  set(result,2,1,r.inspector);set(result,2,3,r.date);set(result,3,1,r.rt);set(result,4,1,observation(r))
 }
 const copy=new Map(model.archive);
 // Remove only images inserted by this generator on previous exports, not original photos.
 for(const r of model.records)for(const role of ['inspector','rt']){
  const target=cell(r.refs.result,role==='inspector'?2:3,1);
  for(const p of kids(target,'p'))if(Array.from(p.getElementsByTagNameNS(WP,'docPr')).some(x=>(x.getAttribute('name')||'').startsWith('Assinatura ')))p.remove();
 }
 await addSignatures(model,copy);
 for(const part of model.areas?.parts||[])if(part.dirty)replaceMember(copy,part.path,enc.encode(new XMLSerializer().serializeToString(part.xml)));
 replaceMember(copy,'word/document.xml',enc.encode(new XMLSerializer().serializeToString(model.xml)));
 return writeZip(copy)
}
export async function getPhotos(model,r){
 const list=[]
 for(const t of r.refs.photos)for(const row of rows(t))for(const c of row){
  const blips=Array.from(c.getElementsByTagNameNS(DRAW,'blip'))
  for(const b of blips){const path=model.images.get(b.getAttributeNS(REL,'embed'));if(!path)continue
   const bytes=await member(model.archive,path,16_000_000),type=/\.png$/i.test(path)?'image/png':/\.gif$/i.test(path)?'image/gif':/\.webp$/i.test(path)?'image/webp':'image/jpeg'
   list.push({caption:txt(c),blob:new Blob([bytes],{type})})
  }
 }
 return list
}

const xmlEscape=s=>String(s??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&apos;'}[c]));
export async function manualDocument(spec){
 const X=xmlEscape,P=(s,b=false)=>'<w:p><w:pPr><w:spacing w:after="80"/></w:pPr><w:r><w:rPr>'+(b?'<w:b/>':'')+'<w:sz w:val="20"/></w:rPr><w:t xml:space="preserve">'+X(s)+'</w:t></w:r></w:p>';
 const table=(rs,cols)=>'<w:tbl><w:tblPr><w:tblW w:w="0" w:type="auto"/><w:tblBorders>'+['top','left','bottom','right','insideH','insideV'].map(k=>'<w:'+k+' w:val="single" w:sz="4" w:color="A8B7C0"/>').join('')+'</w:tblBorders></w:tblPr><w:tblGrid>'+Array.from({length:cols},()=>'<w:gridCol w:w="'+Math.floor(9600/cols)+'"/>').join('')+'</w:tblGrid>'+rs.map((r,i)=>'<w:tr>'+r.map((v,j)=>'<w:tc><w:tcPr><w:tcW w:w="'+Math.floor(9600/cols*(r.length===1?cols:r.length===2&&cols===4&&j===1?3:1))+'" w:type="dxa"/>'+((r.length===1||r.length===2&&cols===4&&j===1)?'<w:gridSpan w:val="'+(r.length===1?cols:3)+'"/>':'')+'</w:tcPr>'+P(v,i===0)+'</w:tc>').join('')+'</w:tr>').join('')+'</w:tbl>';
 if(!spec.code.trim()||!spec.title.trim()||!spec.version.trim()||!spec.book.trim()||!spec.checks.length||!spec.ranges.length||!spec.boxes.length)fail('Complete os dados e as tabelas da IT.');
 if(spec.checks.some(r=>!r[0]||!r[1])||spec.ranges.some(r=>r.length!==3||!Number.isSafeInteger(int(r[1]))||int(r[1])<=0||!/^\d+\s*\/\s*\d+$/.test(r[2]))||spec.boxes.some(r=>r.length!==2||!Number.isSafeInteger(int(r[1]))||int(r[1])<=0))fail('Confira as linhas de requisitos, amostragem e caixas.');
 const header=[P('SISTEMA DE GESTÃO DA QUALIDADE',true),P('INSTRUÇÃO DE TRABALHO',true),table([['Título: '+spec.title,'Código: '+spec.code,'Versão: '+spec.version],['Vigência: '+spec.effective,'Elaboração: '+spec.author,'Aprovação: '+spec.approver]],3)].join('');
 const identity=table([['IDENTIFICAÇÃO'],['Produto / descrição',spec.product,'Código do cliente',spec.sku],['Cliente',spec.client,'Processo FST',spec.ref],['Nota fiscal',spec.nf,'Lote',spec.lot],['Material',spec.material,'Capacidade',spec.capacity],['Origem',spec.origin,'Transporte',spec.transport],['Quantidade recebida',spec.qty+' un.','Quantidade por caixa',spec.pack],['Nº de caixas recebidas',spec.receivedBoxes,'Chegada no CD',spec.arrival],['Data da inspeção',spec.date]],4);
 const sample=table([['PLANO DE AMOSTRAGEM'],['Nível de inspeção',spec.level],['Quantidade amostrada','0 unidades','Caixas avaliadas','0 caixas']],4);
 const checks=table([['VERIFICAÇÕES'],['Nº','Análise','Tipo de teste','C','NC','NA'],...spec.checks.map((r,i)=>[i+1,...r,'','',''])],6);
 const result=table([['RESULTADO DA INSPEÇÃO'],['Resultado final','( ) APROVADO ( ) REPROVADO'],['Inspecionado por','','Data',spec.date],['Responsável Técnico (nome/CRF)',''],['Observação / conclusão','']],4);
 const body=spec.book.split(/\r?\n/).map(s=>P(s,/^\s*[1-9]\.\s/.test(s))).join('')+'<w:p><w:r><w:br w:type="page"/></w:r></w:p>'+P('REGISTRO DE INSPEÇÃO',true)+P(spec.code+' – '+spec.title,true)+identity+sample+table([['Tamanho do lote','Amostra','Ac / Re'],...spec.ranges],3)+table([['Caixas recebidas',...spec.boxes.map(r=>r[0])],['Caixas a avaliar',...spec.boxes.map(r=>r[1])]],spec.boxes.length+1)+checks+result;
 const ns=' xmlns:w="'+WORD+'" xmlns:r="'+REL+'"';
 const wrap=(tag,s)=>'<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:'+tag+ns+'>'+s+'</w:'+tag+'>';
 const archive=new Map();
 const add=(name,s)=>newMember(archive,name,enc.encode(s));
 add('[Content_Types].xml','<Types xmlns="'+CT+'"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/>'+['document','header1','footer1'].map((n,i)=>'<Override PartName="/word/'+n+'.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.'+['document.main','header','footer'][i]+'+xml"/>').join('')+'</Types>');
 add('_rels/.rels','<Relationships xmlns="'+PKG+'"><Relationship Id="rId1" Type="'+REL+'/officeDocument" Target="word/document.xml"/></Relationships>');
 add('word/_rels/document.xml.rels','<Relationships xmlns="'+PKG+'"><Relationship Id="rId1" Type="'+REL+'/header" Target="header1.xml"/><Relationship Id="rId2" Type="'+REL+'/footer" Target="footer1.xml"/></Relationships>');
 add('word/header1.xml',wrap('hdr',header));
 add('word/footer1.xml',wrap('ftr',P(spec.footer)+'<w:p><w:r><w:t xml:space="preserve">Página </w:t></w:r><w:fldSimple w:instr="PAGE"><w:r><w:t>1</w:t></w:r></w:fldSimple><w:r><w:t xml:space="preserve"> de </w:t></w:r><w:fldSimple w:instr="NUMPAGES"><w:r><w:t>1</w:t></w:r></w:fldSimple></w:p>'));
 add('word/document.xml',wrap('document','<w:body>'+body+'<w:sectPr><w:headerReference w:type="default" r:id="rId1"/><w:footerReference w:type="default" r:id="rId2"/><w:pgSz w:w="11906" w:h="16838"/><w:pgMar w:top="2100" w:right="1100" w:bottom="1200" w:left="1100" w:header="450" w:footer="450" w:gutter="0"/></w:sectPr></w:body>'));
 return new File([writeZip(archive)],spec.code.replace(/[\\/:*?"<>|]/g,'-')+' - '+spec.version.replace(/[\\/:*?"<>|]/g,'-')+'.docx',{type:'application/vnd.openxmlformats-officedocument.wordprocessingml.document'});
}
