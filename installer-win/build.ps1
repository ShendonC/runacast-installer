#Requires -Version 5.1
param(
    [string]$OutExe = "",
    [switch]$Force
)

$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$rootDir = Split-Path -Parent $scriptDir
if (-not $OutExe) {
    $OutExe = Join-Path $rootDir "RunaCast-Instalador.exe"
}

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $csc -PathType Leaf)) {
    $csc = "C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe"
}
if (-not (Test-Path -LiteralPath $csc -PathType Leaf)) {
    throw "Compilador C# (.NET Framework 4.8 csc.exe) nao encontrado."
}

$icoPath = Join-Path $scriptDir "runacast.ico"
# Generate clean 64x64 fallback PNG-in-ICO RunaCast cat-ear .ico via System.Drawing if missing
if (-not (Test-Path -LiteralPath $icoPath -PathType Leaf)) {
    Add-Type -AssemblyName System.Drawing
    $bmp = New-Object System.Drawing.Bitmap 64, 64
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)
    $rect = New-Object System.Drawing.Rectangle 2, 2, 60, 60
    $gp = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 28
    $gp.AddArc($rect.X, $rect.Y, $d, $d, 180, 90)
    $gp.AddArc($rect.Right - $d, $rect.Y, $d, $d, 270, 90)
    $gp.AddArc($rect.Right - $d, $rect.Bottom - $d, $d, $d, 0, 90)
    $gp.AddArc($rect.X, $rect.Bottom - $d, $d, $d, 90, 90)
    $gp.CloseFigure()
    $br = New-Object System.Drawing.Drawing2D.LinearGradientBrush($rect, [System.Drawing.Color]::FromArgb(192, 132, 252), [System.Drawing.Color]::FromArgb(236, 72, 153), 45)
    $g.FillPath($br, $gp)
    $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, 3.6)
    $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pts = @(
        (New-Object System.Drawing.Point 16, 36),
        (New-Object System.Drawing.Point 16, 17),
        (New-Object System.Drawing.Point 26, 25),
        (New-Object System.Drawing.Point 38, 25),
        (New-Object System.Drawing.Point 48, 17),
        (New-Object System.Drawing.Point 48, 36)
    )
    $g.DrawLines($pen, $pts)
    $g.DrawArc($pen, 16, 19, 32, 29, 0, 180)
    $wb = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $g.FillEllipse($wb, 23, 33, 5, 5)
    $g.FillEllipse($wb, 36, 33, 5, 5)
    $msPng = New-Object System.IO.MemoryStream
    $bmp.Save($msPng, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngBytes = $msPng.ToArray()
    $fs = [System.IO.File]::Create($icoPath)
    $bw = New-Object System.IO.BinaryWriter($fs)
    $bw.Write([uint16]0)
    $bw.Write([uint16]1)
    $bw.Write([uint16]1)
    $bw.Write([byte]64)
    $bw.Write([byte]64)
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([uint16]1)
    $bw.Write([uint16]32)
    $bw.Write([uint32]$pngBytes.Length)
    $bw.Write([uint32]22)
    $bw.Write($pngBytes)
    $bw.Dispose(); $fs.Dispose(); $msPng.Dispose(); $wb.Dispose(); $pen.Dispose(); $br.Dispose(); $gp.Dispose(); $g.Dispose(); $bmp.Dispose()
}

$manifestPath = Join-Path $scriptDir "app.manifest"
$inputFiles = @(
    (Join-Path $scriptDir "Program.cs"),
    (Join-Path $scriptDir "AssemblyInfo.cs"),
    $manifestPath,
    $icoPath
)
$hashStampFile = Join-Path $scriptDir ".last_build_inputs.sha256"
$combinedInputHash = (($inputFiles | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | ForEach-Object {
    (Split-Path $_ -Leaf) + "=" + (Get-FileHash -Path $_ -Algorithm SHA256).Hash.ToLowerInvariant()
}) -join "`n")

if (-not $Force -and (Test-Path -LiteralPath $OutExe -PathType Leaf) -and (Test-Path -LiteralPath $hashStampFile -PathType Leaf)) {
    $prevStamp = [System.IO.File]::ReadAllText($hashStampFile, [System.Text.Encoding]::UTF8).Trim()
    if ($prevStamp -eq $combinedInputHash.Trim()) {
        $exeSha = (Get-FileHash -Path $OutExe -Algorithm SHA256).Hash.ToLowerInvariant()
        $szKb = [math]::Round((Get-Item -LiteralPath $OutExe).Length / 1KB, 1)
        Write-Host "Binario congelado (fontes inalteradas — preservando reputacao AV/SmartScreen): $OutExe ($szKb KB | SHA256 $($exeSha.Substring(0,16))...)" -ForegroundColor Cyan
        exit 0
    }
}

$tmpExe = "$OutExe.tmp.exe"
if (Test-Path -LiteralPath $tmpExe) { Remove-Item -LiteralPath $tmpExe -Force }

$argsList = @(
    "/nologo",
    "/codepage:65001",
    "/target:winexe",
    "/optimize+",
    "/platform:anycpu",
    "/win32icon:$icoPath",
    "/out:$tmpExe",
    "/r:System.dll",
    "/r:System.Core.dll",
    "/r:System.Drawing.dll",
    "/r:System.Windows.Forms.dll",
    "/r:System.IO.Compression.dll",
    "/r:System.IO.Compression.FileSystem.dll",
    "/r:System.Web.Extensions.dll",
    (Join-Path $scriptDir "Program.cs"),
    (Join-Path $scriptDir "AssemblyInfo.cs")
)
if (Test-Path -LiteralPath $manifestPath -PathType Leaf) {
    $argsList = @("/win32manifest:$manifestPath") + $argsList
}

& $csc @argsList
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $tmpExe -PathType Leaf)) {
    throw "Falha ao compilar RunaCast-Instalador.exe (exit $LASTEXITCODE)."
}

Move-Item -LiteralPath $tmpExe -Destination $OutExe -Force
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($hashStampFile, $combinedInputHash + "`n", $utf8NoBom)
$exeSha = (Get-FileHash -Path $OutExe -Algorithm SHA256).Hash.ToLowerInvariant()
$szKb = [math]::Round((Get-Item -LiteralPath $OutExe).Length / 1KB, 1)
Write-Host "Compilado com sucesso: $OutExe ($szKb KB | SHA256 $exeSha)" -ForegroundColor Green
