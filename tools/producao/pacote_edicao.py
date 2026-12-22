"""Pacote de edição econômico (local, determinístico, sem IA): o que o Claude lê para decidir a edição sem abrir todas
as folhas da gravação, e o completador que transforma as decisões curtas dele no plano_edicao.json completo.

Uso:
  python pacote_edicao.py pacote   <pasta_analise> [--n 12]
      -> pacote/pacote.md (texto compacto: panorama cronológico + candidatos), pacote/panorama.jpg (quadros espalhados
         pela live), pacote/candidatos-N.jpg (antes/durante/depois de cada candidato), pacote/pacote.json e
         pacote/transcricao_ids.json (segmentos S0001.. e palavras W000001.. com IDs estáveis).
  python pacote_edicao.py contexto <pasta_analise> (--id K03 | --de 1200 --ate 1260 | --seg S0100-S0110) [--passo 1]
      -> mais contexto sob demanda: folha do intervalo (pacote/contexto-<de>-<ate>.jpg) e a fala com IDs no stdout.
  python pacote_edicao.py completar <pasta_analise> [--decisoes decisoes_edicao.json] [--saida plano_edicao.json]
      -> resolve as referências (IDs de segmento/palavra/candidato ou [ini, fim]), completa tempos, falas literais e
         início/fim dos verticais, valida o plano inteiro e grava. Erros: JSON {"erros": [{"campo", "motivo"}]} e
         código 2 (nada é gravado), para o Claude mandar só a correção do campo.

Referências aceitas em decisoes_edicao.json, em qualquer lugar onde o plano pede [ini, fim]:
  [ini, fim] em segundos | "S0123" (segmento inteiro) | "S0123-S0130" | "W001200-W001260" (palavras) | "K03" (candidato)
  | ["W001200", "W001260"] (do início da 1ª ao fim da 2ª) | qualquer uma com folga: "S0123+1.5" ou "S0123-S0125+0.5/2".
  ("+a/b": a segundos antes e b depois; "+a": a dos dois lados.)
"""
import argparse
import hashlib
import json
import math
import os
import re
import sys

VERSAO = 1
FOLGA_PADRAO = 0.15  # respiro nas bordas de um segmento de fala, para não cortar sílaba


def carregar(path, padrao=None):
    if not os.path.exists(path):
        return padrao
    with open(path, encoding="utf-8-sig") as f:
        return json.load(f)


def gravar(path, dados):
    tmp = path + ".part"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(dados, f, ensure_ascii=False, indent=1)
    os.replace(tmp, path)


def hash_arquivos(*paths):
    h = hashlib.sha1()
    for p in paths:
        if os.path.exists(p):
            with open(p, "rb") as f:
                h.update(hashlib.sha1(f.read()).digest())
    return h.hexdigest()[:12]


def relogio(s):
    s = max(0, int(round(s)))
    return f"{s // 3600}:{s % 3600 // 60:02d}:{s % 60:02d}" if s >= 3600 else f"{s // 60}:{s % 60:02d}"


# ------------------------------------------------------------------ transcrição com IDs estáveis
def transcricao_ids(pasta):
    """Segmentos S0001.. e palavras W000001.., na ordem de transcricao.json (a mesma transcrição gera os mesmos IDs)."""
    trans = carregar(os.path.join(pasta, "transcricao.json"), {"segments": []})
    segs, palavras = [], []
    for i, s in enumerate(trans.get("segments", []), 1):
        sid = f"S{i:04d}"
        ws = []
        for w in s.get("words", []):
            wid = f"W{len(palavras) + 1:06d}"
            item = {"id": wid, "s": sid, "start": round(w["start"], 2), "end": round(w["end"], 2), "w": w["word"].strip(),
                    "p": round(w.get("p", w.get("probability", 1.0)), 2)}
            palavras.append(item)
            ws.append(wid)
        segs.append({"id": sid, "start": round(s["start"], 2), "end": round(s["end"], 2), "text": s.get("text", "").strip(),
                     "w": [ws[0], ws[-1]] if ws else None})
    return {"versao": VERSAO, "fonte": hash_arquivos(os.path.join(pasta, "transcricao.json")), "segmentos": segs, "palavras": palavras}


def fala_entre(palavras, a, b, max_chars=260):
    txt = " ".join(p["w"] for p in palavras if a <= p["start"] < b)
    return txt[:max_chars] + ("…" if len(txt) > max_chars else "")


def segs_entre(segmentos, a, b):
    ids = [s["id"] for s in segmentos if s["end"] > a and s["start"] < b]
    return f"{ids[0]}-{ids[-1]}" if len(ids) > 1 else (ids[0] if ids else "-")


