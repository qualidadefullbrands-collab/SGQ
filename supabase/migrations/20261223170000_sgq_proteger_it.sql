-- Aplicar somente após homologação. Não corrige nem regrava versões antigas.
begin;
alter table public.it_versoes add column if not exists controle_revisao uuid,
  add column if not exists confirmacao_revisao uuid;
-- Campo transitório de entrada. A confirmação nunca fica disponível para reuso.
-- Versões históricas permanecem sem marcador. Uma nova escrita gera o primeiro.
create function private.sgq_guardar_identidade_it() returns trigger
language plpgsql security definer set search_path = pg_catalog as $$
begin
  if (old.codigo,old.titulo) is distinct from (new.codigo,new.titulo) then
    if exists(select 1 from public.it_versoes where instrucao_trabalho_id=old.id
              and status in ('publicada','obsoleta')) then
      raise exception 'Código e título vinculados a uma versão protegida.' using errcode='42501';
    end if;
    update public.it_versoes set controle_revisao=gen_random_uuid()
      where instrucao_trabalho_id=old.id;
  end if;
  return new;
end $$;
revoke all on function private.sgq_guardar_identidade_it() from public, anon, authenticated;
create trigger sgq_guardar_identidade_it before update of codigo,titulo on public.instrucoes_trabalho
for each row execute function private.sgq_guardar_identidade_it();

create function private.sgq_guardar_versao_it() returns trigger
language plpgsql security invoker set search_path = pg_catalog as $$
begin
  if tg_op <> 'INSERT' then
    if old.status in ('publicada','obsoleta') then
      if tg_op = 'UPDATE' and old.status = 'publicada' and new.status = 'obsoleta'
         and (to_jsonb(new) - 'status') = (to_jsonb(old) - 'status')
         and private.current_sgq_role() in ('administrador','gestor') then
        return new;
      end if;
      raise exception 'Versão protegida. Cadastre uma nova revisão.' using errcode='42501';
    end if;
    if tg_op = 'DELETE' then return old; end if;
  end if;
  if new.status in ('publicada','obsoleta') then
    if tg_op <> 'UPDATE' or old.status is distinct from 'em_revisao'
       or new.status <> 'publicada'
       or coalesce(private.current_sgq_role(),'') not in ('administrador','gestor')
       or old.controle_revisao is null or new.confirmacao_revisao is distinct from old.controle_revisao
       or auth.uid() is null or new.revisado_por is distinct from auth.uid()
       or new.leitura_ia_status is distinct from 'publicada'
       or (to_jsonb(new) - array['confirmacao_revisao','status','leitura_ia_status','revisado_por','revisado_em'])
          <> (to_jsonb(old) - array['confirmacao_revisao','status','leitura_ia_status','revisado_por','revisado_em']) then
      raise exception 'Publicação exige revisão e responsável autorizado.' using errcode='42501';
    end if;
    new.revisado_em := statement_timestamp();
  else
    new.controle_revisao := gen_random_uuid();
  end if;
  new.confirmacao_revisao := null;
  return new;
end $$;

-- Serializar alterações de conteúdo e publicação na mesma versão.
-- SECURITY DEFINER permite enxergar a versão mesmo com RLS e bloquear a linha.
create function private.sgq_guardar_conteudo_it() returns trigger
language plpgsql security definer set search_path = pg_catalog as $$
declare
  origem uuid;
  destino uuid;
  estado text;
begin
  if tg_op <> 'INSERT' then origem := old.it_versao_id; end if;
  if tg_op <> 'DELETE' then destino := new.it_versao_id; end if;
  for estado in select status from public.it_versoes
    where id in (origem,destino) order by id for update
  loop
    if estado in ('publicada','obsoleta') then
      raise exception 'Conteúdo de IT protegido. Cadastre uma nova revisão.' using errcode='42501';
    end if;
  end loop;
  update public.it_versoes set controle_revisao=gen_random_uuid() where id in (origem,destino);
  if tg_op = 'DELETE' then return old; end if;
  return new;
end $$;

revoke all on function private.sgq_guardar_conteudo_it() from public, anon, authenticated;
revoke all on function private.sgq_guardar_versao_it() from public, anon, authenticated;
create trigger sgq_guardar_versao_it before insert or update or delete on public.it_versoes
for each row execute function private.sgq_guardar_versao_it();
create trigger sgq_guardar_conteudo_it before insert or update or delete on public.it_checklist
for each row execute function private.sgq_guardar_conteudo_it();
create trigger sgq_guardar_conteudo_it before insert or update or delete on public.it_parametros_dimensionais
for each row execute function private.sgq_guardar_conteudo_it();
create trigger sgq_guardar_conteudo_it before insert or update or delete on public.it_testes_especiais
for each row execute function private.sgq_guardar_conteudo_it();
commit;
