import AxeBuilder from '@axe-core/playwright'
import { test, expect } from './fixtures/isolated.mjs'

async function signIn(isolated) {
  const { page, email, password } = isolated
  await page.goto('/')
  await page.getByRole('textbox', { name: 'E-mail' }).fill(email)
  await page.getByLabel('Senha', { exact: true }).fill(password)
  await page.getByRole('button', { name: 'Entrar' }).click()
  await expect(page.locator('[data-sgq-screen="quadro"]')).toBeVisible()
}

test('login rejeita credenciais inválidas e mantém usuário anônimo', async ({ isolated }) => {
  const { page } = isolated
  await page.goto('/')
  await expect(page.getByRole('heading', { name: 'SGQ · Qualidade' })).toBeVisible()
  await page.getByRole('textbox', { name: 'E-mail' }).fill('invalido-qc@example.invalid')
  await page.getByLabel('Senha', { exact: true }).fill('senha-de-teste')
  await page.getByRole('button', { name: 'Entrar' }).click()
  await expect(page.getByRole('alert')).toContainText('E-mail ou senha incorretos.')
  await expect(page.getByRole('button', { name: 'Entrar' })).toBeEnabled()
  await expect(page.getByRole('heading', { name: 'SGQ · Qualidade' })).toBeVisible()
})

test('revisão da biblioteca IT funciona com cadastro totalmente sintético', async ({ isolated }) => {
  const { page } = isolated
  await signIn(isolated)
  const nav=page.getByRole('complementary',{name:'Navegação de inspeções'})
  await nav.getByRole('button',{name:'Instruções técnicas',exact:true}).click()
  await expect(page.locator('[data-sgq-screen="its"]')).toBeVisible()
  await expect(nav.getByRole('button',{name:'Instruções técnicas',exact:true})).toHaveAttribute('aria-current','page')
  await expect(page.getByRole('heading', { name: 'Biblioteca de ITs' })).toBeVisible()
  await page.getByRole('button',{name:/Acervo anterior/}).click()
  await expect(page.locator('.sgq-it-library-code').filter({hasText:'IT-QA-001'})).toBeVisible()
  await expect(page.getByRole('heading',{name:'Produto de teste sintético'})).toBeVisible()

  const search = page.getByRole('searchbox', { name: 'Buscar instrução técnica' })
  await search.fill('IT-NÃO-EXISTE')
  await expect(page.getByText('Nenhuma versão corresponde aos filtros.')).toBeVisible()
  await page.getByRole('button', { name: 'Limpar filtros' }).click()
  await expect(page.getByRole('heading',{name:'Produto de teste sintético'})).toBeVisible()
  await page.getByRole('button', { name: /Obsoletas/ }).click()
  await expect(page.getByText('Nenhuma versão corresponde aos filtros.')).toBeVisible()
  await page.getByRole('button',{name:'Limpar filtros'}).click()
  const refreshed=page.waitForResponse(response=>response.url().includes('/api/app/catalogos')&&response.status()===200)
  await page.getByRole('button',{name:'Atualizar ITs',exact:true}).click()
  await refreshed
  await expect(page.getByRole('heading',{name:'Produto de teste sintético'})).toBeVisible()
  await nav.getByRole('button',{name:'Central de inspeções',exact:true}).click()
  await expect(page.locator('[data-sgq-screen="quadro"]')).toBeVisible()
})

test('navegação de estoque separa contagem e conciliação física do cadastro Omie', async ({ isolated }) => {
  const { page } = isolated
  await signIn(isolated)
  await page.goto('/e2e/fixtures/legacy-harness.html?module=estoque')
  await expect(page.locator('[data-qa-module="estoque"]')).toBeVisible()

  const stockNav = page.getByRole('navigation', { name: 'Áreas de estoque e inventário' })
  await expect(stockNav.getByRole('button', { name: /Contagem FST/ })).toBeVisible()
  await expect(stockNav.getByRole('button', { name: /Acompanhamento/ })).toBeVisible()
  await stockNav.getByRole('button', { name: /Conciliação SGQ/ }).click()
  await expect(stockNav.getByRole('button', { name: /Conciliação SGQ/ })).toHaveAttribute('aria-current', 'page')
  await expect(page.getByText('A consulta ao Omie confere apenas código e descrição do produto.')).toBeVisible()
  await expect(page.getByText(/controles físicos do SGQ para a mesma localização/)).toBeVisible()
})

