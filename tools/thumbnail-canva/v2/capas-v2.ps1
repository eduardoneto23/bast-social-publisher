<#
  Capas e legendas V2 (econômica): o computador prepara tudo e o modelo só decide e revisa.

    1. Triagem local por vídeo (SHA-256 do MP4, formato, referência do usuário, versão das regras): o que já foi
       aprovado e continua válido é reaproveitado sem modelo; progresso salvo por vídeo em <Trabalho>\<id>\estado.json.
    2. Preparo local: plano de edição confirmado pela duração, tempo do corte -> tempo da gravação original, amostras
       medidas (tela preta, borrão, duplicata), folha numerada com até 12 momentos (preparação, ação, reação,
       desfecho), falas próximas da transcrição e resumo curto do estilo do canal.
    3. Rodada de decisão: UMA chamada com os resumos e as folhas de todos os vídeos (imagens na própria mensagem, sem
       ferramentas). Resposta JSON por ID. Um pedido de detalhe (quadros em tamanho cheio ou um trecho) é atendido
       localmente e devolvido na mesma conversa.
    4. Montagem local: IDs -> tempos -> recortes -> spec -> capa-local.ps1 (Sharp/rembg); legenda montada e conferida
       pelo salvar-legenda.ps1 -SoConferir; posição do texto corrigida localmente quando cobre a área protegida.
    5. Revisão com contexto limpo (outra conversa): promessa, título, legenda, folha conjunta das miniaturas e as artes
       inteiras. Correções voltam por ID; só o que mudou é refeito e revisto. Depois de -MaxCorrecoes, revisão humana.
    6. Gravação: legenda.txt e thumbnail pelos scripts de sempre (salvar-legenda / salvar-thumb). Nunca move nem publica.

  Uso (normalmente chamado por scripts\despachar-producao.ps1 -Fila capas):
    capas-v2.ps1 -Root <raiz das filas> -Pastas <pasta1>,<pasta2> [-Teste] [-SemModelo] [-Modelo claude-opus-5-5]
      -SemModelo     prepara tudo e mostra o que seria perguntado, sem chamar o modelo
      -Teste         toda escrita (inclusive temporários) fica na raiz de teste; marca as aprovações como de teste
      -SimularFalha <nome da pasta>   (teste) faz a montagem dessa pasta falhar
  Saída: JSON com o resultado por vídeo e o consumo de todas as chamadas (também em <Trabalho>\chamadas.jsonl).
#>
param(
    [Parameter(Mandatory)][string]$Root,
    [Parameter(Mandatory)][string[]]$Pastas,
    [string]$Trabalho,
    [string]$Modelo = 'claude-opus-5-5',
    [int]$MaxCorrecoes = 2,
    [int]$MaxMinutos = 90,
    [switch]$Teste,
    [switch]$SemModelo,
    [string]$SimularFalha
)
$ErrorActionPreference = 'Stop'
$tc = Split-Path $PSScriptRoot -Parent
$repo = (Resolve-Path (Join-Path $tc '..\..')).Path
. (Join-Path $tc 'ferramentas.ps1')
$env:BAST_RAIZ_FILAS = $Root
$prod = Resolve-ToolsRoot
$Ffmpeg = Resolve-Tool '' 'FfmpegPath' 'ffmpeg'
$Ffprobe = Resolve-Tool '' 'FfprobePath' 'ffprobe'
$py = Join-Path $prod 'SYSTEM\tools\python-economia\Scripts\python.exe'
$util = Join-Path $PSScriptRoot 'v2util.py'
$inv = [Globalization.CultureInfo]::InvariantCulture
if (-not $Trabalho) { $Trabalho = Join-Path $Root 'SYSTEM\cache\economia\capas-v2' }
New-Item -ItemType Directory -Force $Trabalho | Out-Null
$Trabalho = (Resolve-Path -LiteralPath $Trabalho).Path
if ($Teste) {
    # Teste: nenhum temporário fora da raiz de teste (recortes, IA, salvar-thumb, retomadas).
    $tmp = Join-Path $Trabalho 'tmp'
    New-Item -ItemType Directory -Force $tmp | Out-Null
    $env:TEMP = $tmp; $env:TMP = $tmp
}
$execucao = Get-Date -Format 'yyyyMMdd-HHmmss'
$logChamadas = Join-Path $Trabalho 'chamadas.jsonl'
$utf8 = [Text.UTF8Encoding]::new($false)
$PREPARO_VERSAO = 'p4'
# Seleção vertical (recorte 9:16 medido no assunto, busca fina, opções em pé): estado de outra versão não é retomado.
$SELECAO_VERTICAL = 'sv1'

function Get-HashTexto([string]$t) {
    $sha = [Security.Cryptography.SHA256]::Create()
    ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($t))) -replace '-', '').Substring(0, 12).ToLower()
}
# Versão das regras: muda quando o prompt, os validadores ou o compositor mudam (aprovação antiga vai para revisão).
$arqRegras = @('v2\prompt-decisao.md', 'v2\prompt-revisao.md', 'salvar-legenda.ps1', 'capa-local.ps1', 'recorte.ps1' | ForEach-Object { Join-Path $tc $_ }) + (Join-Path $repo 'tools\capas\compor.mjs')
$regras = Get-HashTexto (($arqRegras | ForEach-Object { [IO.File]::ReadAllText($_) }) -join '|')

function Set-Prop($obj, [string]$nome, $valor) { $obj | Add-Member -NotePropertyName $nome -NotePropertyValue $valor -Force }
function Save-Json($obj, [string]$path) { [IO.File]::WriteAllText($path, ($obj | ConvertTo-Json -Depth 12), $utf8) }
function Read-Json([string]$path) { if (Test-Path -LiteralPath $path) { [IO.File]::ReadAllText($path, [Text.Encoding]::UTF8) | ConvertFrom-Json } }
function Format-Tempo([double]$t) { '{0}:{1:00}' -f [Math]::Floor($t / 60), [Math]::Floor($t % 60) }
function ConvertFrom-Tempo($v) {
    if ($v -is [string] -and $v -match '^(\d+):(\d+(?:\.\d+)?)$') { return 60 * [double]$Matches[1] + [double]::Parse($Matches[2], $inv) }
    return [double]$v
}
function Invoke-Py([string[]]$a) {
    $ErrorActionPreference = 'Continue'
    $o = & $py -I $util @a 2>&1
    if ($LASTEXITCODE -ne 0) { throw "v2util $($a[0]) falhou: $(($o | Select-Object -Last 3) -join ' ')" }
    $o | Where-Object { $_ -is [string] }
}
function Get-Quadro([string]$src, [double]$t, [string]$out, [string]$escala) {
    $vf = if ($escala) { @('-vf', $escala) } else { @() }
    $ErrorActionPreference = 'Continue'
    & $Ffmpeg -v error -y -ss $t.ToString($inv) -i $src -frames:v 1 @vf -q:v 2 $out 2>$null
    if (-not (Test-Path -LiteralPath $out)) { throw "não consegui extrair o quadro $t de $src" }
}

# ---------- plano de edição, transcrição e estilo do canal (tudo local) ----------
$edicao = Join-Path $prod '00 - GRAVACOES\EDICAO'
$todosPlanos = if (Test-Path $edicao) { @(Get-ChildItem $edicao -Recurse -Filter '*.plano.json' -File -ErrorAction SilentlyContinue) } else { @() }
function Find-Plano([string]$nome, [double]$dur, [bool]$vertical) {
    $chave = ($nome -replace '^GTA 6\s*-?\s*', '').ToLower().Trim()
    $melhor = $null
    foreach ($f in $todosPlanos | Where-Object { $_.Name.ToLower().Contains($chave) }) {
        $p = Read-Json $f.FullName
        if (-not $p.segments) { continue }
        # Trechos com a velocidade do plano (câmera lenta dura mais no corte): [início, fim, velocidade] na gravação.
        $vel = @($p.segment_speed)
        $segs = @(for ($i = 0; $i -lt @($p.segments).Count; $i++) { $v = if ($vel.Count -gt $i -and [double]$vel[$i] -gt 0) { [double]$vel[$i] } else { 1.0 }; , @([double]$p.segments[$i][0], [double]$p.segments[$i][1], $v) })
        $soma = ($segs | ForEach-Object { ($_[1] - $_[0]) / $_[2] } | Measure-Object -Sum).Sum
        $modoOk = ($p.mode -eq 'vertical') -eq $vertical
        $durOk = [Math]::Abs($soma - $dur) -le [Math]::Max(1.5, 0.01 * $dur)
        if ($durOk -and $modoOk -and (Test-Path -LiteralPath $p.source)) {
            $melhor = [pscustomobject]@{ arquivo = $f.FullName; source = (Get-Item -LiteralPath $p.source).FullName; segments = $segs; soma = $soma; cam = $p.cam; hook = $p.hook }
            break
        }
    }
    $melhor
}
function Get-TempoOriginal($plano, [double]$t) {
    if (-not $plano) { return $t }
    $acum = 0.0
    foreach ($s in $plano.segments) {
        $vel = if (@($s).Count -gt 2 -and [double]$s[2] -gt 0) { [double]$s[2] } else { 1.0 }
        $d = ([double]$s[1] - [double]$s[0]) / $vel
        if ($t -lt $acum + $d) { return [Math]::Round([double]$s[0] + ($t - $acum) * $vel, 3) }
        $acum += $d
    }
    $u = $plano.segments[-1]; return [double]$u[1] - 0.05
}
$transcricoes = @{}
function Get-Fala($plano, [double]$src) {
    if (-not $plano) { return '' }
    $k = $plano.source
    if (-not $transcricoes.ContainsKey($k)) {
        $arq = Join-Path $edicao "$([IO.Path]::GetFileNameWithoutExtension($k))\analise\transcricao.json"
        $transcricoes[$k] = if (Test-Path -LiteralPath $arq) { @((Read-Json $arq).segments | ForEach-Object { [pscustomobject]@{ a = [double]$_.start; b = [double]$_.end; t = $_.text.Trim() } }) } else { @() }
    }
    $txt = ($transcricoes[$k] | Where-Object { $_.b -ge $src - 3 -and $_.a -le $src + 3 } | ForEach-Object t) -join ' '
    if ($txt.Length -gt 90) { $txt = $txt.Substring(0, 87) + '...' }
    $txt
}
function Get-Estilo {
    $arq = Join-Path $Trabalho 'estilo-canal.txt'
    $fontes = @('04 - ENVIADOS', '02 - AGENDADOS') | ForEach-Object { Join-Path $prod $_ } | Where-Object { Test-Path $_ }
    $legendas = @($fontes | ForEach-Object { Get-ChildItem $_ -Recurse -Filter 'legenda.txt' -File -ErrorAction SilentlyContinue } | Sort-Object LastWriteTime -Descending)
    $marca = "$($legendas.Count)|$(($legendas | Select-Object -First 1).LastWriteTime.Ticks)"
    $velho = if (Test-Path $arq) { [IO.File]::ReadAllText($arq, [Text.Encoding]::UTF8) } else { '' }
    if ($velho.StartsWith("<!-- $marca -->")) { return ($velho -replace '^<!--.*?-->\r?\n', '') }
    $titulos = @(); $tags = @{}
    foreach ($l in $legendas) {
        $linhas = @([IO.File]::ReadAllLines($l.FullName, [Text.Encoding]::UTF8) | Where-Object { $_.Trim() })
        if (-not $linhas) { continue }
        if ($titulos.Count -lt 12) { $titulos += $linhas[0].Trim() }
        foreach ($h in ($linhas[-1] -split '\s+' | Where-Object { $_ -like '#*' })) { $tags[$h.ToLower()] = 1 + [int]$tags[$h.ToLower()] }
    }
    $top = ($tags.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 10 | ForEach-Object { "$($_.Key) ($($_.Value))" }) -join ', '
    $texto = "Estilo do canal (títulos recentes publicados/agendados, $($legendas.Count) legendas):`n" + (($titulos | ForEach-Object { "- $_" }) -join "`n") + "`nHashtags mais usadas: $top"
    [IO.File]::WriteAllText($arq, "<!-- $marca -->`n$texto", $utf8)
    $texto
}

