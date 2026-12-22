"""Montador v2 do Estúdio de Ideias (padrão de edição BAST).

Regras: a voz nunca muda de velocidade; os cortes caem no silêncio real da gravação (o gate do microfone deixa
silêncio digital), com respiro antes/depois e fade curto; pausas longas viram pausas naturais (~0,3 s).
Tempos no plano são da GRAVAÇÃO (segundos da webcam): o montador converte para o tempo do vídeo.

Cena:
  fala: [[a, b], [c, d, "outro.mp4"], ...]
  modo: "cam" (webcam em tela cheia, punch-in alternado a cada corte) | "broll" (gameplay + janela da webcam)
  cam_pos: "br" (padrão) | "tr" | "tapar" (maior, encostada no canto inferior direito)
  clipes: [{arquivo, ini, em(tempo da gravação em que entra; o 1º entra no início), som, trilha, foco}]
     foco: {x, y, z, em, d}  -> zoom suave até (x, y) do quadro 1920x1080, z vezes, começando em `em`
  artes: [{tipo, em, ate | dur, ...}]  tipos: dica, bloco, selo, botao, palavra, texto, marcador
"""
import json, subprocess, sys, math
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / "motion"))
from camada import renderizar_camada  # biblioteca BAST de motion graphics (HyperFrames)
import numpy as np
import fala_audio as fa
from PIL import Image, ImageDraw, ImageFont, ImageFilter

FF = r"C:\Users\duhpl\AppData\Local\Microsoft\WinGet\Packages\yt-dlp.FFmpeg_Microsoft.Winget.Source_8wekyb3d8bbwe\ffmpeg-N-127043-g5a54fcf75e-win64-gpl\bin\ffmpeg.exe"
W, H, FPS = 1920, 1080, 60
SW, SH = 1920, 1080              # tamanho das gravações de origem
VERTICAL = False
VCW, GAME_Y, GAME_H = 1382, 596, 844   # perfil BAST_VERTICAL_V1
CAM_TOP, CAM_H = 24, 560   # janela da webcam: cabelo aos ombros (ver cam_recorte no plano)
ROXO = (157, 43, 255)
ROXO_ESC = (58, 14, 110)
AMARELO = (255, 222, 89)
IMPACT = r"C:\Windows\Fonts\impact.ttf"

PAD_ANTES, PAD_DEPOIS = 0.10, 0.16      # respiro em volta da fala
VOZ_DB = -45.0                          # acima disso é voz (abaixo: silêncio/respiração fraca)
VOZ_CAUDA_DB = -56.0                    # cauda do fim da palavra (sibilante fraca) que ainda faz parte da fala
CAUDA_GAP = 14                          # até 140 ms de silêncio dentro da cauda (consoante oclusiva antes do "s")
SAIDA_FIM_FRASE, SAIDA_EMENDA = 0.10, 0.08  # depois do fim da voz (rente: senão aparece você parando e olhando pra baixo)
PAUSA_MAX, PAUSA_FICA = 0.42, 0.30     # pausa interna maior que PAUSA_MAX vira PAUSA_FICA
FADE = 0.012


CORTES_INFO = []  # um registro por trecho de fala (QA)


def transcricoes_do_plano(plano):
    """{arquivo: transcricao.json} para o corte por palavra. 'transcricoes' no plano (caminhos relativos à pasta)."""
    t = plano.get("transcricoes")
    if not t:
        return None
    base = Path(plano["pasta"])
    return {arq: str(base / j) if not Path(j).is_absolute() else j for arq, j in t.items()}


def fonte(size):
    return ImageFont.truetype(IMPACT, size)


# ======================================================================= áudio: silêncio do gate
_mascaras = {}
_niveis = {}
FIM_USADO = {}


def mascara(arquivo, trilha):
    """Vetor booleano por 10 ms: True = silêncio (gate fechado / quase nada)."""
    k = (arquivo, trilha)
    if k not in _mascaras:
        raw = subprocess.run([FF, "-v", "error", "-i", arquivo, "-map", f"0:a:{trilha}", "-ac", "1", "-ar", "16000",
                              "-f", "s16le", "-"], capture_output=True, check=True).stdout
        x = np.frombuffer(raw, np.int16).astype(np.float32) / 32768.0
        n = len(x) // 160
        rms = np.sqrt((x[: n * 160].reshape(n, 160) ** 2).mean(1))
        db = 20 * np.log10(rms + 1e-9)
        _mascaras[k] = db < -58
        _niveis[id(_mascaras[k])] = db  # nível por 10 ms, para achar o ponto mais baixo quando não há silêncio
    return _mascaras[k]


def recorte(x, y, w, h, sw=1920, sh=1080, cor="black"):
    """Filtro de recorte que aceita área maior que o quadro (x/y negativos ou além da borda): completa com preto
    antes de recortar. Serve para dar folga acima da cabeça quando a câmera gravou o cabelo colado na borda
    (o fundo da webcam é preto, então a emenda não aparece) — melhor que dar zoom e cortar a pessoa."""
    L, T = max(0, -x), max(0, -y)
    R, B = max(0, x + w - sw), max(0, y + h - sh)
    if L or T or R or B:
        return f"pad={sw + L + R}:{sh + T + B}:{L}:{T}:color={cor},crop={w}:{h}:{x + L}:{y + T}"
    return f"crop={w}:{h}:{x}:{y}"


# ======================================================================= webcam sem fundo (recorte da pessoa)
RECORTE_PY = Path(__file__).with_name("recorte_pessoa.py")
OV = 12                 # px do recorte escondidos atrás do painel da gameplay (só o corte da câmera; o queixo fica bem acima)
TRANS = 0.35            # s de cada transição de modo (suave)
ESTADO_FIM = {"modo": None}  # modo da pessoa no fim da cena anterior (para entrar deslizando, sem "pulo")


def _rvm(video, ss, t, mascara_saida, fgr=None, pular=0.0, analise=None):
    cmd = [sys.executable, str(RECORTE_PY), str(video), str(mascara_saida), "--ss", f"{ss:.3f}", "--t", f"{t:.3f}"]
    if fgr:
        cmd += ["--fgr", str(fgr)]
    if pular:
        cmd += ["--pular", f"{pular:.3f}"]
    if analise:
        cmd += ["--analise", str(analise)]
    subprocess.run(cmd, check=True, capture_output=True)


def recorte_trecho(pasta, arq, a, b, work):
    """Cor + máscara da pessoa (RVM) para o trecho [a, b] da webcam, com cache. Começa até 0,5 s antes e descarta
    esse aquecimento, para a máscara já entrar estável."""
    d = Path(work) / "recortes"
    d.mkdir(parents=True, exist_ok=True)
    base = d / f"{Path(arq).stem}_{a:.2f}_{b:.2f}"
    fg, mk = Path(str(base) + "_cor.mp4"), Path(str(base) + "_mask.mp4")
    if not (fg.exists() and mk.exists()):
        aq = min(0.5, a)
        _rvm(pasta / arq, a - aq, b - a + aq, mk, fgr=fg, pular=aq)
    return fg, mk


def enquadrar_pessoa(pasta, arq, faixas, work, amostras=8):
    """ENQUADRAMENTO AUTOMÁTICO a partir da gravação real (nada fixo): amostra trechos das falas, segmenta a pessoa e
    mede topo do cabelo, laterais na altura dos ombros e centro do corpo. Devolve a caixa do recorte (x, y, w, h) na
    webcam: do cabelo (com folga proporcional à altura da pessoa) até a base do quadro, largura dos ombros com folga.
    y/x podem sair do quadro: a área de fora fica transparente."""
    cache = Path(work).parent / f"enquadramento_{Path(arq).stem}.json"
    if cache.exists():
        return json.loads(cache.read_text(encoding="utf-8"))
    tot = sum(b - a for a, b in faixas)
    pontos, acc, alvo = [], 0.0, [(k + 0.5) * tot / amostras for k in range(amostras)]
    for a, b in faixas:
        for x in alvo:
            if acc <= x < acc + (b - a):
                pontos.append(a + (x - acc))
        acc += b - a
    med = []
    tmp = Path(work) / "recortes"
    tmp.mkdir(parents=True, exist_ok=True)
    for k, t in enumerate(pontos):
        js = tmp / f"_analise_{k}.json"
        _rvm(pasta / arq, max(0.0, t - 0.6), 1.0, tmp / f"_analise_{k}.mp4", pular=min(0.6, t), analise=js)
        dados = json.loads(js.read_text())
        med += dados["quadros"]
    sw, sh = dados["largura"], dados["altura"]
    # medidas robustas (um gesto de braço num quadro não pode descentralizar o recorte do vídeo todo):
    # topo = o mais alto que o cabelo chega (não pode cortar); centro e largura dos ombros = medianas
    topo = min(q["topo"] for q in med)
    centro = float(np.median([q["centro_x"] for q in med if q["centro_x"] is not None]))
    larg = float(np.median([q["omb_dir"] - q["omb_esq"] for q in med if q["omb_esq"] is not None]))
    esq, dir_ = int(centro - larg / 2), int(centro + larg / 2)
    alt_pessoa = sh - topo
    folga_topo = 0.08 * alt_pessoa              # proporcional à pessoa, não um número fixo de pixels
    folga_lado = 0.24 * larg                    # gestos de mão cabem sem bater na lateral do recorte
    y0 = int(topo - folga_topo)
    x0, x1 = int(esq - folga_lado), int(dir_ + folga_lado)
    caixa = {"x": x0, "y": y0, "w": x1 - x0, "h": sh - y0, "topo_cabelo": topo, "ombros": [esq, dir_],
             "cabelo_colado_na_borda": bool(topo <= 8), "amostras": len(med)}
    cache.write_text(json.dumps(caixa, indent=1), encoding="utf-8")
    return caixa


PY_CV = "E:/BAST SOCIAL PUBLISHER/SYSTEM/tools/python-producao/Scripts/python.exe"  # tem OpenCV


