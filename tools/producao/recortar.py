"""Recorte de personagem/rosto com rembg (modelo local), com cache: o mesmo recorte serve a todas as variantes e
proporções da capa, e trocar a frase não refaz o recorte.

Uso (Python 3.12 do ambiente econômico, SYSTEM\\tools\\python-economia):
  python recortar.py <entrada.png> <saida.png> [--modelo birefnet-portrait] [--alpha-matting] [--sem-cache]

Modelo padrão: birefnet-portrait (BiRefNet, MIT): no teste de homologação foi o único que manteve cabelo escuro, fone
e ombros do criador e o rabo de cavalo da personagem; isnet-general-use (Apache-2.0) cortou o cabelo e o corpo e fica
para objetos/cenas. Roda na CPU (~25 s por recorte, uma vez só por causa do cache).

Saída: PNG RGBA aparado na caixa do recorte (sem borda transparente sobrando). Imprime um JSON com o arquivo, o
tamanho, a fração de pixels mantidos, se veio do cache e o tempo.
Cache: SYSTEM\\cache\\economia\\recortes\\<sha1 da entrada + modelo + opções>.png (U2NET_HOME aponta para os pesos locais).
"""
import argparse
import hashlib
import json
import os
import shutil
import sys
import time

AQUI = os.path.dirname(os.path.abspath(__file__))


def raiz_bast():
    """Pasta principal do BAST: BAST_ROOT, senão Bast:RootFolder do appsettings.Local.json do serviço."""
    if os.environ.get("BAST_ROOT"):
        return os.environ["BAST_ROOT"]
    cfg = os.path.join(AQUI, "..", "..", "src", "Bast.Service", "appsettings.Local.json")
    if os.path.exists(cfg):
        with open(cfg, encoding="utf-8-sig") as f:
            return json.load(f)["Bast"]["RootFolder"]
    raise SystemExit("pasta principal do BAST não encontrada (BAST_ROOT ou appsettings.Local.json)")


def preparar_modelos():
    root = raiz_bast()
    os.environ.setdefault("U2NET_HOME", os.path.join(root, "SYSTEM", "tools", "modelos", "rembg"))
    return root


def recortar(entrada, saida, modelo="birefnet-portrait", alpha_matting=False, usar_cache=True):
    root = preparar_modelos()
    candidatos = [os.path.join(os.environ["U2NET_HOME"], f"{modelo}.onnx"),
                  os.path.join(os.environ["U2NET_HOME"], "models", modelo, f"{modelo}.onnx")]
    peso = next((c for c in candidatos if os.path.exists(c)), candidatos[0])
    if not os.path.exists(peso):
        raise SystemExit(f"peso do modelo ausente: {peso} (rode scripts\\instalar-economia.ps1 -Somente rembg)")
    with open(entrada, "rb") as f:
        chave = hashlib.sha1(f.read() + f"|{modelo}|{alpha_matting}|v1".encode()).hexdigest()
    cache_dir = os.path.join(root, "SYSTEM", "cache", "economia", "recortes")
    cache = os.path.join(cache_dir, chave + ".png")
    t0 = time.time()
    do_cache = usar_cache and os.path.exists(cache)
    if not do_cache:
        from PIL import Image
        from rembg import new_session, remove
        sessao = new_session(modelo, providers=["CPUExecutionProvider"])
        img = Image.open(entrada).convert("RGB")
        out = remove(img, session=sessao, alpha_matting=alpha_matting, post_process_mask=True)
        caixa = out.getchannel("A").point(lambda a: 255 if a > 8 else 0).getbbox()
        if caixa:
            out = out.crop(caixa)
        os.makedirs(cache_dir, exist_ok=True)
        out.save(cache + ".part.png")
        os.replace(cache + ".part.png", cache)
    os.makedirs(os.path.dirname(os.path.abspath(saida)), exist_ok=True)
    shutil.copyfile(cache, saida)
    from PIL import Image
    im = Image.open(saida)
    alfa = im.getchannel("A")
    hist = alfa.histogram()
    mantidos = sum(hist[128:]) / max(1, im.width * im.height)
    return {"arquivo": saida, "largura": im.width, "altura": im.height, "modo": im.mode, "mantido": round(mantidos, 3),
            "transparente": hist[0] > 0, "cache": do_cache, "modelo": modelo, "segundos": round(time.time() - t0, 2)}


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser()
    ap.add_argument("entrada"); ap.add_argument("saida")
    ap.add_argument("--modelo", default="birefnet-portrait")
    ap.add_argument("--alpha-matting", action="store_true")
    ap.add_argument("--sem-cache", action="store_true")
    a = ap.parse_args()
    print(json.dumps(recortar(a.entrada, a.saida, a.modelo, a.alpha_matting, not a.sem_cache), ensure_ascii=False))


if __name__ == "__main__":
    main()
