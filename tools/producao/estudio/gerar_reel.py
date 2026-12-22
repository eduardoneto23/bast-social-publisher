"""Plano de UM reel vertical avulso a partir de uma ficha da produção (o gerar_reels.py é o da série de 20 dicas).

uso: gerar_reel.py <producao.json> <pasta_trabalho>
A ficha diz, com caminhos relativos à pasta da produção:
  webcam, trilha (faixa da voz), transcricao (transcrever.py --pedacos), depara (alinhar.py), catalogo (cenas),
  saida, e "cenas": lista de cenas em ordem, cada uma com
    nome, tipo ("broll" | "cam" = CTA com você grande), secoes (blocos do roteiro), frases ([ini, fim] opcional,
    fatia das frases das seções), textos [[texto, âncora]], cenas_apoio [[âncora, [assuntos...]]] (cena de apoio
    escolhida pelo contexto da fala no catálogo), marcadores [[alvo na tela, âncora, rótulo]], selo [texto, âncora],
    demo (s só de jogo no fim da cena).
Tudo o que foi aprovado no teste do REEL 02 vale aqui: melhor tomada (de-para), cenas pelo contexto com memória de uso,
textos/destaques presos à palavra (um por vez, faixa abaixo do jogo), cortes precisos entre palavras, webcam sem
fundo quando a gravação é verde (o montar detecta sozinho).
"""
import json, sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import gerar_reels as gr


def main():
    ficha = Path(sys.argv[1])
    cfg = json.loads(ficha.read_text(encoding="utf-8"))
    pasta = Path(cfg["pasta"])
    work = Path(sys.argv[2])
    gr.PALAVRAS = [w for s in json.load(open(pasta / cfg["transcricao"], encoding="utf-8")) for w in s["words"]]
    gr.CATALOGO[:] = json.load(open(pasta / cfg["catalogo"], encoding="utf-8"))["cenas"]
    gr.USO.clear()
    dep = json.load(open(pasta / cfg["depara"], encoding="utf-8"))
    # ajustes à mão da ficha: {"CENA 3": {"0": [[ini, fim], ...]}} (frase improvisada que o de-para não achou etc.)
    for s_ in dep:
        for k, tr in cfg.get("ajustes", {}).get(s_["secao"], {}).items():
            f = s_["frases"][int(k)]
            f["_trechos"] = tr
            f["escolhida"] = {"ini": tr[0][0], "fim": tr[-1][1], "nota": 1.0, "texto": "(ajuste da ficha)"}
    secs = {s["secao"]: [f for f in s["frases"] if f.get("escolhida")] for s in dep}
    seg = lambda fs: [t for f in fs for t in (f.get("_trechos") or [[round(f["escolhida"]["ini"], 2),
                                                                      round(f["escolhida"]["fim"], 2)]])]
    cenas, todas = [], []
    for cc in cfg["cenas"]:
        fs = [f for s in cc["secoes"] for f in secs[s]]
        if "frases" in cc:
            fs = fs[cc["frases"][0]:cc["frases"][1]]
        todas += fs
        falas = seg(fs)
        artes = []
        for txt, anc in cc.get("textos", []):
            t0, fim = gr.ancorar(anc, falas)
            artes.append({"tipo": "palavra", "texto": txt, "em": round(t0 - 0.1, 2),
                          "ate": round(max(t0 + 1.0, min(fim + 0.25, t0 + 3.5)), 2),
                          "x": 540, "y": gr.Y_TEXTO if cc.get("tipo") != "cam" else 330,
                          "size": gr.TAM_TEXTO if cc.get("tipo") != "cam" else 92})
        if cc.get("selo"):
            t0, _ = gr.ancorar(cc["selo"][1], falas)
            artes.append({"tipo": "selo", "texto": cc["selo"][0], "cor": [255, 150, 40], "em": round(t0, 2),
                          "ate": round(t0 + 2.0, 2), "x": 30, "y": gr.GAME_Y + 24})
        for alvo, anc, rot in cc.get("marcadores", []):
            t0, fim = gr.ancorar(anc, falas)
            artes.append({"tipo": "marcador", "alvo": alvo, "texto": rot, "so_ocr": True, "em": round(t0, 2),
                          "ate": round(min(fim + 0.2, t0 + 2.8), 2), "cx": 540, "cy": gr.GAME_Y + gr.GAME_H / 2})
        for grupo in (("palavra", "botao"), ("marcador",)):
            gr._um_por_vez(sorted([a for a in artes if a["tipo"] in grupo], key=lambda a: a["em"]))
        if cc.get("tipo") == "cam":
            cenas.append({"nome": cc["nome"], "modo": "cam", "zoom_v": [1.0, 1.0], "centro_x": 960, "fala": falas,
                          "artes": artes, "respiro": 0.35})
        else:
            demo = cc.get("demo", 0.0)
            cl = gr.clipes_por_contexto([(a, t) for a, t in cc["cenas_apoio"]], falas, extra_fim=demo)
            cena = {"nome": cc["nome"], "modo": "broll", "fala": falas, "clipes": cl, "artes": artes, "respiro": 0.0}
            if demo:
                cena["demo"] = demo
            if cc.get("webcam") == "oculta":  # ex.: você pediu na gravação "só o tutorial na tela"
                cena["webcam"] = "oculta"
            cenas.append(cena)
    # fim de frase (respiro natural) e palavras vizinhas (corte preciso, nunca leva o começo da próxima palavra)
    fins = {round((f.get("_trechos") or [[f["escolhida"]["ini"], f["escolhida"]["fim"]]])[-1][1], 2) for f in todas}
    for c in cenas:
        c["fim_frase"] = [round(t[1], 2) in fins for t in c["fala"]]
        viz = []
        for a, b in (t[:2] for t in c["fala"]):
            ant = [w[1] for w in gr.PALAVRAS if a - 1.5 < w[1] <= a + 0.02]
            prox = [w[0] for w in gr.PALAVRAS if b - 0.02 <= w[0] < b + 1.5]
            viz.append([max(ant) if ant else None, min(prox) if prox else None])
        c["vizinhas"] = viz
    work.mkdir(parents=True, exist_ok=True)
    plano = {"pasta": str(pasta).replace("\\", "/"), "webcam": cfg["webcam"], "trilha_voz": cfg.get("trilha", 0),
             "formato": "vertical", "nome": cfg.get("nome", "REEL"), "trabalho": str(work).replace("\\", "/"),
             "saida": str(pasta / cfg["saida"]).replace("\\", "/"), "cenas": cenas}
    (work / "plano.json").write_text(json.dumps(plano, ensure_ascii=False, indent=1), encoding="utf-8")
    for c in cenas:
        print(c["nome"], [f"{a:.1f}-{b:.1f}" for a, b in (t[:2] for t in c["fala"])])
        for k in c.get("clipes", []):
            print("    ", k.get("em"), Path(k["arquivo"]).name[:34], k["ini"], "::", k.get("_mostra"))
        for a in c["artes"]:
            print("      arte", a["tipo"], (a.get("texto") or a.get("alvo") or "").replace("|", " "), a.get("em"), a.get("ate"))


if __name__ == "__main__":
    main()
