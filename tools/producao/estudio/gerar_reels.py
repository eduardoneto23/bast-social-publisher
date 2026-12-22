"""Gera os planos dos 20 reels verticais (1080x1920) a partir de:
- o de-para da gravação vertical (falas escolhidas, com tempo exato de cada frase);
- o plano horizontal (gameplay de cada dica: clipes, zooms, marcações por OCR e comandos);
- os textos de tela do roteiro.

Estrutura de cada reel: GANCHO (gameplay + texto grande) → EXPLICAÇÃO (gameplay + comandos/marcações) → CTA (rosto).
uso: gerar_reels.py <depara_verticais.json> <plano_horizontal.json> <pasta_trabalho> <pasta_saida> [reels: 1,2,3]
"""
import json, subprocess, sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))

FF = r"C:\Users\duhpl\AppData\Local\Microsoft\WinGet\Packages\yt-dlp.FFmpeg_Microsoft.Winget.Source_8wekyb3d8bbwe\ffmpeg-N-127043-g5a54fcf75e-win64-gpl\bin\ffprobe.exe"

TITULOS = {
    1: "O caminhão que atravessa rios", 2: "Conserte seu carro sem ir à oficina", 3: "O Premium que economiza seu dinheiro",
    4: "Como descobrir se o carro tem nitro", 5: "Não abandone seu carro capotado", 6: "Saia do carro sem desligar o motor",
    7: "Dê uma portada na cara do NPC", 8: "Como se esconder da polícia no carro", 9: "Desligue o rádio em segundos",
    10: "Como colocar e retirar o silenciador", 11: "Atraia inimigos com um assobio", 12: "Marque os inimigos antes de invadir",
    13: "O minimapa mostra o barulho que você faz", 14: "Guarde a adrenalina para a hora certa",
    15: "Consulte o histórico de conversas", 16: "Deixe seu parceiro dirigir", 17: "Mande seu parceiro vender o roubo",
    18: "Quem paga o pedágio no GTA VI", 19: "Personalize seu visual", 20: "Provoque os NPCs e arrume confusão",
}
TEXTOS = {
    1: ["ESSE CARRO MORREU!", "O SEGREDO É|O SNORKEL", "TESTE NA PRÁTICA"],
    2: ["CARRO DESTRUÍDO?", "NÃO PRECISA|IR À OFICINA", "REPARO PELO CELULAR"],
    3: ["VALE A PENA|COMPRAR?", "3 REPAROS GRÁTIS", "3 ENTREGAS GRÁTIS"],
    4: ["SEU CARRO|TEM NITRO?", "OLHA O PAINEL!", "CONFIRA O|COMBUSTÍVEL"],
    5: ["CAPOTOU?", "NÃO ABANDONE!", "EMPURRE E DESVIRE"],
    6: ["FUGA PREPARADA!", "MOTOR CONTINUA|LIGADO", "CUIDADO COM|OS NPCs"],
    7: ["NPC NÃO ESPERAVA|POR ESSA", "PORTADA NA CARA!", "DE MOTO É PIOR!"],
    8: ["A POLÍCIA ESTÁ|TE RECONHECENDO?", "ABAIXE NO CARRO!", "DIFICULTE A|IDENTIFICAÇÃO"],
    9: ["RÁDIO DESLIGADO!", "DUAS VEZES|NA SETA", "DICA RÁPIDA"],
    10: ["MODO FURTIVO|ATIVADO", "COLOQUE O|SILENCIADOR", "NÃO ENTREGUE|SUA POSIÇÃO"],
    11: ["UM ASSOBIO...", "E ELE VEM|ATÉ VOCÊ!", "FURTIVIDADE|NO GTA VI"],
    12: ["MARQUE ANTES|DE INVADIR", "INIMIGOS|IDENTIFICADOS", "ATÉ ATRÁS|DAS PAREDES!"],
    13: ["CUIDADO COM|O BARULHO!", "CORRER =|MAIS RUÍDO", "AGACHADO =|MENOS RUÍDO"],
    14: ["NÃO GASTE À TOA!", "ADRENALINA", "GUARDE PARA|A EMERGÊNCIA"],
    15: ["PERDEU A|INSTRUÇÃO?", "CONSULTE O|HISTÓRICO", "NÃO PERCA DETALHES|DA MISSÃO"],
    16: ["DEIXE ELE DIRIGIR!", "EXPLORE O|SNAPMATIC", "MARQUE SEU|DESTINO"],
    17: ["NÃO PERCA TEMPO!", "MANDE SEU|PARCEIRO", "ELE FAZ A VENDA!"],
    18: ["QUEM PAGA|ESSA CONTA?", "O DONO ORIGINAL?", "VAMOS TESTAR!"],
    19: ["PERSONALIZE SEU|PERSONAGEM", "DETALHES QUE|FAZEM DIFERENÇA", "QUAL É SEU ESTILO?"],
    20: ["PROVOQUE OS NPCs!", "MOSTRE O DEDO!", "VAI DAR BRIGA!"],
}
# quantas frases finais do roteiro de cada reel são o CTA (falado no rosto)
CTA = {1: 2, 2: 2, 3: 1, 4: 1, 5: 2, 6: 2, 7: 2, 8: 2, 9: 2, 10: 1, 11: 2, 12: 1, 13: 2, 14: 1, 15: 2, 16: 1, 17: 1,
       18: 2, 19: 2, 20: 2}
