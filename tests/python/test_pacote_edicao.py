"""Testes do completador do fluxo econômico (pacote_edicao.py), sem GPU nem ffmpeg.

Rodar: <python-producao>\\python.exe -m unittest discover -s tests\\python -v
"""
import contextlib
import io
import json
import os
import shutil
import sys
import tempfile
import time
import unittest
from argparse import Namespace

sys.path.insert(0, os.path.join(os.path.dirname(__file__), "..", "..", "tools", "producao"))
import pacote_edicao as pe  # noqa: E402


def palavras(inicio, texto, passo=0.4, p=0.95):
    return [{"start": inicio + i * passo, "end": inicio + i * passo + 0.3, "word": " " + w, "p": p}
            for i, w in enumerate(texto.split())]


TRANSCRICAO = {"segments": [
    {"start": 10.0, "end": 11.5, "text": "olha isso aqui mano", "words": palavras(10.0, "olha isso aqui mano")},
    {"start": 30.0, "end": 31.1, "text": "que isso cara!", "words": palavras(30.0, "que isso cara!")},
    {"start": 50.0, "end": 51.1, "text": "ha ha", "words": palavras(50.0, "ha ha", p=0.99)},
    {"start": 70.0, "end": 71.5, "text": "talvez seja algo", "words": palavras(70.0, "talvez seja algo", p=0.4)},
]}
PACOTE = {"duracao_s": 600, "candidatos": [{"id": "K01", "t": 28.0, "ate": 40.0}]}


class CompletarTests(unittest.TestCase):
    def setUp(self):
        self.pasta = tempfile.mkdtemp()
        os.makedirs(os.path.join(self.pasta, "pacote"))
        self._grava("transcricao.json", TRANSCRICAO)
        self._grava("analise.json", {"duracao_s": 600})
        self._grava(os.path.join("pacote", "pacote.json"), PACOTE)
        pe.gravar(os.path.join(self.pasta, "pacote", "transcricao_ids.json"), pe.transcricao_ids(self.pasta))

    def tearDown(self):
        shutil.rmtree(self.pasta, ignore_errors=True)

    def _grava(self, nome, dados):
        with open(os.path.join(self.pasta, nome), "w", encoding="utf-8") as f:
            json.dump(dados, f, ensure_ascii=False)

    def _completar(self, decisoes):
        self._grava("decisoes_edicao.json", decisoes)
        out = io.StringIO()
        code = 0
        with contextlib.redirect_stdout(out):
            try:
                pe.cmd_completar(Namespace(pasta=self.pasta, decisoes=None, saida=None))
            except SystemExit as e:
                code = e.code
        return code, json.loads(out.getvalue())

    def _plano(self):
        with open(os.path.join(self.pasta, "plano_edicao.json"), encoding="utf-8") as f:
            return json.load(f)

    BASE = {"titulo": "GTA 6 – Teste", "horizontal": {"teaser": "K01", "trechos": [[0, 100], "S0002+1/2"]},
            "voz_abaixar": ["W000008-W000009"], "thumbnail": {"segundo": 30, "frase": "OLHA ISSO"},
            "verticais": [{"segmentos": ["S0002", [8, 20], "S0002+0/6"], "velocidade": [0.4, 1, 1], "gancho": "QUE ISSO?!",
                           "flashback": [1], "falas": ["W000005-W000007"]}]}

    def test_ids_resolvem_para_tempos_e_falas_literais(self):
        code, res = self._completar(self.BASE)
        self.assertEqual(code, 0, res)
        plano = self._plano()
        self.assertEqual(plano["horizontal"]["teaser"], [28.0, 40.0])
        self.assertEqual(plano["horizontal"]["trechos"][1], [round(30.0 - 0.15 - 1, 2), round(31.1 + 0.15 + 2, 2)])
        v = plano["verticais"][0]
        self.assertEqual(v["segmentos"][1], [8, 20])
        self.assertEqual((v["inicio"], v["fim"]), (8, round(31.1 + 0.15 + 6, 2)))
        self.assertEqual(v["falas"], [{"start": 30.0, "end": 31.1, "text": "que isso cara!"}])
        self.assertEqual(plano["voz_abaixar"], [[50.0, 50.7]])
        self.assertEqual(plano["origem"]["decisoes"], "decisoes_edicao.json")

    def test_falas_automaticas_sao_conservadoras(self):
        d = json.loads(json.dumps(self.BASE))
        d["verticais"][0].pop("falas")
        d["verticais"][0]["segmentos"] = [[9, 80]]
        d["verticais"][0].pop("velocidade")
        d["verticais"][0]["flashback"] = [0]
        d["voz_abaixar"] = []
        code, _ = self._completar(d)
        self.assertEqual(code, 0)
        textos = [f["text"] for f in self._plano()["verticais"][0]["falas"]]
        self.assertIn("que isso cara!", textos)
        self.assertNotIn("ha ha", textos)  # só interjeição
        self.assertFalse(any("talvez" in t for t in textos))  # confiança baixa nunca vira legenda

    def test_erro_volta_por_campo_e_nada_e_gravado(self):
        d = json.loads(json.dumps(self.BASE))
        d["horizontal"]["trechos"] = ["S9999"]
        d["verticais"][0]["velocidade"] = [1]
        code, res = self._completar(d)
        self.assertEqual(code, 2)
        campos = {e["campo"]: e["motivo"] for e in res["erros"]}
        self.assertIn("ID desconhecido: S9999", campos["horizontal.trechos[0]"])
        self.assertIn("verticais[0].velocidade", campos)
        self.assertFalse(os.path.exists(os.path.join(self.pasta, "plano_edicao.json")))

    def test_plano_inteiro_e_validado(self):
        d = json.loads(json.dumps(self.BASE))
        d["horizontal"]["trechos"] = [[0, 30]]
        d["verticais"][0]["gancho"] = ""
        code, res = self._completar(d)
        self.assertEqual(code, 2)
        campos = [e["campo"] for e in res["erros"]]
        self.assertIn("horizontal.trechos", campos)
        self.assertIn("verticais[0].gancho", campos)

    def test_repetir_da_o_mesmo_plano(self):
        self._completar(self.BASE)
        primeiro = self._plano()
        self._completar(self.BASE)
        self.assertEqual(primeiro, self._plano())

    def test_transcricao_nova_invalida_os_ids_antigos(self):
        nova = json.loads(json.dumps(TRANSCRICAO))
        nova["segments"] = nova["segments"][:1]  # S0002 deixou de existir
        self._grava("transcricao.json", nova)
        code, res = self._completar(self.BASE)
        self.assertEqual(code, 2)
        self.assertTrue(any("S0002" in e["motivo"] for e in res["erros"]))

    def test_formato_antigo_de_vertical_continuo(self):
        d = json.loads(json.dumps(self.BASE))
        d["verticais"] = [{"inicio": 20, "fim": 45, "gancho": "CORTE"}]
        code, _ = self._completar(d)
        self.assertEqual(code, 0)
        v = self._plano()["verticais"][0]
        self.assertEqual((v["inicio"], v["fim"]), (20, 45))

    def test_ids_sao_estaveis(self):
        a = pe.transcricao_ids(self.pasta)
        time.sleep(0.01)
        self.assertEqual(a, pe.transcricao_ids(self.pasta))
        self.assertEqual(a["palavras"][4]["id"], "W000005")
        self.assertEqual(a["palavras"][4]["s"], "S0002")


if __name__ == "__main__":
    unittest.main()
