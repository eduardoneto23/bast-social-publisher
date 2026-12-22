"""Analisa a gravação da webcam e decide, sozinho, como ela entra na edição (nada fixo; vale para cada gravação).

uso: analisar_webcam.py <video> <saida.json> [--faixas a-b,a-b,...] [--amostras 10]
Amostra quadros dos trechos usados (--faixas, em s; padrão: o vídeo todo) e decide o TIPO DE FUNDO pelas bordas do
quadro (onde a pessoa não está):
  verde  -> chroma key: a edição remove o verde (com tirada do reflexo verde) e usa você sem fundo na composição;
  normal -> ambiente real: NADA de recorte/segmentação; imagem original, só enquadramento;
  preto  -> fundo já apagado no OBS: tratado como normal (imagem original), com aviso.
Mede também, pelo rosto (OpenCV) e — no verde — pela máscara do chroma: topo do cabelo, centro, largura dos ombros, e
calcula os recortes:
  janela   (16:9, sempre dentro do quadro: fundo real não pode ganhar faixa preta),
  cta      (contain, dentro do quadro),
  recorte  (só no verde: caixa da pessoa; fora do quadro fica transparente).
"""
import json, subprocess, sys
import cv2
import numpy as np

FF = r"C:\Users\duhpl\AppData\Local\Microsoft\WinGet\Packages\yt-dlp.FFmpeg_Microsoft.Winget.Source_8wekyb3d8bbwe\ffmpeg-N-127043-g5a54fcf75e-win64-gpl\bin\ffmpeg.exe"
FP = FF.replace("ffmpeg.exe", "ffprobe.exe")
ROSTO = cv2.CascadeClassifier(cv2.data.haarcascades + "haarcascade_frontalface_default.xml")
TOPO_ROSTO = 0.36   # topo do cabelo ≈ topo do rosto − 0,36 × altura do rosto (calibrado nas gravações do BAST)


def duracao(v):
    r = subprocess.run([FP, "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", v], capture_output=True, text=True)
    return float(r.stdout.strip())


def quadro(v, t):
    raw = subprocess.run([FF, "-v", "error", "-ss", f"{t:.3f}", "-i", v, "-frames:v", "1", "-f", "rawvideo",
                          "-pix_fmt", "bgr24", "-"], capture_output=True).stdout
    r = subprocess.run([FP, "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of",
                        "csv=p=0", v], capture_output=True, text=True)
    w, h = map(int, r.stdout.strip().split(","))
    return np.frombuffer(raw, np.uint8).reshape(h, w, 3)


def mascara_verde(img):
    hsv = cv2.cvtColor(img, cv2.COLOR_BGR2HSV)
    return (hsv[..., 0] >= 35) & (hsv[..., 0] <= 85) & (hsv[..., 1] > 80) & (hsv[..., 2] > 50)


