"""Cortes de fala por PALAVRA + FORMA DE ONDA (usado pelo montar.py e pelo qa_falas.py).

Por que existe (causa raiz dos cortes ruins do vertical "Assalto", 10/12/2026):
- o silêncio era um limiar FIXO (-58 dB) e, sem silêncio perto do fim marcado pelo Whisper, o corte ia para o ponto
  mais baixo de uma janela de 0,2 s — que muitas vezes é uma queda INTERNA da palavra (oclusiva: "reconhe|cer",
  "mo|mento", "persegui|r"), cortando a palavra no meio;
- o Whisper marca o fim da última palavra 0,3–0,6 s cedo e o começo da primeira até 0,3 s errado;
- na emenda colada entre tentativas (sem pausa), a busca de silêncio voltava para dentro da tentativa anterior
  ("e uma vã", "cante|sine" repetido).

O que este módulo faz (sem valor chumbado por vídeo):
- mede o nível por 10 ms e calcula os limiares DA GRAVAÇÃO (piso de ruído e nível típico da voz);
- fim da fala = onde o som cai abaixo do limiar da gravação e FICA lá por um tempo mínimo (queda curta dentro da
  palavra não conta), limitado pelo começo da próxima palavra transcrita;
- emenda colada = o vale mais fundo entre a palavra anterior e a primeira palavra do trecho (nunca dentro de uma
  palavra da outra tentativa);
- margem adaptativa = metade do silêncio disponível, com teto; microfade só onde a emenda não cai em silêncio;
- `tentativas()` agrupa frases refeitas e aponta a última versão completa;
- `analisar_corte()` é a mesma régua usada pelo QA depois do render.
"""
from __future__ import annotations

import json
import re
import subprocess
import unicodedata
from difflib import SequenceMatcher
from pathlib import Path

import numpy as np

FF = "ffmpeg"
PASSO = 0.01  # 10 ms por quadro de nível

_cache_nivel: dict = {}
_cache_palavras: dict = {}


# ----------------------------------------------------------------------------------------------- nível e limiares
def nivel_db(arquivo: str, trilha: int) -> np.ndarray:
    """Nível RMS (dB) por 10 ms da trilha de voz."""
    k = (str(arquivo), trilha)
    if k not in _cache_nivel:
        raw = subprocess.run([FF, "-v", "error", "-i", str(arquivo), "-map", f"0:a:{trilha}", "-ac", "1", "-ar", "16000",
                              "-f", "s16le", "-"], capture_output=True, check=True).stdout
        x = np.frombuffer(raw, np.int16).astype(np.float32) / 32768.0
        n = len(x) // 160
        rms = np.sqrt((x[: n * 160].reshape(n, 160) ** 2).mean(1))
        _cache_nivel[k] = 20 * np.log10(rms + 1e-9)
    return _cache_nivel[k]


class Limiares:
    """Limiares calculados da própria gravação (gate digital, sala com ruído, microfone baixo...)."""

    def __init__(self, db: np.ndarray):
        vivo = db[db > -100]                    # ignora silêncio digital do gate
        if len(vivo) < 100:
            vivo = db
        self.voz = float(np.percentile(vivo, 60))          # nível típico com voz
        self.piso = float(np.percentile(vivo, 8))          # ruído/respiração
        faixa = max(self.voz - self.piso, 12.0)
        self.silencio = self.piso + 0.30 * faixa            # abaixo disso e por tempo mínimo: acabou a fala
        self.cauda = self.piso + 0.18 * faixa               # chiado final fraco ("s", "x") ainda é palavra
        self.min_sil = 0.12                                 # queda menor que isso é dentro da palavra (oclusiva)

    def __repr__(self):
        return f"Limiares(voz={self.voz:.0f} piso={self.piso:.0f} silencio={self.silencio:.0f} cauda={self.cauda:.0f})"


_cache_lim: dict = {}


def limiares(arquivo: str, trilha: int) -> Limiares:
    k = (str(arquivo), trilha)
    if k not in _cache_lim:
        _cache_lim[k] = Limiares(nivel_db(arquivo, trilha))
    return _cache_lim[k]


def _i(t: float, n: int) -> int:
    return max(0, min(n - 1, int(round(t / PASSO))))


def suavizar(db: np.ndarray, j: int = 2) -> np.ndarray:
    k = np.ones(2 * j + 1) / (2 * j + 1)
    return np.convolve(db, k, mode="same")