# ---------- chamadas ao modelo (sem ferramentas; imagens na própria mensagem) ----------
$semMcp = Join-Path $Trabalho 'sem-mcp.json'
[IO.File]::WriteAllText($semMcp, '{"mcpServers":{}}')
$chamadas = New-Object System.Collections.ArrayList
function Invoke-Modelo([string]$Rodada, [string[]]$Ids, [string]$SistemaArq, [object[]]$Partes, [string]$Retomar) {
    $imagens = 0
    $conteudo = foreach ($p in $Partes) {
        # Uma parte vazia faz o claude sair sem resposta e sem erro: melhor falhar aqui, dizendo qual.
        if (-not $p.imagem -and $null -eq $p.texto) { throw "parte vazia na mensagem ($Rodada; vídeos $($Ids -join ','))" }
        if ($p.imagem -and -not (Test-Path -LiteralPath $p.imagem)) { throw "imagem não encontrada na mensagem ($Rodada): $($p.imagem)" }
        if ($p.imagem) {
            $imagens++
            $tipo = if ($p.imagem -match '\.png$') { 'image/png' } else { 'image/jpeg' }
            @{ type = 'image'; source = @{ type = 'base64'; media_type = $tipo; data = [Convert]::ToBase64String([IO.File]::ReadAllBytes($p.imagem)) } }
        }
        else { @{ type = 'text'; text = $p.texto } }
    }
    $msg = @{ type = 'user'; message = @{ role = 'user'; content = @($conteudo) } } | ConvertTo-Json -Depth 8 -Compress
    $n = $chamadas.Count + 1
    $msgArq = Join-Path $Trabalho "conversas\$execucao-$n-$Rodada.jsonl"
    New-Item -ItemType Directory -Force (Split-Path $msgArq) | Out-Null
    [IO.File]::WriteAllText($msgArq, $msg + "`n", $utf8)
    # Sem ferramentas, sem configurações do usuário, sem MCP: só o prompt curto da rodada e a mensagem com as imagens.
    # Entrada e saída por arquivo (cmd), para os acentos passarem intactos em UTF-8 no PowerShell 5.
    $cli = @('-p', '--model', $Modelo, '--input-format', 'stream-json', '--output-format', 'stream-json', '--verbose',
        '--tools', '', '--setting-sources', '', '--strict-mcp-config', '--mcp-config', $semMcp, '--disable-slash-commands',
        '--system-prompt-file', $SistemaArq)
    if ($Retomar) { $cli += @('--resume', $Retomar) }
    $saidaArq = $msgArq -replace '\.jsonl$', '.saida.jsonl'
    $erroArq = $msgArq -replace '\.jsonl$', '.erro.txt'
    $linha = 'claude.cmd ' + (($cli | ForEach-Object { if ($_ -eq '') { '""' } elseif ($_ -match '[\s"&|<>^]') { '"' + $_ + '"' } else { $_ } }) -join ' ') +
        " < `"$msgArq`" > `"$saidaArq`" 2> `"$erroArq`""
    $t0 = Get-Date
    $proc = Start-Process -FilePath $env:ComSpec -ArgumentList "/d /c `"$linha`"" -WorkingDirectory $Trabalho -NoNewWindow -Wait -PassThru
    $saida = if (Test-Path -LiteralPath $saidaArq) { [IO.File]::ReadAllLines($saidaArq, [Text.Encoding]::UTF8) } else { @() }
    if ($proc.ExitCode -ne 0 -and (Test-Path -LiteralPath $erroArq)) { $saida += [IO.File]::ReadAllLines($erroArq, [Text.Encoding]::UTF8) }
    $res = $null
    foreach ($linha in $saida) { if ($linha.StartsWith('{') -and $linha.Contains('"type":"result"')) { try { $res = $linha | ConvertFrom-Json } catch { } } }
    $u = $res.usage
    $reg = [ordered]@{
        quando = $t0.ToString('o'); execucao = $execucao; rodada = $Rodada; ids = ($Ids -join ','); sessao = $res.session_id; modelo = $Modelo
        imagens = $imagens; chamadas_api = [int]$res.num_turns; entrada = [int]$u.input_tokens; criacao_cache = [int]$u.cache_creation_input_tokens
        leitura_cache = [int]$u.cache_read_input_tokens; saida = [int]$u.output_tokens; raciocinio = [int]$u.output_tokens_details.thinking_tokens
        custo_usd = [double]$res.total_cost_usd; segundos = [Math]::Round(((Get-Date) - $t0).TotalSeconds, 1); erro = $(if (-not $res -or $res.is_error) { 'sem resultado' } else { $null })
    }
    [void]$chamadas.Add([pscustomobject]$reg)
    Add-Content -LiteralPath $logChamadas -Value ([pscustomobject]$reg | ConvertTo-Json -Compress) -Encoding UTF8
    if (-not $res -or $res.is_error) { throw "chamada $Rodada sem resultado: $(($saida | Select-Object -Last 2) -join ' ')" }
    $texto = [string]$res.result
    $i = $texto.IndexOf('{'); $j = $texto.LastIndexOf('}')
    if ($i -lt 0 -or $j -le $i) { throw "resposta $Rodada sem JSON: $texto" }
    [pscustomobject]@{ sessao = $res.session_id; json = ($texto.Substring($i, $j - $i + 1) | ConvertFrom-Json); texto = $texto }
}

# ---------- recortes a partir do foco ----------
# Zonas que o recorte nunca pega nas gravações do BAST (16:9): webcam do plano, minimapa (canto inferior esquerdo) e
# HUD da corrida/dinheiro (canto inferior direito). Coordenadas em 1920x1080, escaladas para o tamanho do quadro.
function Get-ZonasProibidas($item, [string]$papel) {
    $W = [double]$item.largura; $H = [double]$item.altura
    if ($W -lt $H) { return @() }
    $k = $W / 1920
    # Vertical: recorte de altura cheia; as zonas de baixo forçariam ampliar demais. Só a webcam (o revisor confere o resto).
    if ($papel -eq 'vertical') { if ($item.cam) { return @([pscustomobject]@{ x = [double]$item.cam.x; y = [double]$item.cam.y; w = [double]$item.cam.w + 8; h = [double]$item.cam.h + 8 }) }; return @() }
    $z = @([pscustomobject]@{ x = 0; y = 860 * $k; w = 420 * $k; h = 220 * $k }, [pscustomobject]@{ x = 1640 * $k; y = 780 * $k; w = 280 * $k; h = 300 * $k },
        [pscustomobject]@{ x = 520 * $k; y = 850 * $k; w = 880 * $k; h = 170 * $k })   # faixa das legendas de diálogo do jogo
    if ($item.cam) { $z += [pscustomobject]@{ x = [double]$item.cam.x; y = [double]$item.cam.y; w = [double]$item.cam.w + 8; h = [double]$item.cam.h + 8 } }
    $z
}
# Cena escura: gamma no recorte (medido no preparo, brilho médio 0-255 do quadro).
function Get-Clarear($q) { $l = [double]$q.lum; if ($l -le 0) { return $null } elseif ($l -lt 40) { 1.5 } elseif ($l -lt 65) { 1.3 } else { $null } }
function Get-Recorte($item, $q, $foco, [string]$papel, [double]$zoom = 1, $desl = @(0, 0)) {
    $W = [double]$item.largura; $H = [double]$item.altura
    if (-not $foco -or @($foco).Count -ne 4) { $foco = @(30, 25, 40, 50) }
    $fx = $foco[0] / 100 * $W; $fy = $foco[1] / 100 * $H; $fw = [Math]::Max(8, $foco[2] / 100 * $W); $fh = [Math]::Max(8, $foco[3] / 100 * $H)
    $aTop = [double]$q.tarja_topo * $H; $aBot = $H - [double]$q.tarja_base * $H; $aH = $aBot - $aTop
    switch ($papel) {
        'fundo' { $razao = 16 / 9; $cx = 0.27; $cy = 0.36; $minH = 420 }
        'acao' { $razao = 746 / 720; $cx = 0.55; $cy = 0.5; $minH = 460 }
        'vertical' {
            $razao = 9 / 16; $cx = 0.5; $cy = 0.5; $minH = $aH
            if ($W -lt $H) { $razao = $W / $H }                                         # vídeo já em pé
            elseif ($fw * 1.1 -gt $aH * 9 / 16) { $razao = [Math]::Min(0.8, $fw * 1.1 / $aH) }   # ação larga: até 4:5
        }
    }
    # Tamanho do recorte em $cw/$ch: no PowerShell $w seria a mesma variável que $W (nomes sem distinção de maiúsculas).
    $m = 0.18
    $cw = [Math]::Max([Math]::Max($fw * (1 + 2 * $m), $fh * (1 + 2 * $m) * $razao), $minH * $razao) / [Math]::Max(0.4, $zoom)
    $ch = $cw / $razao
    if ($ch -gt $aH) { $ch = $aH; $cw = $ch * $razao }
    if ($cw -gt $W) { $cw = $W; $ch = $cw / $razao }
    $x = $fx + $fw / 2 - $cx * $cw + $desl[0] / 100 * $W
    $y = $fy + $fh / 2 - $cy * $ch + $desl[1] / 100 * $H
    $x = [Math]::Min([Math]::Max(0, $x), $W - $cw); $y = [Math]::Min([Math]::Max($aTop, $y), $aBot - $ch)
    # Zonas proibidas (webcam, minimapa, HUD da corrida): o recorte nunca as pega. Tenta deslocar para os 4 lados e,
    # se não der, aproximar em volta do foco; fica a opção que mantém mais do foco. Sem opção válida, mantém (a revisão vê).
    $zonas = @(Get-ZonasProibidas $item $papel)
    $bate = { param($x0, $y0, $w0, $h0) foreach ($z in $zonas) { if ($x0 -lt $z.x + $z.w -and $x0 + $w0 -gt $z.x -and $y0 -lt $z.y + $z.h -and $y0 + $h0 -gt $z.y) { return $true } }; $false }
    if (& $bate $x $y $cw $ch) {
        $melhor = $null; $melhorNota = -1
        foreach ($esc in 1, 0.85, 0.72, 0.6) {
            $w2 = $cw * $esc; $h2 = $ch * $esc
            if ($h2 -lt 300) { continue }
            $bx = [Math]::Min([Math]::Max(0, $fx + $fw / 2 - $cx * $w2), $W - $w2); $by = [Math]::Min([Math]::Max($aTop, $fy + $fh / 2 - $cy * $h2), $aBot - $h2)
            $cands = @(@($bx, $by))
            foreach ($z in $zonas) { $cands += , @(($z.x + $z.w), $by); $cands += , @(($z.x - $w2), $by); $cands += , @($bx, ($z.y + $z.h)); $cands += , @($bx, ($z.y - $h2)) }
            foreach ($cd in $cands) {
                $x2 = [Math]::Min([Math]::Max([double]0, [double]$cd[0]), [double]($W - $w2)); $y2 = [Math]::Min([Math]::Max([double]$aTop, [double]$cd[1]), [double]($aBot - $h2))
                if (& $bate $x2 $y2 $w2 $h2) { continue }
                $ix = [Math]::Max(0, [Math]::Min($x2 + $w2, $fx + $fw) - [Math]::Max($x2, $fx)); $iy = [Math]::Max(0, [Math]::Min($y2 + $h2, $fy + $fh) - [Math]::Max($y2, $fy))
                $nota = ($ix * $iy) / ($fw * $fh) - 0.15 * (1 - $esc)
                if ($nota -gt $melhorNota) { $melhorNota = $nota; $melhor = @($x2, $y2, $w2, $h2) }
            }
        }
        if ($melhor) { $x, $y, $cw, $ch = $melhor }
    }
    $r = { param($v) [int](2 * [Math]::Floor($v / 2)) }
    [pscustomobject]@{ crop = "$(& $r $cw):$(& $r $ch):$(& $r $x):$(& $r $y)"; x = $x; y = $y; w = $cw; h = $ch; fx = $fx; fy = $fy; fw = $fw; fh = $fh }
}

# ---------- itens ----------
function Get-Item-Fila([string]$pasta) {
    $dir = Get-Item -LiteralPath $pasta
    $vertical = $dir.Parent.Name -eq (Get-Lane -Vertical).Source
    $arquivos = @(Get-ChildItem -LiteralPath $dir.FullName -File | Where-Object { -not ($_.Attributes -band [IO.FileAttributes]::Hidden) })
    $video = @($arquivos | Where-Object { '.mp4', '.mov', '.m4v', '.webm' -contains $_.Extension.ToLower() })[0]
    $txt = @($arquivos | Where-Object { $_.Extension -ieq '.txt' -and 'REIMPORTAR.txt', 'THUMB-ERRO.txt' -notcontains $_.Name })
    $imgs = @($arquivos | Where-Object { '.jpg', '.jpeg', '.png' -contains $_.Extension.ToLower() })
    $ref = $imgs | Where-Object { Test-Reference $_ } | Select-Object -First 1
    $capa = @($imgs | Where-Object { -not (Test-Reference $_) })
    $sha = (Get-FileHash -LiteralPath $video.FullName -Algorithm SHA256).Hash.ToLower()
    $titulo = [IO.Path]::GetFileNameWithoutExtension($video.Name)
    if ($dir.Name.ToLower().Contains($titulo.ToLower()) -or $titulo -match '^(video|final|render)\d*$') { $titulo = $dir.Name }
    [pscustomobject]@{
        nome = $dir.Name; pasta = $dir.FullName; video = $video.FullName; sha = $sha; vid = $sha.Substring(0, 16)
        formato = $(if ($vertical) { 'vertical' } else { 'horizontal' }); vertical = $vertical; tituloTrabalho = $titulo
        legendaArq = $(if ($txt) { ($txt | Where-Object Name -ieq 'legenda.txt' | Select-Object -First 1), $txt[0] | Where-Object { $_ } | Select-Object -First 1 | ForEach-Object FullName })
        temCapa = $capa.Count -gt 0; referencia = $(if ($ref) { $ref.FullName }); refSha = $(if ($ref) { (Get-FileHash -LiteralPath $ref.FullName).Hash.Substring(0, 16) } else { '' })
        dir = $null; estado = $null; id = $null; acoes = @(); status = 'pendente'; erro = $null; resultado = $null
    }
}

$itens = @()
$letras = 'ABCDEFGHIJ'
foreach ($p in $Pastas) {
    try { $it = Get-Item-Fila $p }
    catch { $itens += [pscustomobject]@{ nome = (Split-Path $p -Leaf); pasta = $p; status = 'erro'; erro = "pasta ilegível: $($_.Exception.Message)" }; continue }
    $it.dir = Join-Path $Trabalho $it.vid
    New-Item -ItemType Directory -Force $it.dir | Out-Null
    # Trava por vídeo: duas execuções nunca trabalham o mesmo MP4.
    $trava = Join-Path $it.dir 'uso.lock'
    if ((Test-Path $trava) -and ((Get-Date) - (Get-Item $trava).LastWriteTime).TotalMinutes -ge $MaxMinutos) { Remove-Item $trava -Force }
    try { $fs = [IO.File]::Open($trava, 'CreateNew', 'Write'); $b = [Text.Encoding]::ASCII.GetBytes("$PID $execucao"); $fs.Write($b, 0, $b.Length); $fs.Close() }
    catch { $it.status = 'ocupado'; $it.erro = 'em uso por outra execução'; $itens += $it; continue }
    Set-Prop $it 'trava' $trava
    # Estado salvo: só vale para o mesmo MP4, o mesmo formato e a mesma referência.
    $e = Read-Json (Join-Path $it.dir 'estado.json')
    $selVelha = $e -and $it.vertical -and "$($e.selecao)" -ne $SELECAO_VERTICAL -and $e.status -notin 'aprovado', 'gravado'
    if ($e -and ($e.sha -ne $it.sha -or $e.formato -ne $it.formato -or "$($e.refSha)" -ne "$($it.refSha)" -or $selVelha)) {
        Move-Item (Join-Path $it.dir 'estado.json') (Join-Path $it.dir "estado-invalido-$execucao.json"); $e = $null
    }
    if (-not $e) { $e = [pscustomobject]@{ sha = $it.sha; formato = $it.formato; refSha = $it.refSha; selecao = $(if ($it.vertical) { $SELECAO_VERTICAL }); pasta = $it.nome; decisao = $null; legenda = $null; capa = $null; correcoes = 0; recusados = @(); status = 'novo' } }
    if ($null -eq $e.recusados) { Set-Prop $e 'recusados' @() }
    $it.estado = $e
    $it.id = [string]$letras[$itens.Count]
    $itens += $it
}
function Save-Estado($it) { Set-Prop $it.estado 'atualizado' (Get-Date).ToString('o'); Save-Json $it.estado (Join-Path $it.dir 'estado.json') }

# Triagem: o que reaproveitar, o que decidir, o que só revisar.
foreach ($it in $itens | Where-Object status -eq 'pendente') {
    $e = $it.estado
    $it | Add-Member precisaLegenda (-not $it.legendaArq)
    $it | Add-Member precisaCapa (-not $it.temCapa)
    if ($e.status -eq 'humano') { $it.status = 'humano'; $it.erro = $e.motivo; continue }
    $legOk = (-not $it.precisaLegenda) -or ($e.legenda -and $e.legenda.aprovada)
    $capOk = (-not $it.precisaCapa) -or ($e.capa -and $e.capa.aprovada -and (Test-Path -LiteralPath $e.capa.arquivo) -and
        ((Get-FileHash -LiteralPath $e.capa.arquivo).Hash -eq $e.capa.sha))
    $mesmasRegras = ((-not $it.precisaLegenda) -or $e.legenda.regras -eq $regras) -and ((-not $it.precisaCapa) -or $e.capa.regras -eq $regras)
    $deTeste = ((-not $Teste) -and (($it.precisaLegenda -and $e.legenda.teste) -or ($it.precisaCapa -and $e.capa.teste)))
    if ($legOk -and $capOk -and $mesmasRegras -and -not $deTeste) { $it.status = 'reaproveitar'; continue }
    if ($e.decisao) { $it.status = 'montar'; continue }       # retomada: decisão já tomada, falta montar/revisar
    $it.status = 'decidir'
}

# ---------- preparo local (só para quem vai à rodada de decisão) ----------
# Seleção vertical (v2util analisar vertical): mede o recorte 9:16 real e o assunto, faz a busca fina em volta de clarões
# e mudanças bruscas, tira recusados e duplicatas e devolve até 6 opções em pé. $base continua a numeração nas trocas;
# $sub = subpasta de um trecho pedido (detalhe). As opções novas entram em $prep.quadros.
function Invoke-SelecaoVertical($it, $prep, [int]$base, [object[]]$recusados, [object[]]$amostras, [string]$sub) {
    $pasta = if ($sub) { Join-Path $it.dir $sub } else { $it.dir }
    New-Item -ItemType Directory -Force $pasta | Out-Null
    $am = if ($amostras) { @($amostras) } else { @($prep.amostrasIniciais) }
    $folha = Join-Path $pasta $(if ($base) { "folha-opcoes-$base.jpg" } else { 'folha-opcoes.jpg' })
    $entrada = Join-Path $pasta "analisar-$base.json"
    Save-Json ([ordered]@{ vertical = $true; amostras = $am; duracao = $prep.duracao; n = 6; base = $base; folha = $folha; cam = $prep.camFr
            pasta = $pasta; chave = "$($it.sha)|$PREPARO_VERSAO|$sub|$(@($am).Count)"; ffmpeg = $Ffmpeg; fonte = $prep.fonte; segmentos = @($prep.segmentos)
            recusados = @($recusados); ref_tex = $prep.refTex; max_buscas = 6; max_refino = 18; modelos_rembg = (Join-Path $prod 'SYSTEM\tools\modelos\rembg') }) $entrada
    $saida = Join-Path $pasta "analise-$base.json"
    Invoke-Py @('analisar', $entrada, $saida) | Out-Null
    $an = Read-Json $saida
    if (-not $prep.refTex) { $prep.refTex = $an.ref_tex }
    if (-not $sub -and -not $base) { $prep.buscas = @($an.buscas); $prep.motivos = $an.motivos; $prep.folha = $an.folha }
    $planoFala = if ($prep.plano) { [pscustomobject]@{ source = $prep.fonte } }
    $novos = @(foreach ($q in @($an.escolhidos | Where-Object { $_ })) {
            [pscustomobject]@{ numero = [int]$q.numero; t = [double]$q.t; src = [double]$q.src; fase = $(if ($sub) { 'detalhe' } else { $q.fase }); arquivo = $q.cheio; opcao = $q.opcao
                crop = @($q.crop_px); assunto = @($q.v.assunto); lum = [double]$q.lum; lumAssunto = [double]$(if ($q.v.m.lum) { $q.v.m.lum } else { $q.v.a.lum }); estouroAssunto = [double]$(if ($null -ne $q.v.m.estouro) { $q.v.m.estouro } else { $q.v.a.estouro }); areaAssunto = [double]$q.v.m.area
                tarja_topo = [double]$q.tarja_topo; tarja_base = [double]$q.tarja_base; ref = [bool]$q.forcar; legenda = [bool]$q.v.legenda; nota = [double]$q.nota
                fina = [bool]$q.fina; busca = $q.busca; marcador = [bool]$q.v.marcador; noturno = [bool]$q.noturno; vassin = @($q.vassin); fala = (Get-Fala $planoFala ([double]$q.src)) }
        })
    $prep.quadros = @($prep.quadros | Where-Object { $_ }) + $novos
    [pscustomobject]@{ folha = $an.folha; novos = $novos; motivos = $an.motivos; buscas = @($an.buscas) }
}
function Get-LinhaQuadro($q) {
    $extra = ''
    if ($q.ref) { $extra += ' · REF' }
    if ($q.busca) { $extra += " · busca fina a cada 0,1 s ($($q.busca.de)–$($q.busca.ate) s): pico de luz/mudança em $($q.busca.pico) s; este é o melhor legível, $($q.busca.lado)" }
    if ($q.legenda) { $extra += ' · possível legenda do jogo embaixo' }
    if ($q.marcador) { $extra += ' · marcador de destino discreto (aceitável)' }
    if ($q.noturno) { $extra += ' · cena noturna (a montagem clareia o assunto)' }
    if ($q.fala) { $extra += ' · "' + $q.fala + '"' }
    "$($q.numero) · $(Format-Tempo $q.t) · $([Math]::Round($q.src, 2)) s · $($q.fase)$extra"
}
function Invoke-Preparo($it) {
    $prep = Read-Json (Join-Path $it.dir 'preparo.json')
    # Preparo sem folha (nenhum quadro legível da outra vez) é refeito: as medições do vídeo continuam em cache.
    if ($prep -and $prep.versao -eq $PREPARO_VERSAO -and $prep.sha -eq $it.sha -and $prep.folha -and (Test-Path -LiteralPath $prep.folha)) { return $prep }
    $dur = [double](& $Ffprobe -v error -show_entries format=duration -of csv=p=0 $it.video)
    $plano = Find-Plano $it.nome $dur $it.vertical
    $fonte = if ($plano) { $plano.source } else { $it.video }
    $dim = (& $Ffprobe -v error -select_streams v:0 -show_entries stream=width,height -of csv=p=0 $fonte) -split ','
    $W = [int]$dim[0]; $H = [int]$dim[1]
    $cam = $null
    if ($plano -and $plano.cam) { $cam = [pscustomobject]@{ x = [double]$plano.cam.x; y = [double]$plano.cam.y; w = [double]$plano.cam.w; h = [double]$plano.cam.h } }
    elseif ($W -eq 1920 -and $H -eq 1080) { $cam = [pscustomobject]@{ x = 0; y = 0; w = 372; h = 268 } }   # gravações do BAST
    $am = Join-Path $it.dir 'amostras'
    New-Item -ItemType Directory -Force $am | Out-Null
    $k = 40
    $amostras = @()
    for ($i = 0; $i -lt $k; $i++) {
        $t = [Math]::Round($dur * (0.03 + 0.94 * $i / ($k - 1)), 2)
        $src = Get-TempoOriginal $plano $t
        $arq = Join-Path $am ('a{0:D2}.jpg' -f $i)
        Get-Quadro $fonte $src $arq 'scale=640:-2'
        $amostras += [ordered]@{ t = $t; src = $src; arquivo = $arq }
    }
    # Vídeo reaberto depois da revisão humana: instantes extras (tempo do corte) gravados em estado.amostras_extra
    # entram na mesma triagem local; nada é forçado como opção.
    $extras = @($it.estado.amostras_extra | Where-Object { $null -ne $_ } | ForEach-Object { [double]$_ } | Where-Object { $_ -ge 0 -and $_ -lt $dur })
    for ($i = 0; $i -lt $extras.Count; $i++) {
        $t = [Math]::Round($extras[$i], 2)
        $src = Get-TempoOriginal $plano $t
        $arq = Join-Path $am ('x{0:D2}.jpg' -f $i)
        Get-Quadro $fonte $src $arq 'scale=640:-2'
        $amostras += [ordered]@{ t = $t; src = $src; arquivo = $arq }
    }
    $refInfo = $null
    if ($it.referencia) {
        $refInfo = & (Join-Path $tc 'achar-referencia.ps1') -Video $it.video -Reference $it.referencia -OutDir (Join-Path $it.dir 'referencia') | ConvertFrom-Json
        $t = [double]$refInfo.segundos
        $amostras += [ordered]@{ t = $t; src = (Get-TempoOriginal $plano $t); arquivo = $refInfo.quadro; forcar = $true; usarReferencia = [bool]$refInfo.usarReferencia }
    }
    $camFr = $(if ($cam) { @(($cam.x / $W), ($cam.y / $H), ($cam.w / $W), ($cam.h / $H)) })
    $segmentos = $(if ($plano) { @($plano.segments) } else { @(, @(0.0, $dur, 1.0)) })
    if ($it.vertical) {
        # Vertical: o recorte 9:16 que vai ao celular é medido no assunto; busca fina em volta de clarões; até 6 opções.
        $prep = [pscustomobject]@{
            versao = $PREPARO_VERSAO; sha = $it.sha; duracao = $dur; fonte = $fonte; largura = $W; altura = $H; cam = $cam; camFr = $camFr
            plano = $(if ($plano) { $plano.arquivo }); planoSoma = $(if ($plano) { $plano.soma }); hook = $(if ($plano) { $plano.hook }); segmentos = $segmentos
            referencia = $refInfo; amostrasIniciais = $amostras; folha = $null; quadros = @(); refTex = $null; buscas = @(); motivos = $null
        }
        $null = Invoke-SelecaoVertical $it $prep 0 @($it.estado.recusados | Where-Object { $_ })
        Save-Json $prep (Join-Path $it.dir 'preparo.json')
        return $prep
    }
    $entrada = Join-Path $it.dir 'analisar.json'
    Save-Json ([ordered]@{ amostras = $amostras; duracao = $dur; n = 12; folha = (Join-Path $it.dir 'folha.jpg'); cam = $camFr }) $entrada
    Invoke-Py @('analisar', $entrada, (Join-Path $it.dir 'analise.json')) | Out-Null
    $an = Read-Json (Join-Path $it.dir 'analise.json')
    $quadros = foreach ($q in $an.escolhidos) {
        $cheio = Join-Path $it.dir ('quadro-{0:D2}.jpg' -f [int]$q.numero)
        Get-Quadro $fonte ([double]$q.src) $cheio ''                                  # resolução cheia (preservada)
        [pscustomobject]@{ numero = [int]$q.numero; t = [double]$q.t; src = [double]$q.src; fase = $q.fase; arquivo = $cheio
            tarja_topo = [double]$q.tarja_topo; tarja_base = [double]$q.tarja_base; lum = [double]$q.lum; ref = [bool]$q.forcar; fala = (Get-Fala $plano ([double]$q.src)) }
    }
    $prep = [pscustomobject]@{
        versao = $PREPARO_VERSAO; sha = $it.sha; duracao = $dur; fonte = $fonte; largura = $W; altura = $H; cam = $cam
        plano = $(if ($plano) { $plano.arquivo }); planoSoma = $(if ($plano) { $plano.soma }); hook = $(if ($plano) { $plano.hook }); segmentos = $segmentos; camFr = $camFr
        referencia = $refInfo; folha = $an.folha; amostras = $an.amostras; descartados = $an.descartados; quadros = @($quadros)
    }
    Save-Json $prep (Join-Path $it.dir 'preparo.json')
    $prep
}

function Get-Resumo($it, [object[]]$lista) {
    $p = $it.prep
    $leg = if ($it.legendaArq) { "já existe (título: `"$(([IO.File]::ReadAllLines($it.legendaArq, [Text.Encoding]::UTF8) | Where-Object { $_.Trim() } | Select-Object -First 1))`")" } else { 'criar' }
    $linhas = @(
        "### Vídeo $($it.id) [$($it.formato)] - pasta `"$($it.nome)`""
        "Título de trabalho: $($it.tituloTrabalho)"
        "Duração do corte: $(Format-Tempo $p.duracao). " + $(if ($p.plano) { "Plano de edição confirmado (soma dos trechos $([Math]::Round($p.planoSoma, 1)) s = duração); quadros da gravação original (tempo do corte / tempo original)." } else { 'Sem plano de edição: quadros do próprio vídeo.' })
        "Legenda: $leg. Capa: $(if ($it.precisaCapa) { 'criar' } else { 'já existe' })."
    )
    if ($p.hook) { $linhas += "Gancho escrito pelo usuário no vídeo: $($p.hook -replace '\*', '')" }
    if ($it.referencia) { $linhas += "Referência do usuário: o quadro marcado REF é o momento que ele quer na capa (priorize)." }
    if ($it.vertical) {
        $linhas += "Folha: opções já recortadas em pé, como vão ao celular (número acima de cada uma). Descartadas localmente: $(@($p.motivos.PSObject.Properties | ForEach-Object { "$($_.Value) $($_.Name)" }) -join ', ')."
        $linhas += "Opções (ID · corte · original · fase · observações · fala próxima):"
    }
    else { $linhas += "Momentos da folha (ID · corte · original · fase · fala próxima):" }
    foreach ($q in $(if ($lista) { $lista } else { $p.quadros })) { $linhas += Get-LinhaQuadro $q }
    $linhas -join "`n"
}

