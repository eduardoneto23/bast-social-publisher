# APIs das plataformas

Levantamento feito na documentação oficial em 2026-11-14. Reverificar cada item antes de implementar o conector correspondente.

| Rede | Publicação pública automática | Envio do arquivo | Limites | Aprovação |
|---|---|---|---|---|
| YouTube | Sim | Upload direto (`videos.insert`) | 100 uploads/dia; até 256 GB | Sem auditoria desde 2026-11-02 |
| Instagram (Reels) | Sim | Upload direto resumable, só com Facebook Login for Business | Legenda 2.200 caracteres, 30 hashtags, 20 menções; 3 s a 15 min; 300 MB | Conta profissional ligada a Página |
| Facebook (Reels de Página) | Sim, só Páginas | Upload direto em 3 fases | 30 Reels/24 h; 3 a 90 s; 9:16 | `pages_show_list`, `pages_read_engagement`, `pages_manage_posts` |
| Threads | Sim | Somente URL pública (`video_url`) | Texto 500 caracteres (emoji conta em bytes UTF-8); 250 posts/24 h; 5 min; 1 GB | Sem acesso avançado, só "testers" do app |
| TikTok | Não para uso próprio | Upload em blocos ou URL de domínio verificado | ~15 posts/dia por conta; legenda 2.200 | Auditoria obrigatória |

## YouTube

- Revision history, 2026-11-02: uploads de projetos não verificados não ficam mais restritos a privado.
- `privacyStatus` omitido assume `public`; o conector deve enviar o valor explicitamente.
- App OAuth em "Testing" tem refresh token que expira em 7 dias. Colocar em "In production".
- Escopo: `youtube.upload`.
- Título: até 100 caracteres. Descrição: até 5.000 bytes. Nenhum dos dois aceita `<` ou `>`.
- As políticas proíbem o cliente de truncar ou alterar o texto informado pelo usuário sem consentimento.

- Upload retomável: `POST /upload/youtube/v3/videos?uploadType=resumable` devolve o endereço da sessão em `Location`; blocos em múltiplos de 256 KB com `Content-Range`; `308` indica bloco recebido; consulta com `Content-Range: bytes */total`; `404` significa sessão expirada.
- OAuth para app instalado: PKCE obrigatório, redirecionamento para `http://127.0.0.1:porta`, refresh token sempre devolvido; `invalid_grant` exige nova autorização.

## Instagram

- Fluxo: criar contêiner (`media_type=REELS`, `upload_type=resumable`), enviar bytes para `rupload.facebook.com`, consultar `status_code` até `FINISHED`, chamar `media_publish`.
- `status_code`: `EXPIRED`, `ERROR`, `FINISHED`, `IN_PROGRESS`, `PUBLISHED`. Contêiner expira em 24 h.
- A documentação cita 100 posts/24 h em um trecho e 50 em outro: consultar `content_publishing_limit`.
- `cover_url` (thumbnail) exige URL pública; `thumb_offset` não.

## Facebook

- `POST /{page-id}/video_reels` com `upload_phase=start`, upload, depois `upload_phase=finish` com `video_state=PUBLISHED`.
- Só Páginas; perfis pessoais não são suportados.

## Meta: autenticação e modos do app

- Redirecionamento OAuth precisa ser HTTPS e estar registrado; "Strict Mode" é obrigatório. Por isso o sistema usa um token gerado no Explorador da Graph API.
- Token de usuário de longa duração: cerca de 60 dias. Token de Página obtido a partir dele: "do not have an expiration date", podendo ser invalidado em certas condições.
- Modo de desenvolvimento: "Any data generated while an app is in Development mode, such as test posts, can only be seen by role users."
- Erros: 190 e 102 (token), 10 e 200 a 299 (permissão), 4, 17, 341 e 613 (limite), 1 e 2 (temporários).
- Reels do Facebook: retomada do upload pelo `uploading_phase.bytes_transfered` do estado do vídeo.
- Instagram: consultar o contêiner uma vez por minuto, por até 5 minutos; contêiner expira em 24 h.

## Threads

- `POST /{user-id}/threads` com `media_type=VIDEO` e `video_url`, aguardar processamento, `POST /{user-id}/threads_publish`.
- Não existe upload direto: mesmo no modo local é necessário um endereço público. Solução adotada: link temporário do arquivo original pelo túnel rápido do Cloudflare, fechado quando o contêiner sai de `IN_PROGRESS` (ver [CONECTAR-THREADS.md](CONECTAR-THREADS.md)).
- Status do contêiner: `GET /{container-id}?fields=status,error_message`; valores `IN_PROGRESS`, `FINISHED`, `ERROR`, `EXPIRED`, `PUBLISHED`. Consultar uma vez por minuto, por até 5 minutos; esperar ~30 s antes de publicar.
- Token: código (1 h, uso único) -> curta duração (1 h) -> `th_exchange_token` (60 dias) -> `th_refresh_token` (token com mais de 24 h e não vencido). Permissão concedida dura 90 dias; a renovação só a estende para perfis públicos.
- O app tem ID e chave próprios do Threads, diferentes dos do app principal.
- `media_url` do IG Media é omitido quando o vídeo tem áudio protegido por direitos autorais, mesmo para o dono.
- Testado em 17/11/2026: o Threads recusa o arquivo do Reel do Instagram/Facebook (`ERROR`, `error_message=UNKNOWN`, cópia 720p com áudio HE-AAC), aceita o original pelo túnel e um vídeo público qualquer. O Threads baixa o arquivo uma vez (GET sem Range, agente `facebookexternalhit/1.1`).