# ----------------------------------------------------------------------------------------------- palavras
def norm(p: str) -> str:
    p = unicodedata.normalize("NFD", p.lower())
    p = "".join(c for c in p if unicodedata.category(c) != "Mn")
    return re.sub(r"[^a-z0-9]", "", p)


def palavras(transcricao: str) -> list[dict]:
    """Lista plana de palavras {w, n, start, end, seg} da transcrição (transcrever.py / faster-whisper)."""
    k = str(transcricao)
    if k not in _cache_palavras:
        d = json.loads(Path(transcricao).read_text(encoding="utf-8"))
        out = []
        for si, s in enumerate(d.get("segments", [])):
            for w in s.get("words", []) or []:
                n = norm(w["word"])
                if n:
                    out.append({"w": w["word"].strip(), "n": n, "start": float(w["start"]), "end": float(w["end"]), "seg": si})
        out.sort(key=lambda w: w["start"])
        _cache_palavras[k] = out
    return _cache_palavras[k]


def dentro(pal: list[dict], a: float, b: float) -> list[dict]:
    return [w for w in pal if a - 0.02 <= w["start"] <= b]


# ----------------------------------------------------------------------------------------------- cortes
def fim_real(db, L: Limiares, t_ini: float, t_lim: float) -> tuple[float, float]:
    """Fim real da fala depois de t_ini: primeiro ponto em que o som fica abaixo do limiar de silêncio por pelo
    menos L.min_sil (queda curta = dentro da palavra). Devolve (fim_da_voz, duração_do_silêncio_achado).
    Se não houver silêncio até t_lim (fala colada na próxima palavra), devolve o vale mais fundo antes de t_lim."""
    n = len(db)
    s = suavizar(db, 1)
    i0, i1 = _i(t_ini, n), _i(t_lim, n)
    need = int(round(L.min_sil / PASSO))
    j = i0
    while j < i1:
        if s[j] < L.silencio:
            u = j
            while u < min(n, i1 + need) and s[u] < L.silencio:
                u += 1
            if u - j >= need or u >= n - 1:
                # cauda: um chiado fraco logo depois ainda é o fim da palavra
                k = j
                while k < u and s[k] > L.cauda:
                    k += 1
                return k * PASSO, (u - k) * PASSO
            j = u
        j += 1
    if i1 <= i0:
        return t_lim, 0.0
    v = i0 + int(np.argmin(s[i0:i1 + 1]))
    return v * PASSO, 0.0


def inicio_real(db, L: Limiares, t_ini: float, t_lim: float) -> tuple[float, float]:
    """Começo real da voz antes de t_ini (volta até t_lim): último ponto de silêncio sustentado antes da voz."""
    n = len(db)
    s = suavizar(db, 1)
    i0, i1 = _i(t_ini, n), _i(t_lim, n)
    need = int(round(L.min_sil / PASSO))
    j = i0
    while j > i1:
        if s[j] < L.silencio:
            u = j
            while u > max(0, i1 - need) and s[u] < L.silencio:
                u -= 1
            if j - u >= need or u <= 0:
                k = j
                while k > u and s[k] > L.cauda:
                    k -= 1
                return (k + 1) * PASSO, (k - u) * PASSO
            j = u
        j -= 1
    if i0 <= i1:
        return t_lim, 0.0
    v = i1 + int(np.argmin(s[i1:i0 + 1]))
    return v * PASSO, 0.0


