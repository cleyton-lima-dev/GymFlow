Set-StrictMode -Version Latest

function Read-AvelriAgentBundleEntry($Archive, [string]$Name) {
    $entry = $Archive.GetEntry($Name)
    if ($null -eq $entry) { throw "Missing Agent bundle entry: $Name" }
    $reader = [IO.StreamReader]::new($entry.Open())
    try { return $reader.ReadToEnd() }
    finally { $reader.Dispose() }
}

function Assert-AvelriAccessAgentBuildIdentity {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]$Archive,
        [Parameter(Mandatory = $true)][ValidatePattern('^[0-9a-f]{40}$')][string]$SourceCommit,
        [Parameter(Mandatory = $true)][ValidatePattern('^[0-9a-f]{40}$')][string]$SourceTree
    )

    $info = @{}
    foreach ($line in ((Read-AvelriAgentBundleEntry $Archive 'BUILD-INFO.txt') -split "`r?`n")) {
        if (!$line) { continue }
        if ($line -notmatch '^([A-Za-z][A-Za-z0-9]*)=(.+)$' -or $info.ContainsKey($Matches[1])) {
            throw 'Malformed or duplicate Agent build metadata.'
        }
        $info.Add($Matches[1], $Matches[2])
    }
    if ($info['SourceCommit'] -cne $SourceCommit -or $info['SourceTree'] -cne $SourceTree -or
        $info['SourceArchiveSHA256'] -cnotmatch '^[0-9A-F]{64}$' -or
        $info['PackagingScriptSHA256'] -cnotmatch '^[0-9A-F]{64}$' -or
        $info['SdkVersion'] -cnotmatch '^10\.0\.\d+$' -or
        $info['RuntimeFrameworkVersion'] -cnotmatch '^10\.0\.\d+$' -or
        $info['TargetFramework'] -cne 'net10.0-windows' -or $info['RuntimeIdentifier'] -cne 'win-x64' -or
        $info['Deployment'] -cne 'self-contained' -or
        $info['ApiBaseUrl'] -cne 'specified at installation; not embedded' -or
        $info['AssemblyFileVersion'] -cnotmatch '^\d+\.\d+\.\d+\.\d+$' -or
        $info['AssemblyInformationalVersion'] -cnotmatch ('\+' + $SourceCommit + '$')) {
        throw 'The bundled Agent does not match the pinned net10.0-windows source and self-contained win-x64 build.'
    }

    $deps = Read-AvelriAgentBundleEntry $Archive 'GymFlow.AccessAgent.deps.json' | ConvertFrom-Json
    $runtime = Read-AvelriAgentBundleEntry $Archive 'GymFlow.AccessAgent.runtimeconfig.json' | ConvertFrom-Json
    $settings = Read-AvelriAgentBundleEntry $Archive 'appsettings.json' | ConvertFrom-Json
    if ($deps.runtimeTarget.name -cne '.NETCoreApp,Version=v10.0/win-x64' -or
        $runtime.runtimeOptions.tfm -cne 'net10.0' -or
        $runtime.runtimeOptions.PSObject.Properties['framework'] -or
        $runtime.runtimeOptions.PSObject.Properties['frameworks'] -or
        @($runtime.runtimeOptions.includedFrameworks | Where-Object {
            $_.name -ceq 'Microsoft.NETCore.App' -and $_.version -ceq $info['RuntimeFrameworkVersion']
        }).Count -ne 1 -or
        $settings.PSObject.Properties['AvelriApi'] -or
        $settings.Devices.ToletusLiteNet2.EnablePhysicalPassageConfirmation -ne $false) {
        throw 'The Agent runtime, API origin isolation or operational defaults do not match the bundle contract.'
    }
    foreach ($name in @('GymFlow.AccessAgent.exe', 'GymFlow.AccessAgent.dll', 'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll')) {
        $entry = $Archive.GetEntry($name)
        if ($null -eq $entry -or $entry.Length -eq 0) { throw "Missing Agent executable or runtime file: $name" }
    }
    return $info['AssemblyFileVersion']
}

Export-ModuleMember -Function Assert-AvelriAccessAgentBuildIdentity
