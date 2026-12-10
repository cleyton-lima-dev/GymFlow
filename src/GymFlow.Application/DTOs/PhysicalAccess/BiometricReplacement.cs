namespace GymFlow.Application.DTOs.PhysicalAccess;

public sealed record BiometricReplacementRequest(
    Guid SourceCredentialId,
    string? ReplacementExternalIdentifier,
    long? ExpectedRevision,
    bool? ExpectedIsActive,
    Guid OperationId,
    string? Reason);

public sealed record BiometricReplacementReceipt(
    Guid OperationId,
    Guid SourceCredentialId,
    Guid ReplacementCredentialId,
    DateTime OccurredAtUtc);
