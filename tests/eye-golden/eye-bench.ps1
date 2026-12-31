#requires -Version 5.1
<#
  ONNX Runtime latency of an eye model on this PC (Program.EyeBenchmark in tests\AppTests\EyeInputTests.cs).
  Build first:  dotnet build tests\AppTests\AppTests.csproj -c Release
  Then:         powershell -ExecutionPolicy Bypass -File tests\eye-golden\eye-bench.ps1 -Model <folder with model.onnx>
  Run it with SteamVR closed for numbers comparable with the S1 report, or during a game to see the load it adds.
#>
param([Parameter(Mandatory)][string]$Model)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot)
$bin = Join-Path $root 'tests\AppTests\bin\Release\net48'
if (!(Test-Path (Join-Path $bin 'AppTests.exe'))) { throw "Build tests\AppTests in Release first ($bin)." }
if (!(Test-Path (Join-Path $Model 'model.onnx'))) { throw "No model.onnx in $Model." }
if (!(Test-Path (Join-Path $root 'tests\private\frames.bin'))) { throw 'The benchmark needs tests\private\frames.bin: recorded frames, which are not published.' }
# The tests find the repository from their base folder; the app's data goes to a throwaway folder.
[AppDomain]::CurrentDomain.SetData('APPBASE', $bin + '\')
$sandbox = Join-Path $env:TEMP ('dae-eye-bench-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $sandbox | Out-Null
$env:LOCALAPPDATA = $sandbox
$program = [Reflection.Assembly]::LoadFrom((Join-Path $bin 'AppTests.exe')).GetType('Program')
$flags = [Reflection.BindingFlags]'NonPublic,Static'
$program.GetField('sandbox', $flags).SetValue($null, $sandbox)
Write-Output "Eye model benchmark: $Model"
try { $program.GetMethod('EyeBenchmark', $flags).Invoke($null, @($Model)) | Out-Null }
finally { Remove-Item $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
