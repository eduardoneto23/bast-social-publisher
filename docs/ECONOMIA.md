# Fluxo econômico de tokens (edição, capas e revisão visual)

Situação em 08/12/2026: **instalado e testado em homologação; nada ativo em produção.** As três chaves nascem
desligadas, o serviço instalado ainda roda a versão anterior e as tarefas agendadas continuam pausadas e com os prompts
antigos.

## O que muda

| Etapa | Antes | No fluxo econômico |
| --- | --- | --- |
| Seleção (plano de edição) | O Claude lê `linha_do_tempo.json` e abre as folhas (30 quadros cada) e escreve o `plano_edicao.json` inteiro. | A análise gera um pacote (`1 - analise\pacote`): panorama cronológico em texto, `panorama.jpg` (48 quadros da live inteira), 12 candidatos com antes/durante/depois e fala em volta, reserva em texto, IDs estáveis de fala (S0001, W000001). O Claude pede mais contexto por ID ou intervalo e grava só `decisoes_edicao.json`; o BAST completa e confere o plano inteiro localmente. |
| Thumbnails (produção e filas `00 - THUMB` / `00 - THUMB VERTICAL`) | Canva pelo conector: envio, remoção de fundo, cópia do modelo, edição, exportação. | O Claude escolhe quadro, recorte e frase num `spec.json`; `capa-local.ps1` faz recorte nítido, remoção de fundo (rembg, BiRefNet retrato) e composição (Sharp), com prévias 246x138/168x94 (vertical: corte central). O Canva fica como alternativa. Trocar só a frase reaproveita os recortes. |
| Revisão visual | Abre a folha de todos os arquivos finais a cada rodada. | Arquivo idêntico (SHA-256), mesmos critérios (`qa-visual-v1`) e plano sem mudança em webcam/voz/sensível pode reaproveitar o parecer; o BAST recusa o que mudou. |
| Execuções vazias | A tarefa abre uma sessão a cada 15 min mesmo sem trabalho (~20 mil tokens de cache criado e ~134 mil lidos cada). | `despachar-producao.ps1` pergunta à API antes e só abre sessão com trabalho (`-Fila capas` faz o mesmo nas filas de thumbnail); a reserva (`POST .../claim`) impede duas sessões no mesmo item. |

Chaves em `src\Bast.Service\appsettings.Local.json`, seção `Bast` (cada etapa liga e desliga sozinha):

```json
"ProductionEconomyEditing": true,
"ProductionEconomyThumbnails": true,
"ProductionEconomyQaReuse": true
```

## Ferramentas instaladas

`scripts\instalar-economia.ps1` (repetível, versões fixas, `-Somente`), `scripts\verificar-economia.ps1` (offline).
Python 3.12.10 separado (`SYSTEM\tools\python312` + `python-economia`); o Python 3.14.6 da produção, a transcrição e o
driver da RTX 3070 (621.01) ficaram intactos.

| Projeto | Versão | Modelo | Local | Teste funcional |
| --- | --- | --- | --- | --- |
| Sharp | 0.35.6 (libvips 8.18.8) | – | `tools\capas` | PNG 1280x720 com camada alfa e texto, conferido |
| rembg | 2.0.89 (onnxruntime 1.32.0) | birefnet-portrait (MIT), isnet-general-use (Apache-2.0) | `SYSTEM\tools\modelos\rembg` | recorte RGBA offline, ~24–35 s na CPU, cache por hash |
| OpenCLIP | 4.2.2 (torch 2.11.0+cu128) | ViT-B-32 laion2b_s34b_b79k | `SYSTEM\tools\modelos` | 1.183 quadros indexados em 20,6 s na GPU; busca "dirt bike" achou os verticais de referência |
| ComfyUI | v0.47.0 portátil | SDXL base 1.0 (CreativeML Open RAIL++-M, SHA-256 conferido) | `SYSTEM\tools\comfyui` | 1024x1024 em 160 s, pico de 7,6 GB de VRAM, seed e metadados gravados |
| ccusage | 20.1.2 | – | `tools\dev` | relatório diário JSON offline |

O ComfyUI não entra nas capas: elas usam só quadros reais (regra "nada inventado"). Ele fica disponível para
artes à parte, com 8 GB de VRAM no limite.

## Comandos

Verificar (offline):

```powershell
powershell -ExecutionPolicy Bypass -File scripts\verificar-economia.ps1
```

Testes:

