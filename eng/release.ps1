[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Output,
    [string]$Version,
    [string]$BaselineVersion,
    [switch]$RequireClean
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
Add-Type -AssemblyName System.Reflection.Metadata
Add-Type -AssemblyName System.IO.Compression

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) exited with code $LASTEXITCODE." }
}

function Get-Hash($Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Assert-Entries($Archive, [string[]]$Names) {
    foreach ($name in $Names) {
        if ($null -eq $Archive.GetEntry($name)) { throw "Package entry missing: $name." }
    }
}

function Assert-SourceLink($Archive, [string[]]$Symbols, [string]$Commit) {
    $sourceLinkKind = [guid]'cc110556-a091-4d38-9fec-25ab9a351a6a'
    foreach ($name in $Symbols) {
        $entry = $Archive.GetEntry($name)
        if ($null -eq $entry) { throw "Symbol package entry missing: $name." }
        $copy = [IO.MemoryStream]::new()
        try {
            $stream = $entry.Open()
            try { $stream.CopyTo($copy) } finally { $stream.Dispose() }
            $copy.Position = 0
            $provider = [System.Reflection.Metadata.MetadataReaderProvider]::FromPortablePdbStream(
                $copy, [System.Reflection.Metadata.MetadataStreamOptions]::LeaveOpen, 0)
            try {
                $reader = $provider.GetMetadataReader([System.Reflection.Metadata.MetadataReaderOptions]::Default, $null)
                $mapping = $null
                foreach ($handle in $reader.CustomDebugInformation) {
                    $info = $reader.GetCustomDebugInformation($handle)
                    if ($reader.GetGuid($info.Kind) -eq $sourceLinkKind) {
                        $mapping = [Text.Encoding]::UTF8.GetString($reader.GetBlobBytes($info.Value)) |
                            ConvertFrom-Json -AsHashtable
                        break
                    }
                }
                $expected = "https://raw.githubusercontent.com/TheLight-233/LuminNet/$Commit/"
                if ($null -eq $mapping -or !$mapping.documents -or
                    @($mapping.documents.Values | Where-Object { $_.StartsWith($expected, [StringComparison]::OrdinalIgnoreCase) }).Count -eq 0) {
                    throw "Portable PDB $name does not link to repository commit $Commit."
                }
            } finally { $provider.Dispose() }
        } finally { $copy.Dispose() }
    }
}

$destination = [IO.Path]::GetFullPath($Output)
$packages = Join-Path $destination 'packages'
$manifestPath = Join-Path $destination 'release-manifest.json'
$ids = @('LuminNet', 'LuminNet.Generator')
$frameworks = @('net8.0', 'net9.0', 'net10.0', 'net11.0', 'netstandard2.1')

Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    $settings = [xml](Get-Content -Raw -LiteralPath 'eng/Versions.props')
    $configuredVersion = [string]$settings.Project.PropertyGroup.LuminNetReleaseVersion
    $serializerVersion = [string]$settings.Project.PropertyGroup.LuminPackVersion
    if (!$Version) { $Version = $configuredVersion }
    if ($Version -cnotmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9a-z]+([.-][0-9a-z]+)*)?$') {
        throw "Expected a normalized SemVer package version, received '$Version'."
    }
    $commit = (& git rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve repository commit.' }
    $status = & git status --porcelain --untracked-files=normal
    if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve repository status.' }
    $dirty = [bool]$status
    if ($RequireClean -and ($dirty -or $Version -cne $configuredVersion -or $env:GITHUB_REF_NAME -cne "v$Version")) {
        throw 'Publishing requires a clean checkout and a tag exactly matching eng/Versions.props.'
    }
    if ((Test-Path -LiteralPath $destination) -and (Get-ChildItem -LiteralPath $destination -Force | Select-Object -First 1)) {
        throw 'Select an empty output directory for the release candidate.'
    }
    [IO.Directory]::CreateDirectory($packages) | Out-Null

    $baselineOptions = @()
    if ($BaselineVersion) { $baselineOptions += "-p:PackageValidationBaselineVersion=$BaselineVersion" }
    $versionOption = "-p:Version=$Version"
    Invoke-DotNet restore LuminNet.sln --locked-mode $versionOption @baselineOptions
    Invoke-DotNet build LuminNet.sln -c Release --no-restore -warnaserror $versionOption
    Invoke-DotNet test LuminNet.sln -c Release --no-build --no-restore
    $packOptions = @('-c', 'Release', '--no-build', '--no-restore', '-o', $packages, $versionOption, '-warnaserror')
    Invoke-DotNet pack src/LuminNet.Core/LuminNet.Core.csproj @packOptions @baselineOptions
    Invoke-DotNet pack src/LuminNet.Generator/LuminNet.Generator.csproj @packOptions

    $kcpHash = Get-Hash 'src/LuminNet.Core/libs/LuminKcp.Core.dll'
    $expectedKcpHash = (Get-Content -Raw -LiteralPath 'src/LuminNet.Core/libs/LuminKcp.Core.sha256').Trim()
    if ($kcpHash -cne $expectedKcpHash) { throw 'Vendored KCP assembly digest does not match its recorded provenance.' }
    $runtime = [IO.Compression.ZipFile]::OpenRead((Join-Path $packages "LuminNet.$Version.nupkg"))
    try {
        Assert-Entries $runtime @('NuGet.Runtime.md', 'licenses/LuminKcp.LICENSE')
        foreach ($tfm in $frameworks) {
            Assert-Entries $runtime @("lib/$tfm/LuminNet.dll", "lib/$tfm/LuminNet.xml", "lib/$tfm/LuminKcp.Core.dll")
            $stream = $runtime.GetEntry("lib/$tfm/LuminKcp.Core.dll").Open()
            try {
                $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)).ToLowerInvariant()
                if ($hash -cne $kcpHash) { throw "KCP payload differs for $tfm." }
            } finally { $stream.Dispose() }
        }
    } finally { $runtime.Dispose() }

    $tooling = [IO.Compression.ZipFile]::OpenRead((Join-Path $packages "LuminNet.Generator.$Version.nupkg"))
    try {
        Assert-Entries $tooling @('NuGet.Generator.md', 'analyzers/dotnet/cs/LuminNet.Generator.dll', 'analyzers/dotnet/cs/LuminNet.CodeFixes.dll')
        $libraries = @($tooling.Entries | Where-Object { $_.FullName -match '^(lib|ref)/|(^|/)Microsoft\.CodeAnalysis.*\.dll$' })
        if ($libraries.Count -ne 0) { throw 'Tooling package contains unexpected compile or runtime assets.' }
    } finally { $tooling.Dispose() }

    $runtimeSymbols = [IO.Compression.ZipFile]::OpenRead((Join-Path $packages "LuminNet.$Version.snupkg"))
    try { Assert-SourceLink $runtimeSymbols @($frameworks | ForEach-Object { "lib/$_/LuminNet.pdb" }) $commit }
    finally { $runtimeSymbols.Dispose() }
    $toolingSymbols = [IO.Compression.ZipFile]::OpenRead((Join-Path $packages "LuminNet.Generator.$Version.snupkg"))
    try { Assert-SourceLink $toolingSymbols @('analyzers/dotnet/cs/LuminNet.Generator.pdb', 'analyzers/dotnet/cs/LuminNet.CodeFixes.pdb') $commit }
    finally { $toolingSymbols.Dispose() }

    $consumer = Join-Path $destination 'consumer'
    [IO.Directory]::CreateDirectory($consumer) | Out-Null
    Copy-Item -LiteralPath @('tests/LuminNet.Tests.PackageConsumer/LuminNet.Tests.PackageConsumer.csproj', 'tests/LuminNet.Tests.PackageConsumer/Program.cs',
        'tests/LuminNet.Tests.PackageConsumer/StandardApi.cs', 'global.json') -Destination $consumer
    $localSource = [Security.SecurityElement]::Escape($packages)
    @"
