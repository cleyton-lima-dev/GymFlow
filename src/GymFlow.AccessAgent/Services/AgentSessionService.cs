using GymFlow.AccessAgent.Api;
using GymFlow.AccessAgent.Security;

namespace GymFlow.AccessAgent.Services;

public class AgentSessionService(IAvelriAccessApiClient apiClient) : IAgentSessionService
{
    private readonly SemaphoreSlim _authenticationLock = new(1, 1);
    private CachedSession? _session;

    public async Task<string?> GetTokenAsync(AgentCredentials credentials, CancellationToken cancellationToken)
    {
        var current = Volatile.Read(ref _session);
        if (current?.Credentials == credentials) return current.Token;

        await _authenticationLock.WaitAsync(cancellationToken);
        try
        {
            current = Volatile.Read(ref _session);
            if (current?.Credentials == credentials) return current.Token;

            var login = await apiClient.LoginAsync(credentials, cancellationToken);
            if (login is null || login.GymId != credentials.GymId || login.AgentId != credentials.AgentId ||
                string.IsNullOrWhiteSpace(login.Token))
                return null;

            Volatile.Write(ref _session, new(credentials, login.Token));
            return login.Token;
        }
        finally
        {
            _authenticationLock.Release();
        }
    }

    public void InvalidateToken() => Volatile.Write(ref _session, null);

    private sealed record CachedSession(AgentCredentials Credentials, string Token);
}
