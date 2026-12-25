# Common release contract. No network, GitHub authentication or signing.
function ConvertTo-ProvodkaVersion {
    param([Parameter(Mandatory)][AllowEmptyString()][string]$Value)
    if ($Value -cnotmatch '^(0|[1-9][0-9]{0,4})(\.(0|[1-9][0-9]{0,4})){3}$') {
        throw "Expected a canonical four-component version (e.g. 2.0.1.0), got '$Value'."
    }
    foreach ($component in $Value.Split('.')) {
        # The compiler reserves 65535 in AssemblyVersion; Inno and Win32 also
        # require bounded numeric version components.
        if ([int]$component -gt 65534) { throw "Version component exceeds 65534: $Value" }
    }
    return [Version]::Parse($Value)
}

function Get-ProvodkaReleaseVersion {
    param([Parameter(Mandatory)][string]$Root)
    $props = Join-Path $Root 'ProvodkaNG\Directory.Build.props'
    [xml]$doc = [IO.File]::ReadAllText($props)
    $nodes = @($doc.SelectNodes('/Project/PropertyGroup/Version'))
    if ($nodes.Count -ne 1) { throw "Expected exactly one authoritative Version in $props." }
    $value = $nodes[0].InnerText
    $parsed = ConvertTo-ProvodkaVersion $value
    if ($parsed.ToString(4) -cne $value) { throw "Noncanonical version: $value" }
    return $value
}

function Assert-ProvodkaReleaseFileVersion {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Expected,
        [switch]$ManagedAssembly,
        [switch]$InnoInstaller
    )
    $parsed = ConvertTo-ProvodkaVersion $Expected
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    # Inno reserves extra UTF-16 resource string space and pads these two
    # fields with spaces. Require exact numeric fixed parts and trim only
    # that known padding; apphost/managed metadata must be exact.
    $fileText = $info.FileVersion
    $productText = $info.ProductVersion
    if ($InnoInstaller) {
        $fileText = $fileText.TrimEnd(' ')
        $productText = $productText.TrimEnd(' ')
    }
    $fixedFile = "$($info.FileMajorPart).$($info.FileMinorPart).$($info.FileBuildPart).$($info.FilePrivatePart)"
    $fixedProduct = "$($info.ProductMajorPart).$($info.ProductMinorPart).$($info.ProductBuildPart).$($info.ProductPrivatePart)"
    if ($fileText -cne $Expected -or $productText -cne $Expected -or $fixedFile -cne $Expected -or $fixedProduct -cne $Expected) {
        throw "Wrong file/product version: $Path (file=$($info.FileVersion), product=$($info.ProductVersion), expected=$Expected)."
    }
    if ($ManagedAssembly -and [Reflection.AssemblyName]::GetAssemblyName($Path).Version -ne $parsed) {
        throw "Wrong managed assembly identity version: $Path"
    }
}

function Assert-ProvodkaNewerVersion {
    param([Parameter(Mandatory)][string]$Candidate, [Parameter(Mandatory)][AllowEmptyString()][string]$Previous)
    $new = ConvertTo-ProvodkaVersion $Candidate
    $old = ConvertTo-ProvodkaVersion $Previous
    if ($new -le $old) { throw "Release $Candidate must be strictly newer than $Previous." }
}
