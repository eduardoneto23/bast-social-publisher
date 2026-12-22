"""Remove o fundo da webcam por segmentação de pessoa (IA), sem chroma/cor: RobustVideoMatting (RVM, ONNX).

uso: recorte_pessoa.py <video> <saida_mascara.mp4> [--ss S] [--t T] [--ratio 0.25] [--analise analise.json]
                       [--fgr saida_cor.mp4] [--pular S]
--fgr: grava também a COR da pessoa estimada pelo RVM (sem o resto do fundo preto no cabelo/bordas: sem halo).
--pular: descarta os primeiros S segundos (aquecimento do modelo recorrente; comece S antes do trecho).
Gera um vídeo em tons de cinza com a máscara (alpha) do mesmo tamanho e fps da webcam — o montar aplica com
alphamerge. O RVM é recorrente (lembra os quadros anteriores): a máscara não treme e o cabelo fica.
Com --analise, mede no recorte de cada quadro (a cada 0,5 s) a caixa da pessoa, o topo do cabelo e a largura dos
ombros, para o enquadramento automático (enquadrar_pessoa).
Modelo: modelos/rvm_mobilenetv3_fp32.onnx (github.com/PeterL1n/RobustVideoMatting, GPL-3.0).
"""
import json, subprocess, sys
from pathlib import Path
import numpy as np
import onnxruntime as ort

FF = r"C:\Users\duhpl\AppData\Local\Microsoft\WinGet\Packages\yt-dlp.FFmpeg_Microsoft.Winget.Source_8wekyb3d8bbwe\ffmpeg-N-127043-g5a54fcf75e-win64-gpl\bin\ffmpeg.exe"
MODELO = Path(__file__).resolve().parent.parent / "modelos" / "rvm_mobilenetv3_fp32.onnx"


def info(video):
    r = subprocess.run([FF.replace("ffmpeg.exe", "ffprobe.exe"), "-v", "error", "-select_streams", "v:0", "-show_entries",
                        "stream=width,height,r_frame_rate", "-of", "json", str(video)], capture_output=True, text=True)
    s = json.loads(r.stdout)["streams"][0]
    n, d = s["r_frame_rate"].split("/")
    return s["width"], s["height"], float(n) / float(d)


def medir(alpha, t):
    """Caixa da pessoa no recorte: topo do cabelo, laterais, largura na altura dos ombros."""
    m = alpha > 0.5
    lin = np.where(m.any(1))[0]
    col = np.where(m.any(0))[0]
    if len(lin) == 0:
        return None
    h = alpha.shape[0]
    y_omb = min(h - 1, int(lin[0] + 0.80 * (h - lin[0])))  # perto da base do quadro: ombros
    xs = np.where(m[y_omb])[0]
    return {"t": t, "topo": int(lin[0]), "base": int(lin[-1]), "esq": int(col[0]), "dir": int(col[-1]),
            "omb_esq": int(xs[0]) if len(xs) else None, "omb_dir": int(xs[-1]) if len(xs) else None,
            "centro_x": float(np.average(np.arange(m.shape[1]), weights=m.sum(0))) if m.any() else None,
            "toca_topo": bool(m[0].mean() > 0.01)}


def main():
    a = sys.argv[1:]
    op = {}
    for k in ("--ss", "--t", "--ratio", "--analise", "--fgr", "--pular"):
        if k in a:
            i = a.index(k); op[k] = a[i + 1]; del a[i:i + 2]
    video, saida = a[0], a[1]
    W, H, fps = info(video)
    ratio = float(op.get("--ratio", 0.25))
    ent = [FF, "-v", "error"] + (["-ss", op["--ss"]] if "--ss" in op else []) + ["-i", str(video)] + \
          (["-t", op["--t"]] if "--t" in op else []) + ["-f", "rawvideo", "-pix_fmt", "rgb24", "-"]
    dec = subprocess.Popen(ent, stdout=subprocess.PIPE)
    enc = subprocess.Popen([FF, "-v", "error", "-y", "-f", "rawvideo", "-pix_fmt", "gray", "-s", f"{W}x{H}", "-r", f"{fps}",
                            "-i", "-", "-c:v", "libx264", "-crf", "12", "-preset", "fast", "-pix_fmt", "yuv420p", str(saida)],
                           stdin=subprocess.PIPE)
    encf = None
    if "--fgr" in op:
        encf = subprocess.Popen([FF, "-v", "error", "-y", "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", f"{W}x{H}", "-r", f"{fps}",
                                 "-i", "-", "-c:v", "libx264", "-crf", "14", "-preset", "fast", "-pix_fmt", "yuv444p",
                                 str(op["--fgr"])], stdin=subprocess.PIPE)
    pular = int(round(float(op.get("--pular", 0)) * fps))
    sess = ort.InferenceSession(str(MODELO), providers=["CPUExecutionProvider"])
    rec = [np.zeros([1, 1, 1, 1], np.float32)] * 4
    dr = np.array([ratio], np.float32)
    analise, k, passo = [], 0, max(1, int(round(fps / 2)))
    while True:
        buf = dec.stdout.read(W * H * 3)
        if len(buf) < W * H * 3:
            break
        src = np.frombuffer(buf, np.uint8).reshape(H, W, 3).astype(np.float32).transpose(2, 0, 1)[None] / 255.0
        fgr, pha, *rec = sess.run([], {"src": src, "r1i": rec[0], "r2i": rec[1], "r3i": rec[2], "r4i": rec[3], "downsample_ratio": dr})
        alpha = pha[0, 0]
        if k < pular:  # aquecimento: o modelo ainda está "conhecendo" a cena
            k += 1
            continue
        enc.stdin.write((np.clip(alpha, 0, 1) * 255).astype(np.uint8).tobytes())
        if encf:
            encf.stdin.write((np.clip(fgr[0].transpose(1, 2, 0), 0, 1) * 255).astype(np.uint8).tobytes())
        if "--analise" in op and (k - pular) % passo == 0:
            m = medir(alpha, round((k - pular) / fps, 2))
            if m:
                analise.append(m)
        k += 1
    enc.stdin.close(); enc.wait(); dec.wait()
    if encf:
        encf.stdin.close(); encf.wait()
    if "--analise" in op:
        json.dump({"largura": W, "altura": H, "fps": fps, "quadros": analise}, open(op["--analise"], "w"), indent=1)
    print("ok", k, "quadros")


if __name__ == "__main__":
    main()