def ajustar_trecho(db, L: Limiares, pal: list[dict], a: float, b: float) -> tuple[float, float, dict]:
    """[a, b] = começo da primeira e fim da última palavra desejada (tempos do Whisper, imprecisos).
    Devolve (a2, b2, info) com o corte no começo/fim REAL da fala, sem pegar palavra vizinha."""
    sel = dentro(pal, a, b)
    info = {"palavras": [w["w"] for w in sel]}
    if not sel:
        return a, b, info
    w0, w1 = sel[0], sel[-1]
    k0, k1 = pal.index(w0), pal.index(w1)
    ant = pal[k0 - 1] if k0 > 0 else None
    prox = pal[k1 + 1] if k1 + 1 < len(pal) else None
    # ---- fim: segue a voz até ela parar de verdade, sem entrar na próxima palavra
    lim_fim = prox["start"] + 0.10 if prox else w1["end"] + 1.2
    lim_fim = min(lim_fim, w1["end"] + 1.2)
    ini_busca = max(w1["start"] + 0.12, w1["end"] - 0.05)
    t_fim, sil_fim = fim_real(db, L, ini_busca, lim_fim)
    if prox and sil_fim == 0:
        # sem silêncio antes da "próxima palavra": se a voz para logo depois do começo dela (< 0,35 s de som), ela
        # é a vogal arrastada do fim da frase ("jogo-ê") que o Whisper transcreveu como "E" — fica com a frase,
        # em vez de cortar no meio do som
        t2, s2 = fim_real(db, L, ini_busca, w1["end"] + 1.2)
        k2 = pal.index(prox)
        prox2 = pal[k2 + 1] if k2 + 1 < len(pal) else None
        # só é cauda se a fala ACABA ali: palavra seguinte logo depois ("O | jogo", "Mas | tem") = frase nova
        acaba = prox2 is None or prox2["start"] > t2 + 0.8
        if s2 > 0 and t2 <= prox["start"] + 0.35 and prox["end"] > t2 + s2:
            # a "próxima palavra" do Whisper atravessa o silêncio: ela soa DEPOIS dele (marcada cedo: "animação | O
            # jogo", o "O" só começa depois da pausa) — corta no silêncio
            t_fim, sil_fim = t2, s2
            info["proxima_marcada_cedo"] = True
        elif s2 > 0 and t2 <= prox["start"] + 0.35 and acaba:
            t_fim, sil_fim, prox = t2, s2, None
            info["cauda_arrastada"] = True
    if sil_fim > 0:
        margem = min(0.12, max(0.04, sil_fim / 2))       # respiro adaptativo, nunca come a próxima
        b2 = t_fim + margem
    else:
        b2 = t_fim                                        # emenda colada: no vale
        info["fim_colado"] = True
    if prox and not info.get("proxima_marcada_cedo"):
        b2 = min(b2, max(t_fim, prox["start"] - 0.02))
    elif prox:
        b2 = min(b2, t_fim + sil_fim - 0.03)   # nunca passa do fim do silêncio
    # ---- começo: volta até a voz começar, sem entrar na palavra anterior (outra tentativa)
    lim_ini = ant["end"] - 0.05 if ant else w0["start"] - 0.6
    lim_ini = max(lim_ini, w0["start"] - 0.6, (ant["start"] + 0.12) if ant else -1)
    # começa a busca um pouco DEPOIS do começo do Whisper (ele erra para os dois lados) e volta até a palavra anterior
    t_ini, sil_ini = inicio_real(db, L, w0["start"] + 0.15, lim_ini)
    if sil_ini > 0:
        a2 = t_ini - min(0.08, max(0.03, sil_ini / 2))
    else:
        a2 = t_ini
        info["inicio_colado"] = True
    # o Whisper às vezes marca o começo cedo demais (silêncio antes da voz): avança até a voz começar de verdade
    n, sm = len(db), suavizar(db, 1)
    j, fim_j = _i(a2, n), _i(min(b2, w0["end"] + 0.6), n)
    while j < fim_j and sm[j] < L.silencio:
        j += 1
    if j < fim_j and j * PASSO - a2 > 0.12:
        a2 = j * PASSO - 0.08
        info["inicio_avancado"] = True
    info.update(a_whisper=a, b_whisper=b, a=round(a2, 3), b=round(b2, 3))
    return round(max(0.0, a2), 3), round(b2, 3), info


def pausas_internas(db, L: Limiares, a: float, b: float, maximo: float = 0.60, fica: float = 0.30) -> list[list[float]]:
    """Divide [a, b] tirando só pausas longas (> maximo) e deixando `fica` s de respiro natural."""
    n = len(db)
    s = suavizar(db, 1)
    i0, i1 = _i(a, n), _i(b, n)
    partes, ini, j = [], a, i0 + 5
    while j < i1 - 5:
        if s[j] < L.silencio:
            u = j
            while u < i1 - 5 and s[u] < L.silencio:
                u += 1
            if (u - j) * PASSO > maximo:
                partes.append([ini, j * PASSO + fica / 2])
                ini = u * PASSO - fica / 2
            j = u
        j += 1
    partes.append([ini, b])
    return [p for p in partes if p[1] - p[0] > 0.05]


