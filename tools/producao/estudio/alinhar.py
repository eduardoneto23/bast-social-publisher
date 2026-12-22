"""De-para entre o roteiro e a transcrição da gravação.

uso: alinhar.py <roteiro.txt> <transcricao.json> <saida_sem_extensao>
Roteiro: blocos separados por linha em branco; a 1ª linha do bloco é o nome (INTRO, DICA 01...), o resto é a fala.
Para cada frase: todas as tentativas encontradas (com tempo e nota), a escolhida e as diferenças palavra a palavra.
Gera <saida>.json (para o montador) e <saida>.txt (relatório).
"""
import difflib, json, re, sys, unicodedata

INGLES = {"snorkel", "scooter", "bros", "premium", "nitro", "npc", "npcs", "snapmatic", "brief", "touchpad", "options",
          "upgrade", "jet", "ski", "respawn", "stamina", "gta", "vi", "r1", "l2", "r3", "customizar", "game", "ok"}
NUM = {"1": "um", "2": "dois", "3": "tres", "4": "quatro", "5": "cinco", "6": "seis", "7": "sete", "8": "oito",
       "9": "nove", "10": "dez", "11": "onze", "12": "doze", "13": "treze", "14": "quatorze", "15": "quinze",
       "16": "dezesseis", "17": "dezessete", "18": "dezoito", "19": "dezenove", "20": "vinte", "6": "seis"}
EQUIV = [{"pra", "para"}, {"ta", "esta"}, {"to", "estou"}, {"pro", "para", "o"}, {"vi", "6", "seis"}, {"num", "em"},
         {"tamo", "estamos"}, {"aperta", "aperte"}, {"segura", "segure"}, {"usa", "use"}, {"mira", "mire"},
         {"trava", "trave"}, {"abre", "abra"}, {"coloca", "coloque"}, {"marca", "marque"}, {"entra", "entre"}]


def norm(w):
    w = unicodedata.normalize("NFKD", w.lower())
    w = "".join(c for c in w if c.isalnum())
    return NUM.get(w, w)


def tokens(txt):
    return [t for t in (norm(x) for x in re.split(r"[\s\-–—/]+", txt)) if t]


def equivalentes(a, b):
    return a == b or any(a in e and b in e for e in EQUIV) or (a in INGLES and b in INGLES)


def ler_roteiro(path):
    blocos = []
    for bloco in re.split(r"\n\s*\n", open(path, encoding="utf-8").read().strip()):
        linhas = bloco.strip().splitlines()
        nome, fala = linhas[0].strip(), " ".join(linhas[1:]).strip()
        frases = [f.strip() for f in re.split(r"(?<=[.!?…])\s+", fala) if f.strip()]
        blocos.append((nome, frases))
    return blocos


def nota(ref, cand):
    sm = difflib.SequenceMatcher(None, ref, cand, autojunk=False)
    return sm.ratio()


def inicios_secoes(blocos, palavras, toks):
    """Início de cada seção na gravação (gravada em ordem): a 1ª ocorrência boa de uma frase longa dela,
    sempre depois do início da seção anterior."""
    vezes = []
    for nome, frases in blocos:
        ts = []
        for fr in frases:
            ref = tokens(fr); n = len(ref)
            if n < 6:
                continue
            for i, t in enumerate(toks):
                if t != ref[0] and t != ref[1]:
                    continue
                if nota(ref, toks[i:i + n + 2]) >= 0.75:
                    ts.append(palavras[i][0])
        vezes.append(sorted(ts))
    ini, ant = [], -1.0
    for ts in vezes:
        cand = [t for t in ts if t > ant]
        ant = cand[0] if cand else ant + 1
        ini.append(ant)
    return ini


USAR = re.compile(r"\b(utiliz\w*|usa|usar|use) essa\b|\bessa ficou\b|\bessa (sim|foi)\b")
DESCARTAR = re.compile(r"\bcomec\w* (novamente|de novo)\b|\bvou refazer\b|\berrei\b|\brefazer\b|\bde novo\b")