test('acessibilidade automatizada do login não tem violações sérias ou críticas', async ({ isolated }) => {
  const { page } = isolated
  await page.goto('/')
  await expect(page.getByRole('heading', { name: 'SGQ · Qualidade' })).toBeVisible()
  const scan = await new AxeBuilder({ page })
    .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
    .analyze()
  const severe = scan.violations.filter(item => ['critical', 'serious'].includes(item.impact))
  expect(severe.map(item => ({ id: item.id, impact: item.impact, nodes: item.nodes.map(n => n.target) }))).toEqual([])
})

test('central operacional exibe SKUs, kits, entradas independentes e busca sem reabrir módulos', async ({isolated})=>{
 const {page}=isolated
 await signIn(isolated)
 const nav=page.getByRole('complementary',{name:'Navegação de inspeções'})
 for(const label of ['Estoque','Inspeções Armazém','Configurações','Painel','Insights'])
  await expect(nav.getByRole('button',{name:label,exact:true})).toHaveCount(0)
 const cards=page.locator('.sgq-kanban-card')
 await expect(cards).toHaveCount(1)
 const independent=cards.filter({hasText:'QA-INDEP'})
 await expect(independent).toContainText('FST99991 · A')
 await independent.getByText('Detalhes',{exact:true}).click()
 await expect(independent.getByText('NF 111',{exact:true})).toBeVisible()
 await expect(independent).not.toContainText('NF 222')
 await page.getByRole('button',{name:/Concluídas/}).click()
 await expect(cards).toHaveCount(1)
 const kit=cards.filter({hasText:'QA-KIT-A'})
 await expect(kit).toContainText('FST99991 · B')
 await kit.getByText('Ver 2 SKUs',{exact:true}).click()
 await expect(kit.getByText('QA-KIT-B',{exact:true})).toBeVisible()
 await expect(kit.getByText('Kit / conjunto',{exact:true})).toBeVisible()
 await expect(kit.getByText('NF 222',{exact:true})).toBeVisible()
 await expect(kit).not.toContainText('NF 111')
 await expect(kit.getByRole('button',{name:'Iniciar inspeção'})).toHaveCount(0)
 await page.getByRole('button',{name:/Todas/}).click()
 await expect(cards).toHaveCount(2)
 const search=page.getByRole('textbox',{name:'Buscar FST, cliente, SKU ou nota fiscal'})
 await search.fill('QA-INDEP')
 await expect(cards).toHaveCount(1)
 await search.fill('')
 await expect(cards).toHaveCount(2)
 await nav.getByRole('button',{name:'Processos',exact:true}).click()
 const toggle=page.locator('.sgq-process-node-toggle').filter({hasText:'FST99991'})
 await expect(toggle).toBeVisible()
 if(await toggle.getAttribute('aria-expanded')==='false')await toggle.click()
 await expect(page.locator('.sgq-subprocess-node')).toHaveCount(2)
 await expect(page.locator('.sgq-subprocess-node').filter({hasText:'QA-INDEP'})).toContainText('Entrada A')
 await expect(page.locator('.sgq-subprocess-node').filter({hasText:'QA-KIT-B'})).toContainText('Entrada B')
 await nav.getByRole('button',{name:'Equipamentos',exact:true}).click()
 await expect(page.getByRole('heading',{name:'Equipamentos',exact:true})).toBeVisible()
 await nav.getByRole('button',{name:'Central de inspeções',exact:true}).click()
 await expect(page.getByRole('heading',{name:'Central de inspeções'})).toBeVisible()
})

test('editor Word integrado ao SGQ e pedidos Omie somente sob demanda',async({isolated})=>{
 const {page}=isolated;await signIn(isolated)
 const nav=page.getByRole('complementary',{name:'Navegação de inspeções'})
 await nav.getByRole('button',{name:'Processos',exact:true}).click()
 await expect(page.getByRole('heading',{name:'Pedidos de venda · Omie'})).toHaveCount(0)
 await nav.getByRole('button',{name:'Instruções técnicas',exact:true}).click()
 await page.getByRole('button',{name:'Nova IT / Gerar Word',exact:true}).click()
 const editor=page.frameLocator('iframe[title="Editor Word do SGQ"]')
 await expect(editor.getByRole('heading',{name:'ITs',exact:true})).toBeVisible()
 await editor.getByRole('button',{name:'Cadastrar IT manualmente'}).click()
 await expect(editor.getByRole('heading',{name:'Nova IT',exact:true})).toBeVisible()
 await editor.getByRole('button',{name:'Caderno (1 a 9)'}).click()
 await expect(editor.getByLabel('Caderno de inspeção',{exact:true})).toBeVisible()
 await page.getByRole('button',{name:'Voltar à biblioteca'}).click()
 await expect(page.getByRole('button',{name:/Acervo anterior/})).toBeVisible()
})