# ------------------------------------------------------------------ seleção diversificada de candidatos
def resumir_porque(texto):
    """"jogo +17 dB de repente; jogo +33 dB...; voz +55 dB..." -> "jogo +33 dB, voz +55 dB, risada" (o máximo de cada sinal)."""
    maior, outros = {}, []
    for parte in texto.split(";"):
        parte = parte.strip()
        m = re.match(r"(jogo|voz) \+(\d+) dB", parte)
        if m:
            maior[m.group(1)] = max(maior.get(m.group(1), 0), int(m.group(2)))
        elif parte:
            outros.append(re.sub(r" \(.*?\)", "", parte))
    itens = [f"{k} +{v} dB" for k, v in maior.items()] + sorted(set(outros))
    return ", ".join(itens)[:120]

def selecionar(tl, trans, sinais, n, reservas=36):
    """Até n candidatos espalhados pela live e de tipos diferentes: acontecimento (áudio/cena), diálogo, silêncio
    (suspense sem fala) e mudança de missão (tela preta, rajada de cenas depois de calmaria, palavra-chave)."""
    dur = tl["duracao_s"]
    blocos = tl.get("blocos", [])
    pool = []
    for c in tl.get("candidatos_todos") or tl.get("candidatos", []):
        pool.append({"t": c["t"], "ate": c["ate"], "tipo": "acontecimento", "nota": c["nota_tecnica"],
                     "razao": resumir_porque(c["porque"]), "sinais": c.get("sinais", [])})
    # Diálogo: blocos com mais fala (conversa, explicação) — o horizontal precisa do arco, não só dos picos.
    for b in blocos:
        if b["fala_s"] >= 12:
            pool.append({"t": b["ini"] + 5, "ate": b["fim"] - 5, "tipo": "dialogo", "nota": int(min(70, 25 + b["fala_s"] * 1.5)),
                         "razao": f"{b['fala_s']:.0f} s de fala no bloco", "sinais": b.get("sinais", [])})
    # Reação na fala: o criador comenta um acontecimento ("olha isso", "que isso", "bug", risada) — pega brigas, NPCs
    # absurdos e bugs que não fazem barulho no jogo.
    reac = re.compile(r"\b(?:olha (?:isso|esse|essa|só|aqui)|que isso|bug|caraca|caramba|meu deus|nossa|eita|kkk+|me xingou|olha o|mano do c[eé]u|n[aã]o acredito)\b", re.I)
    for b in blocos:
        k = len(reac.findall(b.get("fala", "")))
        risada = "risada" in b.get("sinais", [])
        if k >= 2 or (k >= 1 and risada):
            pool.append({"t": b["ini"] + 3, "ate": b["fim"] - 3, "tipo": "reacao_fala", "nota": int(min(80, 30 + 10 * k + (15 if risada else 0))),
                         "razao": f"{k} reação(ões) na fala" + (" + risada" if risada else ""), "sinais": b.get("sinais", [])})
    # Silêncio com jogo ativo: suspense/exploração que os sinais de voz não pegam.
    if blocos:
        jogo_med = sorted(b["jogo_db"] for b in blocos)[len(blocos) // 2]
        for b in blocos:
            if b["fala_s"] < 2 and b["jogo_db"] >= jogo_med and b["trocas_cena"] <= 2:
                pool.append({"t": b["ini"] + 5, "ate": b["fim"] - 5, "tipo": "silencio", "nota": 30,
                             "razao": f"sem fala, jogo em {b['jogo_db']:.0f} dB (suspense/exploração?)", "sinais": b.get("sinais", [])})
    # Mudança de missão: fim de tela preta, palavras-chave na fala, rajada de cenas depois de bloco calmo.
    for p in sinais.get("black", []) if isinstance(sinais, dict) else []:
        t = p.get("end", p.get("fim")) if isinstance(p, dict) else (p[1] if isinstance(p, list) else None)
        if t is not None and 0 < t < dur - 5:
            pool.append({"t": t, "ate": min(dur, t + 20), "tipo": "missao", "nota": 45, "razao": "depois de tela preta (troca de cena/missão)", "sinais": ["tela_preta"]})
    chave = re.compile(r"\b(miss[aã]o|objetivo|cap[ií]tulo|pr[oó]xima|chegamos|come[cç]ou|terminou|finalmente|vamos l[aá])\b", re.I)
    for s in trans["segmentos"]:
        if chave.search(s["text"]):
            pool.append({"t": s["start"], "ate": min(dur, s["end"] + 15), "tipo": "missao", "nota": 40,
                         "razao": f"fala: \"{s['text'][:60]}\"", "sinais": ["fala_chave"]})
    for a, b in zip(blocos, blocos[1:]):
        if a["trocas_cena"] <= 1 and b["trocas_cena"] >= 6:
            pool.append({"t": b["ini"], "ate": b["fim"], "tipo": "missao", "nota": 35, "razao": "rajada de cenas depois de calmaria", "sinais": ["acao_visual"]})

    # Escolha gulosa: maior nota primeiro, sem dois candidatos a menos de 45 s, no máximo ceil(n/6)+1 por sexto da live,
    # e pelo menos um de cada tipo que exista.
    cota = math.ceil(n / 6) + 1
    faixa = lambda t: min(5, int(6 * t / max(dur, 1)))
    escolhidos, por_faixa = [], [0] * 6

    def cabe(c):
        return all(abs(c["t"] - e["t"]) >= 45 for e in escolhidos) and por_faixa[faixa(c["t"])] < cota

    def aceitar(c):
        escolhidos.append(c)
        por_faixa[faixa(c["t"])] += 1

    pool.sort(key=lambda c: -c["nota"])
    for tipo in ("reacao_fala", "dialogo", "silencio", "missao"):
        for c in pool:
            if c["tipo"] == tipo and cabe(c):
                aceitar(c)
                break
    for c in pool:
        if len(escolhidos) >= n:
            break
        if c not in escolhidos and cabe(c):
            aceitar(c)
    if len(escolhidos) < n:  # live curta: relaxa o espaçamento
        for c in pool:
            if len(escolhidos) >= n:
                break
            if c not in escolhidos and all(abs(c["t"] - e["t"]) >= 15 for e in escolhidos):
                aceitar(c)
    escolhidos.sort(key=lambda c: c["t"])
    for i, c in enumerate(escolhidos, 1):
        c["id"] = f"K{i:02d}"
        c["t"], c["ate"] = round(c["t"], 1), round(max(c["ate"], c["t"] + 2), 1)
    # Reserva (só texto, sem imagem): os próximos melhores, espaçados, para pedir contexto por ID se a seleção não bastar.
    # Revezamento entre os tipos (o melhor que sobrou de cada um, em turnos): numa live longa os picos de áudio não
    # tomam a reserva toda e as reações na fala, diálogos e silêncios continuam alcançáveis.
    reserva = []
    filas = {}
    for c in pool:
        filas.setdefault(c["tipo"], []).append(c)
    while len(reserva) < reservas and any(filas.values()):
        for tipo in list(filas):
            fila = filas[tipo]
            while fila:
                c = fila.pop(0)
                if c not in escolhidos and all(abs(c["t"] - e["t"]) >= 30 for e in escolhidos + reserva):
                    reserva.append(dict(c))
                    break
            if len(reserva) >= reservas:
                break
    reserva.sort(key=lambda c: c["t"])
    for i, c in enumerate(reserva, len(escolhidos) + 1):
        c["id"] = f"K{i:02d}"
        c["t"], c["ate"] = round(c["t"], 1), round(max(c["ate"], c["t"] + 2), 1)
        c["reserva"] = True
    return escolhidos, reserva


# ------------------------------------------------------------------ folhas (OpenCV, quadros já extraídos 1/s)
def quadro(pasta, t):
    import cv2
    n = max(1, int(t) + 1)
    path = os.path.join(pasta, "frames", f"f{n:04d}.jpg")
    while not os.path.exists(path) and n > 1:
        n -= 1
        path = os.path.join(pasta, "frames", f"f{n:04d}.jpg")
    return cv2.imread(path) if os.path.exists(path) else None


def rotulo(img, texto, escala=0.6):
    import cv2
    (w, h), _ = cv2.getTextSize(texto, cv2.FONT_HERSHEY_SIMPLEX, escala, 2)
    cv2.rectangle(img, (0, 0), (w + 8, h + 10), (0, 0, 0), -1)
    cv2.putText(img, texto, (4, h + 4), cv2.FONT_HERSHEY_SIMPLEX, escala, (0, 255, 255), 2, cv2.LINE_AA)
    return img


def folha(pasta, tempos, rotulos, saida, cols, w=320, h=180):
    import cv2
    import numpy as np
    linhas = math.ceil(len(tempos) / cols)
    img = np.full((linhas * h, cols * w, 3), 20, np.uint8)
    for k, (t, r) in enumerate(zip(tempos, rotulos)):
        q = quadro(pasta, t)
        if q is None:
            continue
        q = rotulo(cv2.resize(q, (w, h), interpolation=cv2.INTER_AREA), r, 0.5 if w <= 240 else 0.6)
        y, x = (k // cols) * h, (k % cols) * w
        img[y:y + h, x:x + w] = q
    cv2.imwrite(saida, img, [cv2.IMWRITE_JPEG_QUALITY, 80])
    return saida


# ------------------------------------------------------------------ pacote
def cmd_pacote(a):
    pasta = a.pasta
    out = os.path.join(pasta, "pacote")
    os.makedirs(out, exist_ok=True)
    tl_path = os.path.join(pasta, "linha_do_tempo.json")
    if not os.path.exists(tl_path):
        import subprocess
        subprocess.run([sys.executable, os.path.join(os.path.dirname(os.path.abspath(__file__)), "linha_do_tempo.py"), pasta, tl_path], check=True)
    tl = carregar(tl_path)
    tl["candidatos_todos"] = carregar(os.path.join(pasta, "linha_do_tempo_candidatos.json"))
    trans = transcricao_ids(pasta)
    gravar(os.path.join(out, "transcricao_ids.json"), trans)
    sinais = carregar(os.path.join(pasta, "sinais.json"), {})
    analise = carregar(os.path.join(pasta, "analise.json"), {})
    dur = tl["duracao_s"]
    cands, reserva = selecionar(tl, trans, sinais, a.n, a.reserva or max(36, int(dur / 150)))
    pal, segs = trans["palavras"], trans["segmentos"]

    # Panorama: 48 quadros espalhados pela live (início de cada fatia), uma imagem só.
    k = 48 if dur >= 480 else max(6, int(dur // 10))
    tempos = [dur * (i + 0.5) / k for i in range(k)]
    folha(pasta, tempos, [relogio(t) for t in tempos], os.path.join(out, "panorama.jpg"), cols=8, w=240, h=135)

    # Candidatos: antes (-8 s), durante, depois (+6 s do fim), 6 por folha.
    folhas = []
    for g in range(0, len(cands), 6):
        grupo = cands[g:g + 6]
        ts, rs = [], []
        for c in grupo:
            for t, r in ((max(0, c["t"] - 8), "antes"), (c["t"], "durante"), (min(dur - 1, c["ate"] + 6), "depois")):
                ts.append(t)
                rs.append(f"{c['id']} {r} {relogio(t)}")
        nome = f"candidatos-{g // 6 + 1}.jpg"
        folha(pasta, ts, rs, os.path.join(out, nome), cols=3)
        folhas.append(nome)

    # Capítulos do panorama em texto: até 40 linhas, cada uma com a fala resumida e os sinais.
    passo = max(30.0, math.ceil(dur / 40 / 30) * 30)
    capitulos = []
    blocos = tl.get("blocos", [])
    t = 0.0
    while t < dur:
        b = [x for x in blocos if t <= x["ini"] < t + passo]
        sin = sorted({s for x in b for s in x.get("sinais", [])})
        fala = fala_entre(pal, t, t + passo, 160)
        capitulos.append({"de": round(t), "ate": round(min(dur, t + passo)), "segs": segs_entre(segs, t, t + passo),
                          "fala_s": round(sum(x["fala_s"] for x in b)), "cenas": sum(x["trocas_cena"] for x in b), "sinais": sin, "fala": fala})
        t += passo

    L = [f"# Pacote de edição v{VERSAO} · {relogio(dur)} ({dur:.0f} s) · transcrição {trans['fonte']}",
         f"webcam {analise.get('webcam')} · alertas: " + (" ".join(analise.get("alertas", [])) or "nenhum"),
         "Imagens: panorama.jpg (48 quadros em ordem, tempo em amarelo) e " + ", ".join(folhas) + " (antes/durante/depois de cada candidato).",
         "Mais contexto: `python pacote_edicao.py contexto <pasta> --id K03 | --de <s> --ate <s> | --seg S0100-S0110`.",
         "", f"## Panorama ({passo:.0f} s por linha): tempo | segmentos | fala s | trocas de cena | sinais | fala"]
    for c in capitulos:
        L.append(f"{relogio(c['de'])}-{relogio(c['ate'])} | {c['segs']} | {c['fala_s']} | {c['cenas']} | {','.join(c['sinais']) or '-'} | {c['fala'] or '(sem fala)'}")
    L += ["", f"## Candidatos iniciais ({len(cands)}; a nota só diz onde olhar)"]
    for c in cands:
        L.append(f"{c['id']} [{c['t']}, {c['ate']}] {relogio(c['t'])} {c['tipo']} nota {c['nota']} | {c['razao']} | segs {segs_entre(segs, c['t'] - 15, c['ate'] + 8)} | "
                 f"fala: \"{fala_entre(pal, c['t'] - 15, c['ate'] + 8, 220)}\"")
    if reserva:
        L += ["", f"## Reserva ({len(reserva)}, sem imagem: peça `contexto --id` do que interessar)"]
        L += [f"{c['id']} {relogio(c['t'])} [{c['t']}, {c['ate']}] {c['tipo']} {c['nota']} | {c['razao'][:70]}" for c in reserva]
    gravar(os.path.join(out, "pacote.json"), {"versao": VERSAO, "duracao_s": dur, "transcricao": trans["fonte"],
                                               "entrada": hash_arquivos(tl_path, os.path.join(pasta, "transcricao.json")),
                                               "candidatos": cands + reserva, "capitulos": capitulos, "folhas": ["panorama.jpg"] + folhas})
    with open(os.path.join(out, "pacote.md"), "w", encoding="utf-8") as f:
        f.write("\n".join(L) + "\n")
    print(f"pacote: {len(capitulos)} linhas de panorama, {len(cands)} candidatos, {1 + len(folhas)} imagens")


def cmd_contexto(a):
    pasta = a.pasta
    out = os.path.join(pasta, "pacote")
    os.makedirs(out, exist_ok=True)
    trans = carregar(os.path.join(out, "transcricao_ids.json")) or transcricao_ids(pasta)
    pac = carregar(os.path.join(out, "pacote.json"), {"candidatos": []})
    idx = Indice(trans, pac)
    if a.id:
        de, ate = idx.resolver(a.id, "id")
        de, ate = de - 10, ate + 8
    elif a.seg:
        de, ate = idx.resolver(a.seg, "seg")
    else:
        de, ate = a.de, a.ate
    if de is None or ate is None or ate <= de:
        sys.exit("informe --id, --seg ou --de/--ate")
    de = max(0.0, de)
    passo = a.passo or max(1.0, math.ceil((ate - de) / 30))
    tempos = [de + i * passo for i in range(int((ate - de) / passo) + 1)][:36]
    nome = os.path.join(out, f"contexto-{int(de)}-{int(ate)}.jpg")
    folha(pasta, tempos, [relogio(t) for t in tempos], nome, cols=6)
    print(f"folha: {nome}")
    for s in trans["segmentos"]:
        if s["end"] > de and s["start"] < ate:
            print(f"{s['id']} [{s['start']}, {s['end']}] {s['w'][0] if s['w'] else ''}..{s['w'][1] if s['w'] else ''}: {s['text']}")


# ------------------------------------------------------------------ completar o plano
class ErroCampo(Exception):
    pass


class Indice:
    def __init__(self, trans, pac):
        self.seg = {s["id"]: s for s in trans["segmentos"]}
        self.pal = {p["id"]: p for p in trans["palavras"]}
        self.cand = {c["id"]: c for c in pac.get("candidatos", [])}
        self.palavras = trans["palavras"]

    def ponto(self, ref, lado):
        """Tempo de um ID: início (lado 0) ou fim (lado 1)."""
        if ref in self.seg:
            return self.seg[ref]["start"] - FOLGA_PADRAO if lado == 0 else self.seg[ref]["end"] + FOLGA_PADRAO
        if ref in self.pal:
            return self.pal[ref]["start"] if lado == 0 else self.pal[ref]["end"]
        if ref in self.cand:
            return self.cand[ref]["t"] if lado == 0 else self.cand[ref]["ate"]
        raise ErroCampo(f"ID desconhecido: {ref}")

    def resolver(self, ref, campo):
        if isinstance(ref, list) and len(ref) == 2 and all(isinstance(x, (int, float)) and not isinstance(x, bool) for x in ref):
            return float(ref[0]), float(ref[1])
        if isinstance(ref, list) and len(ref) == 2 and all(isinstance(x, str) for x in ref):
            return self.ponto(ref[0].strip(), 0), self.ponto(ref[1].strip(), 1)
        if isinstance(ref, str):
            m = re.fullmatch(r"\s*([SWK]\d+)(?:-([SWK]\d+))?(?:\+([\d.]+)(?:/([\d.]+))?)?\s*", ref)
            if not m:
                raise ErroCampo(f"referência inválida: {ref!r} (use [ini, fim], S0123, S0123-S0130, W000100-W000140 ou K03)")
            a, b, f0, f1 = m.groups()
            pre = float(f0) if f0 else 0.0
            pos = float(f1) if f1 else pre
            return self.ponto(a, 0) - pre, self.ponto(b or a, 1) + pos
        raise ErroCampo(f"referência inválida: {json.dumps(ref, ensure_ascii=False)}")


def completar(decisoes, trans, pac, dur, ducks=None):
    """Plano completo no formato de plano_edicao.json (versao 1) a partir das decisões. Levanta a lista de erros."""
    idx = Indice(trans, pac)
    erros = []
    r2 = lambda x: round(max(0.0, min(dur, x)), 2)

    def faixa(ref, campo):
        try:
            a, b = idx.resolver(ref, campo)
            if b <= a:
                raise ErroCampo(f"fim ({b:.2f}) antes do início ({a:.2f})")
            if a < -0.5 or b > dur + 0.5:
                raise ErroCampo(f"[{a:.2f}, {b:.2f}] fora da gravação ({dur:.0f} s)")
            return [r2(a), r2(b)]
        except ErroCampo as e:
            erros.append({"campo": campo, "motivo": str(e)})
            return None

    def lista(node, campo):
        if node is None:
            return []
        if not isinstance(node, list):
            erros.append({"campo": campo, "motivo": "deve ser uma lista de referências"})
            return []
        return [x for x in (faixa(r, f"{campo}[{i}]") for i, r in enumerate(node)) if x]

    plano = {"versao": 1}
    for k in ("titulo", "descricao", "hashtags", "resumo"):
        if k in decisoes:
            plano[k] = decisoes[k]
    h = decisoes.get("horizontal") or {}
    teaser = faixa(h["teaser"], "horizontal.teaser") if h.get("teaser") else None
    plano["horizontal"] = {"teaser": teaser, "trechos": lista(h.get("trechos"), "horizontal.trechos")}
    plano["webcam_oculta"] = lista(decisoes.get("webcam_oculta"), "webcam_oculta")
    plano["voz_abaixar"] = lista(decisoes.get("voz_abaixar"), "voz_abaixar")
    ducks = plano["voz_abaixar"]
    sens = []
    for i, s in enumerate(decisoes.get("sensivel") or []):
        item = {k: v for k, v in s.items() if k not in ("ref", "inicio", "fim")}
        f = faixa(s.get("ref", [s.get("inicio"), s.get("fim")]), f"sensivel[{i}]")
        if f:
            item["inicio"], item["fim"] = f
            sens.append(item)
    plano["sensivel"] = sens
    if "webcam_area" in decisoes:
        plano["webcam_area"] = decisoes["webcam_area"]

    verticais = []
    for i, v in enumerate(decisoes.get("verticais") or []):
        campo = f"verticais[{i}]"
        out = {k: val for k, val in v.items() if k not in ("segmentos", "falas", "trecho", "inicio", "fim")}
        if v.get("segmentos"):
            segs = [faixa(r, f"{campo}.segmentos[{j}]") for j, r in enumerate(v["segmentos"])]
            if any(s is None for s in segs):
                continue
            out["inicio"], out["fim"] = min(s[0] for s in segs), max(s[1] for s in segs)
            out["segmentos"] = segs  # ordem de montagem preservada; o mesmo instante pode repetir
        else:
            # Corte contínuo (formato antigo, sem "segmentos"): "trecho" ou inicio/fim.
            ref = v.get("trecho", [v.get("inicio"), v.get("fim")])
            f = faixa(ref, f"{campo}.trecho") if ref != [None, None] else None
            if f is None:
                if ref == [None, None]:
                    erros.append({"campo": f"{campo}.segmentos", "motivo": "vazio: gancho, contexto, payoff, reação na ordem de montagem"})
                continue
            out["inicio"], out["fim"] = f
            segs = [f]
        vel = v.get("velocidade")
        if vel is not None and v.get("segmentos") and (not isinstance(vel, list) or len(vel) != len(segs)):
            erros.append({"campo": f"{campo}.velocidade", "motivo": f"precisa ter {len(segs)} valores, alinhados aos segmentos"})
        # Falas: literais da transcrição dentro dos segmentos (sem palavra incerta, fora da voz abaixada), ou as dele.
        if isinstance(v.get("falas"), list):
            out["falas"] = falas_por_ref(v["falas"], idx, f"{campo}.falas", erros)
        else:
            out["falas"] = falas_literais(trans["palavras"], segs, ducks)
        verticais.append(out)
    plano["verticais"] = verticais
    th = decisoes.get("thumbnail")
    if th is not None:
        plano["thumbnail"] = th
    plano["alertas"] = decisoes.get("alertas", [])
    plano["revisao_humana"] = bool(decisoes.get("revisao_humana", False))
    plano["origem"] = {"decisoes": "decisoes_edicao.json", "pacote": pac.get("entrada"), "completado_por": f"pacote_edicao.py v{VERSAO}"}
    erros += validar(plano, dur)
    return plano, erros


def falas_literais(palavras, segs, ducks, p_min=0.75, max_palavras=7, max_s=3.0):
    """Legendas com a fala literal da transcrição, conservadoras (nada incerto vira legenda): só palavras com confiança
    >= p_min, dentro dos segmentos e fora da voz abaixada; blocos quebram em pontuação, pausa, 7 palavras ou 3 s; sai
    o bloco com confiança média < 0,85, só interjeição ("ha", "ah") ou uma palavra curta solta."""
    falas, atual = [], []
    vistos = set()
    interjeicao = re.compile(r"^(h?a+h*|h?[aeiou]h+|hum+|hm+|é+|ué|ô|oi+)[.,!?…]*$", re.I)

    def fecha():
        if atual:
            texto = " ".join(x["w"] for x in atual).strip()
            media = sum(x["p"] for x in atual) / len(atual)
            so_interj = all(interjeicao.match(x["w"]) for x in atual)
            curta = len(atual) == 1 and not atual[0]["w"].endswith(("!", "?", "."))
            if media >= 0.85 and not so_interj and not curta and not texto.endswith("..."):
                falas.append({"start": atual[0]["start"], "end": atual[-1]["end"], "text": texto})
            atual.clear()

    for a, b in segs:
        for p in palavras:
            if not (a <= p["start"] and p["end"] <= b) or p["id"] in vistos:
                continue
            vistos.add(p["id"])
            if p["p"] < p_min or any(d0 < p["end"] and p["start"] < d1 for d0, d1 in ducks):
                fecha()
                continue
            if atual and (len(atual) >= max_palavras or p["end"] - atual[0]["start"] > max_s or p["start"] - atual[-1]["end"] > 0.6):
                fecha()
            atual.append(p)
            if p["w"].endswith((".", "?", "!")):
                fecha()
        fecha()
    return falas


def falas_por_ref(refs, idx, campo, erros):
    """Falas escolhidas pelo editor por ID ("W001200-W001214", "S0123"): o texto é sempre o literal da transcrição."""
    out = []
    for j, r in enumerate(refs):
        if isinstance(r, dict):  # {"start", "end", "text"} explícito (formato antigo do plano)
            out.append(r)
            continue
        try:
            a, b = idx.resolver(r, campo)
        except ErroCampo as e:
            erros.append({"campo": f"{campo}[{j}]", "motivo": str(e)})
            continue
        ws = [p for p in idx.palavras if a - 0.01 <= p["start"] and p["end"] <= b + 0.01]
        if ws:
            out.append({"start": ws[0]["start"], "end": ws[-1]["end"], "text": " ".join(p["w"] for p in ws)})
    return out


def validar(plano, dur):
    """As mesmas regras da conferência do serviço (SelectionStep.Check), com o campo de cada problema."""
    erros = []
    tr = plano["horizontal"]["trechos"]
    if not tr:
        erros.append({"campo": "horizontal.trechos", "motivo": "vazio"})
    elif sum(b - a for a, b in tr) < 60:
        erros.append({"campo": "horizontal.trechos", "motivo": f"só {sum(b - a for a, b in tr):.0f} s (mínimo 60 s)"})
    t = plano["horizontal"].get("teaser")
    if t and t[1] - t[0] > 15:
        erros.append({"campo": "horizontal.teaser", "motivo": "passa de 15 s"})
    for i, v in enumerate(plano["verticais"]):
        segs = v.get("segmentos") or [[v["inicio"], v["fim"]]]
        vel = (v.get("velocidade") if v.get("segmentos") else None) or [1] * len(segs)
        if len(vel) == len(segs):
            if any(not isinstance(x, (int, float)) or x < 0.25 or x > 2 for x in vel):
                erros.append({"campo": f"verticais[{i}].velocidade", "motivo": "entre 0,25 e 2"})
            else:
                final = sum((b - a) / x for (a, b), x in zip(segs, vel))
                if not 8 <= final <= 90:
                    erros.append({"campo": f"verticais[{i}].segmentos", "motivo": f"duração final de {final:.0f} s (entre 8 e 90 s)"})
        if not str(v.get("gancho", "")).strip():
            erros.append({"campo": f"verticais[{i}].gancho", "motivo": "vazio"})
        for j, k in enumerate(v.get("flashback") or []):
            if not isinstance(k, int) or not 0 <= k < len(segs):
                erros.append({"campo": f"verticais[{i}].flashback[{j}]", "motivo": "índice de segmento inexistente"})
        for j, tt in enumerate(v.get("textos_trecho") or []):
            if not isinstance(tt.get("trecho"), int) or not 0 <= tt["trecho"] < len(segs):
                erros.append({"campo": f"verticais[{i}].textos_trecho[{j}].trecho", "motivo": "índice de segmento inexistente"})
        for j, f in enumerate(v.get("foco") or []):
            if not (isinstance(f, list) and len(f) == 2 and isinstance(f[1], (int, float)) and 0 <= f[1] <= 1):
                erros.append({"campo": f"verticais[{i}].foco[{j}]", "motivo": "use [segundo, x de 0 a 1]"})
    th = plano.get("thumbnail") or {}
    if "segundo" in th and not (isinstance(th["segundo"], (int, float)) and 0 <= th["segundo"] <= dur):
        erros.append({"campo": "thumbnail.segundo", "motivo": "fora da gravação"})
    usados = tr + [[v["inicio"], v["fim"]] for v in plano["verticais"]] + ([t] if t else [])
    for i, s in enumerate(plano["sensivel"]):
        if s.get("acao") == "cortar" and any(max(a, s["inicio"]) < min(b, s["fim"]) for a, b in usados):
            erros.append({"campo": f"sensivel[{i}]", "motivo": "marcada para cortar, mas está dentro dos trechos usados"})
    return erros


def cmd_completar(a):
    pasta = a.pasta
    out = os.path.join(pasta, "pacote")
    dec_path = a.decisoes or os.path.join(pasta, "decisoes_edicao.json")
    saida = a.saida or os.path.join(pasta, "plano_edicao.json")
    try:
        decisoes = carregar(dec_path)
    except json.JSONDecodeError as e:
        print(json.dumps({"erros": [{"campo": "(arquivo)", "motivo": f"JSON inválido: {e}"}]}, ensure_ascii=False))
        sys.exit(2)
    if decisoes is None:
        print(json.dumps({"erros": [{"campo": "(arquivo)", "motivo": f"{dec_path} não encontrado"}]}, ensure_ascii=False))
        sys.exit(2)
    trans = carregar(os.path.join(out, "transcricao_ids.json")) or transcricao_ids(pasta)
    atual = hash_arquivos(os.path.join(pasta, "transcricao.json"))
    if trans.get("fonte") != atual:
        trans = transcricao_ids(pasta)  # a transcrição mudou: IDs do pacote antigo não valem mais
    pac = carregar(os.path.join(out, "pacote.json"), {"candidatos": []})
    dur = (carregar(os.path.join(pasta, "analise.json"), {}) or {}).get("duracao_s") or pac.get("duracao_s") \
        or (carregar(os.path.join(pasta, "linha_do_tempo.json"), {}) or {}).get("duracao_s") or 0
    plano, erros = completar(decisoes, trans, pac, float(dur))
    if erros:
        print(json.dumps({"erros": erros}, ensure_ascii=False))
        sys.exit(2)
    gravar(saida, plano)
    v = plano["verticais"]
    print(json.dumps({"ok": True, "plano": saida, "trechos": len(plano["horizontal"]["trechos"]),
                      "minutos": round(sum(b - a for a, b in plano["horizontal"]["trechos"]) / 60, 1),
                      "verticais": len(v), "falas": sum(len(x["falas"]) for x in v)}, ensure_ascii=False))


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("pacote"); p.add_argument("pasta"); p.add_argument("--n", type=int, default=12)
    p.add_argument("--reserva", type=int, default=0)  # 0 = automático: 36, ou 1 a cada 2,5 min em lives longas
    c = sub.add_parser("contexto"); c.add_argument("pasta"); c.add_argument("--id"); c.add_argument("--seg")
    c.add_argument("--de", type=float); c.add_argument("--ate", type=float); c.add_argument("--passo", type=float)
    k = sub.add_parser("completar"); k.add_argument("pasta"); k.add_argument("--decisoes"); k.add_argument("--saida")
    a = ap.parse_args()
    {"pacote": cmd_pacote, "contexto": cmd_contexto, "completar": cmd_completar}[a.cmd](a)


if __name__ == "__main__":
    main()
