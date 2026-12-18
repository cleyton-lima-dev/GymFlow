[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackagePath,
    [Parameter(Mandatory)][string]$ApprovalPath,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{64}$')][string]$ExpectedPreviousExecutableSha256,
    [switch]$RestorePrevious,
    [switch]$ApiCompatibilityConfirmed
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (![Security.Principal.WindowsPrincipal]::new($identity).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run as an authorized Windows administrator.' }

$serviceName = 'AvelriAccessAgent'
$exeName = 'GymFlow.AccessAgent.exe'
$parent = Join-Path $env:ProgramW6432 'Avelri'
$active = Join-Path $parent 'AccessAgent'
$root = Join-Path $parent '.AccessAgentUpgrade'
$journal = Join-Path $root 'upgrade.json'
$dataDirectory = Join-Path $env:ProgramData 'Avelri\AccessAgent'
$registry = "HKLM:\SYSTEM\CurrentControlSet\Services\$serviceName"
$trustRegistry = 'HKLM:\SOFTWARE\Avelri\AccessAgent'

function Assert-RegularPath([string]$Path) {
    for ($candidate = $Path; $candidate; $candidate = Split-Path -Parent $candidate) {
        $item = Get-Item -LiteralPath $candidate -Force -ErrorAction SilentlyContinue
        if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'A path involved in the upgrade is a reparse point.'
        }
    }
}

function Get-Sha([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash }

function Read-ApprovedRelease {
    $path = (Get-Item -LiteralPath $ApprovalPath).FullName
    if ([IO.Path]::GetExtension($path) -ine '.psd1') { throw 'Use a signed PowerShell data file for the release approval.' }
    $pin = Get-ItemPropertyValue -LiteralPath $trustRegistry -Name 'UpgradeSignerCertificateSha256'
    if ($pin -cnotmatch '^[0-9A-F]{64}$') { throw 'An approved release signer must be pinned on this machine.' }
    $file = [IO.File]::Open($path, 'Open', 'Read', 'Read')
    try {
        $signature = Get-AuthenticodeSignature -LiteralPath $path
        if ($signature.Status -ne 'Valid' -or !$signature.SignerCertificate) {
            throw 'The release approval has no valid Authenticode signature.'
        }
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $certificateHash = [BitConverter]::ToString($sha.ComputeHash($signature.SignerCertificate.RawData)).Replace('-', '') }
        finally { $sha.Dispose() }
        if ($certificateHash -cne $pin) { throw 'The release approval signer differs from the machine pin.' }
        $release = Import-PowerShellDataFile -LiteralPath $path
        if ($release.Count -ne 5 -or $release.Product -cne 'Avelri.AccessAgent.Upgrade.v1' -or
            $release.Sequence -isnot [int] -or $release.Sequence -lt 1 -or
            $release.PackageSha256 -cnotmatch '^[0-9A-F]{64}$' -or
            $release.SourceCommit -cnotmatch '^[0-9a-f]{40}$' -or
            $release.SourceTree -cnotmatch '^[0-9a-f]{40}$') { throw 'Invalid signed release approval metadata.' }
        return $release
    }
    finally { $file.Dispose() }
}

$approvedRelease = Read-ApprovedRelease
$ExpectedPackageSha256 = $approvedRelease.PackageSha256
$SourceCommit = $approvedRelease.SourceCommit
$SourceTree = $approvedRelease.SourceTree
$ReleaseSequence = $approvedRelease.Sequence

function Set-Phase([string]$Phase) {
    $state.Phase = $Phase
    $temporary = Join-Path $root ([guid]::NewGuid().ToString('N') + '.json')
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes(($state | ConvertTo-Json -Depth 6))
    $stream = [IO.FileStream]::new($temporary, 'CreateNew', 'Write', 'None', 4096, 'WriteThrough')
    try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
    if ([IO.File]::Exists($journal)) { [IO.File]::Replace($temporary, $journal, [NullString]::Value) }
    else { [IO.File]::Move($temporary, $journal) }
}

function Set-Startup([string]$Mode) {
    & "$env:SystemRoot\System32\sc.exe" config $serviceName start= $Mode | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not change the AccessAgent service startup mode.' }
}

function Get-AgentService {
    Get-CimInstance -ClassName Win32_Service -Filter "Name='$serviceName'"
}

function Set-ServiceImagePath([string]$ImagePath) {
    $result = Invoke-CimMethod -InputObject (Get-AgentService) -MethodName Change -Arguments @{ PathName = $ImagePath }
    if ($result.ReturnValue -ne 0) { throw 'Could not set the service image path.' }
}

function Complete-Finalization {
    $restoring = $state.Phase -eq 'FinalizingRestore'
    $current = Get-AgentService
    if (!$current -or $current.PathName -cne $state.OriginalImagePath -or
        $current.PathName.Trim('"') -ine $expectedPath -or
        $current.StartName -ine 'NT AUTHORITY\LocalService') {
        throw 'Service identity or ImagePath differs from the finalization record.'
    }

    if ($restoring) {
        Assert-Inventory $active $state.Previous
        if ((Get-Sha $expectedPath) -ine $state.PreviousHash) {
            throw 'Previous executable identity differs from the finalization record.'
        }
    }
    else {
        Assert-Inventory $active $state.Next
        $assembly = Get-Item -LiteralPath (Join-Path $active 'GymFlow.AccessAgent.dll')
        if (!$assembly.VersionInfo.ProductVersion.EndsWith("+$SourceCommit", [StringComparison]::Ordinal)) {
            throw 'Active assembly identity differs from the approved release.'
        }
        if ($state.WasRunning -and !$ApiCompatibilityConfirmed) {
            throw 'Confirm API compatibility before an upgrade that will resume the running service.'
        }
    }

    Restore-ServiceState
    Restore-StartupMode
    $terminal = if ($restoring) { 'Restored' } else { 'Completed' }
    Set-Phase $terminal
    "ACCESS_AGENT_UPGRADE=$terminal"
}

function Stop-ForUpgrade {
    Set-Startup 'disabled'
    $record = Get-AgentService
    $process = if ($record.ProcessId) { Get-Process -Id $record.ProcessId -ErrorAction SilentlyContinue }
    $controller = Get-Service -Name $serviceName
    try {
        if (@($controller.DependentServices | Where-Object Status -ne 'Stopped').Count) {
            throw 'Other running services depend on the AccessAgent.'
        }
        if ($controller.Status -ne 'Stopped' -and $controller.Status -ne 'StopPending') { $controller.Stop() }
        $controller.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
        if ($process -and !$process.WaitForExit(30000)) { throw 'The AccessAgent process is still running.' }
        $stopped = Get-AgentService
        if ($stopped.State -ne 'Stopped' -or $stopped.ProcessId -ne 0) { throw 'Service shutdown unconfirmed.' }
    }
    finally { if ($process) { $process.Dispose() }; $controller.Dispose() }
}

function Restore-ServiceState {
    if ($state.WasRunning) {
        Set-Startup 'demand'
        $controller = Get-Service -Name $serviceName
        try {
            if ($controller.Status -ne 'Running') { $controller.Start(); $controller.WaitForStatus('Running', [TimeSpan]::FromSeconds(30)) }
            if ((Get-AgentService).ProcessId -eq 0) { throw 'AccessAgent started without a stable service process.' }
        }
        finally { $controller.Dispose() }
    }
}

function Restore-StartupMode {
    $mode = switch ([int]$state.Start) {
        2 { if ($state.Delayed) { 'delayed-auto' } else { 'auto' } }
        3 { 'demand' }
        4 { 'disabled' }
        default { throw 'Unsupported original service startup mode.' }
    }
    Set-Startup $mode
}

function Get-SafeRelativePath([string]$Name) {
    $normalized = $Name.Replace('\', '/')
    foreach ($part in $normalized.Split('/')) {
        if ($part -notmatch '^[\w+.-]+$' -or $part.EndsWith('.') -or
            $part -match '^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|$)') {
            throw 'The package contains an unsafe path.'
        }
    }
    return $normalized
}

function New-VerifiedStage([string]$Destination) {
    Import-Module (Join-Path $PSScriptRoot '../desktop-installer/AccessAgentBundleMetadata.psm1') -Force
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    # Hold the same stream open for the outer hash and archive validation.
    $inputFile = [IO.File]::Open($PackagePath, 'Open', 'Read', 'Read')
    try {
        $digest = [Security.Cryptography.SHA256]::Create()
        try { $outerHash = [BitConverter]::ToString($digest.ComputeHash($inputFile)).Replace('-', '') }
        finally { $digest.Dispose() }
        if ($outerHash -ine $ExpectedPackageSha256) { throw 'The approved package hash does not match.' }
        $inputFile.Position = 0
        $zip = [IO.Compression.ZipArchive]::new($inputFile, 'Read', $true)
        try {
            $null = Assert-AvelriAccessAgentBuildIdentity -Archive $zip -SourceCommit $SourceCommit -SourceTree $SourceTree
            $index = @{}
            foreach ($entry in $zip.Entries) {
                $name = Get-SafeRelativePath $entry.FullName
                if ($index.ContainsKey($name)) { throw 'The ZIP contains a duplicate path.' }
                $index.Add($name, $entry)
            }
            $manifest = $index['SHA256SUMS.txt']
            if ($null -eq $manifest) { throw 'The package lacks its hash manifest.' }
            $reader = [IO.StreamReader]::new($manifest.Open())
            try { $lines = $reader.ReadToEnd() -split "\r?\n" } finally { $reader.Dispose() }
            $files = @{}
            foreach ($line in $lines) {
                if (!$line) { continue }
                if ($line -notmatch '^([0-9A-Fa-f]{64}) {2}(.+)$') { throw 'Invalid manifest record.' }
                $hash = $Matches[1]
                $name = Get-SafeRelativePath $Matches[2]
                if ($name -ieq 'SHA256SUMS.txt' -or !$index.ContainsKey($name) -or $files.ContainsKey($name)) {
                    throw 'The ZIP and its manifest do not correspond.'
                }
                $files.Add($name, $hash)
            }
            if ($files.Count + 1 -ne $index.Count) { throw 'The package contains unmanifested files.' }

            [void][IO.Directory]::CreateDirectory($Destination)
            Copy-AclIfDifferent $active $Destination
            foreach ($name in $files.Keys) {
                $target = Join-Path $Destination $name
                [void][IO.Directory]::CreateDirectory((Split-Path -Parent $target))
                [IO.Compression.ZipFileExtensions]::ExtractToFile($index[$name], $target)
                if ((Get-Sha $target) -ine $files[$name]) { throw 'A package member failed SHA-256 validation.' }
                if ($name -match '(^|/)appsettings(\.[^/]+)?\.json$|(^|/)(BUILD-INFO\.txt|ON-SITE-INSTALLATION\.md)$|\.(ps1|cmd)$') {
                    [IO.File]::Delete($target)
                }
            }
        }
        finally { $zip.Dispose() }
    }
    finally { $inputFile.Dispose() }

    $version = (Get-Item -LiteralPath (Join-Path $Destination 'GymFlow.AccessAgent.dll')).VersionInfo.ProductVersion
    if (!$version.EndsWith("+$SourceCommit", [StringComparison]::Ordinal)) { throw 'Compiled identity differs from approved commit.' }
}

function Get-FileInventory([string]$Directory) {
    $prefix = $Directory.TrimEnd('\') + '\'
    $entries = @(Get-ChildItem -LiteralPath $Directory -Recurse -Force)
    $entries | ForEach-Object {
        if ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected reparse point in the binary directory.' }
        [pscustomobject]@{
            Path = $_.FullName.Substring($prefix.Length)
            Hash = if (!$_.PSIsContainer) { Get-Sha $_.FullName } else { $null }
            Acl = (Get-Acl -LiteralPath $_.FullName).Sddl
        }
    }
}

function Copy-AclIfDifferent([string]$Source, [string]$Destination) {
    $originalAcl = Get-Acl -LiteralPath $Source
    if ((Get-Acl -LiteralPath $Destination).Sddl -cne $originalAcl.Sddl) {
        Set-Acl -LiteralPath $Destination -AclObject $originalAcl
    }
    if ((Get-Acl -LiteralPath $Destination).Sddl -cne $originalAcl.Sddl) {
        throw 'Unable to preserve the installation ACL during preparation.'
    }
}

function Assert-Inventory([string]$Directory, $Expected) {
    $actual = @(Get-FileInventory $Directory | Sort-Object Path)
    if (($actual | ConvertTo-Json -Depth 4 -Compress) -cne
        (@($Expected | Sort-Object Path) | ConvertTo-Json -Depth 4 -Compress)) {
        throw 'Installed files or ACLs differ from the durable upgrade record.'
    }
    if ((Get-Acl -LiteralPath $Directory).Sddl -cne $state.DirectoryAcl) { throw 'Installation directory ACL changed.' }
}

Assert-RegularPath $root
Assert-RegularPath $active
if (!(Test-Path -LiteralPath $root -PathType Container)) {
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in @('S-1-5-18', 'S-1-5-32-544')) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new($sid), 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    # The parent is the protected Program Files installation root.
    [void][IO.Directory]::CreateDirectory($root)
    Set-Acl -LiteralPath $root -AclObject $acl
}

foreach ($path in @($journal, $dataDirectory, (Join-Path $root 'upgrade.lock'))) { Assert-RegularPath $path }
$lock = [IO.File]::Open((Join-Path $root 'upgrade.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    $svc = Get-AgentService
    $expectedPath = Join-Path $active $exeName
    $previousJournal = if ([IO.File]::Exists($journal)) { Get-Content -Raw -LiteralPath $journal | ConvertFrom-Json }
    $normalImagePath = '"' + $expectedPath + '"'
    $recordedProbePath = if ($previousJournal -and $previousJournal.PSObject.Properties['ProbeNonce'] -and
        $previousJournal.ProbeNonce -cmatch '^[0-9a-f]{32}$') {
        $normalImagePath + ' --upgrade-readiness ' + $previousJournal.ProbeNonce
    }
    if (!$svc -or ($svc.PathName.Trim('"') -ine $expectedPath -and $svc.PathName -cne $recordedProbePath) -or
        $svc.StartName -ine 'NT AUTHORITY\LocalService') {
        throw 'The service does not match a supported installation or has arguments.'
    }
    $settings = Get-ItemProperty -LiteralPath $registry
    $overridePattern = '^(DOTNET_|ASPNETCORE_|OfflineStore__|Devices__|AvelriApi__|ControlPlane__)'
    $machineEnvironment = [Environment]::GetEnvironmentVariables('Machine')
    if ($settings.PSObject.Properties['Environment'] -or
        @($machineEnvironment.Keys | Where-Object { $_ -match $overridePattern }).Count -or
        @(Get-ChildItem Env: | Where-Object { $_.Name -match '^(DOTNET_ENVIRONMENT|ASPNETCORE_ENVIRONMENT|OfflineStore__|Devices__|AvelriApi__|ControlPlane__)' }).Count) {
        throw 'Configuration overrides require an independently reviewed upgrade procedure.'
    }

    if ($previousJournal -and $previousJournal.PackageHash -ine $ExpectedPackageSha256 -and
        $previousJournal.Phase -in @('Completed','Restored') -and !$RestorePrevious) {
        if (!$previousJournal.PSObject.Properties['Sequence'] -or $ReleaseSequence -le $previousJournal.Sequence) {
            throw 'The approved release sequence must advance.'
        }
        $receipt = Join-Path $root ('release-' + [int]$previousJournal.Sequence + '.json')
        Assert-RegularPath $receipt
        if (![IO.File]::Exists($receipt)) { [IO.File]::Copy($journal, $receipt) }
        $previousJournal = $null
    }
    $history = @(Get-ChildItem -LiteralPath $root -Filter 'release-*.json' -File | ForEach-Object {
        Assert-RegularPath $_.FullName
        Get-Content -LiteralPath $_.FullName -Raw | ConvertFrom-Json
    })
    if (!$previousJournal -and @($history | Where-Object {
        $_.Sequence -ge $ReleaseSequence -or $_.SourceCommit -ceq $SourceCommit -or $_.PackageHash -ieq $ExpectedPackageSha256
    }).Count) { throw 'The package is older than, or already present in, the protected release history.' }

    if ($previousJournal) {
        $state = $previousJournal
        if (!$state.PSObject.Properties['Sequence'] -or $state.Sequence -ne $ReleaseSequence -or
            $state.SourceCommit -cne $SourceCommit -or $state.SourceTree -cne $SourceTree -or
            $state.PackageHash -ine $ExpectedPackageSha256 -or $state.PreviousHash -ine $ExpectedPreviousExecutableSha256 -or
            $state.StageName -cnotmatch '^\.AccessAgentUpgrade-stage-[0-9a-f]{32}$') { throw 'Upgrade journal or requested package differs.' }
        $stage = Join-Path $parent $state.StageName
        Assert-RegularPath $stage
    }
    else {
        if ($RestorePrevious) { throw 'No upgrade has been prepared.' }
        if ($svc.State -notin @('Running', 'Stopped') -or $settings.Start -notin @(2, 3, 4) -or
            ($svc.State -eq 'Running' -and $settings.Start -eq 4) -or
            (Get-Sha $expectedPath) -ine $ExpectedPreviousExecutableSha256) {
            throw 'Unexpected previous binary, startup state, or retained directory.'
        }
        if ($svc.State -eq 'Running' -and !$ApiCompatibilityConfirmed) {
            throw 'Confirm API compatibility before an upgrade that will resume the running service.'
        }
        $stageName = '.AccessAgentUpgrade-stage-' + [guid]::NewGuid().ToString('N')
        $stage = Join-Path $parent $stageName
        New-VerifiedStage $stage
        $before = @(Get-FileInventory $active)
        if ($before.Path -notcontains 'appsettings.json') { throw 'Installed appsettings.json is missing.' }
        if (@($before | Where-Object { $_.Path -like '*\appsettings*.json' -or $_.Path -like 'appsettings.Development.json' }).Count) {
            throw 'Unexpected installed configuration layout.'
        }
        foreach ($file in ($before | Sort-Object { ($_.Path -split '\\').Count })) {
            $target = Join-Path $stage $file.Path
            if ($file.Path -match '^appsettings(\.[^\\]+)?\.json$') {
                Copy-Item -LiteralPath (Join-Path $active $file.Path) -Destination $target
            }
            if (Test-Path -LiteralPath $target) {
                Copy-AclIfDifferent (Join-Path $active $file.Path) $target
            }
        }
        Copy-AclIfDifferent $active $stage
        $state = [pscustomobject]@{
            Phase = ''; SourceCommit = $SourceCommit; SourceTree = $SourceTree; PackageHash = $ExpectedPackageSha256
            PreviousHash = $ExpectedPreviousExecutableSha256; StageName = $stageName; Start = $settings.Start
            Sequence = $ReleaseSequence; ProbeNonce = ''; OriginalImagePath = $svc.PathName
            Delayed = $settings.PSObject.Properties['DelayedAutoStart'] -and $settings.DelayedAutoStart -eq 1
            WasRunning = $svc.State -eq 'Running'; DirectoryAcl = (Get-Acl -LiteralPath $active).Sddl
            Previous = $before; Next = @(Get-FileInventory $stage)
        }
        Set-Phase 'Prepared'
    }

    $old = $stage + '.previous'
    $discarded = $stage + '.withdrawn'
    foreach ($path in @($old, $discarded)) { Assert-RegularPath $path }
    if ($state.Phase -in @('Completed', 'Restored')) {
        if ($RestorePrevious -and $state.Phase -eq 'Completed') { throw 'Downgrade is blocked after possible SQLite access.' }
        "ACCESS_AGENT_UPGRADE=$($state.Phase)"
        return
    }

    if ($state.Phase -in @('FinalizingUpgrade', 'FinalizingRestore')) {
        if ($RestorePrevious -and $state.Phase -eq 'FinalizingUpgrade') {
            throw 'Downgrade is blocked after possible SQLite access.'
        }
        Complete-Finalization
        return
    }

    if ($RestorePrevious -or $state.Phase -eq 'Restoring') {
        if ($state.Phase -notin @('Prepared', 'Switching', 'Restoring')) { throw 'Downgrade is blocked after possible SQLite access.' }
        Stop-ForUpgrade
        Set-Phase 'Restoring'
        if ([IO.Directory]::Exists($old)) {
            Assert-Inventory $old $state.Previous
            if ([IO.Directory]::Exists($active)) {
                Assert-Inventory $active $state.Next
                [IO.Directory]::Move($active, $discarded)
            }
            [IO.Directory]::Move($old, $active)
        }
        Set-Phase 'FinalizingRestore'
        Complete-Finalization
        return
    }

    if ($state.Phase -notin @('Prepared', 'Switching', 'Boundary', 'Starting')) { throw 'Unknown upgrade journal phase.' }
    if ($state.WasRunning -and !$ApiCompatibilityConfirmed) {
        throw 'Confirm API compatibility before an upgrade that will resume the running service.'
    }
    Stop-ForUpgrade
    if ($state.Phase -eq 'Prepared') {
        Assert-Inventory $active $state.Previous
        Assert-Inventory $stage $state.Next
        Set-Phase 'Switching'
    }
    if ($state.Phase -eq 'Switching') {
        if (![IO.Directory]::Exists($old)) {
            Assert-Inventory $active $state.Previous
            [IO.Directory]::Move($active, $old)
        }
        Assert-Inventory $old $state.Previous
        if (![IO.Directory]::Exists($active)) {
            Assert-Inventory $stage $state.Next
            [IO.Directory]::Move($stage, $active)
        }
    }
    Assert-Inventory $active $state.Next
    Assert-Inventory $old $state.Previous

    # Even the read-only probe may open SQLite/WAL. Record the irreversible boundary first.
    Set-Phase 'Boundary'
    $state.ProbeNonce = [guid]::NewGuid().ToString('N')
    Set-Phase 'Boundary'
    $receiptPath = Join-Path $dataDirectory ("upgrade-readiness-" + $state.ProbeNonce + '.json')
    Assert-RegularPath $receiptPath
    try {
        Set-ServiceImagePath ($normalImagePath + ' --upgrade-readiness ' + $state.ProbeNonce)
        Set-Startup 'demand'
        $controller = Get-Service -Name $serviceName
        try { $controller.Start() } finally { $controller.Dispose() }
        $deadline = [Diagnostics.Stopwatch]::StartNew()
        $ready = $false
        $probeStartDisabled = $false
        do {
            $probeService = Get-AgentService
            if ($probeService.State -eq 'Running' -and !$probeStartDisabled) {
                Set-Startup 'disabled'
                $probeStartDisabled = $true
            }
            if ($probeService.State -eq 'Stopped') { throw 'The LocalService readiness probe stopped.' }
            if ([IO.File]::Exists($receiptPath)) {
                $receipt = try { Get-Content -Raw -LiteralPath $receiptPath | ConvertFrom-Json } catch { $null }
                if ($receipt -and $receipt.Nonce -ceq $state.ProbeNonce -and
                    $receipt.ProcessId -eq $probeService.ProcessId -and $probeService.State -eq 'Running') {
                    $ready = $true
                    break
                }
            }
            Start-Sleep -Milliseconds 200
        } while ($deadline.Elapsed.TotalSeconds -lt 25)
        if (!$ready) { throw 'The LocalService readiness probe did not pass.' }
        'ACCESS_AGENT_LOCAL_SERVICE_READINESS=PASS'
    }
    finally {
        Stop-ForUpgrade
        Set-ServiceImagePath $state.OriginalImagePath
        if ([IO.File]::Exists($receiptPath)) { [IO.File]::Delete($receiptPath) }
    }
    Set-Phase 'FinalizingUpgrade'
    Complete-Finalization
}
finally { $lock.Dispose() }