# CTA trocado na hora da gravação (tempo na webcam dos verticais)
CTA_GRAVADO = {20: [[1534.8, 1538.3]]}  # "Você já provocou o NPC desse jeito? Deixa nos comentários"
# trechos corrigidos à mão depois do QA pós-edição (qa_edicao.py), por (reel, índice da frase no roteiro):
# o Whisper escondeu a retomada ou trocou a última palavra, e o de-para escolheu a ponta errada
FALA_MANUAL = {
    (7, 0): [[529.0, 531.86]],                         # "...um segundo de paz" ("paz" saiu como "Pass")
    (16, 2): [[1220.81, 1224.69], [1236.43, 1239.87]],  # Snapmatic + "você pode ir em opções e marcar ... destino"
    (19, 1): [[1398.15, 1401.93]],                     # sem "use o direcion..." da tentativa anterior
}
# selo de veracidade (roteiro: não apresentar como testado o que não foi reproduzido)
SELO = {1: ("TESTADO NO JOGO", [70, 225, 120]), 2: ("TESTADO NO JOGO", [70, 225, 120]), 3: ("TESTADO NO JOGO", [70, 225, 120]),
        4: ("TESTADO NO JOGO", [70, 225, 120]), 5: ("TESTADO NO JOGO", [70, 225, 120]), 6: ("TESTADO NO JOGO", [70, 225, 120]),
        7: ("TESTADO NO JOGO", [70, 225, 120]), 10: ("TESTADO NO JOGO", [70, 225, 120]),
        17: ("SEGUNDO A COMUNIDADE", [255, 150, 40]), 18: ("SEGUNDO A COMUNIDADE", [255, 150, 40])}

DEMO = 6.0                      # demonstração só com gameplay depois do gancho (roteiro: 0:04 a 0:12)
GAME_Y, GAME_H = 596, 844       # faixa da gameplay no vertical
Y_TOPO, Y_BAIXO = GAME_Y + 150, GAME_Y + GAME_H - 120
# ENQUADRAMENTO DA WEBCAM (regra): do topo do cabelo (com margem) aos ombros, sem zoom. Medido na webcam dos
# verticais: cabelo em y≈270, queixo y≈870, rosto centrado em x≈1000. Janela 16:9; CTA: recorte largo em "contain".
WEBCAM_PADRAO = "Webcam para os verticais.mp4"
CAM_RECORTE = [174, 150, 1653, 930]   # 16:9, ~13% de folga acima do cabelo, até os ombros
CAM_CTA = [350, 0, 1300, 1080]
# SINCRONIA COM A FALA (regra): textos, destaques e trocas de clipe entram na palavra em que o assunto é falado e
# saem no fim da frase; nada fica antecipado nem acumulado. Textos ficam numa faixa ABAIXO da gameplay (não cobrem o
# app/menu). Âncora = trecho da fala (sem acento/caixa). Reels fora deste dicionário usam o modo antigo.
Y_TEXTO, TAM_TEXTO = GAME_Y + GAME_H + 92, 80
SYNC = {
    2: {"textos": ["não precisa", "solicita o reparo"],
        # CENAS PELO CONTEXTO DA FALA (catálogo de cenas): (palavra-âncora, assuntos em ordem de prioridade)
        "cenas": {"gancho": [("destruiu seu carro", ["batida", "carro_sendo_destruido", "carro_destruido"])],
                  "explicacao": [("não precisa", ["carro_destruido_personagem", "carro_destruido"]),
                                 ("abre o celular", ["app_scooter_abrindo", "app"]),
                                 ("solicita o reparo", ["app_consertar"]),
                                 ("muito mais prático", ["dirigindo", "mapa"]),
                                 ("até aquele carro", ["carro_capotado", "carro_destruido"]),
                                 ("pode ser recuperado", ["carro_recuperado", "carro_consertado"])]},
        "clipes": {3: "abre o celular", 4: "até aquele carro"},
        "extras": {"Consertar": "solicita o reparo"}},
    3: {"textos": ["três reparos", "três entregas"],
        "clipes": {3: "se você costuma", 4: "aquele tipo de coisa"},
        "extras": {"Premium": "scooter bros premium"},
        "novos": [{"tipo": "marcador", "alvo": "Tornar-se premium", "clipe": 3, "ancora": "paga uma vez"}]},
    10: {"textos": ["colocar ou retirar", "entregar sua posição"],
         "clipes": {3: "e você consegue colocar", 4: "com ele", 5: "sem ele"},
         "extras": {"PERSONALIZAR": "customizar", "EQUIPAR SILENCIADOR": "colocar ou retirar"}},
    15: {"textos": ["histórico de diálogo", "recuperar aquelas informações"],
         "clipes": {2: "aperte o touchpad", 3: "lá você consegue"},
         "extras": {"TOUCHPAD  >  REGISTRO": "aperte o touchpad", "REGISTRO": "registros"}},
    16: {"textos": ["snapmatic", "marcar localização"],
         "clipes": {3: "e olha esse detalhe", 4: "depois é só"},
         "extras": {"OPTIONS  >  DEFINIR DESTINO": "ir em opções"}},
}
PALAVRAS = None  # transcrição palavra por palavra da gravação (carregada no main)
CATALOGO = []    # catálogo de cenas (EDICAO/catalogo_cenas/catalogo_cenas.json): o que cada trecho de vídeo mostra
USO = {}         # memória de uso no vídeo: arquivo -> [[ini, fim], ...] já mostrados
CENAS_CTX = []


