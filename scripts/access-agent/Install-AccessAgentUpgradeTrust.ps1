[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$TrustArchivePath,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{64}$')][string]$ExpectedTrustArchiveSha256
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (![Security.Principal.WindowsPrincipal]::new($identity).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Administrator approval is required.' }

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

if (![Environment]::Is64BitProcess) { throw 'The AccessAgent trust bootstrap requires 64-bit PowerShell.' }
$parent = Get-Item -LiteralPath ([Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles))
if ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Program Files is a reparse point.' }
$destination = Join-Path $parent.FullName 'AvelriAccessAgentUpgradeTrust'
# On installations with trust already present the pinned archive is still authenticated and
# its helper validates the live trust. Policy and root replacement are separate operations.
$archiveFile = [IO.File]::Open($TrustArchivePath,'Open','Read','Read')
try {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $actual = [BitConverter]::ToString($sha.ComputeHash($archiveFile)).Replace('-','') }
    finally { $sha.Dispose() }
    if ($actual -ine $ExpectedTrustArchiveSha256) { throw 'The embedded trust archive hash differs.' }
    $archiveFile.Position = 0
    $zip = [IO.Compression.ZipArchive]::new($archiveFile,'Read',$true)
    try {
        $stage = Join-Path $parent.FullName ('.AvelriUpgradeTrust-' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $stage | Out-Null
        try {
            $access = [Security.AccessControl.DirectorySecurity]::new()
            $access.SetAccessRuleProtection($true,$false)
            $admins = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
            $access.SetOwner($admins)
            foreach ($sid in @($admins,[Security.Principal.SecurityIdentifier]::new('S-1-5-18'))) {
                $access.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
                    $sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
            }
            Set-Acl -LiteralPath $stage -AclObject $access
            [IO.Compression.ZipFileExtensions]::ExtractToDirectory($zip,$stage)
            foreach ($item in Get-ChildItem -LiteralPath $stage -Recurse -Force) {
                $acl = Get-Acl -LiteralPath $item.FullName
                $acl.SetOwner($admins)
                Set-Acl -LiteralPath $item.FullName -AclObject $acl
            }
            Import-Module (Join-Path $stage 'scripts\access-agent\AccessAgentUpgradeTrust.psm1') -Force
            $null = Invoke-AvelriUpgradeVerifier $stage @('inspect')
            if (Test-Path -LiteralPath $destination) {
                Assert-AvelriProtectedTrustDirectory $destination
                foreach ($name in @('root.pub', 'desktop-key.pub')) {
                    $approvedKey = Get-FileHash -LiteralPath (Join-Path $stage $name) -Algorithm SHA256
                    $installedKey = Get-FileHash -LiteralPath (Join-Path $destination $name) -Algorithm SHA256
                    if ($installedKey.Hash -cne $approvedKey.Hash) {
                        throw "Installed trust identity differs from the approved bundle ($name)."
                    }
                }
                $null = Invoke-AvelriUpgradeVerifier $destination @('inspect')
                'ACCESS_AGENT_TRUST=EXISTING_PRESERVED'
                return
            }

            [IO.Directory]::Move($stage,$destination)
            'ACCESS_AGENT_TRUST=PROVISIONED'
        }
        finally {
            if ([IO.Directory]::Exists($stage)) {
                $item = Get-Item -LiteralPath $stage -Force
                if ($item.Parent.FullName -ine $parent.FullName -or $item.Name -notmatch '^\.AvelriUpgradeTrust-[0-9a-f]{32}$' -or
                    ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected bootstrap cleanup path.' }
                [IO.Directory]::Delete($item.FullName,$true)
            }
        }
    }
    finally { $zip.Dispose() }
}
finally { $archiveFile.Dispose() }
