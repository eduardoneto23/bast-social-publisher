# Buffer como provedor de distribuição (Fase 1)

O Buffer entra só como **entregador**: o Bast continua dono da fila, dos horários, da aprovação, das legendas, da
duplicidade e do histórico. Nada de segunda agenda. Nesta fase:

| Rede | Provedor padrão | Buffer |
|---|---|---|
| TikTok | Telegram (assistido) — **continua** | teste (escolha no painel) |
| Instagram | Meta (conector atual) | experimental (escolha no painel) |
| YouTube | YouTube (intocado) | não |
| Facebook, Threads | desativados (não reativados) | não |

## O que a documentação oficial diz (developers.buffer.com, lida em 28/11/2026)

- API GraphQL em `POST https://api.buffer.com`, cabeçalho `Authorization: Bearer <API key>`. A chave pessoal é criada em
  `publish.buffer.com/settings/api` e vale para todas as organizações e canais da conta.
- Consultas usadas: `account { organizations { id name } }`, `channels(input: { organizationId })`,
  `createPost(input: CreatePostInput!)` (união `PostActionSuccess | ... | InvalidInputError`, sempre com `... on MutationError { message }`),
  `post(input: { id })` e `posts(first, input: { organizationId, filter: { channelIds, createdAt: { start } }, sort })`.
- **Não há upload**: o vídeo vai por URL pública, direta, HTTPS, que o Buffer busca ao criar e ao publicar.
- **Não há chave de idempotência** em `createPost`. Por isso o anti-reenvio é feito do lado do Bast (abaixo).
- `schedulingType`: `automatic` (o Buffer publica) ou `notification` (lembrete no celular, publicação à mão). Perfil
  pessoal do Instagram (`service: instagram`, `type: profile`) só aceita `notification`; TikTok e contas profissionais do
  Instagram aceitam `automatic`.
- Status do post: `draft`, `error`, `needs_approval`, `scheduled`, `sending`, `sent`; `externalLink` é o link na rede.
- Limites (plano Free): 150 pedidos / 15 min, 600 / 24 h. Estourou: HTTP 429 com `Retry-After` (o pedido não é executado).
- Erros: `UNAUTHORIZED`, `FORBIDDEN`, `NOT_FOUND`, `UNEXPECTED`, `RATE_LIMIT_EXCEEDED` (em `errors[].extensions.code`).
- Não documentado (o sistema não supõe nada): tamanho/duração máximos de vídeo e se a chave pessoal expira.
- **Capa de vídeo** (lido em 30/11/2026, `reference.html` e `examples/create-video-post.html`): `VideoAssetInput.thumbnailUrl`
  existe no esquema, mas a documentação diz para não usar ("as redes não aceitam imagem de capa própria" e a API recusa o
  vídeo com esse campo). A única escolha é `video.metadata.thumbnailOffset` (Int, ms): um quadro do próprio vídeo, só
  para Instagram, TikTok e Pinterest. `InstagramPostMetadataInput` e `TikTokPostMetadataInput` não têm campo de capa.

## Como o envio funciona

1. No horário do Bast, o motor reserva a publicação (lease com controle de versão) e grava `UPLOADING` e o provedor.
2. O conector abre o link temporário do vídeo (o mesmo túnel `cloudflared` do Threads; fica aberto até o Buffer dizer
   `sent`/`error`, no máximo 30 min) e grava `buffer-creating:<hora>` **antes** de pedir o post.
3. `createPost` com `mode: customScheduled`, `dueAt = agora + 2 min`, `schedulingType: automatic` e o vídeo
   (Instagram: `metadata.instagram { type: reel, shouldShareToFeed: true }`). Vídeo acima de 50 MB no TikTok
   (`Buffer:TikTokCompactAboveMb`) ou 90 MB no Instagram (`Buffer:InstagramCompactAboveMb`) vai como cópia leve
   (H.264 até 6 Mbps, AAC 128 kbps; o original não muda).
   **Capa** (`Buffer:UseCoverFrame`, ligado por padrão): o vídeo vai com `metadata.thumbnailOffset` = momento do quadro
   mais parecido com a `referencia.png` da pasta (ou, sem ela, com a `thumbnail.jpg`). A busca (`FfmpegCoverFrameFinder`)
   reduz o vídeo a 72x128 em tons de cinza, 4 quadros/s, e compara por correlação normalizada a capa inteira com o
   quadro inteiro e a faixa central da capa (25% a 75% da altura, fora o texto) dentro do quadro, em vários tamanhos.
   Só usa o quadro se a nota for >= 0,5 e 0,1 acima da mediana dos quadros; senão (arte que não sai de uma cena, sem
   imagem, sem ffmpeg, erro) vai sem capa e a rede escolhe. Vídeo real de 26 s: achou a cena da capa em 14,25 s em ~4 s.
   Se o Buffer recusar o pedido citando thumbnail/offset/cover (`InvalidInputError` ou validação), o post não foi criado:
   o mesmo pedido vai de novo **uma vez** sem a capa, e a publicação grava o aviso "A capa não foi aplicada...".
