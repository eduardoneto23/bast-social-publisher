<#
  Despachante local da produção (fluxo econômico): confere se há trabalho ANTES de abrir uma sessão de modelo.
  As execuções vazias da tarefa agendada (ver "nada a fazer" a cada 15 min) custavam ~20 mil tokens de criação de cache
  cada uma; aqui elas não custam nada.

  O que faz:
    1. GET /api/production/claude. Parada de emergência, serviço fora do ar ou nenhum item: sai sem abrir sessão.
    2. Uma trava local (SYSTEM\cache\economia\despachante.lock) impede duas sessões ao mesmo tempo.
    3. Com -Executar, abre UMA sessão do Claude Code em modo não interativo (claude -p) com o prompt econômico.
       Cada item é reservado pela própria sessão (POST .../claim): outra execução que chegue no meio pula o item.
    Sem -Executar, só informa o que faria (ensaio).

  Uso:
    despachar-producao.ps1                       ensaio: lista o trabalho e o comando que rodaria
    despachar-producao.ps1 -Executar             abre a sessão só se houver trabalho
    despachar-producao.ps1 -Fila capas [-Executar]   o mesmo para as filas 00 - THUMB e 00 - THUMB VERTICAL
        -Max 3                 no máximo N vídeos na sessão (os das próximas datas sem nada agendado primeiro;
                               empate: a pasta mais antiga)
        -Pastas a,b            só essas pastas (nomes das pastas nas filas): o filtro vale também para a movimentação
        Com -Executar (sem -Teste): a trava cobre triagem, processamento e movimentação; antes e depois do processamento,
        as pastas completas seguem para 01 - ENVIAR ... uma a uma (mover-para-youtube.ps1 -Folder), depois de conferir
        no serviço (SHA-256) que o vídeo ainda não foi importado. SYSTEM\capas-excluidas.json (por vídeo) nunca é movido.
        -Root <raiz de teste>  filas lidas e gravadas nessa raiz (cópias); as ferramentas continuam as da produção
        -Teste                 não chama o movimentador e manda a sessão parar antes de mover (nada vai para 01 - ...)
        -Versao v2 (padrão)    tools\thumbnail-canva\v2\capas-v2.ps1: preparo local, 1 chamada de decisão sem ferramentas,
                               revisão com contexto limpo, reaproveitamento por SHA-256. -Versao v1 volta ao fluxo anterior
                               (uma sessão com ferramentas seguindo tarefa-agendada-economica.md).
    despachar-producao.ps1 -Executar -Prompt <arquivo.md> -Api http://127.0.0.1:5081   (homologação)

  Limitação: a tarefa agendada do app do Claude (Desktop) sempre abre a sessão e só então pergunta à API; ela não tem
  um "pré-teste" sem modelo. Para eliminar as execuções vazias, troque a tarefa agendada por este despachante (por
  exemplo, numa tarefa do Agendador do Windows a cada 15 min). Nenhuma tarefa do Windows é criada por este script.
