"""QA pós-edição: transcreve de novo o vídeo JÁ RENDERIZADO e procura duplicações, cortes ruins e divergências do roteiro.

uso: qa_edicao.py <jobs.json> <saida_sem_extensao>
jobs.json: lista de {"nome", "video", "trabalho" (pasta com cortes.json e cena_*.mp4), "fonte" (transcrição da gravação
bruta, .json do transcrever.py --pedacos), "gravacao" (vídeo da webcam bruta, para o nível da voz nos cortes),
"roteiro" (texto da seção)}.

Três olhares independentes, todos com timestamps do vídeo final:
1. transcrição nova do áudio final (Whisper medium, sem VAD, sem condicionar no texto anterior, sem roteiro no prompt);
2. reconstrução do texto a partir dos pontos de corte (palavras da gravação bruta que caem dentro de cada trecho):
   pega trecho sobreposto, palavra cortada no meio e tentativa repetida emendada;
3. transcrição bloco a bloco dos trechos usados (cada fala entre silêncios, sozinha): pega a repetição que o Whisper
   "resume" quando ouve as duas tentativas juntas;
4. comparação com o roteiro, que é só referência (adaptação com o mesmo sentido não é erro).
Gera <saida>.json (achados por vídeo) e <saida>.txt (relatório com tabela).
"""
import difflib, json, re, subprocess, sys
from pathlib import Path
import numpy as np

sys.path.insert(0, str(Path(__file__).parent))
from alinhar import norm, tokens, equivalentes, EQUIV  # mesmas regras de equivalência do de-para
import fala_audio as fa


def igual(a, b):
    """Mesma palavra (ou flexão equivalente). Sem a regra 'dois termos em inglês são iguais' do de-para,
    que aqui faria 'GTA VI' e 'L2 ... R1' parecerem repetição."""
    return a == b or any(a in e and b in e for e in EQUIV)

FF = r"C:\Users\duhpl\AppData\Local\Microsoft\WinGet\Packages\yt-dlp.FFmpeg_Microsoft.Winget.Source_8wekyb3d8bbwe\ffmpeg-N-127043-g5a54fcf75e-win64-gpl\bin\ffmpeg.exe"
FP = FF.replace("ffmpeg.exe", "ffprobe.exe")
PERTO_CORTE = 0.8   # s: achado a menos disso de um corte é suspeito de ser da edição
# repetições que são normais na fala em português (não contam como duplicação sozinhas)
NATURAIS = {("e", "e"), ("ne", "ne")}


def dur(p):
    r = subprocess.run([FP, "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", str(p)],
                       capture_output=True, text=True, check=True)
    return float(r.stdout.strip())


def fmt(t):
    return f"{int(t // 60):02d}:{t % 60:05.2f}"


def transcrever(model, video):
    raw = subprocess.run([FF, "-v", "error", "-i", str(video), "-map", "0:a:0", "-vn", "-ac", "1", "-ar", "16000",
                          "-f", "s16le", "-"], capture_output=True, check=True).stdout
    audio = np.frombuffer(raw, np.int16).astype(np.float32) / 32768.0
    segs, _ = model.transcribe(audio, language="pt", vad_filter=False, word_timestamps=True,
                               condition_on_previous_text=False, beam_size=5,
                               initial_prompt="GTA VI, NPC, Scooter Bros, Premium, snorkel, nitro, R1, L2, R3.")
    return [[round(w.start, 2), round(w.end, 2), w.word.strip(), round(w.probability, 3)]
            for s in segs for w in (s.words or []) if w.word.strip()]


def mapa_cortes(trabalho):
    """Trechos da gravação bruta com o tempo em que entram no vídeo final, e os instantes de corte no final."""
    cenas = json.loads((Path(trabalho) / "cortes.json").read_text(encoding="utf-8"))
    if isinstance(cenas, dict):
        cenas = cenas["cenas"]
    off, trechos, cortes = 0.0, [], []
    for c in cenas:
        t = off
        for a, b, _ in c["trechos"]:
            trechos.append({"cena": c["nome"], "a": a, "b": b, "f0": t, "f1": t + (b - a), "arq": _,
                            "modo": c.get("modo")})
            t += b - a
            cortes.append(round(t, 2))
        off += dur(Path(trabalho) / f"cena_{c['cena']:03d}.mp4")
    return trechos, cortes[:-1], off


