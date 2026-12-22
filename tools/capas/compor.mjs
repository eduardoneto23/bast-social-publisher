// Montagem local das capas do BAST com Sharp: fundo + personagem recortado (PNG com transparência, do rembg) + texto
// em duas cores (branco e a palavra de destaque em amarelo #ffde59). Substitui a montagem no Canva no fluxo econômico;
// o Canva continua como alternativa quando um recorte ou layout é recusado.
//
// Uso:
//   node compor.mjs capa <spec.json>        monta uma capa (e as prévias pequenas) e imprime um JSON com o resultado
//   node compor.mjs folha <saida.jpg> <img1> <img2> ...   folha numerada para comparar conceitos numa imagem só
//
// spec.json (caminhos relativos ao próprio spec):
// { "formato": "horizontal" | "vertical",
//   "fundo": "fundo.png",                  quadro real já recortado e tratado (recorte.ps1 -Fundo / thumb_tratar.py)
//   "acao": "acao.png", // segundo quadro real da horizontal
//   "personagem": "personagem.png",        opcional: recorte com transparência (recortar.py)
//   "altura_personagem": 640,              altura final em px (horizontal 640-724; vertical: largura 900-1080)
//   "lado_texto": "esquerda" | "direita",  o personagem vai no lado oposto
//   "posicao_texto": "baixo" | "topo",     padrão: baixo na fila (modelo do Canva), topo no perfil da produção
//   "espelhar_personagem": false,
//   "frase": "ROUBEI DA", "destaque": "POLÍCIA",   linha branca e linha amarela (destaque = uma palavra/expressão)
//   "saida": "thumbnail.png" }             horizontal: PNG 1280x720 até 2 MiB; vertical: JPG 1080x1920
//
// Vertical (padrão de capa única): um quadro real ocupa a capa, sem colagem. A chamada é UMA frase de 2 a 5 palavras
// em até 2 linhas, branca, e a palavra de "destaque" que estiver dentro dela fica amarela no lugar (se não estiver,
// entra no fim). Campos só do vertical:
//   "posicao_texto": "topo" | "meio" | "baixo" | <y do topo do bloco em px>   (dentro do recorte central 1080x1350)
//   "escurecer": true | false | 0.0-0.8     sombra suave só na faixa do texto (padrão 0.45)
//   "fundo_y": <px>                         topo do quadro quando ele é mais largo que 9:16 (padrão: centrado no
//                                           recorte central); a sobra em cima e embaixo é o próprio quadro desfocado
//   "proteger": [[x, y, w, h], ...]          áreas da capa que o texto não pode cobrir (rosto, mãos, objeto do assunto)
import fs from "node:fs";
import path from "node:path";
import sharp from "sharp";

const AMARELO = "#ffde59";
const MAX_BYTES = 2 * 1024 * 1024;
const FORMATOS = {
  horizontal: { w: 1280, h: 720, ext: ".png", margem: 40, fonte: [96, 140], larguraTexto: 720, previas: [[246, 138], [168, 94]] },
  vertical: { w: 1080, h: 1920, ext: ".jpg", margem: 40, fonte: [130, 200], larguraTexto: 960, previas: [[270, 480]] },
};
// Recorte central que o perfil do Instagram mostra (4:5): o que importa fica entre y=285 e y=1635.
const CENTRO = { y: 285, h: 1350 };

const esc = (s) => String(s).replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");

// Largura aproximada de um texto em Impact/Arial Black maiúsculo (proporção média medida: 0,56 da altura por letra).
const largura = (texto, tam) => [...texto].reduce((s, c) => s + (c === " " ? 0.28 : /[MW]/.test(c) ? 0.8 : /[IJ1]/.test(c) ? 0.32 : 0.56), 0) * tam;