4. Resposta com o post: grava `buffer-post:<id>` → estado **`ProviderQueued`**. A partir daqui **nunca** se cria outro post;
   o motor só consulta (`post(id)`) até `sent` (→ `Published`, com `externalLink`) ou `error` (→ `Failed`).

### Anti-reenvio (prioridade máxima)

| Situação | O que acontece |
|---|---|
| Recusado antes de executar (401, 403, 429, conexão recusada, `InvalidInputError`) | Comprovadamente nada criado: limpa a marca e segue a política de tentativas |
| `InvalidInputError` "Video could not be read from its URL" | Nada criado: nova tentativa com backoff (é seguro), reaproveitando o mesmo link já acessível |
| Timeout, queda no meio, 5xx, `UNEXPECTED`, resposta ilegível | `Unknown`. **Nada é reenviado**: procura o post no canal (mesmo texto, criado depois da marca) |
| Achou o post | Adota o ID e segue consultando |
| Não achou em duas consultas espaçadas (2 min + 5 min) | **Bloqueia** (`NeedsReconciliation`) e avisa. Reenvio automático só se você ligar a opção no painel |
| Post sumiu do Buffer depois de aceito | Bloqueia (pode ter saído e sido apagado) |
| Publicação com envio já aceito volta a ser executada | O motor só consulta e registra "duplicidade evitada" |
| Serviço caiu no meio | Na partida, `Uploading` → `Unknown` → reconciliação |
| Dois ciclos ao mesmo tempo | Trava de ciclo no processo + lease/versão no banco: só um envia |
| Troca de provedor no painel | Vale para envios novos. Publicação já começada fica no provedor em que começou |
| Buffer desconectado / canal indisponível | A rede espera (não vai para o Telegram nem para a Meta sozinha) |

Estados novos (os antigos continuam iguais): `ProviderQueued`, `ManualRequired`, `NeedsReconciliation`. Nenhum deles volta
direto para `Uploading`.

## Política de tentativas (todas as redes)

Centralizada em `RetryPolicy`, configurável no painel (aba Buffer → Provedor por rede):

| Categoria | Regra |
|---|---|
| Transitório (5xx confirmado sem efeito, falha da plataforma) | Backoff exponencial 1, 2, 4, 8… min (máx. 60) + variação de até 10%, até o limite da Agenda (5) |
| Limite de requisições | Espera o `Retry-After` (+ variação), **sem gastar tentativa** |
| Sem internet | Espera 2 min sem gastar tentativa (como antes) |
| Auth / permissão / conteúdo inválido | Sem nova tentativa |
| Mídia recusada ("Request processing failed") | **No máximo 2 tentativas, 20 min de intervalo** (antes podiam ser 5 em ~15 min) |
| Mídia em processamento / resultado incerto | Nunca reenvia; só consulta |
| Post marcado `error` pelo Buffer | Falha definitiva, **sem reenvio automático** (o post com erro continua no Buffer). A categoria vem da mensagem: legenda/política = conteúdo inválido; arquivo/formato/URL = mídia recusada; texto genérico ("An unknown error has occurred") = falha do provedor (conta para o disjuntor) |

Cada tentativa grava provedor, categoria (`publication_attempts.ErrorCode`), mensagem e horários.

## Reconciliação, disjuntor e alertas

- Consultas de resultado incerto: a cada 1 min (10 primeiras), 5 min (até 30) e 15 min. Passou de 60 consultas ou 12 h sem
  resposta segura → `NeedsReconciliation` + aviso. Post parado na fila do provedor além do prazo → só aviso (o provedor
  ainda pode publicar) e consulta a cada 15 min.
- **Disjuntor por provedor**: 3 falhas seguidas de publicações diferentes → suspende os envios daquele provedor por 30 min,
  avisa, e depois libera um único envio de teste. Nunca troca de provedor sozinho.
- **Telegram**: alertas críticos agrupados por ciclo, um por fato (Buffer desconectado/chave recusada, canal indisponível,
  publicação desconhecida, reenvio bloqueado, falha definitiva, ação manual, duplicidade evitada, aumento de falhas do
  Instagram em 24 h, TikTok sem publicação automática, disjuntor aberto/fechado). Consultas repetidas não geram aviso.

## Painel (aba **Buffer**)

