[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[0-9a-f]{40}$')]
    [string]$SourceCommit,
    [ValidateSet('win-x64')]
    [string]$Runtime = 'win-x64',
    [ValidateSet('Release')]
    [string]$Configuration = 'Release',
    [Parameter(Mandatory = $true)]
    [string]$OutputPath,
    [Parameter(Mandatory = $true)]
    [string]$LocalPackageSource,
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^10\.0\.\d+$')]
    [string]$SdkVersion,
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^10\.0\.\d+$')]
    [string]$RuntimeFrameworkVersion
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$sourceTree = (& git -C $repoRoot rev-parse --verify ($SourceCommit + '^{tree}')).Trim()
if ($LASTEXITCODE -ne 0 -or (git -C $repoRoot rev-parse --verify ($SourceCommit + '^{commit}')) -cne $SourceCommit) {
    throw 'The pinned AccessAgent source commit is unavailable.'
}
$feed = Get-Item -LiteralPath $LocalPackageSource
if (!$feed.PSIsContainer) { throw 'A local NuGet cache directory is required.' }
$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$output = [IO.Path]::GetFullPath($OutputPath)
$archive = $output + '.zip'
$evidence = $output + '-evidence'
foreach ($target in @($output, $archive, $evidence)) {
    if (Test-Path -LiteralPath $target) { throw "Refusing to overwrite an existing Agent output: $target" }
}
New-Item -ItemType Directory -Path $evidence | Out-Null
$sourceZip = Join-Path $evidence 'agent-source.zip'
$source = Join-Path $evidence 'source'
& git -C $repoRoot archive --format=zip --output=$sourceZip $SourceCommit src/GymFlow.AccessAgent scripts/access-agent docs/distribution/access-agent-77ae94a
if ($LASTEXITCODE -ne 0) { throw 'Could not export the pinned Agent source.' }
Expand-Archive -LiteralPath $sourceZip -DestinationPath $source
$project = Join-Path $source 'src/GymFlow.AccessAgent/GymFlow.AccessAgent.csproj'
$nugetConfig = Join-Path $evidence 'NuGet.Config'
$escapedFeed = [Security.SecurityElement]::Escape($feed.FullName)
[IO.File]::WriteAllText($nugetConfig, "<configuration><packageSources><clear/><add key='local' value='$escapedFeed'/></packageSources></configuration>")
@{sdk = @{version = $SdkVersion; rollForward = 'disable'; allowPrerelease = $false}} |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $source 'global.json') -Encoding utf8
Push-Location $source
try {
    $actualSdk = & $dotnet --version
    if ($LASTEXITCODE -ne 0 -or $actualSdk -cne $SdkVersion) { throw 'The pinned .NET SDK was not selected.' }
    $framework = & $dotnet msbuild $project -nologo -getProperty:TargetFramework
    if ($LASTEXITCODE -ne 0 -or $framework -cne 'net10.0-windows') { throw 'The Agent project target is not net10.0-windows.' }

    $restoreArgs = @('restore', $project, '-r', $Runtime, '--configfile', $nugetConfig,
        '-p:NuGetAudit=false', '-p:SelfContained=true', "-p:RuntimeFrameworkVersion=$RuntimeFrameworkVersion",
        '-p:RestorePackagesWithLockFile=true')
    $publishArgs = @('publish', $project, '-c', $Configuration, '-r', $Runtime, '--self-contained', 'true',
        '--no-restore', '-p:PublishSingleFile=false', '-p:DebugType=None', '-p:DebugSymbols=false',
        "-p:RuntimeFrameworkVersion=$RuntimeFrameworkVersion", "-p:SourceRevisionId=$SourceCommit", '-o', $output)
    @(('dotnet ' + ($restoreArgs -join ' ')), ('dotnet ' + ($publishArgs -join ' '))) |
        Set-Content -LiteralPath (Join-Path $evidence 'build-commands.txt') -Encoding utf8
    & $dotnet @restoreArgs *> (Join-Path $evidence 'restore.log')
    if ($LASTEXITCODE -ne 0) { throw "Agent restore from the local cache failed. See $evidence\restore.log." }
    & $dotnet @publishArgs *> (Join-Path $evidence 'publish.log')
    if ($LASTEXITCODE -ne 0) { throw "Agent publish failed. See $evidence\publish.log." }
    Copy-Item -LiteralPath (Join-Path (Split-Path $project) 'packages.lock.json') -Destination $evidence
}
finally { Pop-Location }

$developmentSettings = Join-Path $output 'appsettings.Development.json'
if (Test-Path -LiteralPath $developmentSettings) { Remove-Item -LiteralPath $developmentSettings }

