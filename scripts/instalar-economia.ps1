<#
  Instala as ferramentas do fluxo econômico (menos tokens do Claude na edição e nas capas):
    sharp     composição das capas (Node, tools\capas, com package-lock e npm ci)
    rembg     recorte de personagem/rosto (Python 3.12 isolado, modelo IS-Net local)
    openclip  busca de cenas por texto nos quadros da gravação (mesmo ambiente do rembg)
    comfyui   ilustrações originais sob demanda (distribuição portátil oficial, loopback)
    ccusage   relatório de tokens dos logs do Claude Code (tools\dev, versão exata)

  Tudo fica dentro da pasta principal (SYSTEM\tools), para o serviço (conta do sistema) enxergar sem depender do
  perfil de usuário. O ambiente da produção (Python 3.14, transcrição, torch com CUDA) não é tocado.

  Uso:
    powershell -ExecutionPolicy Bypass -File scripts\instalar-economia.ps1                 # instala o que falta
    powershell -ExecutionPolicy Bypass -File scripts\instalar-economia.ps1 -Somente sharp,ccusage
    powershell -ExecutionPolicy Bypass -File scripts\instalar-economia.ps1 -Verificar      # só verifica, offline
  Pode rodar de novo: reaproveita o que já está instalado e válido.
#>
param(
    [string]$Root = '',
    [string[]]$Somente = @(),
    [switch]$Verificar,
    [switch]$SemModeloComfy
)
$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..')
. (Join-Path $repo 'tools\thumbnail-canva\ferramentas.ps1')
$Root = Resolve-Root $Root

# Versões fixadas (as que passaram nos testes de homologação em 08/12/2026).
$PythonVersion = '3.12.10'
$ComfyTag = 'v0.47.0'
$ComfyAsset = 'ComfyUI_windows_portable_nvidia.7z'
$ComfyModel = @{
    Name = 'sd_xl_base_1.0.safetensors'
    Url = 'https://huggingface.co/stabilityai/stable-diffusion-xl-base-1.0/resolve/main/sd_xl_base_1.0.safetensors'
    License = 'CreativeML Open RAIL++-M (https://huggingface.co/stabilityai/stable-diffusion-xl-base-1.0/blob/main/LICENSE.md)'
}
$RembgModels = @(
    # Pessoas e personagens (padrão do recorte): manteve cabelo, fone e ombros no teste de homologação.
    @{ Name = 'birefnet-portrait'; File = 'modelsirefnet-portraitirefnet-portrait.onnx'
       Url = 'https://github.com/danielgatis/rembg/releases/download/v0.0.0/BiRefNet-portrait-epoch_150.onnx'; License = 'MIT (BiRefNet)' },
    # Objetos/cenas; também o caminho que o treat.py do motion-ia espera (models/isnet/isnet-general-use.onnx).
    @{ Name = 'isnet-general-use'; File = 'isnet-general-use.onnx'
       Url = 'https://github.com/danielgatis/rembg/releases/download/v0.0.0/isnet-general-use.onnx'; License = 'Apache-2.0 (IS-Net, DIS)' }
)
$ClipModel = @{ Arch = 'ViT-B-32'; Pretrained = 'laion2b_s34b_b79k' }

$tools = Join-Path $Root 'SYSTEM\tools'
$models = Join-Path $tools 'modelos'
$downloads = Join-Path $Root 'SYSTEM\cache\downloads'
$pyHome = Join-Path $tools 'python312'
$venv = Join-Path $tools 'python-economia'
$py = Join-Path $venv 'Scripts\python.exe'
$comfyRoot = Join-Path $tools 'comfyui'
$lock = Join-Path $repo 'tools\producao\requirements-economia.lock.txt'
New-Item -ItemType Directory -Force $tools, $models, $downloads | Out-Null

$all = 'sharp', 'rembg', 'openclip', 'comfyui', 'ccusage'
$want = if ($Somente.Count) { $Somente | ForEach-Object { $_.Split(',') } | ForEach-Object { $_.Trim().ToLower() } } else { $all }
foreach ($w in $want) { if ($w -notin $all) { throw "Componente desconhecido: $w (use $($all -join ', '))." } }

function Get-File([string]$Url, [string]$Target) {
    if (Test-Path -LiteralPath $Target) { return }
    Write-Host "Baixando $Url"
    $part = "$Target.part"
    # Arquivos grandes (o SDXL tem 6,9 GB): download parado por 60 s cai e retoma de onde parou (-C -).
    $ErrorActionPreference = 'Continue'
    for ($try = 1; $try -le 8; $try++) {
        $resume = if (Test-Path -LiteralPath $part) { @('-C', '-') } else { @() }
        & curl.exe -sS -L --fail @resume --speed-limit 20480 --speed-time 60 -o $part $Url
        if ($LASTEXITCODE -eq 0) { break }
        if ($LASTEXITCODE -in 33, 36) { Remove-Item -LiteralPath $part -Force }  # servidor sem retomada: recomeça
        Write-Host "  tentativa $try falhou (curl $LASTEXITCODE); retomando..."
        Start-Sleep -Seconds 5
    }
    if ($LASTEXITCODE -ne 0) { throw "Falha ao baixar $Url" }
    # Hugging Face publica o SHA-256 do arquivo LFS no cabeçalho X-Linked-Etag: confere antes de aceitar.
    if ($Url -like 'https://huggingface.co/*') {
        $etag = (& curl.exe -sSI $Url | Select-String -Pattern '^x-linked-etag:\s*"?([0-9a-f]{64})' | Select-Object -First 1)
        if ($etag) {
            $want = $etag.Matches[0].Groups[1].Value
            $got = (Get-FileHash -Algorithm SHA256 -LiteralPath $part).Hash.ToLowerInvariant()
            if ($got -ne $want) { Remove-Item -LiteralPath $part -Force; throw "SHA-256 diferente em $Url (esperado $want, veio $got)." }
            Write-Host "  sha256 ok: $got"
        }
    }
    Move-Item -LiteralPath $part $Target -Force
}

