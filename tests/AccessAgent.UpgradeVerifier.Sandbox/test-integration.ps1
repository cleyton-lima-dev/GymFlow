
$ErrorActionPreference='Stop'
if ($env:USERNAME -ne 'WDAGUtilityAccount' -or !(Test-Path 'C:\UpgradeFixture\fixture\candidate.zip') -or
    !(Test-Path 'C:\UpgradeResult')) { throw 'This harness requires its Windows Sandbox.' }
$result = 'C:\UpgradeResult'
$base = 'C:\UpgradeFixture'
$fixture = "$base\fixture"
$trustZip = "$base\prepared\Avelri-AccessAgent-Trust.zip"
$bootstrap = "$base\Install-AccessAgentUpgradeTrust.ps1"
$trust = Join-Path $env:ProgramW6432 'AvelriAccessAgentUpgradeTrust'
$script = Join-Path $trust 'scripts\access-agent\Upgrade-AccessAgent.ps1'

function Evidence([string]$Value) { Add-Content -LiteralPath "$result\evidence.txt" $Value }
function Reject([scriptblock]$Operation, [string]$Pattern) {
    try { & $Operation | Out-Null; throw 'Expected rejection but operation succeeded.' }
    catch { if ($_.Exception.Message -notlike $Pattern) { throw } }
}
function Bootstrap([string]$Expected) {
    $status = & $bootstrap -TrustArchivePath $trustZip -ExpectedTrustArchiveSha256 (Get-FileHash $trustZip).Hash
    if ($status -notcontains $Expected) { throw 'Unexpected trust bootstrap result.' }
}
function Run-Release([string]$Name, [string]$Launcher = $script) {
    & $Launcher -PackagePath "$fixture\candidate.zip" -ApprovalPath "$fixture\$Name.json" -ApprovalSignaturePath "$fixture\$Name.sig"
}

