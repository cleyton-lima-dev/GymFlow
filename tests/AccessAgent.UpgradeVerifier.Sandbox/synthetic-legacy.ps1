 $install=Join-Path $env:ProgramW6432 'Avelri\AccessAgent'
 $data=Join-Path $env:ProgramData 'Avelri\AccessAgent'
 $exe=Join-Path $install 'GymFlow.AccessAgent.exe'

 $db=Join-Path $data 'access-agent.db'
 if(Get-Service AvelriAccessAgent -ErrorAction SilentlyContinue){throw 'Guest must start without the service'}
 New-Item -ItemType Directory -Path $install,$data -Force | Out-Null
 Copy-Item "$fixture\gymflow.accessagent.exe" $exe
 Copy-Item "$fixture\legacy.dll" $install
 Copy-Item "$base\appsettings.json" "$install\appsettings.json"
 New-Service -Name AvelriAccessAgent -BinaryPathName ('"'+$exe+'"') -StartupType Disabled | Out-Null
 & "$env:WINDIR\System32\sc.exe" config AvelriAccessAgent obj= 'NT AUTHORITY\LocalService' | Out-Null
 if($LASTEXITCODE -ne 0){throw 'Cannot prepare synthetic service'}
 Add-Type -AssemblyName System.Security
 Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class GuestSqlite {
 [DllImport("winsqlite3.dll", CharSet=CharSet.Unicode)] public static extern int sqlite3_open16(string filename, out IntPtr db);
 [DllImport("winsqlite3.dll")] public static extern int sqlite3_exec(IntPtr db, string sql, IntPtr cb, IntPtr context, IntPtr err);
 [DllImport("winsqlite3.dll")] public static extern int sqlite3_close(IntPtr db);
}
'@
 $ptr=[IntPtr]::Zero
 if([GuestSqlite]::sqlite3_open16($db,[ref]$ptr) -ne 0){throw 'Could not create synthetic SQLite'}
 try {
   $sql="PRAGMA journal_mode=WAL; CREATE TABLE PendingPhysicalPassages(RequestId TEXT, SyncedAt TEXT, TerminalAt TEXT, TerminalReason TEXT); INSERT INTO PendingPhysicalPassages VALUES ('synthetic-terminal',NULL,'2026-01-01','Offline'),('synthetic-pending',NULL,NULL,NULL); CREATE TABLE LocalReleaseSuspension(Id INTEGER PRIMARY KEY, Suspended INTEGER); INSERT INTO LocalReleaseSuspension VALUES(1,1); CREATE TABLE OfflineAuthorizations(Allowed INTEGER, Pending INTEGER); INSERT INTO OfflineAuthorizations VALUES(0,0),(1,1);"
   if([GuestSqlite]::sqlite3_exec($ptr,$sql,[IntPtr]::Zero,[IntPtr]::Zero,[IntPtr]::Zero) -ne 0){throw 'Cannot seed synthetic SQLite'}
 } finally { [void][GuestSqlite]::sqlite3_close($ptr) }
 $utf8=[Text.Encoding]::UTF8
 $cred=@{AgentId='b758c6bf-006b-488f-8c38-d12ede0f4db5';GymId='4d657dea-9293-4a5f-9ec8-816fb30fc63e';Secret='TEST-ONLY-SYNTHETIC';ApiBaseUrl='https://invalid.example.invalid'}|ConvertTo-Json
 [IO.File]::WriteAllBytes("$data\credentials.dat",[Security.Cryptography.ProtectedData]::Protect($utf8.GetBytes($cred),$utf8.GetBytes('Avelri.AccessAgent.Credentials.v1'),'LocalMachine'))
 & icacls.exe $data /grant '*S-1-5-19:(OI)(CI)(M)' | Out-Null
 if($LASTEXITCODE){throw 'Synthetic LocalService ACL setup failed'}
 [IO.File]::WriteAllBytes("$data\lookup.key",[Security.Cryptography.ProtectedData]::Protect([byte[]]::new(32),$utf8.GetBytes('Avelri.AccessAgent.LookupKey.v1'),'LocalMachine'))