Conectar (a chave vai só para o serviço e nunca volta), testar conexão, desconectar, organização, canais com a
elegibilidade (automático / só lembrete / indisponível e o motivo), provedor por rede, ajustes da política, disjuntor,
**Monitoramento do teste** (TikTok; Instagram Meta × Buffer com recomendação: migrar / manter / amostra insuficiente —
mínimo de 10 envios concluídos em cada lado, pendente e desconhecido não contam como sucesso), **Precisa de atenção**
(botões "Saiu na rede" / "Não saiu" / "Cancelar esta rede") e **Publicação de teste** (prévia com rede, vídeo e legenda;
só a confirmação com o código da prévia, válido por 10 min e de uso único, antecipa aquela publicação para agora pelo
Buffer; nenhum outro horário muda; a rede precisa estar marcada na Agenda).

## API local

| Método | Rota | Uso |
|---|---|---|
| GET | `/api/buffer/status` | conexão, canais, saúde, roteamento (sem chave) |
| POST | `/api/buffer/connect` | `{ apiKey }` — valida e guarda pela DPAPI (`SYSTEM\secrets\buffer.api-key.bin`) |
| POST | `/api/buffer/test` | testar conexão (relê organizações e canais) |
| PUT | `/api/buffer/selection` | `{ organizationId?, tikTokChannelId?, instagramChannelId? }` |
| DELETE | `/api/buffer[?force=true]` | desconecta e volta TikTok→Telegram, Instagram→Meta |
| GET/PUT | `/api/providers/settings` | provedor por rede e política |
| POST | `/api/providers/{provedor}/reset-breaker` | retomar envios |
| GET | `/api/providers/metrics` | métricas por rede/provedor + comparação do Instagram |
| GET | `/api/providers/attention` | bloqueadas, ação manual, incertas, na fila do provedor |
| POST | `/api/publications/{id}/resolve` | `{ resolution: published | not-published | cancel, url? }` |
| POST | `/api/buffer/test-post/preview` · `/confirm` | publicação de teste em duas etapas |

## Banco (migração `BufferProvider`, só aditiva)

- `publications`: `Provider`, `ProviderPinned`, `ProviderStatus`, `SubmittedAtUtc`, `ErrorCategory`, `ReconcileChecks`,
  `UncertainSinceUtc`, `LastCheckedAtUtc`. Registros antigos ficam com `Provider` vazio = provedor histórico da rede.
- `publication_attempts.Provider`.
- Tabelas novas: `provider_settings` (linha única), `provider_health` (disjuntor/validação), `publishing_events` (métricas e
  auditoria; sem tokens).
- Antes de qualquer migração pendente, o serviço grava uma cópia do banco em `SYSTEM\backups` (`VACUUM INTO`).

## Voltar para a Meta (ou para o Telegram)

Painel → Buffer → Provedor por rede → Instagram = **Meta** (TikTok = **Telegram**) → Salvar. Vale para os próximos envios;
o que já foi aceito pelo Buffer continua sendo acompanhado nele até terminar. "Desconectar" faz a mesma volta. Para
desfazer tudo: parar o serviço, restaurar o `bast.db` do backup e publicar a versão anterior.

## Limitações conhecidas

- O link do vídeo é o túnel rápido do Cloudflare (o Buffer pede URL estável; o túnel dura até 30 min, mais que o
  `dueAt` de 2 min). Se o Buffer não conseguir buscar, o post vem com `error` e vira falha definitiva (nada publicado).
  O servidor do link atende pedidos parciais (`Range`, 206) e registra no log do serviço cada pedido (inteiro ou trecho,
  MB entregues, tempo, completo ou interrompido, user-agent; nunca o endereço) e um resumo ao fechar.
- Primeiro teste real (28/11/2026, TikTok, 120 MB / 65 s): o Buffer aceitou o post e depois marcou `error` com a
  mensagem genérica. Nada foi publicado. Causa provável: busca do arquivo grande pelo túnel; por isso a cópia leve
  acima de 50 MB no TikTok.
- Segundo teste (29/11/2026, TikTok, cópia leve de 11 MB): recusa na criação, "Video could not be read from its URL",
  um segundo depois de o túnel registrar. Nada criado. Correção: o link só é entregue ao Buffer depois de responder
  pela internet (HEAD pelo endereço público, até 45 s) e mais 10 s de folga; e essa recusa passou a ser tentada de novo.
  O log de eventos do Windows passou a receber as linhas do link temporário e da cópia leve (nível Informação).
- A busca do post perdido compara o texto da legenda no mesmo canal; dois posts idênticos criados à mão no mesmo minuto
  confundiriam a busca.
- A capa feita para o vídeo (`thumbnail.jpg`) não chega às redes pelo Buffer: só um quadro do vídeo. Para a arte de
  verdade: Instagram pelo conector da Meta com `Instagram:UseCover` (`cover_url`); TikTok, trocar a capa à mão no app.
  O `thumbnailOffset` ainda não foi conferido num post real (só com o Buffer simulado).
- Fora o teste acima, os cenários rodam com o Buffer simulado nos testes.