function textoSvg(fmt, linhas, lado, posicao) {
  const [min, max] = fmt.fonte;
  const maxW = fmt.larguraTexto;
  let tam = max;
  while (tam > min && linhas.some((l) => largura(l.texto, tam) > maxW)) tam -= 2;
  const alturaLinha = tam * 0.95;
  const total = alturaLinha * linhas.length;
  const centro = fmt.w > fmt.h ? false : true; // vertical: texto centralizado (o perfil corta as bordas)
  const anchor = centro ? "middle" : lado === "direita" ? "end" : "start";
  const x = centro ? fmt.w / 2 : lado === "direita" ? fmt.w - fmt.margem : fmt.margem;
  let topo;
  if (fmt.w < fmt.h) topo = 1380; // capa vertical: faixa de texto do modelo aprovado (topo y≈1380)
  else topo = posicao === "topo" ? fmt.margem + 8 : fmt.h - fmt.margem - total + 10;
  const tspans = linhas.map((l, i) =>
    `<text x="${x}" y="${(topo + alturaLinha * (i + 1) - tam * 0.12).toFixed(0)}" text-anchor="${anchor}" font-size="${tam}" fill="${l.cor}">${esc(l.texto)}</text>`).join("");
  const svg = `<svg xmlns="http://www.w3.org/2000/svg" width="${fmt.w}" height="${fmt.h}">
  <defs><filter id="s" x="-10%" y="-10%" width="120%" height="130%"><feDropShadow dx="0" dy="${tam * 0.05}" stdDeviation="${tam * 0.06}" flood-color="#000" flood-opacity="0.85"/></filter></defs>
  <g font-family="Impact, 'Arial Black', 'Segoe UI Black', sans-serif" font-weight="900" stroke="#000" stroke-width="${(tam * 0.07).toFixed(1)}"
     stroke-linejoin="round" paint-order="stroke" filter="url(#s)">${tspans}</g></svg>`;
  return { svg: Buffer.from(svg), tam, caixa: { x: centro ? (fmt.w - maxW) / 2 : lado === "direita" ? fmt.w - fmt.margem - maxW : fmt.margem, y: topo, w: maxW, h: total } };
}

const svg1280 = (body) => Buffer.from('<svg xmlns="http://www.w3.org/2000/svg" width="1280" height="720">' + body + '</svg>');

async function painelDireito(arquivo) {
  const mascara = Buffer.from('<svg xmlns="http://www.w3.org/2000/svg" width="746" height="720"><path d="M168 0H746V720H8Z" fill="white"/></svg>');
  return sharp(arquivo).resize(746, 720, { fit: 'cover' }).ensureAlpha()
    .composite([{ input: mascara, blend: 'dest-in' }]).png().toBuffer();
}

async function fonteAjustada(texto, tamanho, limite) {
  if (!texto) return tamanho;
  const amostra = Buffer.from('<svg xmlns="http://www.w3.org/2000/svg" width="2048" height="160"><text x="8" y="125" fill="white" font-family="Impact,Arial Black,sans-serif" font-size="' + tamanho + '">' + esc(texto) + '</text></svg>');
  const { info } = await sharp(amostra).trim({ threshold: 2 }).png().toBuffer({ resolveWithObject: true });
  return Math.min(tamanho, Math.floor(tamanho * limite / Math.max(1, info.width)));
}

async function chamadaHorizontal(linhas, problemas) {
  const baixo = linhas.at(-1).texto;
  const alto = linhas.length > 1 ? linhas[0].texto : '';
  const a = await fonteAjustada(alto, 110, 500);
  const b = await fonteAjustada(baixo, 84, 488);
  if (Math.min(a, b) < 58) problemas.push('Encurte a chamada para leitura em 168x94.');
  const sombra = '<text x="6" y="552" fill="#12151b" stroke="#15161a" stroke-width="8" stroke-linejoin="round" font-size="' + a + '">' + esc(alto) + '</text>';
  const branco = '<text x="3" y="547" fill="#fffdf6" stroke="#1b1916" stroke-width="1" font-size="' + a + '">' + esc(alto) + '</text>';
  const tarja = 'M0 563H524L504 674H-3Z';
  const svg = svg1280('<defs><linearGradient id="papel" x1="0" x2="1" y1="0" y2="1"><stop offset="0" stop-color="#ffe66a"/><stop offset="1" stop-color="#ffca35"/></linearGradient></defs>' +
    '<g transform="translate(35,0) rotate(-2 0 580)" font-family="Impact,Arial Black,sans-serif" letter-spacing="-1">' + sombra + branco +
    '<path d="' + tarja + '" transform="translate(3 6)" fill="#151719" opacity=".83"/><path d="' + tarja + '" fill="url(#papel)"/>' +
    '<text x="12" y="650" font-size="' + b + '" fill="#161719" letter-spacing="-2">' + esc(baixo) + '</text></g>');
  return { svg, tam: b, caixa: { x: 30, y: alto ? 435 : 545, w: 530, h: alto ? 246 : 136 } };
}