def reconstruir(trechos, fonte, voz_em=None):
    """Palavras da gravação bruta que o vídeo final contém, no tempo do final; marca palavra cortada no meio."""
    pal = palavras_fonte(fonte)
    out, cortadas = [], []
    for k, tr in enumerate(trechos):
        for w in pal:
            ini, fim = w[0], w[1]
            dentro = min(fim, tr["b"]) - max(ini, tr["a"])
            if dentro <= 0:
                continue
            frac = dentro / max(fim - ini, 0.01)
            tf = tr["f0"] + max(ini, tr["a"]) - tr["a"]
            # palavra conta como "esperada" se boa parte dela está no trecho (o tempo do Whisper erra, e o corte pela
            # forma de onda pode entrar depois do começo marcado)
            if voz_em is not None:
                # decide pelo SOM: a parte da palavra que tem voz caiu dentro do trecho? (o tempo do Whisper erra)
                total = voz_em(ini, fim)
                entra = voz_em(max(ini, tr["a"]), min(fim, tr["b"]))
                ok = entra >= 0.03 and (total <= 0 or entra > 0.6 * total)
            else:
                ok = frac >= 0.5
            if ok:
                out.append([round(tf, 2), w[2], k])
            if 0.08 < frac < 0.85 and (fim - ini) > 0.15:
                lado = "início" if ini < tr["a"] else "final"
                cortadas.append({"t": round(tf, 2), "palavra": w[2], "lado": lado, "fica": round(frac, 2)})
    cortadas = []  # os tempos de palavra do Whisper não bastam para isso: ver corte_na_voz (acústico)
    sobrepostos = []
    for k in range(1, len(trechos)):
        p, q = trechos[k - 1], trechos[k]
        if q["a"] < p["b"] - 0.02 and q["b"] > p["a"]:
            sobrepostos.append({"t": round(q["f0"], 2), "sobra": round(p["b"] - q["a"], 2)})
    return out, cortadas, sobrepostos


def palavras_fonte(fonte):
    """[[ini, fim, palavra], ...] de qualquer formato de transcrição (lista de segmentos ou {"segments": ...})."""
    segs = fonte["segments"] if isinstance(fonte, dict) else fonte
    out = []
    for s in segs:
        for w in s.get("words") or []:
            out.append([w["start"], w["end"], w["word"].strip()] if isinstance(w, dict) else list(w[:3]))
    return out


def audio_voz(video, trilha=0):
    raw = subprocess.run([FF, "-v", "error", "-i", str(video), "-map", f"0:a:{trilha}", "-vn", "-ac", "1", "-ar", "16000",
                          "-f", "s16le", "-"], capture_output=True, check=True).stdout
    return np.frombuffer(raw, np.int16).astype(np.float32) / 32768.0


def corte_na_voz(trechos, voz, gate_db=-50.0, jan=0.04, fala=-45.0):
    """Corte que caiu com a voz soando (fora do silêncio do gate): palavra ou respiração cortada no meio.
    Mede o nível logo ANTES do início e logo DEPOIS do fim de cada trecho na gravação bruta."""
    db = lambda a, b: 20 * np.log10(np.sqrt(np.mean(voz[max(0, int(a * 16000)):int(b * 16000)] ** 2) + 1e-12))
    out = []
    for k, tr in enumerate(trechos):
        # emenda contínua (o trecho seguinte começa onde este acaba na gravação) não é corte audível
        # contínuo = o próximo trecho começa onde este acaba E na mesma cena (troca de cena é corte visível)
        cont_antes = k > 0 and abs(tr["a"] - trechos[k - 1]["b"]) < 0.03 and trechos[k - 1]["cena"] == tr["cena"]
        cont_depois = (k + 1 < len(trechos) and abs(trechos[k + 1]["a"] - tr["b"]) < 0.03
                       and trechos[k + 1]["cena"] == tr["cena"])
        antes, depois = db(tr["a"] - jan, tr["a"]), db(tr["b"], tr["b"] + jan)
        if antes > gate_db and not cont_antes:
            out.append({"t": round(tr["f0"], 2), "lado": "início", "nivel_db": round(float(antes), 1)})
        # corte colado no começo da PRÓXIMA palavra: a boca se mexe ~0,1-0,2 s antes do som, então um corte a menos de
        # 0,12 s do próximo som mostra você armando a palavra (mesmo sem som dela no vídeo)
        if not cont_depois:
            for q in range(30):
                t_ = tr["b"] + q / 100
                if db(t_, t_ + 0.01) > fala:
                    # só importa com o rosto na tela (cena "cam"); com gameplay por cima a boca não aparece
                    if q / 100 < 0.12 and db(tr["b"] - 0.12, tr["b"]) < fala and tr.get("modo") in ("cam", None):
                        out.append({"t": round(tr["f1"], 2), "lado": f"final, a {q / 100:.2f} s da próxima palavra (boca já se mexendo)",
                                    "nivel_db": round(float(db(t_, t_ + 0.01)), 1)})
                    break
        if depois > gate_db and not cont_depois:
            out.append({"t": round(tr["f1"], 2), "lado": "final", "nivel_db": round(float(depois), 1)})
    return out