# ---------- montagem local ----------
function Get-QuadroPorNumero($it, $n) { $it.prep.quadros | Where-Object numero -eq ([int]$n) | Select-Object -First 1 }
function New-Spec($it) {
    $d = $it.estado.decisao
    $q = Get-QuadroPorNumero $it $d.quadro
    if (-not $q) { throw "quadro $($d.quadro) não existe na folha" }
    $porImagem = $q.ref -and $it.prep.referencia.usarReferencia
    if ($it.vertical -and $q.opcao) {
        # Opção em pé já medida: o recorte é o que o modelo viu; foco em % da opção. Zoom/deslocar da revisão partem dele.
        $W = [double]$it.prep.largura; $H = [double]$it.prep.altura
        $cx, $cy, $cw, $ch = @($q.crop | ForEach-Object { [double]$_ })
        $f = if (@($d.foco).Count -eq 4) { @($d.foco | ForEach-Object { [double]$_ }) } else { @(20, 25, 60, 45) }
        $fx = $cx + $f[0] / 100 * $cw; $fy = $cy + $f[1] / 100 * $ch; $fw = $f[2] / 100 * $cw; $fh = $f[3] / 100 * $ch
        $z = [double]$(if ($d.zoom) { [Math]::Min(2.2, [Math]::Max(1, [double]$d.zoom)) } else { 1 })
        $aTop = $q.tarja_topo * $H; $aBot = $H - $q.tarja_base * $H
        $nw = $cw / $z; $nh = $ch / $z
        $nx = if ($z -gt 1) { $fx + $fw / 2 - $nw / 2 } else { $cx }; $ny = if ($z -gt 1) { $fy + $fh / 2 - $nh / 2 } else { $cy }
        if ($d.deslocar) { $nx += [double]$d.deslocar[0] / 100 * $W; $ny += [double]$d.deslocar[1] / 100 * $H }
        $nx = [Math]::Min([Math]::Max(0, $nx), $W - $nw); $ny = [Math]::Min([Math]::Max($aTop, $ny), $aBot - $nh)
        $r2 = { param($v) [int](2 * [Math]::Floor($v / 2)) }
        $crop = "$(& $r2 $nw):$(& $r2 $nh):$(& $r2 $nx):$(& $r2 $ny)"
        $s = 1080 / $nw
        $prot = @([int][Math]::Max(0, ($fx - $nx) * $s), [int][Math]::Max(0, ($fy - $ny) * $s), [int]($fw * $s), [int]($fh * $s))
        $centroFoco = $prot[1] + $prot[3] / 2
        $pos = if ($d.posicao_texto) { $d.posicao_texto } elseif ($centroFoco -lt 960) { 'baixo' } else { 'topo' }
        # Instante: o validado fica fixo quando veio da busca fina (luz mudando) ou quando a conferência pediu.
        $janela = if ($q.fina -or $q.busca -or $d.fixar) { 0 } else { 0.25 }
        $clarear = if ($q.lumAssunto -gt 0 -and $q.lumAssunto -lt 45 -and $q.estouroAssunto -lt 0.02) { 1.3 } else { $null }   # só assunto escuro
        $spec = [ordered]@{ formato = 'vertical'; fundo = [ordered]@{ segundo = $q.src; crop = $crop; clarear = $clarear; janela = $janela }; frase = $d.frase; destaque = $d.destaque; posicao_texto = $pos; proteger = @(, $prot) }
    }
    elseif ($it.vertical) {
        $r = Get-Recorte $it.prep $q $d.foco 'vertical' ([double]$(if ($d.zoom) { $d.zoom } else { 1 })) $(if ($d.deslocar) { $d.deslocar } else { @(0, 0) })
        $w, $h = ($r.crop -split ':')[0..1] | ForEach-Object { [double]$_ }
        $s = 1080 / $w; $fh = 1080 * $h / $w
        $y0 = if ($fh -ge 1900) { 0 } else { [Math]::Max(0, [Math]::Min(1920 - $fh, 285 + (1350 - $fh) / 2)) }
        $px = ($r.fx - $r.x) * $s; $py = ($r.fy - $r.y) * $s * ($(if ($fh -ge 1900) { 1920 / $fh } else { 1 })) + $y0
        $prot = @([int][Math]::Max(0, $px), [int][Math]::Max(0, $py), [int]($r.fw * $s), [int]($r.fh * $s * $(if ($fh -ge 1900) { 1920 / $fh } else { 1 })))
        $centroFoco = $py + $prot[3] / 2
        $pos = if ($d.posicao_texto) { $d.posicao_texto } elseif ($centroFoco -lt 960) { 'baixo' } else { 'topo' }
        $spec = [ordered]@{ formato = 'vertical'; fundo = [ordered]@{ segundo = $q.src; crop = $r.crop; clarear = (Get-Clarear $q) }; frase = $d.frase; destaque = $d.destaque; posicao_texto = $pos; proteger = @(, $prot) }
    }
    else {
        $qa = Get-QuadroPorNumero $it $(if ($d.quadro_acao) { $d.quadro_acao } else { $d.quadro })
        $rf = Get-Recorte $it.prep $q $d.foco 'fundo' ([double]$(if ($d.zoom_fundo) { $d.zoom_fundo } else { 1 })) $(if ($d.deslocar_fundo) { $d.deslocar_fundo } else { @(0, 0) })
        $ra = Get-Recorte $it.prep $qa $(if ($d.foco_acao) { $d.foco_acao } else { $d.foco }) 'acao' ([double]$(if ($d.zoom) { $d.zoom } else { 1 })) $(if ($d.deslocar) { $d.deslocar } else { @(0, 0) })
        $spec = [ordered]@{ formato = 'horizontal'; fundo = [ordered]@{ segundo = $q.src; crop = $rf.crop; clarear = (Get-Clarear $q) }; acao = [ordered]@{ segundo = $qa.src; crop = $ra.crop; clarear = (Get-Clarear $qa) }
            frase = $d.frase; destaque = $d.destaque; lado_texto = 'esquerda'; espelhar = $false }
    }
    if ($porImagem) { $spec.imagem = $it.referencia } else { $spec.video = $it.prep.fonte }
    $spec
}
function Invoke-Montagem($it) {
    if ($SimularFalha -and $it.nome -eq $SimularFalha) { throw 'falha simulada na montagem (teste)' }
    $spec = New-Spec $it
    # Se nenhuma posição livra a área protegida, a última tentativa é 'baixo' (cobre pernas, não a cabeça).
    $tentativas = @(if ($it.vertical -and -not $it.estado.decisao.posicao_texto) { @($spec.posicao_texto) + (@('topo', 'meio') | Where-Object { $_ -ne $spec.posicao_texto }) + 'baixo' } else { '-' })
    $saidaCapa = Join-Path $it.dir 'capa'
    foreach ($pos in $tentativas) {
        if ($it.vertical) { $spec.posicao_texto = $pos }
        $specArq = Join-Path $it.dir 'spec.json'
        Save-Json $spec $specArq
        $log = Join-Path $it.dir 'capa-local.log'
        $ErrorActionPreference = 'Continue'
        $avs = $null
        $o = & (Join-Path $tc 'capa-local.ps1') -Spec $specArq -OutDir $saidaCapa -WarningVariable avs -WarningAction SilentlyContinue 2>&1 | ForEach-Object { "$_" }
        $ErrorActionPreference = 'Stop'
        [IO.File]::WriteAllLines($log, [string[]]$o, $utf8)
        $txt = $o -join "`n"
        $i = $txt.IndexOf('{'); if ($i -lt 0) { throw "capa-local falhou: $(($o | Select-Object -Last 2) -join ' ')" }
        $r = $txt.Substring($i) | ConvertFrom-Json
        $principal = $r.capas[0]
        $protegida = @($principal.problemas | Where-Object { $_ -match 'área protegida|recorte central' })
        if ($protegida.Count -eq 0) { break }
    }
    if (-not $principal -or -not (Test-Path -LiteralPath $principal.arquivo)) { throw 'a capa não foi gerada' }
    $avisos = @($avs | ForEach-Object { "aviso: $_" })
    Set-Prop $it 'fundoInfo' ([pscustomobject]@{ arquivo = $r.fundo.arquivo; segundo = $(if ($r.fundo.info) { [double]$r.fundo.info.segundo }) })
    Set-Prop $it 'spec' $spec
    Set-Prop $it 'capa' ([pscustomobject]@{ arquivo = $principal.arquivo; previas = @($principal.previas); problemas = @($principal.problemas) + $avisos })
}
function Get-LegendaTexto($it) {
    $d = $it.estado.decisao
    $tags = @($d.hashtags | ForEach-Object { $t = "$_".Trim().ToLower(); if (-not $t.StartsWith('#')) { "#$t" } else { $t } })
    "$($d.titulo)`n`n$($d.descricao)`n`n$($d.seguir)`n`n$($tags -join ' ')".Trim()
}
function Test-Legenda($it) {
    if (-not $it.precisaLegenda) { return $null }
    $rasc = Join-Path $it.dir 'legenda-rascunho.txt'
    [IO.File]::WriteAllText($rasc, (Get-LegendaTexto $it), $utf8)
    try { & (Join-Path $tc 'salvar-legenda.ps1') -Folder $it.pasta -Draft $rasc -SoConferir | Out-Null; $null }
    catch { $_.Exception.Message }
}