def analisar_webcam(video, faixas, work):
    """Tipo de fundo + medidas + recortes da gravação (cache por gravação e trechos usados)."""
    chave_cache = abs(hash(tuple((round(a, 2), round(b, 2)) for a, b in faixas))) % 10 ** 8
    cache = Path(work).parent / f"analise_webcam_{Path(video).stem}_{chave_cache}.json"
    if not cache.exists():
        fx = ",".join(f"{a:.2f}-{b:.2f}" for a, b in faixas)
        subprocess.run([PY_CV, str(Path(__file__).with_name("analisar_webcam.py")), str(video), str(cache),
                        "--faixas", fx], check=True, capture_output=True)
    return json.loads(cache.read_text(encoding="utf-8"))


def anim_suave(chaves, d=TRANS):
    """Expressão ffmpeg de um valor que muda por degraus suaves: chaves = [(t, valor), ...] (smoothstep de d s)."""
    if not chaves:
        return "0"
    ex = f"{chaves[0][1]:.2f}"
    for (t0, v0), (t1, v1) in zip(chaves, chaves[1:]):
        if abs(v1 - v0) < 1e-6:
            continue
        x = f"min(max((t-{t1:.3f})/{d},0),1)"
        ex += f"+({v1 - v0:.2f})*({x})*({x})*(3-2*({x}))"
    return ex


def presenca(c, T, dur, demo, artes_tempo):
    """PRESENÇA CONTEXTUAL da pessoa na cena (decisão editorial): 'explica' enquanto fala; 'menor' (e de lado) quando
    entra um destaque/comando no app — não compete com a informação; 'oculto' na demonstração sem fala. Janelas de
    destaque próximas (< 1,5 s) viram uma só, e nenhum modo dura menos que 1,2 s: sem entra-e-sai."""
    jan = sorted([(max(0.0, t0 - 0.2), t1 + 0.2) for t0, t1 in artes_tempo])
    junt = []
    for a, b in jan:
        if junt and a - junt[-1][1] < 1.5:
            junt[-1][1] = max(junt[-1][1], b)
        else:
            junt.append([a, b])
    seg = [(0.0, "explica")]
    for a, b in junt:
        if b - a < 1.2:
            b = a + 1.2
        seg += [(a, "menor"), (b, "explica")]
    if demo > 0:
        seg = [s for s in seg if s[0] < T.dur] + [(T.dur, "oculto")]
    # tira trechos 'explica' curtos espremidos entre dois 'menor'
    limpo = []
    for k, (t, m) in enumerate(seg):
        prox = seg[k + 1][0] if k + 1 < len(seg) else dur
        if m == "explica" and limpo and limpo[-1][1] == "menor" and prox - t < 1.2 and k + 1 < len(seg):
            continue
        if limpo and limpo[-1][1] == m:
            continue
        limpo.append((t, m))
    return limpo


def entradas_pessoa(args, filtros, partes, pasta, work, ins, extra, caixa, larg_max, alt_max, chave=None, aparar=None,
                    esmaecer_base=0):
    """Monta o recorte da pessoa na mesma linha do tempo da fala da cena e escala para caber em larg_max x alt_max SEM
    cortar nada (contain). Saídas: [pes] (RGBA) e [somb] (sombra suave para integrar).
    chave (gravação com FUNDO VERDE): chroma key do ffmpeg na cor medida da gravação + tirada do reflexo verde
    (despill); bordas não verdes do quadro (aparar) são pintadas com a cor da chave antes, para não virarem linha.
    Sem chave: recorte por IA (RVM) — só quando pedido explicitamente no plano."""
    n = len(partes)
    if chave:
        cor = chave["cor"]
        pinta = ""
        for lado, px in (aparar or {}).items():
            if px:
                geo = {"topo": f"x=0:y=0:w=iw:h={px}", "base": f"x=0:y=ih-{px}:w=iw:h={px}",
                       "esq": f"x=0:y=0:w={px}:h=ih", "dir": f"x=iw-{px}:y=0:w={px}:h=ih"}[lado]
                pinta += f"drawbox={geo}:color={cor}:t=fill,"
        for k, (a, b, arq) in enumerate(partes):
            args += ["-ss", f"{a:.3f}", "-t", f"{b - a:.3f}", "-i", str(pasta / arq)]
            filtros.append(f"[{ins}:v]setpts=PTS-STARTPTS,fps={FPS},trim=duration={b - a:.3f},{pinta}"
                           f"chromakey=color={cor}:similarity={chave['similaridade']}:blend={chave['mistura']},"
                           f"despill=type=green:mix=0.6:expand=0.1,format=rgba[pr{k}]")
            ins += 1
        filtros.append("".join(f"[pr{k}]" for k in range(n)) + f"concat=n={n}:v=1:a=0[prc]")
        pad = f",tpad=stop_mode=clone:stop_duration={extra}" if extra > 0 else ""
        filtros.append(f"[prc]null{pad}[prx]")
        fonte_rgba = "[prx]"
    else:
        for k, (a, b, arq) in enumerate(partes):
            fg, mk = recorte_trecho(pasta, arq, a, b, work)
            args += ["-i", str(fg), "-i", str(mk)]
            filtros.append(f"[{ins}:v]setpts=PTS-STARTPTS,fps={FPS},trim=duration={b - a:.3f},format=rgb24[pf{k}]")
            filtros.append(f"[{ins + 1}:v]setpts=PTS-STARTPTS,fps={FPS},trim=duration={b - a:.3f},format=gray[pm{k}]")
            ins += 2
        filtros.append("".join(f"[pf{k}]" for k in range(n)) + f"concat=n={n}:v=1:a=0[pfc]")
        filtros.append("".join(f"[pm{k}]" for k in range(n)) + f"concat=n={n}:v=1:a=0[pmc]")
        pad = f",tpad=stop_mode=clone:stop_duration={extra}" if extra > 0 else ""
        filtros.append(f"[pfc]null{pad}[pfx]")
        filtros.append(f"[pmc]null{pad}[pmx]")
        filtros.append("[pfx][pmx]alphamerge[pax]")
        fonte_rgba = "[pax]"
    s = min(alt_max / caixa["h"], larg_max / caixa["w"])
    W0, H0 = int(caixa["w"] * s) // 2 * 2, int(caixa["h"] * s) // 2 * 2
    # esmaecer_base: os últimos N px do recorte somem aos poucos (câmera perto: quando você precisa subir para o queixo
    # não encostar no painel, a borda cortada da câmera se dissolve no fundo em vez de virar uma linha reta)
    esm = (f",geq=r='r(X,Y)':g='g(X,Y)':b='b(X,Y)':a='alpha(X,Y)*clip((H-1-Y)/{esmaecer_base},0,1)'"
           if esmaecer_base > 0 else "")
    filtros.append(f"{fonte_rgba}format=rgba,{recorte(caixa['x'], caixa['y'], caixa['w'], caixa['h'], cor='black@0')},"
                   f"scale={W0}:{H0}:flags=lanczos,setsar=1{esm},split=2[pes][pes_s]")
    filtros.append("[pes_s]colorchannelmixer=rr=0:rg=0:rb=0:gr=0:gg=0:gb=0:br=0:bg=0:bb=0:aa=0.45,boxblur=18:2[somb]")
    return ins, W0, H0


def refinar(a, b, sil, lim_a=-1e9, lim_b=1e9):
    """Ajusta [a, b] para cair no silêncio e devolve sub-trechos sem as pausas longas.
    lim_a/lim_b: limites duros (emenda com a frase vizinha da mesma tentativa), para a busca não invadir a outra."""
    i = lambda t: max(0, min(len(sil) - 1, int(round(t * 100))))
    # início: volta até achar silêncio (no máx. 0,3 s), depois respiro
    # O Whisper marca o começo da palavra atrasado (às vezes 0,2-0,3 s: "Segura" virava "gura"), por isso a busca vai
    # até 0,4 s; sem silêncio nessa janela, corta no ponto mais baixo dela em vez de cortar no tempo do Whisper.
    ia = i(a)
    j = ia
    while j > ia - 40 and j > 0 and not sil[j]:
        j -= 1
    if sil[j]:
        a2 = max(j / 100 - PAD_ANTES, a - 0.5)
    else:
        nv = _niveis.get(id(sil))
        a2 = (ia - 40 + int(np.argmin(nv[max(0, ia - 40):ia + 1]))) / 100 if nv is not None else a
    # fim: avança até o silêncio (no máx. 0,2 s: o fim do Whisper é mais certo que o começo, e ir além engole palavra
    # curta da tentativa seguinte, como "Você"), depois respiro
    ib = i(b)
    j = ib
    while j < ib + 20 and j < len(sil) - 1 and not sil[j]:
        j += 1
    if not sil[j]:
        nv = _niveis.get(id(sil))
        b2 = (ib + int(np.argmin(nv[ib:ib + 21]))) / 100 if nv is not None else b
    else:
        b2 = j / 100
    if sil[j]:
        k = j
        while k < j + int(PAD_DEPOIS * 100) and k < len(sil) - 1 and sil[k]:
            k += 1
        b2 = k / 100
    a2, b2 = max(a2, lim_a), min(b2, lim_b)
    # pausas internas
    partes = []
    ini = a2
    t = i(a2 + PAD_ANTES + 0.05)
    fim = i(b2 - PAD_DEPOIS)
    while t < fim:
        if sil[t]:
            u = t
            while u < fim and sil[u]:
                u += 1
            if (u - t) / 100 > PAUSA_MAX:
                corte_a = t / 100 + PAUSA_FICA / 2
                corte_b = u / 100 - PAUSA_FICA / 2
                partes.append([ini, corte_a])
                ini = corte_b
            t = u
        t += 1
    partes.append([ini, b2])
    return [p for p in partes if p[1] - p[0] > 0.05]


