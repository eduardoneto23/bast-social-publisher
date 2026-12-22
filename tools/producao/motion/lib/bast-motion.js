/*
 * Biblioteca BAST de motion graphics (HyperFrames + GSAP).
 *
 * Cada cena chama BastMotion.montar(elementos, duracao). Cada elemento é um objeto:
 *   { tipo, t0, t1, ...parâmetros }   (t0/t1 em segundos dentro da cena; coordenadas do quadro 1920x1080)
 * Tipos: anel, contorno, seta, etiqueta, holofote, palavra, dica, bloco, botao, selo, alerta, contador.
 * Tudo é função do tempo da timeline (sem relógio, sem aleatório): o render é sempre igual.
 */
(function () {
  const NS = "http://www.w3.org/2000/svg";
  const _r = document.getElementById("root");
  const W = +(_r && _r.dataset.width) || 1920, H = +(_r && _r.dataset.height) || 1080;
  const COR = { amarelo: "#ffde59", roxo: "#9d2bff", roxoClaro: "#c38bff", noite: "#12061f", branco: "#ffffff",
                laranja: "#ff9628", verde: "#46e178", vermelho: "#ff4b5c" };
  const cor = (c, padrao) => (c ? (COR[c] || c) : padrao);

  const div = (cls, pai) => { const e = document.createElement("div"); if (cls) e.className = cls; if (pai) pai.appendChild(e); return e; };
  const svg = (tag, attrs, pai) => {
    const e = document.createElementNS(NS, tag);
    for (const k in attrs) e.setAttribute(k, attrs[k]);
    if (pai) pai.appendChild(e);
    return e;
  };
  const caixaSvg = (pai, x, y, w, h) => {
    const s = svg("svg", { width: w, height: h, viewBox: `${x} ${y} ${w} ${h}` });
    s.style.position = "absolute"; s.style.left = x + "px"; s.style.top = y + "px";
    pai.appendChild(s);
    return s;
  };
  const brilho = (c, r) => `drop-shadow(0 0 ${r}px ${c}) drop-shadow(0 4px 6px rgba(0,0,0,.55))`;

  /* ------------------------------------------------------------------ elementos */

  // Anel que se desenha, com anel pontilhado girando por fora e etiqueta opcional.
  function anel(p, raiz, tl) {
    const x = p.x, y = p.y, r = p.r || 80, c = cor(p.cor, COR.amarelo);
    const g = div("bm", raiz); g.style.opacity = 1;
    const s = caixaSvg(g, x - r - 40, y - r - 40, 2 * r + 80, 2 * r + 80);
    s.style.filter = brilho(c + "aa", 10);
    const sombra = svg("circle", { cx: x, cy: y, r, fill: "none", stroke: "rgba(0,0,0,.5)", "stroke-width": 16, pathLength: 1,
                                    "stroke-dasharray": 1, "stroke-dashoffset": 1, transform: `rotate(-90 ${x} ${y})` }, s);
    const linha = svg("circle", { cx: x, cy: y, r, fill: "none", stroke: c, "stroke-width": 8, "stroke-linecap": "round",
                                   pathLength: 1, "stroke-dasharray": 1, "stroke-dashoffset": 1, transform: `rotate(-90 ${x} ${y})` }, s);
    const fora = svg("circle", { cx: x, cy: y, r: r + 18, fill: "none", stroke: cor(p.cor2, COR.roxoClaro), "stroke-width": 3,
                                  "stroke-dasharray": "6 12", opacity: 0 }, s);
    const t0 = p.t0, t1 = p.t1;
    tl.to([linha, sombra], { attr: { "stroke-dashoffset": 0 }, duration: 0.42, ease: "power3.inOut" }, t0);
    tl.fromTo(s, { scale: 0.82, transformOrigin: `${x}px ${y}px` }, { scale: 1, duration: 0.5, ease: "back.out(2.2)" }, t0);
    tl.to(fora, { opacity: 0.9, duration: 0.25 }, t0 + 0.3);
    tl.fromTo(fora, { rotation: 0, svgOrigin: `${x} ${y}` }, { rotation: 90 * (t1 - t0), svgOrigin: `${x} ${y}`, duration: t1 - t0, ease: "none" }, t0);
    tl.to(s, { scale: 1.07, duration: 0.16, ease: "power2.out", yoyo: true, repeat: 1 }, t0 + 0.5);
    tl.to(g, { opacity: 0, duration: 0.22, ease: "power2.in" }, t1 - 0.22);
    tl.to(s, { scale: 1.18, duration: 0.22, ease: "power2.in" }, t1 - 0.22);
    if (p.texto) etiqueta({ ...p, alvoR: r + 10, semPonto: true }, raiz, tl);
  }

  // Contorno retangular: "linha" (retângulo que se desenha) ou "cantos" (cantoneiras de visor que fecham).
  function contorno(p, raiz, tl) {
    const x = p.x, y = p.y, w = p.w, h = p.h, rr = p.raio ?? 16, c = cor(p.cor, COR.amarelo);
    const x0 = x - w / 2, y0 = y - h / 2;
    const g = div("bm", raiz); g.style.opacity = 1;
    const s = caixaSvg(g, x0 - 60, y0 - 60, w + 120, h + 120);
    s.style.filter = brilho(c + "99", 9);
    const t0 = p.t0, t1 = p.t1;
    const fundo = svg("rect", { x: x0, y: y0, width: w, height: h, rx: rr, fill: c, opacity: 0 }, s);
    tl.to(fundo, { opacity: 0.08, duration: 0.3 }, t0 + 0.2);
    if ((p.estilo || "cantos") === "linha") {
      const sombra = svg("rect", { x: x0, y: y0, width: w, height: h, rx: rr, fill: "none", stroke: "rgba(0,0,0,.5)", "stroke-width": 15, pathLength: 1, "stroke-dasharray": 1, "stroke-dashoffset": 1 }, s);
      const ln = svg("rect", { x: x0, y: y0, width: w, height: h, rx: rr, fill: "none", stroke: c, "stroke-width": 7, pathLength: 1, "stroke-dasharray": 1, "stroke-dashoffset": 1 }, s);
      tl.to([ln, sombra], { attr: { "stroke-dashoffset": 0 }, duration: 0.5, ease: "power3.inOut" }, t0);
    } else {
      const L = Math.min(w, h) * 0.28 + 14;
      const cantos = [[x0, y0, 1, 1], [x0 + w, y0, -1, 1], [x0, y0 + h, 1, -1], [x0 + w, y0 + h, -1, -1]];
      cantos.forEach(([cx, cy, dx, dy], i) => {
        const d = `M ${cx} ${cy + dy * L} L ${cx} ${cy + dy * rr} Q ${cx} ${cy} ${cx + dx * rr} ${cy} L ${cx + dx * L} ${cy}`;
        const gg = svg("g", {}, s);
        svg("path", { d, fill: "none", stroke: "rgba(0,0,0,.55)", "stroke-width": 16, "stroke-linecap": "round" }, gg);
        svg("path", { d, fill: "none", stroke: c, "stroke-width": 8, "stroke-linecap": "round" }, gg);
        tl.fromTo(gg, { x: -dx * 70, y: -dy * 70, opacity: 0 }, { x: 0, y: 0, opacity: 1, duration: 0.42, ease: "back.out(1.8)" }, t0 + i * 0.03);
      });
    }
    tl.fromTo(s, { scale: 1.06, transformOrigin: `${x}px ${y}px` }, { scale: 1, duration: 0.5, ease: "power3.out" }, t0);
    tl.to(g, { opacity: 0, duration: 0.2, ease: "power2.in" }, t1 - 0.2);
    if (p.texto) etiqueta({ ...p, alvoW: w, alvoH: h, semPonto: true }, raiz, tl);
  }

  // Seta curva que se desenha, com ponta que estala ao chegar.
  function seta(p, raiz, tl) {
    const [ax, ay] = p.de, [bx, by] = p.para, c = cor(p.cor, COR.amarelo);
    const dx = bx - ax, dy = by - ay, len = Math.hypot(dx, dy) || 1;
    const curva = p.curva ?? 0.25;
    const qx = (ax + bx) / 2 - (dy / len) * len * curva, qy = (ay + by) / 2 + (dx / len) * len * curva;
    const g = div("bm", raiz); g.style.opacity = 1;
    const minx = Math.min(ax, bx, qx) - 60, miny = Math.min(ay, by, qy) - 60;
    const s = caixaSvg(g, minx, miny, Math.max(ax, bx, qx) - minx + 60, Math.max(ay, by, qy) - miny + 60);
    s.style.filter = brilho(c + "88", 8);
    const d = `M ${ax} ${ay} Q ${qx} ${qy} ${bx} ${by}`;
    const esp = p.espessura || 9;
    const sombra = svg("path", { d, fill: "none", stroke: "rgba(0,0,0,.55)", "stroke-width": esp + 8, "stroke-linecap": "round", pathLength: 1, "stroke-dasharray": 1, "stroke-dashoffset": 1 }, s);
    const ln = svg("path", { d, fill: "none", stroke: c, "stroke-width": esp, "stroke-linecap": "round", pathLength: 1, "stroke-dasharray": 1, "stroke-dashoffset": 1 }, s);
    const ang = Math.atan2(by - qy, bx - qx) * 180 / Math.PI;
    const k = esp * 3.2;
    const ponta = svg("path", { d: `M ${bx + k * 0.35} ${by} L ${bx - k} ${by - k * 0.8} L ${bx - k * 0.55} ${by} L ${bx - k} ${by + k * 0.8} Z`,
                                fill: c, stroke: "rgba(0,0,0,.6)", "stroke-width": 3, "stroke-linejoin": "round", transform: `rotate(${ang} ${bx} ${by})` }, s);
    const t0 = p.t0, t1 = p.t1;
    tl.to([ln, sombra], { attr: { "stroke-dashoffset": 0 }, duration: 0.45, ease: "power2.inOut" }, t0);
    tl.fromTo(ponta, { scale: 0, svgOrigin: `${bx} ${by}` }, { scale: 1, svgOrigin: `${bx} ${by}`, duration: 0.3, ease: "back.out(3)" }, t0 + 0.38);
    tl.to(ponta, { x: Math.cos(ang * Math.PI / 180) * 10, y: Math.sin(ang * Math.PI / 180) * 10, duration: 0.14, yoyo: true, repeat: 1, ease: "power1.inOut" }, t0 + 0.7);
    tl.to(g, { opacity: 0, duration: 0.2, ease: "power2.in" }, t1 - 0.2);
  }

  // Etiqueta ligada ao alvo: ponto pulsante + linha com cotovelo + painel.
  function etiqueta(p, raiz, tl) {
    const x = p.x, y = p.y, t0 = p.t0 + (p.semPonto ? 0.3 : 0), t1 = p.t1;
    const lado = p.lado || (x > W * 0.55 ? "esq" : "dir");
    const vert = p.vert ?? (y > H * 0.55 ? -1 : 1);
    const folga = p.alvoR || (p.alvoW ? Math.max(p.alvoW, p.alvoH) / 2 : 14);
    const dist = p.dist || 120;
    // painel
    const caixa = div("bm bm-etq", raiz);
    const barra = div("bm-etq-barra", caixa);
    const corpo = div("bm-etq-corpo", caixa);
    const tt = div("bm-etq-t", corpo); tt.textContent = p.texto;
    if (p.sub) { const ss = div("bm-etq-s", corpo); ss.textContent = p.sub; }
    caixa.style.visibility = "hidden"; caixa.style.opacity = 1;
    const bw = caixa.offsetWidth, bh = caixa.offsetHeight;
    caixa.style.visibility = "";
    let ex = lado === "esq" ? x - folga * 0.7 - dist : x + folga * 0.7 + dist;
    let ey = y + vert * (folga * 0.7 + dist * 0.55);
    let px = lado === "esq" ? ex - bw : ex;
    let py = ey - bh / 2;
    px = Math.max(30, Math.min(W - bw - 30, px)); py = Math.max(30, Math.min(H - bh - 30, py));
    ex = lado === "esq" ? px + bw : px; ey = py + bh / 2;
    caixa.style.left = px + "px"; caixa.style.top = py + "px"; caixa.style.opacity = 0;
    // linha
    const g = div("bm", raiz); g.style.opacity = 1;
    const sx = x + (lado === "esq" ? -1 : 1) * folga * 0.7, sy = y + vert * folga * 0.7;
    const s = caixaSvg(g, Math.min(sx, ex) - 30, Math.min(sy, ey) - 30, Math.abs(ex - sx) + 60, Math.abs(ey - sy) + 60);
    const mx = sx + (ex - sx) * 0.35;
    const d = `M ${sx} ${sy} L ${mx} ${ey} L ${ex} ${ey}`;
    svg("path", { d, fill: "none", stroke: "rgba(0,0,0,.55)", "stroke-width": 9, pathLength: 1, "stroke-dasharray": 1, "stroke-dashoffset": 1, class: "ln" }, s);
    svg("path", { d, fill: "none", stroke: COR.amarelo, "stroke-width": 4, pathLength: 1, "stroke-dasharray": 1, "stroke-dashoffset": 1, class: "ln" }, s);
    if (!p.semPonto) {
      const pt = svg("circle", { cx: x, cy: y, r: 11, fill: COR.amarelo, stroke: "#000", "stroke-width": 3 }, s);
      const onda = svg("circle", { cx: x, cy: y, r: 11, fill: "none", stroke: COR.amarelo, "stroke-width": 3 }, s);
      tl.fromTo(pt, { scale: 0, svgOrigin: `${x} ${y}` }, { scale: 1, svgOrigin: `${x} ${y}`, duration: 0.3, ease: "back.out(3)" }, t0);
      tl.fromTo(onda, { scale: 1, opacity: 0.9, svgOrigin: `${x} ${y}` }, { scale: 3.4, opacity: 0, svgOrigin: `${x} ${y}`, duration: 0.8, ease: "power2.out" }, t0 + 0.1);
    }
    tl.to(s.querySelectorAll(".ln"), { attr: { "stroke-dashoffset": 0 }, duration: 0.35, ease: "power2.inOut" }, t0 + 0.1);
    tl.set(caixa, { opacity: 1 }, t0 + 0.35);
    tl.fromTo(caixa, { clipPath: lado === "esq" ? "inset(0 0 0 100%)" : "inset(0 100% 0 0)" }, { clipPath: "inset(0 0% 0 0%)", duration: 0.35, ease: "power3.out" }, t0 + 0.35);
    tl.fromTo(tt, { x: lado === "esq" ? 30 : -30, opacity: 0 }, { x: 0, opacity: 1, duration: 0.35, ease: "power3.out" }, t0 + 0.45);
    tl.to([caixa, g], { opacity: 0, duration: 0.2, ease: "power2.in" }, t1 - 0.2);
  }

  // Holofote: escurece tudo menos uma elipse em volta do alvo.
  function holofote(p, raiz, tl) {
    const e = div("bm-full", raiz);
    const w = p.w || 360, h = p.h || w;
    const m = `radial-gradient(ellipse ${w / 2}px ${h / 2}px at ${p.x}px ${p.y}px, transparent 72%, #000 100%)`;
    e.style.background = `rgba(0,0,0,${p.escuro ?? 0.58})`;
    e.style.webkitMaskImage = m; e.style.maskImage = m;
    tl.to(e, { opacity: 1, duration: 0.35, ease: "power2.out" }, p.t0);
    tl.to(e, { opacity: 0, duration: 0.3, ease: "power2.in" }, p.t1 - 0.3);
  }

  // Palavra-chave cinética: letras entram em cascata; linha destacada ganha marca roxa por trás.
  function palavra(p, raiz, tl) {
    const caixa = div("bm bm-palavra", raiz);
    const linhas = String(p.texto).split("|");
    const tam = p.tamanho || 120;
    const dest = p.destaque ?? (linhas.length > 1 ? linhas.length - 1 : -1);
    const letras = [], marcas = [];
    linhas.forEach((l, i) => {
      const ln = div("bm-linha bm-impact bm-contorno bm-sombra", caixa);
      ln.style.fontSize = tam + "px";
      ln.style.color = i === dest ? cor(p.corDestaque, COR.amarelo) : cor(p.cor, COR.branco);
      if (i === dest && p.marca !== false) { const mk = div("bm-marca", ln); marcas.push(mk); }
      for (const ch of l) {
        const sp = document.createElement("span"); sp.className = "bm-letra"; sp.textContent = ch === " " ? " " : ch;
        ln.appendChild(sp); letras.push(sp);
      }
    });
    caixa.style.visibility = "hidden"; caixa.style.opacity = 1;
    const bw = caixa.offsetWidth, bh = caixa.offsetHeight;
    caixa.style.visibility = ""; caixa.style.opacity = 0;
    const cx = p.x ?? 860, cy = p.y ?? 800;
    caixa.style.left = Math.max(40, Math.min(W - bw - 40, cx - bw / 2)) + "px";
    caixa.style.top = Math.max(30, Math.min(H - bh - 30, cy - bh / 2)) + "px";
    const t0 = p.t0, t1 = p.t1;
    tl.set(caixa, { opacity: 1 }, t0);
    tl.fromTo(letras, { yPercent: 55, scale: 1.7, opacity: 0, rotation: (i) => (i % 2 ? 6 : -6) },
              { yPercent: 0, scale: 1, opacity: 1, rotation: 0, duration: 0.34, ease: "back.out(2.4)", stagger: Math.min(0.03, 0.4 / letras.length) }, t0);
    marcas.forEach((mk) => tl.to(mk, { scaleX: 1, duration: 0.32, ease: "power3.out" }, t0 + 0.12));
    tl.fromTo(caixa, { scale: 0.96, transformOrigin: "50% 50%" }, { scale: 1.035, duration: t1 - t0, ease: "none" }, t0);
    tl.to(letras, { yPercent: -40, opacity: 0, duration: 0.18, ease: "power2.in", stagger: Math.min(0.012, 0.15 / letras.length) }, t1 - 0.24);
    marcas.forEach((mk) => tl.to(mk, { scaleX: 0, transformOrigin: "100% 50%", duration: 0.2, ease: "power2.in" }, t1 - 0.24));
  }

  // Selo "DICA 07 / TÍTULO" no canto superior esquerdo.
  function dica(p, raiz, tl) {
    const caixa = div("bm bm-dica", raiz);
    caixa.style.left = (p.x ?? 46) + "px"; caixa.style.top = (p.y ?? 40) + "px";
    const num = div("bm-dica-num", caixa);
    const rot = div("bm-dica-rot", num); rot.textContent = "DICA";
    const n = div("bm-dica-n", num); n.textContent = String(p.n).padStart(2, "0");
    let tit = null, linha = null, txt = null;
    if (p.titulo) {
      tit = div("bm-dica-tit", caixa);
      txt = document.createElement("span"); txt.textContent = p.titulo; tit.appendChild(txt);
      linha = div("bm-dica-linha", tit);
    }
    const t0 = p.t0, t1 = p.t1;
    tl.set(caixa, { opacity: 1 }, t0);
    tl.fromTo(num, { x: -260, skewX: -12 }, { x: 0, skewX: 0, duration: 0.45, ease: "back.out(1.7)" }, t0);
    tl.fromTo(n, { scale: 1.8, opacity: 0 }, { scale: 1, opacity: 1, duration: 0.3, ease: "back.out(2.5)" }, t0 + 0.18);
    if (tit) {
      tl.fromTo(tit, { clipPath: "inset(0 100% 0 0)" }, { clipPath: "inset(0 0% 0 0)", duration: 0.42, ease: "power3.out" }, t0 + 0.16);
      tl.fromTo(txt, { x: -40, opacity: 0 }, { x: 0, opacity: 1, duration: 0.4, ease: "power3.out" }, t0 + 0.26);
      tl.to(linha, { scaleX: 1, duration: 0.4, ease: "power2.out" }, t0 + 0.42);
      tl.to(tit, { clipPath: "inset(0 100% 0 0)", duration: 0.28, ease: "power3.in" }, t1 - 0.36);
    }
    tl.to(num, { x: -280, duration: 0.3, ease: "back.in(1.6)" }, t1 - 0.3);
  }

  // Cartela de bloco: fundo escurece, faixas diagonais entram, título em cascata.
  function bloco(p, raiz, tl) {
    const e = div("bm-full", raiz);
    const fundo = div("bm-bloco-fundo", e);
    const fb = div("bm-faixa bm-faixa-b", e), fa = div("bm-faixa bm-faixa-a", e), fc = div("bm-faixa bm-faixa-c", e);
    const tx = div("bm-bloco-txt", e);
    const n = div("bm-bloco-n", tx); n.textContent = "BLOCO " + p.n;
    const t = div("bm-bloco-t bm-impact bm-contorno", tx);
    t.style.fontSize = (p.tamanho || 150) + "px"; t.style.webkitTextStroke = "10px #2a0650";
    const letras = [];
    for (const ch of p.titulo.toUpperCase()) { const sp = document.createElement("span"); sp.style.display = "inline-block"; sp.textContent = ch === " " ? " " : ch; t.appendChild(sp); letras.push(sp); }
    const t0 = p.t0, t1 = p.t1;
    tl.set(e, { opacity: 1 }, t0);
    tl.fromTo(fundo, { opacity: 0 }, { opacity: 1, duration: 0.3 }, t0);
    tl.fromTo(fb, { xPercent: 110 }, { xPercent: 0, duration: 0.45, ease: "power4.out" }, t0);
    tl.fromTo(fa, { xPercent: 110 }, { xPercent: 0, duration: 0.45, ease: "power4.out" }, t0 + 0.06);
    tl.fromTo(fc, { xPercent: -110 }, { xPercent: 0, duration: 0.5, ease: "power4.out" }, t0 + 0.12);
    tl.fromTo(n, { y: 30, opacity: 0, letterSpacing: "0.9em" }, { y: 0, opacity: 1, letterSpacing: "0.42em", duration: 0.45, ease: "power3.out" }, t0 + 0.2);
    tl.fromTo(letras, { y: 90, opacity: 0, scale: 1.4 }, { y: 0, opacity: 1, scale: 1, duration: 0.4, ease: "back.out(2)", stagger: 0.025 }, t0 + 0.22);
    tl.to([fa, fb], { xPercent: -115, duration: 0.35, ease: "power3.in", stagger: 0.04 }, t1 - 0.38);
    tl.to(fc, { xPercent: 115, duration: 0.35, ease: "power3.in" }, t1 - 0.38);
    tl.to([tx, fundo], { opacity: 0, duration: 0.25 }, t1 - 0.3);
  }

  // Botões de PlayStation e teclas desenhados.
  const PS = {
    tri: ["#46e1a0", (g) => svg("path", { d: "M33 17 L50 46 L16 46 Z", fill: "none", stroke: "#46e1a0", "stroke-width": 5, "stroke-linejoin": "round" }, g)],
    cir: ["#ff4b6a", (g) => svg("circle", { cx: 33, cy: 33, r: 15, fill: "none", stroke: "#ff4b6a", "stroke-width": 5 }, g)],
    qua: ["#ec6ed2", (g) => svg("rect", { x: 19, y: 19, width: 28, height: 28, rx: 2, fill: "none", stroke: "#ec6ed2", "stroke-width": 5 }, g)],
    x: ["#6aa8ff", (g) => { svg("path", { d: "M20 20 L46 46 M46 20 L20 46", stroke: "#6aa8ff", "stroke-width": 5, "stroke-linecap": "round" }, g); }],
  };
  function glifo(nome, pai) {
    if (PS[nome]) {
      const s = svg("svg", { class: "bm-glifo", viewBox: "0 0 66 66" }, pai);
      svg("circle", { cx: 33, cy: 33, r: 30, fill: "#1a1026", stroke: "#fff", "stroke-width": 3 }, s);
      PS[nome][1](s);
      return s;
    }
    const setas = { esq: "◀", dir: "▶", cima: "▲", baixo: "▼" };
    const t = div("bm-tecla", pai);
    t.textContent = setas[nome] || nome.toUpperCase();
    return t;
  }
  function botao(p, raiz, tl) {
    const caixa = div("bm bm-botao", raiz);
    const toques = [];
    String(p.texto).split(/(\{[^}]+\})/).forEach((pc) => {
      if (!pc) return;
      const m = pc.match(/^\{(.+)\}$/);
      if (m) toques.push(glifo(m[1], caixa));
      else { const s = document.createElement("span"); s.className = "bm-botao-txt"; s.textContent = pc.trim(); if (pc.trim()) caixa.appendChild(s); }
    });
    caixa.style.visibility = "hidden"; caixa.style.opacity = 1;
    const bw = caixa.offsetWidth, bh = caixa.offsetHeight;
    caixa.style.visibility = ""; caixa.style.opacity = 0;
    const cx = p.x ?? 780, cy = p.y ?? 960;
    caixa.style.left = Math.max(30, Math.min(W - bw - 30, cx - bw / 2)) + "px";
    caixa.style.top = (cy - bh / 2) + "px";
    const t0 = p.t0, t1 = p.t1;
    tl.set(caixa, { opacity: 1 }, t0);
    tl.fromTo(caixa, { y: 70, scale: 0.85 }, { y: 0, scale: 1, duration: 0.4, ease: "back.out(2)" }, t0);
    // "apertar" o botão: n toques (ex.: 2 para "duas vezes")
    const n = p.toques || 0;
    for (let k = 0; k < n; k++) tl.to(toques, { scale: 0.78, duration: 0.07, yoyo: true, repeat: 1, ease: "power1.inOut" }, t0 + 0.5 + k * 0.22);
    tl.to(caixa, { y: 60, opacity: 0, duration: 0.25, ease: "power2.in" }, t1 - 0.25);
  }

  function selo(p, raiz, tl) {
    const e = div("bm bm-selo", raiz);
    e.textContent = p.texto;
    const fundo = cor(p.cor, COR.verde);
    e.style.background = fundo;
    e.style.color = p.corTexto || "#111";
    e.style.left = (p.x ?? 46) + "px"; e.style.top = (p.y ?? 176) + "px";
    tl.set(e, { opacity: 1 }, p.t0);
    tl.fromTo(e, { clipPath: "inset(0 100% 0 0)", x: -20 }, { clipPath: "inset(0 0% 0 0)", x: 0, duration: 0.36, ease: "power3.out" }, p.t0);
    tl.to(e, { clipPath: "inset(0 0 0 100%)", duration: 0.25, ease: "power3.in" }, p.t1 - 0.25);
  }

  function alerta(p, raiz, tl) {
    const e = div("bm bm-alerta", raiz);
    const s = svg("svg", { width: 70, height: 64, viewBox: "0 0 70 64" }, e);
    svg("path", { d: "M35 4 L66 58 L4 58 Z", fill: COR.laranja, stroke: "#000", "stroke-width": 4, "stroke-linejoin": "round" }, s);
    svg("rect", { x: 31, y: 20, width: 8, height: 22, rx: 3, fill: "#111" }, s);
    svg("circle", { cx: 35, cy: 49, r: 4.5, fill: "#111" }, s);
    const t = div("bm-alerta-t", e); t.textContent = p.texto;
    if (p.cor) e.style.borderColor = cor(p.cor);
    e.style.visibility = "hidden"; e.style.opacity = 1;
    const bw = e.offsetWidth, bh = e.offsetHeight;
    e.style.visibility = ""; e.style.opacity = 0;
    e.style.left = Math.max(30, Math.min(W - bw - 30, (p.x ?? 860) - bw / 2)) + "px";
    e.style.top = ((p.y ?? 820) - bh / 2) + "px";
    tl.set(e, { opacity: 1 }, p.t0);
    tl.fromTo(e, { scale: 0.6 }, { scale: 1, duration: 0.35, ease: "back.out(2.4)" }, p.t0);
    tl.to(s, { rotation: 10, duration: 0.06, yoyo: true, repeat: 5, ease: "sine.inOut", transformOrigin: "50% 90%" }, p.t0 + 0.3);
    tl.to(e, { scale: 0.8, opacity: 0, duration: 0.22, ease: "power2.in" }, p.t1 - 0.22);
  }

  function contador(p, raiz, tl) {
    const e = div("bm bm-cont", raiz);
    const n = div("bm-cont-n", e);
    const fmt = (v) => (p.prefixo || "") + Math.round(v).toLocaleString("pt-BR") + (p.sufixo || "");
    n.textContent = fmt(p.ate);
    if (p.rotulo) { const r = div("bm-cont-r", e); r.textContent = p.rotulo; }
    e.style.visibility = "hidden"; e.style.opacity = 1;
    const bw = e.offsetWidth, bh = e.offsetHeight;
    e.style.visibility = ""; e.style.opacity = 0;
    e.style.left = ((p.x ?? 960) - bw / 2) + "px"; e.style.top = ((p.y ?? 540) - bh / 2) + "px";
    const o = { v: p.de || 0 };
    n.textContent = fmt(o.v);
    tl.set(e, { opacity: 1 }, p.t0);
    tl.fromTo(e, { scale: 0.7 }, { scale: 1, duration: 0.35, ease: "back.out(2)" }, p.t0);
    tl.to(o, { v: p.ate, duration: p.duracaoConta || 1.0, ease: "power2.out", onUpdate: () => { n.textContent = fmt(o.v); } }, p.t0 + 0.15);
    tl.to(e, { opacity: 0, scale: 1.1, duration: 0.22, ease: "power2.in" }, p.t1 - 0.22);
  }

  const TIPOS = { anel, contorno, seta, etiqueta, holofote, palavra, dica, bloco, botao, selo, alerta, contador };

  window.BastMotion = {
    montar(elementos, duracao, idComposicao) {
      const raiz = document.getElementById("camada");
      const tl = gsap.timeline({ paused: true });
      tl.set({}, {}, duracao);
      window.__timelines[idComposicao || "main"] = tl;
      // ordem de pintura: holofote e bloco por baixo das marcações
      const ordem = { holofote: 0, bloco: 5, anel: 2, contorno: 2, seta: 3, etiqueta: 4, palavra: 4, botao: 4, selo: 4, alerta: 4, contador: 4, dica: 6 };
      const lista = elementos.slice().sort((a, b) => (ordem[a.tipo] ?? 4) - (ordem[b.tipo] ?? 4));
      const construir = () => {
        for (const el of lista) {
          const f = TIPOS[el.tipo];
          if (!f) { console.warn("tipo desconhecido", el.tipo); continue; }
          const p = { ...el, t1: Math.min(el.t1, duracao - 1 / 60) };
          if (Array.isArray(p.trilha) && p.trilha.length > 1) {
            // marcação que acompanha o alvo: tudo (marcador + etiqueta) num invólucro que se move pela trilha
            const inv = document.createElement("div");
            inv.style.position = "absolute"; inv.style.inset = "0";
            raiz.appendChild(inv);
            f(p, inv, tl);
            const pts = p.trilha.map((q, i, a) => {      // suaviza o ruído do OCR (média com os vizinhos)
              const v = a.slice(Math.max(0, i - 1), i + 2);
              return [q[0], v.reduce((s, r) => s + r[1], 0) / v.length, v.reduce((s, r) => s + r[2], 0) / v.length];
            });
            tl.set(inv, { x: pts[0][1] - p.x, y: pts[0][2] - p.y }, p.t0);
            for (let i = 1; i < pts.length; i++) {
              tl.to(inv, { x: pts[i][1] - p.x, y: pts[i][2] - p.y, duration: Math.max(pts[i][0] - pts[i - 1][0], 0.02), ease: "sine.inOut" }, pts[i - 1][0]);
            }
          } else {
            f(p, raiz, tl);
          }
        }
        tl.seek(0);
      };
      // os textos são medidos para posicionar etiquetas e linhas: só monta com a Impact carregada
      if (document.fonts && document.fonts.load) {
        window.__bastPronto = document.fonts.load('100px "BastImpact"').then(construir, construir);
      } else construir();
      return tl;
    },
  };
})();
