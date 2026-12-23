-- Somente no banco efêmero do CI.
create table public.instrucoes_trabalho(id int primary key, codigo text, titulo text);
insert into public.instrucoes_trabalho values (1,'QA','Teste');
create table public.it_versoes(
 id uuid primary key, instrucao_trabalho_id int references public.instrucoes_trabalho on delete cascade default 1,
 status text not null, versao text, revisado_por uuid, revisado_em timestamptz, leitura_ia_status text
);
insert into public.it_versoes(id,status) values ('00000000-0000-4000-8000-000000000001','publicada');
create table public.it_checklist(id int primary key, it_versao_id uuid references public.it_versoes on delete cascade, ativo boolean default true);
insert into public.it_checklist(id,it_versao_id) select 1,id from public.it_versoes;
create table public.it_parametros_dimensionais(id int primary key, it_versao_id uuid references public.it_versoes on delete cascade, ativo boolean default true);
insert into public.it_parametros_dimensionais(id,it_versao_id) select 1,id from public.it_versoes;
create table public.it_testes_especiais(id int primary key, it_versao_id uuid references public.it_versoes on delete cascade, ativo boolean default true);
insert into public.it_testes_especiais(id,it_versao_id) select 1,id from public.it_versoes;
\ir ../../../supabase/migrations/20261223170000_sgq_proteger_it.sql
create function public.qa_bloqueio(cmd text) returns void language plpgsql as $$
begin
  execute cmd;
  raise exception 'QC_FAIL: comando aceito %',cmd;
exception when insufficient_privilege then
  if sqlerrm like 'permission denied%' then raise; end if;
end $$;
grant select,insert,update,delete on public.instrucoes_trabalho,public.it_versoes,public.it_checklist,public.it_parametros_dimensionais,public.it_testes_especiais to authenticated;
set role authenticated;
select set_config('sgq_test.role','inspetor',false);
do $$
declare
 a uuid := '00000000-0000-4000-8000-000000000001';
 b uuid := gen_random_uuid();
 c uuid := gen_random_uuid();
 t text;
 marcador uuid;
begin
 insert into public.it_versoes(id,status) values(b,'rascunho'),(c,'rascunho');
 perform public.qa_bloqueio('delete from public.instrucoes_trabalho');
 perform public.qa_bloqueio('update public.instrucoes_trabalho set titulo=''outro''');
 perform public.qa_bloqueio('update public.it_versoes set versao=''outra'' where status=''publicada''');
 perform public.qa_bloqueio('insert into public.it_versoes(id,status) values(gen_random_uuid(),''publicada'')');
 update public.it_versoes set status='em_revisao' where id=b;
 select controle_revisao into strict marcador from public.it_versoes where id=b;
 foreach t in array array['it_checklist','it_parametros_dimensionais','it_testes_especiais'] loop
  execute format('insert into public.%I(id,it_versao_id) values (2,%L)',t,b);
  perform public.qa_bloqueio(format('insert into public.%I(id,it_versao_id) values(3,%L)',t,a));
  perform public.qa_bloqueio(format('update public.%I set ativo=false where id=1',t));
  perform public.qa_bloqueio(format('delete from public.%I where id=1',t));
  perform public.qa_bloqueio(format('update public.%I set it_versao_id=%L where id=1',t,b));
  perform public.qa_bloqueio(format('update public.%I set it_versao_id=%L where id=2',t,a));
 end loop;
 perform public.qa_bloqueio(format('update public.it_versoes set status=''publicada'',leitura_ia_status=''publicada'',revisado_por=auth.uid() where id=%L',b));
 perform public.qa_bloqueio(format('update public.it_versoes set status=''publicada'',leitura_ia_status=''publicada'',revisado_por=auth.uid(),confirmacao_revisao=controle_revisao where id=%L',b));
 perform set_config('sgq_test.role','gestor',false);
 perform public.qa_bloqueio(format('update public.it_versoes set status=''publicada'',leitura_ia_status=''publicada'',revisado_por=auth.uid() where id=%L',b));
 perform public.qa_bloqueio(format('update public.it_versoes set status=''publicada'',leitura_ia_status=''publicada'',revisado_por=auth.uid(),confirmacao_revisao=%L where id=%L',marcador,b));
 update public.it_versoes set status='publicada',leitura_ia_status='publicada',revisado_por=auth.uid(),confirmacao_revisao=marcador where id=b and controle_revisao=marcador;
 if found then raise exception 'QC_FAIL: aprovação desatualizada'; end if;
 select controle_revisao into strict marcador from public.it_versoes where id=b;
 update public.it_versoes set status='publicada',leitura_ia_status='publicada',revisado_por=auth.uid(),confirmacao_revisao=marcador where id=b and controle_revisao=marcador;
 if not found then raise exception 'QC_FAIL: publicação'; end if;
 if exists(select 1 from public.it_versoes where id=b and (confirmacao_revisao is not null or revisado_em is null)) then raise exception 'QC_FAIL: metadados da revisão'; end if;
 perform public.qa_bloqueio(format('update public.it_versoes set revisado_em=now() where id=%L',b));
 perform public.qa_bloqueio(format('update public.it_versoes set status=''obsoleta'',versao=''3'' where id=%L',b));
 update public.it_versoes set status='obsoleta' where id=b;
 perform public.qa_bloqueio('delete from public.it_checklist where id=2');
 perform public.qa_bloqueio(format('delete from public.it_versoes where id=%L',b));
 delete from public.it_versoes where id=c;
 if exists(select 1 from public.it_versoes where id=a and revisado_em is not null) then raise exception 'QC_FAIL: histórico'; end if;
 raise notice 'SGQ_IT_PROTECTION_PASS';
end $$;
reset role;
\ir ../../../supabase/rollback/20261223170000_sgq_proteger_it.sql
update public.it_checklist set ativo=false where id=1;
\ir ../../../supabase/migrations/20261223170000_sgq_proteger_it.sql
set role authenticated;
select public.qa_bloqueio('update public.it_checklist set ativo=true where id=1');
reset role;
select 'SGQ_IT_REAPPLY_PASS' as result;

\ir revisions_it.sql
