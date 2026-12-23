$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$srcDir = Join-Path $PSScriptRoot "src"
$distDir = Join-Path $root "dist"
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

$outExe = Join-Path $distDir "WiFiMic.exe"
$sources = Get-ChildItem $srcDir -Filter "*.cs" | ForEach-Object { $_.FullName }

Write-Host "Compiling WiFiMic.exe..."
& $csc /nologo /target:winexe /optimize+ /platform:anycpu `
    /out:$outExe `
    /reference:System.dll `
    /reference:System.Core.dll `
    /reference:System.Drawing.dll `
    /reference:System.Windows.Forms.dll `
    /reference:System.IO.Compression.FileSystem.dll `
    $sources

if ($LASTEXITCODE -ne 0) {
    throw "Windows build failed with exit code $LASTEXITCODE"
}

$sizeKb = [math]::Round((Get-Item $outExe).Length / 1KB, 1)
Write-Host "Built $outExe ($sizeKb KB)"
