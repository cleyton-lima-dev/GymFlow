[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$LocalFeed,
    [Parameter(Mandatory)][string]$PublicRootPath,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{64}$')][string]$ExpectedRootSha256,
    [Parameter(Mandatory)][string]$DesktopPublicKeyPath,
    [Parameter(Mandatory)][string]$InitialPolicyPath,
    [Parameter(Mandatory)][string]$OutputPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$project = Join-Path $repo 'src/GymFlow.AccessAgent.UpgradeVerifier/GymFlow.AccessAgent.UpgradeVerifier.csproj'
$feed = (Get-Item -LiteralPath $LocalFeed).FullName
$releaseRoot = (Get-Item -LiteralPath $PublicRootPath).FullName
$policy = (Get-Item -LiteralPath $InitialPolicyPath).FullName
if ((Get-Item -LiteralPath $releaseRoot).Length -ne 32 -or
    (Get-FileHash -LiteralPath $releaseRoot).Hash -ine $ExpectedRootSha256) { throw 'The approved root pin does not match.' }

$output = [IO.Path]::GetFullPath($OutputPath)
if (Test-Path -LiteralPath $output) { throw 'Choose a new trust-bundle output directory.' }
New-Item -ItemType Directory -Path $output | Out-Null
$publish = Join-Path $output 'trust'
$cache = Join-Path $output 'packages'
$env:NUGET_PACKAGES = $cache
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$runtime = '10.0.16'
@{sdk=@{version='10.0.402';rollForward='disable'}} | ConvertTo-Json | Set-Content (Join-Path $output 'global.json') -Encoding ascii
$bouncy = Join-Path $feed 'BouncyCastle.Cryptography.2.7.0.nupkg'
if ((Get-FileHash -LiteralPath $bouncy).Hash -cne 'F091FFCCAB4D03993E660BACE277659A79DEE0972F54D7F1F4BD46D680966241') {
    throw 'The Bouncy Castle archive differs from the reviewed package.'
}

Push-Location $output
try {
    dotnet restore $project --locked-mode --source $feed -r win-x64 -p:SelfContained=true "-p:RuntimeFrameworkVersion=$runtime" -p:NuGetAudit=false
    if ($LASTEXITCODE) { throw 'Trust verifier locked offline restore failed.' }
    dotnet publish $project --no-restore -c Release -r win-x64 --self-contained true "-p:RuntimeFrameworkVersion=$runtime" -o $publish
    if ($LASTEXITCODE) { throw 'Trust verifier publish failed.' }
}
finally { Pop-Location }

Copy-Item -LiteralPath $releaseRoot -Destination (Join-Path $publish 'root.pub')
Copy-Item -LiteralPath $DesktopPublicKeyPath -Destination (Join-Path $publish 'desktop-key.pub')
Copy-Item -LiteralPath $policy -Destination (Join-Path $publish 'policy.json')
foreach ($script in @(
    'scripts/access-agent/Upgrade-AccessAgent.ps1',
    'scripts/access-agent/AccessAgentUpgradeTrust.psm1',
    'scripts/desktop-installer/AccessAgentBundleMetadata.psm1'
)) {
    $destination = Join-Path $publish $script
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $destination))
    Copy-Item -LiteralPath (Join-Path $repo $script) -Destination $destination
}

$licenses = Join-Path $publish 'licenses'
New-Item -ItemType Directory $licenses | Out-Null
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($bouncy)
try {
    [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry('LICENSE.md'), (Join-Path $licenses 'BouncyCastle-LICENSE.md'))
}
finally { $zip.Dispose() }
$runtimePackage = Join-Path $cache "microsoft.netcore.app.runtime.win-x64/$runtime"
Copy-Item -LiteralPath (Join-Path $runtimePackage 'LICENSE.TXT') -Destination (Join-Path $licenses 'DotNet-LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $runtimePackage 'THIRD-PARTY-NOTICES.TXT') -Destination (Join-Path $licenses 'DotNet-THIRD-PARTY-NOTICES.txt')
Copy-Item -LiteralPath (Join-Path $repo 'docs/distribution/AccessAgent-Upgrade-Trust.md') -Destination $licenses
& (Join-Path $publish 'GymFlow.AccessAgent.UpgradeVerifier.exe') inspect
if ($LASTEXITCODE) { throw 'The initial policy failed root signature verification.' }

$files = @(Get-ChildItem -LiteralPath $publish -Recurse -File | Sort-Object FullName | ForEach-Object {
    [ordered]@{ path=$_.FullName.Substring($publish.Length + 1).Replace('\','/'); bytes=$_.Length; sha256=(Get-FileHash -LiteralPath $_.FullName).Hash }
})
[ordered]@{
    runtime = "Microsoft.NETCore.App $runtime win-x64 self-contained"
    directDependency = 'BouncyCastle.Cryptography 2.7.0'
    lockSha256 = (Get-FileHash -LiteralPath (Join-Path (Split-Path $project) 'packages.lock.json')).Hash
    rootSha256 = $ExpectedRootSha256.ToUpperInvariant()
    files = $files
} | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $publish 'trust-inventory.json') -Encoding utf8

$archive = Join-Path $output 'Avelri-AccessAgent-Trust.zip'
[IO.Compression.ZipFile]::CreateFromDirectory($publish,$archive)
"TRUST_ARCHIVE=$archive"
"TRUST_ARCHIVE_SHA256=$((Get-FileHash -LiteralPath $archive).Hash)"
