using GymFlow.AccessAgent.Abstractions;

namespace GymFlow.AccessAgent.Services;

public interface IAccessDecisionService
{
    Task<AccessDeviceDecision> ApplyAsync(IAccessDeviceAdapter adapter, DeviceAccessAttempt attempt,
        AccessDeviceDecision decision, CancellationToken cancellationToken);

    Task<AccessDeviceDecision> DecideAsync(
        string providerKey,
        DeviceAccessAttempt attempt,
        CancellationToken cancellationToken);
}