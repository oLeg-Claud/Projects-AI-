param([Parameter(Mandatory)][string]$Stage)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$desktop = Join-Path $root 'ProvodkaNG\ProvodkaNG.Desktop\ProvodkaNG.Desktop.csproj'
$dsp = Join-Path $root 'dsp_core\out\build\x64-Release\DspCore.dll'
if (!(Test-Path -LiteralPath $dsp)) { throw "Build DspCore x64 Release first: $dsp" }
$crt = $env:PROVODKA_VC_CRT
if (!$crt) {
    $patterns = @(
        "$env:ProgramFiles\Microsoft Visual Studio\*\*\VC\Redist\MSVC\*\x64\Microsoft.VC*.CRT"
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\*\*\VC\Redist\MSVC\*\x64\Microsoft.VC*.CRT"
    )
    $crt = Get-ChildItem -Path $patterns -Directory -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (!$crt) { throw 'Set PROVODKA_VC_CRT to the x64 Microsoft.VC*.CRT directory from Visual Studio Redist.' }
$publish = Join-Path $Stage 'app'
dotnet publish $desktop -c Release -r win-x64 --self-contained true --artifacts-path (Join-Path $PSScriptRoot 'build\artifacts') -o $publish -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
Copy-Item -LiteralPath $dsp -Destination $publish -Force
Copy-Item -Path (Join-Path $crt '*.dll') -Destination $publish -Force
foreach ($name in 'ProvodkaNG.Desktop.exe','DspCore.dll','coreclr.dll','hostfxr.dll','libSkiaSharp.dll','msvcp140.dll','vcruntime140.dll','vcruntime140_1.dll') {
    if (!(Test-Path -LiteralPath (Join-Path $publish $name))) { throw "Missing file: $name" }
}
