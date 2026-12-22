"""Compara um plano de edição com a referência aprovada (homologação): quanto do horizontal coincide, quais verticais
caem nos mesmos momentos, distância da thumbnail e do teaser. Não julga qualidade sozinho: aponta onde olhar.

Uso: python comparar_planos.py <referencia.json> <plano.json>   -> JSON no stdout
"""
import json
import sys


def carregar(p):
    with open(p, encoding="utf-8-sig") as f:
        return json.load(f)


def uniao(faixas):
    out = []
    for a, b in sorted(faixas):
        if out and a <= out[-1][1]:
            out[-1][1] = max(out[-1][1], b)
        else:
            out.append([a, b])
    return out


def total(faixas):
    return sum(b - a for a, b in uniao(faixas))


def intersecao(x, y):
    x, y = uniao(x), uniao(y)
    return sum(max(0, min(b, d) - max(a, c)) for a, b in x for c, d in y)


def faixa_vertical(v):
    return [v["inicio"], v["fim"]]


def comparar(ref, novo):
    hr, hn = ref["horizontal"]["trechos"], novo["horizontal"]["trechos"]
    inter = intersecao(hr, hn)
    vr = [faixa_vertical(v) for v in ref.get("verticais", [])]
    vn = [faixa_vertical(v) for v in novo.get("verticais", [])]
    achados = []
    for i, r in enumerate(vr):
        melhor = max(((intersecao([r], [n]) / max(1e-6, min(r[1] - r[0], n[1] - n[0])), j) for j, n in enumerate(vn)), default=(0, None))
        achados.append({"referencia": i + 1, "momento": r, "gancho_ref": ref["verticais"][i].get("gancho"),
                        "coincide_com": (melhor[1] + 1) if melhor[0] >= 0.3 else None,
                        "gancho_novo": novo["verticais"][melhor[1]].get("gancho") if melhor[0] >= 0.3 else None})
    tr, tn = (ref.get("thumbnail") or {}).get("segundo"), (novo.get("thumbnail") or {}).get("segundo")
    ter, ten = ref["horizontal"].get("teaser"), novo["horizontal"].get("teaser")
    return {
        "horizontal_min": {"referencia": round(total(hr) / 60, 1), "novo": round(total(hn) / 60, 1)},
        "horizontal_coincide": {"da_referencia": round(inter / max(1, total(hr)), 2), "do_novo": round(inter / max(1, total(hn)), 2)},
        "verticais": {"referencia": len(vr), "novo": len(vn), "coincidentes": sum(1 for a in achados if a["coincide_com"])},
        "verticais_detalhe": achados,
        "verticais_novos": [{"momento": faixa_vertical(v), "gancho": v.get("gancho"), "nota": v.get("nota")} for v in novo.get("verticais", [])],
        "thumbnail_s": {"referencia": tr, "novo": tn, "frase_ref": (ref.get("thumbnail") or {}).get("frase"), "frase_nova": (novo.get("thumbnail") or {}).get("frase")},
        "teaser": {"referencia": ter, "novo": ten},
        "titulo": {"referencia": ref.get("titulo"), "novo": novo.get("titulo")},
        "voz_abaixar": {"referencia": len(ref.get("voz_abaixar", [])), "novo": len(novo.get("voz_abaixar", []))},
        "webcam_oculta": {"referencia": len(ref.get("webcam_oculta", [])), "novo": len(novo.get("webcam_oculta", []))},
        "falas_por_vertical": [len(v.get("falas", [])) for v in novo.get("verticais", [])],
        "revisao_humana": {"referencia": ref.get("revisao_humana"), "novo": novo.get("revisao_humana")},
    }


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    print(json.dumps(comparar(carregar(sys.argv[1]), carregar(sys.argv[2])), ensure_ascii=False, indent=1))
