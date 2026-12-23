-- Reverter apenas os bloqueios desta migration. Nenhuma alteração de dados.
begin;
drop trigger sgq_guardar_conteudo_it on public.it_checklist;
drop trigger sgq_guardar_conteudo_it on public.it_parametros_dimensionais;
drop trigger sgq_guardar_conteudo_it on public.it_testes_especiais;
drop trigger sgq_guardar_versao_it on public.it_versoes;
drop function private.sgq_guardar_conteudo_it();
drop function private.sgq_guardar_versao_it();
drop trigger sgq_guardar_identidade_it on public.instrucoes_trabalho;
drop function private.sgq_guardar_identidade_it();
-- Preservar a coluna de controle sem uso. Reverter a API junto com estes bloqueios.
commit;
