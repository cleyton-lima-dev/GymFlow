using System.Text.Json;
using GymFlow.Application.DTOs.PhysicalAccess;
using GymFlow.Application.Exceptions;
using GymFlow.Application.Validation;
using GymFlow.Domain.Entities;
using GymFlow.Domain.Enums;

namespace GymFlow.Application.Services;

public partial class PhysicalAccessCredentialService
{
    public async Task<(BiometricReplacementReceipt Receipt, bool Replayed)?> ReplaceBiometricAsync(
        Guid gymId, Guid studentId, Guid actorUserId, BiometricReplacementRequest request)
    {
        var reference = request.ReplacementExternalIdentifier?.Trim();
        if (request.OperationId == Guid.Empty || request.SourceCredentialId == Guid.Empty ||
            request.ExpectedRevision is null or < 0 || request.ExpectedIsActive is null ||
            string.IsNullOrWhiteSpace(reference) ||
            request.Reason is not ("CredentialReplacement" or "AdministrativeCorrection" or
                "LostCredential" or "SecurityRevocation"))
            throw new ArgumentException("Intenção de substituição inválida.");
        PersistenceTextPolicy.ValidateMaxLength(reference,
            PersistenceTextPolicy.PhysicalAccessExternalIdentifierMaxLength, "A referência biométrica");

        (BiometricReplacementReceipt, bool)? result = null;
        await _transaction.ExecuteAsync(async () =>
        {
            if (!await _credentialRepository.IsActiveAdminAsync(gymId, actorUserId))
                throw new UnauthorizedAccessException();
            var student = await _credentialRepository.LockStudentNowaitAsync(studentId, gymId);
            if (student is null) return;
            var source = await _credentialRepository.GetByIdAsync(request.SourceCredentialId, gymId);
            if (source is null || source.StudentId != studentId) return;
            if (source.Type != PhysicalAccessCredentialType.BiometricExternalId ||
                string.IsNullOrWhiteSpace(source.ProviderKey))
                throw new ArgumentException("A origem deve ser uma credencial biométrica com provedor.");

            var events = await _auditRepository.GetReplacementEventsAsync(gymId, studentId);
            var matching = events.Select(row => (Row: row, State: ReadReplacementState(row.NewValues)))
                .Where(entry => entry.State?.OperationId == request.OperationId).ToArray();
            if (matching.Length != 0)
            {
                var target = await _credentialRepository.GetByExternalIdentifierAsync(
                    gymId, source.ProviderKey, source.Type, reference);
                result = (ValidateReplay(matching, request, actorUserId, source, target), true);
                return;
            }

            if (!student.IsActive || student.ArchivedAt is not null)
                throw new BiometricReplacementConflictException("STUDENT_INELIGIBLE");
            var revision = await _auditRepository.GetRevisionAsync(gymId, source.Id);
            if (source.IsActive != request.ExpectedIsActive || revision != request.ExpectedRevision)
                throw new BiometricReplacementConflictException("STALE_CREDENTIAL");
            if (events.Any(row => row.CredentialId == source.Id &&
                row.Action == PhysicalAccessCredentialAuditAction.ReplaceBiometricSource))
                throw new BiometricReplacementConflictException("CREDENTIAL_SUPERSEDED");
            if (!source.IsActive && request.Reason is not ("LostCredential" or "SecurityRevocation"))
                throw new BiometricReplacementConflictException("INACTIVE_SOURCE");

            var existing = await _credentialRepository.GetByExternalIdentifierAsync(
                gymId, source.ProviderKey, source.Type, reference);
            if (existing is not null)
                throw new BiometricReplacementConflictException(existing.Id == source.Id
                    ? "SAME_REFERENCE" : "REFERENCE_UNAVAILABLE");

            var now = DateTime.UtcNow;
            now = now.AddTicks(-(now.Ticks % 10)); // PostgreSQL stores microseconds.
            var successor = new PhysicalAccessCredential
            {
                Id = Guid.NewGuid(), GymId = gymId, StudentId = studentId,
                Type = source.Type, ProviderKey = source.ProviderKey,
                ExternalIdentifier = reference, IsActive = true, CreatedAt = now
            };
            var sourceAudit = NewAudit(gymId, actorUserId, studentId, source.Id,
                PhysicalAccessCredentialAuditAction.ReplaceBiometricSource, request.Reason,
                State(source.IsActive), WriteReplacementState(new(1, false, request.OperationId,
                    successor.Id, revision, source.IsActive)));
            var targetAudit = NewAudit(gymId, actorUserId, studentId, successor.Id,
                PhysicalAccessCredentialAuditAction.ReplaceBiometricTarget, request.Reason,
                "{}", WriteReplacementState(new(1, true, request.OperationId, source.Id, null, null)));
            sourceAudit.OccurredAt = targetAudit.OccurredAt = now;

            // The origin is tracked by GetByIdAsync; adding the successor saves the whole unit.
            source.IsActive = false;
            source.UpdatedAt = now;
            await _auditRepository.StageAsync(sourceAudit);
            await _auditRepository.StageAsync(targetAudit);
            await _credentialRepository.AddAsync(successor);
            result = (new(request.OperationId, source.Id, successor.Id, now), false);
        });
        return result;
    }

    private static BiometricReplacementReceipt ValidateReplay(
        (PhysicalAccessCredentialAuditLog Row, ReplacementAuditState? State)[] events,
        BiometricReplacementRequest request, Guid actor, PhysicalAccessCredential source,
        PhysicalAccessCredential? target)
    {
        var origins = events.Where(x => x.Row.Action == PhysicalAccessCredentialAuditAction.ReplaceBiometricSource).ToArray();
        var targets = events.Where(x => x.Row.Action == PhysicalAccessCredentialAuditAction.ReplaceBiometricTarget).ToArray();
        if (events.Length != 2 || origins.Length != 1 || targets.Length != 1 ||
            target is null || target.Id == source.Id || target.StudentId != source.StudentId)
            throw new BiometricReplacementConflictException("OPERATION_CONFLICT");

        var from = origins[0];
        var to = targets[0];
        if (from.Row.CredentialId != source.Id || to.Row.CredentialId != target.Id ||
            from.Row.ActorUserId != actor || to.Row.ActorUserId != actor ||
            from.Row.Reason != request.Reason || to.Row.Reason != request.Reason ||
            from.Row.OccurredAt != to.Row.OccurredAt ||
            from.State != new ReplacementAuditState(1, false, request.OperationId, target.Id,
                request.ExpectedRevision, request.ExpectedIsActive) ||
            to.State != new ReplacementAuditState(1, true, request.OperationId, source.Id, null, null) ||
            ReadActiveState(from.Row.PreviousValues) != request.ExpectedIsActive ||
            ReadActiveState(to.Row.PreviousValues) is not null)
            throw new BiometricReplacementConflictException("OPERATION_CONFLICT");

        return new(request.OperationId, source.Id, target.Id, from.Row.OccurredAt);
    }

    private sealed record ReplacementAuditState(int Version, bool IsActive, Guid OperationId,
        Guid CounterpartCredentialId, long? ExpectedRevision, bool? ExpectedIsActive);

    private static string WriteReplacementState(ReplacementAuditState state) =>
        JsonSerializer.Serialize(state, JsonSerializerOptions.Web);

    private static ReplacementAuditState? ReadReplacementState(string json) =>
        JsonSerializer.Deserialize<ReplacementAuditState>(json, JsonSerializerOptions.Web);

    private static bool? ReadActiveState(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("isActive", out var active) ? active.GetBoolean() : null;
    }
}
