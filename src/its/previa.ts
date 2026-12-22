export type Campo = { chave: string; titulo: string; detalhe: string; numero: boolean }

function texto(v: unknown) {
  return typeof v === 'string' ? v.trim() : ''
}

// Modelo transitório da prévia. A API continua responsável pelo resultado oficial.
export function montarPrevia(versao: string, dados: Record<string, unknown>) {
  if (!versao.trim()) throw Error('Versão ausente.')
  const campos: Campo[] = []
  const avisos: string[] = []
  const extracao = dados.extracao_ia as { avisos_revisao?: unknown } | null
  const alertas = extracao?.avisos_revisao
  if (alertas != null && !Array.isArray(alertas)) throw Error('Avisos inválidos.')
  for (const aviso of alertas ?? []) avisos.push(texto(aviso) || 'Aviso de revisão ilegível.')
  const ids = new Set<string>()
  for (const grupo of ['checklist', 'dimensionais', 'testes']) {
    const itens = dados[grupo]
    if (!Array.isArray(itens)) throw Error('Estrutura incompleta. Verifique ' + grupo + '.')
    for (const item of itens) {
      const id = texto(item?.id)
      const chave = JSON.stringify([versao, grupo, id])
      if (!id || ids.has(chave)) throw Error('Identificador ausente ou repetido em ' + grupo + '.')
      ids.add(chave)
      const numero = grupo === 'dimensionais'
      const titulo = texto(grupo === 'checklist' ? item.requisito : item.nome)
      if (!titulo) throw Error('Critério sem nome em ' + grupo + '.')
      const unidade = numero ? texto(item.unidade) : ''
      if (numero && !unidade) avisos.push('Conferir unidade de ' + titulo)
      const detalhe = texto(grupo === 'checklist' ? item.instrucao : numero ? item.observacao : item.procedimento)
      campos.push({ chave, titulo: titulo + (unidade ? ' (' + unidade + ')' : ''), detalhe, numero })
    }
  }
  if (!campos.length) throw Error('Sem critérios para simular.')
  return { campos, avisos }
}

export function preenchido(campo: Campo, valor = '') {
  if (!campo.numero) return valor === 'C' || valor === 'NC'
  return /^[-+]?\d+(?:[.,]\d+)?$/.test(valor.trim()) && Number.isFinite(Number(valor.replace(',', '.')))
}
