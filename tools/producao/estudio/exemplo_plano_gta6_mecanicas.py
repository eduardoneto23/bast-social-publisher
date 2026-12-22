"""Plano v2 do BAST-20261126-001: tempos ancorados nas palavras da gravação (segundos da webcam)."""
import json, sys
from pathlib import Path

PASTA = "G:/BAST/ESTUDIO_DE_IDEIAS/00 - GRAVACOES_PENDENTES/BAST_20261126_GTA_VI_VOCE_TA_JOGANDO_GTA_6_ERRADO_MECANIC_001"
WORK = "C:/Users/duhpl/AppData/Local/Temp/claude/6b2e59d1419fcb41/e88f9e6a-422e-4dd8-9109-a8865b189560/scratchpad/ref-gta6/render3"
SAIDA = PASTA + "/EDICAO/BAST-20261126-001 - Voce ta jogando GTA 6 ERRADO - v3.mp4"
F = {
    "agua": "teste de carro na agua.mp4", "porta1": "teste abrir porta do carro.mp4",
    "porta3": "mecanica de abrir porta do carro.mp4", "conserto": "concertar carro por app.mp4",
    "conslongo": "concertando o carro por app.mp4", "sair": "teste sair do carro rapido para deixar ligado.mp4",
    "abaixar": "apagando os fatoris e se escondendo dentro do carro.mp4", "nitro": "nitro.mp4",
    "desvirar": "desvirando o carro.mp4", "silenc": "tirar o silenciador.mp4", "prem1": "tornar premiu no app.mp4",
    "prem2": "scooter bross premium.mp4", "dialogo": "dialogo registro.mp4", "dedo": "dedo do meio e gritar npc.mp4",
    "ref": "Video original pegar como referencia ou algumas cenas que faltou na gravacao utilizar partes dele.mp4",
}
ERRATA = "errata dica n9 ali no roteiro vc falou direcional mas é a seta.mp4"
VERDE, LARANJA, AMAR = [70, 225, 120], [255, 150, 40], [255, 222, 89]


def c(key, ini, em=None, som=None, foco=None, **kw):
    d = {"arquivo": F[key], "ini": ini, "som": 0.0 if key == "ref" else (0.13 if som is None else som)}
    if em is not None:
        d["em"] = em
    if foco:
        d["foco"] = foco
    d.update(kw)
    return d


FOCOS = {}


def foco(x, y, z, em, d=0.7, puxa=0.4):
    """Zoom suave em (x, y); o detalhe também anda `puxa` do caminho até o centro (sem sair do quadro)."""
    sx, sy = x + (960 - x) * puxa, y + (540 - y) * puxa
    f = {"x": x, "y": y, "z": z, "em": em, "d": d, "para": [round(sx), round(sy)]}
    FOCOS[(x, y)] = f
    return f


def tela(x, y):
    """Onde o ponto (x, y) do quadro original fica na tela depois do zoom registrado para ele."""
    f = FOCOS.get((x, y))
    if not f:
        return x, y
    z = f["z"]
    xf = min(max(x * z - f["para"][0], 0), 1920 * (z - 1))
    yf = min(max(y * z - f["para"][1], 0), 1080 * (z - 1))
    return round(x * z - xf), round(y * z - yf)


def dica(n, titulo, em, ate):
    return {"tipo": "dica", "n": n, "titulo": titulo, "em": em, "ate": ate}


def bloco(n, titulo):
    return {"tipo": "bloco", "numero": n, "titulo": titulo, "t0": 0.0, "dur": 1.45}


def pal(txt, em, ate, **kw):
    return {"tipo": "palavra", "texto": txt, "em": em, "ate": ate, **kw}


def selo(txt, cor, em, ate):
    return {"tipo": "selo", "texto": txt, "cor": cor, "em": em, "ate": ate}


def bot(txt, em, ate):
    return {"tipo": "botao", "texto": txt, "em": em, "ate": ate}


def marc(cx, cy, em, ate, texto=None, r=80, **kw):
    """Marcador no ponto (cx, cy) do quadro ORIGINAL; se houver zoom nesse ponto, vai para a posição na tela."""
    sx, sy = tela(cx, cy)
    return {"tipo": "marcador", "cx": sx, "cy": sy, "r": r, "texto": texto, "em": em, "ate": ate, **kw}


