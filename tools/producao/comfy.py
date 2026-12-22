"""Ilustração original sob demanda com o ComfyUI local (loopback, sobe e desce só para o pedido).

Uso (qualquer Python 3; só biblioteca padrão):
  python comfy.py gerar --prompt "<texto em inglês>" --saida <arquivo.png> [--largura 1344 --altura 768] [--seed 123]
                        [--negativo "..."] [--referencia <origem>]
  python comfy.py teste --saida <arquivo.png>     prova de funcionamento (pedido real pela API e validação da imagem)

Regras: imagem gerada é só para ilustração original. Capa que promete um momento de gameplay usa o quadro real, nunca
geração. Cada resultado fica guardado com modelo, workflow, seed, prompt, dimensões e referências
(SYSTEM\\cache\\economia\\geradas\\<chave>.png + .json); o mesmo pedido devolve a imagem guardada sem gerar de novo.
"""
import argparse
import hashlib
import json
import os
import shutil
import subprocess
import sys
import threading
import time
import urllib.request

AQUI = os.path.dirname(os.path.abspath(__file__))
WORKFLOW = os.path.join(AQUI, "comfy", "workflow_sdxl_v1.json")
PORTA = 8189  # loopback, fora da porta padrão para não colidir com um ComfyUI aberto pelo usuário


def raiz():
    sys.path.insert(0, AQUI)
    from recortar import raiz_bast
    return raiz_bast()


def http(url, dados=None, timeout=30):
    req = urllib.request.Request(url, data=json.dumps(dados).encode() if dados is not None else None,
                                 headers={"Content-Type": "application/json"} if dados is not None else {})
    with urllib.request.urlopen(req, timeout=timeout) as r:
        return r.read()


def vram_mb():
    try:
        o = subprocess.run(["nvidia-smi", "--query-gpu=memory.used", "--format=csv,noheader,nounits"], capture_output=True, text=True, timeout=5)
        return int(o.stdout.strip().splitlines()[0])
    except Exception:
        return None


