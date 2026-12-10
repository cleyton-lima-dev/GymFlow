using GymFlow.Application.DependencyInjection;
using GymFlow.Infrastructure.DependencyInjection;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using System.Text;
using GymFlow.Application.Interfaces.Repositories;
using System.Security.Claims;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using GymFlow.Api.ExceptionHandling;
using GymFlow.Application.Services;
using GymFlow.Domain.Enums;
using GymFlow.Api.BackgroundServices;
using GymFlow.Api.Platform;
using GymFlow.Api.Services;
using GymFlow.Api.Authorization;
using GymFlow.Api.Maintenance;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddHostedService<StudentLifecycleBackgroundService>();
builder.Services.AddHostedService<StudentImportCleanupService>();
builder.Services.AddScoped<StudentImportService>();
builder.Services.AddScoped<MigrationService>();
builder.Services.AddScoped<StudentAccessRecoveryService>();
builder.Services.AddScoped<ErpEnabledFilter>();
builder.Services.AddScoped<ErpReportFilter>();
builder.Services.AddScoped<ErpMetadataAccess>();
builder.Services.AddScoped<GymMaintenanceService>();

// Add services to the container.

builder.Services.AddControllers();

builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();
builder.Services.AddSwaggerGen(options =>
{
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        Description = "Informe o JWT para acessar endpoints protegidos."
    });

    options.AddSecurityRequirement(document =>
        new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference("Bearer", document)] = []
        });
});

var jwtKey = builder.Configuration["Jwt:Key"];

if (string.IsNullOrWhiteSpace(jwtKey))
{
    throw new InvalidOperationException(
        "Jwt:Key nÃ£o configurada.");
}

if (Encoding.UTF8.GetByteCount(jwtKey) < 32)
{
    throw new InvalidOperationException(
        "Jwt:Key deve possuir pelo menos 32 bytes.");
}

var jwtIssuer = builder.Configuration["Jwt:Issuer"];

if (string.IsNullOrWhiteSpace(jwtIssuer))
{
    throw new InvalidOperationException(
        "Jwt:Issuer nÃ£o configurado.");
}

var jwtAudience = builder.Configuration["Jwt:Audience"];

if (string.IsNullOrWhiteSpace(jwtAudience))
{
    throw new InvalidOperationException(
        "Jwt:Audience nÃ£o configurado.");
}

var jwtExpirationRaw =
    builder.Configuration["Jwt:ExpirationMinutes"];

