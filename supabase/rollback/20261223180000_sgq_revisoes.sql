-- Executar antes de reverter a proteção, com o aplicativo suspenso.
begin;
lock table public.it_versoes in access exclusive mode;
do $$
begin
 if exists(select 1 from public.it_versoes where origem_revisao_id is not null) then
   raise exception 'Existem revisões derivadas. Preserve a proteção de origem e revise a reversão.';
 end if;
end $$;
drop function public.sgq_editar_it(uuid,uuid,jsonb);
drop function public.sgq_clonar_it(uuid,text);
drop trigger sgq_origem_revisao on public.it_versoes;
drop function private.sgq_origem_revisao();
-- Preservar colunas para reaplicação. Nenhum registro é removido.
commit;
