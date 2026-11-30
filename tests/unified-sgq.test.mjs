import test from 'node:test'
import assert from 'node:assert/strict'
import {readFileSync} from 'node:fs'

const src=(path)=>readFileSync(new URL('../'+path,import.meta.url),'utf8')
const app=src('src/App.tsx')
const audits=src('src/auditorias/AuditoriasPage.tsx')
const styles=src('src/auditorias/auditorias.css')
const catalog=src('src/auditorias/catalog.ts')
const api=src('backend/Sgq.Api/Program.cs')
const worker=src('public/sw.js')

test('one authenticated SGQ shell, without environment selection screen',()=>{
  assert.doesNotMatch(app,/if \(!environment\)|environment-picker|environment==='contlog'|Trocar ambiente/)
  assert.match(app,/if \(!profile \|\| profileUserId!==userId\) return/)
  assert.match(app,/sgq-operational-shell/)
})

test('main navigation and routes are restricted to inspection workflows',()=>{
  const start=app.indexOf('<aside className="sgq-side-nav')
  const end=app.indexOf('</aside>',start)
  assert.ok(start>=0&&end>start,'inspection navigation must exist')
  const nav=app.slice(start,end)
  assert.match(nav,/Central de inspeções/)
  assert.match(nav,/Processos/)
  assert.match(nav,/Equipamentos/)
 assert.match(nav,/Instruções técnicas/)
  for(const label of ['Estoque','Inspeções Armazém','Configurações','Painel','Insights'])
    assert.doesNotMatch(nav,new RegExp(label))
  assert.match(app,/inspectionTabs=\['quadro','inspecoes','nova','execucao','its','equipamentos','fotos-mobile'\]/)
  assert.ok(app.includes("tab==='auditorias' && ("))
  assert.ok(app.includes("<AuditoriasPage userId={userId||''} profileName={profile.nome} canDelete={!!canDelete} canManageTemplates={!!canManageIts}/>"))
})

test('Contlog work continues through same secured API and original storage buckets',()=>{
  for(const route of ['/api/auditorias/bootstrap','/api/auditorias/criar','/api/auditorias/','/api/auditorias/templates/'])
    assert.ok(audits.includes(route),'Missing '+route)
  for(const bucket of ['auditoria-modelos','auditoria-evidencias'])
    assert.ok(audits.includes(bucket),'Missing bucket '+bucket)
  assert.match(api,/app\.MapGet\("\/api\/auditorias\/bootstrap"/)
  assert.match(api,/app\.MapPost\("\/api\/auditorias\/criar"/)
})

test('all four warehouse forms remain available',()=>{
  for(const code of ["'RQ014'","'RQ015'","'RQ016'","'RQ016B'"])
    assert.ok(catalog.includes(code),'Missing '+code)
})

test('warehouse has matching dashboard and mobile editing layout',()=>{
  assert.match(audits,/<h1>Inspeções <span>Armazém<\/span><\/h1>/)
  assert.match(audits,/audit-overview/)
  assert.match(audits,/audit-history-search/)
  assert.match(styles,/\.sgq-operational-shell \.audit-composer\{[^}]*left:248px/)
  assert.match(styles,/@media\(max-width:850px\)/)
})

test('camera, voice, Word generation and checklist are preserved',()=>{
  assert.match(audits,/capture="environment"/)
  assert.match(audits,/saveManualRecord/)
  assert.match(audits,/generateWord/)
  assert.match(audits,/saveManualAnswer/)
  assert.match(audits,/confirmFinish/)
})

test('new navigation cannot be held behind stale worker HTML cache',()=>{
  assert.match(worker,/sgq-shell-v\d+-/)
  assert.match(worker,/request\.mode==='navigate'/)
  assert.match(worker,/fetch\(request,\{cache:'no-store'\}\)/)
  assert.match(worker,/url\.origin!==self\.location\.origin/)
  assert.match(worker,/url\.pathname\.startsWith\('\/api\/'\)/)
})

test('authorized profile is loaded independently of the Render operational lists',()=>{
  const start=app.indexOf('async function loadApp()')
  const end=app.indexOf('function authErrorText',start)
  assert.ok(start>=0&&end>start)
  const load=app.slice(start,end)
  assert.match(load,/authClient\.auth\.getUser\(\)/)
  assert.match(load,/authClient\.from\('profiles'\)\.select\('nome,perfil'\)\.eq\('id',uid\)\.maybeSingle\(\)/)
  assert.match(load,/identity\.data\.user\?\.id!==uid/)
  assert.match(load,/sequence!==loadSequence\.current/)
  assert.ok(load.indexOf('const bootstrap=apiGet')<load.indexOf('const earlyProfile='))
  assert.ok(load.indexOf('setProfile(candidate)')<load.indexOf('const loaded=await bootstrap'))
  assert.match(load,/loaded\.error\?\.status===401\|\|loaded\.error\?\.status===403/)
  assert.match(load,/setProfileUserId\(null\)/)
  assert.match(app,/tab==='quadro' && initialListsState==='ready'/)
  assert.match(app,/tab==='inspecoes' && initialListsState==='ready'/)
  assert.match(app,/Carregando processos e inspeções…/)
  assert.match(app,/onClick=\{\(\)=>void loadApp\(\)\}>Tentar novamente/)
})
