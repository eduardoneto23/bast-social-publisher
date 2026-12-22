"""Mede TODAS as pausas da voz na linha do tempo final de uma edição do Estúdio (montar.py).

Por que existe (verticais do glitch imortal, 13/12/2026): o QA antigo (`qa_edicao.silencios`) olhava só a primeira e a
última atividade de cada trecho e, na troca de cena, só a entrada — uma pausa de ~1 s no meio de um trecho, ou uma
emenda em que a sobra do trecho anterior + o respiro da cena + a entrada do seguinte se somam, passava sem aviso.

O que mede (voz isolada: trilha do microfone da gravação, levada para o tempo do vídeo final pelo cortes.json):
- blocos de voz em janelas de 10 ms com os limiares DA gravação (fala_audio.Limiares);
- respiração, clique e ruído baixo NÃO contam como fala (bloco curto e fraco sem palavra transcrita): uma pausa dividida
  por uma inspiração é medida inteira;
- o intervalo entre o fim audível de uma palavra e o começo audível da próxima, dentro do trecho, na emenda entre
  trechos e na troca de cena (aí soma o "demo"/respiro, que é intencional e vem marcado).

uso: pausas_fala.py <trabalho com cortes.json> [--min 0.35] [--json saida.json]
"""
from __future__ import annotations

import argparse
import json
import subprocess
import sys
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).parent))
import fala_audio as fa


def dur(p) -> float:
    r = subprocess.run(["ffprobe", "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", str(p)],
                       capture_output=True, text=True)
    return float(r.stdout.strip() or 0)


blocos_fala = fa.blocos_fala  # mesma régua do montar.py (ritmo_fala)


def palavra_em(pal, t, lado):
    """Palavra que termina perto de t (lado='antes') ou começa perto de t (lado='depois')."""
    if lado == "antes":
        c = [w for w in pal if w["start"] <= t + 0.05]
        return c[-1]["w"] if c else "?"
    c = [w for w in pal if w["end"] >= t - 0.05]
    return c[0]["w"] if c else "?"


def medir(trabalho: str | Path, minimo: float = 0.35):
    trabalho = Path(trabalho)
    cortes = json.loads((trabalho / "cortes.json").read_text(encoding="utf-8"))
    plano = json.loads(Path(cortes["plano"]).read_text(encoding="utf-8"))
    pasta = Path(plano["pasta"])
    trilha = plano.get("trilha_voz", 1)
    transc = {k: str(pasta / v) for k, v in (plano.get("transcricoes") or {}).items()}
    cenas_plano = {c["nome"]: c for c in plano["cenas"]}
    eventos = []  # (t_final_ini, t_final_fim, palavra_antes, palavra_depois, onde)
    off = 0.0
    ultimo = None  # (t_final do fim da última fala, palavra, cena)
    for c in cortes["cenas"]:
        t = off
        cp = cenas_plano.get(c["nome"], {})
        for k, (a, b, arq) in enumerate(c["trechos"]):
            db = fa.nivel_db(str(pasta / arq), trilha)
            L = fa.limiares(str(pasta / arq), trilha)
            pal = fa.palavras(transc[arq]) if arq in transc else []
            blks = blocos_fala(db, L, pal, a, b)
            for q, (b0, b1) in enumerate(blks):
                f0, f1 = t + (b0 - a), t + (b1 - a)
                if ultimo is not None:
                    gap = f0 - ultimo[0]
                    if q > 0:
                        onde = "dentro do trecho"
                    elif ultimo[2] != c["nome"]:
                        onde = "troca de cena"
                    else:
                        onde = "emenda entre trechos"
                    eventos.append({"t": round(ultimo[0], 2), "pausa": round(gap, 2), "antes": ultimo[1],
                                    "depois": palavra_em(pal, b0, "depois"), "onde": onde,
                                    "cena": c["nome"], "intencional": bool(onde == "troca de cena" and ultimo[3])})
                ultimo = (f1, palavra_em(pal, b1, "antes"), c["nome"], False)
            t += b - a
        demo = cp.get("demo", 0) + cp.get("respiro", 0)
        if ultimo is not None and demo > 0:
            ultimo = (*ultimo[:3], True)  # a pausa depois desta cena tem demonstração de gameplay (intencional)
        off += dur(c["arquivo_cena"])
    return [e for e in eventos if e["pausa"] >= minimo]


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("trabalho")
    ap.add_argument("--min", type=float, default=0.35)
    ap.add_argument("--json")
    a = ap.parse_args()
    ev = medir(a.trabalho, a.min)
    for e in ev:
        marca = " (demo/intencional)" if e["intencional"] else (" <-- REVISAR" if e["pausa"] >= 0.55 else "")
        print(f"{e['t']:7.2f}s  {e['pausa']:.2f}s  {e['antes']} | {e['depois']}  [{e['onde']}, {e['cena']}]{marca}")
    if a.json:
        Path(a.json).write_text(json.dumps(ev, ensure_ascii=False, indent=1), encoding="utf-8")


if __name__ == "__main__":
    main()