if (!int.TryParse(
        jwtExpirationRaw,
        out var jwtExpirationMinutes) ||
    jwtExpirationMinutes <= 0)
{
    throw new InvalidOperationException(
        "Jwt:ExpirationMinutes deve ser um inteiro maior que zero.");
}

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtIssuer,

            ValidateAudience = true,
            ValidAudience = jwtAudience,

            ValidateLifetime = true,

            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(jwtKey))
        };
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                var logger =
                    context.HttpContext.RequestServices
                        .GetRequiredService<ILoggerFactory>()
                        .CreateLogger("JwtValidation");

                var principalIdClaim =
                    context.Principal?
                        .FindFirst(ClaimTypes.NameIdentifier)?
                        .Value;

                var gymIdClaim =
                    context.Principal?
                        .FindFirst("gym_id")?
                        .Value;

                if (!Guid.TryParse(
                        principalIdClaim,
                        out var principalId) ||
                    principalId == Guid.Empty ||
                    !Guid.TryParse(
                        gymIdClaim,
                        out var gymId) ||
                    gymId == Guid.Empty)
                {
                    logger.LogWarning(
                        "Token rejeitado por claims invÃ¡lidas. IP: {ClientIp}",
                        GetClientIp(context.HttpContext));

                    context.Fail(
                        "Token sem identificaÃ§Ã£o vÃ¡lida.");

                    return;
                }

                var identityType =
                    context.Principal?
                        .FindFirst("identity_type")?
                        .Value;

                if (string.Equals(
                        identityType,
                        "access_agent",
                        StringComparison.Ordinal))
                {
                    var accessAgentRepository =
                        context.HttpContext
                            .RequestServices
                            .GetRequiredService<IAccessAgentRepository>();

                    var agent =
                        await accessAgentRepository.GetByIdAsync(
                            principalId,
                            gymId);

                    if (agent is null || !agent.IsActive)
                    {
                        logger.LogWarning(
                            "Token rejeitado para agente inativo ou inexistente. AgentId: {AgentId}, GymId: {GymId}",
                            principalId,
                            gymId);

                        context.Fail(
                            "Agente inativo ou inexistente.");

                        return;
                    }

                    var credentialVersionClaim =
                        context.Principal?
                            .FindFirst(
                                "agent_credential_version")
                            ?.Value;

                    if (!long.TryParse(
                            credentialVersionClaim,
                            out var tokenCredentialVersion) ||
                        tokenCredentialVersion !=
                            agent.CredentialVersion)
                    {
                        logger.LogWarning(
                            "Token rejeitado por versão de credencial inválida. AgentId: {AgentId}, GymId: {GymId}",
                            principalId,
                            gymId);

                        context.Fail(
                            "Credencial do agente foi substituída.");

                        return;
                    }

                    return;
                }

                var userRepository =
                    context.HttpContext
                        .RequestServices
                        .GetRequiredService<IUserRepository>();

                var isActive =
                    await userRepository.IsActiveAsync(
                        principalId,
                        gymId);

                if (!isActive)
                {
                    logger.LogWarning(
                        "Token rejeitado para usuÃ¡rio inativo ou inexistente. UserId: {UserId}, GymId: {GymId}",
                        principalId,
                        gymId);

                    context.Fail(
                        "UsuÃ¡rio inativo ou inexistente.");

                    return;
                }

                var userVersionClaim = context.Principal?.FindFirst("credential_version")?.Value;
                var userTokenVersion = 0L;
                if (userVersionClaim is not null &&
                    !long.TryParse(userVersionClaim, out userTokenVersion))
                {
                    context.Fail("Versão de credencial inválida.");
                    return;
                }
                var db = context.HttpContext.RequestServices.GetRequiredService<GymFlow.Infrastructure.Data.AppDbContext>();
                var currentCredentialVersion = await db.Users.AsNoTracking()
                    .Where(x => x.Id == principalId && x.GymId == gymId)
                    .Select(x => x.CredentialVersion).SingleOrDefaultAsync();
                if (userTokenVersion != currentCredentialVersion)
                {
                    context.Fail("Credencial substituída.");
                    return;
                }

                var isStudent =
                    context.Principal?.IsInRole(
                        UserRole.Student.ToString()) == true;

                if (isStudent)
                {
                    var studentAccessService =
                        context.HttpContext
                            .RequestServices
                            .GetRequiredService<StudentAccessService>();

                    var canAccessApplication =
                        await studentAccessService
                            .CanAccessApplicationAsync(
                                principalId,
                                gymId);

                    if (!canAccessApplication)
                    {
                        logger.LogWarning(
                            "Token rejeitado pela política de acesso do aluno. UserId: {UserId}, GymId: {GymId}",
                            principalId,
                            gymId);

                        context.Fail(
                            "Aluno sem permissão de acesso ao aplicativo.");

                        return;
                    }
                }
            }
        };
    });

builder.Services.AddAvelriPlatform(builder.Configuration);

var configuredCorsOrigins =
    builder.Configuration["Cors:AllowedOrigins"]?
        .Split(
            ',',
            StringSplitOptions.RemoveEmptyEntries |
            StringSplitOptions.TrimEntries)
    ?? [];

