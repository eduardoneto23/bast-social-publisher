# Atualiza o BAST SOCIAL PUBLISHER já instalado: para o serviço, publica a versão nova e inicia de novo.
# Executar em um PowerShell aberto como Administrador:
#   powershell -ExecutionPolicy Bypass -File scripts\atualizar-servico.ps1
#
# Uma etapa de produção que estiver rodando é interrompida e recomeça do zero quando o serviço volta;
# as etapas já concluídas são mantidas. Para instalar pela primeira vez, use install-service.ps1.
#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
$name = 'BastSocialPublisher'
$repo = Split-Path $PSScriptRoot -Parent
$target = Join-Path $repo 'publish'

if (-not (Get-Service $name -ErrorAction SilentlyContinue)) {
    throw "O serviço $name não está instalado: use scripts\install-service.ps1."
}

Stop-Service $name
(Get-Service $name).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))

dotnet publish (Join-Path $repo 'src\Bast.Service') -c Release -o $target --nologo
$ok = $LASTEXITCODE -eq 0

Start-Service $name
Get-Service $name | Format-List Name, Status
if (-not $ok) { throw 'Falha no dotnet publish: o serviço voltou com a versão anterior.' }
Write-Host 'Atualizado. Painel: http://127.0.0.1:5080'
