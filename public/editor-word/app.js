import {readDocument,plan,fmt,generate,reproduce,clearResults,pending,observation,getPhotos,templateAreas,editTemplateText,manualDocument} from './word.js'
const app=document.querySelector('#app')
let model=null,stage='plan',error='',urls=[],area='heading',signatureImages={},manual=false,manualTab='header',draft={},savingDraft=false
const esc=s=>String(s??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]))
const e=esc
function revoke(){urls.forEach(x=>URL.revokeObjectURL(x));urls=[]}
const field=(r,k,label,type='text')=>'<label class="field">'+e(label)+'<input type="'+type+'" data-field="'+k+'" data-id="'+r.id+'" value="'+e(r[k])+'"></label>'
const first=()=>model.records[0]
const short=r=>{const m=r.name.match(/\(([^)]+)\)\s*$/);return m?m[1]:r.sku}
function reset(){revoke();signatureImages={};model=null;stage='plan';error='';render()}
function start(){if(manual)return manualEditor();return '<section class="start"><h1>ITs</h1><p>Crie uma IT ou importe um Word para editar e emitir um documento.</p><label class="file">Abrir Word original<input id="source" type="file" accept=".docx"></label><p><button data-action="new-it">Cadastrar IT manualmente</button></p><p class="muted">Processamento no navegador. Nenhum documento é enviado ao servidor.</p><p id="status" role="status" class="error">'+e(error)+'</p></section>'}

function manualEditor(){
 const field=(k,l)=>'<label class="field">'+e(l)+'<input '+(k==='effective'?'type="date" ':'')+'data-manual="'+k+'" value="'+e(draft[k]||'')+'"></label>';
 const big=(k,l,placeholder='')=>'<label class="field editor-line">'+e(l)+'<textarea data-manual="'+k+'" rows="7" placeholder="'+e(placeholder)+'">'+e(draft[k]||'')+'</textarea></label>';
 const nav=[['header','Cabeçalho'],['book','Caderno (1 a 9)'],['register','Registro de inspeção']];
 return '<div class="heading"><h1>Nova IT</h1><button data-action="cancel-manual">Cancelar</button></div><nav class="tabs">'+nav.map(([k,l])=>'<button data-manual-tab="'+k+'" '+(manualTab===k?'aria-current="step"':'')+'>'+l+'</button>').join('')+'</nav><section class="panel">'+(manualTab==='header'?'<div class="grid">'+[['code','Código'],['title','Título'],['version','Versão'],['effective','Vigência'],['author','Elaboração'],['approver','Aprovação'],['footer','Rodapé']].map(x=>field(...x)).join('')+'</div>':manualTab==='book'?big('book','Caderno de inspeção','1. OBJETIVO:\n\n2. CAMPO DE APLICAÇÃO:\n\n…\n\n9. ANEXOS:'):big('checklist','Verificações — uma por linha: requisito | tipo','Integridade | Visual')+big('ranges','Amostragem — faixa | amostra | Ac/Re','501 – 1.200 | 32 | 2/3')+big('boxPlan','Caixas — faixa | caixas a avaliar','13 – 20 | 5')+field('level','Nível, regime e NQA')+'<details><summary>Dados para preencher o registro (opcional para cadastrar o modelo)</summary><div class="grid">'+[['sku','SKU'],['product','Produto'],['client','Cliente'],['ref','FST/entrada'],['nf','NF'],['lot','Lote'],['material','Material'],['capacity','Capacidade'],['origin','Origem'],['transport','Transporte'],['qty','Quantidade recebida'],['pack','Quantidade por caixa'],['receivedBoxes','Caixas recebidas'],['arrival','Chegada'],['date','Inspeção']].map(x=>field(...x)).join('')+'</div></details>')+'</section><p class="error" role="alert">'+e(error)+'</p><div class="actions"><button class="secondary" data-action="save-it" '+(savingDraft?'disabled':'')+'>Cadastrar IT no SGQ</button><button class="primary" data-action="build-it">Abrir registro</button></div><p class="muted">Cadastro manual usa um modelo de Word. Para manter a diagramação de um documento existente, importe o DOCX original.</p>';
}

