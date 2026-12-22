"""Utilidades locais da criação de capas V2 (sem modelo).

  analisar <entrada.json> <saida.json>
      Mede as amostras do vídeo (brilho, contraste, nitidez, tarjas de cinema), descarta tela preta, clarão e
      borrão, tira duplicatas e escolhe até N momentos distintos espalhados em preparação, ação, reação e desfecho.
      Monta a folha numerada (webcam tapada, número grande e o tempo do corte em cada quadro).
  folha <entrada.json>
      Folha simples numerada a partir de uma lista de imagens (detalhe de um intervalo).
  revisao <entrada.json>
      Folha conjunta da revisão: por vídeo, a arte inteira e as miniaturas no tamanho real do celular.

Só usa numpy e Pillow (python-economia). Entradas e saídas em JSON UTF-8.
"""
import json
import sys

import numpy as np
from PIL import Image, ImageDraw, ImageFont

FONTE = "C:/Windows/Fonts/arialbd.ttf"


def fonte(tam):
    try:
        return ImageFont.truetype(FONTE, tam)
    except OSError:
        return ImageFont.load_default()


def ler(caminho):
    with open(caminho, encoding="utf-8-sig") as f:
        return json.load(f)


def gravar(caminho, obj):
    with open(caminho, "w", encoding="utf-8") as f:
        json.dump(obj, f, ensure_ascii=False, indent=1)


def tempo(t):
    t = max(0, float(t))
    return f"{int(t // 60)}:{int(t % 60):02d}"


def tarjas(cinza, uniforme=False):
    """Linhas pretas de cinema em cima e embaixo (fração da altura). uniforme: exige linha preta lisa (noite escura
    não vira tarja)."""
    linhas = cinza.mean(axis=1)
    if uniforme:
        linhas = np.where(cinza.std(axis=1) < 5, linhas, 255)
    h = len(linhas)
    topo = 0
    while topo < h // 4 and linhas[topo] < 14:
        topo += 1
    base = 0
    while base < h // 4 and linhas[h - 1 - base] < 14:
        base += 1
    return topo / h, base / h


def medir(caminho, cam, uniforme=False):
    img = Image.open(caminho).convert("RGB")
    rgb = np.asarray(img, dtype=np.float32)
    cinza = rgb.mean(axis=2)
    h, w = cinza.shape
    topo, base = tarjas(cinza, uniforme)
    util = np.ones_like(cinza, dtype=bool)
    util[: int(topo * h)] = False
    util[h - int(base * h):] = False
    if cam:
        x, y, cw, ch = [int(round(v)) for v in (cam[0] * w, cam[1] * h, cam[2] * w, cam[3] * h)]
        util[y:y + ch, x:x + cw] = False
    vals = cinza[util]
    lum = float(vals.mean()) if vals.size else 0.0
    con = float(vals.std()) if vals.size else 0.0
    lap = 4 * cinza[1:-1, 1:-1] - cinza[:-2, 1:-1] - cinza[2:, 1:-1] - cinza[1:-1, :-2] - cinza[1:-1, 2:]
    nit = float(lap[util[1:-1, 1:-1]].var()) if util.any() else 0.0
    sat = float((rgb.max(axis=2) - rgb.min(axis=2))[util].mean()) if util.any() else 0.0
    # Assinatura pequena para achar duplicatas (área útil, 32x18).
    assin = np.asarray(img.convert("L").resize((32, 18)), dtype=np.float32)
    return {"lum": lum, "contraste": con, "nitidez": nit, "saturacao": sat, "tarja_topo": topo, "tarja_base": base, "_assin": assin}