try {
    Reject { & $bootstrap -TrustArchivePath $trustZip -ExpectedTrustArchiveSha256 ('0'*64) } '*embedded trust archive hash differs*'
    Bootstrap 'ACCESS_AGENT_TRUST=PROVISIONED'
    if (Get-Service AvelriAccessAgent -ErrorAction SilentlyContinue) { throw 'Trust bootstrap created a service.' }
    Evidence 'CLEAN_PROVISIONING_AND_ARCHIVE_TAMPER=PASS'

    . "$base\synthetic-legacy.ps1"
    $exeHash = (Get-FileHash $exe).Hash
    $dbHash = (Get-FileHash $db).Hash
    $credentialHash = (Get-FileHash "$data\credentials.dat").Hash
    $lookupHash = (Get-FileHash "$data\lookup.key").Hash
    $policy = Join-Path $trust 'policy.json'
    $originalPolicy = [IO.File]::ReadAllBytes($policy)
    try {
        Copy-Item "$fixture\policy-untrusted.json" $policy -Force
        Reject { Run-Release 'approval-old' } '*Ed25519 approval or trust policy verification failed*'
    }
    finally { [IO.File]::WriteAllBytes($policy,$originalPolicy) }

    $originalAcl = Get-Acl -LiteralPath $trust
    $tamperedAcl = Get-Acl -LiteralPath $trust
    $tamperedAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        [Security.Principal.SecurityIdentifier]::new('S-1-1-0'),'ReadAndExecute','Allow'))
    try {
        Set-Acl -LiteralPath $trust -AclObject $tamperedAcl
        Reject { Run-Release 'approval-old' } '*Untrusted access rule*'
    }
    finally { Set-Acl -LiteralPath $trust -AclObject $originalAcl }
    Evidence 'TAMPERED_POLICY_AND_TRUST_ACL_REJECTED=PASS'

    $legacyPath = Join-Path $install 'legacy.dll'
    [IO.File]::AppendAllText($legacyPath,'unexpected bytes')
    Reject { Run-Release 'approval-old' } '*binary inventory is absent from the signed transition baseline*'
    if ((Get-FileHash $exe).Hash -cne $exeHash) { throw 'The apphost changed during rejection.' }
    Copy-Item "$fixture\legacy.dll" $legacyPath -Force
    Reject { Run-Release 'approval-wrong-hash' } '*approved package hash does not match*'
    Reject { Run-Release 'approval-wrong-tree' } '*does not match the pinned*'
    Evidence 'FULL_LEGACY_INVENTORY_AND_PACKAGE_IDENTITY=PASS'

    $history = Join-Path (Split-Path -Parent $install) '.AccessAgentUpgrade'
    $journal = Join-Path $history 'upgrade.json'
    @{Phase='Completed';Sequence=11;SourceCommit=('e'*40);PackageHash=('F'*64)} |
        ConvertTo-Json | Set-Content $journal

    Set-Service AvelriAccessAgent -StartupType Manual
    $injected = Join-Path (Split-Path -Parent $script) 'Upgrade-Injected.ps1'
    $source = Get-Content $script -Raw
    $marker = "    Set-Phase 'FinalizingUpgrade'"
    if (!$source.Contains($marker)) { throw 'Missing finalization injection marker.' }
    [IO.File]::WriteAllText($injected,$source.Replace($marker,$marker + [Environment]::NewLine + "    throw 'SYNTHETIC_INTERRUPTION'"))
    try { Reject { Run-Release 'approval-old' $injected } '*SYNTHETIC_INTERRUPTION*' }
    finally { [IO.File]::Delete($injected) }
    if ((Get-Content -Raw $journal | ConvertFrom-Json).Phase -ne 'FinalizingUpgrade' -or
        (Get-Service AvelriAccessAgent).StartType -ne 'Disabled' -or
        !(Test-Path (Join-Path $history 'release-11.json'))) { throw 'Protected recovery state was not retained.' }
    Evidence 'EXISTING_V5_TRANSITION_AND_INTERRUPTED_FINALIZATION=PASS'

    & $script -PolicyPath "$fixture\policy-rotated.json" | Out-Null
    Reject { & $script -PolicyPath "$fixture\policy-initial.json" } '*Ed25519 approval or trust policy verification failed*'
    Reject { & $script -PolicyPath "$fixture\policy-resurrected.json" } '*Ed25519 approval or trust policy verification failed*'
    Reject { & $script -PolicyPath "$fixture\policy-lower-floor.json" } '*Ed25519 approval or trust policy verification failed*'
    Reject { & $script -PolicyPath "$fixture\policy-desktop-key.json" } '*Ed25519 approval or trust policy verification failed*'
    Reject { & $script -PolicyPath "$fixture\policy-untrusted.json" } '*Ed25519 approval or trust policy verification failed*'
    Reject { Run-Release 'approval-old' } '*Ed25519 approval or trust policy verification failed*'
    Reject { Run-Release 'approval-downgrade' } '*Ed25519 approval or trust policy verification failed*'
    $policyHash = (Get-FileHash $policy).Hash
    Bootstrap 'ACCESS_AGENT_TRUST=EXISTING_PRESERVED'
    if ((Get-FileHash $policy).Hash -cne $policyHash) { throw 'Bootstrap rewrote a rotated policy.' }
    Evidence 'ROTATION_REVOCATION_DOWNGRADE_AND_BOOTSTRAP_REPLAY=PASS'

    $completed = Run-Release 'approval-next' | Out-String
    if ($completed -notmatch 'UPGRADE=Completed' -or (Get-Service AvelriAccessAgent).StartType -ne 'Manual' -or
        (Get-Content -Raw $journal | ConvertFrom-Json).PolicyVersion -ne 2) { throw 'Signed recovery did not complete.' }
    Set-Service AvelriAccessAgent -StartupType Disabled
    Run-Release 'approval-next' | Out-Null
    if ((Get-Service AvelriAccessAgent).StartType -ne 'Disabled' -or
        (Get-FileHash $db).Hash -cne $dbHash -or (Get-FileHash "$data\credentials.dat").Hash -cne $credentialHash -or
        (Get-FileHash "$data\lookup.key").Hash -cne $lookupHash) { throw 'Durable service or agent state differs.' }
    Evidence 'FINALIZATION_WITH_ROTATED_SIGNATURE_AND_ADMIN_STATE=PASS'
    Evidence 'SANDBOX_ED25519_INTEGRATION=PASS'
}
catch {
    $_ | Out-String | Set-Content "$result\failure.txt"
    exit 1
}
