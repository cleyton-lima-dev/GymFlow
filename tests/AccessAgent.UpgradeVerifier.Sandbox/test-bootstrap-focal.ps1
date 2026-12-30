$ErrorActionPreference='Stop'
if ($env:USERNAME -ne 'WDAGUtilityAccount' -or !(Test-Path 'C:\UpgradeFixture\arguments.txt') -or
    !(Test-Path 'C:\UpgradeResult')) { throw 'This harness requires its Windows Sandbox.' }
$base='C:\UpgradeFixture'
$local='C:\BootstrapFocal'
$res='C:\UpgradeResult'
$trust=Join-Path $env:ProgramW6432 'AvelriAccessAgentUpgradeTrust'
$script=Join-Path $local "bootstrap's script.ps1"
$zip=Join-Path $local 'trust archive.zip'
function Evidence([string]$Line) { Add-Content -LiteralPath "$res\evidence.txt" -Value $Line }
function Invoke-Boundary([int]$Expected) {
    $argsText=[IO.File]::ReadAllText("$base\arguments.txt")
    $p=Start-Process -FilePath "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -Verb RunAs -ArgumentList $argsText -WindowStyle Hidden -Wait -PassThru
    if($p.ExitCode -ne $Expected){throw "Boundary returned $($p.ExitCode), expected $Expected"}
}
try {
    New-Item -ItemType Directory $local | Out-Null
    Copy-Item "$base\Install-AccessAgentUpgradeTrust.ps1" $script
    Copy-Item "$base\Avelri-AccessAgent-Trust.zip" $zip

    # Both inputs have the correct hashes when checked in the non-elevated preparation.
    $sourceHash=(Get-FileHash $script).Hash
    $zipHash=(Get-FileHash $zip).Hash
    Set-Content -LiteralPath $script -Value "Set-Content -LiteralPath '$local\executed.txt' 'UNEXPECTED'"
    Invoke-Boundary 1
    if((Test-Path "$local\executed.txt") -or (Test-Path $trust)){throw 'Substituted script executed or installed trust.'}
    Copy-Item "$base\Install-AccessAgentUpgradeTrust.ps1" $script -Force
    if((Get-FileHash $script).Hash -cne $sourceHash){throw 'Fixture script differs'}
    [IO.File]::AppendAllText($zip,'substitution after preparation')
    Invoke-Boundary 1
    if(Test-Path $trust){throw 'Substituted ZIP installed trust.'}
    Copy-Item "$base\Avelri-AccessAgent-Trust.zip" $zip -Force
    if((Get-FileHash $zip).Hash -cne $zipHash){throw 'Fixture ZIP differs'}
    Evidence 'POST_PREFLIGHT_SCRIPT_AND_ARCHIVE_SUBSTITUTIONS_REJECTED=PASS'

    Invoke-Boundary 0
    $verifier=Join-Path $trust 'GymFlow.AccessAgent.UpgradeVerifier.exe'
    & $verifier update-policy "$base\policy-rotated.json"
    if($LASTEXITCODE){throw 'Could not rotate the synthetic policy'}
    $policyHash=(Get-FileHash (Join-Path $trust 'policy.json')).Hash
    $history=Join-Path $env:ProgramW6432 'Avelri\.AccessAgentUpgrade'
    New-Item -ItemType Directory -Path $history -Force | Out-Null
    $journal=Join-Path $history 'synthetic-journal.json'
    Set-Content $journal '{"synthetic":"history sentinel"}'
    $journalHash=(Get-FileHash $journal).Hash
    New-Service -Name AvelriAccessAgent -BinaryPathName ('"'+$env:SystemRoot+'\System32\whoami.exe"') -StartupType Disabled | Out-Null
    function Assert-State {
        $service=Get-Service AvelriAccessAgent
        if($service.Status -ne 'Stopped' -or $service.StartType -ne 'Disabled' -or
           (Get-FileHash (Join-Path $trust 'policy.json')).Hash -cne $policyHash -or
           (Get-FileHash $journal).Hash -cne $journalHash){throw 'Rotated policy, service, or history changed.'}
    }
    Invoke-Boundary 0
    Assert-State
    Evidence 'ROTATED_POLICY_HISTORY_AND_SERVICE_PRESERVED=PASS'
    foreach($name in @('root.pub','desktop-key.pub')){
        $path=Join-Path $trust $name
        $approved=[IO.File]::ReadAllBytes($path)
        try{
            $divergent=[byte[]]$approved.Clone()
            $divergent[0]=$divergent[0] -bxor 1
            [IO.File]::WriteAllBytes($path,$divergent)
            Invoke-Boundary 1
            if([Convert]::ToBase64String([IO.File]::ReadAllBytes($path)) -cne [Convert]::ToBase64String($divergent)){
                throw 'Installed trust anchor was replaced.'
            }
            Assert-State
        }finally{[IO.File]::WriteAllBytes($path,$approved)}
    }
    Evidence 'DIVERGENT_ROOT_AND_DESKTOP_KEY_REJECTED_WITHOUT_REPLACEMENT=PASS'
    Evidence 'SANDBOX_BOOTSTRAP_FOCAL=PASS'
}catch{
    $_ | Out-String | Set-Content -LiteralPath "$res\failure.txt"
    exit 1
}