def blocos_fala(db, L: Limiares, pal: list[dict], a: float, b: float, min_bloco: float = 0.05) -> list[list[float]]:
    """Blocos de FALA em [a, b] (tempo da gravação), janelas de 10 ms com os limiares da gravação.
    Respiração, clique e ruído baixo não contam como fala: bloco curto (< 0,25 s) e fraco (pico < voz-12 dB) só conta
    se houver palavra transcrita por cima. Assim uma pausa de 0,9 s dividida por uma inspiração é vista inteira."""
    n = len(db)
    s = suavizar(db, 1)
    i0, i1 = _i(a, n), _i(b, n)
    out, j = [], i0
    while j < i1:
        if s[j] >= L.silencio:
            k = j
            while k < i1 and s[k] >= L.cauda:
                k += 1
            # o começo audível pode estar abaixo do limiar de silêncio (ataque fraco do "d", "p"): volta pela cauda
            q = j
            while q > i0 and s[q - 1] >= L.cauda:
                q -= 1
            t0, t1 = q * PASSO, k * PASSO
            pico = float(s[j:k].max()) if k > j else -99.0
            tem_palavra = any(w["start"] < t1 - 0.02 and w["end"] > t0 + 0.02 for w in pal)
            if t1 - t0 >= min_bloco and (tem_palavra or (pico >= L.voz - 12 and t1 - t0 >= 0.12) or t1 - t0 >= 0.25):
                out.append([t0, t1])
            j = k
        j += 1
    junto: list[list[float]] = []
    for blk in out:  # queda curta (< 60 ms) é dentro da palavra (oclusiva)
        if junto and blk[0] - junto[-1][1] < 0.06:
            junto[-1][1] = max(junto[-1][1], blk[1])
        else:
            junto.append(blk)
    return junto


def _fim_de_frase(pal: list[dict], t: float) -> bool:
    """A fala que termina em t fecha frase? (pontuação da transcrição na última palavra antes de t)"""
    c = [w for w in pal if w["start"] <= t + 0.02]
    return bool(c) and c[-1]["w"].rstrip().endswith((".", "?", "!"))


def ritmo_fala(db, L: Limiares, pal: list[dict], a: float, b: float, dentro: float = 0.16, entre: float = 0.26,
               lim_dentro: float = 0.40, lim_entre: float = 0.55, borda_in: float = 0.07,
               borda_out: float = 0.09, borda_out_frase: float = 0.14) -> tuple[list[list[float]], list[dict]]:
    """RITMO PELO SENTIDO (ROTEIRO_CLAUDE_CORTES_DE_FALA, 13/12/2026). Divide [a, b] em peças de fala contínua:
    - pausa DENTRO da frase >= lim_dentro vira `dentro` s (hesitação); ENTRE frases >= lim_entre vira `entre` s;
      pausas menores ficam como estão (já soam naturais);
    - o excesso sai pelo MEIO da pausa: guarda ~55% do intervalo final depois do fim audível (consoante final, cauda)
      e ~45% antes do começo audível da retomada (ataque), nunca menos de 60 ms de cada lado;
    - bordas do trecho: no máx. `borda_in` antes da 1ª voz e `borda_out` (ou `borda_out_frase` se fecha frase) depois
      da última, para a emenda com o trecho/cena seguinte somar o mesmo intervalo total.
    Nunca estende [a, b] (que já não pega palavra vizinha). Devolve (peças, relatório das pausas mexidas)."""
    blks = blocos_fala(db, L, pal, a, b)
    if not blks:
        return [[a, b]], []
    rel = []
    pecas = [[max(a, blks[0][0] - borda_in), None]]
    for (p0, p1), (q0, q1) in zip(blks, blks[1:]):
        gap = q0 - p1
        frase = _fim_de_frase(pal, p1)
        alvo, lim = (entre, lim_entre) if frase else (dentro, lim_dentro)
        if gap >= lim and gap > alvo + 0.02:
            sai = max(0.06, alvo * 0.55)
            entra = max(0.06, alvo - sai)
            pecas[-1][1] = p1 + sai
            pecas.append([q0 - entra, None])
            rel.append({"t": round(p1, 2), "antes": round(gap, 2), "depois": round(sai + entra, 2),
                        "tipo": "entre frases" if frase else "dentro da frase"})
    fim = blks[-1][1] + (borda_out_frase if _fim_de_frase(pal, blks[-1][1]) else borda_out)
    pecas[-1][1] = min(b, fim)
    return [p for p in pecas if p[1] - p[0] > 0.05], rel