class Tempo:
    """Converte tempo da gravação -> tempo da cena, depois do refinamento."""

    def __init__(self, partes):
        self.partes = partes  # [(a, b, arquivo)]
        self.off = []
        acc = 0.0
        for a, b, _ in partes:
            self.off.append(acc)
            acc += b - a
        self.dur = acc

    def __call__(self, t, arquivo=None):
        for (a, b, arq), o in zip(self.partes, self.off):
            if (arquivo is None or arq == arquivo) and a - 0.001 <= t <= b + 0.001:
                return o + (t - a)
        # tempo cortado (pausa removida) ou fora: vai para o próximo trecho
        for (a, b, arq), o in zip(self.partes, self.off):
            if (arquivo is None or arq == arquivo) and a > t:
                return o
        return self.dur


# ======================================================================= artes (PNG justo + posição)
def _sombra(im, raio=10, alfa=150, desloc=(0, 6)):
    sh = Image.new("RGBA", (im.width + 60, im.height + 60), (0, 0, 0, 0))
    a = im.split()[3].point(lambda v: v * alfa // 255)
    blk = Image.new("RGBA", im.size, (0, 0, 0, 255))
    blk.putalpha(a)
    sh.paste(blk, (30 + desloc[0], 30 + desloc[1]), blk)
    sh = sh.filter(ImageFilter.GaussianBlur(raio))
    sh.alpha_composite(im, (30, 30))
    return sh


def _texto_contorno(d, xy, txt, f, cor, contorno=6, cor_c=(0, 0, 0)):
    d.text(xy, txt, font=f, fill=cor + (255,), stroke_width=contorno, stroke_fill=cor_c + (255,))


def arte_dica(n, titulo, **_):
    f1, f2 = fonte(72), fonte(64)
    tag = f"DICA {n:02d}"
    tmp = ImageDraw.Draw(Image.new("RGBA", (1, 1)))
    w1 = tmp.textlength(tag, font=f1)
    w2 = tmp.textlength(titulo.upper(), font=f2) if titulo else 0
    h = 96
    sk = 22  # inclinação
    W1 = int(w1 + 56)
    W2 = int(w2 + 70) if titulo else 0
    im = Image.new("RGBA", (W1 + W2 + sk + 10, h + 8), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    if titulo:
        d.polygon([(W1 - 10, 8), (W1 + W2 + sk, 8), (W1 + W2, h + 4), (W1 - 10 - sk, h + 4)], fill=(14, 6, 28, 235))
        _texto_contorno(d, (W1 + 26, 14), titulo.upper(), f2, AMARELO, 3)
    d.polygon([(sk, 0), (W1 + sk, 0), (W1, h + 8), (0, h + 8)], fill=ROXO + (255,))
    d.line([(sk, 0), (W1 + sk, 0)], fill=(205, 150, 255, 255), width=4)
    _texto_contorno(d, (sk + 16, 4), tag, f1, (255, 255, 255), 3, ROXO_ESC)
    return _sombra(im), (18, 18), "desliza"


def arte_bloco(numero, titulo, **_):
    f1, f2 = fonte(60), fonte(150)
    tmp = ImageDraw.Draw(Image.new("RGBA", (1, 1)))
    t2 = titulo.upper()
    size = 150
    while tmp.textlength(t2, font=fonte(size)) > 1500:
        size -= 6
    f2 = fonte(size)
    w = int(max(tmp.textlength(t2, font=f2), 400) + 220)
    h = 300
    im = Image.new("RGBA", (w + 80, h), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    d.polygon([(60, 30), (w + 80, 10), (w + 20, h - 10), (0, h - 30)], fill=ROXO + (248,))
    d.polygon([(60, 30), (w + 80, 10), (w + 76, 22), (58, 42)], fill=(205, 150, 255, 255))
    t1 = f"BLOCO {numero}"
    _texto_contorno(d, ((w + 80 - tmp.textlength(t1, font=f1)) / 2, 40), t1, f1, AMARELO, 3, ROXO_ESC)
    _texto_contorno(d, ((w + 80 - tmp.textlength(t2, font=f2)) / 2, 100), t2, f2, (255, 255, 255), 7, ROXO_ESC)
    im = _sombra(im, 16, 170, (0, 10))
    return im, ((W - im.width) // 2, (H - im.height) // 2 - 20), "desliza_dir"


def arte_selo(texto, cor, **_):
    f = fonte(50)
    tmp = ImageDraw.Draw(Image.new("RGBA", (1, 1)))
    w = int(tmp.textlength(texto, font=f) + 60)
    h = 70
    im = Image.new("RGBA", (w + 20, h), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    d.polygon([(16, 0), (w + 20, 0), (w + 4, h), (0, h)], fill=tuple(cor) + (255,))
    claro = sum(cor) > 450
    _texto_contorno(d, (34, 4), texto, f, (20, 20, 20) if claro else (255, 255, 255), 0)
    return _sombra(im, 8, 140), (28, 130), "desliza"


SIMBOLOS = {"{tri}": ((60, 200, 140), "tri"), "{cir}": ((240, 70, 90), "cir"), "{qua}": ((230, 110, 200), "qua"),
            "{x}": ((90, 150, 255), "x")}


def _botao_ps(d, x, y, s, forma, cor):
    d.ellipse([x, y, x + s, y + s], fill=(20, 20, 26, 255), outline=(255, 255, 255, 255), width=3)
    c = s / 2
    m = s * 0.26
    if forma == "tri":
        d.polygon([(x + c, y + m), (x + s - m, y + s - m * 1.1), (x + m, y + s - m * 1.1)], outline=cor + (255,), width=4)
    elif forma == "cir":
        d.ellipse([x + m, y + m, x + s - m, y + s - m], outline=cor + (255,), width=4)
    elif forma == "qua":
        d.rectangle([x + m * 1.1, y + m * 1.1, x + s - m * 1.1, y + s - m * 1.1], outline=cor + (255,), width=4)
    else:
        d.line([(x + m, y + m), (x + s - m, y + s - m)], fill=cor + (255,), width=4)
        d.line([(x + s - m, y + m), (x + m, y + s - m)], fill=cor + (255,), width=4)


def arte_botao(texto, **_):
    """Comando: texto com marcadores {tri} {cir} {qua} {x} viram botões de PlayStation desenhados."""
    f = fonte(52)
    tmp = ImageDraw.Draw(Image.new("RGBA", (1, 1)))
    pecas = []
    resto = texto
    while resto:
        prox = min([(resto.find(k), k) for k in SIMBOLOS if resto.find(k) >= 0] or [(-1, None)])
        if prox[1] is None:
            pecas.append(("t", resto)); break
        if prox[0] > 0:
            pecas.append(("t", resto[: prox[0]]))
        pecas.append(("b", prox[1]))
        resto = resto[prox[0] + len(prox[1]):]
    s = 62
    larg = sum(tmp.textlength(p, font=f) if k == "t" else s + 8 for k, p in pecas)
    w, h = int(larg + 70), 92
    im = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    d.rounded_rectangle([0, 0, w - 1, h - 1], 22, fill=(10, 6, 20, 230), outline=ROXO + (255,), width=5)
    x = 35
    for k, p in pecas:
        if k == "t":
            _texto_contorno(d, (x, 13), p, f, (255, 255, 255), 0)
            x += tmp.textlength(p, font=f)
        else:
            cor, forma = SIMBOLOS[p]
            _botao_ps(d, x, (h - s) // 2, s, forma, cor)
            x += s + 8
    im = _sombra(im, 10, 160)
    return im, ((W - im.width) // 2 - 180, H - im.height - 40), "sobe"


def arte_palavra(texto, x=None, y=None, size=124, cor=None, **_):
    """Palavra-chave da fala: Impact grande, contorno grosso, sombra; entra com 'pop'."""
    f = fonte(size)
    linhas = texto.split("|")
    tmp = ImageDraw.Draw(Image.new("RGBA", (1, 1)))
    lw = [tmp.textlength(l, font=f) for l in linhas]
    w = int(max(lw) + 40)
    lh = int(size * 1.08)
    im = Image.new("RGBA", (w, lh * len(linhas) + 30), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    for k, l in enumerate(linhas):
        c = tuple(cor) if cor else (AMARELO if k == len(linhas) - 1 and len(linhas) > 1 else (255, 255, 255))
        _texto_contorno(d, ((w - lw[k]) / 2, 8 + k * lh), l, f, c, 9)
    im = _sombra(im, 12, 190, (0, 8))
    cx = 860 if x is None else x
    cy = 800 if y is None else y
    return im, (int(cx - im.width / 2), int(cy - im.height / 2)), "pop"


def arte_texto(texto, y=None, size=110, cor=None, **kw):
    return arte_palavra(texto, x=W // 2, y=(H // 2 if y is None else y), size=size, cor=cor)


ARTES = {"dica": arte_dica, "bloco": arte_bloco, "selo": arte_selo, "botao": arte_botao, "palavra": arte_palavra,
         "texto": arte_texto}


def marcador_seq(pasta, cx, cy, r, texto=None, lado="auto", forma="anel", rw=None, rh=None):
    """Sequência PNG (60 fps) de um marcador: anel (ou retângulo rw x rh) que se desenha com brilho + seta e etiqueta.
    Devolve (padrão de arquivo, x, y, n_quadros)."""
    pasta.mkdir(parents=True, exist_ok=True)
    if rw:
        forma = "ret"
        r = max(rw, rh) / 2
    f = fonte(48)
    tmp = ImageDraw.Draw(Image.new("RGBA", (1, 1)))
    tw = tmp.textlength(texto, font=f) if texto else 0
    # etiqueta para o lado com mais espaço
    if lado == "auto":
        lado = "esq" if cx > W * 0.55 else "dir"
    vert = -1 if cy > H * 0.5 else 1
    lx = cx - r - 120 - tw - 40 if lado == "esq" else cx + r + 120
    ly = cy + vert * (r + 40) - 35
    lx = max(20, min(W - tw - 60, lx))
    ly = max(20, min(H - 90, ly))
    x0 = int(min(cx - r - 30, lx - 20)); y0 = int(min(cy - r - 30, ly - 20))
    x1 = int(max(cx + r + 30, lx + tw + 60)); y1 = int(max(cy + r + 30, ly + 90))
    x0, y0 = max(0, x0), max(0, y0)
    x1, y1 = min(W, x1), min(H, y1)
    N = 30
    for k in range(N):
        p = min(1.0, k / 16)
        p = 1 - (1 - p) ** 3
        q = max(0.0, min(1.0, (k - 12) / 14))
        q = 1 - (1 - q) ** 3
        im = Image.new("RGBA", (x1 - x0, y1 - y0), (0, 0, 0, 0))
        glow = Image.new("RGBA", im.size, (0, 0, 0, 0))
        dg = ImageDraw.Draw(glow)
        d = ImageDraw.Draw(im)
        if forma == "ret":
            bx = [cx - rw / 2 - x0, cy - rh / 2 - y0, cx + rw / 2 - x0, cy + rh / 2 - y0]
        else:
            bx = [cx - r - x0, cy - r - y0, cx + r - x0, cy + r - y0]
        if p > 0:
            ang = 360 * p
            if forma == "anel":
                dg.arc(bx, -90, -90 + ang, fill=AMARELO + (255,), width=22)
                d.arc([bx[0] - 3, bx[1] - 3, bx[2] + 3, bx[3] + 3], -90, -90 + ang, fill=(0, 0, 0, 200), width=14)
                d.arc(bx, -90, -90 + ang, fill=AMARELO + (255,), width=9)
            else:  # retângulo arredondado que cresce do centro
                cxl, cyl = (bx[0] + bx[2]) / 2, (bx[1] + bx[3]) / 2
                s = 0.6 + 0.4 * p
                bb = [cxl - (cxl - bx[0]) * s, cyl - (cyl - bx[1]) * s, cxl + (bx[2] - cxl) * s, cyl + (bx[3] - cyl) * s]
                al = int(255 * min(1, p * 1.5))
                dg.rounded_rectangle(bb, 18, outline=AMARELO + (al,), width=20)
                d.rounded_rectangle([bb[0] - 3, bb[1] - 3, bb[2] + 3, bb[3] + 3], 20, outline=(0, 0, 0, int(al * 0.8)), width=14)
                d.rounded_rectangle(bb, 18, outline=AMARELO + (al,), width=9)
        if texto and q > 0:
            # seta da etiqueta até a borda do anel
            ex = lx + (tw + 40 if lado == "dir" and False else 0)
            sx = (lx - x0) + ((-10) if lado == "dir" else tw + 50)
            sy = (ly - y0) + 35
            ang = math.atan2((cy - y0) - sy, (cx - x0) - sx)
            tx = (cx - x0) - math.cos(ang) * (r + 14)
            ty = (cy - y0) - math.sin(ang) * (r + 14)
            mx, my = sx + (tx - sx) * q, sy + (ty - sy) * q
            d.line([(sx, sy), (mx, my)], fill=(0, 0, 0, 220), width=13)
            d.line([(sx, sy), (mx, my)], fill=AMARELO + (255,), width=7)
            if q > 0.95:
                hl = 26
                a1, a2 = ang + math.radians(150), ang - math.radians(150)
                pts = [(mx, my), (mx + math.cos(a1) * hl, my + math.sin(a1) * hl), (mx + math.cos(a2) * hl, my + math.sin(a2) * hl)]
                d.polygon(pts, fill=AMARELO + (255,), outline=(0, 0, 0, 220))
            al = int(255 * min(1, q * 1.6))
            px, py = lx - x0, ly - y0
            d.rounded_rectangle([px, py, px + tw + 40, py + 70], 14, fill=ROXO + (al,))
            d.text((px + 20, py + 6), texto, font=f, fill=(255, 255, 255, al), stroke_width=2, stroke_fill=ROXO_ESC + (al,))
        glow = glow.filter(ImageFilter.GaussianBlur(9))
        out = Image.new("RGBA", im.size, (0, 0, 0, 0))
        g = glow.split()[3].point(lambda v: v * 120 // 255)
        glow.putalpha(g)
        out.alpha_composite(glow)
        out.alpha_composite(im)
        out.save(pasta / f"m_{k:03d}.png")
    return str(pasta / "m_%03d.png"), x0, y0, N


# ======================================================================= render
# ======================================================================= alvo por OCR (marcação que acompanha o texto)
import unicodedata, difflib, tempfile

OCR_PS1 = Path(__file__).resolve().parent / "ocr.ps1"
_ocr_cache = {}


def _norm(s):
    s = unicodedata.normalize("NFKD", s.lower())
    return "".join(ch for ch in s if ch.isalnum())


def ocr_quadros(arquivo, tempos):
    """Lê com o OCR do Windows os quadros do arquivo nos tempos pedidos. Devolve [lista de palavras por tempo]."""
    falta = [t for t in tempos if (arquivo, round(t, 2)) not in _ocr_cache]
    if falta:
        tmp = Path(tempfile.mkdtemp(prefix="bast_ocr_"))
        imgs = []
        for k, t in enumerate(falta):
            p = tmp / f"q{k:03d}.png"
            subprocess.run([FF, "-v", "error", "-y", "-ss", f"{t:.3f}", "-i", arquivo, "-frames:v", "1",
                            "-vf", f"scale={SW}:{SH}", str(p)], check=True)
            imgs.append(str(p))
        r = subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(OCR_PS1),
                            "-Idioma", "pt-BR"] + imgs, capture_output=True, text=True, encoding="utf-8", errors="replace")
        try:
            dados = json.loads(r.stdout or "[]", strict=False) if r.returncode == 0 else []
        except json.JSONDecodeError:
            dados = []
        for t, d in zip(falta, dados):
            _ocr_cache[(arquivo, round(t, 2))] = d.get("palavras") or []
        for t in falta:
            _ocr_cache.setdefault((arquivo, round(t, 2)), [])
    return [_ocr_cache[(arquivo, round(t, 2))] for t in tempos]


def ocr_clipe(cl, pasta, tempos_locais):
    """OCR dos quadros do clipe JÁ com o filtro da cena (zoom/recorte), nos tempos locais pedidos: posições de tela."""
    chave = (cl["arquivo"], cl["ini"], cl.get("_cadeia"), tuple(round(t, 2) for t in tempos_locais))
    if chave in _ocr_cache:
        return _ocr_cache[chave]
    tmp = Path(tempfile.mkdtemp(prefix="bast_ocr_"))
    vel = cl.get("vel", 1.0)
    subprocess.run([FF, "-v", "error", "-y", "-ss", f"{cl['ini']:.3f}", "-t", f"{cl['_dd'] * vel + 0.3:.3f}",
                    "-i", str(pasta / cl["arquivo"]), "-vf", f"{cl['_cadeia']},fps=10", str(tmp / "q%04d.png")], check=True)
    imgs = []
    for t in tempos_locais:
        k = min(max(int(round(t * 10)) + 1, 1), 99999)
        p = tmp / f"q{k:04d}.png"
        imgs.append(str(p) if p.exists() else None)
    validos = [i for i in imgs if i]
    r = subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(OCR_PS1), "-Idioma", "pt-BR"]
                       + validos, capture_output=True, text=True, encoding="utf-8", errors="replace")
    try:
        dados = json.loads(r.stdout or "[]", strict=False) if r.returncode == 0 else []
    except json.JSONDecodeError:
        dados = []
    por_img = {d.get("img"): d.get("palavras") or [] for d in dados}
    res = [por_img.get(i, []) if i else [] for i in imgs]
    _ocr_cache[chave] = res
    return res


def achar_texto(palavras, alvo, perto=None):
    """Caixa (x, y, w, h) da sequência de palavras que forma `alvo` (tolerante a erro de OCR); a mais perto de `perto`."""
    tokens = [_norm(t) for t in alvo.split() if _norm(t)]
    alvo_n = "".join(tokens)
    melhor = None
    for i, p in enumerate(palavras):
        if difflib.SequenceMatcher(None, _norm(p["t"]), tokens[0]).ratio() < 0.6:
            continue
        # junta os pedaços seguintes da mesma linha enquanto a correspondência com o alvo inteiro melhorar
        sel = [p]
        atual = difflib.SequenceMatcher(None, _norm(p["t"]), alvo_n).ratio()
        j = i + 1
        while j < len(palavras):
            q = palavras[j]
            mesma_linha = abs((q["y"] + q["h"] / 2) - (p["y"] + p["h"] / 2)) < p["h"] * 0.8 and q["x"] > sel[-1]["x"]
            nova = difflib.SequenceMatcher(None, "".join(_norm(s["t"]) for s in sel + [q]), alvo_n).ratio()
            if not mesma_linha or nova <= atual:
                break
            sel.append(q); atual = nova; j += 1
        if atual < 0.7:
            continue
        x0 = min(q["x"] for q in sel); y0 = min(q["y"] for q in sel)
        x1 = max(q["x"] + q["w"] for q in sel); y1 = max(q["y"] + q["h"] for q in sel)
        cx, cy = (x0 + x1) / 2, (y0 + y1) / 2
        d = math.hypot(cx - perto[0], cy - perto[1]) if perto else 0
        nota = len(sel) * 1000 - d
        if melhor is None or nota > melhor[0]:
            melhor = (nota, (x0, y0, x1 - x0, y1 - y0))
    return melhor[1] if melhor else None


def tela_no_tempo(fo, t_local, x, y):
    """Posição na tela de um ponto (x, y) do quadro original, com o zoom do clipe no instante t_local; devolve (x, y, escala)."""
    if not fo:
        return x, y, 1.0
    ts = fo.get("_ts", 0.0)
    p = min(max((t_local - ts) / fo.get("d", 0.7), 0), 1)
    pp = p * p * (3 - 2 * p)
    z = 1 + (fo["z"] - 1) * pp
    sx, sy = fo.get("para", [fo["x"], fo["y"]])
    ox = min(max(fo["x"] * z - (fo["x"] + (sx - fo["x"]) * pp), 0), W * (z - 1))
    oy = min(max(fo["y"] * z - (fo["y"] + (sy - fo["y"]) * pp), 0), H * (z - 1))
    return x * z - ox, y * z - oy, z


def marcador_por_ocr(a, t0, t1, clipes_info, pasta, passo=0.2):
    """Contorno que acompanha o texto-alvo (`alvo`) no clipe que estiver na tela entre t0 e t1 (tempos da cena)."""
    trilha, caixa0 = [], None
    n = max(2, int((t1 - t0) / passo) + 1)
    tempos = [t0 + (t1 - t0) * k / (n - 1) for k in range(n)]
    por_clipe = {}
    for t in tempos:
        info = next((ci for ci in clipes_info if ci[0] <= t < ci[1]), None)
        if info:
            por_clipe.setdefault(id(info[2]), (info, []))[1].append(t)
    perto = (a["cx"], a["cy"]) if "cx" in a else None
    for (d0, _, cl), ts in por_clipe.values():
        leituras = ocr_clipe(cl, pasta, [t - d0 for t in ts])
        for t, pal in zip(ts, leituras):
            cx = achar_texto(pal, a["alvo"], perto)
            if not cx:
                continue
            x, y, w, h = cx
            ox, oy = cl.get("_off", (0, 0))
            x, y = x + ox, y + oy
            trilha.append([round(t, 3), round(x + w / 2, 1), round(y + h / 2, 1)])
            if caixa0 is None:
                caixa0 = (x + w / 2, y + h / 2, w, h)
    trilha.sort()
    if not caixa0:
        print(f"  aviso: alvo '{a['alvo']}' não encontrado pelo OCR; marcação ficou na posição do plano")
        return None
    pad = a.get("folga", 22)
    el = {"tipo": "contorno", "t0": t0, "t1": t1, "x": caixa0[0], "y": caixa0[1],
          "w": caixa0[2] + 2 * pad, "h": caixa0[3] + 2 * pad, "estilo": a.get("estilo", "linha"), "raio": 14,
          "texto": a.get("texto"), "trilha": trilha}
    return el


def _hex(c):
    if isinstance(c, (list, tuple)):
        return "#%02x%02x%02x" % tuple(c[:3])
    return c


def para_biblioteca(a, t0, t1):
    """Converte uma arte do plano no elemento da biblioteca BAST de motion (lib/bast-motion.js)."""
    tp = a["tipo"]
    base = {"t0": t0, "t1": t1}
    if tp == "dica":
        return {**base, "tipo": "dica", "n": a["n"], "titulo": a.get("titulo")}
    if tp == "bloco":
        return {**base, "tipo": "bloco", "n": a["numero"], "titulo": a["titulo"]}
    if tp == "selo":
        c0 = a.get("cor", [70, 225, 120])
        claro = sum(c0[:3]) > 450 if isinstance(c0, (list, tuple)) else c0 in ("verde", "amarelo", "laranja")
        el = {**base, "tipo": "selo", "texto": a["texto"], "cor": _hex(c0), "corTexto": "#111" if claro else "#fff"}
        for k in ("x", "y"):
            if k in a:
                el[k] = a[k]
        return el
    if tp == "botao":
        txt = a["texto"]
        toques = a.get("toques", 2 if txt.count("{") >= 2 and "2X" not in txt.upper() else 0)
        return {**base, "tipo": "botao", "texto": txt, "toques": toques, **{k: a[k] for k in ("x", "y") if k in a}}
    if tp in ("palavra", "texto"):
        el = {**base, "tipo": "palavra", "texto": a["texto"], "tamanho": a.get("size", 120)}
        if a.get("x") is not None:
            el["x"] = a["x"]
        if a.get("y") is not None:
            el["y"] = a["y"]
        if a.get("cor"):
            el["cor"] = _hex(a["cor"])
            el["destaque"] = -1
        return el
    if tp == "marcador":
        if a.get("rw"):
            return {**base, "tipo": "contorno", "x": a["cx"], "y": a["cy"], "w": a["rw"], "h": a["rh"],
                    "estilo": a.get("estilo", "cantos" if a["rw"] > 260 else "linha"), "texto": a.get("texto")}
        return {**base, "tipo": "anel", "x": a["cx"], "y": a["cy"], "r": a.get("r", 80), "texto": a.get("texto")}
    if tp in ("anel", "contorno", "seta", "etiqueta", "holofote", "alerta", "contador"):
        return {**{k: v for k, v in a.items() if k not in ("em", "ate", "dur")}, **base}
    return None


def run(cmd):
    r = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if r.returncode != 0:
        print(r.stderr[-4000:])
        raise SystemExit(f"ffmpeg falhou ({r.returncode})")


def anim_expr(tipo, t0, t1, x, y, w_png):
    """Expressões x/y do overlay para entrar/sair deslizando."""
    p_in = f"min(max((t-{t0})/0.32,0),1)"
    p_out = f"min(max((t-({t1}-0.26))/0.26,0),1)"
    if tipo == "desliza":
        return f"{x}-({w_png}+{x}+40)*(pow(1-{p_in},3)+pow({p_out},3))", f"{y}"
    if tipo == "desliza_dir":
        return f"{x}+({W}-{x}+40)*pow(1-{p_in},3)-({x}+{w_png}+40)*pow({p_out},3)", f"{y}"
    if tipo == "sobe":
        return f"{x}", f"{y}+260*(pow(1-{p_in},3)+pow({p_out},3))"
    return f"{x}", f"{y}"


def cena(plano, i, c, work, preview):
    pasta = Path(plano["pasta"])
    trilha_voz = plano.get("trilha_voz", 0)
    brutos = c["fala"] if isinstance(c["fala"][0], list) else [c["fala"]]
    partes = []
    # frases vizinhas da mesma tentativa (a próxima começa até 0,8 s depois): o corte entre elas é um só, no ponto
    # mais baixo entre o fim de uma e o começo da outra, para a busca de silêncio de uma não pegar palavra da outra
    lim = [[-1e9, 1e9] for _ in brutos]
    for k in range(len(brutos) - 1):
        f, g = brutos[k], brutos[k + 1]
        arq_f = f[2] if len(f) > 2 else plano["webcam"]
        arq_g = g[2] if len(g) > 2 else plano["webcam"]
        if arq_f == arq_g and -0.05 <= g[0] - f[1] < 0.8:
            nv = _niveis[id(mascara(str(pasta / arq_f), trilha_voz))]
            i0, i1 = int(round(f[1] * 100)), max(int(round(g[0] * 100)), int(round(f[1] * 100)) + 1)
            corte = (i0 + int(np.argmin(nv[i0:i1 + 1]))) / 100
            lim[k][1] = lim[k + 1][0] = corte
    fim_frase = c.get("fim_frase", [True] * len(brutos))
    transc = transcricoes_do_plano(plano)
    if transc:
        # CORTE POR PALAVRA + FORMA DE ONDA (fala_audio.py): começo/fim reais da voz com limiares da própria gravação,
        # nunca dentro de palavra nem pegando palavra da tentativa vizinha; só pausas longas encurtadas
        # "fim_max" (opcional, na cena): teto do fim de cada trecho, para quando o fim real fica colado na próxima
        # palavra com ruído de fundo no meio (o corte pegava o começo dela, ex.: o "Qu" de "Quem")
        fim_max = c.get("fim_max") or [None] * len(brutos)
        for k_f, f in enumerate(brutos):
            arq = f[2] if len(f) > 2 else plano["webcam"]
            tj = transc.get(arq)
            if not tj:
                raise SystemExit(f"cortes por palavra: falta a transcrição de {arq} em 'transcricoes'")
            db = fa.nivel_db(str(pasta / arq), trilha_voz)
            L = fa.limiares(str(pasta / arq), trilha_voz)
            a2, b2, info = fa.ajustar_trecho(db, L, fa.palavras(tj), f[0], f[1])
            if k_f < len(fim_max) and fim_max[k_f] is not None and b2 > fim_max[k_f]:
                info["fim_max"] = fim_max[k_f]
                b2 = fim_max[k_f]
            CORTES_INFO.append({"cena": i, "arquivo": arq, **info})
            # "ritmo" (no plano ou na cena): fala mais dinâmica, com pausas internas e bordas mais curtas
            rit = {**(plano.get("ritmo") or {}), **(c.get("ritmo") or {})}
            if rit.get("modo", "sentido") == "sentido":
                # RITMO PELO SENTIDO (ROTEIRO_CLAUDE_CORTES_DE_FALA): hesitação dentro da frase -> ~0,16 s, entre frases
                # do mesmo raciocínio -> ~0,26 s, bordas curtas para a emenda entre trechos/cenas somar o mesmo total;
                # respiração/clique não contam como fala. Ajustável por "ritmo" no plano ou na cena.
                chaves = ("dentro", "entre", "lim_dentro", "lim_entre", "borda_in", "borda_out", "borda_out_frase")
                pecas, rel = fa.ritmo_fala(db, L, fa.palavras(tj), a2, b2, **{k: rit[k] for k in chaves if k in rit})
                CORTES_INFO[-1]["pausas_encurtadas"] = rel
            else:  # modo antigo ("pausa_max"/"respiro"/"emenda")
                pecas = fa.pausas_internas(db, L, a2, b2, rit.get("pausa_max", 0.60), rit.get("respiro", 0.30))
                if "emenda" in rit:
                    pecas = [list(fa.aparar_bordas(db, L, pa, pb, rit["emenda"])) for pa, pb in pecas]
            for a, b in pecas:
                ant = FIM_USADO.get(arq, -99.0)
                if ant - 2.0 < a < ant:
                    a = ant
                if b - a > 0.05:
                    partes.append((a, b, arq))
                    FIM_USADO[arq] = b
        brutos_antigos = []
    else:
        # caminho antigo (limiar fixo de silêncio): pode cortar fim de palavra e pegar sobra de tentativa
        print(f"  AVISO cena {i}: sem 'transcricoes' no plano -> corte antigo por limiar fixo; "
              "use completar_transcricao.py + 'transcricoes' e rode o qa_edicao.py depois do render", flush=True)
        brutos_antigos = brutos
    for k, f in enumerate(brutos_antigos):
        arq = f[2] if len(f) > 2 else plano["webcam"]
        sil = mascara(str(pasta / arq), trilha_voz)
        sub = refinar(f[0], f[1], sil, *lim[k])
        if sub:  # mesma tomada contínua: os dois trechos usam EXATAMENTE o mesmo ponto de corte (áudio contínuo; nunca
            # sobra um buraco entre eles com o começo de uma palavra, como o "D" de "Depois")
            if lim[k][0] > -1e8:
                sub[0][0] = lim[k][0]
            if lim[k][1] < 1e8:
                sub[-1][1] = lim[k][1]
        viz = (c.get("vizinhas") or [[None, None]] * len(brutos))[k]
        if sub and (viz[0] is not None or viz[1] is not None):
            # CORTE PRECISO ENTRE PALAVRAS: o trecho nunca leva o começo da próxima palavra nem o fim da anterior
            # (o Whisper marca o começo da palavra atrasado; por isso o ponto vem do som: o mais silencioso entre elas)
            nv = _niveis[id(sil)]
            def mais_baixo(t0, t1):
                i0, i1 = int(round(t0 * 100)), max(int(round(t1 * 100)), int(round(t0 * 100)) + 1)
                return (i0 + int(np.argmin(nv[i0:i1 + 1]))) / 100
            if viz[1] is not None and viz[1] - f[1] < 1.0 and lim[k][1] > 1e8:  # mesma tomada contínua: intocada
                corte = mais_baixo(f[1] - 0.05, viz[1] + 0.03)
                # a boca começa a se mexer ~0,1-0,2 s antes do som da próxima palavra: o corte fica logo depois do FIM
                # da palavra (onde o som cai e fica no silêncio), não no silêncio colado no começo da próxima
                i0 = int(round((f[1] - 0.25) * 100))
                for q in range(max(0, i0), int(round(corte * 100))):  # (q, não i: i é o número da cena)
                    if nv[q] < -50 and nv[q + 1] < -50 and nv[q + 2] < -50 and (nv[max(0, q - 8):q] > VOZ_DB).any():
                        corte = min(corte, (q + 5) / 100)
                        break
                sub[-1][1] = min(sub[-1][1], corte)
            if viz[0] is not None and f[0] - viz[0] < 1.0 and lim[k][0] < -1e8:
                corte = mais_baixo(viz[0] - 0.03, f[0] + 0.05)
                sub[0][0] = max(sub[0][0], corte)
            sub = [p_ for p_ in sub if p_[1] - p_[0] > 0.05]
        if sub:
            # PAUSAS NATURAIS: entra perto do começo real da voz e sai pouco depois do fim — respiro de fim de frase,
            # emenda curta entre tentativas; só encurta silêncio (nunca corta voz, nunca acelera). Mesma tomada
            # contínua (lim) fica como está.
            nv = _niveis[id(sil)]
            voz = lambda i0, i1: np.where(nv[max(0, i0):max(0, i1)] > VOZ_DB)[0]
            a0, b0 = sub[0][0], sub[-1][1]
            v = voz(int(a0 * 100), int(b0 * 100))
            if len(v):
                if lim[k][0] < -1e8:
                    entrada = 0.06 if k == 0 else 0.08
                    sub[0][0] = max(a0, round(a0 + v[0] / 100 - entrada, 2))
                if lim[k][1] > 1e8:
                    saida = SAIDA_FIM_FRASE if fim_frase[k] else SAIDA_EMENDA
                    # o fim da última palavra pode ser um chiado fraco abaixo de VOZ_DB (o "x" de "Xbox", o "s" final):
                    # acompanha a cauda enquanto o som não cai de vez, para não cortar a palavra no meio
                    # (com o fechamento silencioso de uma consoante no meio: o "k" de "Xbox" antes do "s")
                    j, fim_i = int(a0 * 100) + int(v[-1]), min(int(round(b0 * 100)), len(nv))
                    while j + 1 < fim_i:
                        prox = np.where(nv[j + 1:min(fim_i, j + 1 + CAUDA_GAP)] > VOZ_CAUDA_DB)[0]
                        if not len(prox):
                            break
                        j += 1 + int(prox[-1]) if prox[0] == 0 else 1 + int(prox[0])
                    sub[-1][1] = min(b0, round(j / 100 + 0.01 + saida, 2))
        for a, b in sub:
            # emenda com o trecho anterior (mesma frase dividida em duas cenas): nunca repete áudio
            ant = FIM_USADO.get(arq, -99.0)
            if ant - 2.0 < a < ant:
                a = ant
            if b - a > 0.05:
                partes.append((a, b, arq))
                FIM_USADO[arq] = b
    # pausa extra no fim da cena (respiro entre ideias)
    demo = c.get("demo", 0.0)          # segundos só de gameplay (sem fala) no fim da cena
    extra = c.get("respiro", 0.0) + demo
    T = Tempo(partes)
    dur = T.dur + extra
    out = work / f"cena_{i:03d}.mp4"
    args = [FF, "-y", "-v", "error"]
    filtros = []
    n = len(partes)
    for (a, b, arq) in partes:
        args += ["-ss", f"{a:.3f}", "-t", f"{b - a:.3f}", "-i", str(pasta / arq)]
    cx = plano.get("cam_recorte", [440, 200, 1040, 780])
    for k in range(n):
        d = partes[k][1] - partes[k][0]
        fi_ = fo_ = FADE
        if transcricoes_do_plano(plano):  # microfade adaptativo: curto em silêncio, maior se a emenda cai em som
            db_ = fa.nivel_db(str(pasta / partes[k][2]), trilha_voz)
            L_ = fa.limiares(str(pasta / partes[k][2]), trilha_voz)
            fi_, fo_ = fa.fade_para(db_, L_, partes[k][0]), fa.fade_para(db_, L_, partes[k][1])
        filtros.append(f"[{k}:a:{trilha_voz}]asetpts=PTS-STARTPTS,aresample=48000,aformat=channel_layouts=stereo,"
                       f"afade=t=in:d={fi_:.3f},afade=t=out:st={max(d - fo_, 0):.3f}:d={fo_:.3f}[va{k}]")
        if c["modo"] == "cam" and VERTICAL:
            # REGRA DE ENQUADRAMENTO (vertical): pessoa inteira do topo do cabelo aos ombros, sem zoom nem punch-in.
            # Recorte largo (cam_cta) ajustado à largura (contain); o espaço acima/abaixo vira fundo desfocado da
            # própria webcam (montado depois do concat).
            fx, fy, fw, fh = plano.get("cam_cta", [350, 0, 1300, 1080])
            filtros.append(f"[{k}:v]setpts=PTS-STARTPTS,{recorte(fx, fy, fw, fh)},scale={W}:-2:flags=lanczos,fps={FPS},setsar=1[vv{k}]")
        elif c["modo"] == "cam":
            # punch-in alternado esconde o corte; enquadramento sobe o rosto
            z = c.get("zoom", [1.18, 1.36])[k % 2]
            cw, ch = int(1920 / z) // 2 * 2, int(1080 / z) // 2 * 2
            x0 = max(0, min(1920 - cw, int(c.get("centro_x", 900) - cw / 2)))
            y0 = 1080 - ch
            filtros.append(f"[{k}:v]setpts=PTS-STARTPTS,crop={cw}:{ch}:{x0}:{y0},scale={W}:{H}:flags=lanczos,fps={FPS},setsar=1[vv{k}]")
        else:
            filtros.append(f"[{k}:v]setpts=PTS-STARTPTS,fps={FPS},setsar=1[vv{k}]")
    filtros.append("".join(f"[vv{k}][va{k}]" for k in range(n)) + f"concat=n={n}:v=1:a=1[camv][voz0]")
    if extra > 0:
        filtros.append(f"[voz0]apad=pad_dur={extra}[voz]")
        filtros.append(f"[camv]tpad=stop_mode=clone:stop_duration={extra}[camx]")
    else:
        filtros.append("[voz0]anull[voz]")
        filtros.append("[camv]null[camx]")
    ins = n
    clipes_info = []  # (início, fim, clipe) em tempo da cena, para as marcações por OCR
    sem_fundo = VERTICAL and plano.get("cam_modo") == "recorte" and plano.get("_caixa")
    if c["modo"] == "cam" and sem_fundo:
        # CTA sem fundo: você inteiro e grande sobre o fundo da marca; a base do recorte (corte da câmera) some num
        # degradê; "SEGUE O BAST" fica acima da cabeça
        y_base = H - 250
        # no CTA você está de frente e sozinho na tela: recorte só com a largura dos ombros (+ folga pequena), para
        # ficar maior; altura e topo do cabelo continuam os da análise da gravação
        cx_ = dict(plano["_caixa"])
        esq, dir_ = cx_["ombros"]
        meio, larg = (esq + dir_) / 2, dir_ - esq
        cx_["x"], cx_["w"] = int(meio - 0.58 * larg), int(1.16 * larg)
        ins, W0, H0 = entradas_pessoa(args, filtros, partes, pasta, work, ins, extra, cx_,
                                      larg_max=1000, alt_max=y_base - 470,
                                      chave=plano.get("_chave"), aparar=plano.get("_aparar"))
        filtros.append("[camx]nullsink")
        filtros.append(f"gradients=s={W}x{H}:c0=0x2c0b4f:c1=0x0b0414:x0={W // 2}:y0=0:x1={W // 2}:y1={H}:"
                       f"type=linear:speed=0.00001:d={dur:.3f},fps={FPS},format=yuv420p[cbg]")
        # degradê que esconde o corte da câmera: só no tronco, nunca no queixo (altura pela posição do queixo medida)
        fade, y_fim = 300, y_base
        md = plano.get("_medidas")
        if md:
            queixo = md.get("queixo", md["topo_cabelo"] + 1.48 * md["rosto_altura"])
            abaixo = (md["altura"] - queixo) * (H0 / cx_["h"])
            fade = int(max(24, min(300, 0.6 * abaixo)))
            # câmera perto (pouco corpo abaixo do queixo): você sobe até o queixo ficar ~50 px acima da faixa da legenda
            y_fim = int(min(y_base, y_base - 80 + abaixo))
        faixa = work / f"degrade_base_{fade}.png"
        if not faixa.exists():
            g = Image.new("RGBA", (W, fade))
            for yy in range(fade):
                g.paste((11, 4, 20, int(255 * (yy / max(1, fade - 1)) ** 1.6)), (0, yy, W, yy + 1))
            g.save(faixa)
        args += ["-loop", "1", "-t", f"{dur:.3f}", "-i", str(faixa)]
        filtros.append(f"[cbg][somb]overlay=(W-w)/2+10:{y_fim}-h+14[c1]")
        filtros.append(f"[c1][pes]overlay=(W-w)/2:{y_fim}-h[c2]")
        filtros.append(f"[c2][{ins}:v]overlay=0:{y_fim - fade}:shortest=1[c3]")
        filtros.append(f"color=c=0x0b0414:s={W}x{H - y_fim}:d={dur:.3f},fps={FPS}[cfim]")
        filtros.append(f"[c3][cfim]overlay=0:{y_fim}[base]")
        ins += 1
        ESTADO_FIM["modo"] = "cta"
    elif c["modo"] == "cam" and VERTICAL:
        fx, fy, fw, fh = plano.get("cam_cta", [350, 0, 1300, 1080])
        fgh = int(round(W * fh / fw / 2)) * 2
        y_fg = plano.get("cam_cta_y", (H - fgh) // 2)
        filtros.append("[camx]split=2[camfg][cambg]")
        filtros.append(f"[cambg]scale=-2:{H}:flags=bicubic,crop={W}:{H},boxblur=24:2,eq=brightness=-0.10:saturation=0.9,setsar=1[cambgv]")
        filtros.append(f"[cambgv][camfg]overlay=0:{y_fg}[base]")
    elif c["modo"] == "cam":
        filtros.append("[camx]null[base]")
    else:
        clipes = [dict(cl, foco=dict(cl["foco"]) if cl.get("foco") else None) for cl in c["clipes"]]
        inicios = [0.0] + [T(cl["em"]) for cl in clipes[1:]]
        partes_v = []
        for k, cl in enumerate(clipes):
            d0 = inicios[k]
            d1 = inicios[k + 1] if k + 1 < len(clipes) else dur
            clipes_info.append((d0, d1, cl))
            dd = max(d1 - d0, 0.1)
            vel = cl.get("vel", 1.0)
            args += ["-ss", f"{cl['ini']:.3f}", "-t", f"{dd * vel + 0.3:.3f}", "-i", str(pasta / cl["arquivo"])]
            vf = f"[{ins}:v]setpts=(PTS-STARTPTS)/{vel},trim=duration={dd:.3f},setpts=PTS-STARTPTS,scale={SW}:{SH}:flags=lanczos,fps={FPS},setsar=1"
            fo = cl.get("foco")
            if fo:
                ts = T(fo["em"]) - d0 if "em" in fo else fo.get("t", 0.3)
                fo["_ts"] = ts
                ds = fo.get("d", 0.7)
                p = f"min(max((t-{ts:.3f})/{ds},0),1)"
                pp = f"(({p})*({p})*(3-2*({p})))"
                Z = f"(1+({fo['z']}-1)*{pp})"
                fx, fy = fo["x"], fo["y"]
                sx, sy = fo.get("para", [fx, fy])
                xe = f"min(max({fx}*{Z}-({fx}+({sx}-{fx})*{pp}),0),{SW}*({Z}-1))"
                ye = f"min(max({fy}*{Z}-({fy}+({sy}-{fy})*{pp}),0),{SH}*({Z}-1))"
                vf += (f",scale=w='trunc({SW}*{Z}/2)*2':h='trunc({SH}*{Z}/2)*2':eval=frame:flags=bicubic,"
                       f"crop={SW}:{SH}:x='trunc({xe})':y='trunc({ye})':exact=1")
            if VERTICAL:  # faixa da gameplay do perfil BAST_VERTICAL_V1: recorte de ~1380 px, largura total
                vx = cl.get("vx", (fo or {}).get("para", [960])[0] if fo else 960)
                x0 = int(min(max(vx - VCW / 2, 0), SW - VCW))
                vf += f",crop={VCW}:{SH}:{x0}:0,scale={W}:{GAME_H}:flags=lanczos"
                cl["_off"] = (0, GAME_Y)
            cl["_cadeia"] = vf.split("]", 1)[1]  # o mesmo filtro, para ler o quadro já com zoom no OCR
            cl["_dd"] = dd
            vf += f",format=yuv420p[v{k}]"
            filtros.append(vf)
            partes_v.append((ins, dd, cl.get("som", 0.0), vel, cl.get("trilha", 1)))
            ins += 1
        filtros.append("".join(f"[v{k}]" for k in range(len(partes_v))) + f"concat=n={len(partes_v)}:v=1:a=0[gp]")
        if VERTICAL:
            # fundo = a própria gameplay ampliada e desfocada; webcam com borda roxa no topo (perfil BAST_VERTICAL_V1)
            filtros.append("[gp]split=2[gp1][gpb]")
            filtros.append(f"[gpb]scale=-2:{H // 4},crop={W // 4}:{H // 4},boxblur=12:2,eq=brightness=-0.03:saturation=1.15,"
                           f"scale={W}:{H}:flags=bicubic,setsar=1,fps={FPS}[bgv]")
            if sem_fundo:
                # VOCÊ SEM FUNDO, ATRÁS DO PAINEL DA GAMEPLAY: o corpo "sai" de trás do painel (a base cortada da câmera
                # fica escondida); tamanho calculado pelo espaço acima do painel e pela caixa da sua gravação.
                # câmera perto (pouco corpo abaixo do queixo): você sobe até o queixo ficar ~40 px acima do painel, e a
                # base do recorte esmaece (não aparece a linha do corte da câmera)
                cxp, md = plano["_caixa"], plano.get("_medidas")
                s_ = min((GAME_Y + OV - 30) / cxp["h"], (W - 80) / cxp["w"])
                yb, esm = GAME_Y + OV, 0
                if md and md.get("queixo"):
                    abaixo_px = (md["altura"] - md["queixo"]) * s_
                    yb = int(min(GAME_Y + OV, GAME_Y - 40 + abaixo_px))
                    if yb < GAME_Y:
                        esm = int(GAME_Y - yb + 24)
                ins, W0, H0 = entradas_pessoa(args, filtros, partes, pasta, work, ins, extra, plano["_caixa"],
                                              larg_max=W - 80, alt_max=GAME_Y + OV - 30,
                                              chave=plano.get("_chave"), aparar=plano.get("_aparar"),
                                              esmaecer_base=esm)
                filtros.append("[camx]nullsink")
                tempos = []
                for a in c.get("artes", []):
                    if a["tipo"] in ("marcador", "botao"):
                        t0 = T(a["em"]) if "em" in a else a.get("t0", 0.0)
                        t1 = T(a["ate"]) if "ate" in a else t0 + a.get("dur", 2.0)
                        tempos.append((t0, t1))
                segs = presenca(c, T, dur, demo, tempos)
                if c.get("webcam") == "oculta":  # cena só de tela (tutorial): você sai deslizando e fica fora
                    segs = [(0.0, "explica"), (0.05, "oculto")] if ESTADO_FIM["modo"] not in ("oculto", None) else [(0.0, "oculto")]
                if ESTADO_FIM["modo"] == "oculto" and segs[0][1] == "explica":
                    segs = [(0.0, "oculto"), (0.05, "explica")] + segs[1:]  # volta deslizando de trás do painel
                ESTADO_FIM["modo"] = segs[-1][1]
                c["_presenca"] = segs
                K = {"explica": 1.0, "menor": 0.78, "oculto": 1.0}
                X = {"explica": W / 2, "menor": W - W0 * 0.78 / 2 - 24, "oculto": W / 2}
                Y = {"explica": yb, "menor": yb, "oculto": yb + H0 + 40}  # a base fica sempre atrás do painel
                ek, ex_, ey = (anim_suave([(t, D[m]) for t, m in segs]) for D in (K, X, Y))
                esc = f"scale=w='trunc({W0}*({ek})/2)*2':h='trunc({H0}*({ek})/2)*2':eval=frame:flags=bicubic"
                filtros.append(f"[somb]{esc}[somb2]")
                filtros.append(f"[pes]{esc}[pes2]")
                filtros.append(f"[bgv][somb2]overlay=x='({ex_})-w/2+10':y='({ey})-h+14':eval=frame[b1]")
                filtros.append(f"[b1][pes2]overlay=x='({ex_})-w/2':y='({ey})-h':eval=frame[b2]")
                filtros.append(f"[b2][gp1]overlay=0:{GAME_Y}[base]")
            else:
                filtros.append(f"[bgv][gp1]overlay=0:{GAME_Y}[gpv]")
                bw = 6
                ih = CAM_H - 2 * bw
                iw = int(round(ih * cx[2] / cx[3] / 2)) * 2
                filtros.append(f"[camx]{recorte(*cx)},scale={iw}:{ih}:flags=lanczos,"
                               f"pad={iw + 2 * bw}:{ih + 2 * bw}:{bw}:{bw}:color=0x9D2BFF,fps={FPS},setsar=1[pip]")
                quando = f":enable='lt(t,{T.dur:.3f})'" if demo > 0 else ""  # na demonstração a webcam some
                filtros.append(f"[gpv][pip]overlay=(W-w)/2:{CAM_TOP}:shortest=1{quando}[base]")
        pos = c.get("cam_pos", "br")
        b = 5
        if pos == "tapar":
            pw, ph, px, py = 470, 352, W - 470, H - 352
        else:
            pw, ph = 352, 264
            px = W - pw - 30
            py = H - ph - 30 if pos == "br" else 150
        if not VERTICAL:
            filtros.append(f"[camx]{recorte(*cx)},scale={pw - 2 * b}:{ph - 2 * b}:flags=lanczos,"
                           f"pad={pw}:{ph}:{b}:{b}:color=0x9D2BFF,fps={FPS},setsar=1[pip]")
        if not VERTICAL and plano.get("pip", True):
            filtros.append(f"[gp][pip]overlay={px}:{py}:shortest=1[base]")
        elif not VERTICAL:  # webcam já embutida na gameplay: sem quadro extra no canto
            filtros.append("[pip]nullsink")
            filtros.append("[gp]null[base]")
        ajogo = []
        for k, (idx, dd, vol, vel, tr) in enumerate(partes_v):
            if vol > 0:
                at = f",atempo={vel}" if vel != 1.0 else ""
                filtros.append(f"[{idx}:a:{tr}]asetpts=PTS-STARTPTS{at},atrim=duration={dd:.3f},volume={vol},"
                               f"aresample=48000,aformat=channel_layouts=stereo,afade=t=in:d=0.08,afade=t=out:st={max(dd - 0.1, 0):.3f}:d=0.1[ga{k}]")
            else:
                filtros.append(f"anullsrc=r=48000:cl=stereo,atrim=duration={dd:.3f}[ga{k}]")
            ajogo.append(f"[ga{k}]")
        if demo > 0:  # som do jogo sobe na demonstração, sem fala
            filtros.append("".join(ajogo) + f"concat=n={len(ajogo)}:v=0:a=1,volume='if(gte(t,{T.dur:.3f}),6,1)':eval=frame[jogo]")
        else:
            filtros.append("".join(ajogo) + f"concat=n={len(ajogo)}:v=0:a=1[jogo]")
    # ---- artes: biblioteca BAST de motion (HyperFrames) numa camada transparente só
    atual = "base"
    if plano.get("motor_artes", "hyperframes") == "hyperframes" and c.get("artes"):
        els = []
        for a in c["artes"]:
            t0 = T(a["em"]) if "em" in a else a.get("t0", 0.0)
            t1 = T(a["ate"]) if "ate" in a else t0 + a.get("dur", 2.0)
            el = None
            if a.get("alvo") and c["modo"] != "cam":
                el = marcador_por_ocr(a, round(t0, 3), round(min(t1, dur - 0.02), 3), clipes_info, pasta)
            if el is None and a.get("so_ocr"):
                continue  # sem o texto no quadro, não marca nada (melhor que marcar no lugar errado)
            if el is None:
                el = para_biblioteca(a, round(t0, 3), round(min(t1, dur - 0.02), 3))
            if el:
                els.append(el)
        mov = renderizar_camada(els, dur, work / f"camada_{i:03d}.mov", fps=FPS, nome=f"{plano.get('nome', 'cena')}_{i:03d}", w=W, h=H)
        args += ["-i", str(mov)]
        filtros.append(f"[{ins}:v]format=yuva420p,setpts=PTS-STARTPTS[cam_motion]")
        filtros.append(f"[{atual}][cam_motion]overlay=0:0:eof_action=pass:format=auto[o_motion]")
        atual = "o_motion"
        ins += 1
    for k, a in enumerate(c.get("artes", []) if plano.get("motor_artes", "hyperframes") != "hyperframes" else []):
        t0 = T(a["em"]) if "em" in a else a.get("t0", 0.0)
        if "ate" in a:
            t1 = T(a["ate"])
        else:
            t1 = t0 + a.get("dur", 2.0)
        t1 = min(t1, dur - 0.02)
        if a["tipo"] == "marcador":
            padrao, mx, my, nq = marcador_seq(work / f"m_{i:03d}_{k}", a["cx"], a["cy"], a.get("r", 80), a.get("texto"),
                                              a.get("lado", "auto"), a.get("forma", "anel"), a.get("rw"), a.get("rh"))
            args += ["-framerate", str(FPS), "-i", padrao]
            filtros.append(f"[{ins}:v]format=rgba,tpad=stop_mode=clone:stop_duration={max(t1 - t0, 0.5):.3f},"
                           f"fade=out:st={max(t1 - t0 - 0.2, 0.1):.3f}:d=0.2:alpha=1,setpts=PTS-STARTPTS+{t0:.3f}/TB[ar{k}]")
            filtros.append(f"[{atual}][ar{k}]overlay={mx}:{my}:eof_action=pass:enable='between(t,{t0:.3f},{t1:.3f})'[o{k}]")
        else:
            png = work / f"arte_{i:03d}_{k}.png"
            kw = {kk: vv for kk, vv in a.items() if kk not in ("tipo", "em", "ate", "dur", "t0")}
            im, (ax, ay), anim = ARTES[a["tipo"]](**kw)
            im.save(png)
            args += ["-loop", "1", "-t", f"{dur:.3f}", "-i", str(png)]
            if anim == "pop":
                p = f"min(max((t-{t0:.3f})/0.22,0),1)"
                S = f"(0.55+0.45*(1-pow(1-{p},3))+0.10*sin(3.14159*{p}))"
                cxp, cyp = ax + im.width / 2, ay + im.height / 2
                filtros.append(f"[{ins}:v]format=rgba,fade=in:st={t0:.3f}:d=0.12:alpha=1,fade=out:st={max(t1 - 0.18, t0):.3f}:d=0.18:alpha=1,"
                               f"scale=w='trunc(iw*{S}/2)*2':h='trunc(ih*{S}/2)*2':eval=frame[ar{k}]")
                filtros.append(f"[{atual}][ar{k}]overlay=x='{cxp:.0f}-overlay_w/2':y='{cyp:.0f}-overlay_h/2':enable='between(t,{t0:.3f},{t1:.3f})'[o{k}]")
            else:
                xe, ye = anim_expr(anim, t0, t1, ax, ay, im.width)
                filtros.append(f"[{ins}:v]format=rgba[ar{k}]")
                filtros.append(f"[{atual}][ar{k}]overlay=x='{xe}':y='{ye}':enable='between(t,{t0:.3f},{t1:.3f})'[o{k}]")
        atual = f"o{k}"
        ins += 1
    filtros.append(f"[{atual}]format=yuv420p[vout]")
    if c["modo"] == "cam":
        filtros.append("[voz]anull[aout]")
    else:
        filtros.append("[voz][jogo]amix=inputs=2:duration=first:normalize=0[aout]")
    args += ["-filter_complex", ";".join(filtros), "-map", "[vout]", "-map", "[aout]", "-t", f"{dur:.3f}"]
    q = ["-c:v", "h264_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", "30" if preview else "19", "-b:v", "0",
         "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-ar", "48000", str(out)]
    run(args + q)
    return out, partes


def main():
    global W, H, VERTICAL
    plano = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
    if plano.get("formato") == "vertical":
        W, H, VERTICAL = 1080, 1920, True
    preview = "--preview" in sys.argv
    so = None
    if "--so" in sys.argv:
        so = {int(x) for x in sys.argv[sys.argv.index("--so") + 1].split(",")}
    work = Path(plano["trabalho"])
    work.mkdir(parents=True, exist_ok=True)
    feitos, mapa = [], []
    faixas = [f[:2] for c in plano["cenas"] for f in (c["fala"] if isinstance(c["fala"][0], list) else [c["fala"]])
              if (f[2] if len(f) > 2 else plano["webcam"]) == plano["webcam"]]
    if VERTICAL and plano.get("cam_auto", True) and plano.get("segmentacao") != "ia":
        # DETECÇÃO AUTOMÁTICA DO FUNDO DA WEBCAM (analisar_webcam.py): verde -> chroma e você sem fundo na composição;
        # normal (ou preto) -> imagem original, sem recorte nenhum; enquadramento calculado da gravação nos dois casos
        an = analisar_webcam(Path(plano["pasta"]) / plano["webcam"], faixas, work)
        print("webcam:", an["fundo"], an.get("aviso", ""), flush=True)
        plano["_medidas"] = an.get("medidas")
        if an["fundo"] == "verde":
            plano.update(cam_modo="recorte", _caixa=an["recorte"], _chave=an["chave"], _aparar=an.get("aparar"))
        else:
            plano.update(cam_modo="janela", cam_recorte=an["janela"], cam_cta=an["cta"])
    elif plano.get("cam_modo") == "recorte":  # recorte por IA (RVM), só quando pedido (segmentacao: "ia")
        plano["_caixa"] = enquadrar_pessoa(Path(plano["pasta"]), plano["webcam"], faixas, work)
        print("enquadramento automático (IA):", plano["_caixa"], flush=True)
    ESTADO_FIM["modo"] = None
    for i, c in enumerate(plano["cenas"]):
        if so is not None and i not in so:
            feitos.append(work / f"cena_{i:03d}.mp4")
            continue
        print(f"cena {i}: {c.get('nome', '')}", flush=True)
        o, partes = cena(plano, i, c, work, preview)
        feitos.append(o)
        mapa.append({"cena": i, "nome": c.get("nome"), "modo": c.get("modo"), "arquivo_cena": str(o),
                     "trechos": [[round(a, 3), round(b, 3), f] for a, b, f in partes]})
    (work / ("cortes.json" if so is None else "cortes_parcial.json")).write_text(
        json.dumps({"plano": sys.argv[1], "cenas": mapa, "trechos_info": CORTES_INFO}, ensure_ascii=False, indent=1),
        encoding="utf-8")
    if so is not None and "--juntar" not in sys.argv:
        return
    lista = work / "lista.txt"
    lista.write_text("".join(f"file '{p.as_posix()}'\n" for p in feitos), encoding="utf-8")
    bruto = work / "montado_bruto.mp4"
    run([FF, "-y", "-v", "error", "-f", "concat", "-safe", "0", "-i", str(lista), "-c", "copy", str(bruto)])
    final = Path(plano["saida"])
    final.parent.mkdir(parents=True, exist_ok=True)
    run([FF, "-y", "-v", "error", "-i", str(bruto), "-c:v", "copy", "-af", "loudnorm=I=-14:TP=-1.5:LRA=11",
         "-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-movflags", "+faststart", str(final)])
    print("ok", final)


if __name__ == "__main__":
    main()
