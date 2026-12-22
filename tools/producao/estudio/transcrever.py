"""Transcrição palavra por palavra (faster-whisper) de uma gravação de webcam, sem esconder repetições.

uso: transcrever.py <video> <saida_sem_extensao> [trilha=0] [roteiro.txt] [--pedacos]
--pedacos: corta o áudio nos silêncios (toda pausa >= 0,6 s abre um pedaço novo; máx. ~12 s) e transcreve cada um
(sem VAD). Com duas tentativas no mesmo pedaço, o Whisper "resume" a repetição (ex.: "Destruiu seu veículo... Destruiu
seu veículo no GTA" virou uma frase só, com a palavra "no" durando 2,7 s). Em arquivo longo o
Whisper às vezes pula frases inteiras (retomadas!), com ou sem VAD; em pedaço curto não. Use para de-para e QA.
Gera <saida>.json (segmentos com palavras e tempos) e <saida>.txt.
O roteiro, se dado, entra só como vocabulário (nomes próprios e termos em inglês), para a grafia sair certa.
Sem no_repeat_ngram e sem condicionar no texto anterior: as tentativas repetidas aparecem todas.
"""
import json, re, subprocess, sys
import numpy as np
from faster_whisper import WhisperModel

FF = r"C:\Users\duhpl\AppData\Local\Microsoft\WinGet\Packages\yt-dlp.FFmpeg_Microsoft.Winget.Source_8wekyb3d8bbwe\ffmpeg-N-127043-g5a54fcf75e-win64-gpl\bin\ffmpeg.exe"

video, out = sys.argv[1], sys.argv[2]
trilha = int(sys.argv[3]) if len(sys.argv) > 3 else 0
PEDACOS = "--pedacos" in sys.argv
sys.argv = [a for a in sys.argv if a != "--pedacos"]
vocab = "GTA VI, Scooter Bros, Premium, snorkel, nitro, NPC, Snapmatic, Brief, touchpad, Options, R1, L2, R3, respawn, stamina."
if len(sys.argv) > 4:
    txt = open(sys.argv[4], encoding="utf-8").read()
    termos = sorted(set(re.findall(r"\b(?:[A-Z][a-zA-Z0-9]+(?:\s[A-Z][a-zA-Z0-9]+)*)\b", txt)))
    vocab = "Dicas de GTA VI: " + ", ".join(t for t in termos if len(t) > 1)[:600]
raw = subprocess.run([FF, "-v", "error", "-i", video, "-map", f"0:a:{trilha}", "-vn", "-ac", "1", "-ar", "16000",
                      "-f", "s16le", "-"], capture_output=True, check=True).stdout
audio = np.frombuffer(raw, np.int16).astype(np.float32) / 32768.0
model = WhisperModel("medium", device="cpu", compute_type="int8", cpu_threads=8)
SR = 16000


def pedacos(audio, max_s=12.0, gate_db=-58.0):
    """Trechos com voz (gate em -58 dB a cada 10 ms), agrupados em pedaços de até max_s, cortados só em silêncio."""
    h = SR // 100
    n = len(audio) // h
    rms = np.sqrt(np.mean(audio[:n * h].reshape(n, h) ** 2, axis=1) + 1e-12)
    voz = 20 * np.log10(rms) > gate_db
    falas, i = [], 0
    while i < n:
        if voz[i]:
            j = i
            while j < n and (voz[j] or voz[j:j + 25].any()):  # pausa < 0,25 s não separa
                j += 1
            falas.append([i / 100, j / 100]); i = j
        else:
            i += 1
    out = []
    for a, b in falas:
        if b - a < 0.08:
            continue
        if out and b - out[-1][0] <= max_s and a - out[-1][1] < 0.6:  # pausa >= 0,6 s = bloco novo (retomada)
            out[-1][1] = b
        else:
            out.append([a, b])
    return [[max(0, a - 0.2), b + 0.2] for a, b in out]


def transcrever(trecho, offset):
    segs, _ = model.transcribe(trecho, language="pt", vad_filter=not PEDACOS, word_timestamps=True,
                               condition_on_previous_text=False, initial_prompt=vocab,
                               vad_parameters={"min_silence_duration_ms": 350})
    return [{"start": round(s.start + offset, 2), "end": round(s.end + offset, 2), "text": s.text.strip(),
             "words": [[round(w.start + offset, 2), round(w.end + offset, 2), w.word.strip(), round(w.probability, 3)]
                       for w in (s.words or [])]} for s in segs]


res = []
if PEDACOS:
    for a, b in pedacos(audio):
        res += transcrever(audio[int(a * SR):int(b * SR)], a)
else:
    res = transcrever(audio, 0.0)
with open(out + ".txt", "w", encoding="utf-8") as f:
    for s in res:
        f.write(f"[{s['start']:8.2f}-{s['end']:8.2f}] {s['text']}\n")
json.dump(res, open(out + ".json", "w", encoding="utf-8"), ensure_ascii=False)
print("ok", len(res))
