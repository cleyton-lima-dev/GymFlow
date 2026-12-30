// All executable text at elevation comes from this compiled command or from the
// exact bytes that the elevated command authenticates in memory.
function PowerShellLiteral(Value: String): String;
begin
  StringChangeEx(Value, '''', '''''', True);
  Result := '''' + Value + '''';
end;

function AccessAgentTrustCommand(ScriptPath, ArchivePath, ScriptHash, ArchiveHash: String): String;
begin
  Result := '-NoProfile -NonInteractive -Command "& {' +
    '$ErrorActionPreference=''Stop''; try {' +
    ' $env:PSModulePath=[IO.Path]::Combine($PSHOME,''Modules'');' +
    ' $file=[IO.File]::Open(' + PowerShellLiteral(ScriptPath) + ',''Open'',''Read'',''Read'');' +
    ' try { if ($file.Length -le 0 -or $file.Length -gt 65536) { throw ''Invalid bootstrap size.'' };' +
    ' $buffer=[IO.MemoryStream]::new(); try { $file.CopyTo($buffer); $bytes=$buffer.ToArray() } finally { $buffer.Dispose() }' +
    ' } finally { $file.Dispose() };' +
    ' $sha=[Security.Cryptography.SHA256]::Create();' +
    ' try { $actual=[BitConverter]::ToString($sha.ComputeHash($bytes)).Replace(''-'','''') } finally { $sha.Dispose() };' +
    ' if ($actual -ine ' + PowerShellLiteral(ScriptHash) + ') { throw ''Bootstrap source SHA-256 differs.'' };' +
    ' $source=[Text.UTF8Encoding]::new($false,$true).GetString($bytes);' +
    ' & ([ScriptBlock]::Create($source)) -TrustArchivePath ' + PowerShellLiteral(ArchivePath) +
    ' -ExpectedTrustArchiveSha256 ' + PowerShellLiteral(ArchiveHash) + '; exit 0' +
    ' } catch { [Console]::Error.WriteLine(''AccessAgent trust bootstrap rejected.''); exit 1 } }"';
end;