def _sobrepoe(arq, a, b):
    return sum(max(0.0, min(b, y) - max(a, x)) for x, y in USO.get(arq, []))


def escolher_cena(tags, precisa, reservadas=(), preferir=()):
    """SELEÇÃO POR CONTEXTO: a melhor cena do catálogo para o assunto falado. Ordem: assunto exato (1ª tag) > mesmo
    contexto (tags seguintes); cena ainda não usada > já usada (reuso é o último recurso, de preferência outro trecho);
    qualidade; duração que cobre a fala. Nunca usa trecho marcado 'evitar' nem cena sem relação com as tags."""
    melhor, nota_m = None, -1e9
    for c in CATALOGO:
        if c.get("evitar"):
            continue
        comuns = [k for k, t in enumerate(tags) if t in c["tags"]]
        if not comuns:
            continue
        dur = c["fim"] - c["ini"]
        nota = (len(tags) - comuns[0]) * 10 + c.get("qualidade", 1) * 3
        sob = _sobrepoe(c["arquivo"], c["ini"], c["fim"])
        if sob > 0:
            nota -= 12 if sob >= 0.6 * dur else 6      # já usada: só se não houver alternativa
        if dur < precisa:
            nota -= 2
        if id(c) in reservadas:
            nota -= 20                                 # é a única cena de um momento seguinte: fica para ele
        if c["arquivo"] in preferir:
            nota += 3                                  # mesmo vídeo da cena vizinha: a história não pula de carro/dia/noite
        if nota > nota_m:
            melhor, nota_m = c, nota
    return melhor


def janela_cena(c, precisa, atraso=0.3):
    """Início do trecho: o 'ponto' (instante-chave) cai ~0,3 s depois da palavra; sem ponto, o começo do trecho; cabe
    a fala inteira (se a cena é curta, começa mais cedo nela) e evita repetir o pedaço já mostrado da mesma cena."""
    ini = (c["ponto"] - atraso) if "ponto" in c else c["ini"]
    ini = max(c["ini"], min(ini, c["fim"] - precisa))
    for x, y in USO.get(c["arquivo"], []):        # reuso: pula para depois do pedaço já mostrado, se couber
        if x <= ini < y and y + precisa <= c["fim"] + 1.0:
            ini = y
    return round(max(0.0, ini), 2)


