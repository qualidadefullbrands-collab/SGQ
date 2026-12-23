import { useEffect, useRef, useState } from 'react'
import { apiGet, apiPost, encaminharRevisao } from '../lib/supabase'
import type { ItLibraryEntry } from './ItLibrary'

const secoes = [
  {grupo:'checklist', titulo:'Verificações', campos:{requisito:'Requisito',instrucao:'Instrução',classificacao_sugerida:'Classificação'}},
  {grupo:'dimensionais', titulo:'Medições', campos:{nome:'Característica',unidade:'Unidade',minimo:'Mínimo',alvo:'Alvo',maximo:'Máximo',observacao:'Observação'}},
  {grupo:'testes', titulo:'Testes funcionais', campos:{nome:'Teste',procedimento:'Procedimento',criterio_aprovacao:'Critério de aprovação'}}
] as const
type Item = {id:string} & Record<string,string|number|null>
type Revisao = Record<typeof secoes[number]['grupo'], Item[]> & {controle_revisao:string; extracao_ia?:{avisos_revisao?:unknown[]}}
type Alteracao = {grupo:string; id:string; campos:Record<string,string>}
type Props = {it:ItLibraryEntry; fechar:()=>void; atualizar:(id:string, enviado?:boolean)=>void}

export default function EditorRevisao({it,fechar,atualizar}: Props) {
  const dialog=useRef<HTMLDialogElement>(null)
  const copiar=['publicada','obsoleta'].includes(it.status)
  const [versao,setVersao]=useState('')
  const [modelo,setModelo]=useState<Revisao|null>(null)
  const [edicoes,setEdicoes]=useState<Record<string,Alteracao>>({})
  const [erro,setErro]=useState('')
  const [ocupado,setOcupado]=useState(false)
  const enviando=useRef(false)
  const [arquivo,anexar]=useState<File|null>(null)
  const [vigencia,definirVigencia]=useState('')
  const podeEnviar=it.origem_revisao_id && it.status==='rascunho' && !it.arquivo_storage_path
  const pendentes=Object.values(edicoes)
  useEffect(()=>{
    const el=dialog.current!
    el.showModal()
    let ativo=true
    if(!copiar) void apiGet<Revisao>('/api/its/'+it.id+'/revisao').then(({data,error})=>{
      if(!ativo)return
      if(error || !data?.controle_revisao || !secoes.every(s=>Array.isArray(data[s.grupo]))) {
        setErro(error?.message || 'Não foi possível identificar a revisão. Atualize a biblioteca.')
      } else setModelo(data)
    })
    return ()=>{ativo=false;el.close()}
  },[it.id,copiar])

  function cancelar(){
    if(!enviando.current && ((!pendentes.length && !arquivo) || window.confirm('Descartar as alterações não salvas?'))) fechar()
  }
  async function encaminhar(){
    if(enviando.current || !arquivo || !vigencia || !modelo || pendentes.length)return
    if(!window.confirm('Vincular este documento à revisão e encaminhar para conferência da Qualidade?'))return
    enviando.current=true
    setOcupado(true)
    setErro('')
    const {data,error}=await encaminharRevisao(it.id,modelo.controle_revisao,vigencia,arquivo)
    enviando.current=false
    setOcupado(false)
    if(error || !data?.id) setErro(error?.message || 'Verifique o vínculo antes de tentar novamente.')
    else atualizar(it.id,true)
  }
  async function salvar(){
    if(enviando.current || arquivo)return
    enviando.current=true
    setOcupado(true)
    setErro('')
    const {data,error}=await apiPost<{id?:string;controle_revisao?:string}>('/api/its/'+it.id+(copiar?'/rascunho':'/criterios'),
      copiar?{versao:versao.trim()}:{controle:modelo?.controle_revisao,itens:pendentes})
    enviando.current=false
    setOcupado(false)
    if(error || !(copiar?data?.id:data?.controle_revisao)) {
      setErro(error?.message || 'Confira a biblioteca antes de tentar novamente.')
      return
    }
    atualizar(copiar?data!.id!:it.id)
  }
  return <dialog ref={dialog} aria-labelledby="revisao-titulo" onCancel={e=>{e.preventDefault();cancelar()}}
    style={{border:0,borderRadius:16,width:'min(720px,94vw)',maxHeight:'88dvh',padding:22,color:'inherit'}}>
    <h2 id="revisao-titulo">{copiar?'Nova revisão':'Editar critérios'} · {it.instrucoes_trabalho?.codigo}</h2>
    <p>{it.instrucoes_trabalho?.titulo} · Versão {it.versao}</p>
    <form onSubmit={e=>{e.preventDefault();void salvar()}}>
      <fieldset disabled={ocupado} style={{border:0,padding:0,minWidth:0}}>
      {copiar?<><p>A cópia preserva critérios e amostragem. Documento, vigência e aprovação ficam em aberto.</p>
        <label>Nova versão<input required value={versao} onChange={e=>setVersao(e.target.value)}/></label></>:
        !modelo?(!erro && <p role="status">Carregando critérios…</p>):<>
          <p>Salve apenas após conferir os valores com a instrução de trabalho. A edição exige nova conferência antes da publicação.</p>
          {Array.isArray(modelo.extracao_ia?.avisos_revisao) && modelo.extracao_ia.avisos_revisao.map((a,i)=><p key={i} className="alert error">Conferir · {String(a)}</p>)}
          {podeEnviar && <fieldset disabled={!!pendentes.length} style={{marginBlock:12}}>
            <legend>Documento da nova revisão</legend>
            <p>Salve as alterações antes de anexar. Encaminhar mantém os critérios conferidos e não publica a revisão.</p>
            <label>Arquivo Word ou PDF<input type="file" accept=".docx,.pdf" onChange={e=>anexar(e.target.files?.[0]??null)}/></label>
            <label>Início da vigência<input type="date" value={vigencia} onChange={e=>definirVigencia(e.target.value)}/></label>
            <button type="button" className="secondary" disabled={!arquivo || !vigencia || ocupado} onClick={encaminhar}>Encaminhar para revisão</button>
          </fieldset>}
          <fieldset disabled={!!arquivo} style={{border:0,padding:0,minWidth:0}}>
          {secoes.map(({grupo,titulo,campos})=><section key={grupo}>
            <h3>{titulo} ({modelo[grupo].length})</h3>
            {modelo[grupo].map((item,i)=>{
              const chave=grupo+':'+item.id
              return <fieldset key={chave} className="form-grid" style={{marginBlock:12,minWidth:0}}>
                <legend>{titulo} · {i+1}</legend>
                {Object.entries(campos).map(([nome,label])=>{
                  const original=String(item[nome]??'')
                  const valor=edicoes[chave]?.campos[nome]??original
                  const numerico=['minimo','alvo','maximo'].includes(nome)
                  function mudar(v:string){
                    setEdicoes(atual=>{
                      const proximo={...atual}
                      const campos={...atual[chave]?.campos}
                      if(v===original)delete campos[nome]
                      else campos[nome]=v
                      if(Object.keys(campos).length)proximo[chave]={grupo,id:item.id,campos}
                      else delete proximo[chave]
                      return proximo
                    })
                  }
                  return <label key={nome}>{label}
                    {nome==='classificacao_sugerida'?<select value={valor} onChange={e=>mudar(e.target.value)}>
                      <option value="">Não definida</option><option value="critico">Crítico</option><option value="grave">Grave</option><option value="toleravel">Tolerável</option>
                    </select>:numerico?<input inputMode="decimal" value={valor} onChange={e=>mudar(e.target.value)}/>:
                    <textarea rows={2} required={['nome','requisito'].includes(nome)} value={valor} onChange={e=>mudar(e.target.value)}/>}
                  </label>
                })}
              </fieldset>
            })}
          </section>)}
          </fieldset>
        </>}
      </fieldset>
      <div style={{position:'sticky',bottom:0,background:'white',paddingBlock:10}}>
        {erro && <p role="alert">{erro}</p>}
        <div className="actions">
          <button type="button" className="secondary" disabled={ocupado} onClick={cancelar}>Cancelar</button>
          <button type="submit" className="primary" disabled={ocupado || (copiar?!versao.trim() || versao.trim()===it.versao:!pendentes.length)}>
            {ocupado?'Salvando…':copiar?'Criar rascunho':'Salvar critérios'}
          </button>
        </div>
      </div>
    </form>
  </dialog>
}
