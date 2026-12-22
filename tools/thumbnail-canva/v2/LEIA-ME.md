# Capas e legendas V2 (econômica)

Notas de implementação. Os prompts que rodam a cada lote são só `prompt-decisao.md` e `prompt-revisao.md`.

## Por que a V2
A V1 abria uma sessão do Claude Code com ferramentas. O modelo lia o passo a passo, rodava scripts, abria imagens e acompanhava cada arquivo. No lote de 16/12/2026 foram 47 chamadas e 37 leituras de imagem. O custo veio quase todo da releitura do contexto acumulado: 4,98 milhões de tokens de leitura de cache.
A V2 tira do modelo tudo que não é decisão editorial. Cada rodada é UMA chamada:
- sem ferramentas, sem MCP e sem configurações do usuário;
- prompt de sistema curto;
- imagens dentro da própria mensagem (`claude -p --input-format stream-json --tools ""`).

## Fluxo (capas-v2.ps1)
1. **Triagem local.** Calcula o SHA-256 do MP4 e confere formato, referência do usuário e versão das regras (hash dos prompts, validadores e compositor).
   - O que já foi aprovado e continua válido é gravado sem modelo.
   - Se o usuário trocou só a legenda, a arte aprovada continua valendo.
   - Aprovação com regras antigas, ou vinda de um teste, vai só para a revisão.
   - O estado fica em `<raiz>\SYSTEM\cache\economia\capas-v2\<sha16>\estado.json`. A retomada continua do ponto salvo.
2. **Preparo local.**
   - O plano de edição é confirmado pela soma dos trechos igual à duração. O tempo do corte é convertido em tempo da gravação original, que é o gameplay limpo.
   - Tira 40 amostras e descarta tela preta, clarão, borrão e duplicatas (imagem parecida ou o mesmo trecho da gravação).
   - Monta a folha com até 12 momentos (preparação, ação, reação e desfecho), com a webcam tapada e as falas próximas tiradas da transcrição.
   - Gera um resumo do estilo do canal a partir de `04 - ENVIADOS` e `02 - AGENDADOS`.
3. **Decisão (1 chamada para o lote).** Recebe os resumos e as folhas e devolve um JSON por ID:
   - quadro e área de foco em %;
   - chamada e destaque;
   - título, descrição, chamada para seguir e hashtags.
   Um pedido de detalhe (quadros em tamanho cheio ou um trecho) é atendido localmente e respondido na mesma conversa (`--resume`).
4. **Montagem local.**
   - Os IDs viram tempos e os recortes saem do foco: fundo 16:9, ação 746:720 e vertical 9:16, até 4:5 quando a ação é larga.
   - Os recortes evitam a webcam e as tarjas de cinema.
   - `capa-local.ps1` monta a capa e as prévias. `salvar-legenda.ps1 -SoConferir` valida a legenda.
   - No vertical, se o texto cobre a área protegida, tenta outra posição antes de recorrer ao modelo.
5. **Revisão limpa (outra conversa).** Vê só a promessa, a referência, o título, a legenda, a folha conjunta das miniaturas no tamanho do celular e as artes inteiras.
   - O que precisa de correção volta por ID com motivo e ajuste: texto, zoom, deslocamento, legenda ou troca de quadro (esta numa chamada curta só daquele vídeo).
   - Só o que mudou é refeito e revisto. Depois de 2 correções, o vídeo vai para revisão humana (`THUMB-ERRO.txt`).
6. **Gravação.** `salvar-legenda.ps1` e `salvar-thumb.ps1`, como sempre. Nunca move, agenda ou publica (o despachante só move fora do modo teste).

Todas as chamadas, incluindo detalhe, revisão e correção, ficam em `capas-v2\chamadas.jsonl`, com:
- imagens;
- entrada, criação e leitura de cache;
- saída e raciocínio;
- custo e duração.

