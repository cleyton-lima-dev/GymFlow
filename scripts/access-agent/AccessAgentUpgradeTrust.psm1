Set-StrictMode -Version Latest

function Get-AvelriUpgradeTrustDirectory {
    Join-Path $env:ProgramW6432 'AvelriAccessAgentUpgradeTrust'
}

function Assert-AvelriProtectedTrustDirectory([string]$Path) {
    $root = Get-Item -LiteralPath $Path -Force
    for ($ancestor = $root; $ancestor; $ancestor = $ancestor.Parent) {
        if ($ancestor.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'A trust path is a reparse point.'
        }
    }
    $admins = @('S-1-5-18','S-1-5-32-544')
    foreach ($item in (@($root) + @(Get-ChildItem -LiteralPath $Path -Recurse -Force))) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected trust reparse point.' }
        $acl = Get-Acl -LiteralPath $item.FullName
        if ($item.FullName -eq $root.FullName -and !$acl.AreAccessRulesProtected) {
            throw 'The trust root must have a protected ACL.'
        }
        $owner = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
        if ($owner -notin $admins) { throw 'Untrusted owner inside the trust installation.' }
        foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
            if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin $admins) {
                throw 'Untrusted access rule inside the trust installation.'
            }
        }
    }
}

function Invoke-AvelriUpgradeVerifier([string]$Directory, [string[]]$Arguments) {
    Assert-AvelriProtectedTrustDirectory $Directory
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = Join-Path $Directory 'GymFlow.AccessAgent.UpgradeVerifier.exe'
    $start.WorkingDirectory = $Directory
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.EnvironmentVariables.Clear()
    $start.EnvironmentVariables['SystemRoot'] = $env:SystemRoot
    foreach ($argument in $Arguments) {
        if ($argument.Contains('"') -or $argument.EndsWith('\')) { throw 'Invalid verifier argument.' }
    }
    $start.Arguments = ($Arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $process = [Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEnd()
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw 'Ed25519 approval or trust policy verification failed.' }
        return $output
    }
    finally { $process.Dispose() }
}

function Get-AvelriBinaryInventoryHash($Inventory) {
    # Root configuration files remain operator-owned and are preserved separately by the v5 inventory.
    $records = [Collections.Generic.SortedDictionary[string,string]]::new([StringComparer]::Ordinal)
    foreach ($file in $Inventory) {
        if ($null -eq $file.Hash -or $file.Path -match '^appsettings(\.[^\\/]+)?\.json$') { continue }
        $path = $file.Path.Replace('\','/').ToLowerInvariant()
        if ($path -match '[\r\n\t]') { throw 'Invalid installed inventory path.' }
        $records.Add($path, $file.Hash.ToLowerInvariant())
    }
    if ($records.Count -eq 0) { throw 'The installed binary inventory is empty.' }
    $text = [Text.StringBuilder]::new()
    foreach ($entry in $records.GetEnumerator()) {
        [void]$text.Append($entry.Key).Append([char]9).Append($entry.Value).Append([char]10)
    }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($text.ToString()))).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

Export-ModuleMember -Function Get-AvelriUpgradeTrustDirectory, Assert-AvelriProtectedTrustDirectory, Invoke-AvelriUpgradeVerifier, Get-AvelriBinaryInventoryHash
