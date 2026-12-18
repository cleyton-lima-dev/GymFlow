using System.Security.Principal;
using System.Text.Json;
using GymFlow.AccessAgent.Offline;
using GymFlow.AccessAgent.Security;
using Microsoft.Data.Sqlite;

namespace GymFlow.AccessAgent;

internal static class UpgradeReadiness
{
    internal const string Argument = "--upgrade-readiness";

    internal static async Task RunServiceAsync(string nonce)
    {
        if (!Guid.TryParseExact(nonce, "N", out _) ||
            !WindowsIdentity.GetCurrent().User!.IsWellKnown(WellKnownSidType.LocalServiceSid))
            return;

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = AppContext.BaseDirectory,
            Args = []
        });
        builder.Services.AddWindowsService();
        builder.Services.AddSingleton(new ProbeRequest(nonce));
        builder.Services.AddHostedService<Probe>();
        using var host = builder.Build();
        await host.RunAsync();
    }

    private sealed record ProbeRequest(string Nonce);

    private sealed class Probe(IConfiguration configuration, ProbeRequest request, IHostApplicationLifetime lifetime) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                if (!await CheckAsync(configuration, deadline.Token))
                    throw new InvalidOperationException("Readiness checks failed.");

                var directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "Avelri", "AccessAgent");
                var path = Path.Combine(directory, $"upgrade-readiness-{request.Nonce}.json");
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                await JsonSerializer.SerializeAsync(output, new { ProcessId = Environment.ProcessId, request.Nonce }, cancellationToken: deadline.Token);
            }
            catch (Exception)
            {
                // Leave the receipt absent on failure. Diagnostic exceptions can contain sensitive data.
            }

            try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            finally { lifetime.StopApplication(); }
        }
    }

    private static async Task<bool> CheckAsync(IConfiguration configuration, CancellationToken token)
    {
        if (!new WindowsLocalSensitiveDataProtector().HasReadableExistingLookupKey())
            return false;

        var credentials = await new WindowsAgentCredentialStore().LoadAsync(token);
        if (credentials is null || credentials.AgentId == Guid.Empty || credentials.GymId == Guid.Empty ||
            string.IsNullOrWhiteSpace(credentials.Secret) ||
            !Uri.TryCreate(credentials.ApiBaseUrl, UriKind.Absolute, out var api) ||
            api.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(api.UserInfo))
            return false;

        var options = new AccessOfflineStoreOptions();
        configuration.GetSection(AccessOfflineStoreOptions.SectionName).Bind(options);
        if (!string.Equals(Path.GetFullPath(options.DatabasePath), new AccessOfflineStoreOptions().DatabasePath,
                StringComparison.OrdinalIgnoreCase) || !File.Exists(options.DatabasePath))
            return false;

        await using var database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = options.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        await database.OpenAsync(token);
        await using var command = database.CreateCommand();
        command.CommandText = "PRAGMA quick_check(1);";
        return await command.ExecuteScalarAsync(token) is string result && result == "ok";
    }
}
