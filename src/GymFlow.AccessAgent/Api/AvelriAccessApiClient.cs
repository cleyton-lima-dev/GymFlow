using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GymFlow.AccessAgent.Abstractions;
using GymFlow.AccessAgent.Offline;
using GymFlow.AccessAgent.Security;

namespace GymFlow.AccessAgent.Api;

public class AvelriAccessApiClient :
    IAvelriAccessApiClient
{
    private readonly HttpClient _httpClient;

    public AvelriAccessApiClient(
        HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<AgentLoginResult?> LoginAsync(
        AgentCredentials credentials,
        CancellationToken cancellationToken)
    {
        var baseUrl =
            credentials.ApiBaseUrl.TrimEnd('/');

        var request =
            new AgentLoginRequest(
                credentials.AgentId,
                credentials.GymId,
                credentials.Secret);

        using var response =
            await _httpClient.PostAsJsonAsync(
                $"{baseUrl}/api/access-agents/login",
                request,
                cancellationToken);

        if (response.StatusCode ==
            HttpStatusCode.Unauthorized)
        {
            return null;
        }

        await EnsureAuthorizationStatusAsync(response, cancellationToken);

        return await response.Content
            .ReadFromJsonAsync<AgentLoginResult>(
                cancellationToken);
    }

    public async Task<AgentAccessDecisionResult>
        DecideAsync(
            AgentCredentials credentials,
            string token,
            string providerKey,
            DeviceAccessAttempt attempt,
            CancellationToken cancellationToken)
    {
        var baseUrl =
            credentials.ApiBaseUrl.TrimEnd('/');

        var requestBody =
            new AccessDecisionRequest(
                attempt.RequestId,
                providerKey,
                attempt.DeviceKey,
                (int)attempt.CredentialType,
                attempt.ExternalIdentifier,
                attempt.OccurredAt);

        using var request =
            new HttpRequestMessage(
                HttpMethod.Post,
                $"{baseUrl}/api/access-agent/physical-access/decisions");

        request.Headers.Authorization =
            new AuthenticationHeaderValue(
                "Bearer",
                token);

        request.Content =
            JsonContent.Create(
                requestBody);

        using var response =
            await _httpClient.SendAsync(
                request,
                cancellationToken);

        await EnsureAuthorizationStatusAsync(response, cancellationToken);

        var result =
            await response.Content
                .ReadFromJsonAsync<AccessDecisionResponse>(
                    cancellationToken);

        if (result is null || result.RequestId != attempt.RequestId)
        {
            throw new InvalidOperationException(
                "A API retornou uma resposta de decisão de acesso inválida.");
        }

        return new AgentAccessDecisionResult(
            result.RequestId,
            result.Decision == 1,
            MapReason(result.Reason),
            result.ProcessedAt,
            result.IsFresh);
    }

    public async Task<IReadOnlyList<AgentOfflineRevalidationResult>> RevalidateOfflineAsync(
        AgentCredentials credentials, string token, IReadOnlyList<AuthorizationKey> candidates,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{credentials.ApiBaseUrl.TrimEnd('/')}/api/access-agent/physical-access/offline-revalidation");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = JsonContent.Create(candidates.Select(key => new AccessDecisionRequest(
            key.Attempt.RequestId, key.ProviderKey, key.Attempt.DeviceKey, (int)key.Attempt.CredentialType,
            key.Attempt.ExternalIdentifier, key.Attempt.OccurredAt)).ToArray());
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureAuthorizationStatusAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<AgentOfflineRevalidationResult[]>(cancellationToken)
            ?? throw new InvalidOperationException("Resposta de revalidação indisponível.");
    }

    private static async Task EnsureAuthorizationStatusAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new AgentScopeBlockedException();
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            try
            {
                var body = await response.Content.ReadFromJsonAsync<JsonElement>(token);
                if (body.ValueKind == JsonValueKind.Object &&
                    body.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
                {
                    if (code.GetString() == "GYM_MAINTENANCE") throw new AgentScopeBlockedException();
                    if (code.GetString() == "PIN_DECISION_UNAVAILABLE") throw new AgentPinDecisionUnavailableException();
                }
                if (body.ValueKind == JsonValueKind.Object &&
                    body.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String &&
                    message.GetString() == "Decisão de PIN indisponível.")
                    throw new AgentPinDecisionUnavailableException();
            }
            catch (JsonException)
            {
                // Gateways can return non-JSON transport failures.
            }
        }
        response.EnsureSuccessStatusCode();
    }

    public async Task ConfirmPhysicalPassageAsync(
        AgentCredentials credentials,
        string token,
        Guid requestId,
        string deviceKey,
        DateTime occurredAt,
        CancellationToken cancellationToken)
    {
        var baseUrl =
            credentials.ApiBaseUrl.TrimEnd('/');

        var requestBody =
            new PhysicalPassageConfirmationRequest(
                requestId,
                deviceKey,
                occurredAt);

        using var request =
            new HttpRequestMessage(
                HttpMethod.Post,
                $"{baseUrl}/api/access-agent/check-ins/physical-passage");

        request.Headers.Authorization =
            new AuthenticationHeaderValue(
                "Bearer",
                token);

        request.Content =
            JsonContent.Create(
                requestBody);

        using var response =
            await _httpClient.SendAsync(
                request,
                cancellationToken);

        if (response.StatusCode == HttpStatusCode.Conflict &&
            await IsOfflinePassageRejectionAsync(response.Content, cancellationToken))
            throw new OfflinePhysicalPassageRejectedException();

        response.EnsureSuccessStatusCode();
    }

    private static async Task<bool> IsOfflinePassageRejectionAsync(HttpContent content, CancellationToken token)
    {
        var mediaType = content.Headers.ContentType?.MediaType;
        if (mediaType is null ||
            (!mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) &&
             !mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)))
            return false;

        try
        {
            await using var stream = await content.ReadAsStreamAsync(token);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            var body = json.RootElement;
            if (body.ValueKind != JsonValueKind.Object) return false;
            var codes = body.EnumerateObject().Where(property =>
                string.Equals(property.Name, "code", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            return codes.Length == 1 && codes[0].Name == "code" &&
                codes[0].Value.ValueKind == JsonValueKind.String &&
                codes[0].Value.GetString() == OfflinePhysicalPassageRejectedException.ErrorCode;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public async Task SyncOfflineEventAsync(
        AgentCredentials credentials,
        string token,
        PendingAccessEvent accessEvent,
        CancellationToken cancellationToken)
    {
        var baseUrl =
            credentials.ApiBaseUrl.TrimEnd('/');

        var requestBody =
            new SyncOfflineAccessEventRequest(
                accessEvent.RequestId,
                accessEvent.ProviderKey,
            accessEvent.DeviceKey,
                (int)accessEvent.CredentialType,
                accessEvent.ExternalIdentifier,
                accessEvent.OccurredAt,
                accessEvent.Allowed ? 1 : 2,
                MapReasonCode(
                    accessEvent.Reason),
                (int)accessEvent.Source,
                accessEvent.CreatedAt);

        using var request =
            new HttpRequestMessage(
                HttpMethod.Post,
                $"{baseUrl}/api/access-agent/physical-access/offline-events");

        request.Headers.Authorization =
            new AuthenticationHeaderValue(
                "Bearer",
                token);

        request.Content =
            JsonContent.Create(
                requestBody);

        using var response =
            await _httpClient.SendAsync(
                request,
                cancellationToken);

        response.EnsureSuccessStatusCode();
    }

    public async Task<AgentControlPlaneHeartbeatResult>
        HeartbeatAsync(
            AgentCredentials credentials,
            string token,
            long? appliedConfigurationVersion,
            int pendingOfflineEvents,
            IReadOnlyCollection<AccessDeviceRuntimeStatus> devices,
            DateTime? lastOfflineSyncAt,
            DateTime? lastFailureAt,
            string? lastFailureCode,
            CancellationToken cancellationToken)
    {
        var baseUrl =
            credentials.ApiBaseUrl.TrimEnd('/');

        var requestBody =
            new HeartbeatRequest(
                appliedConfigurationVersion,
                pendingOfflineEvents,
                devices,
                lastOfflineSyncAt,
                lastFailureAt,
                lastFailureCode);

        using var request =
            new HttpRequestMessage(
                HttpMethod.Post,
                $"{baseUrl}/api/access-agent/control-plane/heartbeat");

        request.Headers.Authorization =
            new AuthenticationHeaderValue(
                "Bearer",
                token);

        request.Content =
            JsonContent.Create(
                requestBody);

        using var response =
            await _httpClient.SendAsync(
                request,
                cancellationToken);

        await EnsureAuthorizationStatusAsync(response, cancellationToken);

        var result =
            await response.Content
                .ReadFromJsonAsync<AgentControlPlaneHeartbeatResult>(
                    cancellationToken);

        if (result is null)
        {
            throw new InvalidOperationException(
                "A API retornou uma resposta de heartbeat inválida.");
        }

        return result;
    }

    private static string MapReason(
        int reason)
    {
        return reason switch
        {
            1 => "Eligible",
            2 => "ManualOverride",
            100 => "CredentialNotFound",
            101 => "CredentialInactive",
            102 => "StudentInactive",
            103 => "StudentArchived",
            104 => "NoValidEnrollment",
            105 => "FinancialRestriction",
            106 => "ManualBlock",
            107 => "PlanRestriction",
            108 => "OfflineNoCachedPermission",
            109 => "PinRateLimited",
            _ => $"Unknown:{reason}"
        };
    }

    private static int MapReasonCode(
        string reason)
    {
        return reason switch
        {
            "Eligible" => 1,
            "ManualOverride" => 2,
            "CredentialNotFound" => 100,
            "CredentialInactive" => 101,
            "StudentInactive" => 102,
            "StudentArchived" => 103,
            "NoValidEnrollment" => 104,
            "FinancialRestriction" => 105,
            "ManualBlock" => 106,
            "PlanRestriction" => 107,
            "OfflineNoCachedPermission" or "OfflineAuthorizationRevoked" => 108,
            "PinRateLimited" => 109,
            _ => throw new InvalidOperationException(
                "Motivo de acesso offline desconhecido.")
        };
    }

    private sealed record AccessDecisionRequest(
        Guid RequestId,
        string ProviderKey,
        string DeviceKey,
        int CredentialType,
        string ExternalIdentifier,
        DateTime OccurredAt);

    private sealed record AccessDecisionResponse(
        Guid RequestId,
        int Decision,
        int Reason,
        Guid? StudentId,
        Guid? CredentialId,
        DateTime ProcessedAt,
        bool IsFresh = false);

    private sealed record AgentLoginRequest(
        Guid AgentId,
        Guid GymId,
        string Secret);

    private sealed record PhysicalPassageConfirmationRequest(
        Guid RequestId,
        string DeviceKey,
        DateTime OccurredAt);

    private sealed record SyncOfflineAccessEventRequest(
        Guid RequestId,
        string ProviderKey,
        string DeviceKey,
        int CredentialType,
        string ExternalIdentifier,
        DateTime OccurredAt,
        int Decision,
        int Reason,
        int Source,
        DateTime ProcessedAt);

    private sealed record HeartbeatRequest(
        long? AppliedConfigurationVersion,
        int PendingOfflineEvents,
        IReadOnlyCollection<AccessDeviceRuntimeStatus> Devices,
        DateTime? LastOfflineSyncAt,
        DateTime? LastFailureAt,
        string? LastFailureCode);
}