def qualidade(t, ordem, palavras, toks, limpa):
    """NOTA DA TENTATIVA (escolha da melhor entre todas, não a primeira nem só a última):
    + frase completa/igual em sentido (nota do de-para) e pronúncia clara (confiança do Whisper);
    − tropeço ("pra pra"), hesitação longa no meio, palavra esticada (retomada escondida), frase interrompida ("...");
    comandos falados logo depois: "utilizar essa / usa essa" = escolha sua (+); "vou começar novamente / refazer /
    errei" = descartar (−). Empate: a mais recente (a correção costuma vir depois)."""
    s, i, j = t
    w = palavras[i:j]
    q = s * 100
    if not limpa(t):
        q -= 25
    q -= 8 * sum(1 for a, b in zip(w, w[1:]) if b[0] - a[1] > 0.7)
    q -= 15 * sum(1 for x in w if x[1] - x[0] > 1.0)
    probs = [x[3] for x in w if len(x) > 3]
    if probs:
        q -= max(0.0, 0.75 - sum(probs) / len(probs)) * 40
    if w and w[-1][2].rstrip().endswith(("...", "…")):
        q -= 20
    fim = w[-1][1] if w else 0
    seguinte = " ".join(norm(x[2]) for x in palavras[j:j + 10] if x[0] - fim < 6)
    if USAR.search(seguinte):
        q += 30
    if DESCARTAR.search(" ".join(seguinte.split()[:6])):
        q -= 30
    ini = w[0][0] if w else 0
    antes = " ".join(norm(x[2]) for x in palavras[max(0, i - 12):i] if ini - x[1] < 8)
    if DESCARTAR.search(antes) and not (w and w[-1][2].rstrip().endswith(("...", "…"))):
        q += 15                       # é a tentativa refeita logo depois de "vou fazer de novo": a que vale
    return q + 2.0 * ordem            # entre tentativas boas parecidas, a mais recente (a correção vem depois)


