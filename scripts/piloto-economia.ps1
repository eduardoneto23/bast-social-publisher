<#
  Piloto do fluxo econômico em HOMOLOGAÇÃO: roda uma sessão real do Claude Code (claude -p) por vídeo e etapa, sobre
  as cópias de E:\BAST-HOMOLOGACAO\jobs, sem a API do BAST e sem tocar em filas, banco ou pastas reais. Mede a sessão
  com tools\dev\medir_sessao.py (mesma conta da linha de base) e compara o resultado com a referência aprovada.
  O piloto termina na revisão: nada é renderizado, enviado ou publicado.

  Uso:
    piloto-economia.ps1 -Etapa selecao    -Jobs f1e0f21a,1837592d
    piloto-economia.ps1 -Etapa thumbnails -Jobs f1e0f21a
  Resultados: E:\BAST-HOMOLOGACAO\piloto\<etapa>-<job>\ (prompt.md, resposta.json, medida.json, comparacao.json, arquivos)
#>
param(
    [Parameter(Mandatory)][ValidateSet('selecao', 'thumbnails')][string]$Etapa,
    [Parameter(Mandatory)][string[]]$Jobs,
    [string]$Homologacao = 'E:\BAST-HOMOLOGACAO',
    [string]$Modelo = 'claude-opus-5-5',
    [string]$Python = 'E:\BAST SOCIAL PUBLISHER\SYSTEM\tools\python-producao\Scripts\python.exe'
)
$ErrorActionPreference = 'Stop'
$Jobs = @($Jobs | ForEach-Object { $_ -split ',' } | Where-Object { $_ })  # -File passa "a,b" como um texto só
$repo = Split-Path $PSScriptRoot -Parent
$tools = Join-Path $repo 'tools'
$eco = Get-Content (Join-Path $tools 'producao\tarefa-producao-economica.md') -Raw -Encoding UTF8

function Get-Section([string]$Text, [string]$From, [string]$To) {
    $i = $Text.IndexOf($From); $j = if ($To) { $Text.IndexOf($To, $i + 1) } else { $Text.Length }
    if ($i -lt 0 -or $j -lt 0) { throw "Seção '$From' não encontrada no prompt econômico." }
    $Text.Substring($i, $j - $i)
}

foreach ($id in $Jobs) {
    $job = Get-ChildItem (Join-Path $Homologacao 'jobs') -Directory | Where-Object Name -like "*$id*" | Select-Object -First 1
    if (-not $job) { throw "Job $id não encontrado em $Homologacao\jobs." }
    $meta = Get-Content (Join-Path $job.FullName 'job.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $analysis = Join-Path $job.FullName '1 - analise'
    $out = Join-Path $Homologacao "piloto\$Etapa-$id"
    New-Item -ItemType Directory -Force $out | Out-Null
    $source = $meta.original.SourcePath

    $ctx = @"
Você está num PILOTO EM HOMOLOGAÇÃO do fluxo econômico (cópia dos dados, sem a API do BAST). Ignore as instruções de API (GET /claude, claim, POST .../complete): o item já está reservado para você. Não publique, não envie e não altere nada fora das pastas abaixo.
Item: jobId $($meta.Id), step "$Etapa", duração $([math]::Round($meta.media.DurationSeconds)) s.
- analysisFolder: $analysis
- pacoteFolder: $analysis\pacote
- toolsFolder: $tools
- Python: $Python
- SourcePath (vídeo original, só leitura): $source

"@
    if ($Etapa -eq 'selecao') {
        foreach ($f in 'decisoes_edicao.json', 'plano_edicao.json') { Remove-Item (Join-Path $analysis $f) -ErrorAction SilentlyContinue }
        $prompt = $ctx + "`"Entregar`" no piloto = rodar ``& `"$Python`" `"$tools\producao\pacote_edicao.py`" completar `"$analysis`"``: se imprimir ``erros``, corrija só esses campos em decisoes_edicao.json e rode de novo (até 3 vezes). Com ``ok``, termine com a resposta final.`n`n" +
            (Get-Section $eco '## 2.' '## 5.') + (Get-Section $eco '## Regras' $null)
    }
    else {
        $thumbs = Join-Path $out 'thumbnails'
        New-Item -ItemType Directory -Force $thumbs | Out-Null
        $prompt = $ctx + "- planFile: $job\referencia\plano_edicao.json (o plano aprovado, só leitura)`n- thumbnailsFolder: $thumbs`nO perfil é BAST_THUMBNAIL_V1; ``economia.capas`` = verdadeiro. `"Entregar`" no piloto = gravar thumbnail.png, as alternativas e thumbnail.json em thumbnailsFolder e terminar com a resposta final.`n`n" +
            (Get-Section $eco '## 5.' '## 6.') + (Get-Section $eco '## Regras' $null)
    }
    $prompt = $prompt.Replace("$job\referencia", "$($job.FullName)\referencia")
    Set-Content -Path (Join-Path $out 'prompt.md') -Value $prompt -Encoding UTF8

    Write-Host "== $Etapa $id"
    $inicio = Get-Date
    Push-Location $job.FullName
    try {
        $ErrorActionPreference = 'Continue'
        $raw = $prompt | & claude -p --model $Modelo --output-format json --permission-mode acceptEdits `
            --allowedTools 'Read' 'Write' 'Edit' 'Glob' 'Grep' 'Bash' 'PowerShell' `
            --add-dir $job.FullName --add-dir $tools --add-dir $out 2>&1 | Out-String
        $ErrorActionPreference = 'Stop'
    }
    finally { Pop-Location }
    Set-Content -Path (Join-Path $out 'resposta.json') -Value $raw -Encoding UTF8
    $res = $raw | ConvertFrom-Json
    $medida = & python (Join-Path $tools 'dev\medir_sessao.py') $res.session_id | ConvertFrom-Json
    $medida | Add-Member segundos_parede ([int]((Get-Date) - $inicio).TotalSeconds)
    $medida | Add-Member custo_usd $res.total_cost_usd
    $medida | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $out 'medida.json') -Encoding UTF8

    if ($Etapa -eq 'selecao' -and (Test-Path (Join-Path $analysis 'plano_edicao.json'))) {
        Copy-Item (Join-Path $analysis 'plano_edicao.json'), (Join-Path $analysis 'decisoes_edicao.json') $out -Force
        & $Python (Join-Path $tools 'producao\comparar_planos.py') (Join-Path $job.FullName 'referencia\plano_edicao.json') (Join-Path $out 'plano_edicao.json') |
            Set-Content (Join-Path $out 'comparacao.json') -Encoding UTF8
    }
    Write-Host ("   chamadas {0}, imagens {1}, saída {2}, cache lido {3}, cache criado {4}, {5} s" -f $medida.chamadas, $medida.imagens,
        $medida.output_tokens, $medida.cache_read_input_tokens, $medida.cache_creation_input_tokens, $medida.segundos)
}
