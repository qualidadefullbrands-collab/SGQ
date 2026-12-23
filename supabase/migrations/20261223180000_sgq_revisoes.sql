begin;
alter table public.it_versoes add column if not exists origem_revisao_id uuid references public.it_versoes(id),
  add column if not exists autor_revisao_id uuid;
create function private.sgq_origem_revisao() returns trigger
language plpgsql security invoker set search_path=pg_catalog as $$
begin
 if tg_op='UPDATE' and (old.origem_revisao_id,old.autor_revisao_id) is distinct from
    (new.origem_revisao_id,new.autor_revisao_id) then
    raise exception 'Origem imutável' using errcode='42501';
 end if;
 if new.origem_revisao_id is not null then
   if coalesce(private.current_sgq_role(),'') not in ('administrador','gestor')
      or auth.uid() is null then raise exception 'Perfil sem autorização' using errcode='42501'; end if;
   if tg_op='INSERT' then
     new.autor_revisao_id:=auth.uid();
     if not exists(select 1 from public.it_versoes v where v.id=new.origem_revisao_id
         and v.instrucao_trabalho_id=new.instrucao_trabalho_id and v.status in ('publicada','obsoleta')) then
       raise exception 'Origem inválida' using errcode='23514';
     end if;
   elsif old.instrucao_trabalho_id is distinct from new.instrucao_trabalho_id then
     raise exception 'IT de origem imutável' using errcode='42501';
   end if;
   if new.status<>'rascunho' and nullif(btrim(new.arquivo_storage_path),'') is null then
     raise exception 'Documento da revisão ausente' using errcode='23514';
   end if;
 end if;
 return new;
end $$;
create trigger sgq_origem_revisao before insert or update on public.it_versoes
 for each row execute function private.sgq_origem_revisao();

create function public.sgq_clonar_it(p_id uuid,p_versao text) returns uuid
language plpgsql security invoker set search_path=pg_catalog as $$
declare destino uuid;
begin
 if auth.uid() is null or coalesce(private.current_sgq_role(),'') not in ('gestor','administrador') then
   raise exception 'Perfil sem autorização' using errcode='42501';
 end if;
 if nullif(btrim(p_versao),'') is null then raise exception 'Versão obrigatória' using errcode='22023'; end if;
 insert into public.it_versoes(instrucao_trabalho_id,versao,status,origem_revisao_id,leitura_ia_status,
    nivel_inspecao_padrao,regime_inspecao_padrao,tipo_plano_padrao,nqa_critico,nqa_grave,nqa_toleravel)
 select instrucao_trabalho_id,btrim(p_versao),'rascunho',id,'nao_iniciada',
    nivel_inspecao_padrao,regime_inspecao_padrao,tipo_plano_padrao,nqa_critico,nqa_grave,nqa_toleravel
 from public.it_versoes where id=p_id and status in ('publicada','obsoleta')
 returning id into destino;
 if destino is null then raise exception 'Origem inválida' using errcode='22023'; end if;
 insert into public.it_checklist(it_versao_id,ordem,ativo,grupo,requisito,instrucao,classificacao_sugerida,compartilhado_no_grupo)
 select destino,ordem,ativo,grupo,requisito,instrucao,classificacao_sugerida,compartilhado_no_grupo from public.it_checklist where it_versao_id=p_id;
 insert into public.it_parametros_dimensionais(it_versao_id,ordem,ativo,nome,unidade,minimo,alvo,maximo,observacao,tipo_referencia)
 select destino,ordem,ativo,nome,unidade,minimo,alvo,maximo,observacao,tipo_referencia from public.it_parametros_dimensionais where it_versao_id=p_id;
 insert into public.it_testes_especiais(it_versao_id,ordem,ativo,nome,procedimento,criterio_aprovacao,destrutivo)
 select destino,ordem,ativo,nome,procedimento,criterio_aprovacao,destrutivo from public.it_testes_especiais where it_versao_id=p_id;
 return destino;
end $$;