def alinhar(blocos, palavras):
    toks_all = [norm(w[2]) for w in palavras]
    ini = inicios_secoes(blocos, palavras, toks_all)
    resultado = []
    for k_sec, (nome, frases) in enumerate(blocos):
        lo = ini[k_sec] - 15
        hi = ini[k_sec + 1] - 0.5 if k_sec + 1 < len(ini) else 1e9
        lo_longa = max(ini[k_sec - 1] + 1, ini[k_sec] - 120) if k_sec > 0 else -1
        toks_curta = [t if lo <= palavras[i][0] <= hi else "#FORA#" for i, t in enumerate(toks_all)]
        toks_longa = [t if lo_longa <= palavras[i][0] <= hi else "#FORA#" for i, t in enumerate(toks_all)]
        sec = {"secao": nome, "frases": []}
        fim_ant = -1.0  # fim da frase anterior escolhida nesta seção
        for idx_fr, fr in enumerate(frases):
            ref = tokens(fr)
            prox_ref = tokens(frases[idx_fr + 1])[:2] if idx_fr + 1 < len(frases) else []
            toks = toks_longa if len(ref) >= 6 else toks_curta  # frase longa é única: pode estar antes do início
            n = len(ref)
            if n == 0:
                continue
            cands = []
            ancoras = set(ref[:3])
            for i, t in enumerate(toks):
                if t not in ancoras and not any(difflib.SequenceMatcher(None, t, a).ratio() > 0.8 for a in ancoras):
                    continue
                for L in {max(2, int(n * 0.7)), n, n + 2, n + 4, int(n * 1.3) + 2}:
                    j = min(len(toks), i + L)
                    s = nota(ref, toks[i:j])
                    if s >= 0.5:
                        cands.append((s, i, j))
            # tentativas = melhores janelas sem sobreposição
            cands.sort(key=lambda c: -c[0])
            usados, tent = [], []
            for s, i, j in cands:
                if any(not (j <= a or i >= b) for a, b in usados):
                    continue
                usados.append((i, j)); tent.append((s, i, j))
            tent.sort(key=lambda c: c[1])
            if not tent:
                sec["frases"].append({"roteiro": fr, "tentativas": [], "escolhida": None, "diferencas": ["NÃO ENCONTRADA na gravação"]})
                continue
            # escolha: a última tentativa boa e limpa (sem tropeço "pra pra"/"pura pula"), sempre depois da frase
            # anterior da mesma seção, para a fala não sair fora de ordem nem pegar uma tentativa antiga
            def limpa(t):
                w = toks[t[1]:t[2]]
                dobra = lambda x, y: x == y and not any(ref[q] == ref[q + 1] == x for q in range(len(ref) - 1))
                quase = lambda x, y: (x != y and len(x) >= 3 and len(y) >= 3 and x not in ref
                                      and difflib.SequenceMatcher(None, x, y).ratio() >= 0.75)
                return not any(dobra(w[k], w[k + 1]) or quase(w[k], w[k + 1]) for k in range(len(w) - 1))
            depois = [t for t in tent if palavras[t[1]][0] >= fim_ant - 0.05] or tent
            esc = max(enumerate(depois), key=lambda kt: qualidade(kt[1], kt[0], palavras, toks, limpa))[1]
            s, i, j = esc
            # aparar a janela para começar/terminar nas palavras que casam
            sm = difflib.SequenceMatcher(None, ref, toks[i:j], autojunk=False)
            blocos_m = [b for b in sm.get_matching_blocks() if b.size]
            if blocos_m:
                i2 = i + blocos_m[0].b
                j2 = i + blocos_m[-1].b + blocos_m[-1].size
                # estende nas pontas para palavras do roteiro transcritas com outra flexão ("aperte" x "aperta")
                parecida = lambda x, y: equivalentes(x, y) or difflib.SequenceMatcher(None, x, y).ratio() >= 0.6
                ra, rb = blocos_m[0].a, blocos_m[-1].a + blocos_m[-1].size
                while ra > 0 and i2 > 0 and toks_all[i2 - 1] != "#FORA#":
                    if parecida(ref[ra - 1], toks_all[i2 - 1]):
                        ra -= 1; i2 -= 1
                    elif (i2 > 1 and toks_all[i2 - 2] != "#FORA#" and len(toks_all[i2 - 1]) <= 2
                          and parecida(ref[ra - 1], toks_all[i2 - 2])):  # "Coloque O seu" x roteiro "Coloca seu"
                        ra -= 1; i2 -= 2
                    elif difflib.SequenceMatcher(None, "".join(ref[:ra]), toks_all[i2 - 1]).ratio() >= 0.6:
                        ra = 0; i2 -= 1  # "A pé" transcrito como uma palavra só ("Aperta")
                    else:
                        break
                k = rb
                while k < len(ref) and j2 < len(toks_all):
                    if parecida(ref[k], toks_all[j2]):
                        k += 1; j2 += 1
                    elif k + 1 < len(ref) and j2 + 1 < len(toks_all) and parecida(ref[k + 1], toks_all[j2 + 1]):
                        k += 2; j2 += 2
                    else:
                        break
                i, j = i2, max(j2, i2 + 1)
            # IMPROVISO DA MESMA TOMADA: palavras coladas na fala escolhida (sem pausa) fazem parte dela, mesmo fora
            # do roteiro ("Você não precisa...", "...olha só essa dica", "reparar seu veículo"); nunca comando falado
            comando = lambda k: bool(USAR.search(" ".join(norm(x[2]) for x in palavras[k:k + 3])) or
                                     DESCARTAR.search(" ".join(norm(x[2]) for x in palavras[k:k + 3])))
            ext = 0
            comeca_prox = lambda k: bool(prox_ref) and all(
                k + q < len(palavras) and equivalentes(norm(palavras[k + q][2]), r) for q, r in enumerate(prox_ref))
            while (j < len(palavras) and ext < 10 and palavras[j][0] - palavras[j - 1][1] < 0.25 and not comando(j)
                   and not comeca_prox(j)
                   and not palavras[j - 1][2].rstrip().endswith(("?", "!", "...", "…"))):
                j += 1; ext += 1
            ext = 0
            while (i > 0 and ext < 2 and palavras[i][0] - palavras[i - 1][1] < 0.25 and palavras[i - 1][0] > fim_ant
                   and not comando(i - 1) and not palavras[i - 1][2].rstrip().endswith((".", "?", "!", "…"))):
                i -= 1; ext += 1
            dif = []
            sm = difflib.SequenceMatcher(None, ref, toks[i:j], autojunk=False)
            orig = [w[2] for w in palavras[i:j]]
            rref = re.split(r"[\s\-–—/]+", fr)
            for op, a0, a1, b0, b1 in sm.get_opcodes():
                if op == "equal":
                    continue
                r_ = ref[a0:a1]; c_ = toks[i + b0:i + b1]
                if op == "replace" and len(r_) == len(c_) and all(equivalentes(x, y) for x, y in zip(r_, c_)):
                    continue
                if all(x in INGLES for x in r_ + c_) and r_ and c_:
                    continue  # pronúncia/transcrição de termo em inglês: não é erro
                tipo = {"replace": "trocou", "delete": "faltou", "insert": "sobrou"}[op]
                adapt = op == "replace" and difflib.SequenceMatcher(None, " ".join(r_), " ".join(c_)).ratio() > 0.6
                dif.append({"tipo": "adaptação" if adapt else tipo, "roteiro": " ".join(r_), "falado": " ".join(orig[b0:b1]),
                            "t": palavras[min(i + b0, len(palavras) - 1)][0]})
            sec["frases"].append({
                "roteiro": fr,
                "tentativas": [{"ini": palavras[a][0], "fim": palavras[b - 1][1], "nota": round(sc, 2),
                                "texto": " ".join(w[2] for w in palavras[a:b])} for sc, a, b in tent],
                "escolhida": {"ini": palavras[i][0], "fim": palavras[j - 1][1], "nota": round(s, 2),
                              "texto": " ".join(w[2] for w in palavras[i:j])},
                "diferencas": dif})
            fim_ant = palavras[j - 1][1]
        # CONTINUIDADE: se a frase vizinha veio de outra tomada e esta frase tem uma tentativa boa NA MESMA TOMADA da
        # vizinha (colada nela), usa essa — mesma entonação e ritmo, sem emenda de tomadas diferentes
        fs = [f for f in sec["frases"] if f.get("escolhida")]
        for _ in range(2):
            for k in range(len(fs)):
                e = fs[k]["escolhida"]
                viz = [("prox", fs[k + 1]["escolhida"] if k + 1 < len(fs) else None),
                       ("ant", fs[k - 1]["escolhida"] if k > 0 else None)]
                gaps = [(d["ini"] - e["fim"] if lado == "prox" else e["ini"] - d["fim"]) for lado, d in viz if d]
                if any(-0.1 <= g < 1.2 for g in gaps):
                    continue  # já está colada numa vizinha (mesma tomada): fica
                ref0 = tokens(fs[k]["roteiro"])[:1]
                for lado, d in viz:
                    if d is None:
                        continue
                    for t in reversed(fs[k]["tentativas"]):
                        g = d["ini"] - t["fim"] if lado == "prox" else t["ini"] - d["fim"]
                        if not (-0.6 <= g < 1.2 and t["nota"] >= e["nota"] - 0.15
                                and not t["texto"].rstrip().endswith(("...", "…"))):
                            continue
                        # apara sobra de outra tentativa no começo da janela ("o save. E o mais curioso...")
                        ws = [w for w in palavras if t["ini"] - 0.01 <= w[0] <= t["fim"]]
                        k0 = next((q for q, w in enumerate(ws) if ref0 and equivalentes(norm(w[2]), ref0[0])), 0)
                        ws = ws[k0:]
                        if not ws:
                            continue
                        fs[k]["escolhida"] = {"ini": ws[0][0], "fim": t["fim"], "nota": t["nota"],
                                              "texto": " ".join(w[2] for w in ws), "continuidade": True}
                        break
                    if fs[k]["escolhida"] is not e:
                        break
        # frases vizinhas da mesma tomada que se tocam: a anterior termina onde a próxima começa (nunca áudio duplicado)
        fs = [f for f in sec["frases"] if f.get("escolhida")]
        for f, g in zip(fs, fs[1:]):
            e, d = f["escolhida"], g["escolhida"]
            if e["ini"] < d["ini"] < e["fim"]:
                e["fim"] = d["ini"]
        resultado.append(sec)
    return resultado


