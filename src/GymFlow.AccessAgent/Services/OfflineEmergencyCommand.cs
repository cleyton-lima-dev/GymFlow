using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using GymFlow.AccessAgent.Offline;
using Microsoft.Data.Sqlite;

namespace GymFlow.AccessAgent.Services;

internal static class OfflineEmergencyCommand
{
    internal const string OperatorGroup = "AvelriAccessEmergencyOperators";

    internal static bool IsRequested(string[] args) =>
        args.Any(arg => arg is "--offline-suspend" or "--offline-resume");

    internal static async Task<int> RunAsync(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args.Length != 2 ||
            args[0] is not ("--offline-suspend" or "--offline-resume"))
            return 2;

        try
        {
            var suspended = args[0] == "--offline-suspend";
            var actorSid = GetAuthorizedActor();
            if (!IsAllowedReason(suspended, args[1])) return 2;

            var databasePath = new AccessOfflineStoreOptions().DatabasePath;
            VerifyProtectedPath(databasePath);
            await SetAsync(databasePath, suspended, actorSid, args[1], CancellationToken.None);
            Console.WriteLine(suspended ? "Suspensão local aplicada." : "Suspensão local removida.");
            return 0;
        }
        catch
        {
            Console.Error.WriteLine("A operação local foi recusada. Confira a autorização e a proteção da instalação.");
            return 1;
        }
    }

    internal static bool IsAllowedReason(bool suspended, string reason) =>
        suspended ? reason is "credential-compromise" or "security-incident" or "operational-hold"
            : reason is "incident-resolved" or "operation-resumed";

    [SupportedOSPlatform("windows")]
    private static string GetAuthorizedActor()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        if (!identity.IsAuthenticated || identity.User is null ||
            !principal.IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException();

        var group = (SecurityIdentifier)new NTAccount(Environment.MachineName, OperatorGroup)
            .Translate(typeof(SecurityIdentifier));
        return RequireDelegatedActor(identity.User.Value, principal.IsInRole(group));
    }

    internal static string RequireDelegatedActor(string actorSid, bool delegated) =>
        delegated && !string.IsNullOrWhiteSpace(actorSid) ? actorSid : throw new UnauthorizedAccessException();

    [SupportedOSPlatform("windows")]
    private static void VerifyProtectedPath(string databasePath)
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(databasePath)!);
        for (DirectoryInfo? ancestor = directory; ancestor is not null; ancestor = ancestor.Parent)
            if (!ancestor.Exists || (ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException();

        var directorySecurity = directory.GetAccessControl();
        if (!directorySecurity.AreAccessRulesProtected) throw new UnauthorizedAccessException();
        VerifyAcl(directorySecurity);
        foreach (var path in new[] { databasePath, databasePath + "-wal", databasePath + "-shm" })
        {
            var file = new FileInfo(path);
            if (!file.Exists && path != databasePath) continue;
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException();
            VerifyAcl(file.GetAccessControl());
        }
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyAcl(FileSystemSecurity security)
    {
        const FileSystemRights mutation = FileSystemRights.Write | FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions |
            FileSystemRights.TakeOwnership;
        var owner = (SecurityIdentifier?)security.GetOwner(typeof(SecurityIdentifier));
        if (owner is null || !IsTrusted(owner)) throw new UnauthorizedAccessException();
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & mutation) != 0 &&
                !IsTrusted((SecurityIdentifier)rule.IdentityReference))
                throw new UnauthorizedAccessException();
        }

        static bool IsTrusted(SecurityIdentifier sid) =>
            sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
            sid.IsWellKnown(WellKnownSidType.LocalServiceSid) ||
            sid.IsWellKnown(WellKnownSidType.CreatorOwnerSid);
    }

    internal static async Task SetAsync(string databasePath, bool suspended, string actorSid, string reason,
        CancellationToken token)
    {
        if (!IsAllowedReason(suspended, reason)) throw new ArgumentException("Motivo local inválido.");
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        await connection.OpenAsync(token);
        using var tx = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS LocalReleaseSuspension (
                Id INTEGER PRIMARY KEY CHECK (Id = 1), Suspended INTEGER NOT NULL,
                ActorSid TEXT NOT NULL, ChangedAt TEXT NOT NULL, Reason TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS LocalReleaseSuspensionAudit (
                Id INTEGER PRIMARY KEY, Suspended INTEGER NOT NULL,
                ActorSid TEXT NOT NULL, ChangedAt TEXT NOT NULL, Reason TEXT NOT NULL
            );
            INSERT INTO LocalReleaseSuspension (Id, Suspended, ActorSid, ChangedAt, Reason)
            VALUES (1, $suspended, $actor, $at, $reason)
            ON CONFLICT(Id) DO UPDATE SET Suspended = excluded.Suspended,
                ActorSid = excluded.ActorSid, ChangedAt = excluded.ChangedAt, Reason = excluded.Reason;
            INSERT INTO LocalReleaseSuspensionAudit (Suspended, ActorSid, ChangedAt, Reason)
            VALUES ($suspended, $actor, $at, $reason);
            """;
        command.Parameters.AddWithValue("$suspended", suspended);
        command.Parameters.AddWithValue("$actor", actorSid);
        command.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$reason", reason);
        await command.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
    }
}
