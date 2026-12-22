"""Verificação offline das bibliotecas Python do fluxo econômico (chamado por scripts\\verificar-economia.ps1).

  python economia_verificar.py rembg <quadro.jpg> <saida.png>   recorte real com transparência, só com o peso local
  python economia_verificar.py openclip                          carrega o modelo do cache local e compara textos
"""
import json
import os
import sys

AQUI = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, AQUI)


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    os.environ.setdefault("HF_HUB_OFFLINE", "1")
    cmd = sys.argv[1]
    if cmd == "rembg":
        from recortar import recortar
        import rembg
        r = recortar(sys.argv[2], sys.argv[3], usar_cache=False)
        if not r["transparente"] or r["modo"] != "RGBA" or not 0.02 < r["mantido"] < 0.98:
            raise SystemExit(f"recorte suspeito: {json.dumps(r)}")
        print(f"rembg {rembg.__version__ if hasattr(rembg, '__version__') else '?'} ({r['modelo']}): RGBA {r['largura']}x{r['altura']}, "
              f"{r['mantido']:.0%} mantido, {r['segundos']} s")
    elif cmd == "openclip":
        import clip_indice
        import open_clip
        import torch
        m, _, tok, dev = clip_indice.modelo()
        with torch.no_grad():
            t = m.encode_text(tok(["a police car chase at night", "a police car chasing a sports car", "a bowl of fruit"]).to(dev))
            t = t / t.norm(dim=-1, keepdim=True)
            s1, s2 = float(t[0] @ t[1]), float(t[0] @ t[2])
        if s1 <= s2:
            raise SystemExit(f"similaridade incoerente ({s1:.3f} <= {s2:.3f})")
        print(f"open_clip {open_clip.__version__} {clip_indice.ARQ}/{clip_indice.PESOS} em {dev}: offline ok (sim {s1:.2f} > {s2:.2f})")
    else:
        raise SystemExit("uso: economia_verificar.py rembg|openclip ...")


if __name__ == "__main__":
    main()