def relatorio(res):
    L = []
    tot_f = sum(len(s["frases"]) for s in res)
    erros = [(s["secao"], f, d) for s in res for f in s["frases"] for d in f["diferencas"]
             if isinstance(d, dict) and d["tipo"] in ("trocou", "faltou", "sobrou")]
    adapt = [(s["secao"], f, d) for s in res for f in s["frases"] for d in f["diferencas"] if isinstance(d, dict) and d["tipo"] == "adaptação"]
    nao = [(s["secao"], f) for s in res for f in s["frases"] if not f["tentativas"]]
    L.append(f"Frases do roteiro: {tot_f}  ·  não encontradas: {len(nao)}  ·  diferenças: {len(erros)}  ·  adaptações: {len(adapt)}\n")
    fmt = lambda t: f"{int(t // 60):02d}:{t % 60:05.2f}"
    for s in res:
        L.append(f"\n===== {s['secao']} =====")
        for f in s["frases"]:
            L.append(f"\n• {f['roteiro']}")
            if not f["tentativas"]:
                L.append("   !! NÃO ENCONTRADA NA GRAVAÇÃO"); continue
            e = f["escolhida"]
            L.append(f"   tentativas: {len(f['tentativas'])}  ·  usada: {fmt(e['ini'])}–{fmt(e['fim'])} (nota {e['nota']})")
            L.append(f"   falado: {e['texto']}")
            for d in f["diferencas"]:
                if isinstance(d, str):
                    L.append(f"   !! {d}")
                else:
                    L.append(f"   - {d['tipo'].upper()} em {fmt(d['t'])}: roteiro \"{d['roteiro']}\" → falado \"{d['falado']}\"")
    return "\n".join(L)


if __name__ == "__main__":
    blocos = ler_roteiro(sys.argv[1])
    segs = json.load(open(sys.argv[2], encoding="utf-8"))
    palavras = [w for s in segs for w in s["words"]]
    res = alinhar(blocos, palavras)
    json.dump(res, open(sys.argv[3] + ".json", "w", encoding="utf-8"), ensure_ascii=False, indent=1)
    open(sys.argv[3] + ".txt", "w", encoding="utf-8").write(relatorio(res))
    print(relatorio(res).splitlines()[0])