// Largura real de um texto em Impact no tamanho pedido (renderiza e mede o que sobrou depois do trim).
async function medir(texto, tam) {
  const svg = Buffer.from(`<svg xmlns="http://www.w3.org/2000/svg" width="${Math.ceil(texto.length * tam * 0.9 + 40)}" height="${Math.ceil(tam * 1.4)}"><text x="10" y="${Math.round(tam * 1.1)}" fill="white" font-family="Impact, 'Arial Black', sans-serif" font-size="${tam}">${esc(texto)}</text></svg>`);
  const { info } = await sharp(svg).trim({ threshold: 2 }).png().toBuffer({ resolveWithObject: true });
  return info.width;
}

// Vertical: o quadro ocupa a capa. Recorte 9:16 vai direto (cover). Recorte mais largo (até 1:1, quando os
// personagens não cabem num 9:16 do gameplay 16:9) ocupa a largura toda, centrado no recorte central, e a sobra
// em cima e embaixo é o mesmo quadro ampliado e desfocado, com a emenda em degradê (sem moldura nem segunda cena).
async function fundoVertical(arquivo, spec, fmt) {
  const m = await sharp(arquivo).metadata();
  const razao = m.width / m.height;
  if (razao <= 9 / 16 + 0.02) {
    return { buf: await sharp(arquivo).resize(fmt.w, fmt.h, { fit: "cover", position: "attention" }).toBuffer(), faixa: { y: 0, h: fmt.h } };
  }
  const fh = Math.round(fmt.w / razao);
  const y = Math.round(spec.fundo_y ?? Math.max(0, Math.min(fmt.h - fh, CENTRO.y + (CENTRO.h - fh) / 2)));
  const nitida = await sharp(arquivo).resize(fmt.w, fh, { kernel: "lanczos3" }).png().toBuffer();
  const borda = Math.min(160, Math.round(fh * 0.14));
  const mascara = Buffer.from(`<svg xmlns="http://www.w3.org/2000/svg" width="${fmt.w}" height="${fh}"><defs><linearGradient id="m" x1="0" x2="0" y1="0" y2="1">
    <stop offset="0" stop-color="#fff" stop-opacity="${y > 0 ? 0 : 1}"/><stop offset="${(borda / fh).toFixed(3)}" stop-color="#fff"/>
    <stop offset="${(1 - borda / fh).toFixed(3)}" stop-color="#fff"/><stop offset="1" stop-color="#fff" stop-opacity="${y + fh < fmt.h ? 0 : 1}"/></linearGradient></defs>
    <rect width="${fmt.w}" height="${fh}" fill="url(#m)"/></svg>`);
  const suave = await sharp(nitida).ensureAlpha().composite([{ input: mascara, blend: "dest-in" }]).png().toBuffer();
  const desfoque = await sharp(arquivo).resize(fmt.w, fmt.h, { fit: "cover" }).blur(38).modulate({ brightness: 0.62, saturation: 0.9 }).png().toBuffer();
  const buf = await sharp(desfoque).composite([{ input: suave, left: 0, top: y }]).png().toBuffer();
  return { buf, faixa: { y, h: fh } };
}

