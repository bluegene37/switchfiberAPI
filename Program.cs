using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Dapper;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.OpenApi;
using QuestPDF.Infrastructure;
using Scalar.AspNetCore;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Configuration;
using SwitchReadApi.Data;
using SwitchReadApi.Endpoints;
using SwitchReadApi.Services;

QuestPDF.Settings.License = LicenseType.Community;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.SectionName));
builder.Services.Configure<CachingOptions>(builder.Configuration.GetSection(CachingOptions.SectionName));
builder.Services.Configure<CorsOptions>(builder.Configuration.GetSection(CorsOptions.SectionName));
builder.Services.Configure<AuditOptions>(builder.Configuration.GetSection(AuditOptions.SectionName));
builder.Services.Configure<ImagesOptions>(builder.Configuration.GetSection(ImagesOptions.SectionName));
builder.Services.Configure<SecurityOptions>(builder.Configuration.GetSection(SecurityOptions.SectionName));
builder.Services.Configure<PasswordAuthOptions>(builder.Configuration.GetSection(PasswordAuthOptions.SectionName));
builder.Services.Configure<GpsAuthOptions>(builder.Configuration.GetSection(GpsAuthOptions.SectionName));
builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection(EmailOptions.SectionName));
builder.Services.Configure<ResendOptions>(builder.Configuration.GetSection(ResendOptions.SectionName));
builder.Services.Configure<SmsOptions>(builder.Configuration.GetSection(SmsOptions.SectionName));
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 30L * 1024L * 1024L;
});

builder.Services.AddSingleton<SqlConnectionFactory>();
builder.Services.AddSingleton<WatermarkSnapshotCache>();
builder.Services.AddSingleton<AuditUserCache>();
builder.Services.AddSingleton<AuditWriter>();
builder.Services.AddSingleton<EmailLogWriter>();
builder.Services.AddSingleton<IntegrationSecretProtector>();
builder.Services.AddSingleton<SettingsAdminAuthService>();
builder.Services.AddSingleton<IntegrationConfigStore>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<IntegrationConfigStore>());
builder.Services.AddSingleton<ServiceOrderImageStorage>();
builder.Services.AddHttpClient("Resend");
builder.Services.AddHttpClient("Itexmo");
builder.Services.AddHttpClient("Semaphore");
builder.Services.AddHttpClient("M360");
builder.Services.AddHttpClient("IntegrationHealth");
builder.Services.AddHttpClient(GpsBearerAuthService.JwksHttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddSingleton<GpsBearerAuthService>();
builder.Services.AddSingleton<IGpsRepository, SqlGpsRepository>();
builder.Services.AddSingleton<TransactionalEmailService>();
builder.Services.AddSingleton<IPasswordLifecycleRepository, SqlPasswordLifecycleRepository>();
builder.Services.AddSingleton<IPasswordEmailSender, TransactionalPasswordEmailSender>();
builder.Services.AddSingleton<IPasswordTelemetrySink, DefaultPasswordTelemetrySink>();
builder.Services.AddSingleton<PasswordLifecycleService>();
builder.Services.AddSingleton<SmsService>();
builder.Services.AddSingleton<JobOrderContractPdfService>();
builder.Services.AddSingleton<JobOrderWorkflowService>();
builder.Services.AddSingleton<CdcAuditCollectorService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CdcAuditCollectorService>());
builder.Services.AddSingleton<GpsRollupService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<GpsRollupService>());
builder.Services.AddSingleton<HostServiceInspector>();
builder.Services.AddSingleton<InventoryService>();
builder.Services.AddMemoryCache();
builder.Services.AddProblemDetails();

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    options.KnownProxies.Add(IPAddress.Loopback);
    options.KnownProxies.Add(IPAddress.IPv6Loopback);
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        var retryAfterSeconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
            ? Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))
            : 60;
        context.HttpContext.Response.Headers["Retry-After"] = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);

        await Results.Problem(
            statusCode: StatusCodes.Status429TooManyRequests,
            title: "Too many requests",
            detail: $"Rate limit exceeded. Retry after {retryAfterSeconds} seconds.")
            .ExecuteAsync(context.HttpContext);
    };

    options.AddPolicy("AuthEndpoints", context =>
    {
        var clientIp = AuditRequestContext.ResolveClientIp(context) ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            $"auth:{clientIp}",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
    });

    options.AddPolicy("ContractPdf", context =>
    {
        var clientIp = AuditRequestContext.ResolveClientIp(context) ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            $"contract-pdf:{clientIp}",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
    });
});

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
});

builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(["application/json", "application/problem+json"]);
});
builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);