## TikTok

- Sem auditoria: posts apenas `SELF_ONLY` e a conta precisa estar privada.
- As diretrizes listam como não aceitável: "A utility tool to help upload contents to the account(s) you or your team manages".
- A interface exigida pede escolha manual da privacidade, sem valor padrão, e consentimento antes de cada envio.
- Conclusão: publicação pública automática pela API oficial não é viável para este projeto.

## Buffer

- Provedor de distribuição para TikTok (teste) e Instagram (experimental). Detalhes, limites e fontes oficiais em [BUFFER.md](BUFFER.md).
- Sem upload (vídeo por URL pública) e sem chave de idempotência em `createPost`: o anti-reenvio é feito pelo Bast.

## Runway (vídeo por IA)

- Não publica: gera clipes para os vídeos. Pedidos pela pasta `00 - RUNWAY` (um `pedido.txt` por subpasta; guia no `LEIA-ME.txt` da pasta).
- API `https://api.dev.runwayml.com`, cabeçalhos `Authorization: Bearer <chave>` e `X-Runway-Version: 2024-11-06`. Chave guardada com DPAPI (`scripts\connect-runway.ps1`).
- Arquivos locais vão por envio temporário (`POST /v1/uploads`, até 200 MB, endereço `runway://` vale 24 h; o arquivo vai ao endereço assinado sem a chave).
- Modos: gancho e broll com imagem = `image_to_video` (`gen4_turbo` 5 créditos/s ou `gen4.5` 12/s); broll só com texto = `text_to_video` (`gen4.5`); editar = `video_to_video` (`aleph2`, 28/s, mínimo 56, vídeo de 2 a 30 s, até 30 qps e 1080p).
- Tarefas assíncronas: `GET /v1/tasks/{id}` (`PENDING`, `THROTTLED`, `RUNNING`, `SUCCEEDED`, `FAILED`, `CANCELLED`), sem atualização mais rápida que 5 s; o resultado expira em 24–48 h e é baixado na hora.
- 1 crédito = US$ 0,01. Tetos do Bast: `Runway:MaxCreditsPerRequest` (300) e `Runway:DailyCredits` (600, zero desliga). Gastos em `SYSTEM\runway\gastos.json`.
- Sem chave de idempotência na criação: a intenção é gravada antes; sem resposta, o pedido vira erro "incerto" e não é repetido sozinho.

## Não verificado

- Runway: se o `aleph2` exige `ratio` (a referência lista o campo sem valores); se o `gen4.5` aceita `promptImage` como texto simples (a referência mostra objeto com `position`); os limites de pedidos por minuto da conta; se `GET /v1/organization` devolve `creditBalance` (usado para conferir a chave).

- Validade e renovação dos tokens do TikTok.
- Formato do erro do Threads para token inválido (a documentação não traz) e se `http://localhost` é aceito como endereço de retorno.
- Se um app da Meta em modo Ao vivo, só com acesso padrão, publica conteúdo público para contas de quem tem função no app.
- Qual token as chamadas do Instagram exigem (a documentação cita Página e usuário).

## Fontes

- https://developers.google.com/youtube/v3/revision_history
- https://developers.google.com/youtube/v3/docs/videos/insert
- https://developers.google.com/youtube/v3/docs/videos
- https://developers.google.com/youtube/terms/developer-policies
- https://support.google.com/cloud/answer/15549945
- https://developers.facebook.com/docs/instagram-platform/content-publishing/
- https://developers.facebook.com/docs/instagram-platform/instagram-graph-api/reference/ig-user/media/
- https://developers.facebook.com/documentation/video-api/guides/reels-publishing
- https://developers.facebook.com/documentation/threads/posts
- https://developers.tiktok.com/docs/en/content-sharing-guidelines
- https://developers.tiktok.com/docs/en/content-posting-api-get-started
- https://developers.tiktok.com/docs/en/content-posting-api-reference-direct-post
- https://docs.dev.runwayml.com/api/
- https://docs.dev.runwayml.com/assets/uploads
- https://docs.dev.runwayml.com/guides/pricing
- https://docs.dev.runwayml.com/errors/task-failures/
