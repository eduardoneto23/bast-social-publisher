# Conecta o Runway (video por IA) ao servico local.
# Pede a chave da API do Runway (portal de desenvolvedor: dev.runwayml.com > API Keys). A chave vai direto para o
# servico local, que confere no Runway e guarda criptografada. Ela nunca aparece na tela nem em log.
# Uso: powershell -ExecutionPolicy Bypass -File scripts\connect-runway.ps1
param([string]$Url = 'http://127.0.0.1:5080')
$ErrorActionPreference = 'Stop'

function Read-Secret($prompt) {
    $secure = Read-Host $prompt -AsSecureString
    $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr) }
}

$status = Invoke-RestMethod "$Url/api/connect/runway/status?balance=true"
if ($status.connected) {
    Write-Host $status.message
    if ((Read-Host 'Trocar a chave? (s/N)') -ne 's') { exit 0 }
}

$body = @{ key = (Read-Secret 'Chave da API do Runway') } | ConvertTo-Json
$result = Invoke-RestMethod "$Url/api/connect/runway/key" -Method Put -ContentType 'application/json' -Body $body
$body = $null
Write-Host $result.message
if (-not $result.ok) { exit 1 }

$overview = Invoke-RestMethod "$Url/api/runway"
Write-Host ''
Write-Host "Pedidos: crie uma pasta dentro de $($overview.folder) com um pedido.txt (veja o LEIA-ME.txt de la)."
Write-Host "Tetos: $($overview.maxCreditsPerRequest) creditos por pedido e $($overview.dailyCredits) por dia (1 credito = US`$ 0,01)."