def blocos_de_voz(trechos, voz, model, gate_db=-50.0, pausa=0.35):
    """TERCEIRO OLHAR: cada bloco de voz (separado por silêncio) dos trechos usados é transcrito SOZINHO.
    Com duas tentativas no mesmo áudio, o Whisper costuma "resumir" a repetição — tanto na transcrição do vídeo final
    quanto na da gravação (ex.: "Destruiu seu veículo... Destruiu seu veículo no GTA" saiu como uma frase só, com a
    palavra "no" durando 2,7 s). Bloco a bloco ele não tem como juntar. Devolve [[t_final, palavra, duração], ...]."""
    out = []
    for tr in trechos:
        a, b = tr["a"], tr["b"]
        seg = voz[int(a * 16000):int(b * 16000)]
        n = len(seg) // 160
        if n == 0:
            continue
        db = 20 * np.log10(np.sqrt(np.mean(seg[:n * 160].reshape(n, 160) ** 2, axis=1)) + 1e-9)
        v = db > gate_db
        blocos, i, gap = [], 0, int(pausa * 100)
        while i < n:
            if v[i]:
                j = i
                while j < n and (v[j] or v[j:j + gap].any()):
                    j += 1
                if j - i >= 15:
                    blocos.append((i, j))
                i = j
            else:
                i += 1
        for i, j in blocos:
            i0 = max(0, i * 160 - 1600)
            x = seg[i0:j * 160 + 1600]
            segs, _ = model.transcribe(x, language="pt", vad_filter=False, word_timestamps=True,
                                       condition_on_previous_text=False, beam_size=5)
            for sg in segs:
                for w in (sg.words or []):
                    if w.word.strip():
                        out.append([round(tr["f0"] + i0 / 16000 + w.start, 2), w.word.strip(), round(w.end - w.start, 2)])
    return out


def silencios(trechos, voz, limite=0.55, inicio=0.2, gate_db=-45.0, bloco_min=0.08, demo_cenas=()):
    """Pausas que denunciam corte, medidas na VOZ ISOLADA levada para o tempo do vídeo final (13/12/2026):
    - DENTRO de cada trecho (entre blocos de voz; antes só via a 1ª e a última atividade);
    - na emenda entre trechos e na TROCA DE CENA (soma a sobra do trecho anterior com a entrada do seguinte; antes, na
      troca de cena, só a entrada era olhada);
    - respiração/clique (bloco de voz < bloco_min s) não conta como fala: pausa dividida por inspiração é vista inteira;
    - troca de cena depois de cena com "demo" (gameplay sem fala) é intencional e não entra.
    Também acusa começo de cena mudo por mais de 'inicio' s."""
    out, ant_fim, ant_cena = [], None, None
    for tr in trechos:
        seg = voz[int(tr["a"] * 16000):int(tr["b"] * 16000)]
        n = len(seg) // 160
        if n == 0:
            continue
        db = 20 * np.log10(np.sqrt(np.mean(seg[:n * 160].reshape(n, 160) ** 2, axis=1)) + 1e-9)
        v = db > gate_db
        blocos, i = [], 0
        while i < n:
            if v[i]:
                j = i
                while j < n and (v[j] or v[j:j + 6].any()):
                    j += 1
                if (j - i) / 100 >= bloco_min:
                    blocos.append((i / 100, j / 100))
                i = j
            else:
                i += 1
        if not blocos:
            continue
        if tr["cena"] != ant_cena and blocos[0][0] > inicio:
            out.append({"t": round(tr["f0"], 2), "dur": round(blocos[0][0], 2), "tipo": "começo de cena mudo"})
        for k, (b0, b1) in enumerate(blocos):
            on = tr["f0"] + b0
            if ant_fim is not None and on - ant_fim > limite:
                if k > 0:
                    tipo = "pausa dentro do trecho"
                elif tr["cena"] != ant_cena:
                    tipo = None if ant_cena in demo_cenas else "pausa na troca de cena"
                else:
                    tipo = "pausa na emenda entre trechos"
                if tipo:
                    out.append({"t": round(ant_fim, 2), "dur": round(on - ant_fim, 2), "tipo": tipo})
            ant_fim = tr["f0"] + b1
        ant_cena = tr["cena"]
    return out


