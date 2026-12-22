# Biblioteca BAST de motion graphics

Elementos animados com acabamento profissional (anel, cantoneiras, seta curva, etiqueta, holofote,
palavra cinética, selo da dica, cartela de bloco, botões de PlayStation, alerta, contador) para as
edições do Estúdio de Ideias. Substitui as artes estáticas desenhadas com PIL.

## Como funciona

1. A cena descreve os elementos numa lista (tipo, `t0`, `t1` em segundos e parâmetros).
2. `camada.py` escreve um HTML em `cenas/` que carrega `lib/bast-motion.js` + `lib/bast-motion.css`
   e renderiza com o **HyperFrames** (Chrome headless + GSAP, quadro a quadro, sempre igual).
3. Sai um **MOV ProRes 4444 com transparência**, que o montador cola sobre o vídeo com `overlay`.
   O resultado fica em cache: a mesma lista com a mesma duração não renderiza de novo.

```python
from camada import renderizar_camada
renderizar_camada(elementos, duracao, "camada.mov", fps=60)
```

Teste rápido: `python camada.py exemplos/vitrine.json 14 renders/vitrine.mov` (≈ 75 s para 14 s a 60 fps).

## Requisitos

- Node 22+ e HyperFrames 0.9.26. Usa `D:\motion-ia\node_modules\.bin\hyperframes.cmd` se existir,
  senão `npx --yes hyperframes@0.9.26` (ou a variável `HYPERFRAMES_BIN`).
- GSAP 3.15 é carregado do jsDelivr no render (precisa de internet na primeira vez).
- Fonte: copie `C:\Windows\Fonts\impact.ttf` para `assets/fonts/impact.ttf`. Ela é da Microsoft e fica
  fora do git (`.gitignore`); serve para render local.

## Elementos

Coordenadas no quadro 1920x1080. Cores aceitam nome (`amarelo`, `roxo`, `roxoClaro`, `verde`,
`laranja`, `vermelho`, `branco`) ou hex.

| tipo | parâmetros | o que faz |
|---|---|---|
| `anel` | `x, y, r, texto?, cor?` | anel que se desenha com brilho, anel pontilhado girando por fora, pulso; com `texto` ganha etiqueta |
| `contorno` | `x, y, w, h, estilo: cantos\|linha, raio?, texto?` | cantoneiras de visor que fecham no alvo, ou retângulo que se desenha |
| `seta` | `de:[x,y], para:[x,y], curva?, espessura?, cor?` | seta curva que se desenha; a ponta estala ao chegar |
| `etiqueta` | `x, y, texto, sub?, lado?: esq\|dir, dist?` | ponto pulsante no alvo + linha com cotovelo + painel |
| `holofote` | `x, y, w, h, escuro?` | escurece a tela menos uma elipse |
| `palavra` | `texto ("linha1\|linha2"), x?, y?, tamanho?, cor?, destaque?` | letras em cascata; a linha destacada fica amarela com marca roxa por trás |
| `dica` | `n, titulo` | selo "DICA 07" + título no canto superior esquerdo |
| `bloco` | `n, titulo` | cartela de bloco com faixas diagonais e título em cascata |
| `botao` | `texto` com `{tri} {cir} {qua} {x} {esq} {dir} {cima} {baixo}` ou `{R1}`; `toques?` | comando com botões desenhados; `toques: 2` "aperta" duas vezes |
| `selo` | `texto, cor?, corTexto?` | etiqueta inclinada (ex.: TESTADO NO JOGO) |
| `alerta` | `texto, x?, y?` | triângulo de atenção que balança + texto |
| `contador` | `de, ate, prefixo?, sufixo?, rotulo?, x?, y?` | número que conta |

Zoom no detalhe e janela de webcam ficam no montador (`../estudio/montar.py`, ffmpeg), que também
converte as artes do plano para estes elementos (`para_biblioteca`).

## Decisões da auditoria de ferramentas (26/11/2026)

| Ferramenta | Decisão |
|---|---|
| HyperFrames (heygen-com) | **Usado**: motor desta biblioteca; renderiza com alpha, variáveis e lote; 448 blocos no catálogo (`npx hyperframes catalog`) para consulta |
| Motion Video Director (skill) | **Instalado** em `D:\motion-ia\.claude\skills`; referência de direção, tipografia e mixagem |
| MakeMyClip Editor | **A integrar depois**: remoção automática de retakes e checagem de corte (MIT, Node 24); o pipeline atual já transcreve e corta por silêncio |
| video-creator-skills (jdjf39) | **Avaliar**: `motionmaxxing` e `reel-editor` são guias úteis; `watch-video` repete o que já temos |
| video-skills (beachy) | **Não instalado**: depende de macOS (Swift) e DaVinci Resolve |
| mcp-video | **Não instalado**: repete o ffmpeg; a parte Remotion tem licença comercial própria |
| ComfyUI MCP | **Pendente de autorização**: recomendado o oficial (Comfy-Org); exige instalar o ComfyUI e modelos (vários GB); a RTX 3070 8 GB roda SDXL/Flux em fp8 |