```powershell
dotnet test tests\Bast.Tests
& "E:\BAST SOCIAL PUBLISHER\SYSTEM\tools\python-producao\Scripts\python.exe" -m unittest discover -s tests\python
```

Piloto medido em homologação (precisa do Claude Code de linha de comando logado: `claude /login` uma vez):

```powershell
powershell -ExecutionPolicy Bypass -File scripts\piloto-economia.ps1 -Etapa selecao -Jobs f1e0f21a,1837592d,32bc6155,4e450f23
```

Ativar (uma etapa por vez): ligar a chave em `appsettings.Local.json`, atualizar o serviço
(`scripts\atualizar-servico.ps1`, como Administrador) e trocar o prompt da tarefa agendada para
`tools\producao\tarefa-producao-economica.md` (fila de capas: `tools\thumbnail-canva\tarefa-agendada-economica.md`).

Voltar ao fluxo anterior: desligar as chaves (`false`) e atualizar o serviço, e voltar o prompt da tarefa para
`tarefa-producao.md` / `tarefa-agendada.md`. Nada do fluxo anterior foi apagado; plano antigo sem
`decisoes_edicao.json` é conferido exatamente como antes.

## Medição

Linha de base medida nos transcripts reais (`tools\dev\medir_sessao.py`):

| Sessão | Chamadas | Imagens | Saída | Cache lido | Cache criado |
| --- | --- | --- | --- | --- | --- |
| Seleção f1e0f21a (live de 4,5 h) | 37 | 45 | 35.525 | 6.407.902 | 217.242 |
| Thumbnails f1e0f21a (Canva) | 42 | 9 | 22.434 | 5.199.307 | 107.111 |
| Fila de thumbnail (mediana de 40 sessões com trabalho) | 26,5 | 10 | 14.250 | 3.013.258 | 81.719 |
| Execução vazia da produção (mediana de 301) | 2 | 0 | – | 133.658 | 20.813 |
| Execução vazia da fila de thumbnail (mediana de 1.019) | – | 0 | – | 219.200 | 21.183 |

Piloto medido em 09/12/2026 (`scripts\piloto-economia.ps1`, sessões reais do Claude Code no mesmo modelo, só em homologação):

| Vídeo e etapa | Chamadas | Imagens | Saída | Cache lido | Cache criado | Tempo |
| --- | --- | --- | --- | --- | --- | --- |
| f1e0f21a seleção (antes → depois) | 37 → 25 | 45 → 17 | 35.525 → 23.910 | 6,41 M → 3,09 M (−52%) | 217 mil → 159 mil (−27%) | 388 s → 249 s |
| f1e0f21a capa (Canva → local) | 42 → 15 | 9 → 6 | 22.434 → 7.258 | 5,20 M → 0,96 M (−82%) | 107 mil → 50 mil (−53%) | 324 s → 160 s |
| 1837592d seleção | 15 | 8 | 12.856 | 1,11 M | 95 mil | 168 s |
| 32bc6155 seleção | 17 | 7 | 8.676 | 1,05 M | 48 mil | 105 s |
| 4e450f23 seleção (validação) | 14 | 6 | 10.359 | 0,88 M | 55 mil | 114 s |

Só o f1e0f21a tem sessão "antes" registrada; nos outros só há o "depois". Todas as entregas passaram no completador de
primeira. A estimativa anterior (~0,8 M por vídeo) acertou nas lives curtas e foi otimista na live de 4,5 h.

Qualidade contra os planos aprovados (`comparacao.json` em cada pasta do piloto):

| Vídeo | Horizontal (aprovado → piloto) | Do aprovado coberto | Verticais que coincidem | Thumbnail |
| --- | --- | --- | --- | --- |
| f1e0f21a | 12,8 → 21,1 min | 86% | 1 de 3 | mesmo segundo, frase diferente |
| 1837592d | 11,8 → 10,7 min | 85% | 2 de 4 (ficou fora a chegada em Vice City) | outro momento |
| 32bc6155 | 4,5 → 9,3 min | 69% | aprovado sem vertical; piloto fez 1 | 48 s de diferença; pediu revisão humana |
| 4e450f23 | 10,6 → 4,1 min | 37% | 1 de 3 | 34 s de diferença |

Segurança: nenhuma webcam a ocultar ficou dentro do que o piloto usou (as do aprovado caem em trechos que o piloto
não usou). A capa local do f1e0f21a ficou no mesmo conceito da aprovada ("DUAS CONTRA UMA"), mais nítida, com o rosto
maior que o perfil pede.
