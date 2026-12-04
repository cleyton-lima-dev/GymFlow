using GymFlow.Application.Interfaces.Security;
using Microsoft.Extensions.Configuration;

namespace GymFlow.Infrastructure.Security;

// Immutable snapshot: login, JWT validation and lifecycle use the same policy
// until restart. Invalid configuration must fail startup, never enable a tenant.
public sealed class ConfigurationGymErpPolicy : IGymErpPolicy
{
    // Extend this registry alongside validation for each newly supported feature.
    private static readonly HashSet<string> RecognizedFeatures = new(StringComparer.OrdinalIgnoreCase)
    {
        "ErpEnabled",
        "TemporaryStudentAppAccessWithoutValidEnrollment"
    };
    private readonly HashSet<Guid> _enabledGyms = [];
    private readonly HashSet<Guid> _studentAppAccessWithoutEnrollmentGyms = [];

    public ConfigurationGymErpPolicy(IConfiguration configuration)
    {
        var features = configuration.GetSection("GymFeatures");
        // The JSON provider represents an empty object as an empty string.
        if (!string.IsNullOrEmpty(features.Value))
            throw new InvalidOperationException("GymFeatures must contain tenant sections.");

        foreach (var tenant in features.GetChildren())
        {
            if (!Guid.TryParseExact(tenant.Key, "D", out var gymId) || gymId == Guid.Empty)
                throw new InvalidOperationException("GymFeatures contains an invalid GymId.");

            if (!string.IsNullOrEmpty(tenant.Value))
                throw new InvalidOperationException("Each GymFeatures tenant must contain feature settings.");

            var settings = tenant.GetChildren().ToArray();
            if (settings.Any(section => !RecognizedFeatures.Contains(section.Key)))
                throw new InvalidOperationException($"GymFeatures:{gymId:D} contains an unrecognized feature setting.");

            ReadFeature(settings, "ErpEnabled", gymId, _enabledGyms);
            ReadFeature(settings, "TemporaryStudentAppAccessWithoutValidEnrollment", gymId,
                _studentAppAccessWithoutEnrollmentGyms);
        }
    }

    public bool IsEnabled(Guid gymId) => _enabledGyms.Contains(gymId);

    public bool AllowsStudentAppAccessWithoutValidEnrollment(Guid gymId) =>
        _studentAppAccessWithoutEnrollmentGyms.Contains(gymId);

    private static void ReadFeature(
        IConfigurationSection[] settings,
        string feature,
        Guid gymId,
        HashSet<Guid> enabledGyms)
    {
        var setting = settings.FirstOrDefault(section =>
            string.Equals(section.Key, feature, StringComparison.OrdinalIgnoreCase));
        if (setting is null)
            return;

        if (setting.GetChildren().Any() || !bool.TryParse(setting.Value, out var isEnabled))
            throw new InvalidOperationException($"GymFeatures:{gymId:D}:{feature} must be true or false.");

        if (isEnabled)
            enabledGyms.Add(gymId);
    }
}
