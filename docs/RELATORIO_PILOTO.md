# Relatório do piloto: fluxo econômico de tokens no BAST Social Publisher

Data: 09/12/2026. Ambiente: homologação (cópias dos dados). Nada foi ativado em produção.

## Contexto

O BAST Social Publisher é um sistema local (.NET 10, Windows) que transforma lives de games (GTA VI, canal "Bast",
público brasileiro) em vídeos para publicar. Um pipeline faz a análise automática da gravação (quadros, transcrição,
eventos de áudio, câmera) e chama o Claude em tarefas agendadas para as etapas que precisam de julgamento:

- **Seleção**: escolher os trechos do vídeo horizontal, o teaser, os cortes verticais (modelo "gancho → volta no tempo
  → payoff"), legendas, webcam oculta, voz abaixada e o momento da thumbnail. Sai um `plano_edicao.json`.
- **Thumbnail**: montar a capa (padrão BAST_THUMBNAIL_V1: cena real grande, rosto do criador no canto, 2 a 5 palavras
  com uma em amarelo). Antes era feita no Canva pelo conector.
- **Revisão visual**: conferir os arquivos finais antes da aprovação humana.

O objetivo foi gastar menos tokens do Claude nessas etapas sem perder o padrão aprovado de cortes, legendas e capas.

## O que mudou no fluxo econômico

1. **Pacote de edição**: em vez de o Claude abrir as folhas de quadros da live, o sistema gera localmente um resumo
   cronológico em texto, uma imagem panorama (48 quadros da live inteira), 12 momentos candidatos com antes, durante e
   depois, uma lista reserva em texto e IDs estáveis para cada fala (S0001, W000001). O Claude pede mais contexto por
   ID ou intervalo só quando precisa.
2. **Decisões curtas**: o Claude grava só as decisões (`decisoes_edicao.json`, com referências por ID). Um script local
   completa o plano (tempos, legendas literais da transcrição) e confere tudo. Erros voltam por campo.
3. **Capa local**: o Claude escolhe quadro, recorte e frase; recorte nítido, remoção de fundo (rembg com BiRefNet) e
   composição (Sharp) são locais. O Canva fica como alternativa.
4. **Reaproveitamento da revisão visual**: arquivo idêntico (SHA-256), mesmos critérios e plano sem mudança relevante
   reaproveita o parecer anterior.
5. **Despachante**: só abre uma sessão do Claude quando há trabalho. Antes, as tarefas agendadas abriam sessão a cada
   15 minutos mesmo sem trabalho.

Tudo fica atrás de três chaves (`ProductionEconomyEditing`, `ProductionEconomyThumbnails`, `ProductionEconomyQaReuse`),
desligadas por padrão. Os prompts antigos continuam intactos.

## Como foi medido

Sessões reais do Claude Code (mesmo modelo das tarefas de produção), rodadas em homologação sobre 4 gravações que já
tinham plano aprovado pelo criador. Tokens contados pelo transcript de cada sessão, com a mesma conta da linha de base.
"Antes" vem das sessões reais das tarefas agendadas; só a gravação f1e0f21a tem sessão "antes" registrada.

## Economia medida

| Vídeo e etapa | Chamadas | Imagens abertas | Tokens de saída | Cache lido | Cache criado | Tempo |
| --- | --- | --- | --- | --- | --- | --- |
| f1e0f21a seleção, live de 4,5 h (antes → depois) | 37 → 25 | 45 → 17 | 35.525 → 23.910 | 6,41 M → 3,09 M (−52%) | 217 mil → 159 mil (−27%) | 388 s → 249 s |
| f1e0f21a capa (Canva → local) | 42 → 15 | 9 → 6 | 22.434 → 7.258 | 5,20 M → 0,96 M (−82%) | 107 mil → 50 mil (−53%) | 324 s → 160 s |
| 1837592d seleção (só depois) | 15 | 8 | 12.856 | 1,11 M | 95 mil | 168 s |
| 32bc6155 seleção (só depois) | 17 | 7 | 8.676 | 1,05 M | 48 mil | 105 s |
| 4e450f23 seleção, vídeo de validação (só depois) | 14 | 6 | 10.359 | 0,88 M | 55 mil | 114 s |

Execuções vazias, que o despachante elimina: 301 na produção (mediana de 134 mil tokens de cache lido e 21 mil criados
cada) e 1.019 na fila de thumbnails (mediana de 219 mil lidos e 21 mil criados cada).

Custo das 5 sessões do piloto: cerca de US$ 6.

## Qualidade contra os planos aprovados

| Vídeo | Horizontal (aprovado → piloto) | Quanto do aprovado o piloto cobriu | Verticais que coincidem | Thumbnail |
| --- | --- | --- | --- | --- |
| f1e0f21a | 12,8 → 21,1 min | 86% | 1 de 3 | mesmo segundo, frase diferente |
| 1837592d | 11,8 → 10,7 min | 85% | 2 de 4 (ficou fora a chegada em Vice City, que era o clímax) | outro momento |
| 32bc6155 | 4,5 → 9,3 min | 69% | o aprovado não tinha vertical; o piloto fez 1 | 48 s de diferença; pediu revisão humana |
| 4e450f23 | 10,6 → 4,1 min | 37% | 1 de 3 | 34 s de diferença |

Outros pontos:

- Todas as entregas passaram de primeira na conferência local.
- Nenhum trecho com webcam a ocultar (criador ausente) ficou dentro do que o piloto usou.
- As legendas saem literais da transcrição. As que o editor escolhe por ID ficam melhores do que as automáticas, que
  são conservadoras e curtas.
- A capa local do f1e0f21a manteve o conceito aprovado ("DUAS CONTRA UMA") e ficou mais nítida, mas o rosto do
  criador saiu maior do que o padrão pede (cerca de 55% da altura, contra 30 a 45%).
- Antes do piloto, uma checagem sem modelo mostrou que os 21 momentos dos planos aprovados aparecem no pacote:
  15 entre os 12 candidatos e 6 só na lista reserva. Na live longa, 4 de 5 estavam só na reserva.

## Riscos e perguntas em aberto

1. Diferença de escolhas não é necessariamente erro: o plano aprovado é uma referência, não a única edição boa. Mas o
   corte para 4,1 min no vídeo de validação e a perda do clímax de Vice City indicam que a seleção econômica tende a
   ignorar momentos que estão só na reserva ou no panorama.
2. Na live longa a economia foi menor (−52%) porque o editor precisou pedir mais contexto.
3. A amostra é pequena (4 vídeos, 1 sessão cada, só 1 com "antes" medido). A variação entre sessões do mesmo vídeo não
   foi medida.
4. A capa local depende de um bom recorte do rosto; quando falha, o Canva continua como alternativa.

## Recomendação

- Ativar já: a capa local (−82% medido, qualidade equivalente) e o despachante (elimina as execuções vazias).
- Manter em observação: a seleção econômica. Antes de ativar, testar ajustes como mais candidatos, regra de duração
  mínima do horizontal perto da do aprovado e destaque obrigatório para o clímax, e repetir o piloto.
- O reaproveitamento da revisão visual pode ser ativado junto com a capa, porque só vale para arquivos idênticos.

## Como voltar ao fluxo anterior

Hoje o sistema já está no fluxo anterior. Se algo for ativado, para voltar:

1. Em `src\Bast.Service\appsettings.Local.json`, seção `Bast`, colocar `false` em `ProductionEconomyEditing`,
   `ProductionEconomyThumbnails` e `ProductionEconomyQaReuse`.
2. Atualizar o serviço (PowerShell como Administrador): `powershell -ExecutionPolicy Bypass -File scripts\atualizar-servico.ps1`.
3. Nas tarefas agendadas, usar de novo `tools\producao\tarefa-producao.md` e `tools\thumbnail-canva\tarefa-agendada.md`.
