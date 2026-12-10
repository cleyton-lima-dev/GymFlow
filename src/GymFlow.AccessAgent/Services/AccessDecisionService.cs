using System.Net;
using GymFlow.AccessAgent.Abstractions;
using GymFlow.AccessAgent.Api;
using GymFlow.AccessAgent.Offline;
using GymFlow.AccessAgent.Security;
using Microsoft.Extensions.Options;

namespace GymFlow.AccessAgent.Services;

public sealed class AccessDecisionService(
    IAgentCredentialStore credentialStore,
    IAvelriAccessApiClient apiClient,
    IAccessOfflineStore offlineStore,
    IOptions<AccessOfflineStoreOptions> offlineOptions,
    IAgentSessionService sessionService,
    IPinAttemptLimiter pinAttemptLimiter,
    IOfflineAuthorizationJournal authorizationJournal) : IAccessDecisionService
{
    private readonly IOfflineAuthorizationJournal _journal = authorizationJournal;
    private readonly SemaphoreSlim _revalidation = new(1, 1);
    private readonly SemaphoreSlim _live = new(1, 1);
    private readonly SemaphoreSlim _pairing = new(1, 1);
    private long _nextRefresh;
    private int _failures;
    private int _unconfirmedScopeBlock;
    private static readonly AuthorizationKey ScopeKey = new("offline-control-plane",
        new(Guid.Empty, "scope", (AccessCredentialType)0, DateTime.UnixEpoch, "local"));

    public async Task<AccessDeviceDecision> DecideAsync(string providerKey, DeviceAccessAttempt attempt,
        CancellationToken token)
    {
        await _live.WaitAsync(token);
        try
        {
            var credentials = await credentialStore.LoadAsync(token);
            if (credentials is null) return Deny("AgentNotPaired");

            var pin = attempt.CredentialType == AccessCredentialType.PinExternalId;
            if (pin && (attempt.ExternalIdentifier.Length != 4 ||
                        !attempt.ExternalIdentifier.All(character => character is >= '0' and <= '9')))
                return Deny("InvalidPinFormat");
            if (pin && await pinAttemptLimiter.IsLockedAsync(credentials.GymId, token))
                return Deny("PinRateLimited");

            var key = new AuthorizationKey(providerKey, attempt);
            var operation = await InCurrentPairingAsync(credentials,
                () => _journal.BeginAsync(credentials, key, null, token), token);
            if (operation is null) return Deny("PairingChanged");
            try
            {
                var result = await AuthenticatedAsync(credentials,
                    jwt => apiClient.DecideAsync(credentials, jwt, providerKey, attempt, token), token);
                if (!result.IsFresh)
                {
                    await _journal.FinishAsync(operation, null, null, false, false, token);
                    return Deny("DecisionReplayOrUnverified");
                }

                var decision = new AccessDeviceDecision(result.Allowed, result.Reason);
                if (!await SamePairingAsync(credentials, token) ||
                    !await _journal.FinishAsync(operation, decision, result.Allowed ? attempt : null, true, false, token))
                    return Deny("DecisionSuperseded");

                if (pin && result.Reason is ("CredentialNotFound" or "PinRateLimited") &&
                    !await pinAttemptLimiter.TryConsumeAsync(credentials.GymId, token))
                    return Deny("PinRateLimited");

                if (!decision.Allowed) return decision;
                var confirmed = await InCurrentPairingAsync(credentials,
                    () => _journal.ReadAsync(credentials, key, token), token);
                return confirmed?.AuthorizationRevision == operation.Operation
                    ? confirmed : Deny("ReleaseSuspendedOrSuperseded");
            }
            catch (AgentScopeBlockedException)
            {
                await PersistScopeBlockAsync(operation, token);
                return Deny("AgentAuthorizationBlocked");
            }
            catch (AgentPinDecisionUnavailableException)
            {
                // Retain the unresolved marker: this is also the PIN service's explicit failure response.
                return Deny("PinServiceUnavailable");
            }
            catch (HttpRequestException ex) when (IsConnectivityFailure(ex))
            {
                return await DecideOfflineAsync(credentials, key, operation, pin, token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return await DecideOfflineAsync(credentials, key, operation, pin, token);
            }
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            // An indeterminate response or failed local write leaves the durable marker in place.
            return Deny("DecisionUnavailable");
        }
        finally
        {
            _live.Release();
        }
    }

    public async Task<AccessDeviceDecision> ApplyAsync(IAccessDeviceAdapter adapter, DeviceAccessAttempt attempt,
        AccessDeviceDecision decision, CancellationToken token)
    {
        if (!decision.Allowed) return decision;
        if (decision.AuthorizationRevision is null || Volatile.Read(ref _unconfirmedScopeBlock) != 0)
            return Deny("DecisionUnavailable");
        try
        {
            var credentials = await credentialStore.LoadAsync(token);
            if (credentials is null) return Deny("AgentNotPaired");
            var applied = await InCurrentPairingAsync(credentials, async () => new DispatchResult(
                await _journal.ApplyAuthorizedAsync(credentials, new(adapter.ProviderKey, attempt),
                    decision.AuthorizationRevision, ct => adapter.ApplyDecisionAsync(attempt, decision, ct), token)), token);
            return applied?.Applied == true ? decision : Deny("ReleaseSuspendedOrSuperseded");
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return Deny("ReleaseUnavailable");
        }
    }

    private async Task<AccessDeviceDecision> DecideOfflineAsync(AgentCredentials credentials,
        AuthorizationKey key, AuthorizationOperation operation, bool pin, CancellationToken token)
    {
        if (!await _journal.FinishAsync(operation, null, null, false, false, token))
            return Deny("DecisionSuperseded");

        if (Volatile.Read(ref _unconfirmedScopeBlock) != 0) return Deny("AgentAuthorizationBlocked");
        var cached = await InCurrentPairingAsync(credentials, () => _journal.ReadAsync(credentials, key, token), token);
        var decision = cached ?? Deny("OfflineNoCachedPermission");
        if (pin && (cached is null || decision.Reason == "CredentialNotFound") &&
            !await pinAttemptLimiter.TryConsumeAsync(credentials.GymId, token))
            return Deny("PinRateLimited");

        var attempt = key.Attempt;
        await offlineStore.EnqueueEventAsync(new PendingAccessEvent(attempt.RequestId, key.ProviderKey,
            attempt.CredentialType, attempt.ExternalIdentifier, attempt.OccurredAt, decision.Allowed, decision.Reason,
            cached is null ? AccessDecisionSource.OfflineFailClosed : AccessDecisionSource.OfflineCache,
            DateTime.UtcNow, null, attempt.DeviceKey, credentials.AgentId), token);
        return decision;
    }

    public async Task ObserveControlPlaneAsync(bool reconnected, Func<Task<bool>> heartbeat, CancellationToken token)
    {
        var credentials = await credentialStore.LoadAsync(token);
        if (credentials is null) return;
        var probe = await InCurrentPairingAsync(credentials,
            () => _journal.BeginAsync(credentials, ScopeKey, null, token), token);
        if (probe is null) return;
        var knownBlock = false;
        try
        {
            var synchronized = await heartbeat();
            if (await SamePairingAsync(credentials, token))
            {
                if (!synchronized)
                {
                    knownBlock = true;
                    await PersistScopeBlockAsync(probe, token);
                }
                else if (await _journal.FinishAsync(probe, null, null, true, false, token))
                    Volatile.Write(ref _unconfirmedScopeBlock, 0);
            }
            if (synchronized) await RevalidateAsync(credentials, reconnected, token);
        }
        catch (AgentScopeBlockedException)
        {
            await PersistScopeBlockAsync(probe, token);
            throw;
        }
        catch
        {
            if (!knownBlock)
                await _journal.FinishAsync(probe, null, null, false, false, CancellationToken.None);
            throw;
        }
    }

    private async Task RevalidateAsync(AgentCredentials credentials, bool reconnected, CancellationToken token)
    {
        if ((!reconnected && Environment.TickCount64 < _nextRefresh) ||
            !await _revalidation.WaitAsync(0, token)) return;

        var operations = new Dictionary<Guid, AuthorizationOperation>();
        var receivedRevocations = new HashSet<Guid>();
        var interval = Math.Clamp(offlineOptions.Value.RevalidationIntervalSeconds, 15, 3600);
        AuthorizationOperation? probe = null;
        var scopeBlocked = false;
        try
        {
            if (_live.CurrentCount == 0) return;
            var candidates = await InCurrentPairingAsync(credentials,
                async () => await _journal.CandidatesAsync(credentials, token), token);
            if (candidates is null) return;
            foreach (var candidate in candidates)
            {
                if (_live.CurrentCount == 0) break;
                if (operations.ContainsKey(candidate.Key.Attempt.RequestId)) continue;
                var operation = await InCurrentPairingAsync(credentials,
                    () => _journal.BeginAsync(credentials, candidate.Key, candidate, token), token);
                if (operation is not null)
                    operations.Add(candidate.Key.Attempt.RequestId, operation);
            }
            if (operations.Count == 0) return;
            probe = await InCurrentPairingAsync(credentials,
                () => _journal.BeginAsync(credentials, ScopeKey, null, token), token);
            if (probe is null) return;

            var results = await AuthenticatedAsync(credentials, jwt => apiClient.RevalidateOfflineAsync(
                credentials, jwt, candidates.Where(c => operations.ContainsKey(c.Key.Attempt.RequestId))
                    .Select(c => c.Key).ToArray(), token), token);
            if (!await SamePairingAsync(credentials, token)) return;
            var outcomes = results.Where(result => operations.ContainsKey(result.RequestId))
                .GroupBy(result => result.RequestId)
                .Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.Single().Outcome);
            receivedRevocations.UnionWith(outcomes.Where(result => result.Value == "denied").Select(result => result.Key));
            if (receivedRevocations.Count != 0)
                await _journal.RetainRevocationsAsync(receivedRevocations.Select(id => operations[id]).ToArray(),
                    CancellationToken.None);

            var complete = true;
            foreach (var (id, operation) in operations)
            {
                outcomes.TryGetValue(id, out var outcome);
                var known = outcome is "allowed" or "denied" or "proofUnavailable";
                complete &= known;
                await _journal.FinishAsync(operation, outcome == "denied" ? Deny("OfflineAuthorizationRevoked") : null,
                    null, outcome is "allowed" or "denied", false, token, known ? outcome : "pending");
            }
            _failures = complete ? 0 : Math.Min(_failures + 1, 3);
        }
        catch (AgentScopeBlockedException)
        {
            scopeBlocked = true;
            if (probe is not null) await PersistScopeBlockAsync(probe, token);
            throw;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            _failures = Math.Min(_failures + 1, 3);
        }
        finally
        {
            try
            {
                foreach (var (id, operation) in operations)
                {
                    if (!receivedRevocations.Contains(id))
                        await _journal.FinishAsync(operation, null, null, false, false, CancellationToken.None);
                }
                if (probe is not null && !scopeBlocked)
                    await _journal.FinishAsync(probe, null, null, false, false, CancellationToken.None);
            }
            finally
            {
                _nextRefresh = Environment.TickCount64 + (long)interval * 1000 * (1 << _failures);
                _revalidation.Release();
            }
        }
    }

    private async Task PersistScopeBlockAsync(AuthorizationOperation operation, CancellationToken token)
    {
        try { await _journal.FinishAsync(operation, null, null, false, true, token); }
        catch
        {
            Volatile.Write(ref _unconfirmedScopeBlock, 1);
            throw;
        }
    }

    private async Task<T> AuthenticatedAsync<T>(AgentCredentials credentials, Func<string, Task<T>> send,
        CancellationToken token)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var jwt = await sessionService.GetTokenAsync(credentials, token) ?? throw new AgentScopeBlockedException();
            try { return await send(jwt); }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                sessionService.InvalidateToken();
            }
        }
        throw new AgentScopeBlockedException();
    }

    private async Task<T?> InCurrentPairingAsync<T>(AgentCredentials credentials, Func<Task<T?>> action,
        CancellationToken token) where T : class
    {
        await _pairing.WaitAsync(token);
        try { return await SamePairingAsync(credentials, token) ? await action() : null; }
        finally { _pairing.Release(); }
    }

    private async Task<bool> SamePairingAsync(AgentCredentials expected, CancellationToken token)
    {
        var current = await credentialStore.LoadAsync(token);
        return current is not null && current.GymId == expected.GymId && current.AgentId == expected.AgentId &&
            current.Secret == expected.Secret && current.ApiBaseUrl == expected.ApiBaseUrl;
    }

    private static AccessDeviceDecision Deny(string reason) => new(false, reason);

    private static bool IsConnectivityFailure(HttpRequestException exception) => exception.StatusCode is
        null or HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway or
        HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private sealed record DispatchResult(bool Applied);
}
