<#
  Capa montada localmente (fluxo econômico): o Claude escolhe UMA vez o quadro (ou a referência), o assunto, a frase,
  a palavra destacada e o lado do texto, num spec.json; o resto é local e determinístico:
    recorte.ps1 (quadro mais nítido, sem webcam/HUD, IA quando amplia)  ->  thumb_tratar.py (perfil BAST_THUMBNAIL_V1,
    só na produção)  ->  recortar.py (rembg, fundo do personagem removido, com cache)  ->  compor.mjs (Sharp: fundo +
    personagem + texto, prévias pequenas e folha numerada das variantes).
  O Canva continua como alternativa para um recorte ou layout recusado (tarefa-agendada.md, passos e-h).

  Uso:
    capa-local.ps1 -Spec <spec.json> -OutDir <pasta de trabalho>            monta e devolve o JSON (nada vai para a fila)
    capa-local.ps1 -Spec <spec.json> -OutDir <dir> -Folder <pasta do vídeo>  e grava thumbnail.png/jpg na pasta da fila
                                                                            (mesmas validações do salvar-thumb.ps1)
  spec.json:
  { "video": "<vídeo>" | "imagem": "<print/referência>", "formato": "horizontal" | "vertical",
    "fundo": { "segundo": 123.4, "crop": "w:h:x:y" },
    "acao": { "segundo": 125.6, "crop": "w:h:x:y" },   (painel direito da horizontal)
    "personagem": { "segundo": 120.0, "crop": "w:h:x:y", "altura": 660 }      (opcional; "imagem" no lugar de "segundo")
    "frase": "ROUBEI DA", "destaque": "POLÍCIA", "lado_texto": "esquerda", "posicao_texto": "baixo", "espelhar": false,
    vertical (quadro único, sem personagem extra): "fundo" com crop 9:16 ou mais largo até 1:1, "frase" com a chamada
    inteira (2 a 5 palavras) e "destaque" = a palavra dela que fica amarela; "posicao_texto": "topo"|"meio"|"baixo"|<y>,
    "escurecer": 0.45, "fundo_y": <y do quadro>, "proteger": [[x, y, w, h]] (rosto, mãos, objeto que o texto não cobre)
    "perfil_producao": false,
    "variantes": [ { "nome": "B", "frase": "...", "destaque": "...", "lado_texto": "direita" } ]   (opcional) }
  Recortes e tratamentos ficam em <OutDir>\trabalho com nome pela chave do pedido: trocar só a frase reaproveita tudo.