# ---------- rodada 1: decisão ----------
$sistemaDecisao = Join-Path $PSScriptRoot 'prompt-decisao.md'
$sistemaRevisao = Join-Path $PSScriptRoot 'prompt-revisao.md'
$decidir = @($itens | Where-Object status -eq 'decidir')
foreach ($it in $decidir) {
    try { Set-Prop $it 'prep' (Invoke-Preparo $it) }
    catch { $it.status = 'erro'; $it.erro = "preparo: $($_.Exception.Message)" }
}
foreach ($it in $itens | Where-Object status -eq 'montar') { Set-Prop $it 'prep' (Invoke-Preparo $it) }
$decidir = @($decidir | Where-Object status -eq 'decidir')
# Sem folha (nenhum quadro legível): o vídeo não entra na chamada, para não derrubar a decisão dos outros.
foreach ($it in $decidir | Where-Object { -not $_.prep.folha -or -not (Test-Path -LiteralPath $_.prep.folha) }) {
    $mot = if ($it.prep.motivos) { ($it.prep.motivos.PSObject.Properties | ForEach-Object { "$($_.Name): $($_.Value)" }) -join '; ' } else { 'sem detalhe' }
    $it.status = 'erro'; $it.erro = "nenhum quadro legível para a capa (descartes: $mot)"
    $it.sugestao = 'Ponha na pasta uma imagem referencia.png (ou .jpg) com o momento desejado e apague este arquivo; a próxima execução monta a capa a partir dela.'
}
$decidir = @($decidir | Where-Object status -eq 'decidir')

