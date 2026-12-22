"""QA de enquadramento da webcam no vídeo final (regra: cabelo, rosto inteiro, queixo e ombros sempre visíveis).

uso: qa_enquadramento.py <saida_sem_extensao> <video1.mp4> [video2.mp4 ...] [--passo 0.5] [--layout janela|recorte]
     [--transicoes t1,t2,...]  (instantes de entrada/saída animada, ignorados ±0,45 s)
Amostra um quadro a cada --passo s, acha o rosto (OpenCV, frontal) e mede, dentro da área da webcam em que ele
está (janela do topo ou CTA), a margem acima do topo da cabeça e abaixo do queixo:
  topo da cabeça ≈ topo do rosto detectado − 0,36 × altura do rosto (calibrado na webcam do BAST, cabelo incluso);
  queixo         ≈ base do rosto detectado + 0,12 × altura do rosto.
Rosto de personagem do jogo não conta: vale o rosto dentro da janela; o do CTA só quando é grande (> 200 px).
Falha: margem < 3% da altura da área, rosto fora do centro (> 22% da largura) ou rosto saindo da área.
Gera <saida>.json, <saida>.txt e <saida>_folha.jpg (quadros com as medidas desenhadas, para conferir a olho).
"""
import json, subprocess, sys
from pathlib import Path
import cv2
import numpy as np

FF = r"C:\Users\duhpl\AppData\Local\Microsoft\WinGet\Packages\yt-dlp.FFmpeg_Microsoft.Winget.Source_8wekyb3d8bbwe\ffmpeg-N-127043-g5a54fcf75e-win64-gpl\bin\ffmpeg.exe"
W, H = 1080, 1920
# áreas da webcam no perfil BAST_VERTICAL_V1 (montar.py): janela do topo e CTA "contain"
AREAS = {"janela": (47 + 6, 24 + 6, 1033 - 6, 584 - 6), "cta": (0, 511, 1080, 1408)}
# webcam sem fundo (--layout recorte): a pessoa fica acima do painel da gameplay (o queixo tem que aparecer acima
# dele) ou, no CTA, grande sobre o fundo da marca (cabeça inteira acima da base esmaecida)
AREAS_RECORTE = {"janela": (0, 0, 1080, 596), "cta": (0, 300, 1080, 1670)}
TOPO, QUEIXO = 0.36, 0.25   # queixo com barba: base do rosto detectado + 25% (calibrado na grade da gravação)
cascata = cv2.CascadeClassifier(cv2.data.haarcascades + "haarcascade_frontalface_default.xml")


def quadros(video, passo):
    raw = subprocess.run([FF, "-v", "error", "-i", str(video), "-vf", f"fps=1/{passo},scale={W}:{H}", "-f", "rawvideo",
                          "-pix_fmt", "bgr24", "-"], capture_output=True, check=True).stdout
    n = len(raw) // (W * H * 3)
    return [np.frombuffer(raw[i * W * H * 3:(i + 1) * W * H * 3], np.uint8).reshape(H, W, 3) for i in range(n)]


def medir(img):
    g = cv2.cvtColor(img, cv2.COLOR_BGR2GRAY)
    faces = cascata.detectMultiScale(g, 1.1, 6, minSize=(90, 90))
    if len(faces) == 0:
        return None
    jan = AREAS["janela"]
    na_janela = [f for f in faces if jan[1] <= f[1] + f[3] / 2 <= jan[3] and f[3] > 120]
    grandes = [f for f in faces if f[3] > 200 and AREAS["cta"][1] <= f[1] + f[3] / 2 <= AREAS["cta"][3]]
    if na_janela:
        nome, f = "janela", max(na_janela, key=lambda f: f[3])
    elif grandes:
        nome, f = "cta", max(grandes, key=lambda f: f[3])
    else:
        return None  # só rosto de personagem do jogo (ou nenhum)
    x, y, w, h = f
    cx, cy = x + w / 2, y + h / 2
    ax0, ay0, ax1, ay1 = AREAS[nome]
    topo, queixo = y - TOPO * h, y + h * (1 + QUEIXO)
    ah, aw = ay1 - ay0, ax1 - ax0
    m_topo, m_queixo = (topo - ay0) / ah, (ay1 - queixo) / ah
    desvio = abs(cx - (ax0 + ax1) / 2) / aw
    falhas = []
    if m_topo < 0.03:
        falhas.append("cabelo/topo da cabeça cortado ou colado na borda")
    if m_queixo < 0.03:
        falhas.append("queixo cortado ou colado na borda")
    if desvio > 0.22 and AREAS is not AREAS_RECORTE:  # sem fundo, ir para o lado é decisão de composição
        falhas.append("rosto fora do centro")
    if x < ax0 or x + w > ax1:
        falhas.append("rosto saindo pela lateral")
    return {"area": nome, "rosto": [int(x), int(y), int(w), int(h)], "margem_topo": round(m_topo, 3),
            "margem_queixo": round(m_queixo, 3), "desvio_centro": round(desvio, 3), "falhas": falhas,
            "rosto_altura_rel": round(h / ah, 3)}