R = 0.25  # respiro no fim de cada dica

cenas = [
    # ================= GANCHO
    {"nome": "gancho cam", "modo": "cam", "zoom": [1.22, 1.22], "fala": [111.9, 114.58],
     "artes": [pal("PARA TUDO!", 113.83, 114.58, x=960, y=860, cor=AMAR, size=140)]},
    {"nome": "gancho agua", "modo": "broll", "fala": [114.58, 123.4],
     "clipes": [c("agua", 42.6), c("ref", 57.0, em=116.87), c("ref", 51.2, em=119.51), c("ref", 66.0, em=121.25)],
     "artes": [pal("MORREU EM 5s", 115.15, 116.85), pal("ATRAVESSOU!", 117.77, 119.4, cor=AMAR),
               pal("CUSTA QUASE NADA", 120.07, 121.6), pal("O JOGO NÃO|TE EXPLICA", 121.65, 123.4, size=110)]},
    {"nome": "gancho teaser", "modo": "broll", "fala": [123.4, 129.95], "respiro": 0.2,
     "clipes": [c("porta1", 21.0), c("desvirar", 26.0, em=124.53), c("silenc", 4.0, em=125.61), c("ref", 497.0, em=126.73),
                c("dedo", 122.5, em=127.97)],
     "artes": [pal("20 MECÂNICAS|ESCONDIDAS", 123.83, 125.5), pal("TESTEI UMA POR UMA", 125.61, 126.9, cor=AMAR),
               pal("A MELHOR FICA|PRO FINAL", 127.09, 129.95, size=110)]},

    # ================= BLOCO 1 · CARROS
    {"nome": "d1 snorkel", "modo": "broll", "fala": [[163.0, 172.0], [179.5, 186.5]], "respiro": R,
     "clipes": [c("agua", 12.0), c("agua", 37.6, em=165.92, foco=foco(1790, 420, 1.7, 167.44)),
                c("agua", 126.5, em=169.06), c("ref", 51.0, em=179.6, foco=foco(470, 800, 1.45, 180.3)),
                c("ref", 57.5, em=182.52), c("ref", 66.5, em=184.06)],
     "artes": [bloco(1, "Carros"), dica(1, "Snorkel", 164.28, 167.4),
               marc(1790, 420, 168.0, 169.0, "MOTOR DANIFICADO", r=110),
               selo("TESTADO NO JOGO", VERDE, 169.06, 171.95), pal("MORREU!", 169.06, 170.0, cor=AMAR),
               pal("SÓ US$ 370", 181.78, 182.5, x=1200, y=420, cor=AMAR),
               pal("SNORKEL FORA|DA ÁGUA", 184.6, 186.5, size=110)]},
    {"nome": "d2 conserto", "modo": "broll", "fala": [203.0, 215.8], "respiro": R,
     "clipes": [c("conserto", 2.0), c("conslongo", 117.5, em=205.67), c("conslongo", 268.5, em=209.37),
                c("conserto", 31.5, em=211.1, foco=foco(1015, 240, 1.7, 211.3)), c("conserto", 42.0, em=213.07)],
     "artes": [dica(2, "Conserto pelo celular", 204.25, 207.3), pal("SEM VOLTAR|PRA OFICINA", 207.67, 209.3),
               marc(1015, 240, 211.9, 213.0, "CONSERTAR", r=100, alvo="Consertar"), selo("TESTADO NO JOGO", VERDE, 213.07, 215.8)]},
    {"nome": "d3 premium", "modo": "broll", "fala": [[265.5, 268.6], [281.85, 284.8], [288.25, 296.9]], "respiro": R,
     "clipes": [c("prem2", 4.5), c("prem2", 9.5, em=281.9, foco=foco(1080, 510, 1.55, 282.0)),
                c("prem2", 15.4, em=288.32, foco=foco(1065, 730, 1.5, 288.6)), c("prem1", 27.5, em=290.9),
                c("prem2", 27.0, em=294.74)],
     "artes": [dica(3, "Scooter Bros Premium", 267.02, 281.3), marc(1080, 510, 282.8, 284.7, "TORNAR-SE PREMIUM", rw=420, rh=90, alvo="Tornar-se premium"),
               marc(1065, 730, 289.8, 290.85, "COMPRA ÚNICA", rw=430, rh=80, alvo="Premium"),
               pal("3 REPAROS + 3 ENTREGAS|GRÁTIS POR DIA", 291.36, 294.6, size=96),
               pal("SE PAGA RÁPIDO", 295.4, 296.9, cor=AMAR)]},
    {"nome": "d4 nitro", "modo": "broll", "fala": [[312.0, 320.6], [330.85, 335.1]], "respiro": R,
     "clipes": [c("nitro", 12.5), c("nitro", 6.5, em=313.95, foco=foco(222, 782, 2.2, 314.6, 0.8)),
                c("nitro", 18.0, em=318.71), c("nitro", 9.0, em=330.87, foco=foco(182, 782, 2.2, 330.9, 0.6))],
     "artes": [dica(4, "Nitro", 313.21, 316.0), marc(222, 782, 316.33, 318.7, "TEM NITRO", r=62),
               marc(182, 782, 331.6, 333.4, "COMBUSTÍVEL", r=62),
               pal("CARRO ROUBADO|PODE VIR VAZIO", 332.33, 335.1, x=1150, y=330, size=100)]},
    {"nome": "d5 empurrar", "modo": "broll", "cam_pos": "tr", "fala": [369.2, 386.0], "respiro": R,
     "clipes": [c("desvirar", 0.0), c("desvirar", 8.0, em=372.86), c("desvirar", 16.0, em=376.5, foco=foco(1815, 1030, 1.5, 376.6)),
                c("desvirar", 25.5, em=378.4), c("ref", 388.0, em=381.36)],
     "artes": [dica(5, "Empurrar e desvirar", 371.0, 374.4), selo("TESTADO NO JOGO", VERDE, 372.86, 376.4),
               marc(1815, 1030, 377.0, 378.38, "EMPURRAR", r=90, alvo="EMPURRAR"), pal("DESVIROU!", 379.2, 380.3, cor=AMAR),
               pal("FUNCIONA COM|JET SKI E BARCO", 383.2, 386.0, size=100)]},
    {"nome": "d6 sair ligado", "modo": "broll", "fala": [[386.25, 389.3], [392.45, 397.45], [401.0, 404.25], [409.0, 413.5]],
     "respiro": R,
     "clipes": [c("sair", 0.0), c("sair", 4.5, em=392.53), c("sair", 11.5, em=401.02), c("sair", 18.0, em=409.08)],
     "artes": [dica(6, "Sair com o carro ligado", 387.4, 393.6), bot("{tri} {tri}  DUAS VEZES RÁPIDO", 392.53, 396.5),
               pal("MOTOR LIGADO", 396.57, 397.45, cor=AMAR), pal("FUGA PRONTA", 402.0, 404.25),
               pal("CUIDADO:|FICA DESTRANCADO", 410.4, 413.5, cor=LARANJA, size=110)]},
    {"nome": "d7 porta", "modo": "broll", "fala": [[416.1, 418.8], [427.4, 434.3]], "respiro": R,
     "clipes": [c("porta1", 12.0), c("porta1", 19.5, em=427.45), c("porta3", 76.0, em=432.47)],
     "artes": [dica(7, "Porta na cara", 417.58, 428.2), bot("DIRIGINDO: {qua}", 428.23, 430.0),
               pal("PORTA NA CARA!", 430.0, 431.6, cor=AMAR), selo("TESTADO NO JOGO", VERDE, 430.87, 434.3),
               pal("DE MOTO: VOADORA", 432.6, 434.3)]},
    {"nome": "d8 abaixar", "modo": "broll", "fala": [[445.8, 448.6], [474.5, 483.8], [487.3, 489.75], [494.3, 496.85]],
     "respiro": R,
     "clipes": [c("abaixar", 0.0), c("abaixar", 4.0, em=474.56), c("ref", 163.0, em=479.58, foco=foco(1300, 535, 1.55, 480.2)),
                c("abaixar", 20.0, em=487.38), c("abaixar", 30.0, em=494.36)],
     "artes": [dica(8, "Abaixar no carro", 447.29, 476.3), bot("SEGURE {cir} DIRIGINDO", 474.56, 477.0),
               pal("DESVIA DE TIRO", 477.04, 478.0), marc(1300, 535, 481.0, 483.7, "SÓ A SUA DESCRIÇÃO", rw=860, rh=380),
               pal("DEMORA PRA|TE RECONHECER", 494.8, 496.85, size=110)]},
    {"nome": "d9 radio", "modo": "broll", "fala": [[34.6, 42.95, ERRATA]], "respiro": R,
     "clipes": [c("ref", 619.0), c("ref", 623.2, em=40.87)],
     "artes": [dica(9, "Desligar o rádio", 35.5, 37.5), bot("SETA ESQUERDA  2X RÁPIDO", 36.89, 39.3),
               pal("DESLIGA NA HORA", 39.6, 40.8, cor=AMAR)]},

    # ================= BLOCO 2 · COMBATE E FURTIVIDADE
    {"nome": "d10 silenciador", "modo": "broll", "cam_pos": "tr", "fala": [[597.95, 599.95], [585.2, 592.95], [642.79, 645.5]],
     "respiro": R,
     "clipes": [c("silenc", 21.0), c("silenc", 3.0, em=585.23), c("silenc", 5.5, em=588.09, foco=foco(1680, 1032, 1.6, 588.2, 0.5)),
                c("silenc", 17.0, em=589.37, foco=foco(1560, 1035, 1.7, 589.5, 0.6)), c("silenc", 53.6, em=590.83, foco=foco(1560, 1035, 1.7, 590.83, 0.05)), c("silenc", 29.5, em=642.79)],
     "artes": [bloco(2, "Combate e furtividade"), dica(10, "Silenciador", 598.6, 588.0),
               marc(1680, 1032, 588.6, 589.35, "PERSONALIZAR", r=95, alvo="PERSONALIZAR"),
               marc(1560, 1035, 590.2, 591.9, "TIRAR / COLOCAR", rw=420, rh=90, alvo="EQUIPAR SILENCIADOR"),
               selo("COMPRE NA AMMU-NATION", LARANJA, 643.2, 645.5)]},
    {"nome": "d11 assobiar", "modo": "broll", "cam_pos": "tr", "fala": [645.65, 656.65], "respiro": R,
     "clipes": [c("ref", 485.0), c("ref", 494.0, em=648.49, foco=foco(1735, 1032, 1.7, 651.0, 0.6)), c("ref", 501.0, em=653.11)],
     "artes": [dica(11, "Assobiar", 647.55, 649.7), marc(1735, 1032, 651.6, 653.05, "ASSOBIAR", r=90, alvo="WHISTLE"),
               pal("ELE VEM SOZINHO", 653.5, 655.2, cor=AMAR)]},
    {"nome": "d12 marcar", "modo": "broll", "fala": [[670.4, 672.8], [698.0, 704.85]], "respiro": R,
     "clipes": [c("ref", 523.0), c("ref", 529.5, em=698.05), c("ref", 539.0, em=701.25)],
     "artes": [dica(12, "Marcar inimigos", 671.61, 699.9), pal("VÊ ATRAVÉS|DA PAREDE", 702.17, 703.5, size=110),
               pal("NINGUÉM TE PEGA", 703.61, 704.85, cor=AMAR)]},
    {"nome": "d13 ruido", "modo": "broll", "fala": [706.6, 716.2], "respiro": R,
     "clipes": [c("ref", 546.0), c("ref", 548.0, em=709.19, foco=foco(305, 900, 2.0, 709.4, 0.8)),
                c("ref", 552.0, em=713.81, foco=foco(305, 900, 2.0, 713.81, 0.35))],
     "artes": [dica(13, "Ruído no minimapa", 707.65, 709.9), pal("ONDINHAS =|BARULHO", 711.21, 713.7, x=1150, y=360),
               pal("CORRENDO: MAIS|AGACHADO: MENOS", 713.9, 716.2, x=1150, y=360, size=96)]},
    {"nome": "d14 adrenalina", "modo": "broll", "cam_pos": "tapar", "fala": [[761.8, 766.6], [780.9, 784.8], [788.5, 793.1]],
     "respiro": R,
     "clipes": [c("ref", 1159.0), c("ref", 1175.0, em=765.33, foco=foco(260, 330, 1.6, 765.6)), c("ref", 1177.0, em=780.96),
                c("ref", 1163.0, em=788.59)],
     "artes": [dica(14, "Adrenalina", 763.73, 765.3), pal("GUARDA PRA|EMERGÊNCIA", 765.33, 766.6, x=1000, y=640),
               pal("ENCHE FOCO, VIDA|E STAMINA", 782.56, 784.8, x=900, y=640, size=104),
               pal("5 ESTRELAS NA COLA", 791.27, 793.1, cor=AMAR, x=860, y=560)]},

    # ================= BLOCO 3 · PARCEIRO E DINHEIRO
    {"nome": "d15 historico", "modo": "broll", "fala": [[829.4, 831.9], [848.25, 857.55]], "respiro": R,
     "clipes": [c("dialogo", 8.0), c("dialogo", 19.5, em=848.30), c("dialogo", 36.6, em=850.46),
                c("dialogo", 41.0, em=852.98, foco=foco(1000, 500, 1.3, 853.0, 0.9))],
     "artes": [bloco(3, "Parceiro e dinheiro"), dica(15, "Histórico de conversa", 830.68, 849.4),
               bot("TOUCHPAD  >  REGISTRO", 850.46, 852.9), marc(1030, 52, 851.9, 852.95, "REGISTRO", rw=190, rh=60, alvo="REGISTRO"),
               pal("SALVA DEMAIS", 855.08, 857.55, cor=AMAR, x=1100, y=880)]},
    {"nome": "d16 parceiro dirige", "modo": "broll", "fala": [[883.85, 889.9], [1005.3, 1013.05]], "respiro": R,
     "clipes": [c("ref", 237.5), c("ref", 248.0, em=888.48), c("ref", 258.5, em=1005.37), c("ref", 261.5, em=1007.83),
                c("ref", 270.0, em=1010.57)],
     "artes": [dica(16, "Deixa o parceiro dirigir", 884.74, 888.4), pal("USA O CELULAR", 888.48, 889.9, cor=AMAR),
               pal("ALGUÉM OSTENTANDO?", 1006.27, 1007.8), bot("OPTIONS  >  DEFINIR DESTINO", 1007.83, 1010.5),
               pal("VISITINHA", 1011.9, 1013.05, cor=AMAR)]},
    {"nome": "d17 fencing", "modo": "broll", "fala": [[1013.0, 1016.7], [1036.25, 1043.85], [1062.3, 1067.4]], "respiro": R,
     "clipes": [c("ref", 289.0), c("ref", 296.0, em=1036.28), c("ref", 290.25, em=1039.92, vel=0.5, foco=foco(1660, 112, 1.6, 1040.0, 0.4)), c("ref", 304.5, em=1042.08),
                c("ref", 319.0, em=1062.32)],
     "artes": [dica(17, "Parceiro vende o roubo", 1014.49, 1037.8), marc(1660, 112, 1040.35, 1041.9, "VENDER O ROUBO", rw=330, rh=80, alvo="FENCE LOOT"),
               pal("ATÉ 2 BOLSAS", 1042.08, 1043.85, cor=AMAR), selo("SEGUNDO A COMUNIDADE", LARANJA, 1062.32, 1066.5),
               pal("VALE A PENA", 1066.6, 1067.4)]},
    {"nome": "d18 pedagio", "modo": "broll", "fala": [[1067.3, 1069.55], [1070.75, 1084.36]],
     "clipes": [c("ref", 646.0), c("ref", 650.5, em=1073.38), c("ref", 660.0, em=1077.26),
                c("ref", 656.3, em=1078.26, vel=0.6, foco=foco(1720, 480, 1.5, 1078.95, 0.45)), c("ref", 664.0, em=1081.0)],
     "artes": [dica(18, "Pedágio", 1068.56, 1072.0), pal("A MAIS ABSURDA", 1072.2, 1073.3, cor=AMAR),
               pal("SÓ COBRA DO DONO", 1074.22, 1076.2), marc(1720, 480, 1079.4, 1080.95, "COBRADO DO DONO", r=120),
               selo("SEGUNDO A COMUNIDADE", LARANJA, 1080.3, 1084.36), pal("FALIR O NPC?!", 1081.64, 1083.7, cor=AMAR)]},
    {"nome": "d18 vou testar", "modo": "cam", "zoom": [1.22, 1.22], "fala": [1117.1, 1120.7], "respiro": R,
     "artes": [pal("COMENTA AÍ!", 1118.55, 1120.7, x=960, y=860, cor=AMAR, size=140)]},

    # ================= BLOCO 4 · ESTILO E ZOEIRA
    {"nome": "d19 estilo", "modo": "broll", "fala": [1159.8, 1169.05], "respiro": R,
     "clipes": [c("ref", 1331.0, foco=foco(1290, 1035, 1.7, 1161.0, 0.6)), c("ref", 1342.5, em=1164.42), c("ref", 1347.0, em=1165.86)],
     "artes": [bloco(4, "Estilo e zoeira"), dica(19, "Estilo da roupa", 1160.9, 1163.3),
               marc(1290, 1035, 1161.6, 1164.3, "ESTILO: CIMA / BAIXO", rw=330, rh=70, alvo="WEAR STYLE"),
               pal("MUDA A APARÊNCIA", 1166.3, 1169.05, cor=AMAR)]},
    {"nome": "d20 provocar", "modo": "broll", "cam_pos": "tr", "fala": [[1169.0, 1177.4], [1177.75, 1184.3], [1210.0, 1212.5]],
     "respiro": R,
     "clipes": [c("dedo", 4.0, som=0.10), c("dedo", 12.0, em=1173.58, som=0.10), c("dedo", 110.5, em=1177.80, som=0.10),
                c("dedo", 121.5, em=1180.42, som=0.10), c("dedo", 170.0, em=1210.0, som=0.10)],
     "artes": [dica(20, "Provocar NPC", 1170.36, 1173.5), bot("DIRIGINDO: SEGURE R1", 1173.58, 1177.4),
               bot("A PÉ: L2 + R1", 1178.4, 1181.5), bot("GRITAR: R3 DUAS VEZES", 1181.54, 1184.2),
               pal("VIRA BRIGA!", 1210.6, 1212.5, cor=AMAR)]},

    # ================= FECHAMENTO
    {"nome": "fecha cam", "modo": "cam", "zoom": [1.22, 1.22], "fala": [1219.0, 1223.5]},
    {"nome": "fecha premium", "modo": "broll", "fala": [1255.4, 1259.9],
     "clipes": [c("prem2", 15.4), c("prem2", 27.0, em=1257.4)],
     "artes": [pal("SCOOTER BROS|PREMIUM", 1255.9, 1259.9, x=900, y=300, size=120)]},
    {"nome": "fecha pergunta", "modo": "cam", "fala": [[1259.95, 1267.25], [1284.0, 1287.0]],
     "artes": [pal("QUAL VOCÊ|NÃO SABIA?", 1259.95, 1261.4, x=960, y=830, size=120),
               pal("COMENTA AÍ", 1261.42, 1262.5, x=960, y=860, cor=AMAR, size=130),
               pal("INSCREVA-SE", 1284.6, 1287.0, x=960, y=860, size=140)]},
]

plano = {"pasta": PASTA, "webcam": "webcam + fala.mp4", "trilha_voz": 0, "cam_recorte": [440, 200, 1040, 780],
         "trabalho": WORK, "saida": SAIDA, "cenas": cenas}
Path(WORK).mkdir(parents=True, exist_ok=True)
Path(WORK, "plano.json").write_text(json.dumps(plano, ensure_ascii=False, indent=1), encoding="utf-8")
print(len(cenas), "cenas")