function Invoke-Checked([string]$What, [scriptblock]$Block) {
    # No PowerShell 5.1, texto no stderr de um programa vira erro com 'Stop': aqui só o código de saída conta.
    $ErrorActionPreference = 'Continue'
    & $Block
    if ($LASTEXITCODE -ne 0) { throw "$What falhou (código $LASTEXITCODE)." }
}

function Install-Python {
    if (-not (Test-Path (Join-Path $pyHome 'python.exe'))) {
        # Pacote NuGet oficial do python.org: Python completo, sem instalador e sem mexer no PATH/registro.
        # (.zip no nome: o Expand-Archive só abre arquivos com essa extensão; o .nupkg é um zip.)
        $pkg = Join-Path $downloads "python.$PythonVersion.nupkg.zip"
        Get-File "https://api.nuget.org/v3-flatcontainer/python/$PythonVersion/python.$PythonVersion.nupkg" $pkg
        $tmp = Join-Path $downloads "python-$PythonVersion"
        if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
        Expand-Archive -LiteralPath $pkg -DestinationPath $tmp
        Move-Item (Join-Path $tmp 'tools') $pyHome
        Remove-Item $tmp -Recurse -Force
    }
    if (-not (Test-Path $py)) {
        Write-Host "Criando o ambiente isolado em $venv"
        Invoke-Checked 'venv' { & (Join-Path $pyHome 'python.exe') -m venv $venv }
    }
    $ok = & { $ErrorActionPreference = 'Continue'; & $py -c "import rembg, open_clip; print('ok')" 2>$null }
    if ($ok -ne 'ok') {
        Invoke-Checked 'pip' { & $py -m pip install --quiet --upgrade pip }
        if (Test-Path $lock) {
            # Reinstalação repetível: exatamente as versões que passaram nos testes (torch CPU+CUDA do índice do PyTorch).
            Invoke-Checked 'pip (lock)' { & $py -m pip install --quiet -r $lock --extra-index-url https://download.pytorch.org/whl/cu128 }
        }
        else {
            Invoke-Checked 'torch' { & $py -m pip install --quiet torch torchvision --index-url https://download.pytorch.org/whl/cu128 }
            Invoke-Checked 'rembg/open_clip' { & $py -m pip install --quiet 'rembg[cpu,cli]' open_clip_torch }
            & $py -m pip freeze | Set-Content -Encoding utf8 $lock
            Write-Host "Versões fixadas em $lock"
        }
    }
}

function Install-Rembg {
    Install-Python
    $dir = Join-Path $models 'rembg'
    foreach ($m in $RembgModels) {
        $target = Join-Path $dir $m.File
        New-Item -ItemType Directory -Force (Split-Path $target -Parent) | Out-Null
        Get-File $m.Url $target
    }
    $RembgModels | ForEach-Object { [ordered]@{ modelo = $_.Name; arquivo = $_.File; licenca = $_.License; origem = $_.Url } } |
        ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $dir 'modelos.json')
}

function Install-OpenClip {
    Install-Python
    $env:HF_HOME = $models
    Invoke-Checked 'pesos do OpenCLIP' {
        & $py -I -c "import open_clip; open_clip.create_model_and_transforms('$($ClipModel.Arch)', pretrained='$($ClipModel.Pretrained)'); print('openclip ok: $($ClipModel.Arch) $($ClipModel.Pretrained)')"
    }
}

function Install-Node([string]$Folder) {
    $dir = Join-Path $repo $Folder
    if (Test-Path (Join-Path $dir 'package-lock.json')) { Invoke-Checked "npm ci ($Folder)" { npm ci --prefix $dir --no-audit --no-fund --silent } }
    else { Invoke-Checked "npm install ($Folder)" { npm install --prefix $dir --no-audit --no-fund --silent } }
}

function Install-Comfy {
    $exe = Join-Path $comfyRoot 'ComfyUI_windows_portable\python_embeded\python.exe'
    if (-not (Test-Path $exe)) {
        $archive = Join-Path $downloads "$ComfyTag-$ComfyAsset"
        Get-File "https://github.com/Comfy-Org/ComfyUI/releases/download/$ComfyTag/$ComfyAsset" $archive
        New-Item -ItemType Directory -Force $comfyRoot | Out-Null
        # O tar do Windows 11 (libarchive) abre .7z: não precisa do 7-Zip.
        Invoke-Checked 'extrair ComfyUI' { tar.exe -xf $archive -C $comfyRoot }
    }
    if (-not $SemModeloComfy) {
        $ckpt = Join-Path $comfyRoot "ComfyUI_windows_portable\ComfyUI\models\checkpoints\$($ComfyModel.Name)"
        Get-File $ComfyModel.Url $ckpt
        @{ modelo = $ComfyModel.Name; licenca = $ComfyModel.License; origem = $ComfyModel.Url; comfyui = $ComfyTag } |
            ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $comfyRoot 'modelo.json')
    }
}

if (-not $Verificar) {
    foreach ($w in $want) {
        Write-Host "== $w"
        switch ($w) {
            'sharp' { Install-Node 'tools\capas' }
            'rembg' { Install-Rembg }
            'openclip' { Install-OpenClip }
            'comfyui' { Install-Comfy }
            'ccusage' { Install-Node 'tools\dev' }
        }
    }
}

# Verificação offline: nenhuma rede, só os arquivos e pesos locais.
& (Join-Path $PSScriptRoot 'verificar-economia.ps1') -Root $Root -Somente $want