if ($SemModelo) {
    $res = [ordered]@{ modelo = 'não chamado (-SemModelo)'; regras = $regras
        itens = @($itens | ForEach-Object { [ordered]@{ id = $_.id; pasta = $_.nome; status = $_.status; erro = $_.erro; folha = $_.prep.folha; resumo = $(if ($_.prep) { Get-Resumo $_ }) } }) }
    foreach ($it in $itens) { if ($it.trava) { Remove-Item $it.trava -Force -ErrorAction SilentlyContinue } }
    $res | ConvertTo-Json -Depth 6
    exit 0
}

# Pedido de detalhe (quadros em tamanho cheio ou um trecho do corte), atendido localmente; usado na decisão e na correção.
function Get-PartesDetalhe([object[]]$pedidos, [object[]]$lista) {
    $extra = @(@{ texto = 'Detalhes pedidos. Decida agora os vídeos que faltam (mesmo formato JSON).' })
    foreach ($pd in $pedidos) {
        $it = $lista | Where-Object id -eq $pd.id; if (-not $it) { continue }
        if ($pd.quadros) {
            foreach ($n in @($pd.quadros | Select-Object -First 3)) {
                $q = Get-QuadroPorNumero $it $n; if (-not $q) { continue }
                if ($q.opcao) { $extra += @{ texto = "Vídeo $($it.id), opção $n ampliada (recorte em pé, resolução cheia):" }; $extra += @{ imagem = $q.opcao }; continue }
                $med = $q.arquivo -replace '\.jpg$', '-1280.jpg'
                & $Ffmpeg -v error -y -i $q.arquivo -vf 'scale=1280:-2' -q:v 3 $med 2>$null
                $extra += @{ texto = "Vídeo $($it.id), quadro $n em tamanho cheio:" }; $extra += @{ imagem = $med }
            }
        }
        elseif ($null -ne $pd.de) {
            $de = ConvertFrom-Tempo $pd.de; $ate = ConvertFrom-Tempo $pd.ate
            if ($ate -le $de) { $ate = $de + 10 }
            $base = 100 * (1 + [int](($it.prep.quadros | Measure-Object numero -Maximum).Maximum / 100))
            $plano = if ($it.prep.segmentos) { [pscustomobject]@{ segments = @($it.prep.segmentos) } }
            $c = $it.prep.cam
            $camFr = $(if ($c) { @(($c.x / $it.prep.largura), ($c.y / $it.prep.altura), ($c.w / $it.prep.largura), ($c.h / $it.prep.altura)) })
            # Amostras do trecho (640 px) medidas como na seleção inicial; cada uma guarda ID, tempo do corte e da fonte.
            $sub = "detalhe-$base"; $dirSub = Join-Path $it.dir $sub
            New-Item -ItemType Directory -Force $dirSub | Out-Null
            $amostras = @(for ($i = 0; $i -lt 12; $i++) {
                    $t = [Math]::Round($de + ($ate - $de) * $i / 11, 2); $src = Get-TempoOriginal $plano $t
                    $arq = Join-Path $dirSub ('a{0:D2}.jpg' -f $i)
                    Get-Quadro $it.prep.fonte $src $arq 'scale=640:-2'
                    [ordered]@{ t = $t; src = $src; arquivo = $arq }
                })
            if ($it.vertical -and $it.prep.amostrasIniciais) {
                $sel = Invoke-SelecaoVertical $it $it.prep $base @($it.estado.recusados | Where-Object { $_ }) $amostras $sub
                Save-Json $it.prep (Join-Path $it.dir 'preparo.json')
                if (-not $sel.novos.Count) { $extra += @{ texto = "Vídeo $($it.id), trecho $(Format-Tempo $de)-$(Format-Tempo $ate): nenhum quadro legível (motivos: $(@($sel.motivos.PSObject.Properties | ForEach-Object { "$($_.Value) $($_.Name)" }) -join ', ')). Decida com a folha anterior." }; continue }
                $extra += @{ texto = "Vídeo $($it.id), trecho $(Format-Tempo $de)-$(Format-Tempo $ate), opções legíveis em pé:`n" + (($sel.novos | ForEach-Object { Get-LinhaQuadro $_ }) -join "`n") }; $extra += @{ imagem = $sel.folha }
                continue
            }
            $mj = Join-Path $dirSub 'medir.json'; $mo = Join-Path $dirSub 'medir.out.json'
            Save-Json ([ordered]@{ cam = $camFr; itens = $amostras }) $mj
            Invoke-Py @('medir', $mj, $mo) | Out-Null
            $novos = @(); $k = 0
            foreach ($a in @((Read-Json $mo).itens)) {
                if ($a.descartado) { continue }
                $k++
                $arq = Join-Path $it.dir ('quadro-{0}.jpg' -f ($base + $k))
                Get-Quadro $it.prep.fonte ([double]$a.src) $arq ''
                $novos += [pscustomobject]@{ numero = $base + $k; t = [double]$a.t; src = [double]$a.src; fase = 'detalhe'; arquivo = $arq; tarja_topo = [double]$a.tarja_topo; tarja_base = [double]$a.tarja_base
                    lum = [double]$a.lum; ref = $false; fala = (Get-Fala $(if ($it.prep.plano) { [pscustomobject]@{ source = $it.prep.fonte } }) ([double]$a.src)) }
            }
            if (-not $novos.Count) { $extra += @{ texto = "Vídeo $($it.id), trecho $(Format-Tempo $de)-$(Format-Tempo $ate): nenhum quadro legível. Decida com a folha anterior." }; continue }
            $it.prep.quadros = @($it.prep.quadros) + $novos
            Save-Json $it.prep (Join-Path $it.dir 'preparo.json')
            $fj = Join-Path $it.dir 'detalhe.json'; $ff = Join-Path $it.dir 'folha-detalhe.jpg'
            Save-Json ([ordered]@{ folha = $ff; itens = @($novos | ForEach-Object { [ordered]@{ arquivo = $_.arquivo; rotulo = "$($_.numero)"; sub = (Format-Tempo $_.t) } }); cam = $camFr }) $fj
            Invoke-Py @('folha', $fj) | Out-Null
            $extra += @{ texto = "Vídeo $($it.id), trecho $(Format-Tempo $de)-$(Format-Tempo $ate) (só os legíveis, $($novos.Count) de 12):`n" + (($novos | ForEach-Object { Get-LinhaQuadro $_ }) -join "`n") }; $extra += @{ imagem = $ff }
        }
    }
    $extra
}
function Set-Decisao($it, $d) {
    Set-Prop $it.estado 'decisao' $d
    $it.estado.status = 'decidido'
    Save-Estado $it
    $it.status = 'montar'
}
try {
    if ($decidir.Count) {
        $partes = @(@{ texto = (Get-Estilo) + "`n`nDecida $($decidir.Count) vídeo(s). Cada resumo é seguido da folha dele.`n" })
        foreach ($it in $decidir) {
            $partes += @{ texto = Get-Resumo $it }
            $partes += @{ imagem = $it.prep.folha }
            if ($it.referencia) { $partes += @{ texto = "Imagem de referência do usuário (vídeo $($it.id)):" }; $partes += @{ imagem = $it.referencia } }
        }
        $r1 = Invoke-Modelo 'decisao' @($decidir.id) $sistemaDecisao $partes
        foreach ($d in @($r1.json.videos)) { $it = $decidir | Where-Object id -eq $d.id; if ($it) { Set-Decisao $it $d } }
        $pedidos = @($r1.json.pedidos | Where-Object { $_ })
        if ($pedidos.Count) {
            $extra = Get-PartesDetalhe $pedidos $decidir
            $r1b = Invoke-Modelo 'detalhe' @($pedidos.id) $sistemaDecisao $extra $r1.sessao
            foreach ($d in @($r1b.json.videos)) { $it = $decidir | Where-Object id -eq $d.id; if ($it) { Set-Decisao $it $d } }
        }
        foreach ($it in $decidir | Where-Object status -eq 'decidir') { $it.status = 'erro'; $it.erro = 'o modelo não decidiu este vídeo' }
    }
}
catch { foreach ($it in $decidir | Where-Object status -eq 'decidir') { $it.status = 'erro'; $it.erro = "decisão: $($_.Exception.Message)" } }

