import test from 'node:test'
import assert from 'node:assert/strict'
import {readFileSync} from 'node:fs'
const src=p=>readFileSync(new URL('../'+p,import.meta.url),'utf8')
const board=src('src/components/InspectionsKanban.tsx')
const css=src('src/SgqOperationsTheme.css')
const app=src('src/App.tsx')
test('official queue has a concise row, direct open action and progressive details',()=>{
 assert.match(board,/sgq-queue-row/)
 assert.match(board,/sgq-queue-identity[^>]+onClick=\{\(\)=>onOpen\(item.id\)\}/)
 assert.match(board,/<details className="sgq-queue-more">/)
 assert.match(board,/moveAction=\{canMove&&onMove/)
 assert.match(board,/onReuseProcess=\{onReuseProcess\}/)
 assert.match(board,/setWorkFilter\('todas'\)/)
})
test('official theme includes accessible type and responsive one-column queue',()=>{
 assert.match(css,/font-size:16px;line-height:1.5/)
 assert.match(css,/\.sgq-queue-row\{display:grid;grid-template-columns:1fr/)
 assert.match(css,/sgq-mobile-photo-actions button\{min-height:44px\}/)
 assert.match(css,/sgq-report-disclosure/)
 assert.match(app,/profileUserId!==userId/)
 assert.match(app,/OfficialWordWorkspace/)
})
