"""Linha do tempo indexada da gravação (local e determinística, sem IA): base reutilizável para a seleção editorial
dos horizontais (missões) e verticais (melhores momentos). Lê a pasta da análise; não reprocessa o vídeo.

Uso: python linha_do_tempo.py <pasta_analise> [saida.json]

Entrada (da etapa de análise): game.wav, mic16.wav, transcricao.json, eventos_audio.json (opcional),
sinais.json (opcional), frames/fNNNN.jpg (fNNNN = segundo NNNN-1), folhas/folhaNN.jpg (30 s cada).

Saída (linha_do_tempo.json):
  blocos: um por 30 s -> fala do criador, nível do jogo/voz, trocas de cena, sinais (susto no jogo, grito, risada,
          tela preta/congelada) e a folha correspondente. É o que a IA lê para entender a live inteira sem abrir tudo.
  candidatos: instantes com cara de acontecimento (salto brusco do áudio do jogo, grito/risada/pico de voz, rajada
          de trocas de cena), agrupados, com nota técnica 0-100 e o porquê. Nota técnica NÃO é potencial viral: só
          diz onde olhar. A decisão editorial (o que aconteceu, se rende história) é da IA, olhando os quadros.
"""
import json
import os
import sys
import wave

import numpy as np

PASSO = 0.5  # resolução do índice de áudio (s)


def niveis_db(path, passo=PASSO):
    """RMS em dB por janela de `passo` segundos (wav PCM 16 bits, mono ou estéreo)."""
    with wave.open(path, "rb") as w:
        sr, ch, n = w.getframerate(), w.getnchannels(), w.getnframes()
        janela = int(sr * passo)
        out = []
        while True:
            raw = w.readframes(janela * 240)  # lê 2 min por vez (gravações longas não cabem na memória como float)
            if not raw:
                break
            x = np.frombuffer(raw, dtype=np.int16).astype(np.float32) / 32768.0
            if ch > 1:
                x = x.reshape(-1, ch).mean(axis=1)
            k = len(x) // janela
            if k:
                blocos = x[:k * janela].reshape(k, janela)
                out.extend(20 * np.log10(np.sqrt((blocos ** 2).mean(axis=1)) + 1e-6))
    return np.array(out)


def saltos(db, base_s=6.0, passo=PASSO):
    """Quanto cada janela está acima da mediana dos `base_s` segundos anteriores (susto, explosão, grito)."""
    n = int(base_s / passo)
    out = np.zeros_like(db)
    for i in range(n, len(db)):
        out[i] = db[i] - np.median(db[i - n:i])
    return out


def carregar(path, padrao):
    return json.load(open(path, encoding="utf-8")) if os.path.exists(path) else padrao