def gerar(prompt, saida, largura=1344, altura=768, seed=None, negativo="", referencia=None, timeout=900):
    base = os.path.join(raiz(), "SYSTEM", "tools", "comfyui", "ComfyUI_windows_portable")
    py = os.path.join(base, "python_embeded", "python.exe")
    ckdir = os.path.join(base, "ComfyUI", "models", "checkpoints")
    ckpts = sorted(f for f in os.listdir(ckdir) if f.endswith(".safetensors")) if os.path.isdir(ckdir) else []
    if not os.path.exists(py) or not ckpts:
        raise SystemExit("ComfyUI ou checkpoint ausente: rode scripts\\instalar-economia.ps1 -Somente comfyui")
    seed = int(seed if seed is not None else int(hashlib.sha1(prompt.encode()).hexdigest()[:8], 16))
    wf_txt = open(WORKFLOW, encoding="utf-8").read()
    wf_ver = json.loads(wf_txt)["_versao"]
    chave = hashlib.sha1(json.dumps([wf_ver, ckpts[0], prompt, negativo, largura, altura, seed], ensure_ascii=False).encode()).hexdigest()[:16]
    guarda = os.path.join(raiz(), "SYSTEM", "cache", "economia", "geradas")
    os.makedirs(guarda, exist_ok=True)
    png, meta = os.path.join(guarda, chave + ".png"), os.path.join(guarda, chave + ".json")
    if os.path.exists(png) and os.path.exists(meta):
        shutil.copyfile(png, saida)
        return json.load(open(meta, encoding="utf-8")) | {"arquivo": saida, "reaproveitado": True}

    wf = json.loads(wf_txt)
    for k in [k for k in wf if k.startswith("_")]:
        del wf[k]
    valores = {"{{seed}}": seed, "{{checkpoint}}": ckpts[0], "{{largura}}": largura, "{{altura}}": altura,
               "{{prompt}}": prompt, "{{negativo}}": negativo or "text, watermark, logo, blood, gore, nudity, blurry"}
    for no in wf.values():
        for k, v in no["inputs"].items():
            if isinstance(v, str) and v in valores:
                no["inputs"][k] = valores[v]

    log = open(os.path.join(guarda, "comfyui.log"), "a", encoding="utf-8")
    proc = subprocess.Popen([py, "-s", os.path.join(base, "ComfyUI", "main.py"), "--listen", "127.0.0.1", "--port", str(PORTA),
                             "--disable-auto-launch", "--output-directory", os.path.join(guarda, "saida")],
                            cwd=base, stdout=log, stderr=subprocess.STDOUT, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    pico, parar = [vram_mb() or 0], threading.Event()

    def medir():
        while not parar.is_set():
            v = vram_mb()
            if v:
                pico[0] = max(pico[0], v)
            time.sleep(0.5)

    threading.Thread(target=medir, daemon=True).start()
    t0 = time.time()
    try:
        url = f"http://127.0.0.1:{PORTA}"
        for _ in range(240):
            try:
                http(url + "/system_stats", timeout=2)
                break
            except Exception:
                if proc.poll() is not None:
                    raise SystemExit("ComfyUI encerrou ao iniciar (veja comfyui.log)")
                time.sleep(1)
        pid = json.loads(http(url + "/prompt", {"prompt": wf, "client_id": "bast"}))["prompt_id"]
        while time.time() - t0 < timeout:
            hist = json.loads(http(f"{url}/history/{pid}"))
            if pid in hist and hist[pid].get("outputs"):
                img = next(i for o in hist[pid]["outputs"].values() for i in o.get("images", []))
                q = urllib.parse.urlencode({"filename": img["filename"], "subfolder": img.get("subfolder", ""), "type": img.get("type", "output")})
                with open(png + ".part", "wb") as f:
                    f.write(http(f"{url}/view?{q}", timeout=60))
                os.replace(png + ".part", png)
                break
            if pid in hist and hist[pid].get("status", {}).get("status_str") == "error":
                raise SystemExit("o ComfyUI recusou o pedido: " + json.dumps(hist[pid]["status"])[:300])
            time.sleep(1)
        else:
            raise SystemExit("tempo esgotado esperando o ComfyUI")
    finally:
        parar.set()
        proc.terminate()
        try:
            proc.wait(20)
        except Exception:
            proc.kill()
    # Validação: PNG com as dimensões pedidas.
    with open(png, "rb") as f:
        cab = f.read(24)
    w, h = int.from_bytes(cab[16:20], "big"), int.from_bytes(cab[20:24], "big")
    if cab[:8] != b"\x89PNG\r\n\x1a\n" or (w, h) != (largura, altura):
        raise SystemExit(f"imagem inválida ({w}x{h})")
    info = {"modelo": ckpts[0], "workflow": wf_ver, "seed": seed, "prompt": prompt, "negativo": valores["{{negativo}}"],
            "largura": w, "altura": h, "referencias": referencia, "segundos": round(time.time() - t0, 1),
            "pico_vram_mb": pico[0], "licenca": "ver SYSTEM\\tools\\comfyui\\modelo.json", "gerado_em": time.strftime("%Y-%m-%dT%H:%M:%S")}
    json.dump(info, open(meta, "w", encoding="utf-8"), ensure_ascii=False, indent=1)
    shutil.copyfile(png, saida)
    return info | {"arquivo": saida, "reaproveitado": False}


def main():
    import urllib.parse  # noqa: F401  (usado em gerar)
    sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    g = sub.add_parser("gerar"); g.add_argument("--prompt", required=True); g.add_argument("--saida", required=True)
    g.add_argument("--largura", type=int, default=1344); g.add_argument("--altura", type=int, default=768)
    g.add_argument("--seed", type=int); g.add_argument("--negativo", default=""); g.add_argument("--referencia")
    t = sub.add_parser("teste"); t.add_argument("--saida", required=True)
    a = ap.parse_args()
    if a.cmd == "teste":
        r = gerar("flat editorial illustration of a game controller on a yellow and black background, bold shapes", a.saida, 1024, 1024, seed=42)
    else:
        r = gerar(a.prompt, a.saida, a.largura, a.altura, a.seed, a.negativo, a.referencia)
    print(json.dumps(r, ensure_ascii=False))


if __name__ == "__main__":
    import urllib.parse
    main()
