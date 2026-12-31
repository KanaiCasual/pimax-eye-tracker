#requires -Version 5.1
<#
  Builds dist\PimaxEyeTracker.exe: one executable with the payload (the trainer in tools\dae_eye, the VRCFaceTracking
  module zip and the camera worker) and the ONNX Runtime embedded. Needs the .NET SDK 10 on the build PC; the output targets
  the .NET Framework 4.8 that ships with Windows 10/11. The VRCFaceTracking module is built against the installed
  VRCFaceTracking (found in the Steam libraries, or -VrcftDir); without VRCFaceTracking an earlier build\DreamAirEye-VRCFT.zip
  is used as it is. The camera worker's sign-in code is not published: without it (or with -PrebuiltWorker) the released
  PimaxEyeCamera.exe is used, downloaded once and checked against its SHA-256. With the sources in -ViewerRoot (default:
  ..\eyechip-camera-viewer) it is compiled to native code (NativeAOT, needs the C++ build tools of Visual Studio).

    powershell -ExecutionPolicy Bypass -File build.ps1 [-SkipTests] [-VrcftDir <VRCFaceTracking folder>] [-ViewerRoot <folder>] [-PrebuiltWorker]
#>
param([switch]$SkipTests, [string]$VrcftDir, [string]$ViewerRoot, [switch]$PrebuiltWorker)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$build = Join-Path $root 'build'
$dist = Join-Path $root 'dist'
$moduleZip = Join-Path $build 'DreamAirEye-VRCFT.zip'
$workerExe = Join-Path $build 'PimaxEyeCamera.exe'
$workerUrl = 'https://github.com/KanaiCasual/pimax-eye-tracker/releases/download/v0.7.0/PimaxEyeCamera.exe'
$workerHash = '6B546BF43F2FB0335166E8DC7F666E5F58239BAB15267180AAD1A01F42430647'
if (!$ViewerRoot) { $ViewerRoot = Join-Path $root '..\eyechip-camera-viewer' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'

function Step($text) { Write-Host "== $text" -ForegroundColor Cyan }
function Entries($zipPath) { $z = [IO.Compression.ZipFile]::OpenRead($zipPath); try { @($z.Entries | ForEach-Object { $_.FullName.Replace('\', '/') }) } finally { $z.Dispose() } }

Step 'Building the VRCFaceTracking module'
New-Item -ItemType Directory -Force $build | Out-Null
$moduleArgs = @{ Out = $moduleZip }
if ($VrcftDir) { $moduleArgs.VrcftDir = $VrcftDir }
try { & (Join-Path $root 'vrcft\DreamAirEyeModule\build-module.ps1') @moduleArgs }
catch {
    if (!(Test-Path $moduleZip)) { throw "The VRCFaceTracking module could not be built and there is no earlier build\DreamAirEye-VRCFT.zip: $_" }
    Write-Host "   Not rebuilt ($_); using the earlier build\DreamAirEye-VRCFT.zip" -ForegroundColor Yellow
}
$names = Entries $moduleZip
foreach ($n in 'module.json', 'DreamAirEyeModule.dll') { if ($names -notcontains $n) { throw "DreamAirEye-VRCFT.zip has no $n." } }

if ($PrebuiltWorker -or !(Test-Path (Join-Path $ViewerRoot 'CameraSession.cs'))) {
    Step 'Using the released camera worker'
    if (!(Test-Path $workerExe) -or (Get-FileHash $workerExe).Hash -ne $workerHash) {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        $download = "$workerExe.download"
        Invoke-WebRequest $workerUrl -OutFile $download -UseBasicParsing
        if ((Get-FileHash $download).Hash -ne $workerHash) { Remove-Item $download; throw "The downloaded PimaxEyeCamera.exe is not the expected file ($workerUrl)." }
        Move-Item $download $workerExe -Force
    }
}
else {
    Step 'Building the camera worker (native code)'
    $workerOut = Join-Path $build 'worker'
    dotnet publish (Join-Path $root 'camera-worker\PimaxEyeCamera.csproj') -c Release -o $workerOut -v q --nologo "-p:ViewerRoot=$((Resolve-Path $ViewerRoot).Path)"
    if ($LASTEXITCODE) { throw 'The camera worker could not be built (are the C++ build tools installed?). -PrebuiltWorker uses the released one.' }
    Copy-Item (Join-Path $workerOut 'PimaxEyeCamera.exe') $workerExe -Force
}
# Native code has no .NET metadata (so it cannot be decompiled back to C#): refuse a managed build.
$workerBytes = [IO.File]::ReadAllBytes($workerExe)
if ($workerBytes.Length -lt 100KB -or [Text.Encoding]::ASCII.GetString($workerBytes) -match 'BSJB') { throw 'build\PimaxEyeCamera.exe is missing, too small or a .NET assembly, not NativeAOT.' }

Step 'Building the app'
dotnet build (Join-Path $root 'app\PimaxEyeTracker.csproj') -c Release -v q --nologo
if ($LASTEXITCODE) { throw 'App build failed.' }
$out = Join-Path $root 'app\bin\Release\net48'
$extra = Get-ChildItem $out -File | Where-Object { $_.Name -notmatch '^PimaxEyeTracker\.(exe|exe\.config)$' }
if ($extra) { throw ('Unexpected files beside the EXE (single-file output broken): ' + ($extra.Name -join ', ')) }
# The payload (Payload.zip) and the ONNX Runtime (EyeRuntime.zip) are zipped by PimaxEyeTracker.csproj and embedded;
# Payload.cs and OrtRuntime.cs extract them under %LOCALAPPDATA%\DreamAirEye on use, never beside the EXE.
$obj = Join-Path $root 'app\obj\Release\net48'
$payload = Entries (Join-Path $obj 'Payload.zip')
foreach ($n in 'LICENSE', 'ATTRIBUTION.txt', 'licenses/OpenCV-LICENSE.txt', 'licenses/Archivo-OFL.txt', 'eye/tools/dae_eye/train.py', 'eye/tools/dae_eye/selftest.py', 'eye/tools/dae_eye/__init__.py', 'eye/vrcft/DreamAirEye-VRCFT.zip', 'eye/vrcft/DreamAirEye-VRCFT.net7.0.zip', 'eye/camera/PimaxEyeCamera.exe') {
    if ($payload -notcontains $n) { throw "Payload.zip has no $n." }
}
$eyeNames = Entries (Join-Path $obj 'EyeRuntime.zip')
foreach ($n in 'Microsoft.ML.OnnxRuntime.dll', 'onnxruntime.dll', 'DirectML.dll', 'System.Memory.dll', 'System.Buffers.dll', 'System.Numerics.Vectors.dll', 'System.Runtime.CompilerServices.Unsafe.dll') {
    if ($eyeNames -notcontains $n) { throw "EyeRuntime.zip has no $n." }
}
Write-Host ('   Payload: {0} files; eye runtime (ONNX Runtime 1.24.4, CPU and DirectML): {1:0.0} MB embedded' -f $payload.Count, ((Get-Item (Join-Path $obj 'EyeRuntime.zip')).Length / 1MB))
New-Item -ItemType Directory -Force $dist | Out-Null
$exe = Join-Path $dist 'PimaxEyeTracker.exe'
Copy-Item (Join-Path $out 'PimaxEyeTracker.exe') $exe -Force

if (-not $SkipTests) {
    Step 'Running tests'
    dotnet build (Join-Path $root 'tests\AppTests\AppTests.csproj') -c Release -v q --nologo
    if ($LASTEXITCODE) { throw 'Test build failed.' }
    & (Join-Path $root 'tests\AppTests\bin\Release\net48\AppTests.exe') | Tee-Object -Variable testOutput | Where-Object { $_ -cmatch '^\s*(FAIL|SKIP) |^ALL PASSED|^\d+ FAILED' } | ForEach-Object { Write-Host $_ }
    if ($LASTEXITCODE) { throw 'App tests failed.' }
}

$hash = (Get-FileHash $exe).Hash
$size = [math]::Round((Get-Item $exe).Length / 1MB, 2)
Set-Content (Join-Path $dist 'PimaxEyeTracker.exe.sha256') "$hash  PimaxEyeTracker.exe" -Encoding ASCII
Step "Done: $exe ($size MB) SHA256 $hash"
