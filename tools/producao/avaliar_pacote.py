"""Confere se os momentos de uma edição de referência continuam recuperáveis pelo pacote econômico.

Uso: python avaliar_pacote.py <pasta_analise> <plano_referencia.json> [--folga 30]

Momentos obrigatórios = cada vertical (o intervalo inteiro), o segundo da thumbnail e o teaser do horizontal.
Para cada um diz onde ele aparece no pacote:
  direto   - dentro de (ou a até `folga` s de) um dos candidatos iniciais, que têm imagem no pacote
  reserva  - perto de um candidato da reserva (só texto; o editor pede `contexto --id`)
  panorama - só pela linha do panorama (fala e sinais daquele trecho; o editor pede `contexto --de/--ate`)
Também mede quanto do horizontal de referência cai em linhas do panorama com fala ou sinal.
"""
import argparse
import json
import os
import sys


def perto(a, b, c, folga):
    return c["t"] - folga <= b and a <= c["ate"] + folga


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser()
    ap.add_argument("pasta"); ap.add_argument("plano"); ap.add_argument("--folga", type=float, default=30)
    a = ap.parse_args()
    pac = json.load(open(os.path.join(a.pasta, "pacote", "pacote.json"), encoding="utf-8"))
    plano = json.load(open(a.plano, encoding="utf-8-sig"))
    ini = [c for c in pac["candidatos"] if not c.get("reserva")]
    res = [c for c in pac["candidatos"] if c.get("reserva")]
    momentos = []
    for i, v in enumerate(plano.get("verticais", [])):
        momentos.append((f"vertical {i + 1}: {v.get('titulo', '')[:50]}", v["inicio"], v["fim"]))
    th = (plano.get("thumbnail") or {}).get("segundo")
    if isinstance(th, (int, float)):
        momentos.append(("thumbnail", th, th))
    tz = (plano.get("horizontal") or {}).get("teaser")
    if tz:
        momentos.append(("teaser", tz[0], tz[1]))
    out = []
    for nome, x0, x1 in momentos:
        onde = "panorama"
        ids = [c["id"] for c in ini if perto(x0, x1, c, a.folga)]
        if ids:
            onde = "direto"
        else:
            ids = [c["id"] for c in res if perto(x0, x1, c, a.folga)]
            if ids:
                onde = "reserva"
        out.append({"momento": nome, "inicio": x0, "fim": x1, "onde": onde, "ids": ids})
    trechos = (plano.get("horizontal") or {}).get("trechos", [])
    total = sum(b - a for a, b in trechos) or 1
    vivo = 0.0
    for t0, t1 in trechos:
        for c in pac["capitulos"]:
            ov = max(0.0, min(t1, c["ate"]) - max(t0, c["de"]))
            if ov and (c["fala_s"] > 0 or c["sinais"]):
                vivo += ov
    resumo = {"momentos": out, "direto": sum(o["onde"] == "direto" for o in out), "reserva": sum(o["onde"] == "reserva" for o in out),
              "so_panorama": sum(o["onde"] == "panorama" for o in out),
              "horizontal_em_linhas_com_fala_ou_sinal": round(vivo / total, 3), "horizontal_min": round(total / 60, 1)}
    print(json.dumps(resumo, ensure_ascii=False, indent=1))


if __name__ == "__main__":
    main()