def clipes_por_contexto(roteiro, falas, extra_fim=0.0):
    """Clipes de uma cena seguindo a HISTÓRIA da fala (não a ordem da gravação): cada âncora abre um clipe com a cena
    que melhor mostra o que está sendo dito; a duração vai até a próxima âncora (no tempo da fala emendada)."""
    marcos = sorted(((ancorar(a, falas)[0], tags) for a, tags in roteiro), key=lambda m: decorrido(m[0], falas))
    total = sum(b - a for a, b in falas)
    # reserva: se um momento só tem UMA cena possível para o assunto exato, os outros momentos não a gastam antes
    unicas = {}
    for k, (t, tags) in enumerate(marcos):
        cands = [c for c in CATALOGO if not c.get("evitar") and tags[0] in c["tags"]]
        if len(cands) == 1:
            unicas[k] = id(cands[0])
    def rodada(preferencias):
        uso0 = {a: list(v) for a, v in USO.items()}
        cls, arqs = [], []
        for k, (t, tags) in enumerate(marcos):
            prox = decorrido(marcos[k + 1][0], falas) if k + 1 < len(marcos) else total + extra_fim
            precisa = max(0.8, prox - (0.0 if k == 0 else decorrido(t, falas)))
            c = escolher_cena(tags, precisa, reservadas={v for j, v in unicas.items() if j != k},
                              preferir=preferencias.get(k, ()))
            if c is None:
                raise SystemExit(f"nenhuma cena do catálogo para {tags}")
            ini = janela_cena(c, precisa)
            USO.setdefault(c["arquivo"], []).append([ini, ini + precisa])
            clip = {"arquivo": c["arquivo"], "ini": ini, "som": c.get("som", 0.13), "vx": c.get("vx", 960), "_mostra": c["mostra"]}
            if "trilha" in c:  # faixa de áudio do jogo no arquivo (vídeo de celular/YouTube só tem a 0)
                clip["trilha"] = c["trilha"]
            if "foco" in c:  # zoom do catálogo (ex.: menu no canto da tela): {x, y, z, t?, d?} no quadro 1920x1080
                clip["foco"] = dict(c["foco"])
            if k > 0:
                clip["em"] = round(t, 2)
            cls.append(clip); arqs.append(c["arquivo"])
        return cls, arqs, uso0
    # 1ª rodada escolhe; 2ª refaz preferindo, em empate, o mesmo vídeo das cenas vizinhas (continuidade da história)
    _, arqs, uso0 = rodada({})
    USO.clear(); USO.update(uso0)
    pref = {k: {a for j, a in enumerate(arqs) if abs(j - k) == 1} for k in range(len(arqs))}
    cls, _, _ = rodada(pref)
    return cls


def _n(w):
    from alinhar import norm  # mesma normalização do de-para ("3" = "três", sem acento)
    return norm(w)


def _igual(t, a):
    import difflib  # tolera a transcrição torta de termo em inglês ("Toadpad" = touchpad)
    return t == a or (len(a) > 3 and difflib.SequenceMatcher(None, t, a).ratio() >= 0.6)


def ancorar(ancora, falas):
    """Onde a âncora é falada dentro dos trechos usados: (início da 1ª palavra, fim da frase/trecho que a contém)."""
    alvo = [_n(x) for x in ancora.split()]
    pal = [w for w in PALAVRAS if any(a - 0.05 <= w[0] <= b for a, b in falas)]
    toks = [_n(w[2]) for w in pal]
    for i in range(len(toks) - len(alvo) + 1):
        if all(_igual(t, a) for t, a in zip(toks[i:i + len(alvo)], alvo)):
            t0 = pal[i][0]
            fim = next(b for a, b in falas if a - 0.05 <= t0 <= b)
            return t0, fim
    raise SystemExit(f"âncora não encontrada na fala: {ancora!r}")


def dur_video(p, cache={}):
    if p not in cache:
        r = subprocess.run([FF, "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", str(p)],
                           capture_output=True, text=True)
        cache[p] = float(r.stdout.strip() or 0)
    return cache[p]


def clipes_da_dica(plano_h, n):
    """Clipes, marcações e comandos da dica n no plano horizontal (tempos relativos ao início de cada clipe)."""
    cenas = [c for c in plano_h["cenas"] if c["nome"].split()[0] == f"d{n}"]
    clipes, extras = [], []
    for c in cenas:
        cl = c.get("clipes", [])
        ems = [None] + [k.get("em") for k in cl[1:]]
        fala0 = c["fala"][0][0] if isinstance(c["fala"][0], list) else c["fala"][0]
        ems[0] = fala0
        for k, (clip, em) in enumerate(zip(cl, ems)):
            fim = ems[k + 1] if k + 1 < len(ems) else None
            clipes.append({"clip": clip, "em_h": em, "fim_h": fim})
        for a in c.get("artes", []):
            if a["tipo"] == "marcador" and a.get("alvo"):
                extras.append(a)
            elif a["tipo"] == "botao":
                extras.append(a)
    # cada extra fica preso ao clipe em que aparece (deslocamento dentro do clipe)
    for a in extras:
        dono = None
        for k, ci in enumerate(clipes):
            if ci["em_h"] is not None and ci["em_h"] <= a["em"] and (ci["fim_h"] is None or a["em"] < ci["fim_h"]):
                dono = k
        a["_clipe"] = dono if dono is not None else 0
        base = clipes[a["_clipe"]]["em_h"] or a["em"]
        a["_off"] = max(0.0, a["em"] - base)
        a["_dur"] = max(0.8, a["ate"] - a["em"])
    return clipes, extras


def decorrido(t, falas):
    """Tempo da gravação -> segundos de fala já emendada (as frases vêm de tentativas distantes)."""
    acc = 0.0
    for a, b in falas:
        if t <= b:
            return acc + max(0.0, t - a)
        acc += b - a
    return acc


def mapa_fala(falas):
    """Fração da fala (0..1) -> tempo da gravação, percorrendo os trechos escolhidos."""
    total = sum(b - a for a, b in falas)
    def f(x):
        alvo = x * total
        for a, b in falas:
            if alvo <= b - a:
                return a + alvo
            alvo -= b - a
        return falas[-1][1]
    return f, total


