# Builds the app's VRCFaceTracking modules and writes the payload zips (module.json + DreamAirEyeModule.dll, nothing of VRCFT's):
#   <Out>                      built against the installed VRCFaceTracking (VRCFT 6, net10.0): the main zip
#   <Out without .zip>.<tfm>.zip  one for every older line in DreamAirEyeModuleInfo.LegacyTfms (VRCFT 5.x runs on net7.0), built
#                              against that line's Core built from its public source (git tag -LegacyTag, cached in build\vrcft-legacy)
#   -VrcftDir  VRCFT's install folder (default: found in the Steam libraries)
#   -Out       zip path (default: <repo>\build\DreamAirEye-VRCFT.zip)
#   -LegacyTag the VRCFaceTracking git tag the legacy modules are built against (default 5.2.3.0, the last 5.x)
param([string]$VrcftDir, [string]$Out, [string]$LegacyTag = "5.2.3.0")
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$here = $PSScriptRoot
$repo = (Resolve-Path (Join-Path $here "..\..")).Path
if (-not $Out) { $Out = Join-Path $repo "build\DreamAirEye-VRCFT.zip" }

# 1. VRCFT's install folder: the one given, else the Steam libraries.
function Find-Vrcft {
    $steam = (Get-ItemProperty -Path "HKCU:\Software\Valve\Steam" -ErrorAction SilentlyContinue).SteamPath
    if (-not $steam) { $steam = "${env:ProgramFiles(x86)}\Steam" }
    $libs = @($steam)
    $vdf = Join-Path $steam "steamapps\libraryfolders.vdf"
    if (Test-Path $vdf) {
        Select-String -Path $vdf -Pattern '"path"\s+"([^"]+)"' | ForEach-Object { $libs += $_.Matches[0].Groups[1].Value -replace '\\\\', '\' }
    }
    foreach ($l in $libs) {
        $c = Join-Path $l "steamapps\common\VRCFaceTracking"
        if (Test-Path (Join-Path $c "VRCFaceTracking.Core.dll")) { return $c }
    }
    return $null
}
if (-not $VrcftDir) { $VrcftDir = Find-Vrcft }
if (-not $VrcftDir -or -not (Test-Path (Join-Path $VrcftDir "VRCFaceTracking.Core.dll"))) { throw "VRCFaceTracking not found; pass -VrcftDir <install folder>." }
foreach ($n in "VRCFaceTracking.SDK.dll", "Microsoft.Extensions.Logging.Abstractions.dll") {
    if (-not (Test-Path (Join-Path $VrcftDir $n))) { throw "$n missing in $VrcftDir" }
}
Write-Output "VRCFT: $VrcftDir"

# 2. VRCFT's target framework: runtimeconfig.json "tfm", else the core DLL's TargetFramework attribute.
$tfm = $null
$rc = Join-Path $VrcftDir "VRCFaceTracking.runtimeconfig.json"
if (Test-Path $rc) { $tfm = (Get-Content $rc -Raw | ConvertFrom-Json).runtimeOptions.tfm }
if (-not $tfm) {
    $text = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Join-Path $VrcftDir "VRCFaceTracking.Core.dll")))
    $m = [regex]::Match($text, "\.NETCoreApp,Version=v(\d+)\.(\d+)")
    if (-not $m.Success) { throw "Can't tell VRCFT's .NET version." }
    $tfm = "net$($m.Groups[1].Value).$($m.Groups[2].Value)"
}
Write-Output "VRCFT targets $tfm"

# The shipped build's TFM and version live in DreamAirEyeModuleInfo (the app's install button checks against them).
$info = Get-Content (Join-Path $here "EyeShmReader.cs") -Raw
$codeTfm = [regex]::Match($info, 'const string Tfm = "([^"]+)"').Groups[1].Value
$codeVersion = [regex]::Match($info, 'const string Version = "([^"]+)"').Groups[1].Value
$codeId = [regex]::Match($info, 'const string ModuleId = "([^"]+)"').Groups[1].Value
$legacyTfms = @([regex]::Matches(([regex]::Match($info, 'LegacyTfms\s*=\s*\{([^}]*)\}').Groups[1].Value), '"([^"]+)"') | ForEach-Object { $_.Groups[1].Value })
if ($tfm -ne $codeTfm) { throw "VRCFT targets $tfm but DreamAirEyeModuleInfo.Tfm is $codeTfm; update it (and the app's install check) first." }
$module = Get-Content (Join-Path $here "module.json") -Raw | ConvertFrom-Json
if ($module.ModuleId -ne $codeId -or $module.Version -ne $codeVersion -or $module.DllFileName -ne "DreamAirEyeModule.dll") {
    throw "module.json (id $($module.ModuleId), version $($module.Version)) differs from DreamAirEyeModuleInfo (id $codeId, version $codeVersion)."
}

$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) { throw ".NET SDK (dotnet) not found." }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"; $env:DOTNET_NOLOGO = "1"