def bordas(img):
    """Pixels das bordas onde a pessoa normalmente não está: faixas laterais e cantos de cima."""
    h, w = img.shape[:2]
    return np.concatenate([img[:, : w // 7].reshape(-1, 3), img[:, -w // 7:].reshape(-1, 3),
                           img[: h // 10, w // 7: w // 3].reshape(-1, 3), img[: h // 10, -w // 3: -w // 7].reshape(-1, 3)])


def classificar(imgs):
    vs, escuros = [], []
    for img in imgs:
        b = bordas(img)[None]
        vs.append(mascara_verde(b).mean())
        escuros.append((cv2.cvtColor(b, cv2.COLOR_BGR2HSV)[..., 2] < 28).mean())
    verde, preto = float(np.median(vs)), float(np.median(escuros))
    tipo = "verde" if verde > 0.55 else "preto" if preto > 0.85 else "normal"
    return tipo, {"bordas_verdes": round(verde, 3), "bordas_pretas": round(preto, 3)}


def aparar(imgs, maximo=40):
    """Bordas do quadro que não são verdes mas deveriam (faixa preta de enquadramento do OBS, linha de pixels): o
    montar pinta essas faixas com a cor da chave antes do chroma, senão viram uma linha preta no recorte."""
    m = np.median([mascara_verde(i).astype(np.float32) for i in imgs], axis=0)
    h, w = m.shape
    res = {}
    for lado, perfil in (("topo", m[:maximo, w // 7: w // 3].mean(1)), ("base", m[::-1][:maximo, : w // 7].mean(1)),
                         ("esq", m[: h // 3, :maximo].mean(0)), ("dir", m[: h // 3, ::-1][:, :maximo].mean(0))):
        k = 0
        while k < len(perfil) and perfil[k] < 0.5:
            k += 1
        res[lado] = int(k) if k < len(perfil) else 0
    return res


def chave(imgs):
    """Cor do verde (mediana das bordas) e tolerância pela variação do verde (iluminação desigual do pano)."""
    px = np.concatenate([bordas(i)[mascara_verde(bordas(i)[None])[0]] for i in imgs])
    yuv = cv2.cvtColor(px[None].astype(np.uint8), cv2.COLOR_BGR2YUV)[0].astype(np.float32)
    med = np.median(px, axis=0)
    espalh = float(np.mean(np.std(yuv[:, 1:], axis=0))) / 255.0
    sim = float(np.clip(0.10 + 3.0 * espalh, 0.10, 0.24))
    b, g, r = [int(x) for x in med]
    return {"cor": f"0x{r:02X}{g:02X}{b:02X}", "similaridade": round(sim, 3), "mistura": round(min(0.12, sim * 0.6), 3)}


def medir(imgs, tipo):
    H, W = imgs[0].shape[:2]
    rostos, topos, larguras, centros = [], [], [], []
    for img in imgs:
        g = cv2.cvtColor(img, cv2.COLOR_BGR2GRAY)
        f = ROSTO.detectMultiScale(g, 1.1, 6, minSize=(int(H * 0.12), int(H * 0.12)))
        if len(f) == 0:
            continue
        x, y, w, h = max(f, key=lambda r: r[2] * r[3])
        rostos.append((x, y, w, h))
        pessoa = None
        if tipo == "verde":
            pessoa = ~mascara_verde(img)
        elif tipo == "preto":
            pessoa = cv2.cvtColor(img, cv2.COLOR_BGR2HSV)[..., 2] > 28
        if pessoa is not None:
            pessoa = cv2.morphologyEx(pessoa.astype(np.uint8), cv2.MORPH_OPEN, np.ones((9, 9), np.uint8)) > 0
            col = pessoa[: y + h // 2, x: x + w]
            lin = np.where(col.mean(1) > 0.05)[0]
            topos.append(int(lin[0]) if len(lin) else int(y - TOPO_ROSTO * h))
            y_omb = min(H - 1, int(y + 2.0 * h))
            xs = np.where(pessoa[y_omb])[0]
            cx = x + w // 2
            if len(xs):  # trecho contínuo que contém o centro do rosto (ignora objetos soltos)
                quebras = np.where(np.diff(xs) > 6)[0]
                ini = np.concatenate([[0], quebras + 1]); fim = np.concatenate([quebras, [len(xs) - 1]])
                for a, b in zip(ini, fim):
                    if xs[a] <= cx <= xs[b]:
                        larguras.append(int(xs[b] - xs[a]))
        else:
            topos.append(int(y - TOPO_ROSTO * h))
        centros.append(x + w / 2)
    if not rostos:
        raise SystemExit("nenhum rosto encontrado nas amostras da webcam")
    fh = float(np.median([r[3] for r in rostos]))
    topo = max(0, min(topos))
    centro = float(np.median(centros))
    larg = float(np.median(larguras)) if larguras else 2.6 * fh   # sem máscara: ombros ≈ 2,6 rostos
    queixo = float(np.median([r[1] + 1.25 * r[3] for r in rostos]))  # base do rosto + barba (calibrado na grade)
    return {"largura": W, "altura": H, "rosto_altura": round(fh, 1), "topo_cabelo": topo, "centro_x": round(centro, 1),
            "queixo": round(queixo, 1), "abaixo_do_queixo": round(H - queixo, 1),
            "ombros_largura": round(larg, 1), "cabelo_colado_na_borda": bool(topo <= max(8, 0.01 * H))}


def recortes(m, tipo):
    W, H = m["largura"], m["altura"]
    alt = H - m["topo_cabelo"]
    folga = 0.08 * alt
    # janela 16:9 dentro do quadro (fundo real/preto não pode ganhar faixa preta): o mais alto possível com folga
    y0 = int(max(0, m["topo_cabelo"] - folga))
    h = H - y0
    w = min(W, int(h * 16 / 9))
    h = min(h, int(w * 9 / 16))
    y0 = H - h
    x0 = int(min(max(m["centro_x"] - w / 2, 0), W - w))
    janela = [x0, y0, w, h]
    # CTA: largura dos ombros com folga, altura toda a partir do cabelo, dentro do quadro
    wc = int(min(W, 1.25 * m["ombros_largura"]))
    xc = int(min(max(m["centro_x"] - wc / 2, 0), W - wc))
    cta = [xc, y0, wc, H - y0]
    out = {"janela": janela, "cta": cta}
    if tipo == "verde":  # sem fundo: fora do quadro fica transparente; folga lateral cabe gesto de mão
        yr = int(m["topo_cabelo"] - folga)
        wr = int(1.48 * m["ombros_largura"])
        out["recorte"] = {"x": int(m["centro_x"] - wr / 2), "y": yr, "w": wr, "h": H - yr,
                          "ombros": [int(m["centro_x"] - m["ombros_largura"] / 2), int(m["centro_x"] + m["ombros_largura"] / 2)]}
    return out


def main():
    a = sys.argv[1:]
    op = {}
    for k in ("--faixas", "--amostras"):
        if k in a:
            i = a.index(k); op[k] = a[i + 1]; del a[i:i + 2]
    video, saida = a[0], a[1]
    n = int(op.get("--amostras", 10))
    faixas = [tuple(map(float, f.split("-"))) for f in op["--faixas"].split(",")] if "--faixas" in op else [(0.0, duracao(video))]
    tot = sum(b - x for x, b in faixas)
    tempos, acc = [], 0.0
    alvos = [(k + 0.5) * tot / n for k in range(n)]
    for x, b in faixas:
        tempos += [x + (t - acc) for t in alvos if acc <= t < acc + (b - x)]
        acc += b - x
    imgs = [quadro(video, t) for t in tempos]
    tipo, prova = classificar(imgs)
    m = medir(imgs, tipo)
    res = {"fundo": tipo, "prova": prova, "medidas": m, **recortes(m, tipo)}
    if tipo == "verde":
        res["chave"] = chave(imgs)
        res["aparar"] = aparar(imgs)
    if tipo == "preto":
        res["aviso"] = "fundo preto (verde já apagado no OBS): tratado como fundo normal, sem recorte."
    json.dump(res, open(saida, "w", encoding="utf-8"), ensure_ascii=False, indent=1)
    print(json.dumps({k: res[k] for k in ("fundo", "prova")}, ensure_ascii=False), res.get("aviso", ""))


if __name__ == "__main__":
    main()