def aparar_bordas(db, L: Limiares, a: float, b: float, folga: float) -> tuple[float, float]:
    """Ritmo dinâmico: deixa no máximo `folga` s de silêncio antes da 1ª voz e depois da última cauda do trecho.
    O começo usa o limiar de silêncio; o fim usa o de cauda (mais baixo), para não comer o fim do "s" ou do "r"."""
    n = len(db)
    s = suavizar(db, 1)
    i0, i1 = _i(a, n), _i(b, n)
    j = i0
    while j < i1 and s[j] < L.silencio:
        j += 1
    k = i1
    while k > j and s[k] < L.cauda:
        k -= 1
    a2 = max(a, j * PASSO - folga)
    b2 = min(b, (k + 1) * PASSO + folga)
    return (a2, b2) if b2 - a2 > 0.1 else (a, b)


def fade_para(db, L: Limiares, t: float) -> float:
    """Microfade: curto se o corte cai em silêncio, um pouco maior se cai em som (tira estalo sem comer fonema)."""
    v = db[_i(t, len(db))]
    return 0.006 if v < L.silencio else 0.015


# ----------------------------------------------------------------------------------------------- tentativas
def tentativas(transcricao: str, janela: float = 150.0, minimo: float = 0.55) -> list[dict]:
    """Agrupa frases refeitas (segmentos parecidos em sequência) e marca a melhor: a última versão completa
    (termina com pontuação e não tem '...'), desempatando pela mais longa."""
    d = json.loads(Path(transcricao).read_text(encoding="utf-8"))
    segs = [{"i": i, "start": s["start"], "end": s["end"], "texto": s["text"].strip(),
             "n": [norm(w) for w in s["text"].split() if norm(w)]} for i, s in enumerate(d["segments"])]
    usados, grupos = set(), []
    for s in segs:
        if s["i"] in usados or len(s["n"]) < 3:
            continue
        g = [s]
        for t in segs:
            if t["i"] <= s["i"] or t["i"] in usados or t["start"] - s["start"] > janela or len(t["n"]) < 3:
                continue
            m = min(len(s["n"]), len(t["n"]), 6)
            if SequenceMatcher(None, s["n"][:m], t["n"][:m]).ratio() >= minimo:
                g.append(t)
        if len(g) > 1:
            for t in g:
                usados.add(t["i"])

            def nota(t):
                completo = t["texto"].rstrip().endswith((".", "!", "?")) and "..." not in t["texto"]
                return (completo, t["start"], len(t["n"]))
            melhor = max(g, key=nota)
            grupos.append({"tentativas": [(round(t["start"], 2), round(t["end"], 2), t["texto"]) for t in g],
                           "melhor": (round(melhor["start"], 2), round(melhor["end"], 2), melhor["texto"])})
    return grupos


# ----------------------------------------------------------------------------------------------- régua do QA
def analisar_corte(db, L: Limiares, pal: list[dict], a: float, b: float) -> list[dict]:
    """Problemas de um trecho já cortado [a, b] olhando o ÁUDIO ORIGINAL: palavra atravessando o corte, corte em
    som alto, palavra da tentativa vizinha que entrou."""
    probs = []
    n = len(db)
    for t, lado in ((a, "início"), (b, "fim")):
        nv = float(np.max(db[max(0, _i(t, n) - 1):_i(t, n) + 2]))
        for w in pal:
            # palavra atravessando o corte: só conta se o SOM no ponto de corte não for silêncio (o tempo do Whisper
            # sozinho é impreciso demais para acusar)
            if w["start"] + 0.03 < t < w["end"] - 0.03 and nv > L.silencio:
                probs.append({"tipo": "palavra_cortada", "lado": lado, "t": round(t, 2), "palavra": w["w"]})
        if nv > L.silencio + 0.5 * (L.voz - L.silencio):
            probs.append({"tipo": "corte_em_som", "lado": lado, "t": round(t, 2), "db": round(nv, 1)})
    # fim: a voz continua forte logo depois do corte? (palavra cortada mesmo que o Whisper ache que acabou)
    i = _i(b, n)
    depois = db[i:i + 6]
    if len(depois) and float(np.mean(depois)) > L.silencio + 0.6 * (L.voz - L.silencio):
        ultimas = [w for w in pal if w["start"] < b]
        probs.append({"tipo": "voz_continua_apos_corte", "t": round(b, 2), "palavra": ultimas[-1]["w"] if ultimas else ""})
    return probs
