"""Renderiza um vídeo a partir de um plano de edição (JSON), só com ffmpeg. Nunca altera o original.

Uso: python render.py <plano.json>

Plano (todos os tempos em segundos do ORIGINAL):
{
  "ffmpeg": "caminho do ffmpeg",
  "source": "gravação original",
  "output": "arquivo final .mp4",
  "mode": "horizontal" | "vertical",
  "segments": [[ini, fim], ...],              # trechos mantidos, na ordem de montagem
  "game_track": 1, "mic_track": 2,             # índices das faixas de áudio (a:N)
  "game_gain_db": 0,                           # ajuste do volume do jogo na mixagem (ex.: -6 = mais baixo)
  "cam": {"x": 0, "y": 0, "w": 372, "h": 268}, # área da webcam no quadro 1920x1080
  "cam_hide": [[ini, fim], ...],               # webcam fora (ausente, outra pessoa, constrangedor)
  "mic_duck": [[ini, fim], ...],               # tosse/pigarro: voz abaixada nesse instante, com fade
  "mic_gain_db": 12,                           # ganho da voz antes da compressão
  "loudness": -14,                             # LUFS integrado alvo
  "fps": 60,
  # só vertical:
  "focus_x": 0.5,                              # centro horizontal da ação (0 = esquerda, 1 = direita)
  "hook": "FRASE DO GANCHO",                   # texto na tela nos primeiros segundos
  "captions": [{"start": s, "end": s, "text": "..."}],  # tempos do ORIGINAL; viram tempos do corte
                                               # (instante que entra 2 vezes, ex. gancho repetido no payoff, legenda 2 vezes)
  "segment_texts": [{"segment": k, "text": "10 SEGUNDOS ANTES...", "seconds": 1.8, "delay": 0}],  # texto no começo do trecho k
  "segment_fx": [null, {"rewind": true, "seconds": 0.6}, ...],  # alinhado a "segments": flashback no começo do trecho
  "segment_speed": [1, 0.4, ...],              # alinhado a "segments": 0.4 = câmera lenta (voz/jogo com atempo)
  "stickers": [{"at": s, "image": "x.png", "seconds": 1.2, "x": 80, "y": 700, "w": 200, "rise": 90, "rotate": 0}],
                                               # figurinha num instante do original (ex.: na palavra "dinheiro")
  "insets": [{"start": s, "end": s, "crop": [x, y, w, h], "w": 560, "x": 260, "y": 640}],
                                               # ampliação de um pedaço do quadro (ex.: contador do HUD) nesse intervalo
  "fonts_dir": "C:/Windows/Fonts"
}

Áudio: voz com passa-alta, compressão moderada e limitador; jogo com ducking (sidechain da voz);
mixagem normalizada (loudnorm em duas passadas) a -14 LUFS e -1 dBTP.
"""
import json
import os
import re
import subprocess
import sys


def overlaps(a, b, c, d):
    return max(a, c) < min(b, d)


def split_by(segments, intervals):
    """Quebra os trechos nas bordas dos intervalos; devolve (ini, fim, dentro_do_intervalo)."""
    out = []
    for s, e in segments:
        cuts = sorted({s, e, *[p for i in intervals for p in i if s < p < e]})
        for a, b in zip(cuts, cuts[1:]):
            if b - a < 0.05:
                continue
            inside = any(overlaps(a, b, i0, i1) for i0, i1 in intervals)
            out.append((a, b, inside))
    return out


def ts(t):
    h, rem = divmod(t, 3600)
    m, s = divmod(rem, 60)
    return f"{int(h)}:{int(m):02d}:{s:05.2f}"


def ass_escape(text):
    return text.replace("\\", "").replace("{", "(").replace("}", ")")