def esticadas(pal, limite=1.2):
    """Palavra que "dura" demais na transcrição = sinal de retomada escondida dentro dela."""
    return [{"t": w[0], "palavra": w[2], "dur": round(w[1] - w[0], 2)} for w in pal if w[1] - w[0] > limite]


def perto(t, cortes):
    return bool(min((abs(t - c) for c in cortes), default=99) <= PERTO_CORTE)


def no_roteiro(seq, rot_toks):
    """A sequência aparece repetida no próprio roteiro? (aí a repetição é intencional)"""
    n = len(seq)
    vezes = sum(1 for i in range(len(rot_toks) - n + 1) if all(igual(a, b) for a, b in zip(seq, rot_toks[i:i + n])))
    return vezes >= 2


def duplicacoes(pal, cortes, rot_toks, origem):
    """pal: [[t, palavra, ...]]. Procura palavra dobrada, trecho repetido, recomeço de palavra e frase repetida."""
    toks = [norm(w[1]) for w in pal]
    ach = []

    def add(i, j, tipo, ouvido, extra=""):
        t0 = pal[i][0]
        corte = perto(t0, cortes) or perto(pal[min(j, len(pal) - 1)][0], cortes)
        ach.append({"t": t0, "t1": pal[min(j, len(pal) - 1)][0], "tipo": tipo, "ouvido": ouvido, "perto_corte": bool(corte),
                    "origem": origem, "obs": extra})

    # 1) n-grama repetido em seguida (n = 1..6), com até 2 palavras no meio
    marc = set()
    for n in range(6, 0, -1):
        for i in range(len(toks) - n):
            if i in marc:
                continue
            a = toks[i:i + n]
            if not all(a):
                continue
            for gap in range(0, 3 if n > 1 else 1):
                j = i + n + gap
                b = toks[j:j + n]
                if len(b) < n or not all(igual(x, y) for x, y in zip(a, b)):
                    continue
                if n == 1 and (a[0], b[0]) in NATURAIS:
                    continue
                if n <= 2 and len("".join(a)) <= 2 and not perto(pal[j][0], cortes):
                    continue  # "o o", "a a" longe de corte: hesitação natural, não edição
                intencional = no_roteiro(a + toks[i + n:j] + b, rot_toks) or (n >= 2 and no_roteiro(a, rot_toks)
                                                                              and toks[i + n:j] == [])
                ouvido = " ".join(w[1] for w in pal[max(0, i - 2):j + n + 2])
                tipo = "palavra duplicada" if n == 1 else "trecho repetido"
                add(i, j + n - 1, tipo, ouvido, "repetição existe no roteiro" if intencional else "")
                marc.update(range(i, j + n))
                break
    # 2) recomeço: pedaço de palavra seguido da palavra inteira ("encon... encontrar")
    for i in range(len(toks) - 1):
        for j in (i + 1, i + 2):
            if j < len(toks) and 2 <= len(toks[i]) < len(toks[j]) and toks[j].startswith(toks[i]) and len(toks[i]) >= 3:
                add(i, j, "palavra incompleta/recomeço", " ".join(w[1] for w in pal[max(0, i - 2):j + 3]))
    # 3) frase repetida parcial (5 palavras parecidas a até 25 palavras de distância)
    for i in range(len(toks) - 5):
        a = toks[i:i + 5]
        for j in range(i + 5, min(len(toks) - 4, i + 30)):
            b = toks[j:j + 5]
            if difflib.SequenceMatcher(None, a, b, autojunk=False).ratio() >= 0.8:
                if any(abs(x["t"] - pal[i][0]) < 1.5 and x["tipo"] != "frase repetida" for x in ach):
                    break
                if no_roteiro(a, rot_toks) or no_roteiro(b, rot_toks):
                    break
                add(i, j + 4, "frase repetida", f"\"{' '.join(w[1] for w in pal[i:i + 5])}\" … \"{' '.join(w[1] for w in pal[j:j + 5])}\"")
                break
    return ach


def contra_roteiro(final, rot):
    ref = tokens(rot)
    hyp = [norm(w[2]) for w in final]
    sm = difflib.SequenceMatcher(None, ref, hyp, autojunk=False)
    rr = re.split(r"[\s\-–—/]+", rot)
    out = []
    for op, a0, a1, b0, b1 in sm.get_opcodes():
        if op == "equal":
            continue
        r_, h_ = ref[a0:a1], hyp[b0:b1]
        if op == "replace" and len(r_) == len(h_) and all(equivalentes(x, y) for x, y in zip(r_, h_)):
            continue
        t = final[min(b0, len(final) - 1)][0] if final else 0
        out.append({"t": t, "op": {"replace": "trocou", "delete": "faltou", "insert": "sobrou"}[op],
                    "roteiro": " ".join(rr[a0:a1]) if a1 <= len(rr) else " ".join(r_),
                    "falado": " ".join(w[2] for w in final[b0:b1]), "n": max(len(r_), len(h_))})
    return out, round(sm.ratio(), 3)