def main():
    pasta = sys.argv[1]
    saida = sys.argv[2] if len(sys.argv) > 2 else os.path.join(pasta, "linha_do_tempo.json")
    trans = carregar(os.path.join(pasta, "transcricao.json"), {"segments": []})
    eventos = carregar(os.path.join(pasta, "eventos_audio.json"), {"events": []})["events"]
    sinais = carregar(os.path.join(pasta, "sinais.json"), {})

    jogo = niveis_db(os.path.join(pasta, "game.wav"))
    voz = niveis_db(os.path.join(pasta, "mic16.wav"))
    n = min(len(jogo), len(voz))
    jogo, voz = jogo[:n], voz[:n]
    dur = n * PASSO
    sj, sv = saltos(jogo), saltos(voz)
    cenas = sinais.get("scene_changes", [])
    palavras = [w for s in trans["segments"] for w in s.get("words", [])]

    # Sinais pontuais (tempo, tipo, intensidade 0..1, descrição).
    pontos = []
    for i in range(n):
        t = i * PASSO
        if sj[i] >= 12 and jogo[i] > -40:
            pontos.append((t, "susto_jogo", min(1.0, (sj[i] - 12) / 15 + 0.4), f"jogo +{sj[i]:.0f} dB de repente"))
        if sv[i] >= 14 and voz[i] > -30:
            pontos.append((t, "reacao_voz", min(1.0, (sv[i] - 14) / 14 + 0.4), f"voz +{sv[i]:.0f} dB de repente"))
    for e in eventos:
        if e["label"] in ("grito", "risada", "scream", "laughter", "yell"):
            pontos.append((e["start"], "grito" if e["label"] in ("grito", "scream", "yell") else "risada",
                           min(1.0, e.get("score", 0.5) + 0.2), f"{e['label']} ({e.get('score', 0):.2f})"))
    for p in sinais.get("voice_peaks", []):
        pontos.append((p["t"], "pico_voz", 0.35, f"pico de voz {p['lufs']} LUFS"))
    cenas_np = np.array(cenas) if cenas else np.zeros(0)
    for t in np.arange(0, dur, 2.0):
        k = int(((cenas_np >= t) & (cenas_np < t + 4)).sum()) if len(cenas_np) else 0
        if k >= 4:
            pontos.append((float(t), "acao_visual", min(1.0, 0.25 + k / 12), f"{k} trocas de cena em 4 s"))

    # Agrupa sinais próximos (até 4 s) num candidato; a nota soma tipos diferentes (jogo + reação vale mais).
    pontos.sort()
    grupos = []
    for p in pontos:
        if grupos and p[0] - grupos[-1][-1][0] <= 4.0:
            grupos[-1].append(p)
        else:
            grupos.append([p])
    peso = {"susto_jogo": 40, "reacao_voz": 30, "grito": 35, "risada": 30, "pico_voz": 10, "acao_visual": 15}
    candidatos = []
    for g in grupos:
        tipos = {}
        for t, tipo, inten, _ in g:
            tipos[tipo] = max(tipos.get(tipo, 0), inten)
        nota = sum(peso[k] * v for k, v in tipos.items())
        if "susto_jogo" in tipos and ({"reacao_voz", "grito"} & tipos.keys()):
            nota += 20  # acontecimento no jogo + reação do criador logo em seguida
        t0, t1 = g[0][0], g[-1][0]
        fala = " ".join(w["word"].strip() for w in palavras if t0 - 15 <= w["start"] <= t1 + 8)
        candidatos.append({
            "t": round(t0, 1), "ate": round(t1 + PASSO, 1), "nota_tecnica": int(min(100, nota)),
            "sinais": sorted(tipos), "porque": "; ".join(sorted({d for *_, d in g}))[:240],
            "fala_em_volta": fala[:400],
            "quadros": f"frames/f{int(max(t0 - 10, 0)) + 1:04d}.jpg .. frames/f{int(t1 + 6) + 1:04d}.jpg",
        })
    candidatos.sort(key=lambda c: -c["nota_tecnica"])

    blocos = []
    for k, b0 in enumerate(np.arange(0, dur, 30.0)):
        b1 = min(b0 + 30.0, dur)
        i0, i1 = int(b0 / PASSO), int(b1 / PASSO)
        fala = " ".join(w["word"].strip() for w in palavras if b0 <= w["start"] < b1)
        blocos.append({
            "ini": round(float(b0), 1), "fim": round(float(b1), 1), "folha": f"folhas/folha{k + 1:02d}.jpg",
            "jogo_db": round(float(np.median(jogo[i0:i1])), 1), "voz_db": round(float(np.median(voz[i0:i1])), 1),
            "fala_s": round(sum(w["end"] - w["start"] for w in palavras if b0 <= w["start"] < b1), 1),
            "trocas_cena": int(((cenas_np >= b0) & (cenas_np < b1)).sum()) if len(cenas_np) else 0,
            "sinais": sorted({tipo for t, tipo, *_ in pontos if b0 <= t < b1}),
            "fala": fala,
        })

    res = {"duracao_s": round(dur, 1), "passo_audio_s": PASSO, "blocos": blocos, "candidatos": candidatos[:60],
           "tela_preta": sinais.get("black", []), "congelado": sinais.get("freeze", [])}
    tmp = saida + ".part"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(res, f, ensure_ascii=False, indent=1)
    os.replace(tmp, saida)
    # Todos os candidatos (o índice acima guarda só os 60 melhores): base do pacote econômico em lives longas.
    todos = os.path.join(os.path.dirname(os.path.abspath(saida)), "linha_do_tempo_candidatos.json")
    with open(todos + ".part", "w", encoding="utf-8") as f:
        json.dump(candidatos, f, ensure_ascii=False)
    os.replace(todos + ".part", todos)
    print(f"linha do tempo: {len(blocos)} blocos de 30 s, {len(candidatos)} candidatos (top {min(60, len(candidatos))} salvos)")


if __name__ == "__main__":
    main()
