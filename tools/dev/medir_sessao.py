"""Mede uma sessão do Claude Code pelo transcript (.jsonl): chamadas ao modelo, tokens (entrada, saída, cache lido e
criado), ferramentas, imagens/folhas abertas, tentativas de entrega e duração. É a mesma conta usada na linha de base
das tarefas agendadas, para comparar antes e depois por vídeo e por etapa.

Uso: python medir_sessao.py <sessao.jsonl | id da sessão> [...]   (o id é procurado em ~/.claude/projects/*/)
Saída: uma linha JSON por sessão.
"""
import collections
import glob
import json
import os
import re
import sys
from datetime import datetime


def achar(ref):
    if os.path.exists(ref):
        return ref
    achados = glob.glob(os.path.join(os.path.expanduser("~"), ".claude", "projects", "*", ref + ".jsonl"))
    if not achados:
        raise SystemExit(f"sessão não encontrada: {ref}")
    return achados[0]


def medir(path):
    u = collections.Counter()
    vistos, chamadas, ferramentas, imagens, entregas, t0, t1, modelos = set(), 0, 0, 0, 0, None, None, set()
    abertas = collections.Counter()
    for linha in open(path, encoding="utf-8"):
        try:
            e = json.loads(linha)
        except json.JSONDecodeError:
            continue
        ts = e.get("timestamp")
        if ts:
            t0 = t0 or ts
            t1 = ts
        m = e.get("message") or {}
        if e.get("type") != "assistant" or not isinstance(m, dict):
            continue
        mid = m.get("id")
        if mid and mid not in vistos:
            vistos.add(mid)
            chamadas += 1
            for k in ("input_tokens", "output_tokens", "cache_read_input_tokens", "cache_creation_input_tokens"):
                u[k] += (m.get("usage") or {}).get(k, 0) or 0
            if m.get("model"):
                modelos.add(m["model"])
        for c in m.get("content") or []:
            if not isinstance(c, dict) or c.get("type") != "tool_use":
                continue
            ferramentas += 1
            s = json.dumps(c.get("input", {}), ensure_ascii=False)
            if c.get("name") == "Read" and re.search(r"\.(jpe?g|png)", s, re.I):
                imagens += 1
                abertas[re.sub(r".*[\\/]", "", c["input"].get("file_path", ""))] += 1
            if re.search(r"steps/[a-z\-]+/complete|pacote_edicao\.py\"?\s+completar|pacote_edicao\.py completar", s):
                entregas += 1
    dur = None
    if t0 and t1:
        f = lambda x: datetime.fromisoformat(x.replace("Z", "+00:00"))
        dur = round((f(t1) - f(t0)).total_seconds())
    return {"sessao": os.path.basename(path)[:-6], "chamadas": chamadas, "ferramentas": ferramentas, "imagens": imagens,
            "entregas": entregas, "segundos": dur, "modelos": sorted(modelos), **u, "abertas": dict(abertas)}


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    for ref in sys.argv[1:]:
        print(json.dumps(medir(achar(ref)), ensure_ascii=False))
