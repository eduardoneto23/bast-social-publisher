# Pasta principal do BAST (filas): parâmetro, senão a variável BAST_RAIZ_FILAS (raiz de teste do despachante), senão
# Bast:RootFolder do appsettings.Local.json do serviço.
function Resolve-Root([string]$Given) {
    if ($Given) { return $Given }
    if ($env:BAST_RAIZ_FILAS) { return $env:BAST_RAIZ_FILAS }
    return Resolve-ToolsRoot
}

# Pasta principal de produção, onde ficam as ferramentas (SYSTEM\tools): ignora a raiz de teste das filas.
function Resolve-ToolsRoot {
    $settings = Join-Path $PSScriptRoot '..\..\src\Bast.Service\appsettings.Local.json'
    if (Test-Path $settings) {
        $value = (Get-Content $settings -Raw | ConvertFrom-Json).Bast.RootFolder
        if ($value) { return $value }
    }
    throw "Pasta principal não encontrada. Informe -Root ou configure Bast:RootFolder no appsettings.Local.json."
}

# Verdadeiro quando algum arquivo da lista ainda está aberto por outro programa (cópia em andamento).
function Test-InUse($files) {
    foreach ($file in $files) {
        try { $stream = [IO.File]::Open($file.FullName, 'Open', 'Read', 'None'); $stream.Dispose() }
        catch { return $true }
    }
    return $false
}

# Ampliação com IA (Real-ESRGAN, roda na placa de vídeo): SYSTEM\tools\realesrgan da pasta principal.
# Nulo quando não está instalado; aí os recortes são ampliados do jeito comum.
function Resolve-Upscaler {
    try { $root = Resolve-ToolsRoot } catch { return $null }
    $exe = Join-Path $root 'SYSTEM\tools\realesrgan\realesrgan-ncnn-vulkan.exe'
    if (Test-Path -LiteralPath $exe) { return $exe }
    return $null
}

# Vídeos que o usuário tirou das capas automáticas (SYSTEM\capas-excluidas.json na raiz das filas), identificados pelo
# vídeo (tamanho e SHA-256), não pelo nome da pasta: nem a lista de pendentes nem o movimentador mexem neles.
function Get-Excluidas([string]$Root) {
    $f = Join-Path $Root 'SYSTEM\capas-excluidas.json'
    if (-not (Test-Path -LiteralPath $f)) { return @() }
    $lista = [IO.File]::ReadAllText($f, [Text.Encoding]::UTF8) | ConvertFrom-Json    # PowerShell 5: o array vem como um objeto só
    @(foreach ($x in $lista) { if ($x -and $x.sha256) { $x } })
}
function Test-Excluida($excluidas, $video) {
    if (-not $video) { return $false }
    foreach ($x in @($excluidas | Where-Object { [int64]$_.tamanho -eq $video.Length })) {
        if ((Get-FileHash -LiteralPath $video.FullName -Algorithm SHA256).Hash -ieq $x.sha256) { return $true }
    }
    return $false
}

# Imagem de referência que o usuário põe na pasta (referencia.png/.jpg): não é a thumbnail.
function Test-Reference($file) { return [IO.Path]::GetFileNameWithoutExtension($file.Name) -match '^refer[eê]ncia$' }

# Localiza ffmpeg/ffprobe: parâmetro, depois appsettings.Local.json do serviço, depois o PATH.
function Resolve-Tool([string]$Given, [string]$SettingName, [string]$Command) {
    if ($Given) { return $Given }
    $settings = Join-Path $PSScriptRoot '..\..\src\Bast.Service\appsettings.Local.json'
    if (Test-Path $settings) {
        $value = (Get-Content $settings -Raw | ConvertFrom-Json).Bast.$SettingName
        if ($value -and (Test-Path $value)) { return $value }
    }
    $found = Get-Command $Command -ErrorAction SilentlyContinue
    if ($found) { return $found.Source }
    throw "$Command não encontrado. Informe o caminho com -$Command."
}

# Filas: horizontal (00 - THUMB -> 01 - ENVIAR YOUTUBE, thumbnail PNG 1280x720) e vertical
# (00 - THUMB VERTICAL -> 01 - ENVIAR VERTICAL, capa JPG 1080x1920). As duas filas precisam de legenda e imagem.
function Get-Lane([switch]$Vertical) {
    if ($Vertical) {
        return [pscustomobject]@{ Name = 'vertical'; Source = '00 - THUMB VERTICAL'; Target = '01 - ENVIAR VERTICAL'; Width = 1080; Height = 1920; File = 'thumbnail.jpg'; Codec = 'mjpeg'; NeedsThumbnail = $true }
    }
    return [pscustomobject]@{ Name = 'horizontal'; Source = '00 - THUMB'; Target = '01 - ENVIAR YOUTUBE'; Width = 1280; Height = 720; File = 'thumbnail.png'; Codec = 'png'; NeedsThumbnail = $true }
}

# Fila de uma pasta de vídeo pela pasta em que ela está (00 - THUMB ou 00 - THUMB VERTICAL).
function Get-LaneOf([string]$Root, [string]$Folder) {
    $parent = (Split-Path $Folder -Parent).TrimEnd('\')
    foreach ($vertical in $false, $true) {
        $lane = Get-Lane -Vertical:$vertical
        if ($parent -ieq (Join-Path $Root $lane.Source).TrimEnd('\')) { return $lane }
    }
    throw "A pasta não está em 00 - THUMB nem em 00 - THUMB VERTICAL: $Folder"
}
