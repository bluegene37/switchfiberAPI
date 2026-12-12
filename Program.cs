using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Microsoft.AspNetCore.ResponseCompression;
using Scalar.AspNetCore;
using SwitchReadApi.Common;
using SwitchReadApi.Configuration;
using SwitchReadApi.Data;
using SwitchReadApi.Endpoints;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.SectionName));
builder.Services.Configure<CachingOptions>(builder.Configuration.GetSection(CachingOptions.SectionName));
builder.Services.Configure<CorsOptions>(builder.Configuration.GetSection(CorsOptions.SectionName));

builder.Services.AddSingleton<SqlConnectionFactory>();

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
builder.Services.AddOutputCache(options =>
{
    options.SizeLimit = cachingOptions.SizeLimitMb * 1024L * 1024L;
    options.MaximumBodySize = cachingOptions.MaximumBodySizeMb * 1024L * 1024L;
    options.AddPolicy("UnpagedList", new ReadOutputCachePolicy(
        TimeSpan.FromSeconds(cachingOptions.UnpagedTtlSeconds),
        TimeSpan.FromSeconds(cachingOptions.PagedTtlSeconds)));
    options.AddPolicy("PagedList", new ReadOutputCachePolicy(TimeSpan.FromSeconds(cachingOptions.PagedTtlSeconds)));
    options.AddPolicy("SingleItem", new ReadOutputCachePolicy(TimeSpan.FromSeconds(cachingOptions.SingleItemTtlSeconds)));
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
                  .WithMethods("GET", "HEAD", "OPTIONS")
                  .WithExposedHeaders("Content-Disposition", "Content-Length", "Content-Type", "X-Total-Count", "X-ReadApi-Source", "X-Elapsed-Ms")
                  .SetPreflightMaxAge(TimeSpan.FromMinutes(10));
        }
    });
});

builder.Services.AddOpenApi();

var app = builder.Build();

app.Use(async (context, next) =>
{
    var sw = Stopwatch.StartNew();
    context.Response.Headers["X-ReadApi-Source"] = "SwitchReadApi";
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
            "Slow read {Method} {Path}{Query} took {ElapsedMs} ms (Status {StatusCode})",
            context.Request.Method,
            context.Request.Path,
            context.Request.QueryString,
            sw.ElapsedMilliseconds,
            context.Response.StatusCode);
    }
});

app.UseCors("SwitchCors");
app.UseResponseCompression();
app.UseOutputCache();

if (app.Environment.IsDevelopment() || app.Environment.IsStaging())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

app.MapGet("/health", () => Results.Ok(new
{
    status = "healthy",
    service = "SwitchReadApi",
    environment = app.Environment.EnvironmentName,
    timestampUtc = DateTime.UtcNow
})).WithTags("Health");

app.MapGet("/health/db", async (SqlConnectionFactory db, CancellationToken ct) =>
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
            database = db.GetSafeDatabaseName(),
            latencyMs = sw.ElapsedMilliseconds
        });
    }
    catch (Exception ex)
    {
        sw.Stop();
        return Results.Json(
            new
            {
                status = "unhealthy",
                database = db.GetSafeDatabaseName(),
                latencyMs = sw.ElapsedMilliseconds,
                error = ex.GetType().Name
            },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).WithTags("Health");

app.MapPaymentsEndpoints();
app.MapInvoicesEndpoints();
app.MapServiceOrdersEndpoints();
app.MapDiscountsEndpoints();
app.MapBillingDetailsEndpoints();
app.MapJobOrdersEndpoints();
app.MapApplicationsEndpoints();

app.Run();
