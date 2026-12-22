<#
  Monta a raiz de homologação do fluxo econômico a partir de jobs de produção já analisados, sem tocar neles:
  copia os JSON da análise, o plano e a thumbnail de referência, e liga as pastas pesadas (frames, folhas, cam) e os
  áudios por junção/atalho só de leitura. Tudo o que o piloto grava fica na raiz de homologação.

  Uso: powershell -ExecutionPolicy Bypass -File scripts\homologacao-economia.ps1 -Jobs "2026-11-24 21-39-04 - 1837592d", ...
       [-Destino E:\BAST-HOMOLOGACAO] [-Origem "G:\BAST PRODUCAO"]
#>
param(
    [Parameter(Mandatory)][string[]]$Jobs,
    [string]$Destino = 'E:\BAST-HOMOLOGACAO',
    [string]$Origem = ''
)
$ErrorActionPreference = 'Stop'
if (-not $Origem) {
    $settings = Join-Path $PSScriptRoot '..\src\Bast.Service\appsettings.Local.json'
    $Origem = (Get-Content $settings -Raw | ConvertFrom-Json).Bast.ProductionWorkFolder
}
foreach ($job in $Jobs) {
    $src = Join-Path $Origem $job
    if (-not (Test-Path -LiteralPath $src)) { throw "Job não encontrado: $src" }
    $dst = Join-Path $Destino "jobs\$job"
    $an = Join-Path $dst '1 - analise'
    $ref = Join-Path $dst 'referencia'
    New-Item -ItemType Directory -Force $an, $ref | Out-Null
    Get-ChildItem -LiteralPath (Join-Path $src '1 - analise') -File -Filter *.json | ForEach-Object {
        $target = if ($_.Name -eq 'plano_edicao.json') { Join-Path $ref 'plano_edicao.json' } else { Join-Path $an $_.Name }
        Copy-Item -LiteralPath $_.FullName $target -Force
    }
    foreach ($dir in 'frames', 'folhas', 'cam') {
        $link = Join-Path $an $dir
        if (-not (Test-Path -LiteralPath $link)) { cmd /c mklink /J "$link" "$(Join-Path $src "1 - analise\$dir")" | Out-Null }
    }
    $thumbs = Join-Path $src '4 - thumbnails'
    foreach ($f in 'thumbnail.png', 'thumbnail.json') {
        if (Test-Path -LiteralPath (Join-Path $thumbs $f)) { Copy-Item -LiteralPath (Join-Path $thumbs $f) (Join-Path $ref $f) -Force }
    }
    Copy-Item -LiteralPath (Join-Path $src 'job.json') (Join-Path $dst 'job.json') -Force -ErrorAction SilentlyContinue
    # Origem dos áudios (lidos no lugar pela linha do tempo; nada é copiado nem alterado).
    @{ analise_original = (Join-Path $src '1 - analise') } | ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $dst 'origem.json')
    Write-Host "homologação: $dst"
}