# ---------- montagem + revisão limpa ----------
function Test-Recusado($it, $q) { @($it.estado.recusados | Where-Object { $_ -and [Math]::Abs([double]$_.src - [double]$q.src) -lt 0.6 }).Count -gt 0 }
function Add-Recusado($it, [string]$motivo) {
    $q = Get-QuadroPorNumero $it $it.estado.decisao.quadro
    if (-not $q -or (Test-Recusado $it $q)) { return }
    $it.estado.recusados = @($it.estado.recusados | Where-Object { $_ }) + [pscustomobject]@{ numero = $q.numero; src = $q.src; vassin = @($q.vassin); motivo = $motivo }
    Save-Estado $it
}
# Reserva da mesma resposta: testada antes de pedir nova decisão ao modelo.
function Use-Reserva($it) {
    $d = $it.estado.decisao; $rv = $d.reserva
    if (-not $rv -or -not $rv.quadro -or $d.reservaUsada) { return $false }
    $q2 = Get-QuadroPorNumero $it $rv.quadro
    if (-not $q2 -or (Test-Recusado $it $q2) -or [int]$rv.quadro -eq [int]$d.quadro) { return $false }
    $novo = $d | ConvertTo-Json -Depth 8 | ConvertFrom-Json
    foreach ($k in 'zoom', 'deslocar', 'posicao_texto', 'fixar', 'reserva') { $novo.PSObject.Properties.Remove($k) }
    $novo.quadro = [int]$rv.quadro; Set-Prop $novo 'foco' $rv.foco; Set-Prop $novo 'reservaUsada' $true
    Set-Decisao $it $novo
    $true
}
# Confere o fundo exportado contra a opção validada (mesma caixa do assunto): o recorte.ps1 pode ter trocado o
# instante (±0,25 s) para um clarão ou perdido o gesto. Fixa o instante; se ainda falhar, testa a reserva.
function Test-Exportado($it, $q) {
    $w, $h, $x, $y = $it.spec.fundo.crop -split ':'
    $ref = Join-Path $it.dir 'conferir-ref.jpg'
    $ErrorActionPreference = 'Continue'
    & $Ffmpeg -v error -y -i $q.arquivo -vf "crop=${w}:${h}:${x}:${y}" -q:v 2 $ref 2>$null
    $ErrorActionPreference = 'Stop'
    $p = @($it.spec.proteger)[0]
    $fj = Join-Path $it.dir 'conferir.json'
    Save-Json ([ordered]@{ opcao = $ref; exportado = $it.fundoInfo.arquivo; caixa = @(($p[0] / 1080), ($p[1] / 1920), ($p[2] / 1080), ($p[3] / 1920)) }) $fj
    (Invoke-Py @('conferir', $fj) | Select-Object -Last 1) | ConvertFrom-Json
}
function Confirm-Exportado($it) {
    for ($k = 0; $k -lt 3; $k++) {
        $q = Get-QuadroPorNumero $it $it.estado.decisao.quadro
        $cf = Test-Exportado $it $q
        Set-Prop $it 'tempos' ([pscustomobject]@{ quadro = $q.numero; escolhido = $q.src; final = $it.fundoInfo.segundo; janela = $it.spec.fundo.janela; conferencia = $(if ($cf.ok) { 'ok' } else { $cf.motivo }) })
        Set-Prop $it.estado 'tempos' $it.tempos; Save-Estado $it
        if ($cf.ok) { return }
        $moveu = $null -ne $it.fundoInfo.segundo -and [Math]::Abs([double]$it.fundoInfo.segundo - $q.src) -gt 0.01
        if ($moveu -and -not $it.estado.decisao.fixar) {
            Set-Prop $it.estado.decisao 'fixar' $true
            $it.acoes += "instante fixado em $($q.src) s (o recorte tinha ido para $($it.fundoInfo.segundo) s): $($cf.motivo)"
            Invoke-Montagem $it; continue
        }
        if (Use-Reserva $it) { $it.acoes += "reserva (opção $($it.estado.decisao.quadro)) testada sem nova chamada: $($cf.motivo)"; Invoke-Montagem $it; continue }
        $it.capa.problemas = @($it.capa.problemas) + "conferência local: $($cf.motivo)"
        return
    }
}
function Invoke-Montar($it) {
    try {
        if ($it.precisaCapa) {
            Invoke-Montagem $it
            if ($it.vertical -and (Get-QuadroPorNumero $it $it.estado.decisao.quadro).opcao) { Confirm-Exportado $it }
        }
        Set-Prop $it 'problemaLegenda' (Test-Legenda $it)
        # Chamada: 2 a 5 palavras no total (frase + destaque); passa como falha concreta para a revisão corrigir.
        $d = $it.estado.decisao
        $nPal = @("$($d.frase) $(if (-not $it.vertical) { $d.destaque })" -split '\s+' | Where-Object { $_ -match '\w' }).Count
        Set-Prop $it 'problemaChamada' $(if ($it.precisaCapa -and ($nPal -gt 5 -or $nPal -lt 2)) { "a chamada tem $nPal palavras (limite 2 a 5): devolva frase/destaque curtos no ajuste" })
        $it.status = 'revisar'
    }
    catch { $it.status = 'erro'; $it.erro = "montagem: $($_.Exception.Message)" }
}
foreach ($it in $itens | Where-Object status -eq 'montar') { Invoke-Montar $it }