def montar_reel(n, sec, plano_h, pasta, webcam):
    for k, f in enumerate(sec["frases"]):
        if (n, k) in FALA_MANUAL:
            f["_trechos"] = FALA_MANUAL[(n, k)]
    frases = [f for f in sec["frases"] if f.get("escolhida")]
    ncta = CTA[n]
    corpo, cta = frases[:-ncta], frases[-ncta:]
    gancho, expl = corpo[:1], corpo[1:]
    seg = lambda fs: [t for f in fs for t in (f.get("_trechos")
                                              or [[round(f["escolhida"]["ini"], 2), round(f["escolhida"]["fim"], 2)]])]
    clipes, extras = clipes_da_dica(plano_h, n)
    if not clipes:
        raise SystemExit(f"reel {n}: sem gameplay da dica no plano horizontal")
    textos = TEXTOS[n]
    cenas = []

    sync = SYNC.get(n)

    def cena_broll(nome, falas, lista, artes, troca=None, recuo=None):
        f, total = mapa_fala(falas)
        cls = []
        k_n = len(lista)
        for k, ci in enumerate(lista):
            c = dict(ci["clip"])
            c.pop("em", None)
            fo = c.get("foco")
            if k > 0:
                c["em"] = round(troca[k] if troca and troca.get(k) else f(k / k_n), 2)
            ini_rel = (c["em"] if k > 0 else falas[0][0])
            fatia = total / k_n
            r = (recuo or {}).get(k, 0.0)  # clipe que entrou antes da hora: começa antes na filmagem
            if troca:  # duração real do clipe (no tempo da fala emendada): até a próxima troca ou o fim
                prox = troca.get(k + 1) if k + 1 < k_n else None
                fatia = max(0.5, decorrido(prox if prox else falas[-1][1], falas) - decorrido(ini_rel, falas))
                r = min(r, c["ini"])
                c["ini"] = round(c["ini"] - r, 2)
            src_dur = dur_video(pasta / c["arquivo"])
            precisa = fatia + (DEMO if (nome == "gancho" and k == k_n - 1) else 0.0)
            c["ini"] = round(min(c["ini"], max(0.0, src_dur - precisa * c.get("vel", 1.0) - 0.4)), 2)
            if fo:
                off_f = max(0.0, (fo["em"] - (ci["em_h"] or fo["em"])))
                if troca:
                    el = min(decorrido(ini_rel, falas) + r + off_f, decorrido(ini_rel, falas) + fatia * 0.8)
                    c["foco"] = dict(fo, em=round(f(el / total), 2))
                else:
                    c["foco"] = dict(fo, em=round(ini_rel + min(off_f, fatia * 0.5), 2))
                c["vx"] = fo["x"]
            # trechos do vídeo de referência com a webcam do criador no canto inferior direito (≈ 19:05–19:50):
            # o recorte vertical fica à esquerda, deixando a câmera dele fora do quadro
            if c["arquivo"].startswith("Video original") and 1140 <= c["ini"] <= 1200:
                c["vx"] = 749
                if c.get("foco"):
                    c["foco"]["x"] = min(c["foco"]["x"], 700)
            c["_k"] = k
            cls.append(c)
        cenas.append({"nome": nome, "modo": "broll", "fala": falas, "clipes": [{k: v for k, v in c.items() if k != "_k"} for c in cls],
                      "artes": artes, "respiro": 0.0})
        return f, total, cls

    # 1) GANCHO: primeiros clipes da dica (a demonstração) + texto grande
    n_g = 1 if len(clipes) <= 3 else 2
    g_falas = seg(gancho)
    f_g, tot_g = mapa_fala(g_falas)
    if sync:  # o texto do gancho dura a fala do gancho; a demonstração fica limpa (só o jogo)
        artes_g = [{"tipo": "palavra", "texto": textos[0], "em": g_falas[0][0], "ate": g_falas[-1][1] + 0.25,
                    "x": 540, "y": Y_TEXTO, "size": TAM_TEXTO}]
    else:
        artes_g = [{"tipo": "palavra", "texto": textos[0], "t0": 0.05, "dur": tot_g + DEMO * 0.6, "x": 540, "y": Y_TOPO, "size": 104}]
    if sync and "cenas" in sync and CATALOGO:
        cenas.append({"nome": "gancho", "modo": "broll", "fala": g_falas, "artes": artes_g, "respiro": 0.0,
                      "clipes": clipes_por_contexto(sync["cenas"]["gancho"], g_falas, extra_fim=DEMO)})
    else:
        cena_broll("gancho", g_falas, clipes[:n_g], artes_g)
    cenas[-1]["demo"] = DEMO

    # 2) EXPLICAÇÃO: o resto da gameplay, comandos e marcações por OCR presos aos clipes, textos 2 e 3
    e_falas = seg(expl)
    f_e, tot_e = mapa_fala(e_falas)
    resto = clipes[n_g:] or clipes[-1:]
    if sync:
        resto_cenas = explicacao_sincronizada(n, sync, e_falas, resto, n_g, extras, textos, cena_broll, cta, seg)
        return cenas + resto_cenas
    artes_e = [
        {"tipo": "palavra", "texto": textos[1], "t0": 0.15, "dur": min(3.2, tot_e * 0.35), "x": 540, "y": Y_BAIXO, "size": 96},
        {"tipo": "palavra", "texto": textos[2], "t0": tot_e * 0.62, "dur": min(3.2, tot_e * 0.35), "x": 540, "y": Y_BAIXO, "size": 96},
    ]
    if n in SELO:
        artes_e.append({"tipo": "selo", "texto": SELO[n][0], "cor": SELO[n][1], "t0": 0.3, "dur": min(3.5, tot_e * 0.4), "x": 30, "y": GAME_Y + 24})
    _, _, cls = cena_broll("explicacao", e_falas, resto, artes_e)
    inicio_clip = [0.0] + [None] * (len(cls) - 1)
    for a in extras:
        k = a["_clipe"] - n_g
        if k < 0 or k >= len(cls):
            continue
        t_ini = (k / len(cls)) * tot_e + min(a["_off"], 0.6 * tot_e / len(cls))
        dur = min(a["_dur"], tot_e / len(cls))
        if a["tipo"] == "botao":
            artes_e.append({"tipo": "botao", "texto": a["texto"], "t0": round(t_ini, 2), "dur": round(dur + 0.6, 2), "x": 540, "y": Y_BAIXO - 140})
        else:
            artes_e.append({"tipo": "marcador", "alvo": a["alvo"], "texto": a.get("texto"), "so_ocr": True,
                            "t0": round(t_ini, 2), "dur": round(dur, 2), "cx": 540, "cy": GAME_Y + GAME_H / 2})

    cenas.append(cena_cta(n, cta, seg))
    return cenas