As mensagens e respostas ficam em `capas-v2\conversas\`.

## Uso
```powershell
# despachante (padrão V2); -Versao v1 volta ao fluxo anterior sem apagar nada
powershell -ExecutionPolicy Bypass -File scripts\despachar-producao.ps1 -Fila capas -Executar [-Teste -Root <raiz de teste>]
# direto
powershell -ExecutionPolicy Bypass -File tools\thumbnail-canva\v2\capas-v2.ps1 -Root <raiz> -Pastas <pasta1>,<pasta2> [-Teste] [-SemModelo]
```
- `-SemModelo`: prepara e mostra o que seria perguntado, sem chamar o modelo.
- `-Teste`: tudo, inclusive temporários, é gravado na raiz de teste, e as aprovações ficam marcadas como de teste.
- `-SimularFalha <pasta>`: só para teste.

## Arquivos
- `capas-v2.ps1`: orquestrador.
- `v2util.py`: medição das amostras, folha numerada e folha de revisão (numpy e Pillow do `python-economia`).
- `prompt-decisao.md` e `prompt-revisao.md`: os prompts curtos de cada rodada.

## Seleção vertical (sv1, preparo p4)
- O vertical não usa mais a folha 16:9: `v2util analisar` (vertical) mede o recorte 9:16 real que vai ao celular e o assunto dentro dele (máscara do isnet-general-use local do rembg): estouro de luz, sombra sem detalhe, textura, área do assunto, cabeça cortada na borda de cima.
- Clarão, salto de luz ou borrão: busca fina a cada 0,10 s em ~1 s antes e depois, só dentro do mesmo trecho do plano (respeita cortes, repetições e `segment_speed`). Fica o melhor instante legível (antes, no ou depois do pico).
- Descartes locais: escuro, estourado, silhueta, borrão/transição, webcam/minimapa/HUD da corrida, legenda ou texto de missão (conferidos em resolução cheia), pino/feixe rosa do GPS só quando é grande (o discreto fica e vai marcado como aceitável para o modelo), recusados anteriores (mesmo instante ±0,6 s ou mesma imagem). Sem opções suficientes, a folha sai menor.
- Decisão: folha com até 6 opções em pé (número fora da imagem); `foco` em % da opção; `reserva` opcional, testada antes de nova chamada.
- Montagem: o instante da busca fina fica fixo (janela 0). Nos outros, o `recorte.ps1` ainda procura nitidez em ±0,25 s e `v2util conferir` compara o fundo exportado com a opção; se estourou ou mudou de cena, fixa o instante e, se ainda falhar, usa a reserva. Tempo escolhido e final ficam em `estado.json` (`tempos`), também no reaproveitamento.
- Clareamento do vertical só quando o assunto está escuro (não pelo brilho médio do quadro).
- Vídeo reaberto depois da revisão humana: `estado.amostras_extra` (tempos do corte) entra na mesma triagem local, sem forçar opção; recusados e histórico ficam no estado.
- Gravação noturna: se passam menos de 3 opções e as amostras caíram por escuridão, `analisar` dá uma segunda chance só a elas com limites noturnos (opções marcadas "cena noturna" para o modelo). Vídeo sem nenhuma folha não entra na chamada (vira THUMB-ERRO.txt com o motivo), e uma parte vazia na mensagem falha antes de chamar o `claude` (que sairia sem resposta e sem erro, derrubando o lote inteiro).

## Rotina e movimentação
- Agendador do Windows: "BAST - Capas (diário 9h)" (`scripts\agendar-capas.ps1 -Registrar`), um gatilho diário, conta do usuário, roda assim que possível se o PC estava desligado. Antigas tarefas do app (`bast-thumbnail-youtube` etc.) continuam pausadas.
- O despachante pega a trava antes da triagem e só a solta depois de mover. Move pasta a pasta (`mover-para-youtube.ps1 -Folder`), só as de `-Pastas` quando informado, depois de conferir no serviço (`/api/videos`, SHA-256) que o vídeo ainda não foi importado.
- `SYSTEM\capas-excluidas.json` (raiz das filas): vídeos fora das capas automáticas, por tamanho e SHA-256. Nem `pendentes.ps1` nem `mover-para-youtube.ps1` mexem neles.
- Revisão: o revisor aponta defeito e região; texto/posição se corrigem sem trocar o quadro. No máximo 2 correções reais; a reprovação seguinte vai em `reprovacao_final` e o THUMB-ERRO.txt lista as folhas de opções, a última capa e as cenas recusadas.