builder.Services.AddCors(options =>
{
    options.AddPolicy("AvelriWeb", policy =>
    {
        policy
            .SetIsOriginAllowed(origin =>
            {
                if (configuredCorsOrigins.Contains(
                        origin,
                        StringComparer.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (!builder.Environment.IsDevelopment())
                {
                    return false;
                }

                if (!Uri.TryCreate(
                        origin,
                        UriKind.Absolute,
                        out var uri))
                {
                    return false;
                }

                return uri.Host.Equals(
                           "localhost",
                           StringComparison.OrdinalIgnoreCase)
                       || uri.Host == "127.0.0.1";
            })
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(
        "AccessAgentOnly",
        policy =>
        {
            policy.RequireAuthenticatedUser();

            policy.RequireClaim(
                "identity_type",
                "access_agent");

            policy.RequireRole(
                "AccessAgent");
        });
});

builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("offline-revalidation", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            (context.User.FindFirst("gym_id")?.Value, context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 4,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    options.RejectionStatusCode =
        StatusCodes.Status429TooManyRequests;

    options.AddPolicy(
        "login",
        httpContext =>
        {
            var clientIp = GetClientIp(httpContext);

            return RateLimitPartition
                .GetFixedWindowLimiter(
                    partitionKey: clientIp,
                    factory: _ =>
                        new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = 10,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0,
                            QueueProcessingOrder =
                                QueueProcessingOrder.OldestFirst,
                            AutoReplenishment = true
                        });
        });

    options.OnRejected =
        async (context, cancellationToken) =>
        {
            if (context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?
                .PolicyName == "offline-revalidation")
            {
                await context.HttpContext.Response.WriteAsJsonAsync(
                    new { message = "Limite de revalidação atingido." }, cancellationToken);
                return;
            }

            var logger =
                context.HttpContext.RequestServices
                    .GetRequiredService<ILoggerFactory>()
                    .CreateLogger("LoginRateLimiter");

            logger.LogWarning(
            "Rate limit de login acionado. IP: {ClientIp}",
             GetClientIp(context.HttpContext));

            context.HttpContext.Response.StatusCode =
                StatusCodes.Status429TooManyRequests;

            await context.HttpContext.Response
                .WriteAsJsonAsync(
                    new
                    {
                        message =
                            "Muitas tentativas de login. Tente novamente em instantes."
                    },
                    cancellationToken);
        };
});

var app = builder.Build();

app.UseExceptionHandler();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();

    app.UseSwagger();
    app.UseSwaggerUI();
}

if (!app.Environment.IsDevelopment() &&
    string.IsNullOrWhiteSpace(
        Environment.GetEnvironmentVariable("FLY_APP_NAME")))
{
    app.UseHttpsRedirection();
}

app.UseCors("AvelriWeb");

app.UseRouting();

app.UseAuthentication();
app.UseRateLimiter();

app.UseMiddleware<GymMaintenanceMiddleware>();

app.UseAuthorization();

app.MapControllers();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }))
    .AllowAnonymous();

if (args.Contains("--bootstrap-platform-operator", StringComparer.Ordinal))
{
    await PlatformBootstrap.RunAsync(app);
    return;
}

// The cutover process can require a tenant to be blocked before this process
// starts accepting requests. A missing or inactive row aborts startup.
var requiredMaintenance = app.Configuration.GetSection("Maintenance:RequiredAtStartup").Get<string[]>() ?? [];
if (requiredMaintenance.Length > 0)
{
    await using var scope = app.Services.CreateAsyncScope();
    var maintenance = scope.ServiceProvider.GetRequiredService<GymMaintenanceService>();
    foreach (var raw in requiredMaintenance)
    {
        if (!Guid.TryParse(raw, out var gymId) || gymId == Guid.Empty)
            throw new InvalidOperationException("Academia obrigatória não está em manutenção; inicialização recusada.");
        var state = await maintenance.GetAsync(gymId);
        if (state?.IsActive != true || state.AllowedAdminUserId is not { } adminId ||
            !await maintenance.IsAllowedAsync(gymId, adminId))
            throw new InvalidOperationException("Academia obrigatória não está em manutenção com Admin válido; inicialização recusada.");
    }
}

app.Run();

static string GetClientIp(HttpContext httpContext)
{
    if (!string.IsNullOrWhiteSpace(
            Environment.GetEnvironmentVariable("FLY_APP_NAME")))
    {
        var flyClientIp =
            httpContext.Request.Headers["Fly-Client-IP"].ToString();

        if (!string.IsNullOrWhiteSpace(flyClientIp))
        {
            return flyClientIp;
        }
    }

    return httpContext.Connection.RemoteIpAddress?.ToString()
        ?? "unknown";
}

public partial class Program { }