def cena_cta(n, cta, seg):
    """CTA: você inteiro (cabelo aos ombros) + "SEGUE O BAST" acima da imagem, nos 2,6 s finais."""
    c_falas = CTA_GRAVADO.get(n) or seg(cta)
    _, tot_c = mapa_fala(c_falas)
    artes_c = [{"tipo": "palavra", "texto": "SEGUE O BAST|PRA MAIS DICAS", "t0": max(0.2, tot_c - 2.6), "dur": 2.6, "x": 540, "y": 330, "size": 92}]
    return {"nome": "cta", "modo": "cam", "zoom_v": [1.0, 1.0], "centro_x": 1030, "fala": c_falas, "artes": artes_c, "respiro": 0.35}


def explicacao_sincronizada(n, sync, e_falas, resto, n_g, extras, textos, cena_broll, cta, seg):
    """Explicação com tudo preso à fala: troca de clipe, texto e destaque entram na palavra-âncora e saem no fim da
    frase (máx. 3,5 s para texto, 2,8 s para destaque); um texto sai quando o próximo entra."""
    # troca de clipe: (1) clipe com destaque começa "palavra do destaque − atraso do alvo no clipe", para o alvo estar
    # na tela quando é falado; (2) senão, na âncora da fala; (3) nenhum clipe passa do seu trecho útil (o tempo que
    # tinha no plano horizontal; depois disso a filmagem costuma virar transição/tela preta): o próximo entra antes.
    desejo = {k - n_g: ancorar(a, e_falas)[0] for k, a in sync.get("clipes", {}).items() if k - n_g > 0}
    com_alvo = set()
    for a in extras:
        chave = a.get("alvo") or a.get("texto")
        k = a["_clipe"] - n_g
        if k > 0 and chave in sync.get("extras", {}):
            desejo[k] = ancorar(sync["extras"][chave], e_falas)[0] - a["_off"]
            if a["tipo"] == "marcador":
                com_alvo.add(k)
    for a in sync.get("novos", []):
        if a["clipe"] - n_g > 0:
            desejo.setdefault(a["clipe"] - n_g, ancorar(a["ancora"], e_falas)[0] - 0.6)
            com_alvo.add(a["clipe"] - n_g)
    # trecho útil: o do plano horizontal, mas no mínimo 2,5 s (senão o destaque some antes de dar para ler)
    util = [max(2.5, ci["fim_h"] - ci["em_h"]) if ci["fim_h"] and ci["em_h"] and 0.8 <= ci["fim_h"] - ci["em_h"] <= 20
            else 5.0 for ci in resto]
    # as frases vêm de tentativas distantes na gravação: a conta é feita no tempo da fala já emendada.
    # fim_util = quando acaba o trecho útil do clipe no ar; se o próximo tem que entrar antes da hora (o anterior
    # acabou), ele começa mais cedo NA FILMAGEM (recuo): mostra a navegação que leva ao alvo e o alvo continua na hora.
    para_fonte, _ = mapa_fala(e_falas)
    total = sum(b - a for a, b in e_falas)
    troca, recuo, ini_ant, fim_util = {}, {}, 0.0, util[0]
    ini_f = [ci["clip"]["ini"] for ci in resto]  # início de cada clipe na filmagem (depois do recuo)
    for k in range(1, len(resto)):
        quer = decorrido(desejo[k], e_falas) if k in desejo else fim_util
        s = min(max(quer, ini_ant + 0.8), fim_util, total - 0.5)
        troca[k] = round(para_fonte(s / total), 2)
        # recuo só para clipe com alvo de destaque (tempo crítico); nos outros ele só puxaria transição/tela preta
        r = max(0.0, quer - s) if k in com_alvo else 0.0
        ca, cb = resto[k - 1]["clip"], resto[k]["clip"]
        if ca["arquivo"] == cb["arquivo"]:  # o recuo não pode reprisar filmagem que o clipe anterior já mostrou
            ja_mostrou = ini_f[k - 1] + (s - ini_ant) * ca.get("vel", 1.0)
            if ini_f[k] - r < ja_mostrou < ini_f[k] + util[k]:
                r = max(0.0, ini_f[k] - ja_mostrou)
        recuo[k] = round(r, 2)
        ini_f[k] -= recuo[k]
        fim_util = s + recuo[k] + util[k]
        ini_ant = s
    if "cenas" in sync and CATALOGO:  # cenas por contexto: as trocas do plano horizontal não valem
        troca, recuo = {}, {}
    artes = []
    # textos: um por vez, na faixa abaixo da gameplay
    tx = [(ancorar(a, e_falas), t) for a, t in zip(sync["textos"], textos[1:])]
    for k, ((t0, fim), txt) in enumerate(tx):
        ate = min(fim + 0.25, t0 + 3.5)
        if k + 1 < len(tx):
            ate = min(ate, tx[k + 1][0][0] - 0.05)
        artes.append({"tipo": "palavra", "texto": txt, "em": round(t0 - 0.1, 2), "ate": round(max(ate, t0 + 1.0), 2),
                      "x": 540, "y": Y_TEXTO, "size": TAM_TEXTO})
    # selo de veracidade: curto, no início da explicação, no canto do jogo
    if n in SELO:
        artes.append({"tipo": "selo", "texto": SELO[n][0], "cor": SELO[n][1], "em": e_falas[0][0],
                      "ate": e_falas[0][0] + 1.8, "x": 30, "y": GAME_Y + 24})
    # destaques e comandos herdados do plano horizontal + os novos, presos à palavra
    itens = [dict(a, _ancora=sync["extras"][a.get("alvo") or a.get("texto")]) for a in extras
             if (a.get("alvo") or a.get("texto")) in sync.get("extras", {})]
    itens += [dict(a, _ancora=a["ancora"]) for a in sync.get("novos", [])]
    for a in itens:
        t0, fim = ancorar(a["_ancora"], e_falas)
        ate = round(min(fim + 0.2, t0 + 2.8), 2)
        if a["tipo"] == "botao":
            artes.append({"tipo": "botao", "texto": a["texto"], "em": round(t0, 2), "ate": ate, "x": 540, "y": Y_TEXTO})
        else:
            # o destaque sai junto com o clipe em que o alvo está (nunca fica sobre o clipe seguinte)
            kk = (a.get("_clipe", a.get("clipe", n_g))) - n_g
            if kk + 1 in troca and decorrido(troca[kk + 1], e_falas) > decorrido(t0, e_falas):
                lim = para_fonte((decorrido(troca[kk + 1], e_falas) - 0.05) / total)
                if decorrido(lim, e_falas) < decorrido(ate, e_falas):
                    ate = round(lim, 2)
            artes.append({"tipo": "marcador", "alvo": a["alvo"], "texto": a.get("texto"), "so_ocr": True,
                          "em": round(t0, 2), "ate": ate, "cx": 540, "cy": GAME_Y + GAME_H / 2})
    # faixa de baixo (textos e comandos): um item por vez — o anterior sai quando o próximo entra
    # e o mesmo para os destaques na tela do jogo: nunca dois contornos ao mesmo tempo
    for grupo in (("palavra", "botao"), ("marcador",)):
        faixa = sorted([a for a in artes if a["tipo"] in grupo], key=lambda a: a["em"])
        _um_por_vez(faixa)
    if "cenas" in sync and CATALOGO:   # cenas escolhidas pelo contexto da fala (catálogo + memória de uso)
        CENAS_CTX.append({"nome": "explicacao", "modo": "broll", "fala": e_falas, "artes": artes, "respiro": 0.0,
                          "clipes": clipes_por_contexto(sync["cenas"]["explicacao"], e_falas)})
        return [CENAS_CTX.pop(), cena_cta(n, cta, seg)]
    cena_broll("explicacao", e_falas, resto, artes, troca=troca, recuo=recuo)
    return [cena_cta(n, cta, seg)]