# 3. Build the module for one VRCFT folder and target framework, at idle priority while SteamVR runs, and zip it:
# module.json (LastUpdated stamped) + the DLL, forward-slash entry names.
function Build-Module([string]$dir, [string]$framework, [string]$zipPath) {
    $major = [int]([regex]::Match($framework, "net(\d+)").Groups[1].Value)
    if (-not ((& $dotnet --list-sdks) -match "^$major\.") -and $major -gt [int]([regex]::Match((& $dotnet --version), "^(\d+)").Groups[1].Value)) { throw ".NET SDK $major or newer is needed to build for $framework." }
    $bin = Join-Path $env:TEMP ("DreamAirEyeModule-build-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
    $outDir = Join-Path $bin "out"
    $buildArgs = @("build", (Join-Path $here "DreamAirEyeModule.csproj"), "-c", "Release", "-o", $outDir, "-nologo", "-v:minimal",
                   "-p:VRCFT_DIR=$dir", "-p:VRCFT_TFM=$framework")
    $self = Get-Process -Id $PID
    $priority = $self.PriorityClass
    if (Get-Process vrserver, vrmonitor -ErrorAction SilentlyContinue) { $self.PriorityClass = "Idle" }  # the build inherits it
    try { & $dotnet @buildArgs; $code = $LASTEXITCODE } finally { $self.PriorityClass = $priority }
    $dll = Join-Path $outDir "DreamAirEyeModule.dll"
    if ($code -ne 0 -or -not (Test-Path $dll)) { throw "Build for $framework failed (exit $code)." }
    $leaked = @(Get-ChildItem $outDir -Filter "VRCFaceTracking*.dll") + @(Get-ChildItem $outDir -Filter "Microsoft.Extensions.Logging*.dll")
    if ($leaked) { throw "VRCFT assemblies were copied to the output ($($leaked.Name -join ', ')); they must not ship." }
    $stamped = Get-Content (Join-Path $here "module.json") -Raw
    $stamped = $stamped -replace '"LastUpdated": "[^"]*"', ('"LastUpdated": "' + (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss+00:00") + '"')
    New-Item -ItemType Directory -Force -Path (Split-Path $zipPath) | Out-Null
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::Open($zipPath, 'Create')
    try {
        $e = $zip.CreateEntry("module.json", 'Optimal')
        $w = New-Object IO.StreamWriter($e.Open(), (New-Object Text.UTF8Encoding($false)))
        try { $w.Write($stamped) } finally { $w.Dispose() }
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $dll, "DreamAirEyeModule.dll", 'Optimal')
    } finally { $zip.Dispose() }
    Remove-Item $bin -Recurse -Force -ErrorAction SilentlyContinue
    Write-Output "Module $codeId $codeVersion ($framework) -> $zipPath"
}

Build-Module $VrcftDir $tfm $Out

# 4. Older VRCFT lines: build their Core from the public source at the tag (cached), then the module against it.
if ($legacyTfms.Count -gt 0) {
    $git = (Get-Command git -ErrorAction SilentlyContinue).Source
    if (-not $git) { throw "git is needed to fetch VRCFaceTracking $LegacyTag for the legacy module build." }
    $cache = Join-Path $repo "build\vrcft-legacy"
    $src = Join-Path $cache "src-$LegacyTag"
    $ref = Join-Path $cache "ref-$LegacyTag"
    if (-not (Test-Path (Join-Path $ref "VRCFaceTracking.Core.dll"))) {
        New-Item -ItemType Directory -Force $cache | Out-Null
        if (Test-Path $src) { Remove-Item $src -Recurse -Force }
        & $git clone -q --depth 1 --branch $LegacyTag https://github.com/benaclejames/VRCFaceTracking $src
        if ($LASTEXITCODE) { throw "Could not fetch VRCFaceTracking $LegacyTag." }
        if (Test-Path $ref) { Remove-Item $ref -Recurse -Force }
        & $dotnet build (Join-Path $src "VRCFaceTracking.Core\VRCFaceTracking.Core.csproj") -c Release -o $ref -nologo -v:q
        if ($LASTEXITCODE -or -not (Test-Path (Join-Path $ref "VRCFaceTracking.Core.dll"))) { throw "VRCFaceTracking $LegacyTag Core did not build." }
    }
    # The legacy Core's own target framework is the one the modules must match.
    $coreText = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Join-Path $ref "VRCFaceTracking.Core.dll")))
    $cm = [regex]::Match($coreText, "\.NETCoreApp,Version=v(\d+)\.(\d+)")
    $legacyActual = "net$($cm.Groups[1].Value).$($cm.Groups[2].Value)"
    foreach ($lt in $legacyTfms) {
        if ($lt -ne $legacyActual) { throw "VRCFaceTracking $LegacyTag targets $legacyActual, not $lt (DreamAirEyeModuleInfo.LegacyTfms)." }
        $legacyZip = Join-Path (Split-Path $Out) ([IO.Path]::GetFileNameWithoutExtension($Out) + ".$lt.zip")
        Build-Module $ref $lt $legacyZip
    }
}