def main():
    args = [a for a in sys.argv[1:]]
    passo = 0.5
    global AREAS
    if "--layout" in args:
        i = args.index("--layout")
        if args[i + 1] == "recorte":
            AREAS = AREAS_RECORTE
        del args[i:i + 2]
    ignorar = []  # instantes de entrada/saída animada da pessoa (deslizando de trás do painel): não é enquadramento
    if "--transicoes" in args:
        i = args.index("--transicoes")
        ignorar = [float(x) for x in args[i + 1].split(",") if x]
        del args[i:i + 2]
    if "--passo" in args:
        i = args.index("--passo"); passo = float(args[i + 1]); del args[i:i + 2]
    saida, videos = args[0], args[1:]
    res, folha, linhas = [], [], []
    for v in videos:
        qs = quadros(v, passo)
        med = []
        for k, img in enumerate(qs):
            m = medir(img)
            if m and any(abs(k * passo - t) <= 0.45 for t in ignorar):
                m = None
            if m:
                m["t"] = round(k * passo, 2)
                med.append(m)
                if m["falhas"] or k % 8 == 0:
                    im = img.copy()
                    x, y, w, h = m["rosto"]
                    ax0, ay0, ax1, ay1 = AREAS[m["area"]]
                    cv2.rectangle(im, (ax0, ay0), (ax1, ay1), (255, 255, 0), 4)
                    cv2.rectangle(im, (x, y), (x + w, y + h), (0, 255, 0), 3)
                    cv2.line(im, (x, int(y - TOPO * h)), (x + w, int(y - TOPO * h)), (0, 0, 255), 3)
                    cv2.line(im, (x, int(y + (1 + QUEIXO) * h)), (x + w, int(y + (1 + QUEIXO) * h)), (0, 0, 255), 3)
                    cv2.putText(im, f"{Path(v).name[:8]} {m['t']}s {'FALHA' if m['falhas'] else 'ok'}", (20, 1890),
                                cv2.FONT_HERSHEY_SIMPLEX, 1.6, (0, 0, 255) if m["falhas"] else (0, 255, 0), 4)
                    folha.append(cv2.resize(im, (270, 480)))
        ruins = [m for m in med if m["falhas"]]
        por_area = {a: [m for m in med if m["area"] == a] for a in AREAS}
        resumo = {a: {"quadros": len(ms), "margem_topo_min": min((m["margem_topo"] for m in ms), default=None),
                      "margem_queixo_min": min((m["margem_queixo"] for m in ms), default=None),
                      "rosto_altura_rel_med": round(float(np.median([m["rosto_altura_rel"] for m in ms])), 3) if ms else None}
                  for a, ms in por_area.items()}
        res.append({"video": str(v), "quadros_com_rosto": len(med), "falhas": ruins, "resumo": resumo})
        linhas.append(f"{Path(v).name}: {len(med)} quadros com rosto, {len(ruins)} com falha  ·  " +
                      "  ·  ".join(f"{a}: topo mín {r['margem_topo_min']}, queixo mín {r['margem_queixo_min']}, "
                                   f"rosto ≈ {r['rosto_altura_rel_med']} da altura" for a, r in resumo.items() if r["quadros"]))
        for m in ruins:
            linhas.append(f"   {m['t']:6.1f}s [{m['area']}] {', '.join(m['falhas'])} (topo {m['margem_topo']}, queixo {m['margem_queixo']})")
    json.dump(res, open(saida + ".json", "w", encoding="utf-8"), ensure_ascii=False, indent=1)
    open(saida + ".txt", "w", encoding="utf-8").write("\n".join(linhas))
    if folha:
        col = 10
        while len(folha) % col:
            folha.append(np.zeros_like(folha[0]))
        cv2.imwrite(saida + "_folha.jpg", np.vstack([np.hstack(folha[i:i + col]) for i in range(0, len(folha), col)]))
    print("\n".join(linhas))


if __name__ == "__main__":
    main()