test('simulação de IT carrega revisão e descarta respostas sem gravar', async ({ isolated }) => {
  const { page } = isolated
  await signIn(isolated)
  await page.route('**/api/its/*/revisao', async route => {
    if (route.request().method() !== 'GET') return route.fallback()
    await route.fulfill({ status:200, headers:{'access-control-allow-origin':'*'}, json:{
      data:{ checklist:[{id:'qa-item',requisito:'Acabamento QA'}], dimensionais:[], testes:[] }, error:null
    }})
  })
  await page.getByRole('complementary',{name:'Navegação de inspeções'}).getByRole('button',{name:'Instruções técnicas',exact:true}).click()
  await page.getByRole('button',{name:/Acervo anterior/}).click()
  await page.getByText('Simular caderno de inspeção',{exact:true}).click()
  await page.getByLabel('Instrução e revisão').selectOption({index:1})
  const abrir = page.getByRole('button',{name:'Abrir prévia'})
  await abrir.click()
  const resposta = page.getByLabel('Acabamento QA')
  await resposta.selectOption('NC')
  await expect(page.getByText('1 de 1 preenchidos em formato válido')).toBeVisible()
  await page.getByRole('button',{name:'Encerrar e descartar'}).click()
  await abrir.click()
  await expect(resposta).toHaveValue('')
})

test('gestor cria revisão e envia somente critérios modificados',async ({ isolated })=>{
  const { page }=isolated
  const origem='22222222-2222-4222-8222-222222222222'
  const destino='33333333-3333-4333-8333-333333333333'
  const item='44444444-4444-4444-8444-444444444444'
  const headers={'access-control-allow-origin':'*','access-control-allow-methods':'GET, POST, OPTIONS','access-control-allow-headers':'*'}
  const postagens=[]
  let documento=false
  const responder=(route,data)=>route.fulfill({headers,json:{data,error:null}})
  await signIn(isolated)
  await page.route('**/api/app/catalogos',route=>{
    if(!postagens.length || route.request().method()!=='GET')return route.fallback()
    return responder(route,{itVersions:[{id:destino,origem_revisao_id:origem,versao:'2',status:'rascunho',leitura_ia_status:'nao_iniciada',instrucoes_trabalho:{codigo:'IT-QA-001',titulo:'Produto QA'}}],groups:[]})
  })
  await page.route('**/api/its/**',route=>{
    const req=route.request()
    const path=new URL(req.url()).pathname
    if(req.method()==='OPTIONS')return route.fulfill({status:204,headers})
    if(req.method()==='GET' && path==='/api/its/'+destino+'/revisao')
      return responder(route,{controle_revisao:'controle-1',checklist:[{id:item,requisito:'Base'}],dimensionais:[],testes:[]})
    if(req.method()==='POST' && path==='/api/its/'+destino+'/documento-revisao'){
      const body=req.postDataBuffer().toString('utf8')
      documento=['modelo.pdf','controle-1','2027-01-02'].every(v=>body.includes(v))
      return responder(route,{id:destino})
    }
    if(req.method()==='POST' && [('/api/its/'+origem+'/rascunho'),('/api/its/'+destino+'/criterios')].includes(path)){
      postagens.push(req.postDataJSON())
      return responder(route,path.endsWith('rascunho')?{id:destino}:{controle_revisao:'controle-2'})
    }
    return route.fallback()
  })
  await page.getByRole('complementary',{name:'Navegação de inspeções'}).getByRole('button',{name:'Instruções técnicas',exact:true}).click()
  await page.getByRole('button',{name:/Acervo anterior/}).click()
  await page.getByRole('button',{name:'Nova revisão',exact:true}).click()
  const modal=page.getByRole('dialog')
  await modal.getByLabel('Nova versão').fill('2')
  await modal.getByRole('button',{name:'Criar rascunho'}).click()
  await page.getByRole('button',{name:'Editar critérios'}).click()
  await modal.getByLabel('Requisito').fill('Conferir acabamento')
  await modal.getByRole('button',{name:'Salvar critérios'}).click()
  await expect(modal).toHaveCount(0)
  expect(postagens).toEqual([{versao:'2'},{controle:'controle-1',itens:[{grupo:'checklist',id:item,campos:{requisito:'Conferir acabamento'}}]}])
  await page.getByRole('button',{name:'Editar critérios'}).click()
  await modal.getByLabel('Arquivo Word ou PDF').setInputFiles({name:'modelo.pdf',mimeType:'application/pdf',buffer:Buffer.from('%PDF-1.7')})
  await modal.getByLabel('Início da vigência').fill('2027-01-02')
  page.once('dialog',d=>d.accept())
  await modal.getByRole('button',{name:'Encaminhar para revisão'}).click()
  await expect(modal).toHaveCount(0)
  expect(documento).toBe(true)
})