# Aprovação antiga com regras velhas (ou de teste, fora do teste): vai só para a revisão, com os arquivos já prontos.
foreach ($it in $itens | Where-Object status -eq 'reaproveitar') {
    $e = $it.estado
    $velha = ($it.precisaCapa -and $e.capa.regras -ne $regras) -or ($it.precisaLegenda -and $e.legenda.regras -ne $regras) -or
        ((-not $Teste) -and (($it.precisaLegenda -and $e.legenda.teste) -or ($it.precisaCapa -and $e.capa.teste)))
    if ($velha) {
        if (-not $it.prep) { Set-Prop $it 'prep' (Invoke-Preparo $it) }
        Invoke-Montar $it
    }
}

function Get-Promessa($it) {
    $leg = if ($it.precisaLegenda) { Get-LegendaTexto $it } else { [IO.File]::ReadAllText($it.legendaArq, [Text.Encoding]::UTF8).Trim() }
    $l = @("### $($it.id) [$($it.formato)]", "Promessa (título de trabalho do usuário): $($it.tituloTrabalho)")
    if ($it.prep.hook) { $l += "Gancho do usuário: $($it.prep.hook -replace '\*', '')" }
    if ($it.referencia) { $l += 'O usuário deu uma imagem de referência do momento desejado (anexa ao fim).' }
    $l += "Chamada da capa: $($it.estado.decisao.frase) / destaque: $($it.estado.decisao.destaque)"
    $l += "Legenda$(if (-not $it.precisaLegenda) { ' (do usuário, não alterar)' }):`n$leg"
    if ($it.problemaLegenda) { $l += "PROBLEMA LOCAL NA LEGENDA (corrija no ajuste): $($it.problemaLegenda)" }
    if ($it.problemaChamada) { $l += "PROBLEMA LOCAL NA CHAMADA: $($it.problemaChamada)" }
    if (@($it.capa.problemas).Count) { $l += "Avisos da montagem: $(@($it.capa.problemas) -join '; ')" }
    $l -join "`n"
}
function Invoke-Revisao([object[]]$lote, [string]$rodada) {
    $fj = Join-Path $Trabalho "revisao-$execucao-$rodada.json"
    $folhaRev = Join-Path $Trabalho "revisao-$execucao-$rodada.jpg"
    Save-Json ([ordered]@{ folha = $folhaRev; itens = @($lote | ForEach-Object { [ordered]@{ id = $_.id; arte = $_.capa.arquivo; previas = @($_.capa.previas) } }) }) $fj
    Invoke-Py @('revisao', $fj) | Out-Null
    $partes = @(@{ texto = "Revise $($lote.Count) capa(s).`n`n" + (($lote | ForEach-Object { Get-Promessa $_ }) -join "`n`n") }, @{ imagem = $folhaRev })
    foreach ($it in $lote) { $partes += @{ texto = "Arte inteira $($it.id):" }; $partes += @{ imagem = $it.capa.arquivo } }
    foreach ($it in $lote | Where-Object referencia) { $partes += @{ texto = "Referência do usuário ($($it.id)):" }; $partes += @{ imagem = $it.referencia } }
    (Invoke-Modelo $rodada @($lote.id) $sistemaRevisao $partes).json
}
function Invoke-Troca($it, [string]$motivo) {
    $proibido = @($it.estado.decisao.quadro, $it.estado.decisao.quadro_acao) | Where-Object { $_ } | Select-Object -Unique
    if ($it.vertical -and $it.prep.amostrasIniciais) {
        # Nova folha em pé sem as cenas recusadas (mesmo instante ou mesma imagem); a numeração continua.
        $base = [int](($it.prep.quadros | Measure-Object numero -Maximum).Maximum)
        $sel = Invoke-SelecaoVertical $it $it.prep $base @($it.estado.recusados | Where-Object { $_ })
        Save-Json $it.prep (Join-Path $it.dir 'preparo.json')
        if (-not $sel.novos.Count) { throw 'não sobrou outra cena legível que não tenha sido recusada' }
        $texto = (Get-Resumo $it $sel.novos) + "`n`nO revisor recusou a cena anterior (opção $($proibido -join '/')): $motivo`nAs cenas recusadas foram retiradas desta folha. Escolha outra opção (e uma reserva, se houver) e confira a chamada (2 a 5 palavras). Mantenha a legenda se não houver motivo para mudar (repita os campos dela)."
        $partes = @(@{ texto = $texto }, @{ imagem = $sel.folha })
    }
    else {
        $partes = @(@{ texto = (Get-Resumo $it) + "`n`nO revisor recusou a cena anterior (quadro $($proibido -join '/')): $motivo`nEscolha outra cena para a capa deste vídeo e confira a chamada (frase + destaque com no máximo 5 palavras no total). Mantenha a legenda se não houver motivo para mudar (repita os campos dela)." }, @{ imagem = $it.prep.folha })
    }
    $rc = Invoke-Modelo 'correcao' @($it.id) $sistemaDecisao $partes
    $ped = @($rc.json.pedidos | Where-Object { $_ })
    if ($ped.Count -and -not @($rc.json.videos | Where-Object { $_ }).Count) {   # @($null).Count é 1 no PowerShell
        $extra = Get-PartesDetalhe $ped @($it)
        $rc = Invoke-Modelo 'correcao-detalhe' @($it.id) $sistemaDecisao $extra $rc.sessao
    }
    $d = @($rc.json.videos)[0]
    if (-not $d) { throw 'correção sem decisão' }
    Set-Prop $d 'id' $it.id
    foreach ($k in 'titulo', 'descricao', 'seguir', 'hashtags') { if (-not $d.$k -and $it.estado.decisao.$k) { Set-Prop $d $k $it.estado.decisao.$k } }
    if ($it.vertical) {
        # A correção precisa mudar o que causou a reprovação: cena recusada não volta (usa a reserva dela, se houver).
        $qn = Get-QuadroPorNumero $it $d.quadro
        if (-not $qn -or (Test-Recusado $it $qn)) {
            $rv = $d.reserva; $qr = if ($rv) { Get-QuadroPorNumero $it $rv.quadro }
            if ($qr -and -not (Test-Recusado $it $qr)) { $d.quadro = [int]$rv.quadro; Set-Prop $d 'foco' $rv.foco; Set-Prop $d 'reservaUsada' $true }
            else { throw "a correção repetiu uma cena recusada (opção $($d.quadro))" }
        }
    }
    $d
}
function Get-SugestaoHumano($it) {
    $l = @()
    $f = if ($it.vertical) { @(Get-ChildItem -LiteralPath $it.dir -Recurse -Filter 'folha-opcoes*.jpg' -File | Sort-Object LastWriteTime | ForEach-Object FullName) } else { @($it.prep.folha) }
    if ($f) { $l += "Melhores opções disponíveis: $($f -join ' | ')" }
    if ($it.capa.arquivo) { $l += "Última capa: $($it.capa.arquivo)" }
    if (@($it.estado.recusados | Where-Object { $_ }).Count) { $l += "Cenas recusadas: $(@($it.estado.recusados | Where-Object { $_ } | ForEach-Object { "$($_.src) s" }) -join ', ')" }
    $l -join "`r`n"
}