// Vertical: UMA frase branca em até 2 linhas, com a palavra de destaque em amarelo no lugar. Contorno fino e
// sombra (sem o contorno preto grosso); a leitura em miniatura vem do tamanho e da sombra suave atrás da faixa.
async function textoVertical(fmt, spec, problemas) {
  const norm = (s) => s.normalize("NFD").replace(/[̀-ͯ]/g, "").replace(/[^A-Z0-9]/gi, "").toUpperCase();
  let frase = String(spec.frase || "").toUpperCase().trim();
  const destaque = String(spec.destaque || "").toUpperCase().trim();
  if (destaque && !norm(frase).includes(norm(destaque))) frase = `${frase} ${destaque}`.trim();
  const alvo = new Set(destaque.split(/\s+/).map(norm).filter(Boolean));
  const quebraManual = /[|\n]/.test(frase);
  const palavras = frase.replace(/[|\n]/g, " | ").split(/\s+/).filter(Boolean);
  const reais = palavras.filter((p) => p !== "|");
  if (reais.length < 2 || reais.length > 5) problemas.push(`chamada com ${reais.length} palavras (vertical: 2 a 5)`);

  const [min, max] = fmt.fonte;
  const maxW = fmt.larguraTexto;
  const larguraLinha = async (ws, tam) => medir(ws.join(" "), tam);
  // Opções de linhas: a quebra manual (| ou \n) ou todas as quebras possíveis em 1 ou 2 linhas.
  const opcoes = [];
  if (quebraManual) {
    const i = palavras.indexOf("|");
    opcoes.push([palavras.slice(0, i), palavras.slice(i + 1).filter((p) => p !== "|")].filter((l) => l.length));
  } else {
    opcoes.push([reais]);
    for (let i = 1; i < reais.length; i++) opcoes.push([reais.slice(0, i), reais.slice(i)]);
  }
  // Escolhe a opção com a maior fonte que cabe (1 linha só ganha se couber grande; senão a quebra mais equilibrada).
  let melhor = null;
  for (const linhas of opcoes) {
    const base = await Promise.all(linhas.map((l) => larguraLinha(l, 100)));
    const tam = Math.min(max, Math.floor(100 * maxW / Math.max(...base)));
    const nota = tam * (linhas.length === 1 ? 0.92 : 1);
    if (!melhor || nota > melhor.nota) melhor = { linhas, tam, nota };
  }
  let { linhas, tam } = melhor;
  if (tam < min) { problemas.push(`chamada longa demais para ler no celular (fonte ${tam}px)`); tam = min; }
  const alturaLinha = tam * 0.98;
  const total = alturaLinha * linhas.length;
  const pos = spec.posicao_texto ?? "topo";
  const topo = Math.round(typeof pos === "number" ? pos
    : pos === "baixo" ? CENTRO.y + CENTRO.h - 30 - total
      : pos === "meio" ? CENTRO.y + (CENTRO.h - total) / 2
        : CENTRO.y + 30);
  const larguras = await Promise.all(linhas.map((l) => larguraLinha(l, tam)));
  const caixa = { x: Math.round((fmt.w - Math.max(...larguras)) / 2), y: topo, w: Math.max(...larguras), h: Math.round(total) };
  const linhasSvg = linhas.map((l, i) => {
    const spans = l.map((p) => `<tspan fill="${alvo.has(norm(p)) ? AMARELO : "#ffffff"}">${esc(p)}</tspan>`).join(" ");
    return `<text x="${fmt.w / 2}" y="${(topo + alturaLinha * (i + 1) - tam * 0.13).toFixed(0)}" text-anchor="middle" font-size="${tam}">${spans}</text>`;
  }).join("");
  const opac = spec.escurecer === false ? 0 : typeof spec.escurecer === "number" ? spec.escurecer : 0.45;
  const pad = Math.round(tam * 0.7);
  const sombraFaixa = opac > 0 ? `<defs><linearGradient id="f" x1="0" x2="0" y1="0" y2="1"><stop offset="0" stop-color="#000" stop-opacity="0"/>
    <stop offset=".3" stop-color="#000" stop-opacity="${opac}"/><stop offset=".7" stop-color="#000" stop-opacity="${opac}"/><stop offset="1" stop-color="#000" stop-opacity="0"/></linearGradient></defs>
    <rect x="0" y="${topo - pad}" width="${fmt.w}" height="${Math.round(total + pad * 2)}" fill="url(#f)"/>` : "";
  const svg = `<svg xmlns="http://www.w3.org/2000/svg" width="${fmt.w}" height="${fmt.h}">${sombraFaixa}
  <defs><filter id="s" x="-10%" y="-20%" width="120%" height="150%"><feDropShadow dx="0" dy="${(tam * 0.04).toFixed(1)}" stdDeviation="${(tam * 0.07).toFixed(1)}" flood-color="#000" flood-opacity="0.9"/></filter></defs>
  <g font-family="Impact, 'Arial Black', 'Segoe UI Black', sans-serif" stroke="#000" stroke-opacity="0.85" stroke-width="${(tam * 0.03).toFixed(1)}"
     stroke-linejoin="round" paint-order="stroke" filter="url(#s)">${linhasSvg}</g></svg>`;
  if (linhas.length > 2) problemas.push("chamada com mais de 2 linhas");
  if (caixa.y < CENTRO.y || caixa.y + caixa.h > CENTRO.y + CENTRO.h) problemas.push("texto fora do recorte central (1080x1350)");
  for (const [x, y, w, h] of spec.proteger || []) {
    const sx = Math.max(0, Math.min(x + w, caixa.x + caixa.w) - Math.max(x, caixa.x));
    const sy = Math.max(0, Math.min(y + h, caixa.y + caixa.h) - Math.max(y, caixa.y));
    if (sx * sy > 0) problemas.push(`texto cobre a área protegida [${x}, ${y}, ${w}, ${h}]`);
  }
  return { svg: Buffer.from(svg), tam, caixa, linhas: linhas.map((l) => l.join(" ")) };
}