function common(){const r=first();return '<div class="heading"><div><h1>'+e(r.ref.replace(/-[A-Z]$/i,''))+' · '+e(r.client)+'</h1><small>'+e(model.fileName)+'</small></div><button data-action="reset" class="quiet">Outro documento</button></div><div class="bar"><strong>'+e([...new Set(model.records.map(x=>x.ref))].join(' · '))+'</strong><span>NF '+e(r.nf)+'</span><span>'+e(r.arrival)+'</span><span class="tag">IT do documento</span><span class="right muted">'+model.records.length+' registros · '+model.records.reduce((s,x)=>s+x.photoCount,0)+' fotos originais</span></div><nav class="tabs" aria-label="Fluxo">'+[['template','Cadastro da IT'],['plan','Planejamento'],['execute','Inspeção'],['report','Laudo']].map(([k,v])=>'<button data-stage="'+k+'" '+(stage===k?'aria-current="step"':'')+'>'+v+'</button>').join('')+'</nav>'}
function planning(){
 return '<div class="heading"><h2>Conferir os produtos</h2><span class="tag">Independentes · mesma entrada quando indicado no Word</span></div><div class="tablewrap"><table><thead><tr><th>Entrada / SKU</th><th>Produto</th><th>Recebido</th><th>Caixas</th><th>Lote</th><th>Amostra</th><th>Ac/Re</th><th>Avaliar</th></tr></thead><tbody>'+model.records.map(r=>{const p=plan(r);return '<tr><td><strong>'+e(r.sku)+'</strong><small class="sub">'+e(r.ref)+'</small></td><td>'+e(r.name)+'</td><td><input type="number" min="1" step="1" aria-label="Recebido '+e(r.sku)+'" data-field="qty" data-id="'+r.id+'" value="'+r.qty+'"></td><td><input type="number" min="1" step="1" aria-label="Caixas '+e(r.sku)+'" data-field="boxes" data-id="'+r.id+'" value="'+r.boxes+'"></td><td><input aria-label="Lote '+e(r.sku)+'" data-field="lot" data-id="'+r.id+'" value="'+e(r.lot)+'"></td><td><span data-plan="sample" data-id="'+r.id+'">'+(p?fmt(p.sample):'—')+'</span></td><td><span data-plan="acRe" data-id="'+r.id+'">'+(p?e(p.acRe):'—')+'</span></td><td><span data-plan="boxes" data-id="'+r.id+'">'+(p?p.boxes+' cx.':'—')+'</span></td></tr>'}).join('')+'</tbody></table></div><p class="muted">'+e(first().level)+' · Plano calculado pela tabela da IT importada.</p><details><summary>Dados do recebimento e identificação</summary>'+model.records.map(r=>'<section class="panel"><h2>'+e(r.sku)+' · '+e(short(r))+'</h2><div class="grid">'+[['nf','Nota fiscal'],['arrival','Chegada'],['date','Inspeção'],['origin','Origem'],['transport','Transporte'],['pack','Embalagem / quantidade por caixa'],['material','Material'],['capacity','Capacidade']].map(([k,l])=>field(r,k,l)).join('')+'</div></section>').join('')+'</details><div class="foot"><span class="muted">Os resultados permanecem vazios até confirmação.</span><button class="primary" data-stage="execute" '+(model.records.every(r=>plan(r))?'':'disabled')+'>Iniciar inspeção →</button></div>'
}
function execution(){
 const r=first();let prev=''
 let table=r.checks.map((c,i)=>{
  const heading=c.type!==prev?'<tr class="sectionrow"><td colspan="'+(model.records.length+1)+'">'+e(c.type)+'</td></tr>':'';prev=c.type
  return heading+'<tr><td><strong>'+String(i+1).padStart(2,'0')+'</strong> · '+e(c.label)+'</td>'+model.records.map(x=>'<td>'+['C','NC','NA'].map(k=>'<button title="'+({C:'Conforme',NC:'Não conforme',NA:'Não se aplica'}[k])+'" aria-label="'+e(x.sku+' item '+(i+1)+' '+k)+'" aria-pressed="'+(x.results[i]===k)+'" data-result="'+x.id+'|'+i+'|'+k+'" '+(x.results[i]===k?'data-chosen="'+k+'"':'')+'>'+k+'</button>').join('')+'</td>').join('')+'</tr>'
 }).join('')
 const done=model.records.reduce((s,x)=>s+x.results.filter(Boolean).length,0)
 return '<div class="heading"><h2>Verificações</h2><span class="muted">'+done+'/'+(r.checks.length*model.records.length)+' registradas</span><button data-action="batch">Registrar em lote</button><button data-action="original" class="quiet">Reproduzir original</button></div><div class="tablewrap"><table class="checks"><thead><tr><th>Requisito</th>'+model.records.map(x=>'<th>'+e(x.sku)+' · '+e(short(x))+'<span class="sub">'+e(x.ref)+'</span></th>').join('')+'</tr></thead><tbody>'+table+'</tbody></table></div><p class="muted">C — Conforme · NC — Não conforme · NA — Não se aplica</p><div class="heading"><h2>Retenção e resultado</h2></div>'+model.records.map(x=>'<section class="panel"><div class="heading"><strong>'+e(x.sku)+' · '+e(short(x))+'</strong><button data-photo="'+x.id+'" class="quiet">'+x.photoCount+' fotos originais ↗</button></div><div class="grid">'+field(x,'retention','Unidades retidas','number')+'<div class="field">Saldo após retenção<strong data-balance="'+x.id+'">'+((x.retention===null||x.retention>x.qty||x.retention<0)?'—':fmt(x.qty-x.retention)+' un.')+'</strong></div><label class="field">Decisão<select data-field="decision" data-id="'+x.id+'"><option value="">Confirmar</option><option value="aprovado" '+(x.decision==='aprovado'?'selected':'')+'>Aprovado</option><option value="reprovado" '+(x.decision==='reprovado'?'selected':'')+'>Reprovado</option></select></label></div><div class="grid"><label class="field">Motivo de NA<input data-id="'+x.id+'" data-field="na" value="'+e(x.na)+'" '+(!x.results.includes('NA')?'disabled':'')+'></label><label class="field">Observações e não conformidades<textarea data-id="'+x.id+'" data-field="extra">'+e(x.extra)+'</textarea></label><details><summary>Responsáveis</summary>'+field(x,'inspector','Inspecionado por')+field(x,'rt','Responsável técnico')+'</details></div></section>').join('')+'<div class="foot"><button class="quiet" data-stage="plan">← Planejamento</button><button class="primary" data-stage="report">Conferir laudo →</button></div>'
}
function report(){
 const missing=model.records.flatMap(r=>pending(r).map(p=>r.sku+' · '+p))
 const groups=[...new Set(model.records.map(r=>r.ref))]
 return '<div class="heading"><h2>Laudo consolidado</h2><span class="tag">'+(missing.length?'Com pendências':'Pronto para gerar')+'</span></div><div class="panel"><strong>Caderno original da IT · 1 vez</strong><p class="muted">O Word mantém cabeçalho, rodapé, tabelas e fotos do modelo importado.</p></div>'+groups.map(g=>'<section class="panel"><h2>'+e(g)+'</h2>'+model.records.filter(r=>r.ref===g).map(r=>'<div class="bar"><strong>'+e(r.sku)+' · '+e(short(r))+'</strong><span>'+fmt(r.qty)+' un.</span><span>'+r.results.filter(x=>x==='C').length+' C / '+r.results.filter(x=>x==='NC').length+' NC / '+r.results.filter(x=>x==='NA').length+' NA</span><span>'+r.photoCount+' fotos</span><span class="right '+(r.decision==='aprovado'?'ok':'')+'">'+e(r.decision||'Pendente')+'</span></div><details><summary>Observação que sairá no Word</summary><p>'+e(r.retention===null?'Informe a retenção.':observation(r))+'</p></details>').join('')+'</section>').join('')+(missing.length?'<div class="notice"><strong>Antes de emitir:</strong><p>'+missing.map(e).join(' · ')+'</p></div>':'')+'<div class="foot"><button data-stage="execute" class="quiet">← Editar inspeção</button><button data-action="word" class="primary" '+(missing.length?'disabled':'')+'>Gerar Word (.docx)</button></div><p class="muted">Documento em elaboração. A exportação não altera os registros nem encerra inspeções no SGQ.</p>'
}
function template(){
 const labels={heading:'Cabeçalho e rodapé',booklet:'Caderno (1 a 9)',registration:'Registro de inspeção'};
 const fields=model.areas?.[area]||[];
 return '<div class="heading"><h2>Editar IT</h2><button class="primary" data-stage="plan">Usar modelo →</button></div><nav class="tabs">'+Object.entries(labels).map(([k,v])=>'<button data-area="'+k+'" '+(k===area?'aria-current="step"':'')+'>'+v+'</button>').join('')+'</nav><section class="panel">'+(area==='registration'?'<p class="muted">Campos da identificação, amostragem, decisão e fotos são preenchidos automaticamente. Edite os requisitos abaixo.</p>':'<p class="muted">Edite os textos preservando a estrutura Word original. Tabelas, imagens e estilos não são recriados.</p>')+fields.map((f,i)=>'<label class="field editor-line">'+(area==='registration'?e(f.type)+' · '+(i+1):'')+'<textarea data-template-index="'+i+'" rows="'+(f.text.length>180?4:2)+'">'+e(f.text)+'</textarea></label>').join('')+'</section><p class="muted">As alterações deste documento ficam nesta sessão. O arquivo original é preservado.</p>';
}
function signaturePanel(){
 return '<section class="panel"><h2>Assinaturas</h2><p class="muted">Assinatura gráfica no documento em elaboração. Não substitui a aprovação autenticada da inspeção no SGQ.</p><div class="grid">'+[['inspector','Inspetor'],['rt','Responsável técnico']].map(([k,l])=>'<label class="field">'+l+'<input type="file" data-signature-file="'+k+'" accept="image/png,image/jpeg"><span>'+ (signatureImages[k]?'Imagem carregada':'Sem imagem')+'</span></label>').join('')+'</div>'+model.records.map(r=>'<div class="bar"><strong>'+e(r.sku)+'</strong>'+[['inspector','Inspecionado por'],['rt','Responsável técnico']].map(([k,l])=>'<button data-sign="'+r.id+'|'+k+'" '+(!signatureImages[k]||!r[k].trim()||!r.decision?'disabled':'')+'>'+ (r.signatures?.[k]?'Remover assinatura: ':'Confirmar assinatura: ')+l+'</button>').join('')+'</div>').join('')+'</section>';
}
function render(){app.innerHTML=model?common()+(stage==='template'?template():stage==='plan'?planning():stage==='execute'?execution():signaturePanel()+report())+(error?'<p class="error" role="alert">'+e(error)+'</p>':''):start()}
function dialog(title,body,foot){
 const d=document.createElement('dialog');d.innerHTML='<h2>'+e(title)+'</h2>'+body+'<div class="actions"><button data-action="close">Cancelar</button>'+foot+'</div>'
 d.addEventListener('close',()=>d.remove());document.body.append(d);d.showModal();return d
}
function batch(){
 const d=dialog('Registrar verificações em lote','<div class="grid"><div><strong>Produtos</strong>'+model.records.map(r=>'<p><label><input type="checkbox" name="unit" value="'+r.id+'"> '+e(r.sku)+' · '+e(short(r))+'</label></p>').join('')+'</div><div><strong>Verificações</strong><p><button class="quiet" data-action="visual">Visual e olfativo</button></p>'+first().checks.map((c,i)=>'<p><label><input type="checkbox" name="check" value="'+i+'"> '+(i+1)+' · '+e(c.label)+'</label></p>').join('')+'</div><div><label class="field">Resultado<select name="result"><option value="">Escolher</option><option value="C">Conforme</option><option value="NC">Não conforme</option><option value="NA">Não se aplica</option></select></label><label class="field">Justificativa NA<input name="reason"></label></div></div><p class="error" data-batch-error></p>','<button data-action="apply-batch" class="primary">Confirmar selecionados</button>')
 d.style.maxWidth='760px'
}
async function showPhotos(id){
 const r=model.records[id],d=dialog(r.sku+' · Evidências originais','<p role="status">Abrindo fotografias…</p>','')
 try{const p=await getPhotos(model,r);if(!d.open)return
  const host=d.querySelector('p');const gallery=document.createElement('div');gallery.className='photos'
  for(const x of p){const url=URL.createObjectURL(x.blob);urls.push(url);const figure=document.createElement('figure'),img=document.createElement('img'),caption=document.createElement('figcaption');img.src=url;img.alt=x.caption||'Evidência';img.loading='lazy';caption.textContent=x.caption;figure.append(img,caption);gallery.append(figure)}
  host.replaceWith(gallery)
 }catch(ex){d.querySelector('p').textContent=ex.message}
}
document.addEventListener('change',async event=>{
 const t=event.target
 if(t.dataset.signatureFile&&model&&t.files[0]){
  try{const file=t.files[0];if(!['image/png','image/jpeg'].includes(file.type)||file.size>2_000_000)throw Error('Selecione PNG ou JPG de até 2 MB.');
   const image=await createImageBitmap(file);if(!image.width||!image.height||image.width*image.height>10_000_000){image.close();throw Error('Imagem acima do limite.');}
   const canvas=document.createElement('canvas');const scale=Math.min(1,700/image.width,350/image.height);canvas.width=Math.max(1,Math.round(image.width*scale));canvas.height=Math.max(1,Math.round(image.height*scale));canvas.getContext('2d').drawImage(image,0,0,canvas.width,canvas.height);image.close();
   const blob=await new Promise(resolve=>canvas.toBlob(resolve,'image/png'));if(!blob)throw Error('Não foi possível preparar a assinatura.');
   const key=t.dataset.signatureFile;signatureImages[key]={type:'image/png',bytes:new Uint8Array(await blob.arrayBuffer()),width:canvas.width,height:canvas.height};for(const r of model.records)if(r.signatures)delete r.signatures[key];error='';render();
  }catch(ex){error=ex.message;render()}return;
 }
 if(t.id==='source'){
  if(!t.files[0])return
  document.querySelector('#status').textContent='Lendo documento…'
  t.disabled=true
  try{const parsed=await readDocument(t.files[0]);parsed.areas=await templateAreas(parsed);revoke();model=parsed;stage='plan';error='';render()}
  catch(ex){error=ex.message;render()}
 }
})
document.addEventListener('input',event=>{
 const t=event.target
 if(t.dataset.manual){draft[t.dataset.manual]=t.value;return}
 if(t.dataset.templateIndex!==undefined&&model){try{editTemplateText(model,area,Number(t.dataset.templateIndex),t.value);error=''}catch(ex){error=ex.message}return}
 const k=t.dataset.field;if(!k||!model)return
 const r=model.records[Number(t.dataset.id)]
 if(!r)return
 const value=['qty','boxes','retention'].includes(k)?(t.value===''?null:Number(t.value)):t.value
 r[k]=value;r.signatures={}
 if(k!=='decision'){r.decision='';const d=app.querySelector('[data-field="decision"][data-id="'+r.id+'"]');if(d)d.value=''}
 const computed=plan(r)
 for(const node of app.querySelectorAll('[data-plan][data-id="'+r.id+'"]'))node.textContent=computed?(node.dataset.plan==='sample'?fmt(computed.sample):node.dataset.plan==='boxes'?computed.boxes+' cx.':computed.acRe):'—'
 const balance=app.querySelector('[data-balance="'+r.id+'"]');if(balance)balance.textContent=r.retention===null||r.retention<0||r.retention>r.qty?'—':fmt(r.qty-r.retention)+' un.'
 const next=app.querySelector('.foot [data-stage="execute"]');if(next&&stage==='plan')next.disabled=!model.records.every(x=>plan(x))
 error=''
})
document.addEventListener('click',async ev=>{
 const b=ev.target.closest('button');if(!b||b.disabled)return
 const d=b.dataset,a=d.action
 if(a==='new-it'){draft={};manual=true;manualTab='header';error='';render();return}
 if(a==='cancel-manual'){manual=false;error='';render();return}
 if(d.manualTab){manualTab=d.manualTab;error='';render();return}
 if(a==='save-it'){if(savingDraft)return;try{
  if(window.parent===window)throw Error('Abra o editor pelo menu Instruções técnicas do SGQ.');
  const lines=s=>String(s||'').split(/\r?\n/).filter(x=>x.trim()).map(x=>x.split('|').map(v=>v.trim()));
  const metadata=Object.fromEntries(['code','title','version','effective','author','approver','footer','book','level'].map(k=>[k,draft[k]||'']));
  const blank=Object.fromEntries(['sku','product','client','ref','nf','lot','material','capacity','origin','transport','qty','pack','receivedBoxes','arrival','date'].map(k=>[k,'']));
  const file=await manualDocument({...metadata,...blank,checks:lines(draft.checklist),ranges:lines(draft.ranges),boxes:lines(draft.boxPlan)});
  savingDraft=true;error='';render();
  window.parent.postMessage({type:'sgq-save-it-draft',metadata:{code:metadata.code,title:metadata.title,version:metadata.version,effective:metadata.effective},file},window.location.origin);
 }catch(ex){error=ex.message;render()}return}
 if(a==='build-it'){try{
  const lines=s=>String(s||'').split(/\r?\n/).filter(x=>x.trim()).map(x=>x.split('|').map(v=>v.trim()));
  const f=await manualDocument({...Object.fromEntries(['code','title','version','effective','author','approver','footer','book','sku','product','client','ref','nf','lot','material','capacity','origin','transport','qty','pack','receivedBoxes','arrival','date','level'].map(k=>[k,draft[k]||''])),checks:lines(draft.checklist),ranges:lines(draft.ranges),boxes:lines(draft.boxPlan)});
  const parsed=await readDocument(f);parsed.areas=await templateAreas(parsed);model=parsed;manual=false;stage='plan';error='';render();
 }catch(ex){error=ex.message;render()}return}
 if(!model)return
 if(d.area){area=d.area;error='';render();return}
 if(d.sign){const [id,role]=d.sign.split('|'),r=model.records[Number(id)];r.signatures??={};
  if(r.signatures[role])delete r.signatures[role];else if(signatureImages[role]&&r[role].trim()&&r.decision&&confirm('Confirmar aplicação da assinatura de '+r[role]+' neste registro em elaboração?'))r.signatures[role]={...signatureImages[role],confirmedAt:new Date().toISOString()};render();return}
 if(d.stage){stage=d.stage;error='';render();return}
 if(d.result){const [id,i,k]=d.result.split('|'),r=model.records[Number(id)];r.results[Number(i)]=r.results[Number(i)]===k?'':k;r.decision='';r.signatures={};render();return}
 if(d.photo!==undefined){await showPhotos(Number(d.photo));return}
 if(a==='close'){b.closest('dialog').close();return}
 if(a==='reset'){if(confirm('Descartar a simulação atual? O Word original permanecerá intacto.'))reset();return}
 if(a==='batch'){batch();return}
 if(a==='visual'){b.closest('dialog').querySelectorAll('[name=check]').forEach(t=>t.checked=/visual|olfativo/i.test(first().checks[Number(t.value)].type));return}
 if(a==='apply-batch'){
  const d=b.closest('dialog'),units=[...d.querySelectorAll('[name=unit]:checked')].map(t=>Number(t.value)),checks=[...d.querySelectorAll('[name=check]:checked')].map(t=>Number(t.value)),v=d.querySelector('[name=result]').value,reason=d.querySelector('[name=reason]').value.trim()
  if(!units.length||!checks.length||!v||(v==='NA'&&!reason)){d.querySelector('[data-batch-error]').textContent='Selecione os produtos, verificações e resultado. Justifique NA.';return}
  for(const i of units){const r=model.records[i];checks.forEach(j=>r.results[j]=v);if(v==='NA')r.na=reason;r.decision='';r.signatures={}}
  d.close();render();return
 }
 if(a==='original'){if(confirm('Reproduzir os resultados e a retenção registrados no documento original? Esta ação substitui os resultados da simulação.')){model.records.forEach(reproduce);render()}return}
 if(a==='word'){
  try{const blob=await generate(model),url=URL.createObjectURL(blob),a=document.createElement('a')
   a.href=url;a.download='RASCUNHO - '+model.fileName.replace(/\.docx$/i,'')+'.docx';document.body.append(a);a.click();a.remove();setTimeout(()=>URL.revokeObjectURL(url),30000);error='';render()}
  catch(ex){error=ex.message;render()}
 }
})
render()

window.addEventListener('message',event=>{
 if(event.origin!==window.location.origin||event.source!==window.parent||event.data?.type!=='sgq-save-it-result')return;
 savingDraft=false;error=String(event.data.message||'');render();
});