# ------------------------------------------------------------------ checagens novas (10/12/2026, Assalto reprovado)
def acustico(trechos, gravacao, trilha, fonte):
    """Régua do fala_audio no ÁUDIO ORIGINAL de cada trecho: palavra atravessando o corte, corte em som alto e voz que
    continua logo depois do fim (palavra cortada mesmo quando o Whisper acha que acabou). Limiares da própria gravação."""
    db = fa.nivel_db(gravacao, trilha)
    L = fa.limiares(gravacao, trilha)
    pal = [{"w": w[2], "start": w[0], "end": w[1]} for w in palavras_fonte(fonte)]
    out = []
    for k, tr in enumerate(trechos):
        cont_antes = k > 0 and abs(tr["a"] - trechos[k - 1]["b"]) < 0.03
        cont_depois = k + 1 < len(trechos) and abs(trechos[k + 1]["a"] - tr["b"]) < 0.03
        for pr in fa.analisar_corte(db, L, pal, tr["a"], tr["b"]):
            lado_ini = pr.get("lado") == "início"
            if (lado_ini and cont_antes) or (not lado_ini and cont_depois):
                continue
            t = tr["f0"] if lado_ini else tr["f1"]
            out.append({**pr, "t_final": round(t, 2)})
    return out, L


def soltas(trechos, rec):
    """Trecho com 1–2 palavras e sem continuidade com os vizinhos na gravação = palavra solta (sobra de tentativa)."""
    out = []
    for k, tr in enumerate(trechos):
        ws = [w for w in rec if w[2] == k]
        if not 0 < len(ws) <= 2:
            continue
        junto = (k > 0 and abs(tr["a"] - trechos[k - 1]["b"]) < 0.3) or \
                (k + 1 < len(trechos) and abs(trechos[k + 1]["a"] - tr["b"]) < 0.3)
        if not junto:
            out.append({"t": round(tr["f0"], 2), "palavras": " ".join(w[1] for w in ws)})
    return out


def esperado_x_ouvido(rec, final, cortes):
    """Compara o texto ESPERADO (palavras da gravação dentro dos cortes) com o OUVIDO no vídeo final. Só conta perto
    de corte (longe dele a diferença é ruído do Whisper): palavra faltando = cortada; sobrando = sobra/repetição."""
    a = [norm(w[1]) for w in rec]
    b = [norm(w[2]) for w in final]
    out = []
    for op, a0, a1, b0, b1 in difflib.SequenceMatcher(None, a, b, autojunk=False).get_opcodes():
        if op == "equal":
            continue
        ra, hb = a[a0:a1], b[b0:b1]
        if op == "replace" and len(ra) == len(hb) and all(equivalentes(x, y) or
                                                          difflib.SequenceMatcher(None, x, y).ratio() >= 0.6
                                                          for x, y in zip(ra, hb)):
            continue  # mesma palavra com grafia diferente do Whisper
        t = final[min(b0, len(final) - 1)][0] if final else 0
        if not perto(t, cortes) or max(len(ra), len(hb)) > 4:
            continue
        out.append({"t": t, "op": {"replace": "trocou", "delete": "faltou", "insert": "sobrou"}[op],
                    "esperado": " ".join(w[1] for w in rec[a0:a1]), "ouvido": " ".join(w[2] for w in final[b0:b1])})
    return out


def estalos(video, cortes, limite=8.0):
    """Estalo na emenda: salto de amostra muito maior que o normal em volta do corte, no áudio FINAL."""
    x = audio_voz(video, 0)
    out = []
    for c in cortes:
        i = int(c * 16000)
        perto_ = np.abs(np.diff(x[max(0, i - 80):i + 80]))
        volta = np.abs(np.diff(x[max(0, i - 1600):i + 1600]))
        if len(perto_) and len(volta) and np.median(volta) > 0:
            r = float(perto_.max() / (np.percentile(volta, 95) + 1e-6))
            if r > limite:
                out.append({"t": round(c, 2), "razao": round(r, 1)})
    return out


def _duracoes(arq):
    r = subprocess.run([FP, "-v", "error", "-show_entries", "stream=codec_type,duration", "-of", "csv=p=0", str(arq)],
                       capture_output=True, text=True).stdout.split()
    d = {}
    for linha in r:
        tipo, _, v = linha.partition(",")
        try:
            d.setdefault(tipo, float(v))
        except ValueError:
            pass
    return d


