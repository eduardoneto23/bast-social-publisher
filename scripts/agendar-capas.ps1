<#
  Rotina diária das capas pelo Agendador do Windows (fluxo econômico).
  A tarefa roda o despachante uma vez por dia às 9h (horário do computador = Brasília). O despachante resolve sem modelo
  tudo que não é editorial (fila vazia, cópia em andamento, pasta já concluída, THUMB-ERRO.txt) e só abre UMA sessão do
  Claude quando sobra vídeo sem legenda ou sem capa, com no máximo -Max vídeos (padrão 3), os das próximas datas
  descobertas da agenda primeiro. A trava do despachante impede duas execuções ao mesmo tempo, e cada vídeo fica salvo
  na própria pasta (legenda e capa), então uma execução interrompida continua de onde parou.

  Uso:
    agendar-capas.ps1                 mostra o que seria registrado (nada muda)
    agendar-capas.ps1 -Registrar      registra a tarefa "BAST - Capas (diário 9h)"
    agendar-capas.ps1 -Remover        apaga a tarefa
    agendar-capas.ps1 -RodarAgora     roda a tarefa registrada agora (o mesmo que "Executar" no Agendador)
  Rodar à mão sem a tarefa: despachar-producao.ps1 -Fila capas -Executar   (sem -Executar é só ensaio)
#>
param(
    [switch]$Registrar,
    [switch]$Remover,
    [switch]$RodarAgora,
    [string]$Hora = '09:00',
    [int]$Max = 3
)
$ErrorActionPreference = 'Stop'
$nome = 'BAST - Capas (diário 9h)'
$despachante = Join-Path $PSScriptRoot 'despachar-producao.ps1'
$argumentos = "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$despachante`" -Fila capas -Executar -Max $Max"

if ($Remover) { Unregister-ScheduledTask -TaskName $nome -Confirm:$false; "removida: $nome"; exit 0 }
if ($RodarAgora) { Start-ScheduledTask -TaskName $nome; "iniciada: $nome"; exit 0 }

$acao = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $argumentos -WorkingDirectory $PSScriptRoot
$gatilho = New-ScheduledTaskTrigger -Daily -At $Hora
# Uma instância por vez; computador desligado às 9h: roda assim que ligar; no máximo 2 h por execução.
$config = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Hours 2) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
# Conta do usuário, só com ele conectado: é ela que tem o disco E:, o PATH do claude e o login do Claude Code.
$conta = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Limited
if (-not $Registrar) {
    [ordered]@{ registraria = $nome; quando = "todo dia às $Hora (fuso do computador: $((Get-TimeZone).Id))"; comando = "powershell.exe $argumentos"; max = $Max
        conta = "$env:USERDOMAIN\$env:USERNAME"; existe = [bool](Get-ScheduledTask -TaskName $nome -ErrorAction SilentlyContinue) } | ConvertTo-Json
    exit 0
}
# Já registrada: atualiza a mesma tarefa (um único gatilho diário), nunca cria outra.
$existe = [bool](Get-ScheduledTask -TaskName $nome -ErrorAction SilentlyContinue)
Register-ScheduledTask -TaskName $nome -Action $acao -Trigger $gatilho -Settings $config -Principal $conta -Force -Description 'Despachante local das capas do BAST: só abre o Claude se houver vídeo sem legenda ou capa; encaminha as concluídas para 01 - ENVIAR.' | Out-Null
$info = Get-ScheduledTaskInfo -TaskName $nome
"$(if ($existe) { 'atualizada' } else { 'registrada' }): $nome (todo dia às $Hora, fuso $((Get-TimeZone).Id)); próxima execução: $($info.NextRunTime)"