#>
param(
    [Parameter(Mandatory)][string]$Spec,
    [Parameter(Mandatory)][string]$OutDir,
    [string]$Folder,
    [string]$Ffmpeg
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ferramentas.ps1')
$Ffmpeg = Resolve-Tool $Ffmpeg 'FfmpegPath' 'ffmpeg'
$root = Resolve-ToolsRoot   # ferramentas sempre da produção; a fila (-Folder) segue Resolve-Root
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$pyProd = Join-Path $root 'SYSTEM\tools\python-producao\Scripts\python.exe'
$pyEco = Join-Path $root 'SYSTEM\tools\python-economia\Scripts\python.exe'
New-Item -ItemType Directory -Force $OutDir | Out-Null
$OutDir = (Resolve-Path -LiteralPath $OutDir).Path
$s = Get-Content -LiteralPath $Spec -Raw -Encoding UTF8 | ConvertFrom-Json
$vertical = $s.formato -eq 'vertical'
$work = Join-Path $OutDir 'trabalho'
New-Item -ItemType Directory -Force $work | Out-Null
$t0 = Get-Date

function Get-Key([object[]]$Parts) {
    $sha = [Security.Cryptography.SHA1]::Create()
    $bytes = [Text.Encoding]::UTF8.GetBytes(($Parts | ConvertTo-Json -Compress -Depth 5))
    return ([BitConverter]::ToString($sha.ComputeHash($bytes)) -replace '-', '').Substring(0, 12).ToLower()
}

function Invoke-Native([string]$What, [scriptblock]$Block) {
    $ErrorActionPreference = 'Continue'
    $out = & $Block 2>&1
    if ($LASTEXITCODE -ne 0) { throw "$What falhou: $(($out | Select-Object -Last 3) -join ' ')" }
    return $out
}

function Get-Cut($part, [switch]$Background, [string]$Painel) {
    $src = if ($part.imagem) { @{ Image = $part.imagem } } elseif ($s.imagem -and $null -eq $part.segundo) { @{ Image = $s.imagem } } else { @{ Video = $s.video; Second = [double]$part.segundo } }
    $pathFonte = if ($src.Image) { $src.Image } else { $src.Video }
    $fonte = Get-Item -LiteralPath $pathFonte -ErrorAction Stop
    $key = Get-Key @($Painel, $fonte.Length, $fonte.LastWriteTimeUtc.Ticks, $src.Video, $src.Image, $src.Second, $part.crop, $part.altura, [bool]$Background, $vertical, $part.clarear, $part.janela)
    $out = Join-Path $work "$(if ($Background) { 'fundo' } else { 'personagem' })-$key.png"
    $info = $null
    if (-not (Test-Path -LiteralPath $out)) {
        $args = @{ Crop = $part.crop; Out = $out; Ffmpeg = $Ffmpeg } + $src
        if ($part.clarear) { $args.Gamma = [double]$part.clarear }   # gamma para cena escura (capas V2)
        if ($null -ne $part.janela) { $args.Window = [double]$part.janela }   # 0 = instante validado fixo (capas V2)
        if ($Painel) { $args.Painel = $Painel }
        elseif ($Background) { $args.Fundo = $true; if ($vertical) { $args.Vertical = $true } }
        elseif ($part.altura) { $args.TargetHeight = [int]$part.altura }
        $info = & (Join-Path $PSScriptRoot 'recorte.ps1') @args | ConvertFrom-Json
        if ($info.aviso) { Write-Warning $info.aviso }
        if ($info) { [IO.File]::WriteAllText("$out.info.json", ($info | ConvertTo-Json -Compress), [Text.UTF8Encoding]::new($false)) }
    }
    $cache = $null -eq $info
    if ($cache -and (Test-Path -LiteralPath "$out.info.json")) { $info = [IO.File]::ReadAllText("$out.info.json") | ConvertFrom-Json }   # segundo usado também no reaproveitamento
    [pscustomobject]@{ arquivo = $out; chave = $key; info = $info; cache = $cache }
}

# 1. Recortes em resolução cheia (reaproveitados pela chave).
$bg = if ($vertical) { Get-Cut $s.fundo -Background } else { Get-Cut $s.fundo -Painel contexto }
$acao = if (-not $vertical -and $s.acao) { Get-Cut $s.acao -Painel acao }
$bgFinal = $bg.arquivo
if ($vertical -and $s.perfil_producao) {
    $treated = $bg.arquivo -replace '\.png$', '-tratado.png'
    if (-not (Test-Path -LiteralPath $treated)) { Invoke-Native 'thumb_tratar fundo' { & $pyProd (Join-Path $repo 'tools\producao\thumb_tratar.py') $Ffmpeg fundo $bg.arquivo $treated } | Out-Null }
    $bgFinal = $treated
}
$person = $null
if ($vertical -and $s.personagem) {
    $pc = Get-Cut $s.personagem
    $src = $pc.arquivo
    if ($s.perfil_producao) {
        $treated = $pc.arquivo -replace '\.png$', '-tratado.png'
        if (-not (Test-Path -LiteralPath $treated)) { Invoke-Native 'thumb_tratar rosto' { & $pyProd (Join-Path $repo 'tools\producao\thumb_tratar.py') $Ffmpeg rosto $pc.arquivo $treated } | Out-Null }
        $src = $treated
    }
    # 2. Fundo removido com rembg (cache pelo conteúdo: as variantes e proporções usam o mesmo recorte).
    $cut = $src -replace '\.png$', '-recorte.png'
    $r = Invoke-Native 'rembg' { & $pyEco -I (Join-Path $repo 'tools\producao\recortar.py') $src $cut } | Select-Object -Last 1 | ConvertFrom-Json
    $person = [pscustomobject]@{ arquivo = $cut; recorte = $r; corte = $pc }
}

# 3. Composição com Sharp: a principal e as variantes (só o texto/lado mudam; a imagem é a mesma).
$ext = if ($vertical) { '.jpg' } else { '.png' }
$jobs = @([pscustomobject]@{ nome = 'A'; frase = $s.frase; destaque = $s.destaque; lado_texto = $s.lado_texto; posicao_texto = $s.posicao_texto; espelhar = $s.espelhar })
foreach ($v in @($s.variantes)) { if ($v) { $jobs += $v } }
$results = @()
foreach ($j in $jobs) {
    $compose = [ordered]@{
        formato = if ($vertical) { 'vertical' } else { 'horizontal' }
        fundo = $bgFinal
        frase = $j.frase; destaque = $j.destaque
        lado_texto = if ($j.lado_texto) { $j.lado_texto } else { $s.lado_texto }
        posicao_texto = if ($null -ne $j.posicao_texto) { $j.posicao_texto } elseif ($null -ne $s.posicao_texto) { $s.posicao_texto } elseif ($s.perfil_producao -or $vertical) { 'topo' } else { 'baixo' }
        espelhar_personagem = [bool]$(if ($null -ne $j.espelhar) { $j.espelhar } else { $s.espelhar })
        saida = Join-Path $OutDir "capa $($j.nome)$ext"
    }
    if ($acao) { $compose.acao = $acao.arquivo }
    if ($vertical) {
        # Capa vertical de quadro único: onde o quadro fica, sombra só atrás do texto e áreas que o texto não cobre.
        foreach ($k in 'fundo_y', 'escurecer', 'proteger') {
            $v = if ($null -ne $j.$k) { $j.$k } else { $s.$k }
            if ($k -eq 'proteger' -and $v -and @($v)[0] -isnot [array]) { $v = @(, @($v)) }   # o PowerShell achata [[x,y,l,a]] com uma área só
            if ($null -ne $v) { $compose[$k] = $v }
        }
    }
    if ($person) { $compose.personagem = $person.arquivo; $compose.altura_personagem = [int]$(if ($s.personagem.altura) { $s.personagem.altura } elseif ($vertical) { 1100 } else { 660 }) }
    $specFile = Join-Path $work "compor-$($j.nome).json"
    $compose | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $specFile -Encoding UTF8
    $ErrorActionPreference = 'Continue'
    $o = & node (Join-Path $repo 'tools\capas\compor.mjs') capa $specFile 2>&1
    $code = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    if ($code -eq 1) { throw "compor.mjs falhou: $($o -join ' ')" }
    $results += ($o | Select-Object -Last 1 | ConvertFrom-Json) | Add-Member -PassThru NoteProperty nome $j.nome
}
$sheet = $null
if ($results.Count -gt 1) {
    $sheet = Join-Path $OutDir 'conceitos.jpg'
    $ErrorActionPreference = 'Continue'
    & node (Join-Path $repo 'tools\capas\compor.mjs') folha $sheet @($results | ForEach-Object { $_.arquivo }) | Out-Null
    $ErrorActionPreference = 'Stop'
}

# 4. Fila: grava na pasta do vídeo com as validações de sempre (formato, tamanho, 2 MB, sem sobrescrever).
$saved = $null
if ($Folder) {
    $main = $results[0]
    if ($main.problemas.Count) { throw "A capa tem problemas e não foi gravada: $($main.problemas -join '; ')" }
    $saved = & (Join-Path $PSScriptRoot 'salvar-thumb.ps1') -File $main.arquivo -Folder $Folder
}

[pscustomobject]@{
    capas = $results
    folha = $sheet
    fundo = $bg
    acao = $acao
    personagem = $person
    gravada = $saved
    segundos = [Math]::Round(((Get-Date) - $t0).TotalSeconds, 1)
} | ConvertTo-Json -Depth 6
