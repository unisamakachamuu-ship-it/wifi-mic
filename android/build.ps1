$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$distDir = Join-Path $root "dist"
$buildDir = Join-Path $PSScriptRoot "build"
New-Item -ItemType Directory -Force -Path $distDir | Out-Null
if (Test-Path $buildDir) { Remove-Item $buildDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path "$buildDir\gen", "$buildDir\obj", "$buildDir\dex" | Out-Null

$toolsBase = "$env:LOCALAPPDATA\WiFiMicBuildTools"
$jdkBin = "$toolsBase\jdk\bin"
$sdkRoot = "$toolsBase\android-sdk"
$bt = "$sdkRoot\build-tools\34.0.0"
$androidJar = "$sdkRoot\platforms\android-34\android.jar"

$javac = "$jdkBin\javac.exe"
$keytool = "$jdkBin\keytool.exe"
$aapt2 = "$bt\aapt2.exe"
$d8 = "$bt\d8.bat"
$zipalign = "$bt\zipalign.exe"
$apksigner = "$bt\apksigner.bat"

$lambdaStubs = "$bt\core-lambda-stubs.jar"

foreach ($f in @($javac, $keytool, $aapt2, $d8, $zipalign, $apksigner, $androidJar, $lambdaStubs)) {
    if (-not (Test-Path $f)) { throw "Missing build tool: $f" }
}

$env:JAVA_HOME = "$toolsBase\jdk"
$env:PATH = "$jdkBin;$env:PATH"

Write-Host "1/6 Compiling Android resources with aapt2..."
& $aapt2 compile --dir (Join-Path $PSScriptRoot "res") -o "$buildDir\res.zip"
if ($LASTEXITCODE -ne 0) { throw "aapt2 compile failed" }

Write-Host "2/6 Linking resources and generating R.java..."
& $aapt2 link `
    -o "$buildDir\unaligned.apk" `
    -I $androidJar `
    --manifest (Join-Path $PSScriptRoot "AndroidManifest.xml") `
    --java "$buildDir\gen" `
    "$buildDir\res.zip"
if ($LASTEXITCODE -ne 0) { throw "aapt2 link failed" }

Write-Host "3/6 Compiling Java sources..."
$javaFiles = @()
$javaFiles += Get-ChildItem (Join-Path $PSScriptRoot "src") -Recurse -Filter "*.java" | ForEach-Object { $_.FullName }
$javaFiles += Get-ChildItem "$buildDir\gen" -Recurse -Filter "*.java" | ForEach-Object { $_.FullName }

& $javac `
    -source 1.8 -target 1.8 `
    -encoding UTF-8 `
    -bootclasspath "$androidJar;$lambdaStubs" `
    -d "$buildDir\obj" `
    $javaFiles
if ($LASTEXITCODE -ne 0) { throw "javac failed" }

Write-Host "4/6 Dexing classes with d8..."
$classFiles = Get-ChildItem "$buildDir\obj" -Recurse -Filter "*.class" | ForEach-Object { $_.FullName }
& $d8 --min-api 26 --lib $androidJar --output "$buildDir\dex" $classFiles
if ($LASTEXITCODE -ne 0) { throw "d8 failed" }

Write-Host "5/6 Packaging classes.dex and aligning APK..."
# Add classes.dex into unaligned.apk (which is a zip)
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::Open("$buildDir\unaligned.apk", [System.IO.Compression.ZipArchiveMode]::Update)
try {
    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, "$buildDir\dex\classes.dex", "classes.dex", [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
}
finally {
    $zip.Dispose()
}

& $zipalign -f -p 4 "$buildDir\unaligned.apk" "$buildDir\aligned.apk"
if ($LASTEXITCODE -ne 0) { throw "zipalign failed" }

Write-Host "6/6 Signing WiFiMic.apk..."
$keystore = Join-Path $PSScriptRoot "debug.keystore"
if (-not (Test-Path $keystore)) {
    & $keytool -genkeypair -v -keystore $keystore -storepass android -alias androiddebugkey -keypass android -keyalg RSA -keysize 2048 -validity 10000 -dname "CN=WiFiMic,O=WiFiMic,C=US"
    if ($LASTEXITCODE -ne 0) { throw "keytool failed" }
}

$outApk = Join-Path $distDir "WiFiMic.apk"
& $apksigner sign `
    --ks $keystore `
    --ks-pass pass:android `
    --ks-key-alias androiddebugkey `
    --key-pass pass:android `
    --v4-signing-enabled false `
    --out $outApk `
    "$buildDir\aligned.apk"
if ($LASTEXITCODE -ne 0) { throw "apksigner failed" }

$sizeKb = [math]::Round((Get-Item $outApk).Length / 1KB, 1)
Write-Host "Built $outApk ($sizeKb KB)"
