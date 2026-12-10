using GymFlow.AccessAgent.Abstractions;
using GymFlow.AccessAgent.Security;

namespace GymFlow.AccessAgent.Offline;

public sealed record AuthorizationKey(string ProviderKey, DeviceAccessAttempt Attempt);

public sealed record AuthorizationOperation(string Scope, string Lookup, string Operation,
    long Sequence, bool PreviouslyUnresolved, bool Background, bool PreviouslyScopedRetention);

public sealed record RevalidationCandidate(string Lookup, string Revision, AuthorizationKey Key);

public interface IOfflineAuthorizationJournal
{
    Task<AuthorizationOperation?> BeginAsync(AgentCredentials credentials, AuthorizationKey key,
        RevalidationCandidate? candidate, CancellationToken token);
    Task RetainRevocationsAsync(IReadOnlyCollection<AuthorizationOperation> operations, CancellationToken token);
    Task<bool> FinishAsync(AuthorizationOperation operation, AccessDeviceDecision? fresh,
        DeviceAccessAttempt? proof, bool authenticatedResponse, bool globalDenial, CancellationToken token,
        string? revalidationOutcome = null);
    Task<AccessDeviceDecision?> ReadAsync(AgentCredentials credentials, AuthorizationKey key, CancellationToken token);
    Task<IReadOnlyList<RevalidationCandidate>> CandidatesAsync(AgentCredentials credentials,
        CancellationToken token);
    Task<bool> ApplyAuthorizedAsync(AgentCredentials credentials, AuthorizationKey key, string revision,
        Func<CancellationToken, Task> dispatch, CancellationToken token);
}
