"""Busca de cenas por texto nos quadros da gravação (OpenCLIP, local). Amplia os candidatos do pacote de edição quando
os sinais de áudio não pegam uma cena (ex.: briga sem barulho, paisagem, NPC estranho).

Uso (Python 3.12 do ambiente econômico):
  python clip_indice.py indexar <pasta_analise> [--passo 2]
      -> <pasta_analise>/clip/indice-<arquitetura>-<pesos>-v1.npz (vetores normalizados + segundos) e .json (gravação,
         modelo, versão, passo, quantidade). Reaproveita o índice se já existir com o mesmo modelo/versão/passo.
  python clip_indice.py buscar <pasta_analise> "<consulta em inglês>" [--k 5] [--distancia 20]
      -> os k melhores instantes (segundos da gravação), sem dois a menos de --distancia s, com a similaridade.
O modelo (ViT-B-32 / laion2b_s34b_b79k) foi treinado com legendas em inglês: escreva as consultas em inglês.
"""
import argparse
import glob
import json
import os
import re
import sys
import time

ARQ, PESOS, VERSAO = "ViT-B-32", "laion2b_s34b_b79k", 1
AQUI = os.path.dirname(os.path.abspath(__file__))


def preparar():
    sys.path.insert(0, AQUI)
    from recortar import raiz_bast
    os.environ.setdefault("HF_HOME", os.path.join(raiz_bast(), "SYSTEM", "tools", "modelos"))
    os.environ.setdefault("HF_HUB_OFFLINE", "1")


# Antes de qualquer import do huggingface_hub/open_clip: o cache e o modo offline são lidos na importação.
preparar()


def modelo():
    import open_clip
    import torch
    dev = "cuda" if torch.cuda.is_available() else "cpu"
    m, _, prep = open_clip.create_model_and_transforms(ARQ, pretrained=PESOS, device=dev)
    m.eval()
    return m, prep, open_clip.get_tokenizer(ARQ), dev


def caminhos(pasta, passo):
    base = os.path.join(pasta, "clip", f"indice-{ARQ}-{PESOS}-v{VERSAO}-p{passo:g}")
    return base + ".npz", base + ".json"


def indexar(pasta, passo=2.0):
    npz, meta = caminhos(pasta, passo)
    if os.path.exists(npz) and os.path.exists(meta):
        return json.load(open(meta, encoding="utf-8")) | {"reaproveitado": True}
    import numpy as np
    import torch
    from PIL import Image
    quadros = sorted(glob.glob(os.path.join(pasta, "frames", "f*.jpg")))
    sel = [(int(re.search(r"f(\d+)", os.path.basename(q)).group(1)) - 1, q) for q in quadros]
    sel = [(t, q) for t, q in sel if t % max(1, int(passo)) == 0]
    m, prep, _, dev = modelo()
    t0 = time.time()
    vetores, tempos = [], []
    with torch.no_grad():
        for i in range(0, len(sel), 64):
            lote = sel[i:i + 64]
            x = torch.stack([prep(Image.open(q).convert("RGB")) for _, q in lote]).to(dev)
            v = m.encode_image(x)
            v = v / v.norm(dim=-1, keepdim=True)
            vetores.append(v.float().cpu().numpy())
            tempos += [t for t, _ in lote]
    os.makedirs(os.path.dirname(npz), exist_ok=True)
    np.savez_compressed(npz.replace(".npz", ".part.npz"), v=np.concatenate(vetores).astype("float16"), t=np.array(tempos, dtype="float32"))
    os.replace(npz.replace(".npz", ".part.npz"), npz)
    analise = {}
    if os.path.exists(os.path.join(pasta, "analise.json")):
        analise = json.load(open(os.path.join(pasta, "analise.json"), encoding="utf-8-sig"))
    info = {"gravacao": analise.get("original"), "job": analise.get("job"), "modelo": ARQ, "pesos": PESOS, "versao": VERSAO,
            "passo_s": passo, "quadros": len(tempos), "dispositivo": dev, "segundos": round(time.time() - t0, 1)}
    json.dump(info, open(meta, "w", encoding="utf-8"), ensure_ascii=False, indent=1)
    return info


def buscar(pasta, consulta, k=5, distancia=20.0, passo=2.0):
    import numpy as np
    import torch
    npz, meta = caminhos(pasta, passo)
    if not os.path.exists(npz):
        indexar(pasta, passo)
    dados = np.load(npz)
    m, _, tok, dev = modelo()
    with torch.no_grad():
        q = m.encode_text(tok([consulta]).to(dev))
        q = (q / q.norm(dim=-1, keepdim=True)).float().cpu().numpy()[0]
    sim = dados["v"].astype("float32") @ q
    ordem = np.argsort(-sim)
    res = []
    for i in ordem:
        t = float(dados["t"][i])
        if all(abs(t - r["segundo"]) >= distancia for r in res):
            res.append({"segundo": t, "similaridade": round(float(sim[i]), 4)})
        if len(res) >= k:
            break
    return {"consulta": consulta, "modelo": f"{ARQ}/{PESOS}", "resultados": res}


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    i = sub.add_parser("indexar"); i.add_argument("pasta"); i.add_argument("--passo", type=float, default=2.0)
    b = sub.add_parser("buscar"); b.add_argument("pasta"); b.add_argument("consulta")
    b.add_argument("--k", type=int, default=5); b.add_argument("--distancia", type=float, default=20.0); b.add_argument("--passo", type=float, default=2.0)
    a = ap.parse_args()
    r = indexar(a.pasta, a.passo) if a.cmd == "indexar" else buscar(a.pasta, a.consulta, a.k, a.distancia, a.passo)
    print(json.dumps(r, ensure_ascii=False))


if __name__ == "__main__":
    main()