-- Alterar somente campos explícitos, mantendo números exatos e valores não exibidos.
create function public.sgq_editar_it(p_id uuid,p_controle uuid,p_itens jsonb) returns uuid
language plpgsql security invoker set search_path=pg_catalog as $$
declare item jsonb; chave uuid; controle uuid; dados jsonb;
begin
 if auth.uid() is null or coalesce(private.current_sgq_role(),'') not in ('gestor','administrador') then
   raise exception 'Perfil sem autorização' using errcode='42501';
 end if;
 select controle_revisao into controle from public.it_versoes where id=p_id and status in ('rascunho','em_revisao')
   and leitura_ia_status not in ('processando','aguardando') for update;
 if not found or controle is null or controle is distinct from p_controle then
   raise exception 'Revisão desatualizada' using errcode='40001';
 end if;
 if jsonb_typeof(p_itens) is distinct from 'array' or jsonb_array_length(p_itens)=0 then
   raise exception 'Sem alterações' using errcode='22023';
 end if;
 if exists(select 1 from jsonb_array_elements(p_itens) a
           group by a->>'grupo',(a->>'id')::uuid having count(*)>1) then
   raise exception 'Critério duplicado' using errcode='22023';
 end if;
 for item in select value from jsonb_array_elements(p_itens) loop
   chave:=(item->>'id')::uuid;
   dados:=item->'campos';
   if jsonb_typeof(dados) is distinct from 'object' or dados='{}'::jsonb then
     raise exception 'Campos inválidos' using errcode='22023';
   end if;
   if exists(select 1 from jsonb_each(dados) e
       where jsonb_typeof(e.value) not in ('string','null')
       and not (e.key in ('minimo','alvo','maximo') and jsonb_typeof(e.value)='number')) then
     raise exception 'Valor inválido' using errcode='22023';
   end if;
   case item->>'grupo'
   when 'checklist' then
     if dados - array['requisito','instrucao','classificacao_sugerida'] <> '{}'::jsonb then raise exception 'Campo inválido' using errcode='22023'; end if;
     update public.it_checklist as t set
       requisito=case when dados?'requisito' then nullif(btrim(dados->>'requisito'),'') else t.requisito end,
       instrucao=case when dados?'instrucao' then nullif(btrim(dados->>'instrucao'),'') else t.instrucao end,
       classificacao_sugerida=case when dados?'classificacao_sugerida' then nullif(btrim(dados->>'classificacao_sugerida'),'') else t.classificacao_sugerida end
     where id=chave and it_versao_id=p_id and ativo;
     if not found then raise exception 'Critério inválido' using errcode='22023'; end if;

   when 'dimensionais' then
     if dados - array['nome','unidade','minimo','alvo','maximo','observacao'] <> '{}'::jsonb then raise exception 'Campo inválido' using errcode='22023'; end if;
     update public.it_parametros_dimensionais as t set
       nome=case when dados?'nome' then nullif(btrim(dados->>'nome'),'') else t.nome end,
       unidade=case when dados?'unidade' then nullif(btrim(dados->>'unidade'),'') else t.unidade end,
       minimo=case when dados?'minimo' then replace(nullif(btrim(dados->>'minimo'),''),',','.')::numeric else t.minimo end,
       alvo=case when dados?'alvo' then replace(nullif(btrim(dados->>'alvo'),''),',','.')::numeric else t.alvo end,
       maximo=case when dados?'maximo' then replace(nullif(btrim(dados->>'maximo'),''),',','.')::numeric else t.maximo end,
       observacao=case when dados?'observacao' then nullif(btrim(dados->>'observacao'),'') else t.observacao end
     where id=chave and it_versao_id=p_id and ativo;
     if not found then raise exception 'Critério inválido' using errcode='22023'; end if;
     if exists(select 1 from public.it_parametros_dimensionais where id=chave and
       (minimo>maximo or alvo<minimo or alvo>maximo or
       'NaN'::numeric=any(array[minimo,alvo,maximo]) or 'Infinity'::numeric=any(array[minimo,alvo,maximo])
       or '-Infinity'::numeric=any(array[minimo,alvo,maximo]))) then raise exception 'Limites inválidos' using errcode='22023'; end if;
   when 'testes' then
     if dados - array['nome','procedimento','criterio_aprovacao'] <> '{}'::jsonb then raise exception 'Campo inválido' using errcode='22023'; end if;
     update public.it_testes_especiais as t set
       nome=case when dados?'nome' then nullif(btrim(dados->>'nome'),'') else t.nome end,
       procedimento=case when dados?'procedimento' then nullif(btrim(dados->>'procedimento'),'') else t.procedimento end,
       criterio_aprovacao=case when dados?'criterio_aprovacao' then nullif(btrim(dados->>'criterio_aprovacao'),'') else t.criterio_aprovacao end
     where id=chave and it_versao_id=p_id and ativo;
     if not found then raise exception 'Critério inválido' using errcode='22023'; end if;

   else raise exception 'Grupo inválido' using errcode='22023';
   end case;
 end loop;
 select controle_revisao into controle from public.it_versoes where id=p_id;
 return controle;
end $$;
revoke all on function public.sgq_clonar_it(uuid,text),public.sgq_editar_it(uuid,uuid,jsonb) from public,anon;
grant execute on function public.sgq_clonar_it(uuid,text),public.sgq_editar_it(uuid,uuid,jsonb) to authenticated;
commit;
