"""Completa a transcrição onde o Whisper "engoliu" fala (gravação com muitas tentativas).

Problema (vertical Assalto, 10/12/2026): numa passada longa o Whisper junta tentativas e pula trechos inteiros —
um "segmento" de 37 s com só 2 palavras, palavra que "dura" 30 s. Aí o corte por palavra não acha a frase certa.

O que faz (local, sem IA externa): acha os buracos — voz no áudio sem palavra transcrita, ou palavra longa demais —,
transcreve de novo só esses pedaços (cada um sozinho, sem contexto anterior) e troca as palavras daquele intervalo.

uso: completar_transcricao.py <audio_voz.wav|mp4> <transcricao.json> <saida.json> [--trilha N] [--modelo medium]
"""
import argparse
import json
import subprocess
import sys
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).parent))
import fala_audio as fa


def buracos(db, L, pal, voz_min=0.6, palavra_max=1.6, folga=0.4):
    """Intervalos com voz sem palavra transcrita (mais de voz_min s de voz) ou com palavra esticada."""
    n = len(db)
    voz = fa.suavizar(db, 1) > L.silencio
    out = []
    limites = [(0.0, pal[0]["start"])] if pal else [(0.0, n * fa.PASSO)]
    limites += [(pal[k]["end"], pal[k + 1]["start"]) for k in range(len(pal) - 1)]
    limites += [(pal[-1]["end"], n * fa.PASSO)] if pal else []
    for a, b in limites:
        if b - a < voz_min + 0.2:
            continue
        i0, i1 = int((a + 0.15) / fa.PASSO), int((b - 0.15) / fa.PASSO)
        if voz[i0:i1].sum() * fa.PASSO >= voz_min:
            out.append([max(0.0, a - folga), b + folga])
    for k, w in enumerate(pal):
        if w["end"] - w["start"] > palavra_max:
            out.append([max(0.0, w["start"] - folga), w["end"] + folga])
            continue
        # palavra que ATRAVESSA um silêncio (>= 0,5 s) com voz depois: o Whisper juntou uma retomada escondida
        # ("Só que quando eu cheguei lá… | Só que quando eu cheguei lá, tive"); retranscreve a frase em volta
        i0, i1 = int((w["start"] + 0.05) / fa.PASSO), int((w["end"] - 0.05) / fa.PASSO)
        if i1 - i0 > 50:
            run = best = 0
            for v in voz[i0:i1]:
                run = 0 if v else run + 1
                best = max(best, run)
            if best * fa.PASSO >= 0.5:
                ini = pal[max(0, k - 6)]["start"]
                fim = pal[min(len(pal) - 1, k + 6)]["end"]
                out.append([max(0.0, ini - folga), fim + folga])
    out.sort()
    junto = []
    for a, b in out:  # junta intervalos que se tocam
        if junto and a <= junto[-1][1] + 0.5:
            junto[-1][1] = max(junto[-1][1], b)
        else:
            junto.append([a, b])
    return junto


def modelo(nome):
    from faster_whisper import WhisperModel
    try:  # GPU com as DLLs CUDA do pacote nvidia (mesmo truque do transcrever.py); sem elas, CPU
        import os, site
        for base in site.getsitepackages():
            for sub in ("nvidia/cublas/bin", "nvidia/cudnn/bin"):
                p = os.path.join(base, sub)
                if os.path.isdir(p):
                    os.add_dll_directory(p)
                    os.environ["PATH"] = p + os.pathsep + os.environ.get("PATH", "")
        import ctranslate2
        if ctranslate2.get_cuda_device_count() > 0:
            return WhisperModel(nome, device="cuda", compute_type="float16")
    except Exception:
        pass
    return WhisperModel(nome, device="cpu", compute_type="int8", cpu_threads=8)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("audio"); ap.add_argument("transcricao"); ap.add_argument("saida")
    ap.add_argument("--trilha", type=int, default=0); ap.add_argument("--modelo", default="medium")
    a = ap.parse_args()
    db = fa.nivel_db(a.audio, a.trilha)
    L = fa.limiares(a.audio, a.trilha)
    d = json.loads(Path(a.transcricao).read_text(encoding="utf-8"))
    pal = fa.palavras(a.transcricao)
    bs = buracos(db, L, pal)
    print(f"{L}  buracos: {len(bs)}", flush=True)
    if not bs:
        Path(a.saida).write_text(json.dumps(d, ensure_ascii=False), encoding="utf-8")
        return
    m = modelo(a.modelo)
    raw = subprocess.run(["ffmpeg", "-v", "error", "-i", a.audio, "-map", f"0:a:{a.trilha}", "-ac", "1", "-ar", "16000",
                          "-f", "s16le", "-"], capture_output=True, check=True).stdout
    x = np.frombuffer(raw, np.int16).astype(np.float32) / 32768.0
    # buraco longo vira blocos de voz (separados por silêncio): janela longa sem fala faz o Whisper inventar texto
    voz = fa.suavizar(db, 1) > L.silencio
    pedacos = []
    for t0, t1 in bs:
        if t1 - t0 <= 8:
            pedacos.append([t0, t1])
            continue
        i, i1 = int(t0 / fa.PASSO), min(int(t1 / fa.PASSO), len(voz))
        while i < i1:
            if voz[i]:
                j = i
                while j < i1 and voz[j:j + 50].any():   # pausa de até 0,5 s fica no mesmo bloco
                    j += 1
                if (j - i) * fa.PASSO >= 0.25:
                    pedacos.append([max(t0, i * fa.PASSO - 0.3), min(t1, j * fa.PASSO + 0.3)])
                i = j
            i += 1
    novos = []
    for t0, t1 in pedacos:
        # contexto de 1 s em volta (palavras dele são descartadas): o Whisper erra menos com a frase inteira
        c0, c1 = (max(0.0, t0 - 1.0), t1 + 1.0) if t1 - t0 <= 8 else (t0, t1)
        segs, _ = m.transcribe(x[int(c0 * 16000):int(c1 * 16000)], language="pt", vad_filter=False,
                               word_timestamps=True, condition_on_previous_text=False, beam_size=5)
        ws = [{"start": round(c0 + w.start, 2), "end": round(c0 + w.end, 2), "word": w.word, "p": round(w.probability, 3)}
              for s in segs for w in (s.words or []) if w.word.strip()]
        ws = [w for w in ws if t0 <= (w["start"] + w["end"]) / 2 <= t1]
        novos.append((t0, t1, ws))
        print(f"  {t0:8.2f}-{t1:8.2f}: {' '.join(w['word'].strip() for w in ws)}", flush=True)
    # troca: palavras antigas dentro dos buracos saem; as novas entram como segmentos próprios
    segs_out = []
    for s in d["segments"]:
        # palavra antiga que ENCOSTA em um pedaço retranscrito sai (senão fica dobrada: "interagir interagir")
        ws = [w for w in s.get("words", []) if not any(w["start"] < t1 and w["end"] > t0 for t0, t1, _ in novos)]
        if ws:
            segs_out.append({**s, "start": ws[0]["start"], "end": ws[-1]["end"],
                             "text": " ".join(w["word"].strip() for w in ws), "words": ws})
    for t0, t1, ws in novos:
        if ws:
            segs_out.append({"start": ws[0]["start"], "end": ws[-1]["end"], "text": " ".join(w["word"].strip() for w in ws),
                             "words": ws, "retranscrito": True})
    segs_out.sort(key=lambda s: s["start"])
    Path(a.saida).write_text(json.dumps({**d, "segments": segs_out}, ensure_ascii=False), encoding="utf-8")
    print("ok", a.saida)


if __name__ == "__main__":
    main()