def analisar(entrada, saida):
    cfg = ler(entrada)
    cam = cfg.get("cam")
    n = int(cfg.get("n", 12))
    amostras = cfg["amostras"]
    for a in amostras:
        a.update(medir(a["arquivo"], cam))
    nits = np.array([a["nitidez"] for a in amostras]) if amostras else np.array([1.0])
    ref_nit = float(np.percentile(nits, 75)) or 1.0
    validos = []
    for a in amostras:
        motivo = None
        if a["lum"] < 12 or (a["lum"] < 32 and a["contraste"] < 22):  # noite com luz forte fica
            motivo = "escuro demais"
        elif a["lum"] > 228:
            motivo = "clarão"
        elif a["contraste"] < 16:
            motivo = "sem contraste"
        elif a["nitidez"] < ref_nit * 0.18:
            motivo = "borrado"
        a["descartado"] = motivo
        a["nota"] = round(np.log1p(a["nitidez"]) * min(1.5, a["contraste"] / 45) * (0.8 + min(0.4, a["saturacao"] / 150)), 3)
        if not motivo:
            validos.append(a)
    if len(validos) < n:  # vídeo muito escuro: aceita os menos ruins
        resto = sorted([a for a in amostras if a not in validos], key=lambda a: -a["nota"])
        validos += resto[: n - len(validos)]

    dur = float(cfg["duracao"])
    fases = ["preparação", "ação", "reação", "desfecho"]
    escolhidos = []

    def distinto(a):
        # Diferente na imagem e no tempo da gravação (o plano pode repetir o mesmo trecho no gancho).
        return all(np.abs(a["_assin"] - b["_assin"]).mean() > 13 and abs(a.get("src", a["t"]) - b.get("src", b["t"])) > 1.5 for b in escolhidos)

    # Garantidos primeiro (referência do usuário), depois até n/4 por fase, depois o que sobrar.
    for a in amostras:
        if a.get("forcar"):
            escolhidos.append(a)
    por_fase = max(1, n // 4)
    for i, fase in enumerate(fases):
        da_fase = sorted([a for a in validos if i * dur / 4 <= a["t"] < (i + 1) * dur / 4 + 1e-6], key=lambda a: -a["nota"])
        k = 0
        for a in da_fase:
            if k >= por_fase or len(escolhidos) >= n:
                break
            if a not in escolhidos and distinto(a):
                escolhidos.append(a)
                k += 1
    for a in sorted(validos, key=lambda a: -a["nota"]):
        if len(escolhidos) >= n:
            break
        if a not in escolhidos and distinto(a):
            escolhidos.append(a)
    escolhidos.sort(key=lambda a: a["t"])
    for i, a in enumerate(escolhidos):
        a["numero"] = i + 1
        a["fase"] = fases[min(3, int(4 * a["t"] / max(dur, 1e-6)))]

    montar_folha(cfg["folha"], [{"arquivo": a["arquivo"], "rotulo": str(a["numero"]), "sub": tempo(a["t"]) + (" REF" if a.get("forcar") else "")} for a in escolhidos], cam, cfg.get("colunas", 4))
    limpar = lambda a: {k: (round(v, 3) if isinstance(v, float) else v) for k, v in a.items() if not k.startswith("_")}
    gravar(saida, {"escolhidos": [limpar(a) for a in escolhidos],
                   "descartados": sum(1 for a in amostras if a.get("descartado")),
                   "amostras": len(amostras), "folha": cfg["folha"]})


# ======================= vertical: recorte real 9:16 medido no assunto =======================
VERSAO_VERTICAL = "sv1"


def zonas_proibidas(w, h, cam):
    """Webcam, minimapa e HUD da corrida em px do quadro (gravações 16:9 do BAST, base 1920x1080)."""
    k = w / 1920.0
    z = [(0, 860 * k, 420 * k, 220 * k), (1640 * k, 780 * k, 280 * k, 300 * k)]
    if cam:
        z.append((cam[0] * w, cam[1] * h, cam[2] * w + 8 * k, cam[3] * h + 8 * k))
    return z


def gradiente(cinza):
    g = np.zeros_like(cinza)
    g[:, 1:] += np.abs(np.diff(cinza, axis=1))
    g[1:, :] += np.abs(np.diff(cinza, axis=0))
    return g


def medir_caixa(cinza, rgb, x0, y0, x1, y1):
    """Assunto legível? Estouro (luz saturada), sombra sem detalhe, textura e contornos dentro da caixa."""
    x0, y0, x1, y1 = [int(round(v)) for v in (x0, y0, x1, y1)]
    c = cinza[y0:y1, x0:x1]
    if c.size < 64:
        return {"estouro": 1.0, "sombra": 0.0, "textura": 0.0, "contornos": 0.0, "lum": 0.0, "contraste": 0.0}
    lap = 4 * c[1:-1, 1:-1] - c[:-2, 1:-1] - c[2:, 1:-1] - c[1:-1, :-2] - c[1:-1, 2:]
    g = gradiente(c)
    sat = rgb[y0:y1, x0:x1].min(axis=2)          # branco de verdade: os três canais altos
    return {"estouro": float((sat > 238).mean()), "sombra": float((c < 12).mean()), "textura": float(lap.var()),
            "contornos": float((g > 14).mean()), "lum": float(c.mean()), "contraste": float(c.std())}


def suspeita_legenda(cinza, x0, x1, h):
    """Legenda de diálogo do jogo: traços brancos com contorno escuro numa faixa baixa e centrada (só aviso)."""
    r0, r1 = int(0.80 * h), int(0.97 * h)
    b = cinza[r0:r1, int(x0):int(x1)]
    if b.size == 0:
        return False
    claro = b > 215
    escuro = np.zeros_like(claro)
    escuro[1:-1, 1:-1] = (b[:-2, 1:-1] < 70) | (b[2:, 1:-1] < 70) | (b[1:-1, :-2] < 70) | (b[1:-1, 2:] < 70)
    texto = claro & escuro
    cols = texto.any(axis=0).mean()
    return bool(texto.mean() > 0.003 and cols > 0.08)


def recorte_vertical(img, cam, tarja_topo, tarja_base):
    """Escolhe o recorte 9:16 de altura útil cheia que mais guarda detalhe, fora das zonas proibidas, e estima a
    caixa do assunto (centro do detalhe) dentro dele. Tudo em px da imagem medida."""
    rgb = np.asarray(img, dtype=np.float32)
    cinza = rgb.mean(axis=2)
    h, w = cinza.shape
    top, bot = int(tarja_topo * h), h - int(tarja_base * h)
    ah = bot - top
    cw = min(w, int(round(ah * 9 / 16)))
    g = gradiente(cinza)
    g[cinza > 238] = 0                                 # clarão não conta como detalhe
    zonas = zonas_proibidas(w, h, cam) if w > h else []
    for zx, zy, zw, zh in zonas:
        g[int(zy):int(zy + zh), int(zx):int(zx + zw)] = 0
    col = g[top:bot].sum(axis=0)
    acum = np.concatenate([[0], np.cumsum(col)])
    melhor, nota_m, invade = 0, -1.0, True
    for x in range(0, w - cw + 1, max(2, w // 160)):
        bate = any(x < zx + zw and x + cw > zx and top < zy + zh and bot > zy for zx, zy, zw, zh in zonas)
        centro = (x + cw / 2) / w
        nota = (acum[x + cw] - acum[x]) * (1 - 0.5 * abs(centro - 0.5))
        if (not bate, nota) > (not invade, nota_m):
            melhor, nota_m, invade = x, nota, bate
    x0 = melhor
    # Assunto: centro de massa do detalhe (blocos 8x8) dentro do recorte; caixa de 60% x 45% em volta.
    sub = g[top:bot, x0:x0 + cw]
    bh, bw = max(1, sub.shape[0] // 8), max(1, sub.shape[1] // 8)
    blocos = sub[: bh * 8, : bw * 8].reshape(bh, 8, bw, 8).mean(axis=(1, 3)) ** 2
    if blocos.sum() > 0:
        ys, xs = np.mgrid[0:bh, 0:bw]
        cy = (ys * blocos).sum() / blocos.sum() * 8 + 4
        cx = (xs * blocos).sum() / blocos.sum() * 8 + 4
    else:
        cy, cx = sub.shape[0] / 2, sub.shape[1] / 2
    aw, aa = 0.6 * cw, 0.45 * ah
    ax = min(max(0, cx - aw / 2), cw - aw)
    ay = min(max(0, cy - aa / 2), ah - aa)
    caixa = medir_caixa(cinza, rgb, x0 + ax, top + ay, x0 + ax + aw, top + ay + aa)
    todo = medir_caixa(cinza, rgb, x0, top, x0 + cw, bot)
    assin = np.asarray(img.crop((x0, top, x0 + cw, bot)).convert("L").resize((9, 16)), dtype=np.float32)
    return {"crop": [x0 / w, top / h, cw / w, ah / h], "assunto": [ax / cw, ay / ah, aw / cw, aa / ah],
            "a": caixa, "r": todo, "hud": invade, "legenda": suspeita_legenda(cinza, x0, x0 + cw, h), "_vassin": assin}


_SESSAO = {}


def mascara_assunto(img, cfg):
    """Máscara do assunto (personagem, veículo, objeto) com o isnet-general-use local do rembg (0-1, tamanho de img)."""
    import os
    if "s" not in _SESSAO:
        os.environ.setdefault("U2NET_HOME", cfg["modelos_rembg"])
        from rembg import new_session
        _SESSAO["s"] = new_session("isnet-general-use", providers=["CPUExecutionProvider"])
    from rembg import remove
    return np.asarray(remove(img, session=_SESSAO["s"], only_mask=True), dtype=np.float32) / 255


def refinar(a, cfg, cam):
    """Assunto de verdade: máscara do rembg, recorte 9:16 centrado nele (fora das zonas), medição só nos pixels do
    assunto e legenda de diálogo conferida no quadro em resolução cheia."""
    import os
    import subprocess
    img = Image.open(a["arquivo"]).convert("RGB")
    rgb = np.asarray(img, dtype=np.float32)
    cinza = rgb.mean(axis=2)
    h, w = cinza.shape
    m = mascara_assunto(img, cfg) > 0.5
    top, bot = int(a["tarja_topo"] * h), h - int(a["tarja_base"] * h)
    ah = bot - top
    cw = min(w, int(round(ah * 9 / 16)))
    zonas = zonas_proibidas(w, h, cam) if w > h else []
    col = m[top:bot].sum(axis=0).astype(np.float64)
    acum = np.concatenate([[0], np.cumsum(col)])
    x0, melhor = a["v"]["crop"][0] * w, None
    if col.sum() > 0:
        for x in range(0, w - cw + 1, max(2, w // 160)):
            bate = any(x < zx + zw and x + cw > zx and top < zy + zh and bot > zy for zx, zy, zw, zh in zonas)
            chave = (not bate, acum[x + cw] - acum[x], -abs(x + cw / 2 - w / 2))
            if melhor is None or chave > melhor[0]:
                melhor = (chave, x)
        x0 = melhor[1]
        a["v"]["hud"] = not melhor[0][0]
    x0 = int(x0)
    dentro = m[top:bot, x0:x0 + cw]
    area = float(dentro.mean())
    total = float(m.sum()) or 1.0
    r = {"area": area, "inteiro": float(dentro.sum()) / total}
    if dentro.any():
        ys, xs = np.nonzero(dentro)
        bx0, bx1, by0, by1 = xs.min(), xs.max() + 1, ys.min(), ys.max() + 1
        a["v"]["assunto"] = [bx0 / cw, by0 / ah, (bx1 - bx0) / cw, (by1 - by0) / ah]
        sub = cinza[top:bot, x0:x0 + cw]
        px = sub[dentro]
        minimo = rgb[top:bot, x0:x0 + cw].min(axis=2)[dentro]
        caixa = sub[by0:by1, bx0:bx1]
        lap = 4 * caixa[1:-1, 1:-1] - caixa[:-2, 1:-1] - caixa[2:, 1:-1] - caixa[1:-1, :-2] - caixa[1:-1, 2:] if caixa.shape[0] > 2 and caixa.shape[1] > 2 else np.zeros(1)
        r.update({"lum": float(px.mean()), "estouro": float((minimo > 238).mean()), "sombra": float((px < 14).mean()),
                  "textura": float(lap.var()), "contraste": float(px.std()),
                  "borda": float(max(dentro[:, :2].mean(), dentro[:, -2:].mean())),
                  "topo": float(dentro[: max(2, ah // 50)].mean())})   # assunto saindo pela borda de cima (cabeça cortada)
    a["v"]["crop"] = [x0 / w, top / h, cw / w, ah / h]
    a["v"]["m"] = r
    a["_vassin"] = np.asarray(img.crop((x0, top, x0 + cw, bot)).convert("L").resize((9, 16)), dtype=np.float32)
    # Quadro cheio (fica para a opção) e legenda de diálogo conferida na resolução real.
    cheio = os.path.join(cfg["pasta"], "cheios", f"{a['src']:.2f}".replace(".", "_") + ".jpg")
    os.makedirs(os.path.dirname(cheio), exist_ok=True)
    if not os.path.exists(cheio):
        subprocess.run([cfg["ffmpeg"], "-v", "error", "-y", "-ss", f"{a['src']:.3f}", "-i", cfg["fonte"], "-frames:v", "1", "-q:v", "2", cheio], check=False)
    a["cheio"] = cheio
    if os.path.exists(cheio):
        g = np.asarray(Image.open(cheio).convert("L"), dtype=np.float32)
        H, W = g.shape
        a["v"]["legenda"] = suspeita_legenda(g, x0 / w * W, (x0 + cw) / w * W, H)
        # Marcador de destino do jogo (pino/feixe rosa do GPS): rosa quente com R > B, nunca o roxo das flores.
        c = np.asarray(Image.open(cheio).convert("RGB"), dtype=np.int32)[:, int(x0 / w * W):int((x0 + cw) / w * W)]
        rr, gg, bb = c[..., 0], c[..., 1], c[..., 2]
        forte = int(((rr > 170) & (bb > 90) & (gg < 0.55 * rr) & (bb > 1.3 * gg) & (rr - gg > 90)).sum())
        leve = (rr > 140) & (rr - gg > 55) & (bb > 0.45 * rr) & (bb < 0.92 * rr) & (bb - gg > 15)
        coluna = leve[:, : leve.shape[1] // 3 * 3].reshape(leve.shape[0], -1, 3).any(axis=2).sum(axis=0).max() if leve.shape[1] >= 3 else 0
        # Pino/feixe do GPS: discreto é aceito (o modelo é avisado); só descarta quando é grande e polui a imagem.
        a["v"]["marcador"] = bool(forte >= 60 or coluna >= 45)
        a["v"]["marcador_grande"] = bool(forte >= 1500 or coluna >= 400)
    a["refinado"] = True
    return a


def julgar_refinado(a, ref_tex, noturno=False):
    """Depois do refino: o assunto precisa existir, ter luz e detalhe e não estar estourado nem cortado.
    noturno: limites de escuridão menores (gravação de noite em que nada passa; a montagem clareia o assunto)."""
    r = a["v"]["m"]
    if r["area"] < 0.02:
        return "personagem/objeto não reconhecível no recorte (perdido no clarão, na sombra ou fora)"
    if r["estouro"] > 0.2:
        return "assunto estourado pela luz"
    if (r["lum"] < 20 or r["sombra"] > 0.8) if noturno else (r["lum"] < 38 or r["sombra"] > 0.5):
        return "assunto escuro (silhueta sem detalhe)"
    if r["textura"] < 0.15 * ref_tex or r["contraste"] < 12:
        return "assunto sem textura (borrão ou transição)"
    if a["v"]["legenda"]:
        return "legenda ou texto de missão do jogo no recorte"
    if a["v"].get("marcador_grande"):
        return "marcador de destino do jogo grande no recorte"
    if a["v"]["hud"]:
        return "webcam ou HUD no recorte"
    if r["inteiro"] < 0.35 and r["area"] < 0.08:
        return "assunto cortado pelo recorte"
    if r.get("topo", 0) > 0.08:
        return "cabeça ou assunto cortado na borda de cima"
    return None


def nota_refinada(a):
    r = a["v"]["m"]
    if "textura" not in r:
        return 0.0
    tam = min(1.0, r["area"] / 0.12)                  # assunto grande o bastante para ler no celular
    return round(float(np.log1p(r["textura"]) * min(1.5, r["contraste"] / 35) * (1 - r["estouro"]) ** 2
                       * (0.55 + 0.45 * tam) * (0.75 + 0.25 * min(1.0, r["inteiro"] / 0.7)) * (1 - 0.6 * r["borda"])), 3)


def julgar_vertical(a, ref_tex, noturno=False):
    """Motivo de descarte do recorte vertical (None = legível) e nota. noturno: limites de escuridão menores."""
    s = a["v"]["a"]
    motivo = None
    if (a["lum"] < 6 or (a["lum"] < 14 and a["contraste"] < 10)) if noturno else (a["lum"] < 12 or (a["lum"] < 32 and a["contraste"] < 22 and s["lum"] < 40)):
        motivo = "escuro demais"
    elif s["estouro"] > 0.2:
        motivo = "assunto estourado pela luz"
    elif a["v"]["r"]["estouro"] > 0.45:
        motivo = "clarão no recorte"
    elif s["sombra"] > (0.85 if noturno else 0.6):
        motivo = "assunto na sombra sem detalhe"
    elif s["textura"] < 0.2 * ref_tex or s["contornos"] < 0.04:
        motivo = "assunto sem textura (borrão ou transição)"
    elif s["contraste"] < 14:
        motivo = "sem contraste"
    elif a["v"]["hud"]:
        motivo = "webcam ou HUD no recorte"
    nota = (np.log1p(s["textura"]) * min(1.5, s["contraste"] / 40) * (1 - s["estouro"]) ** 2 * (1 - 0.5 * s["sombra"])
            * (0.8 + min(0.4, a["saturacao"] / 150)) * (0.7 if a["v"]["legenda"] else 1.0))
    return motivo, round(float(nota), 3)


def medir_vertical(a, cam):
    img = Image.open(a["arquivo"]).convert("RGB")
    a.update(medir(a["arquivo"], cam, uniforme=True))
    a["v"] = recorte_vertical(img, cam, a["tarja_topo"], a["tarja_base"])
    a["_vassin"] = a["v"].pop("_vassin")
    return a


def segmento_de(segs, src):
    for s in segs:
        if s[0] - 0.02 <= src <= s[1] + 0.02:
            return s
    return None


def busca_fina(cfg, a, cam, pasta):
    """Clarão, luz que muda ou movimento: quadros a cada 0,10 s em ~1 s antes e depois, só dentro do mesmo trecho
    usado no corte. Devolve a série medida (antes, pico, depois)."""
    import subprocess
    seg = segmento_de(cfg.get("segmentos") or [], a["src"])
    lo, hi = a["src"] - 1.0, a["src"] + 1.0
    if seg:
        lo, hi = max(lo, seg[0]), min(hi, seg[1] - 0.04)
    if hi - lo < 0.2:
        return []
    import os
    os_dir = os.path.join(pasta, "fina", f"{a['src']:.2f}".replace(".", "_"))
    os.makedirs(os_dir, exist_ok=True)
    for velho in os.listdir(os_dir):
        os.remove(os.path.join(os_dir, velho))
    subprocess.run([cfg["ffmpeg"], "-v", "error", "-y", "-ss", f"{lo:.3f}", "-i", cfg["fonte"], "-t", f"{hi - lo:.3f}",
                    "-vf", "fps=10,scale=640:-2", "-q:v", "3", f"{os_dir}/f%03d.jpg"], check=False)
    serie = []
    for i, nome in enumerate(sorted(os.listdir(os_dir))):
        src = round(lo + i * 0.1, 2)
        if src > hi + 0.01:
            break
        b = {"t": round(a["t"] + (src - a["src"]) / (seg[2] if seg and len(seg) > 2 else 1), 2), "src": src,
             "arquivo": f"{os_dir}/{nome}", "fina": True}
        serie.append(medir_vertical(b, cam))
    return serie


def analisar_vertical(cfg, saida):
    """Vertical: mede o recorte 9:16 que vai ao celular e o assunto dentro dele, faz a busca fina em volta de clarões
    e mudanças bruscas, tira recusados e duplicatas e monta a folha de até 6 opções em pé."""
    import os
    cam = cfg.get("cam")
    n = int(cfg.get("n", 6))
    pasta = cfg["pasta"]
    pool_arq = os.path.join(pasta, "pool-vertical.json")
    pool = None
    if os.path.exists(pool_arq):
        p = ler(pool_arq)
        if p.get("versao") == VERSAO_VERTICAL and p.get("chave") == cfg.get("chave"):
            pool = p["amostras"]
            for a in pool:
                a["_vassin"] = np.array(a.pop("vassin"), dtype=np.float32).reshape(16, 9)
    if pool is None:
        pool = [medir_vertical(dict(a), cam) for a in cfg["amostras"]]
        texs = [a["v"]["a"]["textura"] for a in pool]
        ref_tex = float(cfg.get("ref_tex") or np.median(texs)) or 1.0
        for a in pool:
            a["descartado"], a["nota"] = julgar_vertical(a, ref_tex)
        # Busca fina: clarão/estouro, salto de luz entre amostras vizinhas (mesmo trecho) ou assunto borrado.
        gatilhos = []
        ordem = sorted(pool, key=lambda a: a["src"])
        for i, a in enumerate(ordem):
            viz = [b for b in (ordem[i - 1] if i else None, ordem[i + 1] if i + 1 < len(ordem) else None) if b]
            salto = max([abs(a["v"]["a"]["lum"] - b["v"]["a"]["lum"]) for b in viz if segmento_de(cfg.get("segmentos") or [], b["src"]) == segmento_de(cfg.get("segmentos") or [], a["src"])] or [0])
            peso = max(salto / 40, a["v"]["a"]["estouro"] / 0.12, a["v"]["r"]["estouro"] / 0.2,
                       1.0 if a["descartado"] in ("assunto estourado pela luz", "clarão no recorte", "assunto sem textura (borrão ou transição)") else 0)
            if peso >= 1:
                gatilhos.append((peso, a))
        buscas = []
        for _, a in sorted(gatilhos, key=lambda x: -x[0])[: int(cfg.get("max_buscas", 6))]:
            serie = busca_fina(cfg, a, cam, pasta)
            if not serie:
                continue
            for b in serie:
                b["descartado"], b["nota"] = julgar_vertical(b, ref_tex)
            pico = max(serie, key=lambda b: b["v"]["a"]["estouro"] + b["v"]["r"]["estouro"] + b["v"]["a"]["lum"] / 255)
            boas = [b for b in serie if not b["descartado"]]
            # Os melhores da série passam pelo refino (assunto de verdade) antes de escolher o instante.
            refinadas = []
            for b in sorted(boas, key=lambda b: -b["nota"])[:4]:
                refinar(b, cfg, cam)
                b["descartado"] = julgar_refinado(b, ref_tex)
                b["nota"] = nota_refinada(b)
                if not b["descartado"]:
                    refinadas.append(b)
            boas = refinadas
            info = {"gatilho": a["src"], "de": serie[0]["src"], "ate": serie[-1]["src"], "pico": pico["src"],
                    "legiveis": len(boas), "quadros": len(serie)}
            if boas:
                melhor = max(boas, key=lambda b: b["nota"])
                melhor["busca"] = dict(info, escolhido=melhor["src"],
                                       lado="antes do pico" if melhor["src"] < pico["src"] else ("depois do pico" if melhor["src"] > pico["src"] else "no pico"))
                pool.append(melhor)
            buscas.append(info)
        guardar = [{k: v for k, v in a.items() if not k.startswith("_")} | {"vassin": a["_vassin"].ravel().tolist()} for a in pool]
        gravar(pool_arq, {"versao": VERSAO_VERTICAL, "chave": cfg.get("chave"), "amostras": guardar, "buscas": buscas, "ref_tex": ref_tex})

    # Recusados (revisão anterior): mesmo instante ou mesma imagem não voltam.
    rec = cfg.get("recusados") or []
    def recusado(a):
        for r in rec:
            if abs(a["src"] - r["src"]) < 0.6:
                return True
            if r.get("vassin") and np.abs(a["_vassin"] - np.array(r["vassin"], dtype=np.float32).reshape(16, 9)).mean() < 9:
                return True
        return False
    # Refino (máscara do assunto, recorte centrado nele, legenda em resolução cheia) dos melhores ainda não refinados.
    ref_tex = float(ler(pool_arq).get("ref_tex") or 1.0)
    pendentes = sorted([a for a in pool if not a["descartado"] and not a.get("refinado") and not recusado(a)], key=lambda a: -a["nota"])
    if pendentes:
        for a in pendentes[: int(cfg.get("max_refino", 18))]:
            refinar(a, cfg, cam)
            a["descartado"] = julgar_refinado(a, ref_tex)
            a["nota"] = nota_refinada(a)
        guardar = [{k: v for k, v in a.items() if not k.startswith("_")} | {"vassin": a["_vassin"].ravel().tolist()} for a in pool]
        antigo = ler(pool_arq)
        antigo["amostras"] = guardar
        gravar(pool_arq, antigo)
    usados = set(round(float(s), 2) for s in cfg.get("ja_mostrados") or [])
    validos = [a for a in pool if a.get("refinado") and not a["descartado"] and not recusado(a) and round(a["src"], 2) not in usados]
    # Gravação noturna: quase nada passou (menos de 3 opções) e o que caiu foi por escuridão. Segunda chance só para essas
    # amostras, com limites noturnos (a montagem clareia o assunto escuro); as opções vão marcadas "noturno" para o modelo.
    if len(validos) < 3:
        escuros = ("escuro demais", "assunto na sombra sem detalhe", "assunto escuro (silhueta sem detalhe)")
        cand = []
        for a in pool:
            if a.get("descartado") not in escuros or recusado(a) or round(a["src"], 2) in usados:
                continue
            m, nota = julgar_vertical(a, ref_tex, noturno=True)
            if not m:
                cand.append((nota, a))
        for _, a in sorted(cand, key=lambda x: -x[0])[: int(cfg.get("max_refino", 18))]:
            if not a.get("refinado"):
                refinar(a, cfg, cam)
            a["descartado"] = julgar_refinado(a, ref_tex, noturno=True)
            a["nota"] = nota_refinada(a)
            a["noturno"] = True
        if cand:
            guardar = [{k: v for k, v in a.items() if not k.startswith("_")} | {"vassin": a["_vassin"].ravel().tolist()} for a in pool]
            antigo = ler(pool_arq)
            antigo["amostras"] = guardar
            gravar(pool_arq, antigo)
        validos = [a for a in pool if a.get("refinado") and not a["descartado"] and not recusado(a) and round(a["src"], 2) not in usados]
    dur = float(cfg["duracao"])
    fases = ["preparação", "ação", "reação", "desfecho"]
    escolhidos = []

    def distinto(a):
        return all(np.abs(a["_vassin"] - b["_vassin"]).mean() > 13 and abs(a["src"] - b["src"]) > 1.5 for b in escolhidos)

    for a in pool:
        if a.get("forcar") and not recusado(a) and a not in escolhidos:
            escolhidos.append(a)
    for i, fase in enumerate(fases):
        da_fase = sorted([a for a in validos if i * dur / 4 <= a["t"] < (i + 1) * dur / 4 + 1e-6], key=lambda a: -a["nota"])
        for a in da_fase:
            if len(escolhidos) >= n:
                break
            if a not in escolhidos and distinto(a):
                escolhidos.append(a)
                break
    for a in sorted(validos, key=lambda a: -a["nota"]):
        if len(escolhidos) >= n:
            break
        if a not in escolhidos and distinto(a):
            escolhidos.append(a)
    escolhidos.sort(key=lambda a: a["t"])
    base = int(cfg.get("base", 0))
    import subprocess
    for i, a in enumerate(escolhidos):
        a["numero"] = base + i + 1
        a["fase"] = fases[min(3, int(4 * a["t"] / max(dur, 1e-6)))]
        # Quadro cheio no instante exato e a opção recortada como vai ao celular.
        cheio = os.path.join(pasta, f"quadro-{a['numero']:02d}.jpg")
        subprocess.run([cfg["ffmpeg"], "-v", "error", "-y", "-ss", f"{a['src']:.3f}", "-i", cfg["fonte"], "-frames:v", "1", "-q:v", "2", cheio], check=False)
        img = Image.open(cheio).convert("RGB")
        W, H = img.size
        cx, cy, cw, ch = a["v"]["crop"]
        caixa = (int(cx * W), int(cy * H), int(cx * W) + int(cw * W) // 2 * 2, int(cy * H) + int(ch * H) // 2 * 2)
        a["cheio"] = cheio
        a["crop_px"] = [caixa[0], caixa[1], caixa[2] - caixa[0], caixa[3] - caixa[1]]
        a["opcao"] = os.path.join(pasta, f"opcao-{a['numero']:02d}.jpg")
        img.crop(caixa).save(a["opcao"], quality=92)
    montar_folha_vertical(cfg["folha"], escolhidos)
    limpar = lambda a: {k: (round(v, 3) if isinstance(v, float) else v) for k, v in a.items() if not k.startswith("_")} | {"vassin": [round(float(x), 1) for x in a["_vassin"].ravel()]}
    gravar(saida, {"escolhidos": [limpar(a) for a in escolhidos], "descartados": sum(1 for a in pool if a.get("descartado")), "ref_tex": ler(pool_arq).get("ref_tex"),
                   "amostras": len(pool), "folha": cfg["folha"] if escolhidos else None,
                   "motivos": {m: sum(1 for a in pool if a.get("descartado") == m) for m in set(a.get("descartado") for a in pool) if m},
                   "buscas": ler(pool_arq).get("buscas", [])})


def montar_folha_vertical(saida, itens, largura=270):
    """Opções em pé, como vão ao celular; número e tempo numa faixa ACIMA da imagem (fora da área útil)."""
    if not itens:
        return
    alt = int(round(largura * 16 / 9))
    pad, faixa = 10, 52
    folha = Image.new("RGB", (len(itens) * (largura + pad) + pad, faixa + alt + 2 * pad), (18, 18, 18))
    d = ImageDraw.Draw(folha)
    for i, a in enumerate(itens):
        x = pad + i * (largura + pad)
        d.text((x + 4, pad - 2), str(a["numero"]), font=fonte(40), fill=(255, 222, 89))
        d.text((x + 92, pad + 14), tempo(a["t"]), font=fonte(20), fill=(220, 220, 220))
        folha.paste(Image.open(a["opcao"]).convert("RGB").resize((largura, alt), Image.LANCZOS), (x, pad + faixa))
    folha.save(saida, quality=88)


def conferir(entrada):
    """Confere o fundo exportado contra a opção validada: mesma caixa do assunto, sem estouro novo, sem perder
    textura e sem trocar de cena (gesto)."""
    cfg = ler(entrada)
    alvo = (540, 960)
    a = Image.open(cfg["opcao"]).convert("RGB").resize(alvo, Image.LANCZOS)
    b = Image.open(cfg["exportado"]).convert("RGB").resize(alvo, Image.LANCZOS)
    x, y, w, h = [v * s for v, s in zip(cfg["caixa"], (alvo[0], alvo[1], alvo[0], alvo[1]))]
    ra, rb = [np.asarray(i, dtype=np.float32) for i in (a, b)]
    ma = medir_caixa(ra.mean(axis=2), ra, x, y, x + w, y + h)
    mb = medir_caixa(rb.mean(axis=2), rb, x, y, x + w, y + h)
    dif = float(np.abs(np.asarray(a.convert("L").resize((27, 48)), dtype=np.float32) - np.asarray(b.convert("L").resize((27, 48)), dtype=np.float32)).mean())
    motivo = None
    if mb["estouro"] > max(0.25, ma["estouro"] + 0.08):
        motivo = f"o quadro exportado estourou o assunto ({mb['estouro']:.0%} branco, a opção tinha {ma['estouro']:.0%})"
    elif mb["textura"] < 0.5 * ma["textura"]:
        motivo = "o quadro exportado perdeu a textura do assunto"
    elif dif > 28:
        motivo = f"o quadro exportado mudou de cena em relação à opção (diferença {dif:.0f})"
    print(json.dumps({"ok": motivo is None, "motivo": motivo, "opcao": ma, "exportado": mb, "diferenca": round(dif, 1)}, ensure_ascii=False))


def medir_lista(entrada, saida):
    """Quadros de um trecho pedido: as mesmas medições da seleção inicial, por imagem (horizontal e vertical)."""
    cfg = ler(entrada)
    cam = cfg.get("cam")
    itens = cfg["itens"]
    for a in itens:
        if cfg.get("vertical"):
            medir_vertical(a, cam)
        else:
            a.update(medir(a["arquivo"], cam))
    if cfg.get("vertical"):
        ref = float(np.median([a["v"]["a"]["textura"] for a in itens])) if itens else 1.0
        ref = max(ref, float(cfg.get("ref_tex") or 0)) or 1.0
        for a in itens:
            a["descartado"], a["nota"] = julgar_vertical(a, ref)
    else:
        nits = np.array([a["nitidez"] for a in itens]) if itens else np.array([1.0])
        ref_nit = float(np.percentile(nits, 75)) or 1.0
        for a in itens:
            m = None
            if a["lum"] < 12 or (a["lum"] < 32 and a["contraste"] < 22):
                m = "escuro demais"
            elif a["lum"] > 228:
                m = "clarão"
            elif a["contraste"] < 16:
                m = "sem contraste"
            elif a["nitidez"] < ref_nit * 0.18:
                m = "borrado"
            a["descartado"] = m
    limpar = lambda a: {k: (round(v, 3) if isinstance(v, float) else v) for k, v in a.items() if not k.startswith("_")}
    gravar(saida, {"itens": [limpar(a) for a in itens]})


def montar_folha(saida, itens, cam=None, colunas=4, largura=480):
    if not itens:
        return
    primeira = Image.open(itens[0]["arquivo"])
    razao = primeira.height / primeira.width
    if razao > 1:  # vídeo em pé: mais colunas, quadros estreitos
        colunas = max(colunas, 6)
        largura = 300
    th = int(round(largura * razao))
    pad = 8
    linhas = (len(itens) + colunas - 1) // colunas
    folha = Image.new("RGB", (colunas * (largura + pad) + pad, linhas * (th + pad) + pad), (18, 18, 18))
    grande, pequena = fonte(max(30, largura // 9)), fonte(max(18, largura // 20))
    for i, it in enumerate(itens):
        img = Image.open(it["arquivo"]).convert("RGB").resize((largura, th), Image.LANCZOS)
        d = ImageDraw.Draw(img)
        if cam:
            x, y, w, h = cam[0] * largura, cam[1] * th, cam[2] * largura, cam[3] * th
            d.rectangle([x, y, x + w, y + h], fill=(55, 55, 55))
            d.text((x + 8, y + h - 26), "CAM", font=pequena, fill=(150, 150, 150))
        # Marcas de 25/50/75% nas bordas para indicar áreas em porcentagem.
        for f in (0.25, 0.5, 0.75):
            d.line([(f * largura, 0), (f * largura, 7)], fill=(255, 255, 255), width=2)
            d.line([(f * largura, th - 7), (f * largura, th)], fill=(255, 255, 255), width=2)
            d.line([(0, f * th), (7, f * th)], fill=(255, 255, 255), width=2)
            d.line([(largura - 7, f * th), (largura, f * th)], fill=(255, 255, 255), width=2)
        rot = it.get("rotulo", str(i + 1))
        bx = d.textbbox((0, 0), rot, font=grande)
        d.rectangle([largura - bx[2] - 22, 4, largura - 4, bx[3] + 14], fill=(0, 0, 0))
        d.text((largura - bx[2] - 13, 6), rot, font=grande, fill=(255, 222, 89))
        if it.get("sub"):
            sb = d.textbbox((0, 0), it["sub"], font=pequena)
            d.rectangle([4, th - sb[3] - 12, sb[2] + 16, th - 4], fill=(0, 0, 0))
            d.text((10, th - sb[3] - 9), it["sub"], font=pequena, fill=(255, 255, 255))
        c, l = i % colunas, i // colunas
        folha.paste(img, (pad + c * (largura + pad), pad + l * (th + pad)))
    folha.save(saida, quality=88)


def folha(entrada):
    cfg = ler(entrada)
    montar_folha(cfg["folha"], cfg["itens"], cfg.get("cam"), cfg.get("colunas", 4), cfg.get("largura", 480))
    print(json.dumps({"folha": cfg["folha"]}))


def revisao(entrada):
    """Uma linha por vídeo: ID grande, a arte reduzida e as prévias de celular em tamanho real, lado a lado."""
    cfg = ler(entrada)
    blocos = []
    for v in cfg["itens"]:
        arte = Image.open(v["arte"]).convert("RGB")
        alvo_h = 360 if arte.width > arte.height else 480
        arte = arte.resize((int(arte.width * alvo_h / arte.height), alvo_h), Image.LANCZOS)
        previas = [Image.open(p).convert("RGB") for p in v.get("previas", [])]
        w = 90 + arte.width + 24 + sum(p.width + 24 for p in previas)
        h = max([arte.height] + [p.height for p in previas]) + 20
        b = Image.new("RGB", (w, h), (238, 238, 238))
        d = ImageDraw.Draw(b)
        d.text((18, 10), v["id"], font=fonte(64), fill=(20, 20, 20))
        x = 90
        b.paste(arte, (x, 10))
        x += arte.width + 24
        for p in previas:
            b.paste(p, (x, 10))
            x += p.width + 24
        blocos.append(b)
    larg = max(b.width for b in blocos)
    alt = sum(b.height for b in blocos) + 6 * (len(blocos) - 1)
    folha = Image.new("RGB", (larg, alt), (200, 200, 200))
    y = 0
    for b in blocos:
        folha.paste(b, (0, y))
        y += b.height + 6
    folha.save(cfg["folha"], quality=90)
    print(json.dumps({"folha": cfg["folha"], "largura": larg, "altura": alt}))


if __name__ == "__main__":
    cmd = sys.argv[1]
    if cmd == "analisar":
        c = ler(sys.argv[2])
        if c.get("vertical"):
            analisar_vertical(c, sys.argv[3])
        else:
            analisar(sys.argv[2], sys.argv[3])
    elif cmd == "medir":
        medir_lista(sys.argv[2], sys.argv[3])
    elif cmd == "conferir":
        conferir(sys.argv[2])
    elif cmd == "opcoes":
        c = ler(sys.argv[2])
        montar_folha_vertical(c["folha"], c["itens"])
        print(json.dumps({"folha": c["folha"]}))
    elif cmd == "folha":
        folha(sys.argv[2])
    elif cmd == "revisao":
        revisao(sys.argv[2])
    else:
        raise SystemExit(f"comando desconhecido: {cmd}")
