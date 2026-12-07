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
 assert.doesNotMatch(board,/onReuseProcess=\{onReuseProcess\}/)
 assert.match(board,/onClick=\{\(\)=>onReuseProcess\(process\.id\)\}/)
 assert.match(app,/if\(existingFstPrompt\)return/)
 assert.doesNotMatch(app,/if\(existingFstPrompt\|\|processLookupBusy\)return/)
 assert.match(app,/void lookupFstClient\(inspection\.codigo\)/)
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

test('status colors cover the entire process and entry cards, not only labels',()=>{
 assert.equal((board.match(/data-process-tone=\{tone\}/g)||[]).length,2)
 assert.match(css, /\[data-process-tone="approved"\]\{--process-outline:#68a77c/)
 assert.match(css, /\[data-process-tone="rejected"\]\{--process-outline:#ce7780/)
 assert.match(css, /:is\(article\.sgq-process-node,section\.sgq-subprocess-node\)\[data-process-tone\]\{\s*border:1px solid var\(--process-outline\)!important/)
})

test('pending processes precede completed processes and arrival is visible without expansion',()=>{
 assert.match(board,/Number\(a.allCompleted\)-Number\(b.allCompleted\)/)
 assert.match(board,/sgq-process-date[^>]*>\{entry.arrivalCount/)
 assert.match(css,/width:min\(1120px,calc\(100vw - 48px\)\)!important/)
})