<configuration>
  <packageSources><clear /><add key="candidate" value="$localSource" /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources>
  <packageSourceMapping>
    <packageSource key="candidate"><package pattern="LuminNet" /><package pattern="LuminNet.Generator" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
  <auditSources><clear /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></auditSources>
</configuration>
"@ | Set-Content -LiteralPath (Join-Path $consumer 'NuGet.Config') -Encoding utf8

    Push-Location $consumer
    try {
        $consumerOptions = @('-p:UseCandidatePackages=true', "-p:CandidateVersion=$Version", "-p:SerializerVersion=$serializerVersion",
            '-p:ImportDirectoryBuildProps=false', '-p:ImportDirectoryBuildTargets=false')
        Invoke-DotNet restore --configfile NuGet.Config --packages (Join-Path $consumer '.packages') '-p:NuGetAuditMode=all' @consumerOptions
        Invoke-DotNet build -c Release --no-restore @consumerOptions
        foreach ($tfm in $frameworks | Where-Object { $_ -ne 'netstandard2.1' }) {
            Invoke-DotNet "bin/Release/$tfm/LuminNet.Tests.PackageConsumer.dll"
        }
        $diagnosticBuild = & dotnet build -c Release --no-restore -f net11.0 '-p:DefineConstants=VERIFY_DIAGNOSTIC' @consumerOptions
        if ($LASTEXITCODE -eq 0 -or !($diagnosticBuild -match '\bLUMIN003\b')) {
            throw "Installed generator did not report LUMIN003 on the negative fixture.$([Environment]::NewLine)$diagnosticBuild"
        }
    } finally { Pop-Location }

    $sha = [ordered]@{}
    foreach ($id in $ids) {
        foreach ($extension in 'nupkg', 'snupkg') {
            $name = "$id.$Version.$extension"
            $sha[$name] = Get-Hash (Join-Path $packages $name)
        }
    }
    @($sha.GetEnumerator() | ForEach-Object { "$($_.Value)  $($_.Key)" }) |
        Set-Content -LiteralPath (Join-Path $destination 'SHA256SUMS') -Encoding ascii
    [ordered]@{
        version = $Version
        commit = $commit
        dirty = $dirty
        sdk = (& dotnet --version).Trim()
        installationChecked = $true
        sourceLinkChecked = $true
        packageValidationBaseline = $BaselineVersion
        luminKcpSha256 = $kcpHash
        sha256 = $sha
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifestPath -Encoding utf8
    Write-Output "Validated release candidate $Version at $destination."
} finally { Pop-Location }