def _um_por_vez(faixa):
    for a, b in zip(faixa, faixa[1:]):
        a["ate"] = round(max(a["em"] + 0.8, min(a["ate"], b["em"] - 0.05)), 2)
        if a["ate"] > b["em"]:
            b["em"] = round(a["ate"] + 0.05, 2)


def main():
    """Opções (todas opcionais; o padrão é a gravação dos verticais de 26/11):
    --webcam ARQ  --trilha N  --transcricao JSON  --cam_recorte x,y,w,h  --cam_cta x,y,w,h  --cam_modo janela|recorte
    (recortes podem passar da borda: o montar completa com preto)."""
    args, op = [], {}
    it = iter(sys.argv[1:])
    for a in it:
        if a.startswith("--"):
            op[a[2:]] = next(it)
        else:
            args.append(a)
    dep = json.load(open(args[0], encoding="utf-8"))
    plano_h = json.load(open(args[1], encoding="utf-8"))
    work, saida = Path(args[2]), Path(args[3])
    so = {int(x) for x in args[4].split(",")} if len(args) > 4 else None
    pasta = Path(plano_h["pasta"])
    webcam = op.get("webcam", WEBCAM_PADRAO)
    trilha = int(op.get("trilha", 0))
    nums = lambda k, d: [int(v) for v in op[k].split(",")] if k in op else d
    global PALAVRAS  # tempos de palavra da gravação, para prender a edição à fala
    tr = Path(op["transcricao"]) if "transcricao" in op else Path(args[0]).parent / "transcricao_webcam_verticais_pedacos.json"
    PALAVRAS = [w for s_ in json.load(open(tr, encoding="utf-8")) for w in s_["words"]]
    cat = pasta / "EDICAO" / "catalogo_cenas" / "catalogo_cenas.json"
    if cat.exists():
        CATALOGO[:] = json.load(open(cat, encoding="utf-8"))["cenas"]
    if webcam != WEBCAM_PADRAO:  # correções à mão e CTA trocado valem só para a gravação em que foram medidos
        FALA_MANUAL.clear(); CTA_GRAVADO.clear()
    planos = []
    for sec in dep:
        n = int(sec["secao"].split()[-1])
        if so and n not in so:
            continue
        USO.clear()  # a memória de cenas usadas vale dentro de cada vídeo
        cenas = montar_reel(n, sec, plano_h, pasta, webcam)
        # onde termina cada frase (o montar dá um respiro natural no fim de frase e emenda curta entre tentativas)
        fins = {round((f.get("_trechos") or [[f["escolhida"]["ini"], f["escolhida"]["fim"]]])[-1][1], 2)
                for f in sec["frases"] if f.get("escolhida")}
        for c in cenas:
            c["fim_frase"] = [round(t[1], 2) in fins for t in c["fala"]]
            # vizinhas na gravação: fim da palavra anterior e começo da próxima (o montar corta no silêncio entre elas,
            # para nenhum trecho levar o começo/fim de outra palavra — nem na troca de cena)
            viz = []
            for a, b in (t[:2] for t in c["fala"]):
                ant = [w[1] for w in PALAVRAS if w[1] <= a + 0.02 and w[1] > a - 1.5]
                prox = [w[0] for w in PALAVRAS if w[0] >= b - 0.02 and w[0] < b + 1.5]
                viz.append([max(ant) if ant else None, min(prox) if prox else None])
            c["vizinhas"] = viz
        nome = f"REEL{n:02d}"
        plano = {"pasta": str(pasta).replace("\\", "/"), "webcam": webcam, "trilha_voz": trilha,
                 "cam_recorte": nums("cam_recorte", CAM_RECORTE), "cam_cta": nums("cam_cta", CAM_CTA),
                 "cam_modo": op.get("cam_modo", "janela"),  # "recorte" = webcam sem fundo, composição dinâmica
                 "formato": "vertical", "nome": nome, "trabalho": str(work / nome).replace("\\", "/"),
                 "saida": str(saida / f"REEL {n:02d} - {TITULOS[n]}.mp4").replace("\\", "/"), "cenas": cenas}
        Path(plano["trabalho"]).mkdir(parents=True, exist_ok=True)
        p = Path(plano["trabalho"]) / "plano.json"
        p.write_text(json.dumps(plano, ensure_ascii=False, indent=1), encoding="utf-8")
        planos.append(str(p))
        print(n, TITULOS[n], "->", p)
    (work / "planos.txt").write_text("\n".join(planos), encoding="utf-8")


if __name__ == "__main__":
    main()
