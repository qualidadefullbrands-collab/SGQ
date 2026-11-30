import {useEffect,useRef,useState} from 'react'
import {apiPost,authClient} from '../lib/supabase'
const MIME='application/vnd.openxmlformats-officedocument.wordprocessingml.document'
type Props={userId:string;canManage:boolean;onSaved:()=>void}
export default function OfficialWordWorkspace({userId,canManage,onSaved}:Props){
 const frame=useRef<HTMLIFrameElement>(null)
 const pending=useRef(false)
 const savedCallback=useRef(onSaved)
 savedCallback.current=onSaved
 const [notice,setNotice]=useState('')
 useEffect(()=>{
  let alive=true
  async function receive(event:MessageEvent){
   if(event.origin!==window.location.origin||event.source!==frame.current?.contentWindow||event.data?.type!=='sgq-save-it-draft'||!canManage||!userId||pending.current)return
   const m=event.data,metadata=m.metadata,file=m.file
   const reply=(ok:boolean,message:string)=>{if(alive){setNotice(message);frame.current?.contentWindow?.postMessage({type:'sgq-save-it-result',ok,message},window.location.origin)}}
   if(!metadata||!(file instanceof Blob)||file.size<1||file.size>8_000_000||file.type!==MIME||
      !['code','title','version'].every(k=>typeof metadata[k]==='string'&&metadata[k].trim()&&metadata[k].length<=250)){
    reply(false,'Modelo inválido. Confira código, título e versão.');return
   }
   const session=await authClient.auth.getUser()
   if(!alive)return
   if(session.error||session.data.user?.id!==userId){reply(false,'Sessão expirada. Entre novamente.');return}
   if(pending.current)return
   pending.current=true;setNotice('Salvando rascunho no acervo oficial…')
   try{
    const path='modelos-v2/'+userId+'/'+crypto.randomUUID()+'.docx'
    const bucket=authClient.storage.from('it-documentos')
    const uploaded=await bucket.upload(path,file,{contentType:MIME,upsert:false})
    if(uploaded.error)throw Error(uploaded.error.message)
    const response=await apiPost<{id:string;status:string}>('/api/its/cadastrar',{
      codigo:metadata.code.trim(),titulo:metadata.title.trim(),versao:metadata.version.trim(),
      vigencia:/^\d{4}-\d{2}-\d{2}$/.test(metadata.effective||'')?metadata.effective:null,
      arquivoNome:metadata.code.trim()+' - '+metadata.version.trim()+'.docx',
      arquivoStoragePath:path,arquivoMime:MIME,somenteRascunho:true
    })
    if(response.error||response.data?.status!=='rascunho')throw Error(response.error?.message||'Cadastro não confirmado. Confira a biblioteca antes de reenviar.')
    reply(true,'IT cadastrada como rascunho. Abra Novos modelos para revisar e publicar.')
    savedCallback.current()
   }catch(e){reply(false,e instanceof Error?e.message:'Não foi possível cadastrar a IT.')}
   finally{pending.current=false}
  }
  window.addEventListener('message',receive)
  return()=>{alive=false;window.removeEventListener('message',receive)}
 },[userId,canManage])
 if(!canManage)return <p>Sem permissão para gerenciar instruções técnicas.</p>
 return <section className="panel section-card" aria-label="Editor de modelos e laudos Word">
  {notice&&<p role="status">{notice}</p>}
  <iframe ref={frame} title="Editor Word do SGQ" src="/editor-word/index.html" style={{width:'100%',height:'78vh',minHeight:550,border:0}}/>
 </section>
}