var cachingOptions = builder.Configuration.GetSection(CachingOptions.SectionName).Get<CachingOptions>() ?? new CachingOptions();
var auditOptions = builder.Configuration.GetSection(AuditOptions.SectionName).Get<AuditOptions>() ?? new AuditOptions();
builder.Services.AddOutputCache(options =>
{
    options.SizeLimit = cachingOptions.SizeLimitMb * 1024L * 1024L;
    options.MaximumBodySize = cachingOptions.MaximumBodySizeMb * 1024L * 1024L;
    options.AddPolicy("UnpagedList", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.UnpagedTtlSeconds),
        TimeSpan.FromSeconds(cachingOptions.PagedTtlSeconds)));
    options.AddPolicy("PagedList", new ReadOutputCachePolicy(TimeSpan.FromSeconds(cachingOptions.PagedTtlSeconds)));
    options.AddPolicy("V1QueryOnly", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.PagedTtlSeconds),
        skipWhenNoQueryParams: true));
    options.AddPolicy("SingleItem", new ReadOutputCachePolicy(TimeSpan.FromSeconds(cachingOptions.SingleItemTtlSeconds)));
    options.AddPolicy("StatusList", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.PagedTtlSeconds),
        tag: StatusEndpoints.StatusCacheTag));
    options.AddPolicy("StatusItem", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.SingleItemTtlSeconds),
        tag: StatusEndpoints.StatusCacheTag));
    options.AddPolicy("AuditList", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(auditOptions.CacheTtlSeconds),
        tag: AuditWriter.AuditCacheTag));
    options.AddPolicy("TeamsList", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.PagedTtlSeconds),
        tag: TeamsEndpoints.TeamsCacheTag));
    options.AddPolicy("AssignmentsList", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.SingleItemTtlSeconds),
        tag: AssignmentsEndpoints.AssignmentsCacheTag));
    options.AddPolicy("JobOrdersList", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.PagedTtlSeconds),
        tag: JobOrdersEndpoints.JobOrdersCacheTag));
    options.AddPolicy("JobOrdersItem", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.SingleItemTtlSeconds),
        tag: JobOrdersEndpoints.JobOrdersCacheTag));
    options.AddPolicy("ServiceOrdersList", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.PagedTtlSeconds),
        tag: ServiceOrdersEndpoints.ServiceOrdersCacheTag));
    options.AddPolicy("ServiceOrdersItem", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.SingleItemTtlSeconds),
        tag: ServiceOrdersEndpoints.ServiceOrdersCacheTag));
    options.AddPolicy("WorkClocksList", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(10),
        tag: WorkClocksEndpoints.WorkClocksCacheTag));
    options.AddPolicy("BillingDetailsList", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.PagedTtlSeconds),
        tag: BillingDetailsEndpoints.BillingDetailsCacheTag));
    options.AddPolicy("BillingDetailsItem", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.SingleItemTtlSeconds),
        tag: BillingDetailsEndpoints.BillingDetailsCacheTag));
    options.AddPolicy("RadiusUserList", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.PagedTtlSeconds),
        tag: RadiusUserEndpoints.RadiusUserCacheTag));
    options.AddPolicy("RadiusUserItem", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.SingleItemTtlSeconds),
        tag: RadiusUserEndpoints.RadiusUserCacheTag));
    options.AddPolicy("SmsTemplatesList", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.PagedTtlSeconds),
        tag: SmsEndpoints.SmsTemplatesCacheTag));
    options.AddPolicy("EmailTemplatesList", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.PagedTtlSeconds),
        tag: EmailEndpoints.EmailTemplatesCacheTag));
    options.AddPolicy("GpsLiveList", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(3),
        tag: GpsEndpoints.GpsLiveCacheTag));
    options.AddPolicy("GpsConfig", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(30),
        tag: GpsEndpoints.GpsConfigCacheTag));
    options.AddPolicy("InventoryList", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.PagedTtlSeconds),
        tag: InventoryService.InventoryCacheTag));
    options.AddPolicy("InventoryItem", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.SingleItemTtlSeconds),
        tag: InventoryService.InventoryCacheTag));
});

var corsOptions = builder.Configuration.GetSection(CorsOptions.SectionName).Get<CorsOptions>() ?? new CorsOptions();
builder.Services.AddCors(options =>
{
    options.AddPolicy("SwitchCors", policy =>
    {
        if (corsOptions.AllowedOrigins.Length > 0)
        {
            policy.WithOrigins(corsOptions.AllowedOrigins)
                  .AllowCredentials()
                  .AllowAnyHeader()
                  .WithMethods("GET", "HEAD", "OPTIONS", "POST", "PUT", "PATCH", "DELETE")
                  .WithExposedHeaders("Content-Disposition", "Content-Length", "Content-Type", "ETag", "Location", "X-Total-Count", "X-ReadApi-Source", "X-Elapsed-Ms", "X-Api-Version", "X-Cache-Status", "X-Email-Notification", "X-Sms-Notification")
                  .SetPreflightMaxAge(TimeSpan.FromMinutes(10));
        }
    });
});

