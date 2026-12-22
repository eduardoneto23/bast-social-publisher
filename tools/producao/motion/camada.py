"""Gera a camada de motion graphics de uma cena (vídeo transparente) com a biblioteca BAST + HyperFrames.

    from camada import renderizar_camada
    renderizar_camada(elementos, duracao, "saida.mov", fps=60)

`elementos` é a lista de dicionários descrita em lib/bast-motion.js (tipo, t0, t1 e parâmetros).
A saída é MOV ProRes 4444 com alpha (fundo transparente), pronta para `overlay` no ffmpeg.

Linha de comando (teste):  python camada.py elementos.json 6.0 saida.mov
"""
import hashlib
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path

PASTA = Path(__file__).resolve().parent
CENAS = PASTA / "cenas"

TEMPLATE = """<!doctype html>
<html lang="pt-BR">
  <head>
    <meta charset="UTF-8" />
    <meta name="viewport" content="width={w}, height={h}" />
    <script src="https://cdn.jsdelivr.net/npm/gsap@3.15.0/dist/gsap.min.js"></script>
    <link rel="stylesheet" href="../lib/bast-motion.css" />
    <style>html, body, #root {{ width: {w}px; height: {h}px; }}</style>
  </head>
  <body>
    <div id="root" data-composition-id="main" data-start="0" data-duration="{dur}" data-width="{w}" data-height="{h}">
      <div id="camada" class="clip" data-start="0" data-duration="{dur}" data-track-index="0"
           data-layout-allow-overflow data-layout-allow-overlap></div>
    </div>
    <script src="../lib/bast-motion.js"></script>
    <script>
      window.__timelines = window.__timelines || {{}};
      BastMotion.montar({elementos}, {dur}, "main");
    </script>
  </body>
</html>
"""


def hyperframes_bin():
    """CLI do HyperFrames: variável HYPERFRAMES_BIN, a instalação do motion-ia ou npx com a versão fixada."""
    env = os.environ.get("HYPERFRAMES_BIN")
    if env:
        return [env]
    local = Path(r"D:\motion-ia\node_modules\.bin\hyperframes.cmd")
    if local.exists():
        return [str(local)]
    return ["npx", "--yes", "hyperframes@0.9.26"]


def gerar_html(elementos, duracao, nome, w=1920, h=1080):
    CENAS.mkdir(exist_ok=True)
    html = TEMPLATE.format(dur=f"{duracao:.3f}", elementos=json.dumps(elementos, ensure_ascii=False), w=w, h=h)
    caminho = CENAS / f"{nome}.html"
    caminho.write_text(html, encoding="utf-8")
    return caminho


def renderizar_camada(elementos, duracao, saida, fps=60, nome=None, cache=True, w=1920, h=1080):
    """Renderiza a camada; reaproveita o arquivo se a mesma lista/duração já foi renderizada."""
    saida = Path(saida)
    chave = hashlib.sha1(json.dumps([elementos, round(duracao, 3), fps, w, h], sort_keys=True).encode()).hexdigest()[:12]
    marca = saida.with_suffix(saida.suffix + ".chave")
    if cache and saida.exists() and marca.exists() and marca.read_text() == chave:
        return saida
    nome = nome or f"cena_{chave}"
    html = gerar_html(elementos, duracao, nome, w, h)
    saida.parent.mkdir(parents=True, exist_ok=True)
    tmp = PASTA / "renders" / f"{nome}.mov"
    tmp.parent.mkdir(exist_ok=True)
    cmd = hyperframes_bin() + ["render", str(PASTA), "-c", f"cenas/{html.name}", "--format", "mov",
                               "--fps", str(fps), "-o", str(tmp), "--quiet"]
    r = subprocess.run(cmd, cwd=PASTA, capture_output=True, text=True, encoding="utf-8", errors="replace",
                       shell=sys.platform == "win32")
    if r.returncode != 0 or not tmp.exists():
        raise RuntimeError(f"hyperframes falhou ({r.returncode}):\n{r.stdout[-2500:]}\n{r.stderr[-2500:]}")
    shutil.move(str(tmp), saida)
    marca.write_text(chave)
    return saida


if __name__ == "__main__":
    els = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
    print(renderizar_camada(els, float(sys.argv[2]), sys.argv[3], cache=False))
