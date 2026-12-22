<#
  Verificação offline do fluxo econômico: confere que cada ferramenta abre e funciona só com os arquivos locais
  (HF_HUB_OFFLINE, pesos em SYSTEM\tools\modelos). Não baixa nada e não toca nas filas.

  Uso: powershell -ExecutionPolicy Bypass -File scripts\verificar-economia.ps1 [-Somente sharp,rembg,openclip,comfyui,ccusage]
       [-Quadro <imagem.jpg>]   imagem real para os testes de recorte e composição (padrão: um quadro de homologação)
       [-ComfyGerar]           também sobe o ComfyUI em loopback e gera uma imagem de teste (leva alguns minutos)
  Saída: uma linha por componente (OK/FALHA) e o JSON em SYSTEM\cache\economia\verificacao.json.
#>
param(
    [string]$Root = '',
    [string[]]$Somente = @(),
    [string]$Quadro = '',
    [switch]$ComfyGerar
)
$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..')
. (Join-Path $repo 'tools\thumbnail-canva\ferramentas.ps1')
$Root = Resolve-Root $Root
$tools = Join-Path $Root 'SYSTEM\tools'
$py = Join-Path $tools 'python-economia\Scripts\python.exe'
$out = Join-Path $Root 'SYSTEM\cache\economia'
New-Item -ItemType Directory -Force $out | Out-Null

$all = 'sharp', 'rembg', 'openclip', 'comfyui', 'ccusage'
$want = if ($Somente.Count) { $Somente | ForEach-Object { $_.Split(',') } | ForEach-Object { $_.Trim().ToLower() } } else { $all }

# Offline de verdade: nenhuma biblioteca pode ir à rede.
$env:HF_HOME = Join-Path $tools 'modelos'
$env:HF_HUB_OFFLINE = '1'
$env:TRANSFORMERS_OFFLINE = '1'
$env:U2NET_HOME = Join-Path $tools 'modelos\rembg'

if (-not $Quadro) {
    $Quadro = Get-ChildItem (Join-Path $out 'amostras') -Filter *.jpg -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $Quadro -or -not (Test-Path $Quadro)) {
    # Sem amostra: tira um quadro de um vídeo já publicado (só leitura).
    $video = Get-ChildItem (Join-Path $Root '04 - ENVIADOS') -Recurse -Filter *.mp4 -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($video) {
        New-Item -ItemType Directory -Force (Join-Path $out 'amostras') | Out-Null
        $Quadro = Join-Path $out 'amostras\quadro.jpg'
        $ff = Resolve-Tool '' 'FfmpegPath' 'ffmpeg'
        & $ff -hide_banner -loglevel error -y -ss 30 -i $video.FullName -frames:v 1 -q:v 2 $Quadro
    }
}

$results = [ordered]@{}
function Test-Part([string]$Name, [scriptblock]$Block) {
    if ($Name -notin $want) { return }
    try {
        $r = & $Block
        $results[$Name] = [ordered]@{ ok = $true; detalhe = $r }
        Write-Host ("OK     {0,-9} {1}" -f $Name, $r)
    }
    catch {
        $results[$Name] = [ordered]@{ ok = $false; detalhe = $_.Exception.Message }
        Write-Host ("FALHA  {0,-9} {1}" -f $Name, $_.Exception.Message)
    }
}

function Invoke-Py([string[]]$Arguments) {
    $ErrorActionPreference = 'Continue'
    if (-not (Test-Path $py)) { throw "ambiente Python 3.12 ausente ($py): rode scripts\instalar-economia.ps1" }
    $o = & $py -I (Join-Path $repo 'tools\producao\economia_verificar.py') @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw (($o | Select-Object -Last 3) -join ' ') }
    return ($o | Select-Object -Last 1)
}

Test-Part 'sharp' {
    $ErrorActionPreference = 'Continue'
    $node = Join-Path $repo 'tools\capas\node_modules\sharp\package.json'
    if (-not (Test-Path $node)) { throw 'sharp ausente: rode instalar-economia.ps1 -Somente sharp' }
    $o = & node (Join-Path $repo 'tools\capas\verificar.mjs') $Quadro (Join-Path $out 'sharp-teste.png') 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($o -join ' ') }
    $o | Select-Object -Last 1
}
Test-Part 'rembg' { Invoke-Py @('rembg', $Quadro, (Join-Path $out 'rembg-teste.png')) }
Test-Part 'openclip' { Invoke-Py @('openclip') }
Test-Part 'comfyui' {
    $ErrorActionPreference = 'Continue'
    $exe = Join-Path $tools 'comfyui\ComfyUI_windows_portable\python_embeded\python.exe'
    if (-not (Test-Path $exe)) { throw "ComfyUI ausente ($exe)" }
    $ckpt = Get-ChildItem (Join-Path $tools 'comfyui\ComfyUI_windows_portable\ComfyUI\models\checkpoints') -Filter *.safetensors -ErrorAction SilentlyContinue
    if (-not $ckpt) { throw 'nenhum checkpoint em models\checkpoints' }
    if ($ComfyGerar) {
        $o = & $py -I (Join-Path $repo 'tools\producao\comfy.py') teste --saida (Join-Path $out 'comfy-teste.png') 2>&1
        if ($LASTEXITCODE -ne 0) { throw (($o | Select-Object -Last 3) -join ' ') }
        return ($o | Select-Object -Last 1)
    }
    "instalado ($($ckpt[0].Name), $([math]::Round($ckpt[0].Length / 1GB, 1)) GB); use -ComfyGerar para gerar uma imagem"
}
Test-Part 'ccusage' {
    $ErrorActionPreference = 'Continue'
    $exe = Join-Path $repo 'tools\dev\node_modules\.bin\ccusage.cmd'
    if (-not (Test-Path $exe)) { throw 'ccusage ausente: rode instalar-economia.ps1 -Somente ccusage' }
    $v = & $exe --version 2>&1 | Select-Object -Last 1
    $daily = & $exe daily --json --offline --since (Get-Date).AddDays(-1).ToString('yyyyMMdd') 2>$null | Out-String
    $n = try { ($daily | ConvertFrom-Json).daily.Count } catch { 'json inválido' }
    "versão $v; relatório diário JSON offline com $n dia(s)"
}

$results | ConvertTo-Json -Depth 5 | Set-Content -Encoding utf8 (Join-Path $out 'verificacao.json')
if ($results.Values | Where-Object { -not $_.ok }) { exit 1 }
