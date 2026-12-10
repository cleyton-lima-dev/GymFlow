using GymFlow.AccessAgent.Abstractions;
using GymFlow.AccessAgent.Offline;
using GymFlow.AccessAgent.Security;

namespace GymFlow.AccessAgent.Api;

public interface IAvelriAccessApiClient
{
    Task<AgentLoginResult?> LoginAsync(
        AgentCredentials credentials,
        CancellationToken cancellationToken);

    Task<AgentAccessDecisionResult> DecideAsync(
        AgentCredentials credentials,
        string token,
        string providerKey,
        DeviceAccessAttempt attempt,
        CancellationToken cancellationToken);

    Task ConfirmPhysicalPassageAsync(
        AgentCredentials credentials,
        string token,
        Guid requestId,
        string deviceKey,
        DateTime occurredAt,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<AgentOfflineRevalidationResult>> RevalidateOfflineAsync(
        AgentCredentials credentials, string token, IReadOnlyList<AuthorizationKey> candidates,
        CancellationToken cancellationToken) =>
        Task.FromException<IReadOnlyList<AgentOfflineRevalidationResult>>(
            new NotSupportedException("Revalidação indisponível."));

    Task SyncOfflineEventAsync(
        AgentCredentials credentials,
        string token,
        PendingAccessEvent accessEvent,
        CancellationToken cancellationToken);

    Task<AgentControlPlaneHeartbeatResult>
        HeartbeatAsync(
            AgentCredentials credentials,
            string token,
            long? appliedConfigurationVersion,
            int pendingOfflineEvents,
            IReadOnlyCollection<AccessDeviceRuntimeStatus> devices,
            DateTime? lastOfflineSyncAt,
            DateTime? lastFailureAt,
            string? lastFailureCode,
            CancellationToken cancellationToken);
}

public sealed record AgentLoginResult(
    Guid AgentId,
    Guid GymId,
    string Name,
    string Token);

public sealed record AgentAccessDecisionResult(
    Guid RequestId,
    bool Allowed,
    string Reason,
    DateTime ProcessedAt,
    bool IsFresh = false);

public sealed record AgentOfflineRevalidationResult(Guid RequestId, string Outcome);

public sealed class AgentScopeBlockedException() : Exception("Escopo de acesso bloqueado pela API.");

public sealed class AgentPinDecisionUnavailableException() : Exception("Decisão de PIN indisponível na API.");

public sealed record AgentDeviceConfiguration(
    string DeviceKey,
    string ProviderKey,
    bool Enabled,
    string? Host,
    int Port);

public sealed record AgentControlPlaneHeartbeatResult(
    bool ReleaseEnabled,
    long ConfigurationVersion,
    IReadOnlyList<AgentDeviceConfiguration> DesiredDevices,
    DateTime ServerTimeUtc);
