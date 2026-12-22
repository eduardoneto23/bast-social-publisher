"""Folhas de quadros com o tempo marcado, para catalogar o que cada trecho de cada vídeo mostra.

uso: catalogar_cenas.py <pasta_saida> <video1> [video2 ...] [--passo 3]
Gera <pasta_saida>/<video>_folha.jpg (um quadro a cada --passo s, com o tempo escrito) e os cortes de cena detectados
(ffmpeg, mudança de imagem > 0,3) em <video>_cortes.json. Quem olha as folhas descreve os trechos no catálogo
(catalogo_cenas.json): [{"arquivo", "ini", "fim", "mostra", "tags": [...], "qualidade": 1-3}]. O catálogo é feito uma
vez por vídeo e reaproveitado em todas as edições (sem rodar IA a cada render).
"""
import json, subprocess, sys
from pathlib import Path

FF = r"C:\Users\duhpl\AppData\Local\Microsoft\WinGet\Packages\yt-dlp.FFmpeg_Microsoft.Winget.Source_8wekyb3d8bbwe\ffmpeg-N-127043-g5a54fcf75e-win64-gpl\bin\ffmpeg.exe"
FP = FF.replace("ffmpeg.exe", "ffprobe.exe")
FONTE = "C\\:/Windows/Fonts/arialbd.ttf"


def main():
    a = sys.argv[1:]
    passo = 3.0
    if "--passo" in a:
        i = a.index("--passo"); passo = float(a[i + 1]); del a[i:i + 2]
    out, videos = Path(a[0]), a[1:]
    out.mkdir(parents=True, exist_ok=True)
    for v in videos:
        nome = Path(v).stem
        dur = float(subprocess.run([FP, "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", v],
                                   capture_output=True, text=True).stdout)
        n = int(dur // passo) + 1
        col = 10
        lin = (n + col - 1) // col
        vf = (f"fps=1/{passo},scale=384:216,drawtext=fontfile='{FONTE}':text='%{{eif\\:t\\:d}}s':x=6:y=6:"
              f"fontsize=26:fontcolor=yellow:box=1:boxcolor=black@0.6,tile={col}x{lin}")
        subprocess.run([FF, "-v", "error", "-y", "-i", v, "-vf", vf, "-frames:v", "1", str(out / f"{nome}_folha.jpg")], check=True)
        r = subprocess.run([FF, "-hide_banner", "-i", v, "-vf", "scale=320:-2,select='gt(scene,0.3)',showinfo", "-an",
                            "-f", "null", "-"], capture_output=True, text=True)
        cortes = [round(float(l.split("pts_time:")[1].split()[0]), 2) for l in r.stderr.splitlines() if "pts_time:" in l]
        (out / f"{nome}_cortes.json").write_text(json.dumps({"duracao": round(dur, 2), "cortes": cortes}), encoding="utf-8")
        print(nome, f"{dur:.0f}s", len(cortes), "cortes")


if __name__ == "__main__":
    main()
