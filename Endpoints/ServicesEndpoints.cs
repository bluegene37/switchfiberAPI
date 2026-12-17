using System.Data;
using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Configuration;
using SwitchReadApi.Data;
using SwitchReadApi.Models;
using SwitchReadApi.Services;

namespace SwitchReadApi.Endpoints;

public static class ServicesEndpoints
{
    private static readonly HashSet<string> AllowedActions =
        new(StringComparer.OrdinalIgnoreCase) { "start", "stop", "restart", "run-now" };

    public static void MapServicesEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/services").WithTags("Services v2");

        group.MapGet("/", async (
            [FromQuery] bool? fresh,
            SqlConnectionFactory db,
            HostServiceInspector inspector,
            CdcAuditCollectorService cdcService,
            GpsRollupService gpsRollupService,
            IntegrationConfigStore configStore,
            CancellationToken ct) =>
        {
            var isFresh = fresh == true;
            var envName = inspector.EnvironmentName;
            var queryEnv = string.Equals(envName, "Production", StringComparison.OrdinalIgnoreCase)
                ? "Production"
                : "Staging";

            var schemaReady = false;
            var dbConfigs = new Dictionary<string, ServiceControlRow>(StringComparer.OrdinalIgnoreCase);

            try
            {
                await using var conn = db.CreateConnection();
                await conn.OpenAsync(ct);

                schemaReady = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT CASE WHEN OBJECT_ID(N'dbo.ServiceControlConfigs', N'U') IS NOT NULL THEN 1 ELSE 0 END;",
                    commandTimeout: 10,
                    cancellationToken: ct)) == 1;

                if (schemaReady)
                {
                    var rows = await conn.QueryAsync<ServiceControlRow>(new CommandDefinition("""
                        SELECT
                            Id, EnvironmentName, ServiceKey, DisplayName, Category, RuntimeKind,
                            WindowsServiceName, HostConfigPath, Description, IsEnabled, DesiredState,
                            PollingIntervalSeconds, ScheduleDayOfMonth, ConfigJson,
                            RunNowRequestedUtc, RestartRequestedUtc, LastHeartbeatUtc,
                            LastRunStatus, LastRunMessage, UpdatedBy, UpdatedAtUtc
                        FROM dbo.ServiceControlConfigs
                        WHERE EnvironmentName = @EnvironmentName
                        ORDER BY Id ASC;
                        """,
                        new { EnvironmentName = queryEnv },
                        commandTimeout: db.CommandTimeoutSeconds,
                        cancellationToken: ct));

                    foreach (var row in rows)
                    {
                        dbConfigs[row.ServiceKey] = row;
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                schemaReady = false;
            }

            var isProd = string.Equals(queryEnv, "Production", StringComparison.OrdinalIgnoreCase);
            var apiV1HealthUrl = isProd
                ? "https://api.switchfiber.ph/health"
                : "https://staging-api.switchfiber.ph/health";
            var psServiceUrl = isProd
                ? "http://127.0.0.1:8080/probes/readiness"
                : "http://127.0.0.1:8082/probes/readiness";
            var psGatewayUrl = isProd
                ? "http://127.0.0.1:8081/health"
                : "http://127.0.0.1:8083/health";

            var probeApiV1Task = inspector.ProbeHttpAsync(apiV1HealthUrl, isFresh, ct);
            var probePsTask = inspector.ProbeHttpAsync(psServiceUrl, isFresh, ct);
            var probeGwTask = inspector.ProbeHttpAsync(psGatewayUrl, isFresh, ct);
            var winBillingTask = inspector.InspectWindowsServiceAsync("SwitchBillingService", ct);
            var winMyServiceTask = inspector.InspectWindowsServiceAsync("MyService", ct);
            var winRunnerTask = inspector.InspectWindowsServiceAsync("actions.runner.bluegene37-switchfiberAPI.switchfiber-vps-api-v2", ct);
            var scheduledTasksTask = inspector.InspectScheduledTasksAsync(isFresh, ct);

            await Task.WhenAll(
                probeApiV1Task,
                probePsTask,
                probeGwTask,
                winBillingTask,
                winMyServiceTask,
                winRunnerTask,
                scheduledTasksTask);

            var probeApiV1 = await probeApiV1Task;
            var probePs = await probePsTask;
            var probeGw = await probeGwTask;
            var winBilling = await winBillingTask;
            var winMyService = await winMyServiceTask;
            var winRunner = await winRunnerTask;
            var scheduledTasks = await scheduledTasksTask;

            var items = new List<ManagedServiceItemDto>();

            // 1. Core APIs & Offline Sync Infrastructure (read-only live probes)
            items.Add(new ManagedServiceItemDto(
                ServiceKey: "switch-read-api",
                DisplayName: isProd ? "SwitchReadApi v2 (Prod)" : "SwitchReadApi v2 (Staging)",
                Category: "CORE_API",
                RuntimeKind: "IIS_SITE",
                EnvironmentName: queryEnv,
                Description: ".NET 10 Minimal API + Dapper companion service powering /api/v2/* and accelerated v1 GET endpoints.",
                LiveStatus: "RUNNING",
                HealthStatus: "HEALTHY",
                IsEnabled: true,
                DesiredState: "RUNNING",
                ControlMode: "READ_ONLY",
                CanToggle: false,
                CanStart: false,
                CanStop: false,
                CanRestart: false,
                CanRunNow: false,
                CanEditConfig: false,
                WindowsServiceName: isProd ? "SwitchReadApiPool" : "SwitchReadApiStagingPool",
                WindowsServiceState: "RUNNING",
                WindowsStartMode: "AlwaysRunning",
                ProcessId: Environment.ProcessId,
                HostConfigPath: isProd ? @"C:\inetpub\wwwroot\SwitchReadApi\appsettings.Production.json" : @"C:\inetpub\wwwroot\SwitchReadApiStaging\appsettings.Staging.json",
                EndpointUrl: isProd ? "http://127.0.0.1:8091/health/db" : "http://127.0.0.1:8092/health/db",
                PollingIntervalSeconds: null,
                ScheduleDayOfMonth: null,
                LastHeartbeatUtc: DateTime.UtcNow,
                LastRunStatus: "HEALTHY",
                LastRunMessage: $"Serving {db.GetSafeDatabaseName()}",
                RunNowRequestedUtc: null,
                RestartRequestedUtc: null,
                UpdatedBy: null,
                UpdatedAtUtc: null,
                Warnings: [],
                MaskedHostConfig: inspector.BuildSwitchReadApiRuntimeConfig(),
                ManagedConfigJson: null));

            items.Add(new ManagedServiceItemDto(
                ServiceKey: "switch-api-v1",
                DisplayName: isProd ? "SwitchService API v1 (Prod)" : "SwitchService API v1 (Staging)",
                Category: "CORE_API",
                RuntimeKind: "IIS_SITE",
                EnvironmentName: queryEnv,
                Description: "Legacy core App.Api.dll IIS service handling core writes, authentication, and non-accelerated v1 routes.",
                LiveStatus: probeApiV1.LiveStatus,
                HealthStatus: probeApiV1.HealthStatus,
                IsEnabled: probeApiV1.Reachable,
                DesiredState: "RUNNING",
                ControlMode: "READ_ONLY",
                CanToggle: false,
                CanStart: false,
                CanStop: false,
                CanRestart: false,
                CanRunNow: false,
                CanEditConfig: false,
                WindowsServiceName: isProd ? "SwitchAPIPool" : "SwitchAPIStagingPool",
                WindowsServiceState: probeApiV1.LiveStatus,
                WindowsStartMode: "AlwaysRunning",
                ProcessId: null,
                HostConfigPath: null,
                EndpointUrl: apiV1HealthUrl,
                PollingIntervalSeconds: null,
                ScheduleDayOfMonth: null,
                LastHeartbeatUtc: probeApiV1.CheckedAtUtc,
                LastRunStatus: probeApiV1.HealthStatus,
                LastRunMessage: probeApiV1.Message,
                RunNowRequestedUtc: null,
                RestartRequestedUtc: null,
                UpdatedBy: null,
                UpdatedAtUtc: null,
                Warnings: [],
                MaskedHostConfig: null,
                ManagedConfigJson: null));

            items.Add(new ManagedServiceItemDto(
                ServiceKey: "powersync-service",
                DisplayName: isProd ? "PowerSync Sync Engine (Prod v14)" : "PowerSync Sync Engine (Staging v14)",
                Category: "OFFLINE_SYNC",
                RuntimeKind: "DOCKER",
                EnvironmentName: queryEnv,
                Description: "Offline-sync bucket service polling Azure SQL CDC for mobile field technicians.",
                LiveStatus: probePs.LiveStatus,
                HealthStatus: probePs.HealthStatus,
                IsEnabled: probePs.Reachable,
                DesiredState: "RUNNING",
                ControlMode: "READ_ONLY",
                CanToggle: false,
                CanStart: false,
                CanStop: false,
                CanRestart: false,
                CanRunNow: false,
                CanEditConfig: false,
                WindowsServiceName: isProd ? "powersync" : "powersync_staging",
                WindowsServiceState: probePs.LiveStatus,
                WindowsStartMode: "Always",
                ProcessId: null,
                HostConfigPath: isProd ? @"C:\powersync\service.yaml" : @"C:\powersync-staging\service.yaml",
                EndpointUrl: psServiceUrl,
                PollingIntervalSeconds: isProd ? 3 : 5,
                ScheduleDayOfMonth: null,
                LastHeartbeatUtc: probePs.CheckedAtUtc,
                LastRunStatus: probePs.HealthStatus,
                LastRunMessage: probePs.Message,
                RunNowRequestedUtc: null,
                RestartRequestedUtc: null,
                UpdatedBy: null,
                UpdatedAtUtc: null,
                Warnings: [],
                MaskedHostConfig: null,
                ManagedConfigJson: null));

            items.Add(new ManagedServiceItemDto(
                ServiceKey: "powersync-gateway",
                DisplayName: isProd ? "PowerSync Gateway (Prod)" : "PowerSync Gateway (Staging)",
                Category: "OFFLINE_SYNC",
                RuntimeKind: "DOCKER",
                EnvironmentName: queryEnv,
                Description: "Node.js 24 write-adapter, JWKS signer, and 12-table lookup cache for PowerSync mobile clients.",
                LiveStatus: probeGw.LiveStatus,
                HealthStatus: probeGw.HealthStatus,
                IsEnabled: probeGw.Reachable,
                DesiredState: "RUNNING",
                ControlMode: "READ_ONLY",
                CanToggle: false,
                CanStart: false,
                CanStop: false,
                CanRestart: false,
                CanRunNow: false,
                CanEditConfig: false,
                WindowsServiceName: isProd ? "powersync_gateway" : "powersync_gateway_staging",
                WindowsServiceState: probeGw.LiveStatus,
                WindowsStartMode: "Always",
                ProcessId: null,
                HostConfigPath: isProd ? @"C:\powersync\docker-compose.yaml" : @"C:\powersync-staging\docker-compose.yaml",
                EndpointUrl: psGatewayUrl,
                PollingIntervalSeconds: null,
                ScheduleDayOfMonth: null,
                LastHeartbeatUtc: probeGw.CheckedAtUtc,
                LastRunStatus: probeGw.HealthStatus,
                LastRunMessage: probeGw.Message,
                RunNowRequestedUtc: null,
                RestartRequestedUtc: null,
                UpdatedBy: null,
                UpdatedAtUtc: null,
                Warnings: [],
                MaskedHostConfig: null,
                ManagedConfigJson: null));

            // 2. In-process controllable workers
            var cdcHealth = cdcService.GetHealthSnapshot();
            dbConfigs.TryGetValue("cdc-audit-collector", out var cdcRow);
            items.Add(new ManagedServiceItemDto(
                ServiceKey: "cdc-audit-collector",
                DisplayName: cdcRow?.DisplayName ?? "CDC Audit Collector",
                Category: "IN_PROCESS_WORKER",
                RuntimeKind: "IN_PROCESS",
                EnvironmentName: queryEnv,
                Description: cdcRow?.Description ?? "Polls Azure SQL CDC tables and materializes compact field diffs into dbo.AuditLogs.",
                LiveStatus: cdcService.IsPaused ? "PAUSED" : (cdcHealth.Enabled ? "RUNNING" : "STOPPED"),
                HealthStatus: string.IsNullOrWhiteSpace(cdcHealth.LastError)
                    ? (cdcService.IsPaused ? "WARNING" : "HEALTHY")
                    : "UNHEALTHY",
                IsEnabled: !cdcService.IsPaused && (cdcRow?.IsEnabled ?? true),
                DesiredState: cdcService.IsPaused ? "PAUSED" : (cdcRow?.DesiredState ?? "RUNNING"),
                ControlMode: "LIVE_IN_PROCESS",
                CanToggle: true,
                CanStart: cdcService.IsPaused,
                CanStop: !cdcService.IsPaused,
                CanRestart: true,
                CanRunNow: true,
                CanEditConfig: schemaReady,
                WindowsServiceName: null,
                WindowsServiceState: cdcService.IsPaused ? "PAUSED" : "RUNNING",
                WindowsStartMode: "InProcess",
                ProcessId: Environment.ProcessId,
                HostConfigPath: null,
                EndpointUrl: null,
                PollingIntervalSeconds: cdcService.EffectivePollIntervalSeconds,
                ScheduleDayOfMonth: null,
                LastHeartbeatUtc: cdcHealth.LastPollUtc,
                LastRunStatus: string.IsNullOrWhiteSpace(cdcHealth.LastError) ? "OK" : "ERROR",
                LastRunMessage: cdcHealth.LastError ?? $"Captured {cdcHealth.TotalCapturedSinceStart} event(s); last poll {cdcHealth.LastPollDurationMs}ms",
                RunNowRequestedUtc: cdcRow?.RunNowRequestedUtc,
                RestartRequestedUtc: cdcRow?.RestartRequestedUtc,
                UpdatedBy: cdcRow?.UpdatedBy,
                UpdatedAtUtc: cdcRow?.UpdatedAtUtc,
                Warnings: [],
                MaskedHostConfig: new
                {
                    enabled = cdcHealth.Enabled,
                    paused = cdcService.IsPaused,
                    pollIntervalSeconds = cdcService.EffectivePollIntervalSeconds,
                    batchSize = cdcHealth.BatchSize,
                    trackedEntitiesCount = cdcHealth.TrackedEntitiesCount
                },
                ManagedConfigJson: cdcRow?.ConfigJson ?? "{\"batchSize\":200}"));

            var gpsTelemetry = gpsRollupService.GetTelemetrySnapshot();
            dbConfigs.TryGetValue("gps-rollup-service", out var gpsRow);
            items.Add(new ManagedServiceItemDto(
                ServiceKey: "gps-rollup-service",
                DisplayName: gpsRow?.DisplayName ?? "GPS Daily Rollup & Pruner",
                Category: "IN_PROCESS_WORKER",
                RuntimeKind: "IN_PROCESS",
                EnvironmentName: queryEnv,
                Description: gpsRow?.Description ?? "Rolls up raw dbo.TechGpsPings into compressed daily polylines and prunes expired history.",
                LiveStatus: gpsTelemetry.IsPaused ? "PAUSED" : "RUNNING",
                HealthStatus: string.IsNullOrWhiteSpace(gpsTelemetry.LastError)
                    ? (gpsTelemetry.IsPaused ? "WARNING" : "HEALTHY")
                    : "UNHEALTHY",
                IsEnabled: !gpsTelemetry.IsPaused && (gpsRow?.IsEnabled ?? true),
                DesiredState: gpsTelemetry.IsPaused ? "PAUSED" : (gpsRow?.DesiredState ?? "RUNNING"),
                ControlMode: "LIVE_IN_PROCESS",
                CanToggle: true,
                CanStart: gpsTelemetry.IsPaused,
                CanStop: !gpsTelemetry.IsPaused,
                CanRestart: true,
                CanRunNow: true,
                CanEditConfig: schemaReady,
                WindowsServiceName: null,
                WindowsServiceState: gpsTelemetry.IsPaused ? "PAUSED" : "RUNNING",
                WindowsStartMode: "InProcess",
                ProcessId: Environment.ProcessId,
                HostConfigPath: null,
                EndpointUrl: null,
                PollingIntervalSeconds: gpsTelemetry.IntervalSeconds,
                ScheduleDayOfMonth: null,
                LastHeartbeatUtc: gpsTelemetry.LastRunUtc,
                LastRunStatus: string.IsNullOrWhiteSpace(gpsTelemetry.LastError) ? "OK" : "ERROR",
                LastRunMessage: gpsTelemetry.LastError ?? (gpsTelemetry.LastRunUtc.HasValue
                    ? $"Rolled up {gpsTelemetry.LastRoutesRolledUp} route(s), pruned {gpsTelemetry.LastPingsPruned} ping(s) in {gpsTelemetry.LastDurationMs}ms"
                    : "Waiting for first scheduled rollup"),
                RunNowRequestedUtc: gpsRow?.RunNowRequestedUtc,
                RestartRequestedUtc: gpsRow?.RestartRequestedUtc,
                UpdatedBy: gpsRow?.UpdatedBy,
                UpdatedAtUtc: gpsRow?.UpdatedAtUtc,
                Warnings: [],
                MaskedHostConfig: new
                {
                    paused = gpsTelemetry.IsPaused,
                    intervalSeconds = gpsTelemetry.IntervalSeconds,
                    lastRoutesRolledUp = gpsTelemetry.LastRoutesRolledUp,
                    lastPingsPruned = gpsTelemetry.LastPingsPruned
                },
                ManagedConfigJson: gpsRow?.ConfigJson ?? "{\"rollupLookbackDays\":2,\"simplifyMaxPoints\":1500}"));

            var cfgSnapshot = configStore.GetEffectiveSnapshot();
            dbConfigs.TryGetValue("integration-config-store", out var cfgRow);
            items.Add(new ManagedServiceItemDto(
                ServiceKey: "integration-config-store",
                DisplayName: cfgRow?.DisplayName ?? "Integration Config Store",
                Category: "IN_PROCESS_WORKER",
                RuntimeKind: "IN_PROCESS",
                EnvironmentName: queryEnv,
                Description: cfgRow?.Description ?? "Caches DB-backed Email and SMS provider settings inside SwitchReadApi.",
                LiveStatus: "RUNNING",
                HealthStatus: cfgSnapshot.SchemaReady ? "HEALTHY" : "WARNING",
                IsEnabled: true,
                DesiredState: "RUNNING",
                ControlMode: "LIVE_IN_PROCESS",
                CanToggle: false,
                CanStart: false,
                CanStop: false,
                CanRestart: true,
                CanRunNow: true,
                CanEditConfig: schemaReady,
                WindowsServiceName: null,
                WindowsServiceState: "RUNNING",
                WindowsStartMode: "InProcess",
                ProcessId: Environment.ProcessId,
                HostConfigPath: null,
                EndpointUrl: null,
                PollingIntervalSeconds: cfgRow?.PollingIntervalSeconds ?? 30,
                ScheduleDayOfMonth: null,
                LastHeartbeatUtc: cfgSnapshot.LoadedAtUtc == DateTimeOffset.MinValue ? null : cfgSnapshot.LoadedAtUtc.UtcDateTime,
                LastRunStatus: cfgSnapshot.SchemaReady ? "OK" : "FALLBACK",
                LastRunMessage: cfgSnapshot.SchemaReady
                    ? $"Loaded {cfgSnapshot.SettingSources.Count} setting override(s)"
                    : "Using appsettings fallback",
                RunNowRequestedUtc: cfgRow?.RunNowRequestedUtc,
                RestartRequestedUtc: cfgRow?.RestartRequestedUtc,
                UpdatedBy: cfgRow?.UpdatedBy,
                UpdatedAtUtc: cfgRow?.UpdatedAtUtc,
                Warnings: [],
                MaskedHostConfig: new
                {
                    environment = configStore.EnvironmentName,
                    schemaReady = cfgSnapshot.SchemaReady,
                    emailProvider = cfgSnapshot.Email.Provider,
                    smsProvider = cfgSnapshot.Sms.Provider,
                    smsDryRun = cfgSnapshot.Sms.DryRun
                },
                ManagedConfigJson: cfgRow?.ConfigJson ?? "{\"cacheTtlSeconds\":30}"));

            // 3. Host / Backend Background Workers (DB-backed control plane + host inspection)
            items.Add(BuildWorkerServiceItem(
                key: "switch-billing",
                defaultName: "Switch Billing Invoice Service",
                defaultDesc: "Generates monthly subscriber invoices from active BillingDetails, Plans, and Discounts.",
                defaultWinName: "SwitchBillingService",
                defaultConfigPath: @"C:\SwitchInvoicing\appsettings.json",
                defaultPoll: 60,
                defaultDay: 16,
                dbConfigs: dbConfigs,
                envName: queryEnv,
                winInfo: winBilling,
                maskedConfig: inspector.ReadMaskedHostConfig(@"C:\SwitchInvoicing\appsettings.json"),
                extraWarnings: winMyService.Installed
                    ? [$"Duplicate Windows Service 'MyService' ({winMyService.State}) also points to C:\\SwitchInvoicing\\Switch.Billing.Service.exe."]
                    : []));

            items.Add(BuildWorkerServiceItem(
                key: "switch-send-email",
                defaultName: "Switch Statement Email Service",
                defaultDesc: "Sends Statement of Account (SOA) reminder emails and processes Excel statement batches.",
                defaultWinName: null,
                defaultConfigPath: @"C:\Services\appsettings.json",
                defaultPoll: 30,
                defaultDay: null,
                dbConfigs: dbConfigs,
                envName: queryEnv,
                winInfo: null,
                maskedConfig: inspector.ReadMaskedHostConfig(@"C:\Services\appsettings.json"),
                extraWarnings:
                [
                    @"Not registered as a Windows Service on this host; C:\Services\appsettings.json still points to local SWITCH_Dev SQL."
                ]));

            items.Add(BuildWorkerServiceItem(
                key: "switch-connect-disconnect",
                defaultName: "Switch Connect / Disconnect Service",
                defaultDesc: "Evaluates overdue invoices on the billing day and syncs MikroTik RADIUS Disconnect / Reconnect states.",
                defaultWinName: null,
                defaultConfigPath: null,
                defaultPoll: 30,
                defaultDay: 7,
                dbConfigs: dbConfigs,
                envName: queryEnv,
                winInfo: null,
                maskedConfig: null,
                extraWarnings: ["Backend project exists in Internet-Service-API-Services; not currently installed on this VPS."]));

            items.Add(BuildWorkerServiceItem(
                key: "switch-soa",
                defaultName: "Switch SOA Report Service",
                defaultDesc: "Polls unpaid invoices and renders Statement of Account PDFs via SQL Server Reporting Services (SSRS).",
                defaultWinName: null,
                defaultConfigPath: null,
                defaultPoll: 60,
                defaultDay: null,
                dbConfigs: dbConfigs,
                envName: queryEnv,
                winInfo: null,
                maskedConfig: null,
                extraWarnings: ["Backend project exists in Internet-Service-API-Services; not currently installed on this VPS."]));

            items.Add(BuildWorkerServiceItem(
                key: "switch-microtic-status",
                defaultName: "MikroTik RADIUS Status Sync Service",
                defaultDesc: "Polls MikroTik User Manager REST API and syncs RadiusUser and RadiusSessions tables.",
                defaultWinName: null,
                defaultConfigPath: null,
                defaultPoll: 10,
                defaultDay: null,
                dbConfigs: dbConfigs,
                envName: queryEnv,
                winInfo: null,
                maskedConfig: null,
                extraWarnings: ["Backend project exists in Internet-Service-API-Services; not currently installed on this VPS."]));

            // 4. CI/CD Runner Infrastructure (read-only)
            items.Add(new ManagedServiceItemDto(
                ServiceKey: "github-actions-runner",
                DisplayName: "GitHub Actions Self-Hosted Runner",
                Category: "INFRASTRUCTURE",
                RuntimeKind: "WINDOWS_SERVICE",
                EnvironmentName: queryEnv,
                Description: "Executes automated CI/CD staging and manual production deployments to IIS.",
                LiveStatus: winRunner.Installed ? winRunner.State : "UNKNOWN",
                HealthStatus: winRunner.State == "RUNNING" ? "HEALTHY" : (winRunner.Installed ? "OFFLINE" : "UNKNOWN"),
                IsEnabled: winRunner.State == "RUNNING",
                DesiredState: "RUNNING",
                ControlMode: "READ_ONLY",
                CanToggle: false,
                CanStart: false,
                CanStop: false,
                CanRestart: false,
                CanRunNow: false,
                CanEditConfig: false,
                WindowsServiceName: winRunner.ServiceName,
                WindowsServiceState: winRunner.State,
                WindowsStartMode: winRunner.StartMode,
                ProcessId: winRunner.ProcessId,
                HostConfigPath: null,
                EndpointUrl: null,
                PollingIntervalSeconds: null,
                ScheduleDayOfMonth: null,
                LastHeartbeatUtc: null,
                LastRunStatus: winRunner.State,
                LastRunMessage: winRunner.BinaryPathName,
                RunNowRequestedUtc: null,
                RestartRequestedUtc: null,
                UpdatedBy: null,
                UpdatedAtUtc: null,
                Warnings: [],
                MaskedHostConfig: null,
                ManagedConfigJson: null));

            var summary = new ServicesOverviewSummaryDto(
                TotalServices: items.Count,
                RunningCount: items.Count(s => s.LiveStatus == "RUNNING"),
                PausedOrStoppedCount: items.Count(s => s.LiveStatus is "PAUSED" or "STOPPED" or "NOT_INSTALLED"),
                WarningCount: items.Count(s => s.Warnings.Count > 0 || s.HealthStatus is "WARNING" or "UNHEALTHY"));

            return Results.Ok(new ServicesOverviewResponse(
                EnvironmentName: queryEnv,
                DatabaseName: db.GetSafeDatabaseName(),
                SchemaReady: schemaReady,
                GeneratedAtUtc: DateTime.UtcNow,
                Summary: summary,
                Services: items,
                ScheduledTasks: scheduledTasks));
        })
        .WithSummary("Get live service statuses, masked JSON configurations, and host scheduled tasks (v2)")
        .Produces<ServicesOverviewResponse>(StatusCodes.Status200OK);

