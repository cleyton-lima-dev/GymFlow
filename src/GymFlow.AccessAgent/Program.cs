using GymFlow.AccessAgent;
using GymFlow.AccessAgent.Abstractions;
using GymFlow.AccessAgent.Adapters.Toletus;
using GymFlow.AccessAgent.Api;
using GymFlow.AccessAgent.ControlPlane;
using GymFlow.AccessAgent.Offline;
using GymFlow.AccessAgent.Security;
using GymFlow.AccessAgent.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.WindowsServices;

if (args.Length > 0 && args[0] == UpgradeReadiness.Argument)
{
    if (args.Length == 2)
        await UpgradeReadiness.RunServiceAsync(args[1]);
    return;
}

if (OfflineEmergencyCommand.IsRequested(args))
{
    Environment.ExitCode = await OfflineEmergencyCommand.RunAsync(args);
    return;
}

var pairingMode =
    AgentPairingBootstrap
        .IsPairingRequested(args);

var hostArgs =
    pairingMode
        ? args
            .Where(
                argument =>
                    !string.Equals(
                        argument,
                        "--pair",
                        StringComparison.OrdinalIgnoreCase))
            .ToArray()
        : args;

var builder =
    Host.CreateApplicationBuilder(
        hostArgs);

builder.Services.AddWindowsService(options =>
{
    options.ServiceName =
        "Avelri Access Agent";
});

builder.Services
    .AddHttpClient<
        IAvelriAccessApiClient,
        AvelriAccessApiClient>();

builder.Services
    .AddHttpClient<
        IAccessAgentPairingClient,
        AccessAgentPairingClient>();

builder.Services
    .AddSingleton<
        IAgentCredentialStore,
        WindowsAgentCredentialStore>();

builder.Services
    .AddSingleton<
        ILocalAgentStateProbe,
        FileSystemLocalAgentStateProbe>();

builder.Services
    .AddSingleton<
        ILocalSensitiveDataProtector,
        WindowsLocalSensitiveDataProtector>();

builder.Services.AddSingleton<AccessDecisionService>();
builder.Services.AddSingleton<IAccessDecisionService>(services =>
    services.GetRequiredService<AccessDecisionService>());

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IPinAttemptLimiter, SqlitePinAttemptLimiter>();

builder.Services
    .AddSingleton<
        IAgentSessionService,
        AgentSessionService>();

builder.Services
    .AddSingleton<
        IAccessOperationalHealthStore,
        InMemoryAccessOperationalHealthStore>();

builder.Services.Configure<ToletusLiteNet2Options>(
    builder.Configuration.GetSection(
        ToletusLiteNet2Options.SectionName));

builder.Services
    .AddSingleton<
        IAccessDeviceAdapter,
        ToletusLiteNet2Adapter>();

builder.Services.Configure<AccessOfflineStoreOptions>(
    builder.Configuration.GetSection(
        AccessOfflineStoreOptions.SectionName));

builder.Services.AddSingleton<SqliteAccessOfflineStore>();
builder.Services.AddSingleton<IAccessOfflineStore>(services => services.GetRequiredService<SqliteAccessOfflineStore>());
builder.Services.AddSingleton<IOfflineAuthorizationJournal>(services =>
    services.GetRequiredService<SqliteAccessOfflineStore>());

builder.Services
    .AddSingleton<
        IPhysicalPassageOfflineStore,
        SqlitePhysicalPassageOfflineStore>();

builder.Services
    .AddSingleton<
        IAccessReleaseControl,
        SqliteAccessReleaseControl>();

builder.Services.Configure<AccessControlPlaneOptions>(
    builder.Configuration.GetSection(
        AccessControlPlaneOptions.SectionName));

builder.Services
    .AddSingleton<
        IAccessControlPlaneSyncService,
        AccessControlPlaneSyncService>();

builder.Services
    .AddSingleton<
        IOfflineEventSyncService,
        OfflineEventSyncService>();

builder.Services
    .AddSingleton<
        IPhysicalPassageSyncService,
        PhysicalPassageSyncService>();

builder.Services
    .AddHostedService<Worker>();

builder.Services
    .AddHostedService<OfflineSyncWorker>();

builder.Services
    .AddHostedService<
        AccessControlPlaneSyncWorker>();

var host =
    builder.Build();

if (pairingMode)
{
    var credentialStore =
        host.Services
            .GetRequiredService<
                IAgentCredentialStore>();

    var pairingClient =
        host.Services
            .GetRequiredService<
                IAccessAgentPairingClient>();

    var localStateProbe =
        host.Services
            .GetRequiredService<
                ILocalAgentStateProbe>();

    var apiBaseUrl =
        builder.Configuration[
            "AvelriApi:BaseUrl"];

    Environment.ExitCode =
        await AgentPairingBootstrap
            .RunAsync(
                pairingClient,
                credentialStore,
                localStateProbe,
                apiBaseUrl,
                CancellationToken.None);

    return;
}

host.Run();