def sincronia(video, trabalho=None):
    """Áudio x vídeo CENA A CENA (o concat junta as cenas pelo maior dos dois, então só uma cena desalinhada
    desloca a fala da boca); no arquivo final, só a sobra do fim (AAC/loudnorm sempre sobram alguns ms)."""
    out = []
    if trabalho:
        cenas = json.loads((Path(trabalho) / "cortes.json").read_text(encoding="utf-8"))
        cenas = cenas["cenas"] if isinstance(cenas, dict) else cenas
        t = 0.0
        for c in cenas:
            d = _duracoes(Path(trabalho) / f"cena_{c['cena']:03d}.mp4")
            if "video" in d and "audio" in d and abs(d["video"] - d["audio"]) > 0.04:
                out.append({"t": round(t, 2), "video": d["video"], "audio": d["audio"], "cena": c["nome"]})
            t += max(d.values()) if d else 0
    d = _duracoes(video)
    if "video" in d and "audio" in d and abs(d["video"] - d["audio"]) > 0.3:
        out.append({"t": 0.0, "video": d["video"], "audio": d["audio"], "cena": "arquivo final"})
    return out


SEV = {"alta": 0, "média": 1, "baixa": 2}


def classificar(r):
    """Achados do vídeo em linhas de tabela: tempo, problema, ouvido, tipo, gravidade, recomendação."""
    L = []
    vistos = []
    for a in sorted(r["dup_final"] + r["dup_cortes"] + r.get("dup_blocos", []), key=lambda a: a["t"]):
        if any(abs(a["t"] - v) < 3.0 for v in vistos):
            continue  # mesma duplicação vista pelos dois olhares ou por janelas vizinhas
        vistos.append(a["t"])
        i0 = next((k for k, w in enumerate(r.get("palavras", [])) if w[0] >= a["t"] - 0.01), None)
        j0 = next((k for k, w in enumerate(r.get("palavras", [])) if w[0] >= a["t1"] - 0.01), None)
        segue_igual = True
        if i0 is not None and j0 is not None:
            pw = r["palavras"]
            depois = lambda k: [norm(w[2]) for w in pw[k + 1:k + 4]]
            segue_igual = difflib.SequenceMatcher(None, depois(i0), depois(j0)).ratio() >= 0.6
        if a["tipo"] == "frase repetida" and a["t1"] - a["t"] > 3 and (not a["perto_corte"] or not segue_igual):
            L.append((a["t"], a["t1"], a["tipo"], a["ouvido"], "expressão repetida em frases diferentes", "média",
                      "Ouvir; trocar uma das falas se incomodar"))
            continue
        if a["obs"]:
            L.append((a["t"], a["t1"], a["tipo"], a["ouvido"], "repetição do roteiro (intencional)", "baixa", "Manter"))
        elif a["tipo"] in ("trecho repetido", "frase repetida") and not any(a["t"] - 0.3 < c < a["t1"] + 0.3
                                                                          for c in r["cortes"]):
            # sem corte nenhum entre as duas ocorrências: é a mesma tomada contínua (fala dele, não emenda)
            L.append((a["t"], a["t1"], a["tipo"], a["ouvido"], "repetição dentro da mesma tomada (sem corte)", "média",
                      "Ouvir; é a fala original"))
        elif a["tipo"] in ("trecho repetido", "frase repetida", "palavra incompleta/recomeço"):
            tipo = "duplicação por corte (tentativas emendadas)" if a["perto_corte"] else "possível duplicação"
            L.append((a["t"], a["t1"], a["tipo"], a["ouvido"], tipo, "alta", "Remover a tentativa repetida/incompleta"))
        else:
            tipo = "erro de corte" if a["perto_corte"] else "repetição (verificar se natural)"
            L.append((a["t"], a["t1"], a["tipo"], a["ouvido"], tipo, "alta" if a["perto_corte"] else "média",
                      "Remover uma ocorrência" if a["perto_corte"] else "Ouvir e decidir"))
    for z in r.get("silencios", []):
        L.append((z["t"], z["t"] + z["dur"], f"{z['tipo']} ({z['dur']} s)", "", "pausa que denuncia o corte", "média",
                  "Encurtar a pausa (entrar mais perto da fala)"))
    for e in r.get("esticadas", []):
        L.append((e["t"], e["t"] + e["dur"], f"palavra \"{e['palavra']}\" dura {e['dur']} s na transcrição", "",
                  "possível retomada escondida", "média", "Ouvir; conferir o bloco de voz"))
    for c in r["cortadas"]:
        if "próxima palavra" in c["lado"]:
            L.append((c["t"], c["t"], f"corte colado na próxima palavra ({c['lado']})", "",
                      "palavra seguinte invadindo o corte", "alta", "Cortar logo depois do fim da palavra anterior"))
            continue
        L.append((c["t"], c["t"], f"corte com voz soando ({c['lado']} do trecho, {c['nivel_db']} dB)", "",
                  "corte abrupto", "média", "Ajustar ponto de corte para o silêncio"))
    for s_ in r["sobrepostos"]:
        L.append((s_["t"], s_["t"], f"áudio sobreposto ({s_['sobra']} s repetidos)", "", "duplicação por corte", "alta",
                  "Tirar a sobreposição"))
    for d in r["divergencias"]:
        if d["op"] == "faltou" and d["n"] >= 2:
            L.append((d["t"], d["t"], "falta trecho do roteiro", f"roteiro: \"{d['roteiro']}\"", "divergência do roteiro",
                      "média", "Conferir se a informação faz falta"))
        elif d["n"] >= 3:
            L.append((d["t"], d["t"], "fala diferente do roteiro",
                      f"roteiro: \"{d['roteiro']}\" / ouvido: \"{d['falado']}\"", "divergência do roteiro", "baixa",
                      "Manter se o sentido é o mesmo"))
    for c in r.get("acustico", []):
        nome = {"palavra_cortada": f"palavra \"{c.get('palavra', '')}\" cortada no {c.get('lado', '')} do trecho",
                "corte_em_som": f"corte com voz soando ({c.get('lado', '')}, {c.get('db')} dB)",
                "voz_continua_apos_corte": f"a voz continua depois do corte (\"{c.get('palavra', '')}\" cortada)"}[c["tipo"]]
        L.append((c["t_final"], c["t_final"], nome, "", "erro de corte (áudio original)", "alta",
                  "Recortar no fim/começo real da palavra"))
    for z in r.get("soltas", []):
        L.append((z["t"], z["t"], f"palavra solta \"{z['palavras']}\"", "", "sobra de tentativa descartada", "alta",
                  "Tirar o trecho ou juntar à frase completa"))
    for d in r.get("esperado_ouvido", []):
        sev = "alta" if d["op"] in ("faltou", "sobrou") else "média"
        if d["op"] == "sobrou" and len(norm(d["ouvido"])) <= 2:
            sev = "média"  # "E"/"O" a mais: muitas vezes é o Whisper da gravação que não marcou a palavra
        L.append((d["t"], d["t"], f"perto do corte {d['op']}: esperado \"{d['esperado']}\"", f"ouvido: \"{d['ouvido']}\"",
                  "palavra cortada/sobrando na emenda", sev, "Conferir a emenda no áudio original"))
    for e in r.get("estalos", []):
        L.append((e["t"], e["t"], f"estalo na emenda (x{e['razao']})", "", "ruído de transição", "média", "Microfade"))
    for s_ in r.get("sincronia", []):
        L.append((s_["t"], s_["t"], f"{s_['cena']}: áudio {s_['audio']:.2f} s x vídeo {s_['video']:.2f} s", "", "dessincronia", "alta",
                  "Conferir o concat das cenas"))
    return sorted(L, key=lambda x: (x[0], SEV[x[5]]))