builder.Services.AddOpenApi("v2", options =>
{
    options.ShouldInclude = description =>
        (description.RelativePath ?? string.Empty)
            .TrimStart('/')
            .StartsWith("api/v2/", StringComparison.OrdinalIgnoreCase);

    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "SwitchFiber API v2";
        document.Info.Version = "v2";
        document.Servers = [];
        return Task.CompletedTask;
    });

    options.AddOperationTransformer((operation, context, _) =>
    {
        OpenApiExtensions.AddCommonQueryParameters(operation, context);
        return Task.CompletedTask;
    });
});

builder.Services.AddOpenApi("v1", options =>
{
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "SwitchFiber Read/Write API (All Routes)";
        document.Info.Version = "v1";
        document.Servers = [];
        return Task.CompletedTask;
    });

    options.AddOperationTransformer((operation, context, _) =>
    {
        OpenApiExtensions.AddCommonQueryParameters(operation, context);
        return Task.CompletedTask;
    });
});

var app = builder.Build();

app.UseForwardedHeaders();
app.UseExceptionHandler();

app.Use(async (context, next) =>
{
    var sw = Stopwatch.StartNew();
    var apiVersion = context.Request.Path.StartsWithSegments("/api/v2", StringComparison.OrdinalIgnoreCase)
        ? "v2"
        : "v1";

    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["X-ReadApi-Source"] = "SwitchReadApi";
    context.Response.Headers["X-Api-Version"] = apiVersion;
    context.Response.OnStarting(() =>
    {
        sw.Stop();
        context.Response.Headers["X-Elapsed-Ms"] = sw.ElapsedMilliseconds.ToString();
        return Task.CompletedTask;
    });

    await next();

    if (sw.ElapsedMilliseconds > 1000)
    {
        app.Logger.LogWarning(
            "Slow request {Method} {Path}{Query} took {ElapsedMs} ms (Status {StatusCode})",
            context.Request.Method,
            context.Request.Path,
            RedactSensitiveQueryString(context.Request.QueryString),
            sw.ElapsedMilliseconds,
            context.Response.StatusCode);
    }
});

app.UseCors("SwitchCors");
app.UseRateLimiter();
app.UseResponseCompression();
app.Use(async (context, next) =>
{
    if (GpsEndpoints.RequiresBearerAuthCheck(context.Request))
    {
        var gpsAuth = context.RequestServices.GetRequiredService<GpsBearerAuthService>();
        var validation = await gpsAuth.ValidateHttpContextAsync(context, context.RequestAborted);
        if (!validation.Valid)
        {
            await GpsBearerAuthService.WriteFailureAsync(context, validation);
            return;
        }

        if (validation.Claims is not null)
        {
            context.Items[GpsBearerAuthService.ClaimsItemKey] = validation.Claims;
        }
    }

    if (SmsEndpoints.RequiresPreCacheApiKeyCheck(context.Request))
    {
        var smsService = context.RequestServices.GetRequiredService<SmsService>();
        if (!SmsEndpoints.IsValidApiKeyIfConfigured(context.Request.Headers, smsService.Options))
        {
            await Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Unauthorized SMS gateway request",
                detail: "Missing or invalid SMS API key. Provide X-Sms-Api-Key or Authorization: Bearer <key>.")
                .ExecuteAsync(context);
            return;
        }
    }

    await next();
});
app.UseOutputCache();

if (!app.Environment.IsProduction())
{
    app.MapOpenApi("/openapi/{documentName}.json");
    app.MapOpenApi("/api/v2/openapi/{documentName}.json");

    app.MapScalarApiReference("/scalar/v1", options => options
        .WithTitle("SwitchFiber API v1")
        .WithOpenApiRoutePattern("/openapi/{documentName}.json")
        .AddDocument("v1", "SwitchFiber API v1", isDefault: true)
        .WithDynamicBaseServerUrl(true));

    Action<ScalarOptions> configureScalarV2 = options => options
        .WithTitle("SwitchFiber API v2")
        .WithOpenApiRoutePattern("/api/v2/openapi/{documentName}.json")
        .AddDocument("v2", "SwitchFiber API v2", isDefault: true)
        .WithDynamicBaseServerUrl(true);

    app.MapScalarApiReference("/scalar/v2", configureScalarV2);
    app.MapScalarApiReference("/api/v2/docs", configureScalarV2);
}

