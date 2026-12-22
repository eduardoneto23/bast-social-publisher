# OCR local do Windows (Windows.Media.Ocr): palavras de cada imagem com a caixa (x, y, w, h), em JSON.
# uso: powershell -ExecutionPolicy Bypass -File ocr.ps1 -Idioma pt-BR img1.png [img2.png ...]
# saída: [{ "img": "...", "palavras": [{t, x, y, w, h}] }, ...]
param([string]$Idioma = "pt-BR", [Parameter(ValueFromRemainingArguments = $true)][string[]]$Imagens)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Storage.StorageFile, Windows.Storage, ContentType = WindowsRuntime]
$null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime]
$null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics, ContentType = WindowsRuntime]
$null = [Windows.Globalization.Language, Windows.Globalization, ContentType = WindowsRuntime]
$asTask = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq "AsTask" -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq "IAsyncOperation``1" })[0]
function Aguardar($op, [Type]$tipo) { $t = $asTask.MakeGenericMethod($tipo).Invoke($null, @($op)); $t.Wait(-1) | Out-Null; $t.Result }

$motor = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage((New-Object Windows.Globalization.Language($Idioma)))
if (-not $motor) { $motor = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages() }
$tudo = foreach ($img in $Imagens) {
    $arq = Aguardar ([Windows.Storage.StorageFile]::GetFileFromPathAsync((Resolve-Path $img).Path)) ([Windows.Storage.StorageFile])
    $fluxo = Aguardar ($arq.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
    $dec = Aguardar ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($fluxo)) ([Windows.Graphics.Imaging.BitmapDecoder])
    $bmp = Aguardar ($dec.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
    $res = Aguardar ($motor.RecognizeAsync($bmp)) ([Windows.Media.Ocr.OcrResult])
    $fluxo.Dispose()
    $pal = foreach ($linha in $res.Lines) { foreach ($p in $linha.Words) { $r = $p.BoundingRect
        [pscustomobject]@{ t = $p.Text; x = [math]::Round($r.X); y = [math]::Round($r.Y); w = [math]::Round($r.Width); h = [math]::Round($r.Height) } } }
    [pscustomobject]@{ img = $img; palavras = @($pal) }
}
ConvertTo-Json -InputObject @($tudo) -Depth 4 -Compress