$revisar = @($itens | Where-Object { $_.status -eq 'revisar' })
$volta = 0
while ($revisar.Count) {
    try { $rv = Invoke-Revisao $revisar $(if ($volta -eq 0) { 'revisao' } else { "revisao$($volta + 1)" }) }
    catch { foreach ($it in $revisar) { $it.status = 'erro'; $it.erro = "revisão: $($_.Exception.Message)" }; break }
    $proximos = @()
    foreach ($it in $revisar) {
        $v = @($rv.videos) | Where-Object id -eq $it.id | Select-Object -First 1
        if (-not $v) { $it.status = 'erro'; $it.erro = 'o revisor não respondeu este vídeo'; continue }
        if ($v.ok -and -not $it.problemaLegenda -and -not $it.problemaChamada) { $it.status = 'aprovado'; continue }
        $motivo = if ($v.motivo) { $v.motivo } else { "$($it.problemaLegenda) $($it.problemaChamada)".Trim() }
        if ($v.regiao) { $motivo += " [região: $($v.regiao)]" }
        # Limite de correções reais; a reprovação seguinte é registrada à parte e vai para a revisão humana.
        if ([int]$it.estado.correcoes -ge $MaxCorrecoes) {
            $it.acoes += "reprovação final (depois de $($it.estado.correcoes) correções): $motivo"
            if ($it.vertical) { Add-Recusado $it $motivo }
            $it.status = 'humano'; $it.erro = "revisão humana após $($it.estado.correcoes) correções: $motivo"
            $it.estado.status = 'humano'; Set-Prop $it.estado 'motivo' $it.erro; Set-Prop $it.estado 'reprovacao_final' $motivo
            Set-Prop $it 'sugestao' (Get-SugestaoHumano $it); Save-Estado $it; continue
        }
        try {
            $aj = $v.ajuste
            $d = $it.estado.decisao
            $antes = $d | ConvertTo-Json -Depth 8 -Compress
            $trocar = [bool]$aj.trocar_quadro
            if (-not $trocar) {
                foreach ($k in 'frase', 'destaque', 'posicao_texto', 'titulo', 'descricao', 'hashtags') { if ($aj.$k) { Set-Prop $d $k $aj.$k } }
                $pref = if (-not $it.vertical -and $aj.painel -eq 'fundo') { '_fundo' } else { '' }
                if ($aj.zoom) { Set-Prop $d "zoom$pref" ([double]$aj.zoom * [double]$(if ($d."zoom$pref") { $d."zoom$pref" } else { 1 })) }
                if ($aj.deslocar) { Set-Prop $d "deslocar$pref" $aj.deslocar }
                if (($d | ConvertTo-Json -Depth 8 -Compress) -eq $antes) { $trocar = $true }   # ajuste que não muda nada não conta como correção
            }
            $it.estado.correcoes = [int]$it.estado.correcoes + 1
            if ($trocar) {
                if ($it.vertical) { Add-Recusado $it $motivo }
                if ($it.vertical -and (Use-Reserva $it)) { $d = $it.estado.decisao; $it.acoes += "correção $($it.estado.correcoes) (reserva, opção $($d.quadro), sem nova chamada): $motivo" }
                else { $d = Invoke-Troca $it $motivo; $it.acoes += "correção $($it.estado.correcoes) (nova cena, opção $($d.quadro)): $motivo" }
            }
            else { $it.acoes += "correção $($it.estado.correcoes) (texto/recorte, mesmo quadro): $motivo" }
            Set-Decisao $it $d
            Invoke-Montar $it
            if ($it.status -eq 'revisar') { $proximos += $it }
        }
        catch { $it.status = 'erro'; $it.erro = "correção: $($_.Exception.Message)" }
    }
    $revisar = $proximos
    $volta++
}

# ---------- gravação na fila (nunca move, nunca publica) ----------
foreach ($it in $itens | Where-Object { $_.status -in 'aprovado', 'reaproveitar' }) {
    try {
        if ($SimularFalha -and $it.nome -eq $SimularFalha) { throw 'falha simulada (teste)' }
        $e = $it.estado
        if ($it.status -eq 'aprovado') {
            if ($it.precisaLegenda) { Set-Prop $e 'legenda' ([pscustomobject]@{ texto = (Get-LegendaTexto $it); aprovada = $true; regras = $regras; teste = [bool]$Teste }) }
            if ($it.precisaCapa) {
                $fixa = Join-Path $it.dir "aprovada$([IO.Path]::GetExtension($it.capa.arquivo))"
                Copy-Item -LiteralPath $it.capa.arquivo $fixa -Force
                Set-Prop $e 'capa' ([pscustomobject]@{ arquivo = $fixa; sha = (Get-FileHash -LiteralPath $fixa).Hash; aprovada = $true; regras = $regras; teste = [bool]$Teste; spec = $it.spec; previas = @($it.capa.previas); tempos = $it.tempos })
            }
            $e.status = 'aprovado'; Save-Estado $it
        }
        $gravou = @()
        if ($it.precisaLegenda) {
            $rasc = Join-Path $it.dir 'legenda-final.txt'
            [IO.File]::WriteAllText($rasc, $e.legenda.texto, $utf8)
            $gravou += & (Join-Path $tc 'salvar-legenda.ps1') -Folder $it.pasta -Draft $rasc
        }
        if ($it.precisaCapa) { $gravou += & (Join-Path $tc 'salvar-thumb.ps1') -File $e.capa.arquivo -Folder $it.pasta }
        $it.resultado = $gravou
        if ($it.status -eq 'reaproveitar') { $it.acoes += 'reaproveitado sem modelo (SHA-256, formato, referência e regras conferidos)' }
        $e.status = 'gravado'; Save-Estado $it
    }
    catch { $it.status = 'erro'; $it.erro = "gravação: $($_.Exception.Message)" }
}
# Erro ou revisão humana: THUMB-ERRO.txt na pasta, para a rotina não tentar de novo até o usuário apagar.
foreach ($it in $itens | Where-Object { $_.status -in 'erro', 'humano' }) {
    if ($it.pasta -and (Test-Path -LiteralPath $it.pasta) -and $it.estado) {
        [IO.File]::WriteAllText((Join-Path $it.pasta 'THUMB-ERRO.txt'), "Capas V2 ($execucao): $($it.erro)`r`n$(if ($it.sugestao) { "$($it.sugestao)`r`n" })", [Text.UTF8Encoding]::new($true))
    }
}
foreach ($it in $itens) { if ($it.trava) { Remove-Item -LiteralPath $it.trava -Force -ErrorAction SilentlyContinue } }

$soma = { param($k) ($chamadas | Measure-Object $k -Sum).Sum }
[ordered]@{
    execucao = $execucao; modelo = $Modelo; regras = $regras; teste = [bool]$Teste
    itens = @($itens | ForEach-Object { [ordered]@{ id = $_.id; pasta = $_.nome; formato = $_.formato; status = $_.status; erro = $_.erro; acoes = @($_.acoes)
            titulo = $(if ($_.estado.legenda) { ($_.estado.legenda.texto -split "`n")[0] }); chamada = $(if ($_.estado.decisao) { "$($_.estado.decisao.frase) / $($_.estado.decisao.destaque)" })
            capa = $(if ($_.estado.capa) { $_.estado.capa.arquivo } elseif ($_.capa) { $_.capa.arquivo }); previas = $(if ($_.estado.capa) { $_.estado.capa.previas }); gravado = $_.resultado
            correcoes = $_.estado.correcoes; reprovacao_final = $_.estado.reprovacao_final; tempos = $_.estado.tempos; recusados = @($_.estado.recusados | Where-Object { $_ } | ForEach-Object { [ordered]@{ src = $_.src; motivo = $_.motivo } })
            decisao = $(if ($_.estado.decisao) { [ordered]@{ quadro = $_.estado.decisao.quadro; foco = $_.estado.decisao.foco; reserva = $_.estado.decisao.reserva; nota = $_.estado.decisao.nota } }) } })
    chamadas = $chamadas.Count
    consumo = [ordered]@{ chamadas_api = (& $soma 'chamadas_api'); imagens = (& $soma 'imagens'); entrada = (& $soma 'entrada'); criacao_cache = (& $soma 'criacao_cache')
        leitura_cache = (& $soma 'leitura_cache'); saida = (& $soma 'saida'); raciocinio = (& $soma 'raciocinio'); custo_usd = [Math]::Round((& $soma 'custo_usd'), 4); segundos_modelo = (& $soma 'segundos') }
    detalhe = @($chamadas)
} | ConvertTo-Json -Depth 6