IResult BuildHealthResult(string version) => Results.Ok(new
{
    status = "healthy",
    service = "SwitchReadApi",
    apiVersion = version,
    environment = app.Environment.EnvironmentName,
    timestampUtc = DateTime.UtcNow
});

async Task<IResult> CheckDatabaseHealthAsync(string version, SqlConnectionFactory db, AuditWriter auditWriter, CancellationToken ct)
{
    var sw = Stopwatch.StartNew();
    try
    {
        await using var conn = db.CreateConnection();
        await conn.OpenAsync(ct);
        await conn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT 1", commandTimeout: 10, cancellationToken: ct));
        sw.Stop();
        return Results.Ok(new
        {
            status = "healthy",
            apiVersion = version,
            database = db.GetSafeDatabaseName(),
            latencyMs = sw.ElapsedMilliseconds,
            directAuditWriteFailures = auditWriter.DirectWriteFailures
        });
    }
    catch (Exception ex)
    {
        sw.Stop();
        app.Logger.LogError(
            ex,
            "Database health check failed for {ApiVersion} ({Database}) after {ElapsedMs} ms.",
            version,
            db.GetSafeDatabaseName(),
            sw.ElapsedMilliseconds);
        return Results.Json(
            new
            {
                status = "unhealthy",
                apiVersion = version,
                database = db.GetSafeDatabaseName(),
                latencyMs = sw.ElapsedMilliseconds,
                error = ex.GetType().Name,
                directAuditWriteFailures = auditWriter.DirectWriteFailures
            },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}

app.MapGet("/health", () => BuildHealthResult("v1")).WithTags("Health");
app.MapGet("/api/v2/health", () => BuildHealthResult("v2")).WithTags("Health v2");

app.MapGet("/health/db", (SqlConnectionFactory db, AuditWriter auditWriter, CancellationToken ct) =>
    CheckDatabaseHealthAsync("v1", db, auditWriter, ct)).WithTags("Health");
app.MapGet("/api/v2/health/db", (SqlConnectionFactory db, AuditWriter auditWriter, CancellationToken ct) =>
    CheckDatabaseHealthAsync("v2", db, auditWriter, ct)).WithTags("Health v2");

app.MapPaymentsEndpoints();
app.MapInvoicesEndpoints();
app.MapServiceOrdersEndpoints();
app.MapDiscountsEndpoints();
app.MapBillingDetailsEndpoints();
app.MapRadiusUserEndpoints();
app.MapJobOrdersEndpoints();
app.MapApplicationsEndpoints();
app.MapStatusEndpoints();
app.MapAuditLogsEndpoints();
app.MapTeamsEndpoints();
app.MapAssignmentsEndpoints();
app.MapWorkClocksEndpoints();
app.MapSmsEndpoints();
app.MapEmailEndpoints();
app.MapIntegrationSettingsEndpoints();
app.MapAuthPasswordEndpoints();
app.MapGpsEndpoints();
app.MapServicesEndpoints();
app.MapInventoryEndpoints();
app.MapLcpNapLocationsEndpoints();

app.Run();

public partial class Program
{
    private static readonly HashSet<string> SensitiveQueryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "secret",
        "token",
        "key",
        "apikey",
        "api_key",
        "password"
    };

    internal static string RedactSensitiveQueryString(QueryString queryString)
    {
        if (!queryString.HasValue || string.IsNullOrEmpty(queryString.Value))
        {
            return string.Empty;
        }

        var parsed = QueryHelpers.ParseQuery(queryString.Value);
        if (parsed.Count == 0)
        {
            return queryString.Value;
        }

        var sb = new StringBuilder(queryString.Value.Length);
        var first = true;
        foreach (var kvp in parsed)
        {
            var isSensitive = SensitiveQueryKeys.Contains(kvp.Key);
            var values = kvp.Value;
            if (values.Count == 0)
            {
                sb.Append(first ? '?' : '&');
                first = false;
                sb.Append(Uri.EscapeDataString(kvp.Key));
                if (isSensitive)
                {
                    sb.Append("=[REDACTED]");
                }

                continue;
            }

            foreach (var v in values)
            {
                sb.Append(first ? '?' : '&');
                first = false;
                sb.Append(Uri.EscapeDataString(kvp.Key));
                sb.Append('=');
                sb.Append(isSensitive ? "[REDACTED]" : Uri.EscapeDataString(v ?? string.Empty));
            }
        }

        return sb.ToString();
    }
}
