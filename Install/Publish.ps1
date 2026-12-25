param(
    [Parameter(Mandatory)][string]$Stage,
    [switch]$VerifyNativeOnly
)
$ErrorActionPreference = 'Stop'
if (![Environment]::Is64BitProcess) {
    throw 'Run this script under 64-bit PowerShell. A 32-bit process cannot reliably publish the x64 application.'
}
$root = Split-Path -Parent $PSScriptRoot
$desktop = Join-Path $root 'ProvodkaNG\ProvodkaNG.Desktop\ProvodkaNG.Desktop.csproj'
$dspRoot = Join-Path $root 'dsp_core'
$dspDir = Join-Path $dspRoot 'out\build\x64-Release'
$dsp = Join-Path $dspDir 'DspCore.dll'
$dspAvx2 = Join-Path $dspDir 'DspCore.Avx2.dll'

# Do not rely on the caller's PSModulePath: a 32-bit ISCC process can pass
# x86 module paths even when it launches the 64-bit PowerShell executable.
function Get-FileSha256([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose(); $stream.Dispose() }
}

# Recompute the same content digest produced by NativeSourceFingerprint.cmake.
# Matching timestamps or two DLLs with the right names alone are not sufficient.
function Get-NativeSourceHash {
    param([string]$NativeRoot)
    $prefix = $NativeRoot.TrimEnd('\','/') + [IO.Path]::DirectorySeparatorChar
    $files = [string[]]@(
        foreach ($part in 'src','include','cmake') {
            Get-ChildItem -LiteralPath (Join-Path $NativeRoot $part) -File -Recurse |
                ForEach-Object { $_.FullName.Substring($prefix.Length).Replace('\','/') }
        }
        'CMakeLists.txt'
    )
    [Array]::Sort($files, [StringComparer]::Ordinal)
    $lines = foreach ($path in $files) {
        $hash = (Get-FileSha256 (Join-Path $NativeRoot $path))
        "$path|$hash"
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($lines -join "`n") + "`n")
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

function Get-VerifiedVariant {
    param([string]$Path, [string]$Variant, [string]$SourceHash)
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Missing $Path. Build both x64 Release variants with -DDSPCORE_ENABLE_AVX2=ON."
    }
    $stamp = "$Path.buildinfo"
    if (!(Test-Path -LiteralPath $stamp -PathType Leaf)) {
        throw "Missing native provenance $stamp; rebuild both variants from current sources."
    }
    $value = [IO.File]::ReadAllText($stamp).Trim().Split('|')
    if ($value.Count -ne 4 -or $value[0] -cne $Variant -or $value[1] -cne 'dual' -or
        $value[2] -cne $SourceHash -or $value[3] -cnotmatch '^[0-9a-f]{64}$') {
        throw "Wrong variant/build mode or stale native source fingerprint: $stamp. Rebuild both variants."
    }
    $actual = (Get-FileSha256 $Path)
    if ($value[3] -cne $actual) { throw "DLL does not match its build provenance: $Path" }
    return $actual
}

$sourceHash = Get-NativeSourceHash $dspRoot
$baselineHash = Get-VerifiedVariant $dsp 'baseline' $sourceHash
$avxHash = Get-VerifiedVariant $dspAvx2 'avx2' $sourceHash
if ($baselineHash -ceq $avxHash) { throw 'Baseline and AVX2 variant must be independent binaries.' }

# Verify same Windows AMD64 C ABI export set without loading either DLL.
if (-not ('ProvodkaPeInspector' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot 'NativePe.cs')
}
$baseExports = [ProvodkaPeInspector]::GetX64DllExports($dsp)
$avxExports = [ProvodkaPeInspector]::GetX64DllExports($dspAvx2)
if (($baseExports -join "`n") -cne ($avxExports -join "`n")) { throw 'DspCore native export sets differ.' }
foreach ($name in 'dsp_get_simd_isa','dsp_config_default','dsp_create','dsp_start','dsp_destroy') {
    if ($baseExports -cnotcontains $name) { throw "Missing native export: $name" }
}
Write-Host "Verified native pair: AMD64, same $($baseExports.Count) C ABI exports, same current source SHA256, distinct DLL SHA256 (no native execution)."
if ($VerifyNativeOnly) { return }

. (Join-Path $PSScriptRoot 'ReleaseVersion.ps1')
$version = Get-ProvodkaReleaseVersion $root

$crt = $env:PROVODKA_VC_CRT
if (!$crt) {
    $patterns = @(
        "$env:ProgramW6432\Microsoft Visual Studio\*\*\VC\Redist\MSVC\*\x64\Microsoft.VC*.CRT"
        "$env:ProgramFiles\Microsoft Visual Studio\*\*\VC\Redist\MSVC\*\x64\Microsoft.VC*.CRT"
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\*\*\VC\Redist\MSVC\*\x64\Microsoft.VC*.CRT"
    )
    $crt = Get-ChildItem -Path $patterns -Directory -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (!$crt) { throw 'Set PROVODKA_VC_CRT to the x64 Microsoft.VC*.CRT directory from Visual Studio Redist.' }
$publish = Join-Path $Stage 'app'
$dotnet = Join-Path $env:ProgramW6432 'dotnet\dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = 'dotnet' }
& $dotnet publish $desktop -c Release -r win-x64 --self-contained true --artifacts-path (Join-Path $PSScriptRoot 'build\artifacts') -o $publish -p:DebugType=None -p:DebugSymbols=false "-p:Version=$version"
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
Copy-Item -LiteralPath $dsp,$dspAvx2 -Destination $publish -Force
Copy-Item -Path (Join-Path $crt '*.dll') -Destination $publish -Force
foreach ($name in 'ProvodkaNG.Desktop.exe','DspCore.dll','DspCore.Avx2.dll','coreclr.dll','hostfxr.dll','libSkiaSharp.dll','msvcp140.dll','vcruntime140.dll','vcruntime140_1.dll') {
    if (!(Test-Path -LiteralPath (Join-Path $publish $name))) { throw "Missing file: $name" }
}
if ((Get-FileSha256 (Join-Path $publish 'DspCore.dll')) -cne $baselineHash -or
    (Get-FileSha256 (Join-Path $publish 'DspCore.Avx2.dll')) -cne $avxHash) {
    throw 'Staged native DLLs do not match the verified pair.'
}
# Catch source edits made during publishing as well.
if ((Get-NativeSourceHash $dspRoot) -cne $sourceHash) { throw 'Native sources changed during publish. Rebuild and retry.' }
Write-Host "Verified staged DspCore.dll and DspCore.Avx2.dll in $publish"

# Validate all managed release metadata and the apphost before Inno consumes
# GetFileVersion. No version string is separately maintained in the installer.
foreach ($name in 'ProvodkaNG.Desktop.exe','ProvodkaNG.Desktop.dll','ProvodkaNG.Core.dll') {
    $file = Join-Path $publish $name
    Assert-ProvodkaReleaseFileVersion -Path $file -Expected $version -ManagedAssembly:$name.EndsWith('.dll')
}
if ((Get-ProvodkaReleaseVersion $root) -cne $version) { throw 'Source version changed during publish. Rebuild and retry.' }
Write-Host "Verified managed release version: $version"