$operationalScripts = @(
    'Install-AccessAgent.ps1', 'Install-AccessAgent.cmd',
    'Repair-AccessAgentPairing.ps1', 'Repair-AccessAgentPairing.cmd',
    'Uninstall-AccessAgent.ps1', 'Uninstall-AccessAgent.cmd'
)
foreach ($scriptName in $operationalScripts) {
    Copy-Item -LiteralPath (Join-Path $source "scripts/access-agent/$scriptName") -Destination $output
}

$assembly = Get-Item -LiteralPath (Join-Path $output 'GymFlow.AccessAgent.dll')
$fileVersion = $assembly.VersionInfo.FileVersion
$informationalVersion = $assembly.VersionInfo.ProductVersion
if ($fileVersion -notmatch '^\d+\.\d+\.\d+\.\d+$' -or
    !$informationalVersion.EndsWith("+$SourceCommit", [StringComparison]::Ordinal)) {
    throw 'The compiled Agent version does not carry the expected source commit.'
}
$settings = Get-Content -Raw -LiteralPath (Join-Path $output 'appsettings.json') | ConvertFrom-Json
if ($settings.Devices.ToletusLiteNet2.EnablePhysicalPassageConfirmation -ne $false -or
    $null -ne $settings.PSObject.Properties['AvelriApi']) {
    throw 'The packaged Agent must keep passage confirmation disabled and the API origin external.'
}

$sourceArchiveHash = (Get-FileHash -LiteralPath $sourceZip -Algorithm SHA256).Hash
$manifest = Join-Path $output 'SHA256SUMS.txt'
@(
    "SourceCommit=$SourceCommit"
    "SourceTree=$sourceTree"
    "SourceArchiveSHA256=$sourceArchiveHash"
    "SdkVersion=$SdkVersion"
    "PackagingScriptSHA256=$((Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash)"
    "TargetFramework=$framework"
    "RuntimeIdentifier=$Runtime"
    "RuntimeFrameworkVersion=$RuntimeFrameworkVersion"
    'Deployment=self-contained'
    "AssemblyFileVersion=$fileVersion"
    "AssemblyInformationalVersion=$informationalVersion"
    'ApiBaseUrl=specified at installation; not embedded'
) | Set-Content -LiteralPath (Join-Path $output 'BUILD-INFO.txt') -Encoding utf8

$lines = Get-ChildItem -LiteralPath $output -File -Recurse | Sort-Object FullName | ForEach-Object {
    $relative = $_.FullName.Substring($output.TrimEnd('\', '/').Length + 1).Replace('\', '/')
    "$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash)  $relative"
}
[IO.File]::WriteAllLines($manifest, [string[]]$lines, [Text.UTF8Encoding]::new($false))

$deps = Get-Content -Raw -LiteralPath (Join-Path $output 'GymFlow.AccessAgent.deps.json') | ConvertFrom-Json
$historicalNoticeRoot = Join-Path $source 'docs/distribution/access-agent-77ae94a'
$historicalInventoryPath = Join-Path $historicalNoticeRoot 'ACCESSAGENT-LICENSE-INVENTORY.json'
$historical = Get-Content -Raw -LiteralPath $historicalInventoryPath | ConvertFrom-Json
$dependencies = @(
    foreach ($library in $deps.libraries.PSObject.Properties) {
        if ($library.Value.type -notin @('package', 'runtimepack')) { continue }
        $id, $version = $library.Name -split '/', 2
        $id = $id -replace '^runtimepack\.', ''
        $metadata = @($historical.packages | Where-Object { $_.package -eq $id -and $_.version -eq $version }) |
            Select-Object -First 1
        [ordered]@{
            package = $id
            version = $version
            license = if ($null -ne $metadata) { $metadata.license } else { $null }
            historicalStatus = if ($null -ne $metadata) { $metadata.status } else { 'REVIEW_REQUIRED' }
        }
    }
)
[ordered]@{
    SourceCommit = $SourceCommit
    TargetFramework = $framework
    RuntimeTarget = $deps.runtimeTarget.name
    RuntimeFrameworkVersion = $RuntimeFrameworkVersion
    Deployment = 'self-contained'
    ReviewStatus = 'PRIVATE_REVIEW_NOT_COMMERCIAL_APPROVAL'
    HistoricalInventorySHA256 = (Get-FileHash -LiteralPath $historicalInventoryPath -Algorithm SHA256).Hash
    Dependencies = $dependencies
} | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $evidence 'agent-dependency-inventory.json') -Encoding utf8
Copy-Item -LiteralPath $historicalNoticeRoot -Destination (Join-Path $evidence 'historical-license-references') -Recurse

Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($output, $archive)
"ACCESS_AGENT_BUNDLE=$archive"
"ACCESS_AGENT_SHA256=$((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash)"
"ACCESS_AGENT_EVIDENCE=$evidence"
