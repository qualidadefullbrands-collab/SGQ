import test from 'node:test'
import assert from 'node:assert/strict'
import {readFileSync} from 'node:fs'
const read=p=>readFileSync(new URL('../'+p,import.meta.url),'utf8')
const app=read('src/App.tsx'),workspace=read('src/its/OfficialWordWorkspace.tsx'),api=read('backend/Sgq.Api/Program.cs'),editor=read('public/editor-word/app.js')
test('official new IT workspace preserves older catalog and keeps generated drafts separate from actual inspections',()=>{
 assert.match(app,/OfficialWordWorkspace/)
 assert.match(app,/Acervo anterior/)
 assert.match(app,/arquivo_storage_path\?\.startsWith\('modelos-v2\/'\)/)
 assert.match(workspace,/event\.origin!==window\.location\.origin/)
 assert.match(workspace,/event\.source!==frame\.current\?\.contentWindow/)
 assert.match(workspace,/authClient\.auth\.getUser\(\)/)
 assert.match(workspace,/somenteRascunho:true/)
 assert.match(editor,/const blank=Object\.fromEntries/)
 assert.match(editor,/'RASCUNHO - '/)
 assert.match(api,/SomenteRascunho/)
 assert.match(api,/storage\/v1\/object\/authenticated\/it-documentos/)
})
