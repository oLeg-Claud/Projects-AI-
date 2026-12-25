# Exercises packaging guards without running either native DLL or an installer.
$ErrorActionPreference = 'Stop'
if (![Environment]::Is64BitProcess) { throw 'Use x64 PowerShell.' }
$root = Split-Path -Parent $PSScriptRoot
$native = Join-Path $root 'dsp_core\out\build\x64-Release'
$tmpRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\','/')
$tmp = Join-Path $tmpRoot ('provodka-native-packaging-' + [guid]::NewGuid().ToString('N'))
$nativeDest = Join-Path $tmp 'dsp_core\out\build\x64-Release'
$appOut = Join-Path $tmp 'ProvodkaNG\test-output\'
$dotnet = Join-Path $env:ProgramW6432 'dotnet\dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = 'dotnet' }

function Expect-Rejected([scriptblock]$Action, [string]$Label) {
    $rejected = $false
    try { & $Action }
    catch { $rejected = $true }
    if (!$rejected) { throw "Negative control incorrectly accepted: $Label" }
    Write-Host "PASS reject $Label"
}
function Assert-Copy([bool]$ExpectAvx) {
    & $dotnet msbuild (Join-Path $tmp 'ProvodkaNG\CopyTest.proj') -t:CopyNativeDspCore -verbosity:minimal
    if ($LASTEXITCODE -ne 0) { throw 'CopyNativeDspCore failed' }
    if (!(Test-Path -LiteralPath (Join-Path $appOut 'DspCore.dll'))) { throw 'Missing baseline in copy output' }
    if ((Test-Path -LiteralPath (Join-Path $appOut 'DspCore.Avx2.dll')) -ne $ExpectAvx) {
        throw 'Unexpected optimized DLL in copy output'
    }
}
try {
    [IO.Directory]::CreateDirectory($nativeDest) | Out-Null
    [IO.Directory]::CreateDirectory((Join-Path $tmp 'Install')) | Out-Null
    [IO.Directory]::CreateDirectory((Join-Path $tmp 'ProvodkaNG')) | Out-Null
    foreach ($name in 'src','include','cmake','CMakeLists.txt') {
        Copy-Item -LiteralPath (Join-Path $root "dsp_core\$name") -Destination (Join-Path $tmp 'dsp_core') -Recurse
    }
    foreach ($name in 'DspCore.dll','DspCore.dll.buildinfo','DspCore.Avx2.dll','DspCore.Avx2.dll.buildinfo') {
        Copy-Item -LiteralPath (Join-Path $native $name) -Destination $nativeDest
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Publish.ps1'),(Join-Path $PSScriptRoot 'NativePe.cs') -Destination (Join-Path $tmp 'Install')
    Copy-Item -LiteralPath (Join-Path $root 'ProvodkaNG\Directory.Build.targets') -Destination (Join-Path $tmp 'ProvodkaNG')
    [IO.File]::WriteAllText((Join-Path $tmp 'ProvodkaNG\CopyTest.proj'), '<Project><PropertyGroup><Configuration>Release</Configuration><OutDir>$(MSBuildThisFileDirectory)test-output\</OutDir></PropertyGroup><Import Project="Directory.Build.targets" /></Project>')
    $check = { & (Join-Path $tmp 'Install\Publish.ps1') -Stage (Join-Path $tmp 'stage') -VerifyNativeOnly }
    $avx = Join-Path $nativeDest 'DspCore.Avx2.dll'
    $avxInfo = "$avx.buildinfo"
    $base = Join-Path $nativeDest 'DspCore.dll'
    $baseInfo = "$base.buildinfo"
    $cleanAvx = [IO.File]::ReadAllBytes($avx)
    $cleanAvxInfo = [IO.File]::ReadAllText($avxInfo)
    $cleanBaseInfo = [IO.File]::ReadAllText($baseInfo)

    & $check
    Assert-Copy $true

    [IO.File]::WriteAllBytes($avx, [IO.File]::ReadAllBytes($base))
    Expect-Rejected $check 'wrong optimized DLL hash'
    Assert-Copy $false
    [IO.File]::WriteAllBytes($avx, $cleanAvx)
    Assert-Copy $true

    $p = $cleanAvxInfo.Trim().Split('|')
    $p[2] = '0' * 64
    [IO.File]::WriteAllText($avxInfo, ($p -join '|'))
    Expect-Rejected $check 'mismatched source revision'
    Assert-Copy $false
    [IO.File]::WriteAllText($avxInfo, $cleanAvxInfo)
    Assert-Copy $true

    $source = Join-Path $tmp 'dsp_core\cmake\NativeRevision.hpp.in'
    $cleanSource = [IO.File]::ReadAllBytes($source)
    [IO.File]::AppendAllText($source, "`n// stale source negative control`n")
    Expect-Rejected $check 'native source edited after build'
    [IO.File]::WriteAllBytes($source, $cleanSource)

    [IO.File]::WriteAllText($baseInfo, $cleanBaseInfo.Replace('|dual|','|standalone|'))
    Expect-Rejected $check 'baseline-only bundle with stale optional DLL'
    Assert-Copy $false
    [IO.File]::WriteAllText($baseInfo, $cleanBaseInfo)
    Assert-Copy $true
    & $check
    Write-Host 'PASS native packaging regression tests (no module execution).'
}
finally {
    if (Test-Path -LiteralPath $tmp) {
        $resolved = (Resolve-Path -LiteralPath $tmp).Path
        $expectedParent = [IO.Path]::GetDirectoryName($resolved)
        $expectedName = [IO.Path]::GetFileName($resolved)
        if ($expectedParent.Equals($tmpRoot,[StringComparison]::OrdinalIgnoreCase) -and $expectedName -match '^provodka-native-packaging-[0-9a-f]{32}$') {
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
        else { Write-Warning "Refusing to remove unexpected path $resolved" }
    }
}
