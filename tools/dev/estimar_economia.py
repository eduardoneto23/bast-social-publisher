"""Estimativa (não medição) do custo de contexto de uma sessão do fluxo econômico, a partir dos arquivos reais do pacote.
Serve enquanto o piloto medido (scripts/piloto-economia.ps1) não roda. Conta:
  - texto: caracteres / 3,3 (português com números e IDs);
  - imagem: largura x altura / 750, depois de reduzir o lado maior a 1568 px (regra de visão da API);
  - sessão: cada chamada relê todo o contexto anterior (cache lido) e grava só o que entrou de novo (cache criado).
Base fixa por chamada (prompt de sistema + ferramentas + prompt da tarefa) tirada das execuções vazias reais.

Uso: python estimar_economia.py <pasta_analise> [--base 67000] [--contextos 3]
"""
import argparse
import json
import os
import sys

import cv2


def tokens_texto(path):
    with open(path, encoding="utf-8") as f:
        return int(len(f.read()) / 3.3)


def tokens_imagem(path):
    img = cv2.imread(path)
    h, w = img.shape[:2]
    escala = min(1.0, 1568 / max(w, h))
    w, h = w * escala, h * escala
    if w * h > 1_150_000:  # limite de ~1,15 MP: a API reduz de novo
        f = (1_150_000 / (w * h)) ** 0.5
        w, h = w * f, h * f
    return int(w * h / 750)


def simular(passos, base):
    """passos: tokens que entram no contexto a cada chamada (resultado de ferramenta + saída do modelo)."""
    contexto, lido, criado = base, 0, base
    for p in passos:
        lido += contexto
        criado += p
        contexto += p
    return {"chamadas": len(passos), "cache_lido": lido, "cache_criado": criado, "contexto_final": contexto}


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser()
    ap.add_argument("pasta")
    ap.add_argument("--base", type=int, default=67000)
    ap.add_argument("--contextos", type=int, default=3)
    ap.add_argument("--saida", type=int, default=4000, help="tokens de saída do modelo (decisões + raciocínio)")
    a = ap.parse_args()
    pac = os.path.join(a.pasta, "pacote")
    md = tokens_texto(os.path.join(pac, "pacote.md"))
    imgs = {f: tokens_imagem(os.path.join(pac, f)) for f in sorted(os.listdir(pac))
            if f.endswith(".jpg") and (f.startswith("panorama") or f.startswith("candidatos"))}
    contexto_img = tokens_imagem(os.path.join(pac, "candidatos-1.jpg")) // 2  # folha de intervalo: ~metade de uma folha de candidatos
    passos = [300, md] + list(imgs.values()) + [contexto_img + 700] * a.contextos + [a.saida, 400, 300]
    r = simular(passos, a.base)
    r.update({"pacote_md_tokens": md, "imagens": imgs, "imagens_abertas": len(imgs) + a.contextos, "saida_estimada": a.saida + 1500})
    print(json.dumps(r, ensure_ascii=False))


if __name__ == "__main__":
    main()