async function capa(specPath) {
  const base = path.dirname(path.resolve(specPath));
  const spec = JSON.parse(fs.readFileSync(specPath, "utf8").replace(/^﻿/, ""));
  const fmt = FORMATOS[spec.formato || "horizontal"];
  if (!fmt) throw new Error(`formato inválido: ${spec.formato}`);
  const abs = (p) => (p ? path.resolve(base, p) : null);
  const ladoTexto = spec.lado_texto === "direita" ? "direita" : "esquerda";
  const posicao = spec.posicao_texto || "baixo";
  const problemas = [];

  const horizontal = fmt === FORMATOS.horizontal;
  // Fundo: preenche a tela inteira (cover), sem esticar. Vertical: quadro único (ver fundoVertical).
  let faixaFundo = null;
  let fundo;
  if (horizontal) fundo = await sharp(abs(spec.fundo)).resize(fmt.w, fmt.h, { fit: "cover", position: "attention" }).toBuffer();
  else ({ buf: fundo, faixa: faixaFundo } = await fundoVertical(abs(spec.fundo), spec, fmt));
  const camadas = [];
  if (horizontal) {
    const sombra = svg1280('<defs><linearGradient id="b" x1="0" x2="0" y1="0" y2="1"><stop offset=".52" stop-color="#100d0a" stop-opacity="0"/><stop offset=".78" stop-color="#110b08" stop-opacity=".45"/><stop offset="1" stop-color="#0c0a08" stop-opacity=".88"/></linearGradient></defs><rect width="720" height="720" fill="url(#b)"/>');
    camadas.push({ input: sombra });
    if (spec.acao) {
      camadas.push({ input: await painelDireito(abs(spec.acao)), left: 534, top: 0 });
      const divisao = svg1280('<path d="M701 0L541 720" stroke="#111518" stroke-opacity=".55" stroke-width="10"/><path d="M702 0L542 720" stroke="#f7e5af" stroke-width="4"/>');
      camadas.push({ input: divisao });
    }
  }

  // Personagem recortado: altura pedida, base encostada embaixo, no lado oposto ao texto.
  let caixaPersonagem = null;
  if (!horizontal && spec.personagem) {
    const meta = await sharp(abs(spec.personagem)).metadata();
    if (!meta.hasAlpha) problemas.push("personagem sem transparência: recorte com recortar.py antes de montar");
    const alvoH = Math.round(spec.altura_personagem || (fmt.w > fmt.h ? 660 : 1100));
    let p = sharp(abs(spec.personagem)).resize({ height: alvoH, fit: "inside", kernel: "lanczos3" });
    if (spec.espelhar_personagem) p = p.flop();
    const buf = await p.png().toBuffer();
    const pm = await sharp(buf).metadata();
    const maxW = fmt.w > fmt.h ? Math.round(fmt.w * 0.62) : fmt.w;
    const pb = pm.width > maxW ? await sharp(buf).resize({ width: maxW }).png().toBuffer() : buf;
    const fm = await sharp(pb).metadata();
    const left = fmt.w > fmt.h ? (ladoTexto === "esquerda" ? fmt.w - fm.width : 0) : Math.round((fmt.w - fm.width) / 2);
    const top = fmt.w > fmt.h ? fmt.h - fm.height : Math.max(0, Math.min(fmt.h - fm.height, Math.round(1500 - fm.height)));
    caixaPersonagem = { x: left, y: top, w: fm.width, h: fm.height };
    camadas.push({ input: pb, left: Math.max(0, left), top: Math.max(0, top) });
  }

  // Texto: linha branca + linha amarela (a palavra de destaque), contorno e sombra para ler pequeno.
  const linhas = [];
  if (spec.frase) linhas.push({ texto: String(spec.frase).toUpperCase().trim(), cor: "#ffffff" });
  if (spec.destaque) linhas.push({ texto: String(spec.destaque).toUpperCase().trim(), cor: AMARELO });
  let infoTexto = null;
  if (!horizontal && linhas.length) {
    const t = await textoVertical(fmt, spec, problemas);
    camadas.push({ input: t.svg, left: 0, top: 0 });
    infoTexto = { tamanho: t.tam, caixa: t.caixa, linhas: t.linhas };
  } else if (linhas.length) {
    const palavras = linhas.map((l) => l.texto).join(" ").split(/\s+/).filter(Boolean).length;
    if (palavras < 1 || palavras > 5) problemas.push(`frase com ${palavras} palavras (perfil: 2 a 5)`);
    const t = horizontal ? await chamadaHorizontal(linhas, problemas) : textoSvg(fmt, linhas, ladoTexto, posicao);
    camadas.push({ input: t.svg, left: 0, top: 0 });
    infoTexto = { tamanho: t.tam, caixa: t.caixa };
  }

  const saida = abs(spec.saida || `capa${fmt.ext}`);
  fs.mkdirSync(path.dirname(saida), { recursive: true });
  const tmp = saida + ".part" + fmt.ext;
  let img = sharp(fundo).composite(camadas);
  img = fmt.ext === ".png" ? img.png({ compressionLevel: 9, palette: false }) : img.jpeg({ quality: 90, mozjpeg: true });
  await img.toFile(tmp);
  // PNG acima de 2 MiB: recomprime com paleta (o YouTube aceita até 2 MB).
  if (fmt.ext === ".png" && fs.statSync(tmp).size > MAX_BYTES) {
    await sharp(fundo).composite(camadas).png({ palette: true, quality: 95, effort: 10 }).toFile(tmp + "2.png");
    fs.renameSync(tmp + "2.png", tmp);
  }
  fs.renameSync(tmp, saida);

  // Conferência do arquivo final: reabre e mede.
  const fim = await sharp(saida).metadata();
  const bytes = fs.statSync(saida).size;
  if (fim.width !== fmt.w || fim.height !== fmt.h) problemas.push(`saída ${fim.width}x${fim.height} (esperado ${fmt.w}x${fmt.h})`);
  if (bytes > MAX_BYTES) problemas.push(`saída com ${(bytes / 1048576).toFixed(2)} MiB (limite 2 MiB)`);
  if (caixaPersonagem && infoTexto) {
    const a = caixaPersonagem, b = infoTexto.caixa;
    const sob = Math.max(0, Math.min(a.x + a.w, b.x + b.w) - Math.max(a.x, b.x)) * Math.max(0, Math.min(a.y + a.h, b.y + b.h) - Math.max(a.y, b.y));
    if (fmt.w > fmt.h && sob > 0.25 * b.w * b.h) problemas.push("texto cobre parte grande do personagem");
  }

  // Prévias pequenas (horizontal 246x138 e 168x94; vertical: o recorte central que o perfil do Instagram mostra).
  const previas = [];
  const stem = saida.replace(/\.[^.]+$/, "");
  if (spec.previas !== false && !horizontal) {
    // Vertical: a capa inteira em 180x320 (miniatura do Reels/Shorts) e o recorte central 4:5 (grade do perfil).
    const cheia = `${stem}.previa-180x320.png`;
    await sharp(saida).resize(180, 320).png().toFile(cheia);
    const centro = `${stem}.previa-centro-216x270.png`;
    await sharp(saida).extract({ left: 0, top: CENTRO.y, width: fmt.w, height: CENTRO.h }).resize(216, 270).png().toFile(centro);
    previas.push(cheia, centro);
  } else if (spec.previas !== false) {
    for (const [w, h] of fmt.previas) {
      const p = `${stem}.previa-${w}x${h}.png`;
      if (fmt.w > fmt.h) await sharp(saida).resize(w, h).png().toFile(p);
      else await sharp(saida).extract({ left: 0, top: Math.round((fmt.h - fmt.w * 1.25) / 2), width: fmt.w, height: Math.round(fmt.w * 1.25) }).resize(w, Math.round(w * 1.25)).png().toFile(p);
      previas.push(p);
    }
  }
  return { arquivo: saida, formato: fim.format, largura: fim.width, altura: fim.height, bytes, texto: infoTexto, personagem: caixaPersonagem, fundo: faixaFundo, previas, problemas };
}