        group.MapPut("/{serviceKey}/toggle", async (
            HttpContext ctx,
            string serviceKey,
            [FromBody] ToggleServiceRequest request,
            SqlConnectionFactory db,
            HostServiceInspector inspector,
            SettingsAdminAuthService authService,
            CdcAuditCollectorService cdcService,
            GpsRollupService gpsRollupService,
            AuditWriter auditWriter,
            CancellationToken ct) =>
        {
            var auth = await authService.ValidateTokenAsync(ctx, ct);
            if (!auth.Valid)
            {
                return auth.FailureResult!;
            }

            var key = NormalizeKey(serviceKey);
            var envName = ResolveQueryEnvironment(inspector);
            var desiredState = request.IsEnabled ? "RUNNING" : "PAUSED";
            var actor = auth.Actor!;

            try
            {
                await using var conn = db.CreateWriteConnection();
                await conn.OpenAsync(ct);

                var existing = await GetConfigRowAsync(conn, envName, key, ct);
                if (existing is null)
                {
                    return Results.NotFound(new { message = $"Service '{key}' was not found in environment '{envName}'." });
                }

                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.ServiceControlConfigs
                    SET IsEnabled = @IsEnabled,
                        DesiredState = @DesiredState,
                        UpdatedBy = @Actor,
                        UpdatedAtUtc = SYSUTCDATETIME()
                    WHERE EnvironmentName = @EnvironmentName AND ServiceKey = @ServiceKey;
                    """,
                    new
                    {
                        IsEnabled = request.IsEnabled,
                        DesiredState = desiredState,
                        Actor = AuditWriter.Truncate(actor.Email, 150),
                        EnvironmentName = envName,
                        ServiceKey = key
                    },
                    commandTimeout: db.CommandTimeoutSeconds,
                    cancellationToken: ct));

                var liveStatus = ApplyInProcessToggle(key, request.IsEnabled, cdcService, gpsRollupService) ?? existing.DesiredState;
                var msg = key is "cdc-audit-collector" or "gps-rollup-service"
                    ? $"{existing.DisplayName} {(request.IsEnabled ? "resumed" : "paused")} live."
                    : $"{existing.DisplayName} desired state saved as {desiredState}.";

                await WriteServiceAuditAsync(ctx, key, envName, "UPDATE", $"IsEnabled={request.IsEnabled},DesiredState={desiredState}", auditWriter, actor, ct);

                return Results.Ok(new ServiceActionResponse(
                    ServiceKey: key,
                    Action: request.IsEnabled ? "enable" : "disable",
                    Succeeded: true,
                    LiveStatus: liveStatus,
                    DesiredState: desiredState,
                    IsEnabled: request.IsEnabled,
                    Message: msg,
                    TimestampUtc: DateTime.UtcNow));
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }
        })
        .WithSummary("Enable or pause a managed service (Admin Sudo Unlock required) (v2)")
        .Produces<ServiceActionResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{serviceKey}/action", async (
            HttpContext ctx,
            string serviceKey,
            [FromBody] ServiceActionRequest request,
            SqlConnectionFactory db,
            HostServiceInspector inspector,
            SettingsAdminAuthService authService,
            CdcAuditCollectorService cdcService,
            GpsRollupService gpsRollupService,
            IntegrationConfigStore configStore,
            AuditWriter auditWriter,
            CancellationToken ct) =>
        {
            var auth = await authService.ValidateTokenAsync(ctx, ct);
            if (!auth.Valid)
            {
                return auth.FailureResult!;
            }

            var key = NormalizeKey(serviceKey);
            var action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();
            if (!AllowedActions.Contains(action))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["action"] = ["Action must be start, stop, restart, or run-now."]
                });
            }

            var envName = ResolveQueryEnvironment(inspector);
            var actor = auth.Actor!;

            try
            {
                await using var conn = db.CreateWriteConnection();
                await conn.OpenAsync(ct);

                var existing = await GetConfigRowAsync(conn, envName, key, ct);
                if (existing is null)
                {
                    return Results.NotFound(new { message = $"Service '{key}' was not found in environment '{envName}'." });
                }

                var isEnabled = existing.IsEnabled;
                var desiredState = existing.DesiredState;
                DateTime? runNowUtc = existing.RunNowRequestedUtc;
                DateTime? restartUtc = existing.RestartRequestedUtc;
                var utcNow = DateTime.UtcNow;

                switch (action)
                {
                    case "start":
                        isEnabled = true;
                        desiredState = "RUNNING";
                        break;
                    case "stop":
                        isEnabled = false;
                        desiredState = "STOPPED";
                        break;
                    case "restart":
                        isEnabled = true;
                        desiredState = "RUNNING";
                        restartUtc = utcNow;
                        break;
                    case "run-now":
                        runNowUtc = utcNow;
                        break;
                }

                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.ServiceControlConfigs
                    SET IsEnabled = @IsEnabled,
                        DesiredState = @DesiredState,
                        RunNowRequestedUtc = @RunNowRequestedUtc,
                        RestartRequestedUtc = @RestartRequestedUtc,
                        UpdatedBy = @Actor,
                        UpdatedAtUtc = SYSUTCDATETIME()
                    WHERE EnvironmentName = @EnvironmentName AND ServiceKey = @ServiceKey;
                    """,
                    new
                    {
                        IsEnabled = isEnabled,
                        DesiredState = desiredState,
                        RunNowRequestedUtc = runNowUtc,
                        RestartRequestedUtc = restartUtc,
                        Actor = AuditWriter.Truncate(actor.Email, 150),
                        EnvironmentName = envName,
                        ServiceKey = key
                    },
                    commandTimeout: db.CommandTimeoutSeconds,
                    cancellationToken: ct));

                string liveStatus;
                string message;

                if (key == "cdc-audit-collector")
                {
                    if (action == "stop")
                    {
                        cdcService.SetPaused(true);
                        liveStatus = "PAUSED";
                        message = "CDC Audit Collector paused.";
                    }
                    else
                    {
                        cdcService.SetPaused(false);
                        cdcService.TriggerNow();
                        liveStatus = "RUNNING";
                        message = action == "run-now" ? "Triggered immediate CDC poll." : $"CDC Audit Collector {action} completed.";
                    }
                }
                else if (key == "gps-rollup-service")
                {
                    if (action == "stop")
                    {
                        gpsRollupService.SetPaused(true);
                        liveStatus = "PAUSED";
                        message = "GPS Rollup & Pruner paused.";
                    }
                    else
                    {
                        gpsRollupService.SetPaused(false);
                        gpsRollupService.TriggerNow();
                        liveStatus = "RUNNING";
                        message = action == "run-now" ? "Triggered immediate GPS rollup & prune tick." : $"GPS Rollup & Pruner {action} completed.";
                    }
                }
                else if (key == "integration-config-store")
                {
                    await configStore.RefreshAsync(ct);
                    liveStatus = "RUNNING";
                    message = "Integration Config Store cache refreshed from database.";
                }
                else
                {
                    var winState = !string.IsNullOrWhiteSpace(existing.WindowsServiceName)
                        ? (await inspector.InspectWindowsServiceAsync(existing.WindowsServiceName, ct)).State
                        : "NOT_INSTALLED";
                    liveStatus = winState;
                    message = winState == "RUNNING"
                        ? $"Queued '{action}' command for {existing.DisplayName} via database control plane."
                        : $"Saved desired state '{desiredState}' ('{action}'). Note: Windows service is currently {winState}.";
                }

                await WriteServiceAuditAsync(ctx, key, envName, "ACTION", $"Action={action},DesiredState={desiredState}", auditWriter, actor, ct);

                return Results.Ok(new ServiceActionResponse(
                    ServiceKey: key,
                    Action: action,
                    Succeeded: true,
                    LiveStatus: liveStatus,
                    DesiredState: desiredState,
                    IsEnabled: isEnabled,
                    Message: message,
                    TimestampUtc: utcNow));
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }
        })
        .WithSummary("Execute start, stop, restart, or run-now on a managed service (Admin Sudo Unlock required) (v2)")
        .Produces<ServiceActionResponse>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPut("/{serviceKey}/config", async (
            HttpContext ctx,
            string serviceKey,
            [FromBody] UpdateServiceConfigRequest request,
            SqlConnectionFactory db,
            HostServiceInspector inspector,
            SettingsAdminAuthService authService,
            CdcAuditCollectorService cdcService,
            GpsRollupService gpsRollupService,
            AuditWriter auditWriter,
            CancellationToken ct) =>
        {
            var auth = await authService.ValidateTokenAsync(ctx, ct);
            if (!auth.Valid)
            {
                return auth.FailureResult!;
            }

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            if (request.PollingIntervalSeconds.HasValue && request.PollingIntervalSeconds.Value is < 5 or > 86_400)
            {
                errors["pollingIntervalSeconds"] = ["Polling interval must be between 5 and 86,400 seconds."];
            }

            if (request.ScheduleDayOfMonth.HasValue && request.ScheduleDayOfMonth.Value is < 1 or > 31)
            {
                errors["scheduleDayOfMonth"] = ["Schedule day of month must be between 1 and 31."];
            }

            string? normalizedConfigJson = null;
            if (request.ConfigJson is not null)
            {
                var trimmed = request.ConfigJson.Trim();
                if (trimmed.Length > 16_384)
                {
                    errors["configJson"] = ["Config JSON cannot exceed 16 KB."];
                }
                else if (trimmed.Length > 0)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(trimmed);
                        if (doc.RootElement.ValueKind != JsonValueKind.Object)
                        {
                            errors["configJson"] = ["Config JSON must be a JSON object."];
                        }
                        else if (HostServiceInspector.ContainsForbiddenSecretKey(doc.RootElement, out var badKey))
                        {
                            errors["configJson"] = [$"Secret-like key '{badKey}' is not allowed in managed service config JSON."];
                        }
                        else
                        {
                            normalizedConfigJson = JsonSerializer.Serialize(doc.RootElement);
                        }
                    }
                    catch (JsonException jex)
                    {
                        errors["configJson"] = [$"Invalid JSON: {jex.Message}"];
                    }
                }
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var key = NormalizeKey(serviceKey);
            var envName = ResolveQueryEnvironment(inspector);
            var actor = auth.Actor!;

            try
            {
                await using var conn = db.CreateWriteConnection();
                await conn.OpenAsync(ct);

                var existing = await GetConfigRowAsync(conn, envName, key, ct);
                if (existing is null)
                {
                    return Results.NotFound(new { message = $"Service '{key}' was not found in environment '{envName}'." });
                }

                var nextPoll = request.PollingIntervalSeconds ?? existing.PollingIntervalSeconds;
                var nextDay = request.ScheduleDayOfMonth ?? existing.ScheduleDayOfMonth;
                var nextJson = request.ConfigJson is not null ? normalizedConfigJson : existing.ConfigJson;

                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.ServiceControlConfigs
                    SET PollingIntervalSeconds = @PollingIntervalSeconds,
                        ScheduleDayOfMonth = @ScheduleDayOfMonth,
                        ConfigJson = @ConfigJson,
                        UpdatedBy = @Actor,
                        UpdatedAtUtc = SYSUTCDATETIME()
                    WHERE EnvironmentName = @EnvironmentName AND ServiceKey = @ServiceKey;
                    """,
                    new
                    {
                        PollingIntervalSeconds = nextPoll,
                        ScheduleDayOfMonth = nextDay.HasValue ? (byte?)checked((byte)nextDay.Value) : null,
                        ConfigJson = nextJson,
                        Actor = AuditWriter.Truncate(actor.Email, 150),
                        EnvironmentName = envName,
                        ServiceKey = key
                    },
                    commandTimeout: db.CommandTimeoutSeconds,
                    cancellationToken: ct));

                if (nextPoll.HasValue)
                {
                    if (key == "cdc-audit-collector")
                    {
                        cdcService.UpdatePollIntervalSeconds(nextPoll.Value);
                    }
                    else if (key == "gps-rollup-service")
                    {
                        gpsRollupService.UpdateIntervalSeconds(nextPoll.Value);
                    }
                }

                await WriteServiceAuditAsync(ctx, key, envName, "UPDATE", $"Polling={nextPoll},Day={nextDay}", auditWriter, actor, ct);

                return Results.Ok(new
                {
                    serviceKey = key,
                    environmentName = envName,
                    pollingIntervalSeconds = nextPoll,
                    scheduleDayOfMonth = nextDay,
                    configJson = nextJson,
                    updatedBy = actor.Email,
                    updatedAtUtc = DateTime.UtcNow
                });
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }
        })
        .WithSummary("Update non-secret service schedule and JSON configuration (Admin Sudo Unlock required) (v2)")
        .Produces(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{serviceKey}/heartbeat", async (
            HttpContext ctx,
            string serviceKey,
            [FromBody] ServiceHeartbeatRequest request,
            SqlConnectionFactory db,
            HostServiceInspector inspector,
            CancellationToken ct) =>
        {
            var hasActor = ctx.Request.Headers.ContainsKey("X-Actor-Email") ||
                           ctx.Request.Headers.ContainsKey("X-Actor-Id") ||
                           ctx.Request.Headers.ContainsKey("X-Service-Key");
            if (!hasActor)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Service actor header required",
                    detail: "Provide X-Actor-Email, X-Actor-Id, or X-Service-Key for service heartbeat.");
            }

            var key = NormalizeKey(serviceKey);
            var envName = ResolveQueryEnvironment(inspector);

            try
            {
                await using var conn = db.CreateWriteConnection();
                await conn.OpenAsync(ct);

                var existing = await GetConfigRowAsync(conn, envName, key, ct);
                if (existing is null)
                {
                    return Results.NotFound(new { message = $"Service '{key}' was not found in environment '{envName}'." });
                }

                var status = string.IsNullOrWhiteSpace(request.Status) ? "OK" : AuditWriter.Truncate(request.Status.Trim().ToUpperInvariant(), 30);
                var message = AuditWriter.Truncate(request.Message, 500);

                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.ServiceControlConfigs
                    SET LastHeartbeatUtc = SYSUTCDATETIME(),
                        LastRunStatus = @LastRunStatus,
                        LastRunMessage = @LastRunMessage,
                        RunNowRequestedUtc = CASE WHEN @Ack = 1 THEN NULL ELSE RunNowRequestedUtc END,
                        RestartRequestedUtc = CASE WHEN @Ack = 1 THEN NULL ELSE RestartRequestedUtc END
                    WHERE EnvironmentName = @EnvironmentName AND ServiceKey = @ServiceKey;
                    """,
                    new
                    {
                        LastRunStatus = status,
                        LastRunMessage = message,
                        Ack = request.AcknowledgeCommands ? 1 : 0,
                        EnvironmentName = envName,
                        ServiceKey = key
                    },
                    commandTimeout: db.CommandTimeoutSeconds,
                    cancellationToken: ct));

                return Results.Ok(new ServiceHeartbeatResponse(
                    ServiceKey: key,
                    EnvironmentName: envName,
                    IsEnabled: existing.IsEnabled,
                    DesiredState: existing.DesiredState,
                    PollingIntervalSeconds: existing.PollingIntervalSeconds,
                    ScheduleDayOfMonth: existing.ScheduleDayOfMonth,
                    ConfigJson: existing.ConfigJson,
                    RunNowRequestedUtc: existing.RunNowRequestedUtc,
                    RestartRequestedUtc: existing.RestartRequestedUtc,
                    ServerTimeUtc: DateTime.UtcNow));
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return SchemaNotReadyProblem();
            }
        })
        .WithSummary("Record a worker heartbeat and retrieve desired configuration & one-shot run commands (v2)")
        .Produces<ServiceHeartbeatResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static ManagedServiceItemDto BuildWorkerServiceItem(
        string key,
        string defaultName,
        string defaultDesc,
        string? defaultWinName,
        string? defaultConfigPath,
        int defaultPoll,
        int? defaultDay,
        Dictionary<string, ServiceControlRow> dbConfigs,
        string envName,
        WindowsServiceInspection? winInfo,
        object? maskedConfig,
        IReadOnlyList<string> extraWarnings)
    {
        dbConfigs.TryGetValue(key, out var row);
        var winName = row?.WindowsServiceName ?? defaultWinName;
        var winState = winInfo is not null
            ? (winInfo.Installed ? winInfo.State : "NOT_INSTALLED")
            : (string.IsNullOrWhiteSpace(winName) ? "NOT_INSTALLED" : "UNKNOWN");

        var isEnabled = row?.IsEnabled ?? false;
        var desiredState = row?.DesiredState ?? "STOPPED";
        var heartbeatFresh = row?.LastHeartbeatUtc is { } hb && (DateTime.UtcNow - hb).TotalMinutes <= 10;
        var liveStatus = winState == "RUNNING" || heartbeatFresh
            ? "RUNNING"
            : (winState == "STOPPED" ? "STOPPED" : (winState == "NOT_INSTALLED" ? "NOT_INSTALLED" : desiredState));

        var warnings = new List<string>(extraWarnings);
        if (liveStatus == "RUNNING" && !isEnabled)
        {
            warnings.Add("Worker process is running while DB toggle is paused/disabled.");
        }

        var healthStatus = liveStatus == "RUNNING"
            ? "HEALTHY"
            : (warnings.Count > 0 ? "WARNING" : "OFFLINE");

        return new ManagedServiceItemDto(
            ServiceKey: key,
            DisplayName: row?.DisplayName ?? defaultName,
            Category: "BACKGROUND_WORKER",
            RuntimeKind: "WINDOWS_SERVICE",
            EnvironmentName: envName,
            Description: row?.Description ?? defaultDesc,
            LiveStatus: liveStatus,
            HealthStatus: healthStatus,
            IsEnabled: isEnabled,
            DesiredState: desiredState,
            ControlMode: "DB_DESIRED_STATE",
            CanToggle: row is not null,
            CanStart: row is not null,
            CanStop: row is not null,
            CanRestart: row is not null,
            CanRunNow: row is not null,
            CanEditConfig: row is not null,
            WindowsServiceName: winName,
            WindowsServiceState: winState,
            WindowsStartMode: winInfo?.StartMode,
            ProcessId: winInfo?.ProcessId,
            HostConfigPath: row?.HostConfigPath ?? defaultConfigPath,
            EndpointUrl: null,
            PollingIntervalSeconds: row?.PollingIntervalSeconds ?? defaultPoll,
            ScheduleDayOfMonth: row?.ScheduleDayOfMonth ?? defaultDay,
            LastHeartbeatUtc: row?.LastHeartbeatUtc,
            LastRunStatus: row?.LastRunStatus,
            LastRunMessage: row?.LastRunMessage,
            RunNowRequestedUtc: row?.RunNowRequestedUtc,
            RestartRequestedUtc: row?.RestartRequestedUtc,
            UpdatedBy: row?.UpdatedBy,
            UpdatedAtUtc: row?.UpdatedAtUtc,
            Warnings: warnings,
            MaskedHostConfig: maskedConfig,
            ManagedConfigJson: row?.ConfigJson);
    }

    private static string? ApplyInProcessToggle(
        string key,
        bool isEnabled,
        CdcAuditCollectorService cdcService,
        GpsRollupService gpsRollupService)
    {
        if (key == "cdc-audit-collector")
        {
            cdcService.SetPaused(!isEnabled);
            return isEnabled ? "RUNNING" : "PAUSED";
        }

        if (key == "gps-rollup-service")
        {
            gpsRollupService.SetPaused(!isEnabled);
            return isEnabled ? "RUNNING" : "PAUSED";
        }

        return null;
    }

    private static string ResolveQueryEnvironment(HostServiceInspector inspector) =>
        string.Equals(inspector.EnvironmentName, "Production", StringComparison.OrdinalIgnoreCase)
            ? "Production"
            : "Staging";

    private static string NormalizeKey(string serviceKey) =>
        (serviceKey ?? string.Empty).Trim().ToLowerInvariant();

    private static async Task<ServiceControlRow?> GetConfigRowAsync(
        SqlConnection conn,
        string envName,
        string serviceKey,
        CancellationToken ct) =>
        await conn.QuerySingleOrDefaultAsync<ServiceControlRow>(new CommandDefinition("""
            SELECT
                Id, EnvironmentName, ServiceKey, DisplayName, Category, RuntimeKind,
                WindowsServiceName, HostConfigPath, Description, IsEnabled, DesiredState,
                PollingIntervalSeconds, ScheduleDayOfMonth, ConfigJson,
                RunNowRequestedUtc, RestartRequestedUtc, LastHeartbeatUtc,
                LastRunStatus, LastRunMessage, UpdatedBy, UpdatedAtUtc
            FROM dbo.ServiceControlConfigs
            WHERE EnvironmentName = @EnvironmentName
              AND ServiceKey = @ServiceKey;
            """,
            new { EnvironmentName = envName, ServiceKey = serviceKey },
            commandTimeout: 10,
            cancellationToken: ct));

    private static async Task WriteServiceAuditAsync(
        HttpContext ctx,
        string serviceKey,
        string envName,
        string action,
        string summary,
        AuditWriter auditWriter,
        SettingsAdminActor actor,
        CancellationToken ct)
    {
        await auditWriter.WriteDirectAsync(new AuditLogInsert(
            EntityName: "ServiceControl",
            RecordId: serviceKey,
            RecordKey: serviceKey,
            SecondaryKey: envName,
            Action: action,
            ChangedFields: summary,
            ChangesJson: JsonSerializer.Serialize(new { serviceKey, environment = envName, summary }),
            ActorId: actor.UserId.ToString(CultureInfo.InvariantCulture),
            ActorEmail: actor.Email,
            ActorName: actor.Name,
            Source: AuditRequestContext.ResolveSource(ctx),
            IpAddress: AuditRequestContext.ResolveClientIp(ctx),
            UserAgent: AuditRequestContext.ResolveUserAgent(ctx),
            OccurredAtUtc: DateTime.UtcNow,
            CaptureMethod: "API_V2"), ct);
    }

    private static IResult SchemaNotReadyProblem() => Results.Problem(
        statusCode: StatusCodes.Status503ServiceUnavailable,
        title: "Service control schema not initialized",
        detail: "Apply Sql/013_service_control_configs.sql to create dbo.ServiceControlConfigs.");

    private sealed class ServiceControlRow
    {
        public int Id { get; set; }
        public string EnvironmentName { get; set; } = string.Empty;
        public string ServiceKey { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string RuntimeKind { get; set; } = string.Empty;
        public string? WindowsServiceName { get; set; }
        public string? HostConfigPath { get; set; }
        public string? Description { get; set; }
        public bool IsEnabled { get; set; }
        public string DesiredState { get; set; } = "STOPPED";
        public int? PollingIntervalSeconds { get; set; }
        public byte? ScheduleDayOfMonth { get; set; }
        public string? ConfigJson { get; set; }
        public DateTime? RunNowRequestedUtc { get; set; }
        public DateTime? RestartRequestedUtc { get; set; }
        public DateTime? LastHeartbeatUtc { get; set; }
        public string? LastRunStatus { get; set; }
        public string? LastRunMessage { get; set; }
        public string? UpdatedBy { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
    }
}
