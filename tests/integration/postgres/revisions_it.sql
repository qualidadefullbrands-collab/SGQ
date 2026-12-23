-- Somente banco efêmero do CI, após reaplicação da proteção.
alter table public.it_versoes alter column id set default gen_random_uuid(),
 add unique(instrucao_trabalho_id,versao), add column arquivo_storage_path text,
 add column nivel_inspecao_padrao text, add column regime_inspecao_padrao text default 'normal',
 add column tipo_plano_padrao text default 'simples', add column nqa_critico numeric default 0,
 add column nqa_grave numeric, add column nqa_toleravel numeric;
do $fixture$
declare tabela text;
begin
 foreach tabela in array array['it_checklist','it_parametros_dimensionais','it_testes_especiais'] loop
  execute format('alter table public.%I alter column id type uuid using gen_random_uuid()',tabela);
  execute format('alter table public.%I alter column id set default gen_random_uuid(),
    add column ordem integer not null default 1, add unique(it_versao_id,ordem)',tabela);
 end loop;
end $fixture$;
alter table public.it_checklist add column grupo text, add column requisito text not null default 'Base',
 add column instrucao text, add column classificacao_sugerida text,
 add column compartilhado_no_grupo boolean not null default false;
alter table public.it_parametros_dimensionais add column nome text not null default 'Largura',
 add column unidade text, add column minimo numeric default 0, add column alvo numeric default 1.1234567890123456789,
 add column maximo numeric default 2, add column observacao text, add column tipo_referencia text default 'interno';
alter table public.it_testes_especiais add column nome text not null default 'Vedação',
 add column procedimento text, add column criterio_aprovacao text, add column destrutivo boolean default false;
\ir ../../../supabase/migrations/20261223180000_sgq_revisoes.sql

begin;
set local role authenticated;
do $qa$
declare
 fonte uuid; destino uuid; outra uuid; checklist uuid; medida uuid; teste uuid;
 anterior uuid; atual uuid; lote jsonb; perfil text;
begin
 select id into strict fonte from public.it_versoes where status='obsoleta';
 foreach perfil in array array['consulta','inspetor'] loop
  perform set_config('sgq_test.role',perfil,true);
  perform public.qa_bloqueio(format('select public.sgq_clonar_it(%L,''QA'')',fonte));
  perform public.qa_bloqueio(format('select public.sgq_editar_it(%L,null,''[]'')',fonte));
 end loop;
 perform set_config('sgq_test.role','gestor',true);
 destino:=public.sgq_clonar_it(fonte,' QA ');
 outra:=public.sgq_clonar_it((select id from public.it_versoes where status='publicada'),'QA2');
 if not exists(select 1 from public.it_checklist where it_versao_id=outra and not ativo)
 then raise exception 'QC_FAIL: inativo'; end if;
 select controle_revisao into strict anterior from public.it_versoes
 where id=destino and origem_revisao_id=fonte and autor_revisao_id=auth.uid() and versao='QA'
 and status='rascunho' and leitura_ia_status='nao_iniciada' and arquivo_storage_path is null
 and revisado_por is null and revisado_em is null and nqa_critico=0;
 begin
  perform public.sgq_clonar_it(fonte,'QA');
  raise exception 'QC_FAIL: duplicada';
 exception when unique_violation then null; end;
 begin
  perform public.sgq_clonar_it(destino,'QA3');
  raise exception 'QC_FAIL: origem rascunho';
 exception when invalid_parameter_value then null; end;
 begin
  update public.it_versoes set status='em_revisao' where id=destino;
  raise exception 'QC_FAIL: sem documento';
 exception when check_violation then null; end;
 perform public.qa_bloqueio(format('update public.it_versoes set origem_revisao_id=null where id=%L',destino));
 select id into strict checklist from public.it_checklist where it_versao_id=destino and ativo and not compartilhado_no_grupo;
 select id into strict medida from public.it_parametros_dimensionais where it_versao_id=destino and minimo=0;
 select id into strict teste from public.it_testes_especiais where it_versao_id=destino and not destrutivo;
 lote:=jsonb_build_array(
  jsonb_build_object('grupo','checklist','id',checklist,'campos','{"requisito":" Novo "}'::jsonb),
  jsonb_build_object('grupo','dimensionais','id',medida,'campos','{"maximo":"3,00"}'::jsonb),
  jsonb_build_object('grupo','testes','id',teste,'campos','{"procedimento":"Ensaio"}'::jsonb));
 begin
  perform public.sgq_editar_it(destino,anterior,lote||lote);
  raise exception 'QC_FAIL: duplicado';
 exception when invalid_parameter_value then null; end;
 begin
  perform public.sgq_editar_it(destino,anterior,jsonb_set(lote,'{0,campos,requisito}','{}'));
  raise exception 'QC_FAIL: tipo';
 exception when invalid_parameter_value then null; end;
 begin
  perform public.sgq_editar_it(destino,anterior,jsonb_set(lote,'{1,campos,maximo}','-1'));
  raise exception 'QC_FAIL: intervalo';
 exception when invalid_parameter_value then null; end;
 if not exists(select 1 from public.it_checklist where id=checklist and requisito='Base')
 or not exists(select 1 from public.it_versoes where id=destino and controle_revisao=anterior)
 then raise exception 'QC_FAIL: lote parcial'; end if;
 begin
  perform public.sgq_editar_it(destino,anterior,jsonb_set(lote,'{0,id}',
    (select to_jsonb(id) from public.it_checklist where it_versao_id=fonte)));
  raise exception 'QC_FAIL: critério de outra versão';
 exception when invalid_parameter_value then null; end;
 perform set_config('sgq_test.role','administrador',true);
 atual:=public.sgq_editar_it(destino,anterior,lote);
 if atual is null or atual=anterior
 or not exists(select 1 from public.it_versoes where id=destino and controle_revisao=atual)
 or not exists(select 1 from public.it_checklist where id=checklist and requisito='Novo')
 or not exists(select 1 from public.it_parametros_dimensionais where id=medida and maximo=3
    and alvo=1.1234567890123456789 and tipo_referencia='interno')
 or not exists(select 1 from public.it_testes_especiais where id=teste and procedimento='Ensaio')
 or not exists(select 1 from public.it_checklist where it_versao_id=fonte and requisito='Base')
 then raise exception 'QC_FAIL: isolamento e edição'; end if;
 begin
  perform public.sgq_editar_it(destino,anterior,lote);
  raise exception 'QC_FAIL: marcador antigo';
 exception when serialization_failure then null; end;
end $qa$;
rollback;
select 'SGQ_IT_REVISIONS_PASS' as result;