async function folha(saida, imagens) {
  // Prévias numeradas lado a lado (3 por linha), cada uma com o número grande no canto: uma leitura só para comparar.
  const cols = Math.min(3, imagens.length), w = 480;
  const metas = await Promise.all(imagens.map((i) => sharp(i).metadata()));
  const h = Math.round(w * (metas[0].height / metas[0].width));
  const linhas = Math.ceil(imagens.length / cols);
  const tiles = await Promise.all(imagens.map(async (img, i) => {
    const num = Buffer.from(`<svg xmlns="http://www.w3.org/2000/svg" width="${w}" height="${h}"><rect x="0" y="0" width="64" height="56" fill="#000" opacity="0.75"/><text x="32" y="44" text-anchor="middle" font-family="Arial Black, sans-serif" font-size="40" fill="#ffde59">${i + 1}</text></svg>`);
    const buf = await sharp(img).resize(w, h).composite([{ input: num, left: 0, top: 0 }]).png().toBuffer();
    return { input: buf, left: (i % cols) * (w + 8), top: Math.floor(i / cols) * (h + 8) };
  }));
  await sharp({ create: { width: cols * (w + 8) - 8, height: linhas * (h + 8) - 8, channels: 3, background: "#141414" } })
    .composite(tiles).jpeg({ quality: 82 }).toFile(saida);
  return { folha: saida, itens: imagens.map((p, i) => ({ n: i + 1, arquivo: p })) };
}

const [cmd, ...args] = process.argv.slice(2);
try {
  const r = cmd === "capa" ? await capa(args[0]) : cmd === "folha" ? await folha(args[0], args.slice(1)) : null;
  if (!r) throw new Error("uso: node compor.mjs capa <spec.json> | folha <saida.jpg> <imagens...>");
  console.log(JSON.stringify(r));
  process.exit(r.problemas?.length ? 2 : 0);
} catch (e) {
  console.error(e.message);
  process.exit(1);
}