def relatorio(todos):
    out = []
    for r in todos:
        L = classificar(r)
        n_alta = sum(1 for x in L if x[5] == "alta")
        out.append(f"\n{'=' * 100}\n{r['nome']}  ·  {fmt(r['duracao'])}  ·  {len(r['cortes'])} cortes  ·  "
                   f"semelhança com o roteiro {r['similaridade_roteiro']:.0%}  ·  problemas graves: {n_alta}")
        out.append(f"Ouvido no vídeo final: {r['transcricao']}")
        if not L:
            out.append("Nenhum problema encontrado.")
            continue
        out.append("| Timestamp | Problema | O que foi ouvido | Tipo | Gravidade | Correção sugerida |")
        out.append("|---|---|---|---|---|---|")
        for t0, t1, prob, ouv, tipo, sev, rec in L:
            ts = fmt(t0) if t1 - t0 < 0.3 else f"{fmt(t0)}–{fmt(t1)}"
            out.append(f"| {ts} | {prob} | {ouv} | {tipo} | {sev} | {rec} |")
    return "\n".join(out)


def main():
    from faster_whisper import WhisperModel
    jobs = json.load(open(sys.argv[1], encoding="utf-8"))
    saida = sys.argv[2]
    if Path(saida + ".json").resolve() == Path(sys.argv[1]).resolve():
        raise SystemExit("a saída <saida>.json sobrescreveria o jobs.json: use outro nome de saída")
    cache = Path(saida + "_transcricoes")
    cache.mkdir(parents=True, exist_ok=True)
    model, vozes, todos = None, {}, []
    for jb in jobs:
        st = Path(jb["video"]).stat()
        cj = cache / f"{jb['nome']}_{st.st_size}_{int(st.st_mtime)}.json"  # re-render = transcrição nova
        if cj.exists():
            final = json.loads(cj.read_text(encoding="utf-8"))
        else:
            model = model or WhisperModel("medium", device="cpu", compute_type="int8", cpu_threads=8)
            final = transcrever(model, jb["video"])
            cj.write_text(json.dumps(final, ensure_ascii=False), encoding="utf-8")
        trechos, cortes, total = mapa_cortes(jb["trabalho"])
        fonte = json.load(open(jb["fonte"], encoding="utf-8"))
        voz_em = None
        if jb.get("gravacao"):
            _db = fa.nivel_db(jb["gravacao"], jb.get("trilha", 0))
            _L = fa.limiares(jb["gravacao"], jb.get("trilha", 0))
            _fala = _L.silencio + 0.5 * (_L.voz - _L.silencio)  # voz de verdade (respiração/cauda fraca não conta)
            voz_em = lambda t0, t1: float((_db[int(t0 * 100):max(int(t0 * 100), int(t1 * 100))] > _fala).sum()) / 100
        rec, _, sobrep = reconstruir(trechos, fonte, voz_em)
        trilha = jb.get("trilha", 0)
        ac, L = ([], None)
        if jb.get("gravacao"):
            vozes.setdefault(jb["gravacao"], audio_voz(jb["gravacao"], trilha))
            ac, L = acustico(trechos, jb["gravacao"], trilha, fonte)
        gate = L.silencio if L else -50.0
        fala_db = (L.silencio + 0.5 * (L.voz - L.silencio)) if L else -45.0
        cortadas = corte_na_voz(trechos, vozes[jb["gravacao"]], gate_db=gate, fala=fala_db) if jb.get("gravacao") else []
        rot_toks = tokens(jb.get("roteiro") or "")
        dup_final = duplicacoes([[w[0], w[2]] for w in final], cortes, rot_toks, "transcrição nova")
        dup_rec = duplicacoes([[w[0], w[1]] for w in rec], cortes, rot_toks, "pontos de corte")
        blo = []
        if jb.get("gravacao"):
            model = model or WhisperModel("medium", device="cpu", compute_type="int8", cpu_threads=8)
            blo = blocos_de_voz(trechos, vozes[jb["gravacao"]], model, gate_db=gate)
        dup_blo = duplicacoes([[w[0], w[1]] for w in blo], cortes, rot_toks, "blocos de voz")
        roteiro = jb.get("roteiro") or " ".join(w[1] for w in rec)  # sem roteiro: o esperado é a própria fala escolhida
        div, sim = contra_roteiro(final, roteiro)
        todos.append({"nome": jb["nome"], "video": jb["video"], "duracao": round(total, 2), "cortes": cortes,
                      "similaridade_roteiro": sim, "transcricao": " ".join(w[2] for w in final),
                      "palavras": final, "dup_final": dup_final, "dup_cortes": dup_rec, "cortadas": cortadas,
                      "sobrepostos": sobrep, "divergencias": div, "dup_blocos": dup_blo,
                      "blocos": " ".join(w[1] for w in blo), "esticadas": esticadas(final),
                      "silencios": silencios(trechos, vozes[jb["gravacao"]], gate_db=fala_db, demo_cenas=jb.get("demo_cenas", ())) if jb.get("gravacao") else [],
                      "acustico": ac, "soltas": soltas(trechos, rec),
                      "esperado_ouvido": esperado_x_ouvido(rec, final, cortes),
                      "estalos": estalos(jb["video"], cortes), "sincronia": sincronia(jb["video"], jb["trabalho"])})
        graves = sum(1 for x in classificar(todos[-1]) if x[5] == "alta")
        print(jb["nome"], "graves:", graves, flush=True)
    json.dump(todos, open(saida + ".json", "w", encoding="utf-8"), ensure_ascii=False, indent=1)
    open(saida + ".txt", "w", encoding="utf-8").write(relatorio(todos))
    graves = sum(1 for r in todos for x in classificar(r) if x[5] == "alta")
    # não aprova vídeo com problema grave: código 1 para quem chama (render -> QA -> corrigir -> QA)
    sys.exit(1 if graves else 0)


if __name__ == "__main__":
    main()