#>
param(
    [switch]$Executar,
    [ValidateSet('producao', 'capas')][string]$Fila = 'producao',
    [string]$Api = 'http://127.0.0.1:5080',
    [string]$Prompt,
    [string]$Root,
    [string]$Modelo,
    [int]$MaxMinutos = 60,
    [int]$Max = 3,
    [string[]]$Pastas,
    [switch]$Teste,
    [ValidateSet('v1', 'v2')][string]$Versao = 'v2'
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
if (-not $Prompt) {
    $Prompt = if ($Fila -eq 'capas') { Join-Path $repo 'tools\thumbnail-canva\tarefa-agendada-economica.md' } else { Join-Path $repo 'tools\producao\tarefa-producao-economica.md' }
}
if (-not $Root) {
    $Root = 'E:\BAST SOCIAL PUBLISHER'
    $local = Join-Path $repo 'src\Bast.Service\appsettings.Local.json'
    if (Test-Path $local) {
        $cfg = Get-Content $local -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($cfg.Bast -and $cfg.Bast.RootFolder) { $Root = $cfg.Bast.RootFolder }
    }
}

function Out-Result($obj) { $obj | ConvertTo-Json -Depth 5 -Compress; }

if ($Fila -eq 'capas') {
    # Fila de thumbnails: tudo que não é editorial se resolve aqui, sem modelo (fila vazia, cópia em andamento, pasta
    # completa, THUMB-ERRO.txt). Só abre sessão se sobrar pasta sem legenda ou sem imagem.
    $dir = Join-Path $repo 'tools\thumbnail-canva'
    . (Join-Path $dir 'ferramentas.ps1')
    $env:BAST_RAIZ_FILAS = $Root     # todos os scripts (e a sessão) leem e gravam as filas nesta raiz
    $cache = Join-Path $Root 'SYSTEM\cache\economia'
    New-Item -ItemType Directory -Force $cache | Out-Null
    $lockName = 'despachante-capas.lock'
    $lock = Join-Path $cache $lockName
    $comTrava = $false
    if ($Executar) {
        # A trava cobre triagem, processamento e movimentação: duas execuções nunca mexem nas filas ao mesmo tempo.
        if (Test-Path $lock) {
            $age = (Get-Date) - (Get-Item $lock).LastWriteTime
            if ($age.TotalMinutes -lt $MaxMinutos) { Out-Result @{ sessao = $false; motivo = "outra execução em andamento há $([int]$age.TotalMinutes) min" }; exit 0 }
            Remove-Item $lock -Force -ErrorAction SilentlyContinue
        }
        try { $fs = [IO.File]::Open($lock, 'CreateNew', 'Write'); $b = [Text.Encoding]::ASCII.GetBytes("$PID $(Get-Date -Format o)"); $fs.Write($b, 0, $b.Length); $fs.Close(); $comTrava = $true }
        catch { Out-Result @{ sessao = $false; motivo = 'outra execução em andamento (trava ocupada)' }; exit 0 }
    }
    $fontes = @(Join-Path $Root '00 - THUMB'; Join-Path $Root '00 - THUMB VERTICAL')
    # Pastas que esta execução pode mover: com -Pastas, só essas (caminho exato nas duas filas); sem, as filas inteiras.
    function Get-Candidatas {
        foreach ($f in $fontes) {
            if (-not (Test-Path -LiteralPath $f)) { continue }
            foreach ($d in Get-ChildItem -LiteralPath $f -Directory) { if (-not $Pastas -or $Pastas -contains $d.Name) { $d.FullName } }
        }
    }
    # Encaminha para 01 - ENVIAR ... as pastas completas: confere antes se o vídeo já está no serviço (SHA-256) e usa o
    # mover-para-youtube.ps1 -Folder (completa, sem THUMB-ERRO.txt, fora da lista de excluídas). $recentes: gravadas agora.
    function Move-Concluidas([string[]]$caminhos, [string[]]$recentes) {
        $videoExt = '.mp4', '.mov', '.m4v', '.webm'
        $noServico = $null
        foreach ($p in $caminhos | Select-Object -Unique) {
            if (-not (Test-Path -LiteralPath $p)) { continue }
            $arqs = @(Get-ChildItem -LiteralPath $p -File)
            $video = @($arqs | Where-Object { $videoExt -contains $_.Extension.ToLower() })
            $txt = @($arqs | Where-Object { $_.Extension -ieq '.txt' -and $_.Name -notin 'THUMB-ERRO.txt', 'REIMPORTAR.txt' })
            $img = @($arqs | Where-Object { $_.BaseName -ieq 'thumbnail' })
            if ($video.Count -ne 1 -or $txt.Count -lt 1 -or $img.Count -lt 1 -or ($arqs | Where-Object Name -ieq 'THUMB-ERRO.txt')) { continue }
            $r = [ordered]@{ pasta = Split-Path $p -Leaf; fila = $(if ((Split-Path $p -Parent) -like '*VERTICAL') { 'vertical' } else { 'horizontal' }) }
            try {
                # Cópia recém-terminada (fora as gravadas agora) espera a próxima execução.
                $novo = ($arqs | Measure-Object LastWriteTimeUtc -Maximum).Maximum
                if ($recentes -notcontains $p -and ((Get-Date).ToUniversalTime() - $novo).TotalSeconds -lt 60) { continue }
                if (Test-Excluida (Get-Excluidas $Root) $video[0]) { continue }
                $sha = (Get-FileHash -LiteralPath $video[0].FullName -Algorithm SHA256).Hash
                if ($null -eq $noServico) {
                    # No PowerShell 5 o array da API chega como um objeto só no pipeline: guarda antes de percorrer.
                    try { $api = Invoke-RestMethod "$Api/api/videos" -TimeoutSec 30; $noServico = @(foreach ($v in $api) { "$($v.contentHash)".ToUpper() }) }
                    catch { $noServico = @() ; $r.aviso = 'serviço fora do ar: a duplicidade fica para a importação do serviço' }
                }
                $r.sha256 = $sha
                if ($noServico -contains $sha.ToUpper()) { $r.status = 'duplicado'; $r.erro = 'este vídeo já está no serviço; a pasta ficou na fila'; $r; continue }
                $saida = @(& (Join-Path $dir 'mover-para-youtube.ps1') -Root $Root -Folder $p)
                $linha = $saida | Where-Object { "$_" -like '* -> *' } | Select-Object -First 1
                if ($linha) { $r.status = 'movida'; $r.destino = ("$linha" -split ' -> ', 2)[1] } else { $r.status = 'nao_movida'; $r.erro = ($saida -join ' ') }
            }
            catch { $r.status = 'erro'; $r.erro = $_.Exception.Message }
            $r
        }
    }
    $movidas = @()
    if ($Executar -and -not $Teste) { $movidas += @(Move-Concluidas @(Get-Candidatas) @()) }
    $pend = @()
    foreach ($v in $false, $true) {
        $lista = @(& (Join-Path $dir 'pendentes.ps1') -Root $Root -Vertical:$v | ConvertFrom-Json) | Where-Object { $_ }
        foreach ($p in $lista) { $p | Add-Member fila $(if ($v) { 'vertical' } else { 'horizontal' }); $p | Add-Member criada (Get-Item -LiteralPath $p.pasta).CreationTime; $pend += $p }
    }
    if ($Pastas) { $pend = @($pend | Where-Object { $Pastas -contains $_.nome }) }
    if ($pend.Count -eq 0) {
        if ($comTrava) { Remove-Item $lock -Force -ErrorAction SilentlyContinue }
        $r = [ordered]@{ sessao = $false; motivo = 'nenhum vídeo aguardando thumbnail'; chamadas = 0; movidas = @($movidas) }
        if (-not $Executar) { $r.candidatas_mover = @(Get-Candidatas | ForEach-Object { Split-Path $_ -Leaf }); $r.excluidas = @(Get-Excluidas $Root | ForEach-Object nome) }
        if ($Executar) { Add-Content -Path (Join-Path $cache 'despachante.jsonl') -Value ([ordered]@{ quando = (Get-Date).ToString('o'); versao = $Versao; teste = [bool]$Teste; chamadas = 0; motivo = $r.motivo; movidas = @($movidas) } | ConvertTo-Json -Depth 5 -Compress) -Encoding UTF8 }
        Out-Result $r; exit 0
    }

    # Prioridade pela agenda: cada fila recebe as próximas datas sem nada agendado no seu horário (1 por dia).
    $tz = [TimeZoneInfo]::FindSystemTimeZoneById('E. South America Standard Time')
    $agora = [TimeZoneInfo]::ConvertTimeFromUtc((Get-Date).ToUniversalTime(), $tz)
    $ocupadas = @{ horizontal = @{}; vertical = @{} }
    $horario = @{ horizontal = '11:00'; vertical = '10:00' }
    $agendaOk = $true
    try {
        $cfg = Invoke-RestMethod "$Api/api/settings/schedule" -TimeoutSec 15
        if ($cfg.horizontalSlots) { $horario.horizontal = @($cfg.horizontalSlots)[0] }
        if ($cfg.verticalSlots) { $horario.vertical = @($cfg.verticalSlots)[0] }
        $videosApi = Invoke-RestMethod "$Api/api/queue" -TimeoutSec 30    # no PowerShell 5 o array vem como um objeto só
        foreach ($v in $videosApi) {
            $f = if ($v.width -gt $v.height) { 'horizontal' } else { 'vertical' }
            foreach ($pub in @($v.publications | Where-Object { $_.state -eq 'Scheduled' -and $_.scheduledAtUtc })) {
                $quando = [TimeZoneInfo]::ConvertTimeFromUtc(([datetime]$pub.scheduledAtUtc).ToUniversalTime(), $tz)
                if ($quando -ge $agora) { $ocupadas[$f][$quando.Date] = $true }
            }
        }
    }
    catch { $agendaOk = "sem agenda: $($_.Exception.Message)" }    # serviço fora do ar: segue só pela idade das pastas
    $lotes = foreach ($f in 'horizontal', 'vertical') {
        $dia = $agora.Date
        if ($agora.TimeOfDay -ge [timespan]$horario[$f]) { $dia = $dia.AddDays(1) }
        foreach ($p in @($pend | Where-Object fila -eq $f | Sort-Object criada)) {
            while ($ocupadas[$f].ContainsKey($dia)) { $dia = $dia.AddDays(1) }
            $p | Add-Member data $dia; $dia = $dia.AddDays(1); $p
        }
    }
    $escolhidos = @($lotes | Sort-Object data, criada | Select-Object -First $Max)
    $itens = $escolhidos | ForEach-Object { [ordered]@{ pasta = $_.nome; fila = $_.fila; data = $_.data.ToString('yyyy-MM-dd'); legenda = [bool]$_.legenda; temThumbnail = $_.temThumbnail } }
    $restantes = $pend.Count - $escolhidos.Count
    # Ritmo: com uma sessão por dia e $Max vídeos, a fila anda $Max por dia e a agenda consome 1 horizontal + 1 vertical.
    $aviso = $null
    $atraso = @($escolhidos | Where-Object { $_.data -lt $agora.Date.AddDays(1) })
    if ($Max -lt 2) { $aviso = "ritmo insuficiente: $Max vídeo(s) por dia para 2 horários diários" }
    elseif ($atraso.Count -gt 0) { $aviso = "a agenda já tem horário descoberto hoje ($($atraso.nome -join ', '))" }
    $lockName = 'despachante-capas.lock'

    # Contexto barato para a sessão: plano de edição (quando existe) achado pelo nome da pasta.
    $edicao = Join-Path (Resolve-ToolsRoot) '00 - GRAVACOES\EDICAO'
    $planos = if (Test-Path $edicao) { @(Get-ChildItem $edicao -Recurse -Filter '*.plano.json' -File -ErrorAction SilentlyContinue) } else { @() }
    $lote = foreach ($p in $escolhidos) {
        $chave = ($p.nome -replace '^GTA 6\s*-?\s*', '').ToLower()
        $plano = $planos | Where-Object { $_.Name.ToLower().Contains($chave) } | Select-Object -First 1
        "- [$($p.fila)] $($p.pasta)  (data da agenda: $($p.data.ToString('dd/MM'))$(if ($plano) { "; plano de edição: $($plano.FullName)" }))"
    }
}
else {
    try { $state = Invoke-RestMethod "$Api/api/production/claude" -TimeoutSec 15 }
    catch { Out-Result @{ sessao = $false; motivo = "serviço BAST fora do ar ($Api)" }; exit 0 }

    $work = @($state.work)
    if ($state.stopped) { Out-Result @{ sessao = $false; motivo = 'parada de emergência ligada' }; exit 0 }
    if ($work.Count -eq 0) { Out-Result @{ sessao = $false; motivo = 'nada a fazer' }; exit 0 }
    $itens = $work | ForEach-Object { [ordered]@{ job = $_.jobId; etapa = $_.step; versao = $_.inputVersion } }
    $lockName = 'despachante.lock'
}
$cache = Join-Path $Root 'SYSTEM\cache\economia'
New-Item -ItemType Directory -Force $cache | Out-Null
$lock = Join-Path $cache $lockName

$claudeArgs = @('-p', '--permission-mode', 'acceptEdits', '--output-format', 'json')
if ($Fila -eq 'capas' -and $Versao -eq 'v1') {
    # Sessão enxuta: sem servidores MCP (o Canva fica de fora; recorte local que falhar vira THUMB-ERRO.txt), só os
    # scripts da pasta de thumbnails e arquivos dentro da raiz das filas e da pasta temporária.
    $semMcp = Join-Path $env:TEMP 'bast-sem-mcp.json'    # o PowerShell 5 tira as aspas de um JSON passado direto
    [IO.File]::WriteAllText($semMcp, '{"mcpServers":{}}')
    $claudeArgs += @('--strict-mcp-config', '--mcp-config', $semMcp, '--add-dir', $dir, '--add-dir', $Root,
        '--allowedTools', 'Read', 'Write', 'Edit', 'Glob', 'Grep', 'Bash(powershell -ExecutionPolicy Bypass -File *)', 'PowerShell')
}
if ($Modelo) { $claudeArgs += @('--model', $Modelo) }
if (-not $Executar) {
    $r = [ordered]@{ sessao = $false; motivo = 'ensaio (use -Executar)'; trabalho = $itens }
    if ($Fila -eq 'capas') {
        $r.versao = $Versao; $r.restantes = $restantes; $r.agenda = $agendaOk; if ($aviso) { $r.aviso = $aviso }
        # O que a movimentação olharia (completas e incompletas ficam de fora no mover; excluídas também).
        $r.candidatas_mover = @(Get-Candidatas | ForEach-Object { Split-Path $_ -Leaf })
        $r.excluidas = @(Get-Excluidas $Root | ForEach-Object nome)
    }
    $r.comando = if ($Fila -eq 'capas' -and $Versao -eq 'v2') { "capas-v2.ps1 -Root $Root -Pastas <as $($itens.Count) acima>$(if ($Teste) { ' -Teste' })" } else { "claude $($claudeArgs -join ' ') < `"$Prompt`"" }
    Out-Result $r
    exit 0
}

# Trava: uma sessão por vez; trava mais velha que MaxMinutos é de uma sessão que caiu. Criação atômica (CreateNew):
# duas execuções que cheguem juntas nunca pegam a trava as duas.
# Na fila de capas a trava já foi pega antes da triagem.
if (-not $comTrava) {
    if (Test-Path $lock) {
        $age = (Get-Date) - (Get-Item $lock).LastWriteTime
        if ($age.TotalMinutes -lt $MaxMinutos) { Out-Result @{ sessao = $false; motivo = "outra sessão em andamento há $([int]$age.TotalMinutes) min"; trabalho = $itens }; exit 0 }
        Remove-Item $lock -Force -ErrorAction SilentlyContinue
    }
    try { $fs = [IO.File]::Open($lock, 'CreateNew', 'Write'); $b = [Text.Encoding]::ASCII.GetBytes("$PID $(Get-Date -Format o)"); $fs.Write($b, 0, $b.Length); $fs.Close() }
    catch { Out-Result @{ sessao = $false; motivo = 'outra sessão em andamento (trava ocupada)'; trabalho = $itens }; exit 0 }
}

try {
    $inicio = Get-Date
    if ($Fila -eq 'capas' -and $Versao -eq 'v2') {
        # V2: o script prepara tudo localmente e só chama o modelo para decidir e revisar (sem ferramentas).
        $opc = @{ Root = $Root; Pastas = @($escolhidos | ForEach-Object pasta); Teste = [bool]$Teste }
        if ($Modelo) { $opc.Modelo = $Modelo }
        $ErrorActionPreference = 'Continue'
        $saidaV2 = & (Join-Path $dir 'v2\capas-v2.ps1') @opc 2>&1 | ForEach-Object { "$_" }
        $ErrorActionPreference = 'Stop'
        $txtV2 = $saidaV2 -join "`n"
        $v2 = $null; $i = $txtV2.IndexOf('{'); if ($i -ge 0) { try { $v2 = $txtV2.Substring($i) | ConvertFrom-Json } catch { } }
        $registro = [ordered]@{ quando = $inicio.ToString('o'); versao = 'v2'; segundos = [int]((Get-Date) - $inicio).TotalSeconds; teste = [bool]$Teste
            trabalho = $itens; chamadas = $v2.chamadas; consumo = $v2.consumo; itens = $v2.itens; detalhe = $v2.detalhe; resposta = $(if (-not $v2) { $txtV2 }) }
        foreach ($p in $escolhidos) {
            $r = @($v2.itens) | Where-Object pasta -eq $p.nome | Select-Object -First 1
            $feito = [ordered]@{ quando = (Get-Date).ToString('o'); versao = 'v2'; pasta = $p.nome; fila = $p.fila; status = $r.status; erro = $r.erro
                legenda = [bool](Get-ChildItem -LiteralPath $p.pasta -Filter *.txt -ErrorAction SilentlyContinue | Where-Object Name -ne 'THUMB-ERRO.txt')
                capa = [bool](Get-ChildItem -LiteralPath $p.pasta -Filter 'thumbnail.*' -ErrorAction SilentlyContinue)
                erroArquivo = Test-Path -LiteralPath (Join-Path $p.pasta 'THUMB-ERRO.txt') }
            Add-Content -Path (Join-Path $cache 'capas-progresso.jsonl') -Value ($feito | ConvertTo-Json -Compress) -Encoding UTF8
        }
        # Mesmo ciclo: as concluídas agora (e qualquer outra completa das candidatas) seguem para 01 - ENVIAR ...
        if (-not $Teste) { $movidas += @(Move-Concluidas (@($escolhidos | ForEach-Object pasta) + @(Get-Candidatas)) @($escolhidos | ForEach-Object pasta)) }
        $registro.movidas = @($movidas); $registro.aviso = $aviso; $registro.restantes = $restantes
        $registro.segundos = [int]((Get-Date) - $inicio).TotalSeconds
        Add-Content -Path (Join-Path $cache 'despachante.jsonl') -Value ($registro | ConvertTo-Json -Depth 8 -Compress) -Encoding UTF8
        Out-Result ([ordered]@{ sessao = ($v2.chamadas -gt 0); versao = 'v2'; segundos = $registro.segundos; chamadas = $v2.chamadas; consumo = $v2.consumo; itens = $v2.itens; trabalho = $itens; movidas = @($movidas); restantes = $restantes; aviso = $aviso })
        exit 0
    }
    $texto = Get-Content $Prompt -Raw -Encoding UTF8
    $texto = $texto.Replace('<PASTA PRINCIPAL>', $Root).Replace('<PROJETO>', $repo)
    if ($Fila -eq 'capas') {
        $texto += "`n`n## Lote desta execução`nTrabalhe SÓ nestas pastas, nesta ordem (as demais ficam para a próxima execução; não as abra):`n$($lote -join "`n")`n"
        $texto += "Pasta temporária: $(Join-Path $cache 'capas')\<nome>. Não rode o passo 1 (o despachante já conferiu as filas).`n"
        if ($Teste) { $texto += "`n## TESTE`nIsto é um teste em cópias ($Root). Faça legenda e capa, grave-as na pasta da cópia e PARE: não rode mover-para-youtube.ps1 (pule o passo i). Na resposta final, informe também o caminho da prévia de cada capa.`n" }
        Set-Location $Root
    }
    $ErrorActionPreference = 'Continue'    # o claude escreve avisos no stderr; o resultado vem no JSON
    $saida = $texto | & claude @claudeArgs 2>&1 | Out-String
    $ErrorActionPreference = 'Stop'
    $code = $LASTEXITCODE
    $res = $null
    try { $res = $saida | ConvertFrom-Json } catch { }
    $registro = [ordered]@{
        quando = $inicio.ToString('o'); segundos = [int]((Get-Date) - $inicio).TotalSeconds; codigo = $code; trabalho = $itens
        sessao = $res.session_id; custo_usd = $res.total_cost_usd; uso = $res.usage; modelos = $res.modelUsage; turnos = $res.num_turns; resposta = $(if ($res) { $res.result } else { $saida })
    }
    if ($Fila -eq 'capas') {
        foreach ($p in $escolhidos) {
            $feito = [ordered]@{ quando = (Get-Date).ToString('o'); sessao = $res.session_id; pasta = $p.nome; fila = $p.fila
                legenda = [bool](Get-ChildItem -LiteralPath $p.pasta -Filter *.txt -ErrorAction SilentlyContinue)
                capa = [bool](Get-ChildItem -LiteralPath $p.pasta -Filter 'thumbnail.*' -ErrorAction SilentlyContinue)
                erro = Test-Path -LiteralPath (Join-Path $p.pasta 'THUMB-ERRO.txt'); movida = -not (Test-Path -LiteralPath $p.pasta) }
            Add-Content -Path (Join-Path $cache 'capas-progresso.jsonl') -Value ($feito | ConvertTo-Json -Compress) -Encoding UTF8
        }
    }
    Add-Content -Path (Join-Path $cache 'despachante.jsonl') -Value ($registro | ConvertTo-Json -Depth 6 -Compress) -Encoding UTF8
    Out-Result ([ordered]@{ sessao = $true; codigo = $code; resposta = $res.result; trabalho = $itens })
    exit $code
}
finally { Remove-Item $lock -Force -ErrorAction SilentlyContinue }
