<#
.SYNOPSIS
Prepare the Windows x64 GitHub Release assets locally; nothing is uploaded.
.DESCRIPTION
Set the single Version in Directory.Build.props, then supply the latest published
stable version verified on GitHub (canonical X.Y.Z.W; e.g. 2.0.0.0).
This script verifies local tags and never overwrites a prepared release.
It does not log in, query GitHub, create tags/releases, push or install anything.
#>
param(
    [Parameter(Mandatory)][string]$PreviousVersion,
    [string]$OutputRoot,
    [string]$IsccPath
)
$ErrorActionPreference = 'Stop'
if (![Environment]::Is64BitProcess) { throw 'Use x64 PowerShell.' }
if (!$OutputRoot) { $OutputRoot = Join-Path $PSScriptRoot 'Output\Releases' }
if (!$IsccPath) { $IsccPath = Join-Path "${env:ProgramFiles(x86)}" 'Inno Setup 6\ISCC.exe' }
. (Join-Path $PSScriptRoot 'ReleaseVersion.ps1')

$root = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$version = Get-ProvodkaReleaseVersion $root
Assert-ProvodkaNewerVersion $version $PreviousVersion
$tag = "v$version"
$asset = "ProvodkaNG-$version-win-x64-Setup.exe"
$shaAsset = "$asset.sha256"

# Read-only local tag checks. Ignore unrelated and noncanonical tag names:
# they are not stable releases accepted by the update client.
if (Test-Path -LiteralPath (Join-Path $root '.git')) {
    if (!(Get-Command git -ErrorAction SilentlyContinue)) { throw 'Git not found; cannot check local release tags.' }
    $tags = & git -c "safe.directory=$($root.Replace('\','/'))" -C $root tag --list 'v*'
    if ($LASTEXITCODE -ne 0) { throw 'Failed to read local tags; no release was prepared.' }
    foreach ($existing in $tags) {
        try {
            $localVersion = ConvertTo-ProvodkaVersion $existing.Substring(1)
        }
        catch {
            if ($existing -ceq $tag) { throw "Local release tag already exists: $tag" }
            continue
        }
        Assert-ProvodkaNewerVersion $version $localVersion.ToString(4)
    }
}
else {
    Write-Warning 'No Git checkout. Local tags cannot be checked; verify latest version and tag availability on GitHub before publication.'
}

$output = [IO.Path]::GetFullPath($OutputRoot)
$final = Join-Path $output $tag
$defaultFinal = Join-Path $PSScriptRoot "Output\Releases\$tag"
foreach ($path in @($final, $defaultFinal) | Select-Object -Unique) {
    if (Test-Path -LiteralPath $path) { throw "Release output already exists: $path. Refusing to overwrite." }
}
if (!(Test-Path -LiteralPath $IsccPath -PathType Leaf)) { throw "ISCC.exe not found: $IsccPath" }
$IsccPath = (Resolve-Path -LiteralPath $IsccPath).Path
[IO.Directory]::CreateDirectory($output) | Out-Null
$id = [Guid]::NewGuid().ToString('N')
$stage = Join-Path $PSScriptRoot "build\release-$id"
$work = Join-Path $output ".preparing-$id"
[IO.Directory]::CreateDirectory($work) | Out-Null

# Always republish into a unique stage; never reuse an old app directory.
# Inno reads the version from the verified app executable instead of a separate number.
& $IsccPath '/Qp' "/O$work" "/DReleaseStage=$stage" (Join-Path $PSScriptRoot 'ProvodkaNG.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed. Diagnostic stage retained at $stage; output at $work." }
if ((Get-ProvodkaReleaseVersion $root) -cne $version) { throw 'Source version changed during build; do not publish this package.' }
$exe = Join-Path $work $asset
if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Installer name does not match the release contract: $asset" }
if (@(Get-ChildItem -LiteralPath $work -File).Count -ne 1) {
    throw 'Unexpected output files; not preparing a release.'
}
Assert-ProvodkaReleaseFileVersion -Path $exe -Expected $version -InnoInstaller
$staged = Join-Path $stage 'app'
foreach ($name in 'ProvodkaNG.Desktop.exe','ProvodkaNG.Desktop.dll','ProvodkaNG.Core.dll') {
    $file = Join-Path $staged $name
    Assert-ProvodkaReleaseFileVersion -Path $file -Expected $version -ManagedAssembly:$name.EndsWith('.dll')
}

# Inspection only; the script never accesses private signing keys.
$signature = (Get-AuthenticodeSignature -LiteralPath $exe).Status
if ($signature -notin @('NotSigned', 'Valid')) {
    throw "Installer Authenticode status is $signature; investigate before publishing."
}
$sha = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText((Join-Path $work $shaAsset), "$sha  $asset`n", [Text.UTF8Encoding]::new($false))

# Commit the two local assets together. Directory.Move fails if a competing
# invocation has already created the destination; it never replaces it.
$workFull = (Resolve-Path -LiteralPath $work).Path
$parent = [IO.Path]::GetFullPath($output).TrimEnd('\','/')
$finalFull = [IO.Path]::GetFullPath($final)
if ([IO.Path]::GetDirectoryName($workFull) -ine $parent -or
    [IO.Path]::GetFileName($workFull) -cne ".preparing-$id" -or
    [IO.Path]::GetDirectoryName($finalFull) -ine $parent -or
    [IO.Path]::GetFileName($finalFull) -cne $tag) { throw 'Unexpected release directory; refusing to move.' }
[IO.Directory]::Move($workFull, $finalFull)

[pscustomobject]@{
    Version = $version
    Tag = $tag
    Installer = Join-Path $finalFull $asset
    Checksum = Join-Path $finalFull $shaAsset
    SHA256 = $sha
    Authenticode = $signature.ToString()
    StagedApp = $staged
    PublishedToGitHub = $false
}
