import test from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { stripTypeScriptTypes } from 'node:module'

const source = readFileSync(new URL('../src/its/previa.ts', import.meta.url), 'utf8')
const { montarPrevia, preenchido } = await import('data:text/javascript;base64,' + Buffer.from(stripTypeScriptTypes(source)).toString('base64'))
const dados = {
  checklist: [{ id:'1', requisito:'Visual' }],
  dimensionais: [{ id:'1', nome:'Diâmetro', unidade:'mm' }],
  testes: [{ id:'1', nome:'Função', procedimento:'Ligar' }],
  extracao_ia: { avisos_revisao:['Confirmar limite'] }
}
const { campos, avisos } = montarPrevia('v1', dados)
test('separa grupos e versões e preserva avisos', () => {
  assert.equal(new Set(campos.map(c=>c.chave)).size, 3)
  assert.notEqual(campos[0].chave, montarPrevia('v2', dados).campos[0].chave)
  assert.deepEqual(avisos, ['Confirmar limite'])
  assert.equal(campos[2].detalhe, 'Ligar')
})
test('recusa estrutura incompleta, vazia ou ambígua', () => {
  for (const delta of [{ testes:null }, { checklist:[], testes:[], dimensionais:[] },
    { testes:[...dados.testes,...dados.testes] }, { testes:[{id:'x'}] }, { checklist:[{}] }])
    assert.throws(()=>montarPrevia('v1', {...dados,...delta}))
})
test('valida medição sem inferir tolerância', () => {
  for (const v of ['0','-2,33','1.5']) assert.ok(preenchido(campos[1],v))
  for (const v of ['', ' ', '1e2','3,2.1','Infinity','3mm']) assert.ok(!preenchido(campos[1],v))
})
test('não admite NA implícito', () => {
  for (const v of ['C','NC']) assert.ok(preenchido(campos[0],v))
  assert.ok(!preenchido(campos[0],'NA'))
  assert.ok(!preenchido(campos[2]))
})
