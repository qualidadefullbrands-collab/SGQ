import test from 'node:test'
import assert from 'node:assert/strict'
import {readFileSync} from 'node:fs'
import {runInNewContext} from 'node:vm'

const read=path=>readFileSync(new URL('../'+path,import.meta.url),'utf8')
const api=read('backend/Sgq.Api/Program.cs')
const docs=read('server/app.py')
const ui=read('src/App.tsx')
const board=read('src/components/InspectionsKanban.tsx')
const photos=read('src/mobile/MobileFotos.tsx')
const editor=read('src/its/ItEditorDemo.tsx')

test('each SGQ entry can validate and generate its own report',()=>{
 assert.match(docs,/async def process_word_status\([^\n]*group_id:str\|None=None\)/)
 assert.match(docs,/groups=\[group for group in groups if group\["id"\]==group_id\]/)
 assert.match(docs,/process_word_status\(client,token,process\["id"\],group_id\)/)
 assert.match(api,/request\.Query\["entrada"\]/)
 assert.match(api,/statusUrl\+="\?entrada="/)
 // API retains isolated reports for explicitly independent future entries.
 assert.match(api,/app\.MapPost\("\/api\/inspecoes\/\{id\}\/laudo"/)
 // But current A/B legacy entries must remain consolidated under the parent FST.
 assert.match(ui,/const consolidated=Boolean\(parentId&&detail\.grupos_inspecao\?\.subprocesso_codigo\)/)
 assert.match(ui,/const url=consolidated/)
 assert.match(ui,/api\/processos\/\$\{encodeURIComponent\(parentId!\)\}\/laudo/)
 assert.match(ui,/const collectionName=consolidated\?'':askCollectionName\(\)/)

 assert.match(docs,/str\(group\.get\("subprocesso_codigo"\)\)/)
})

test('legacy A and B use full FST readiness and one combined Word',()=>{
 const refresh=ui.split('async function refreshWordStatus()')[1]?.split('function reflectCompletedEdit()')[0]||''
 assert.match(refresh,/\+encodeURIComponent\(processId\)\+'\/laudo-status'/)
 assert.doesNotMatch(refresh,/entrada=/)
 const auto=ui.split('useEffect\(\(\)=>\{\n    const processId=detail\?\.grupos_inspecao\?\.processo_id')[1]?.split('const \[finalObservation')[0]||''
 assert.doesNotMatch(auto,/entrada=/)
 assert.match(docs,/for group in groups\[1:\]:/)
 assert.match(docs,/append_filled_inspection_form\(doc,filled\.body\)/)
 assert.match(docs,/consolidated_report_filename\(/)
})

test('multiple SKUs are not presumed a kit',()=>{
 assert.match(api,/var distinctSkuCount=items.Select/)
 assert.match(api,/distinctSkuCount>1&&!input\.EhConjunto/)
 assert.match(api,/var isComponentSet = input\.EhConjunto && distinctSkuCount > 1;/)
 assert.match(ui,/ehConjunto:isComponentSet===true/)
 assert.match(ui,/Formam um mesmo kit/)
})

test('SGQ entry names, photo theme, and editable IT interface are preserved',()=>{
 assert.match(board,/Nova inspeção/)
 assert.doesNotMatch(board,/Nova entrada/)
 assert.match(ui,/FST já cadastrado/)
 assert.match(ui,/Prosseguir com processo/)
 assert.match(ui,/confirmedFstEntry\.current=prompt\.processId\+':'\+prompt\.letter/)
 assert.doesNotMatch(ui,/prompt\.existingInspectionId/)
 assert.match(ui,/onClick=\{\(\)=>\{setExistingFstPrompt\(null\);confirmedFstEntry\.current=''\}\}/)
 assert.match(photos,/sgq-mobile-photo sgq-operational-shell/)
 assert.match(editor,/Em Revisão/)
 assert.match(editor,/Rascunho/)
 assert.doesNotMatch(editor,/Editor de IT · Demonstração com documento oficial/)
 assert.doesNotMatch(editor,/Nenhum ajuste salva ou publica a IT original/)
})

// The FST confirmation must not remove or lock the existing data-entry controls.
test('new inspection retains original FST and entry form controls',()=>{
 assert.match(ui,/Reutilizar último FST/)
 assert.match(ui,/Usar processo existente/)
 assert.match(ui,/<select value=\{inspection\.subprocessoCodigo\} disabled=\{!!editingProcessId\|\|!!editingInspectionId\}/)
 assert.match(ui,/onChange=\{e=>\{invalidateEntryLookups\(\);setInspection\(\{\.\.\.inspection,subprocessoCodigo:e\.target\.value,notaFiscal:''\}\)\}\}/)
 assert.match(ui,/old\.processoId===existing\.id\?old\.subprocessoCodigo:nextSubprocessFor\(existing\)/)
 assert.match(ui,/if\(existing&&!editingProcessId&&!editingInspectionId&&!codigoPedido&&inspection\.processoId!==existing\.id\)/)
 assert.doesNotMatch(ui,/<label>Entrada<input[^>]*readOnly/)
})

test('FST lookup prompts only when a typed existing FST has not been linked or confirmed',()=>{
 // Execute the actual lookup decision up to the first Omie request, without credentials or network.
 const start=ui.indexOf('    const existing=processes.find',ui.indexOf('async function lookupFstClient('))
 const end=ui.indexOf('    if(!codigoPedido && (omieSkuReview',start)
 assert.ok(start>=0&&end>start)
 const decide=ui.slice(start,end)
 const fstCodeBody=ui.split('function fstCode(value: string | null | undefined) {')[1]?.split('\n}')[0]
 assert.ok(fstCodeBody)
 const nextBody=ui.split('function nextSubprocessFor(p:ProcessRow){')[1]?.split('\n  }')[0]
 assert.ok(nextBody)
 const run=(overrides={})=>{
  const state={code:'26151',codigoPedido:undefined,editingProcessId:null,editingInspectionId:null,
   processes:[{id:'p',codigo:'FST26151'}],
   inspections:[{status:'concluida',grupos_inspecao:{processo_id:'p',subprocesso_codigo:'A'}}],
   inspection:{processoId:'',subprocessoCodigo:'A'},confirmedFstEntry:{current:''},
   ...overrides}
  let prompt=null
  const result=runInNewContext(`
   function fstCode(value){${fstCodeBody}}
   function parentFstCode(raw){return fstCode(raw).replace(/-[A-Z]$/i,'')}
   function nextSubprocessFor(p){${nextBody}}
   (function(){${decide};return 'continue'})()
  `,{...state,setExistingFstPrompt:p=>{prompt=p}})
  return {prompt,result}
 }
 assert.equal(run({code:'99999'}).result,'continue')
 assert.equal(run().prompt?.letter,'B')
 assert.equal(run({confirmedFstEntry:{current:'p:B'}}).result,'continue')
 assert.equal(run({inspection:{processoId:'p',subprocessoCodigo:'C'}}).result,'continue')
 assert.equal(run({editingInspectionId:'i'}).result,'continue')
 assert.equal(run({codigoPedido:123}).result,'continue')
 assert.equal(run({code:'26151-A'}).prompt?.occupied,true)
 assert.equal(run({code:'26151-A',confirmedFstEntry:{current:'p:A'}}).result,'continue')
 assert.match(api,/usedSubs\.Contains\(subCode\)/)
})