def build_ass(plan, pieces, path):
    """Legendas palavra a palavra (2-4 palavras por linha) + gancho, nos tempos do corte."""
    # Mapa original -> tempo do corte.
    offsets, acc = [], 0.0
    for (a, b, _), v in zip(pieces, piece_speeds(plan, pieces)):
        offsets.append((a, b, acc, v))
        acc += (b - a) / v

    def cut_spans(s0, e0):
        """Cada trecho que contém [s0, e0] vira um intervalo no corte: um mesmo instante do original pode entrar
        mais de uma vez (gancho que reaparece no payoff), e a legenda aparece nas duas vezes."""
        spans = []
        for a, b, off, v in offsets:
            s, e = max(s0, a), min(e0, b)
            if e - s > 0.05:
                spans.append((off + (s - a) / v, off + (e - a) / v))
        merged = []
        for s, e in spans:  # trechos vizinhos no original e no corte (quebra da webcam): uma legenda só
            if merged and abs(s - merged[-1][1]) < 0.02:
                merged[-1] = (merged[-1][0], e)
            else:
                merged.append((s, e))
        return merged

    p = load_profile(plan)
    H = p["canvas"]["h"]
    cap, hk = p["captions"], p["hook"]
    # Legenda: base na parte de baixo da área da gameplay (acima da faixa preta); gancho no topo dessa área.
    cap_margin = H - cap["baseline_y"]
    if cap["baseline_y"] > p["safe_bottom"]["y"]:
        raise SystemExit("O perfil põe a legenda dentro da faixa preta reservada; corrija captions.baseline_y.")
    lines = [
        "[Script Info]", "ScriptType: v4.00+", f"PlayResX: {p['canvas']['w']}", f"PlayResY: {H}", "WrapStyle: 0", "",
        "[V4+ Styles]",
        "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding",
        f"Style: Cap,{cap['font']},{cap['size']},&H00FFFFFF,&H0059DEFF,&H00000000,&H64000000,0,0,0,0,100,100,0,0,1,{cap['outline']},2,2,70,70,{cap_margin},1",
        f"Style: Hook,{hk['font']},{hk['size']},&H0059DEFF,&H00FFFFFF,&H00000000,&H96000000,0,0,0,0,100,100,0,0,3,4,0,8,70,70,{hook_top(p, bool(pieces) and pieces[0][2])},1",
        "", "[Events]", "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text",
    ]
    if plan.get("hook"):
        # Gancho em amarelo; a palavra marcada com *asterisco* fica branca para destacar.
        hook = re.sub(r"\*(.+?)\*", r"{\\c&H00FFFFFF&}\1{\\c&H0059DEFF&}", ass_escape(plan["hook"]))
        lines.append(f"Dialogue: 1,{ts(0)},{ts(min(hk.get('seconds', 3.0), acc))},Hook,,0,0,0,,{hook}")
    for cap in plan.get("captions", []):
        text = ass_escape(cap["text"]).upper()
        # Destaque amarelo para palavras marcadas com *asterisco*.
        text = re.sub(r"\*(.+?)\*", r"{\\c&H0059DEFF&}\1{\\c&H00FFFFFF&}", text)
        for s, e in cut_spans(cap["start"], cap["end"]):
            lines.append(f"Dialogue: 0,{ts(s)},{ts(e)},Cap,,0,0,0,,{text}")
    # Textos de trecho (ex.: "10 SEGUNDOS ANTES..." no começo do contexto): no topo da gameplay, com entrada curta.
    starts = segment_starts(plan)
    for item in plan.get("segment_texts", []):
        k = item["segment"]
        if not 0 <= k < len(starts):
            continue
        s = starts[k] + item.get("delay", 0.0)
        e = min(s + item.get("seconds", 1.8), acc)
        label = re.sub(r"\*(.+?)\*", r"{\\c&H00FFFFFF&}\1{\\c&H0059DEFF&}", ass_escape(item["text"]))
        lines.append(f"Dialogue: 2,{ts(s)},{ts(e)},Hook,,0,0,0,,{{\\fad(120,160)}}{label}")
    with open(path, "w", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n")


def segment_starts(plan):
    """Início de cada trecho do plano no tempo do corte (a quebra pela webcam não muda as durações)."""
    out, acc = [], 0.0
    for (a, b), v in zip(plan["segments"], segment_speeds(plan)):
        out.append(acc)
        acc += (b - a) / v
    return out


def segment_speeds(plan):
    """Velocidade de cada trecho ("segment_speed", alinhado a "segments"; 0.5 = câmera lenta). Padrão 1."""
    raw = plan.get("segment_speed", [])
    return [min(max(float(raw[k] or 1.0), 0.25), 2.0) if k < len(raw) else 1.0 for k in range(len(plan["segments"]))]


def piece_speeds(plan, pieces):
    """Velocidade de cada pedaço: os pedaços saem dos trechos em ordem (a quebra pela webcam só divide um trecho)."""
    speeds, k, out = segment_speeds(plan), 0, []
    segs = plan["segments"]
    for a, b, _ in pieces:
        while k < len(segs) and not (segs[k][0] - 1e-6 <= a and b <= segs[k][1] + 1e-6):
            k += 1
        out.append(speeds[k] if k < len(segs) else 1.0)
        if k < len(segs) and abs(b - segs[k][1]) < 1e-6:
            k += 1  # fim do trecho: o próximo pedaço é do trecho seguinte (mesmo que repita o mesmo intervalo)
    return out


def atempo(v):
    """atempo aceita 0.5..2 por filtro: encadeia para velocidades menores (mantém o tom da voz)."""
    parts = []
    while v < 0.5:
        parts.append("atempo=0.5")
        v /= 0.5
    parts.append(f"atempo={v:.4f}")
    return ",".join(parts)


def rewind_filter(plan):
    """Volta no tempo (trecho com "rewind"): o começo do trecho fica dessaturado e com grão leve, sinal de flashback."""
    starts = segment_starts(plan)
    parts = []
    for k, item in enumerate(plan.get("segment_fx", [])):
        if item and item.get("rewind") and k < len(starts):
            s, e = starts[k], starts[k] + item.get("seconds", 0.6)
            parts.append(f"eq=saturation=0.15:brightness=-0.06:contrast=1.15:enable='between(t,{s:.3f},{e:.3f})',"
                         f"noise=alls=18:allf=t:enable='between(t,{s:.3f},{e:.3f})'")
    return ",".join(parts)


def filter_path(p):
    return p.replace("\\", "/").replace(":", "\\:")


PROFILES_DIR = os.path.join(os.path.dirname(os.path.abspath(__file__)), "perfis")


def load_profile(plan):
    """Perfil de composição (padrão BAST_VERTICAL_V1). O plano pode sobrescrever chaves com "profile_overrides"."""
    name = plan.get("profile", "BAST_VERTICAL_V1")
    with open(os.path.join(PROFILES_DIR, name + ".json"), encoding="utf-8") as fh:
        profile = json.load(fh)
    for key, value in plan.get("profile_overrides", {}).items():
        if isinstance(value, dict) and isinstance(profile.get(key), dict):
            profile[key].update(value)
        else:
            profile[key] = value
    return profile


def focus_expr(plan, a, b, crop_w, x_min, x_max):
    """
    Posição x do recorte da gameplay acompanhando a ação. "focus" = [[segundo do original, x 0..1], ...]
    (interpolado em linha reta); sem keyframes, "focus_x" fixo. Sempre dentro de [x_min, x_max].
    """
    keys = sorted(plan.get("focus") or [[a, plan.get("focus_x", 0.5)]])

    def px(xn):
        return xn * 1920 - crop_w / 2

    local = [(t - a, px(x)) for t, x in keys]
    if len(local) == 1:
        expr = f"{local[0][1]:.1f}"
    else:
        expr = f"{local[-1][1]:.1f}"
        for (t0, x0), (t1, x1) in reversed(list(zip(local, local[1:]))):
            seg = f"{x0:.1f}+({x1 - x0:.1f})*(t-{t0:.3f})/{max(t1 - t0, 0.001):.3f}"
            expr = f"if(lt(t,{t1:.3f}),{seg},{expr})"
        expr = f"if(lt(t,{local[0][0]:.3f}),{local[0][1]:.1f},{expr})"
    return f"max({x_min},min({x_max},{expr}))"


def absent_area(p, game_y, game_h, safe_y):
    """Área da gameplay quando a webcam some: "expand" ocupa até o topo; "fit" usa absent_gameplay (zoom menor)."""
    mode = p.get("absent_webcam")
    if mode == "expand":
        return 0, safe_y
    if mode == "fit":
        g = p["absent_gameplay"]
        return g["y"], g["h"]
    return game_y, game_h


def hook_top(p, hide):
    """O gancho fica no topo da área da gameplay do primeiro trecho (com ou sem webcam)."""
    hk = p["hook"]
    if "offset" not in hk:
        return hk["top_y"]
    gy = absent_area(p, p["gameplay"]["y"], p["gameplay"]["h"], p["safe_bottom"]["y"])[0] if hide else p["gameplay"]["y"]
    return gy + hk["offset"]


def vertical_chain(plan, i, a, b, hide, cam, fps, speed=1.0):
    """
    Composição BAST_VERTICAL_V1 (1080x1920): webcam pequena no topo (só com o criador presente), gameplay no
    centro como protagonista, faixa preta embaixo sem nada desenhado (zona da interface das redes).
    """
    p = load_profile(plan)
    W, H = p["canvas"]["w"], p["canvas"]["h"]
    game_y, game_h = p["gameplay"]["y"], p["gameplay"]["h"]
    safe_y = p["safe_bottom"]["y"]
    if hide:
        game_y, game_h = absent_area(p, game_y, game_h, safe_y)

    # Recorte da gameplay no quadro 1920x1080 com a proporção da área, sem passar da ampliação máxima.
    crop_h = 1080
    crop_w = int(round(crop_h * W / game_h / 2)) * 2
    if W / crop_w > p.get("max_upscale", 1.5) + 1e-6:
        raise SystemExit(f"Ampliação de {W / crop_w:.2f}x passa do limite do perfil; use outra composição.")
    x_min = cam["x"] + cam["w"] if p.get("exclude_source_cam") else 0
    x_max = 1920 - crop_w
    if x_min > x_max:
        x_min = x_max
    xexpr = focus_expr(plan, a, b, crop_w, x_min, x_max)

    if p["canvas"].get("background") == "blur":
        # Fundo: o próprio vídeo ampliado para cobrir a tela, desfocado e um pouco escurecido (sem partes pretas).
        # O desfoque é feito em baixa resolução (mais leve) e depois ampliado.
        bg = (f"[bb{i}]scale=-2:{H // 4},crop={W // 4}:{H // 4},boxblur=12:2,eq=brightness=-0.03:saturation=1.15,"
              f"scale={W}:{H}:flags=bicubic,setsar=1,fps={fps}[bg{i}]")
    else:
        bg = f"color=c=black:s={W}x{H}:r={fps}:d={b - a:.3f}[bg{i}];[bb{i}]nullsink"
    out = [f"[vs{i}]null,split=3[ga{i}][ca{i}][bb{i}]",
           bg,
           f"[ga{i}]crop={crop_w}:{crop_h}:'{xexpr}':0,scale={W}:{game_h}:flags=lanczos,setsar=1[game{i}]",
           f"[bg{i}][game{i}]overlay=0:{game_y}:shortest=1[t{i}]"]
    if hide:
        out.append(f"[ca{i}]nullsink")
        out.append(f"[t{i}]setsar=1,fps={fps}[v{i}]")
    else:
        win = p["webcam_window"]
        border = win.get("border", 0)
        inner_h = win["h"] - 2 * border
        inner_w = int(round(inner_h * cam["w"] / cam["h"] / 2)) * 2
        out.append(f"[ca{i}]crop={cam['w']}:{cam['h']}:{cam['x']}:{cam['y']},scale={inner_w}:{inner_h}:flags=lanczos,"
                   f"pad={inner_w + 2 * border}:{inner_h + 2 * border}:{border}:{border}:color={win.get('border_color', 'black')}[cam{i}]")
        out.append(f"[t{i}][cam{i}]overlay=(W-w)/2:{win['top']},setsar=1,fps={fps}[v{i}]")
    return with_insets(plan, i, a, b, out, speed)


def with_insets(plan, i, a, b, out, speed=1.0):
    """
    "insets": ampliação de um pedaço do quadro original por cima da composição, num intervalo do original.
    Ex.: o contador de dinheiro do HUD mudando ({"start", "end", "crop": [x, y, w, h], "w": 560, "x": 260, "y": 640}).
    """
    items = [it for it in plan.get("insets", []) if overlaps(a, b, it["start"], it["end"])]
    if not items:
        return out
    n = 3 + len(items)
    labels = "".join(f"[ga{i}]" if k == 0 else f"[ca{i}]" if k == 1 else f"[bb{i}]" if k == 2 else f"[in{i}_{k - 3}]"
                     for k in range(n))
    out[0] = f"[vs{i}]null,split={n}{labels}"
    out[-1] = out[-1].replace(f"[v{i}]", f"[vp{i}]")
    prev = f"vp{i}"
    for k, it in enumerate(items):
        x0, y0, w0, h0 = it["crop"]
        s, e = (max(it["start"], a) - a) / speed, (min(it["end"], b) - a) / speed
        border = it.get("border", 6)
        out.append(f"[in{i}_{k}]crop={w0}:{h0}:{x0}:{y0},scale={it.get('w', 560)}:-2:flags=lanczos,"
                   f"pad=iw+{2 * border}:ih+{2 * border}:{border}:{border}:color={it.get('border_color', '0x9D2BFF')}[ins{i}_{k}]")
        nxt = f"v{i}" if k == len(items) - 1 else f"vi{i}_{k}"
        out.append(f"[{prev}][ins{i}_{k}]overlay={it.get('x', '(W-w)/2')}:{it.get('y', 640)}:"
                   f"enable='between(t,{s:.3f},{e:.3f})'[{nxt}]")
        prev = nxt
    return out


def sticker_inputs(plan, n_inputs):
    """Figurinhas (PNG com transparência) que aparecem por cima, presas a instantes do original (ex.: na palavra
    "dinheiro"). Cada uma vira uma entrada em loop; um instante que entra 2 vezes no corte mostra a figurinha 2 vezes."""
    args, items = [], []
    for st in plan.get("stickers", []):
        for start in cut_times(plan, st["at"])[:st.get("times", 99)]:  # "times": 1 = só a 1ª vez (ex.: só no gancho)
            dur = st.get("seconds", 1.2)
            args += ["-loop", "1", "-t", f"{dur:.3f}", "-i", st["image"]]
            items.append((n_inputs + len(items), start, dur, st))
    return args, items


def cut_times(plan, t):
    """Instantes do corte em que o instante t do original aparece (com a velocidade de cada pedaço)."""
    pieces = split_by(plan["segments"], plan.get("cam_hide", []))
    out, acc = [], 0.0
    for (a, b, _), v in zip(pieces, piece_speeds(plan, pieces)):
        if a <= t < b:
            out.append(acc + (t - a) / v)
        acc += (b - a) / v
    return out


def sticker_filters(items, vin):
    """Entrada suave (fade + subida curta) e saída em fade, na posição pedida; devolve (filtros, rótulo final)."""
    f, cur = [], vin
    for j, (idx, start, dur, st) in enumerate(items):
        w = st.get("w", 200)
        rise = st.get("rise", 90)
        rot = st.get("rotate", 0)
        rot_f = f",rotate={rot}*PI/180:c=none:ow=rotw({rot}*PI/180):oh=roth({rot}*PI/180)" if rot else ""
        f.append(f"[{idx}:v]format=rgba,scale={w}:-1:flags=lanczos{rot_f},fade=t=in:st=0:d=0.15:alpha=1,"
                 f"fade=t=out:st={max(dur - 0.3, 0.1):.3f}:d=0.3:alpha=1,setpts=PTS-STARTPTS+{start:.3f}/TB[stk{j}]")
        out = f"vst{j}"
        y = f"{st.get('y', 700)}-{rise}*min(t-{start:.3f},{dur:.3f})/{dur:.3f}"
        f.append(f"[{cur}][stk{j}]overlay={st.get('x', 100)}:'{y}':eof_action=pass:"
                 f"enable='between(t,{start:.3f},{start + dur:.3f})'[{out}]")
        cur = out
    return f, cur


def inputs_for(plan, pieces):
    """Uma entrada por trecho (-ss/-to no original): nada fica guardado na memória esperando a montagem."""
    args = []
    for a, b, _ in pieces:
        args += ["-ss", f"{a:.3f}", "-to", f"{b:.3f}", "-i", plan["source"]]
    return args + sticker_inputs(plan, len(pieces))[0]  # figurinhas depois dos trechos (índices n, n+1, ...)


def build(plan, measured=None):
    mode = plan["mode"]
    cam = plan.get("cam", {"x": 0, "y": 0, "w": 372, "h": 268})
    fps = plan.get("fps", 60)
    pieces = split_by(plan["segments"], plan.get("cam_hide", []))
    game, mic = plan.get("game_track", 1), plan.get("mic_track", 2)
    gain = plan.get("mic_gain_db", 12)
    duck = plan.get("mic_duck", [])

    f = []
    n = len(pieces)
    concat_in = []
    speeds = piece_speeds(plan, pieces)
    for i, (a, b, hide) in enumerate(pieces):
        v = speeds[i]
        # Tosse/pigarro: voz abaixada nesse instante (tempo local do trecho = original - início do trecho).
        local = [(max(d0 - a, 0), d1 - a) for d0, d1 in duck if overlaps(a, b, d0, d1)]
        duck_expr = "+".join(f"between(t,{x:.2f},{y:.2f})" for x, y in local) or "0"
        # Emendas: fade curtíssimo no começo e no fim de cada pedaço (o som não "para na hora" no corte).
        dur = (b - a) / v
        fades = f"afade=t=in:d=0.03,afade=t=out:st={max(dur - 0.05, 0):.3f}:d=0.05"
        tempo = f"{atempo(v)}," if abs(v - 1) > 1e-6 else ""
        f.append(f"[{i}:a:{mic}]aresample=48000,pan=mono|c0=0.5*c0+0.5*c1,highpass=f=80,"
                 f"volume='if({duck_expr},0.06,1)':eval=frame,volume={gain}dB,"
                 f"acompressor=threshold=-20dB:ratio=3:attack=10:release=150:makeup=1,"
                 f"alimiter=limit=0.9:level=disabled,asetpts=PTS-STARTPTS,{tempo}{fades}[m{i}]")
        f.append(f"[{i}:a:{game}]aresample=48000,asetpts=PTS-STARTPTS,{tempo}{fades}[g{i}]")
        trim = "setpts=PTS-STARTPTS" if abs(v - 1) < 1e-6 else f"setpts=(PTS-STARTPTS)/{v:.4f}"
        f.append(f"[{i}:v]{trim}[vs{i}]")
        trim = "null"
        if mode == "horizontal":
            if hide:
                # Webcam fora: amplia a gameplay só na área sem a webcam (16:9, sem barras, sem esticar).
                ch = 1080 - cam["h"]
                cw = int(ch * 16 / 9) // 2 * 2
                cx = 1920 - cw
                v = f"[vs{i}]{trim},crop={cw}:{ch}:{cx}:{cam['h']},scale=1920:1080:flags=lanczos,setsar=1,fps={fps}[v{i}]"
            else:
                v = f"[vs{i}]{trim},scale=1920:1080,setsar=1,fps={fps}[v{i}]"
            f.append(v)
        else:
            f.extend(vertical_chain(plan, i, a, b, hide, cam, fps, v))
        concat_in.append(f"[v{i}][m{i}][g{i}]")

    f.append("".join(concat_in) + f"concat=n={n}:v=1:a=2[vcat][mcat][gcat]")
    # Fades curtos nas emendas já vêm do corte limpo; o jogo abaixa quando a voz fala (ducking).
    f.append("[mcat]asplit=2[mkey][mmix]")
    f.append("[gcat][mkey]sidechaincompress=threshold=0.02:ratio=8:attack=20:release=400:makeup=1[gduck]")
    game_w = 0.8 * 10 ** (plan.get("game_gain_db", 0) / 20)  # "game_gain_db": -6 = jogo mais baixo na mixagem
    f.append(f"[mmix][gduck]amix=inputs=2:weights=1 {game_w:.4f}:normalize=0,afade=t=in:d=0.15[mixed]")

    target = plan.get("loudness", -14)
    if measured:
        f.append(f"[mixed]loudnorm=I={target}:TP=-1:LRA=11:measured_I={measured['input_i']}:measured_TP={measured['input_tp']}:"
                 f"measured_LRA={measured['input_lra']}:measured_thresh={measured['input_thresh']}:offset={measured['target_offset']}:"
                 f"linear=true,aresample=48000[aout]")
    else:
        f.append(f"[mixed]loudnorm=I={target}:TP=-1:LRA=11:print_format=json[aout]")

    vout = "[vcat]"
    if measured is not None and (rw := rewind_filter(plan)):
        f.append(f"[vcat]{rw}[vrw]")
        vout = "[vrw]"
    if measured is None:
        # 1ª passada só mede o áudio: o vídeo é descartado.
        f.append("[vcat]nullsink")
        return ";".join(f), None, pieces
    if plan.get("stickers"):
        _, items = sticker_inputs(plan, len(pieces))
        sf, last = sticker_filters(items, vout.strip("[]"))
        f.extend(sf)
        vout = f"[{last}]"
    if mode == "vertical" and (plan.get("captions") or plan.get("hook") or plan.get("segment_texts")):
        ass = os.path.splitext(plan["output"])[0] + ".ass"
        build_ass(plan, pieces, ass)
        fonts = plan.get("fonts_dir", "C:/Windows/Fonts")
        f.append(f"{vout}subtitles=filename='{filter_path(ass)}':fontsdir='{filter_path(fonts)}'[vsub]")
        vout = "[vsub]"
    return ";".join(f), vout, pieces


def run(cmd):
    p = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if p.returncode != 0:
        raise SystemExit("ffmpeg falhou:\n" + p.stderr[-3000:])
    return p


def preview(plan, second, out_png):
    """
    Prévia da composição antes do render: um quadro real no segundo pedido com o layout do perfil, gancho e
    uma legenda de exemplo; e uma cópia com as regiões desenhadas (webcam, gameplay, faixa reservada).
    """
    p = load_profile(plan)
    pieces = split_by([[second, second + 0.5]], plan.get("cam_hide", []))
    a, b, hide = pieces[0]
    cam = plan.get("cam", {"x": 0, "y": 0, "w": 372, "h": 268})
    f = ["[0:v]setpts=PTS-STARTPTS[vs0]", *vertical_chain(plan, 0, a, b, hide, cam, plan.get("fps", 60))]
    sample = dict(plan)
    sample["captions"] = [{"start": a, "end": b, "text": "LEGENDA DE *EXEMPLO*"}]
    ass = os.path.splitext(out_png)[0] + ".ass"
    build_ass(sample, pieces, ass)
    f.append(f"[v0]subtitles=filename='{filter_path(ass)}':fontsdir='{filter_path(plan.get('fonts_dir', 'C:/Windows/Fonts'))}'[comp]")
    graph = ";".join(f)
    run([plan["ffmpeg"], "-hide_banner", "-loglevel", "error", "-y", "-ss", f"{a:.3f}", "-to", f"{b:.3f}", "-i", plan["source"],
         "-filter_complex", graph, "-map", "[comp]", "-frames:v", "1", out_png])

    W = p["canvas"]["w"]
    gy, gh = (absent_area(p, p["gameplay"]["y"], p["gameplay"]["h"], p["safe_bottom"]["y"]) if hide
              else (p["gameplay"]["y"], p["gameplay"]["h"]))
    guides = os.path.splitext(out_png)[0] + "-guias.png"
    boxes = [
        f"drawbox=x=0:y={p['webcam_band']['y']}:w={W}:h={p['webcam_band']['h']}:color=cyan@0.9:t=6",
        f"drawbox=x=0:y={gy}:w={W}:h={gh}:color=lime@0.9:t=6",
        f"drawbox=x=0:y={p['safe_bottom']['y']}:w={W}:h={p['safe_bottom']['h']}:color=red@0.9:t=6",
    ]
    run([plan["ffmpeg"], "-hide_banner", "-loglevel", "error", "-y", "-i", out_png, "-vf", ",".join(boxes), guides])
    os.remove(ass)
    print(f"prévia: {out_png} | guias: {guides} | webcam {'oculta' if hide else 'visível'}")


def main():
    plan = json.load(open(sys.argv[1], encoding="utf-8"))
    if len(sys.argv) > 3 and sys.argv[2] == "--previa":
        preview(plan, float(sys.argv[3]), sys.argv[4] if len(sys.argv) > 4 else os.path.splitext(plan["output"])[0] + ".previa.png")
        return
    ff = plan["ffmpeg"]
    out = plan["output"]
    os.makedirs(os.path.dirname(out), exist_ok=True)

    # 1ª passada: só mede o loudness da mixagem.
    graph, vout, pieces = build(plan)
    graph_file = out + ".filtro1.txt"
    open(graph_file, "w", encoding="utf-8").write(graph)
    p = run([ff, "-hide_banner", "-nostats", *inputs_for(plan, pieces), "-/filter_complex", graph_file,
             "-map", "[aout]", "-f", "null", "-"])
    m = re.search(r"\{[^{}]*\"input_i\"[^{}]*\}", p.stderr, re.S)
    measured = json.loads(m.group(0))

    # 2ª passada: render final com o loudness corrigido.
    graph, vout, pieces = build(plan, measured)
    open(graph_file, "w", encoding="utf-8").write(graph)
    partial = out + ".part.mp4"
    run([ff, "-hide_banner", "-nostats", "-y", *inputs_for(plan, pieces), "-/filter_complex", graph_file,
         "-map", vout, "-map", "[aout]",
         "-c:v", "h264_nvenc", "-preset", "p6", "-tune", "hq", "-rc", "vbr", "-cq", "19", "-b:v", "0",
         "-profile:v", "high", "-pix_fmt", "yuv420p",
         "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", partial])
    os.replace(partial, out)
    os.remove(graph_file)

    edl = {"source": plan["source"], "pieces": [{"inicio": a, "fim": b, "webcam_oculta": h} for a, b, h in pieces],
           "duracao_s": round(sum((b - a) / v for (a, b, _), v in zip(pieces, piece_speeds(plan, pieces))), 2),
           "loudness_medido": measured}
    json.dump(edl, open(os.path.splitext(out)[0] + ".edl.json", "w", encoding="utf-8"), ensure_ascii=False, indent=1)
    print(f"ok: {out} ({edl['duracao_s']} s, {len(pieces)} trechos)")


if __name__ == "__main__":
    main()
