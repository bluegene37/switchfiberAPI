using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using SwitchReadApi.Endpoints;
using SwitchReadApi.Models;
using SwitchReadApi.Tests.TestSupport;
using Xunit;

namespace SwitchReadApi.Tests;

public sealed class GpsEndpointsIntegrationTests : IClassFixture<GpsTestWebApplicationFactory>
{
    private readonly GpsTestWebApplicationFactory _factory;

    public GpsEndpointsIntegrationTests(GpsTestWebApplicationFactory factory)
    {
        _factory = factory;
        _factory.Repository.Reset();
    }

    [Fact]
    public async Task GetConfig_ValidMobileToken_ReturnsContractAndUtcZTimestamp()
    {
        using var client = _factory.CreateClient();
        var req = CreateMobileRequest(HttpMethod.Get, "/api/v2/gps/config", _factory.MintRs256Token());

        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var body = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("schemaReady").GetBoolean());
        Assert.True(root.GetProperty("trackingEnabled").GetBoolean());
        Assert.True(root.GetProperty("shiftOnly").GetBoolean());
        Assert.Equal(20, root.GetProperty("movingIntervalSeconds").GetInt32());
        Assert.Equal(35, root.GetProperty("minDistanceMeters").GetInt32());
        Assert.Equal(240, root.GetProperty("stationaryHeartbeatSeconds").GetInt32());
        Assert.Equal(100, root.GetProperty("maxAccuracyMeters").GetInt32());
        Assert.Equal(60, root.GetProperty("rawRetentionDays").GetInt32());
        Assert.Equal(5, root.GetProperty("liveStaleMinutes").GetInt32());
        Assert.Equal(250, root.GetProperty("maxBatchSize").GetInt32());
        Assert.Equal("admin@switchfiber.ph", root.GetProperty("updatedBy").GetString());

        var updatedAtUtc = root.GetProperty("updatedAtUtc").GetString();
        Assert.NotNull(updatedAtUtc);
        Assert.EndsWith("Z", updatedAtUtc!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetConfig_ExpiredOrInvalidJwtAfterCacheWarm_StillReturns401()
    {
        using var client = _factory.CreateClient();

        // Warm 30s OutputCache with a valid token first.
        using (var warmResp = await client.SendAsync(
                   CreateMobileRequest(HttpMethod.Get, "/api/v2/gps/config", _factory.MintRs256Token())))
        {
            Assert.Equal(HttpStatusCode.OK, warmResp.StatusCode);
        }

        var invalidTokens = new[]
        {
            _factory.MintRs256Token(expiresAtUtc: DateTimeOffset.UtcNow.AddMinutes(-5)),
            _factory.MintRs256Token(signWithWrongKey: true),
            _factory.MintRs256Token(audience: "wrong-audience"),
            _factory.MintRs256Token(alg: "none"),
            "not.a.jwt"
        };

        foreach (var token in invalidTokens)
        {
            using var resp = await client.SendAsync(CreateMobileRequest(HttpMethod.Get, "/api/v2/gps/config", token));
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            Assert.Contains("Bearer", resp.Headers.WwwAuthenticate.ToString(), StringComparison.OrdinalIgnoreCase);

            using var trailingResp = await client.SendAsync(CreateMobileRequest(HttpMethod.Get, "/api/v2/gps/config/", token));
            Assert.Equal(HttpStatusCode.Unauthorized, trailingResp.StatusCode);
        }
    }

    [Fact]
    public async Task GetConfig_AdminWithoutAuthSucceeds_MobileWithoutAuthReturns401()
    {
        using var client = _factory.CreateClient();

        using (var adminResp = await client.GetAsync("/api/v2/gps/config"))
        {
            Assert.Equal(HttpStatusCode.OK, adminResp.StatusCode);
        }

        var mobileNoAuth = new HttpRequestMessage(HttpMethod.Get, "/api/v2/gps/config");
        mobileNoAuth.Headers.Add("X-App-Source", "MOBILE_TECH_APP");
        using var mobileResp = await client.SendAsync(mobileNoAuth);
        Assert.Equal(HttpStatusCode.Unauthorized, mobileResp.StatusCode);
    }

    [Fact]
    public async Task PostBatch_ExpiredJwtReturns401_InactiveOrMismatchedActorReturns403()
    {
        using var client = _factory.CreateClient();
        var now = TruncateToSeconds(DateTime.UtcNow.AddSeconds(-10));
        var payload = new
        {
            heartbeatOnly = false,
            pings = new[] { BuildPing(now, 14.469586, 121.195615) }
        };

        var expiredToken = _factory.MintRs256Token(expiresAtUtc: DateTimeOffset.UtcNow.AddSeconds(-30));
        using (var resp401 = await client.SendAsync(CreateJsonPost("/api/v2/gps/pings/batch", payload, expiredToken)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, resp401.StatusCode);
        }

        var inactiveToken = _factory.MintRs256Token(userId: 99, email: "inactive@switchfiber.ph");
        using (var respInactive = await client.SendAsync(CreateJsonPost("/api/v2/gps/pings/batch", payload, inactiveToken, actorEmail: "inactive@switchfiber.ph", actorId: 99)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, respInactive.StatusCode);
        }

        var validToken = _factory.MintRs256Token(userId: 42, email: "tech@switchfiber.ph");
        using (var respMismatch = await client.SendAsync(CreateJsonPost("/api/v2/gps/pings/batch", payload, validToken, actorEmail: "tech@switchfiber.ph", actorId: 777)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, respMismatch.StatusCode);
        }
    }

    [Fact]
    public async Task PostBatch_IdempotentDeduplicationAndConcurrentOverlap_No500AndExactCounts()
    {
        using var client = _factory.CreateClient();
        var cacheStore = _factory.Services.GetRequiredService<IOutputCacheStore>();
        await cacheStore.EvictByTagAsync(GpsEndpoints.GpsConfigCacheTag, CancellationToken.None);
        var token = _factory.MintRs256Token();
        var baseTime = TruncateToSeconds(DateTime.UtcNow.AddSeconds(-90));

        // Intra-batch duplicates (same UTC second with different milliseconds)
        var intraPayload = new
        {
            heartbeatOnly = false,
            pings = new[]
            {
                BuildPing(baseTime.AddMilliseconds(100), 14.469500, 121.195600),
                BuildPing(baseTime.AddMilliseconds(900), 14.469510, 121.195610),
                BuildPing(baseTime.AddSeconds(20), 14.469520, 121.195620)
            }
        };

        using (var firstResp = await client.SendAsync(CreateJsonPost("/api/v2/gps/pings/batch", intraPayload, token)))
        {
            Assert.Equal(HttpStatusCode.OK, firstResp.StatusCode);
            var json = await ReadJsonAsync<GpsBatchIngestResponse>(firstResp);
            Assert.Equal(2, json.Accepted);
            Assert.Equal(1, json.SkippedDuplicates);
            Assert.Equal(0, json.Rejected);
            Assert.True(json.LiveUpdated);
        }

        // Cross-request duplicate replay
        using (var replayResp = await client.SendAsync(CreateJsonPost("/api/v2/gps/pings/batch", intraPayload, token)))
        {
            Assert.Equal(HttpStatusCode.OK, replayResp.StatusCode);
            var json = await ReadJsonAsync<GpsBatchIngestResponse>(replayResp);
            Assert.Equal(0, json.Accepted);
            Assert.Equal(3, json.SkippedDuplicates);
        }

        // 10 concurrent overlapping batches covering 5 new timestamps
        var concurrentBase = TruncateToSeconds(DateTime.UtcNow.AddSeconds(-50));
        var concurrentPayload = new
        {
            heartbeatOnly = false,
            pings = Enumerable.Range(0, 5)
                .Select(i => BuildPing(concurrentBase.AddSeconds(i * 5), 14.470000 + (i * 0.0001), 121.196000 + (i * 0.0001)))
                .ToArray()
        };

        var tasks = Enumerable.Range(0, 10)
            .Select(_ => client.SendAsync(CreateJsonPost("/api/v2/gps/pings/batch", concurrentPayload, token)))
            .ToArray();
        var responses = await Task.WhenAll(tasks);

        var totalAccepted = 0;
        var totalSkipped = 0;
        foreach (var resp in responses)
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var body = await ReadJsonAsync<GpsBatchIngestResponse>(resp);
            totalAccepted += body.Accepted;
            totalSkipped += body.SkippedDuplicates;
            resp.Dispose();
        }

        Assert.Equal(5, totalAccepted);
        Assert.Equal(45, totalSkipped);
        Assert.Equal(7, _factory.Repository.GetStoredPings(42).Count);
    }

    [Fact]
    public async Task PostBatch_OutOfOrderBackfill_DoesNotRegressLiveOrStampCurrentWorkClock()
    {
        using var client = _factory.CreateClient();
        var cacheStore = _factory.Services.GetRequiredService<IOutputCacheStore>();
        await cacheStore.EvictByTagAsync(GpsEndpoints.GpsConfigCacheTag, CancellationToken.None);
        var token = _factory.MintRs256Token();

        var latestTime = TruncateToSeconds(DateTime.UtcNow.AddSeconds(-15));
        var backfillTime = latestTime.AddMinutes(-30);

        // Live ping arrives first
        var livePayload = new
        {
            heartbeatOnly = false,
            pings = new[] { BuildPing(latestTime, 14.500000, 121.200000, isOfflineBackfill: false) }
        };
        using (var liveResp = await client.SendAsync(CreateJsonPost("/api/v2/gps/pings/batch", livePayload, token)))
        {
            Assert.Equal(HttpStatusCode.OK, liveResp.StatusCode);
            var r = await ReadJsonAsync<GpsBatchIngestResponse>(liveResp);
            Assert.True(r.LiveUpdated);
        }

        // Older offline backfill arrives later without workClock/entity
        var backfillPayload = new
        {
            heartbeatOnly = false,
            pings = new[]
            {
                new Dictionary<string, object?>
                {
                    ["recordedAtUtc"] = backfillTime.ToString("yyyy-MM-ddTHH:mm:ss.000Z"),
                    ["latitude"] = 14.410000,
                    ["longitude"] = 121.110000,
                    ["accuracyMeters"] = 15,
                    ["isOfflineBackfill"] = true,
                    ["activityState"] = "IDLE"
                }
            }
        };
        using (var backfillResp = await client.SendAsync(CreateJsonPost("/api/v2/gps/pings/batch", backfillPayload, token)))
        {
            Assert.Equal(HttpStatusCode.OK, backfillResp.StatusCode);
            var r = await ReadJsonAsync<GpsBatchIngestResponse>(backfillResp);
            Assert.Equal(1, r.Accepted);
            Assert.False(r.LiveUpdated);
        }

        var live = _factory.Repository.GetStoredLive(42)!;
        Assert.Equal(14.500000m, live.Latitude);
        Assert.Equal(121.200000m, live.Longitude);
        Assert.Equal(latestTime, live.RecordedAtUtc);
        Assert.Equal(99, live.ActiveWorkClockId);
        Assert.Equal("JOB_ORDER", live.ActiveEntityType);
        Assert.Equal(888, live.ActiveEntityId);

        var storedBackfill = _factory.Repository.GetStoredPings(42).Single(p => p.RecordedAtUtc == backfillTime);
        Assert.Equal(4, storedBackfill.TeamId); // durable teamId preserved
        Assert.Null(storedBackfill.WorkClockSessionId); // current clock NOT stamped on backfill
        Assert.Null(storedBackfill.EntityType);
        Assert.Null(storedBackfill.EntityId);
        Assert.Equal("IDLE", storedBackfill.ActivityState);
        Assert.True((storedBackfill.Flags & 8) != 0);

        // Mixed batch: older backfill + newer live ping
        var newerTime = latestTime.AddSeconds(10);
        var mixedPayload = new
        {
            heartbeatOnly = false,
            pings = new[]
            {
                BuildPing(backfillTime.AddSeconds(-60), 14.400000, 121.100000, isOfflineBackfill: true),
                BuildPing(newerTime, 14.510000, 121.210000, isOfflineBackfill: false)
            }
        };
        using (var mixedResp = await client.SendAsync(CreateJsonPost("/api/v2/gps/pings/batch", mixedPayload, token)))
        {
            Assert.Equal(HttpStatusCode.OK, mixedResp.StatusCode);
            var r = await ReadJsonAsync<GpsBatchIngestResponse>(mixedResp);
            Assert.Equal(2, r.Accepted);
            Assert.True(r.LiveUpdated);
        }

        Assert.Equal(newerTime, _factory.Repository.GetStoredLive(42)!.RecordedAtUtc);
    }

    [Fact]
    public async Task PostBatch_HeartbeatOnly_DoesNotInsertBreadcrumbsAndRefreshesLiveWithoutRegressingPosition()
    {
        using var client = _factory.CreateClient();
        var cacheStore = _factory.Services.GetRequiredService<IOutputCacheStore>();
        await cacheStore.EvictByTagAsync(GpsEndpoints.GpsConfigCacheTag, CancellationToken.None);
        var token = _factory.MintRs256Token();

        var latestTime = TruncateToSeconds(DateTime.UtcNow.AddSeconds(-20));
        var initialPayload = new
        {
            heartbeatOnly = false,
            pings = new[] { BuildPing(latestTime, 14.469586, 121.195615, batteryPct: 80, isCharging: false, isMocked: false) }
        };
        using (var initResp = await client.SendAsync(CreateJsonPost("/api/v2/gps/pings/batch", initialPayload, token)))
        {
            Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);
        }

        var olderHbTime = latestTime.AddMinutes(-2);
        var hbPayload = new
        {
            heartbeatOnly = true,
            pings = new[] { BuildPing(olderHbTime, 14.111111, 121.111111, batteryPct: 55, isCharging: true, isMocked: true) }
        };

        using (var hbResp = await client.SendAsync(CreateJsonPost("/api/v2/gps/pings/batch", hbPayload, token)))
        {
            Assert.Equal(HttpStatusCode.OK, hbResp.StatusCode);
            var r = await ReadJsonAsync<GpsBatchIngestResponse>(hbResp);
            Assert.Equal(0, r.Accepted);
            Assert.Equal(0, r.SkippedDuplicates);
            Assert.Equal(0, r.Rejected);
            Assert.True(r.LiveUpdated);
            Assert.Equal(240, r.RecommendedIntervalSeconds);
        }

        Assert.Single(_factory.Repository.GetStoredPings(42));
        var live = _factory.Repository.GetStoredLive(42)!;
        Assert.Equal(14.469586m, live.Latitude);
        Assert.Equal(latestTime, live.RecordedAtUtc);
        Assert.Equal((byte)55, live.BatteryPct);
        Assert.True((live.Flags & 2) != 0); // isMocked refreshed
        Assert.True((live.Flags & 4) != 0); // isCharging refreshed
    }

    [Fact]
    public async Task PostBatch_MockedAndMinimalHeadlessPings_PersistedAndPreserveLiveFields()
    {
        using var client = _factory.CreateClient();
        var cacheStore = _factory.Services.GetRequiredService<IOutputCacheStore>();
        await cacheStore.EvictByTagAsync(GpsEndpoints.GpsConfigCacheTag, CancellationToken.None);
        var token = _factory.MintRs256Token();

        var t1 = TruncateToSeconds(DateTime.UtcNow.AddSeconds(-40));
        var mockedPayload = new
        {
            heartbeatOnly = false,
            pings = new[] { BuildPing(t1, 14.469586, 121.195615, batteryPct: 68, isMocked: true, teamId: 4) }
        };
        using (var resp1 = await client.SendAsync(CreateJsonPost("/api/v2/gps/pings/batch", mockedPayload, token)))
        {
            Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);
        }

        // Minimal headless wake payload omitting optional fields
        var t2 = t1.AddSeconds(20);
        var minimalPayload = new
        {
            heartbeatOnly = false,
            pings = new[]
            {
                new
                {
                    recordedAtUtc = t2.ToString("yyyy-MM-ddTHH:mm:ss.000Z"),
                    latitude = 14.469900,
                    longitude = 121.195900,
                    isMoving = false,
                    isMocked = true,
                    isCharging = false,
                    isOfflineBackfill = false,
                    activityState = "IDLE"
                }
            }
        };
        using (var resp2 = await client.SendAsync(CreateJsonPost("/api/v2/gps/pings/batch", minimalPayload, token)))
        {
            Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
            var r = await ReadJsonAsync<GpsBatchIngestResponse>(resp2);
            Assert.Equal(1, r.Accepted);
            Assert.Equal(0, r.Rejected);
            Assert.True(r.LiveUpdated);
        }

        var liveResp = await client.GetAsync("/api/v2/gps/live");
        Assert.Equal(HttpStatusCode.OK, liveResp.StatusCode);
        using var liveDoc = JsonDocument.Parse(await liveResp.Content.ReadAsStringAsync());
        var liveItem = liveDoc.RootElement.GetProperty("items")[0];
        Assert.True(liveItem.GetProperty("isMocked").GetBoolean());
        Assert.Equal(68, liveItem.GetProperty("batteryPct").GetInt32()); // preserved via COALESCE
        Assert.Equal(4, liveItem.GetProperty("teamId").GetInt32()); // preserved via COALESCE
        Assert.EndsWith("Z", liveItem.GetProperty("recordedAtUtc").GetString()!, StringComparison.Ordinal);

        var manilaDate = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8)).ToString("yyyy-MM-dd");
        var routeResp = await client.GetAsync($"/api/v2/gps/routes/42?date={manilaDate}");
        Assert.Equal(HttpStatusCode.OK, routeResp.StatusCode);
        using var routeDoc = JsonDocument.Parse(await routeResp.Content.ReadAsStringAsync());
        Assert.Equal(2, routeDoc.RootElement.GetProperty("mockFlaggedCount").GetInt32());
        Assert.True(routeDoc.RootElement.GetProperty("points")[0].GetProperty("isMocked").GetBoolean());
    }

    [Fact]
    public async Task PostBatch_PartialInvalidAndFloatSensors_Returns200Not400()
    {
        using var client = _factory.CreateClient();
        var cacheStore = _factory.Services.GetRequiredService<IOutputCacheStore>();
        await cacheStore.EvictByTagAsync(GpsEndpoints.GpsConfigCacheTag, CancellationToken.None);
        var token = _factory.MintRs256Token();
        var now = TruncateToSeconds(DateTime.UtcNow.AddSeconds(-15));

        var payload = new
        {
            heartbeatOnly = false,
            pings = new object[]
            {
                new
                {
                    recordedAtUtc = now.ToString("yyyy-MM-ddTHH:mm:ss.000Z"),
                    latitude = 14.469586,
                    longitude = 121.195615,
                    accuracyMeters = 12.6,
                    speedKmh = 18.4,
                    headingDeg = 90.4,
                    batteryPct = -1,
                    isMoving = true,
                    activityState = "MOVING"
                },
                new
                {
                    recordedAtUtc = now.AddSeconds(-5).ToString("yyyy-MM-ddTHH:mm:ss.000Z"),
                    latitude = 14.469586,
                    longitude = 121.195615,
                    accuracyMeters = 500
                },
                new
                {
                    recordedAtUtc = now.AddSeconds(-10).ToString("yyyy-MM-ddTHH:mm:ss.000Z"),
                    latitude = 14.469586,
                    longitude = 121.195615,
                    accuracyMeters = 40000
                },
                new
                {
                    recordedAtUtc = now.AddSeconds(-15).ToString("yyyy-MM-ddTHH:mm:ss.000Z"),
                    latitude = 0.0,
                    longitude = 0.0
                },
                new
                {
                    recordedAtUtc = "not-a-valid-date",
                    latitude = 14.469586,
                    longitude = 121.195615
                }
            }
        };

        using var resp = await client.SendAsync(CreateJsonPost("/api/v2/gps/pings/batch", payload, token));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var result = await ReadJsonAsync<GpsBatchIngestResponse>(resp);
        Assert.Equal(1, result.Accepted);
        Assert.Equal(4, result.Rejected);
        Assert.True(result.LiveUpdated);
        Assert.NotEmpty(result.RejectionReasons);

        var stored = _factory.Repository.GetStoredPings(42).Single();
        Assert.Equal((short)13, stored.AccuracyMeters);
        Assert.Equal((short)90, stored.HeadingDeg);
        Assert.Null(stored.BatteryPct);
    }

    [Fact]
    public async Task AdminDisabledPolicy_ConfigAndBatchMatchMobileKillSwitchPhrase()
    {
        _factory.Repository.SetConfig(new TechGpsConfigDto(
            SchemaReady: true,
            TrackingEnabled: false,
            ShiftOnly: true,
            MovingIntervalSeconds: 20,
            MinDistanceMeters: 35,
            StationaryHeartbeatSeconds: 240,
            MaxAccuracyMeters: 100,
            RawRetentionDays: 60,
            LiveStaleMinutes: 5,
            MaxBatchSize: 250,
            UpdatedBy: "admin@switchfiber.ph",
            UpdatedAtUtc: DateTime.UtcNow));

        using var client = _factory.CreateClient();
        var cacheStore = _factory.Services.GetRequiredService<IOutputCacheStore>();
        await cacheStore.EvictByTagAsync(GpsEndpoints.GpsConfigCacheTag, CancellationToken.None);
        var token = _factory.MintRs256Token();

        using (var cfgResp = await client.SendAsync(CreateMobileRequest(HttpMethod.Get, "/api/v2/gps/config", token)))
        {
            Assert.Equal(HttpStatusCode.OK, cfgResp.StatusCode);
            using var cfgDoc = JsonDocument.Parse(await cfgResp.Content.ReadAsStringAsync());
            Assert.False(cfgDoc.RootElement.GetProperty("trackingEnabled").GetBoolean());
        }

        var now = TruncateToSeconds(DateTime.UtcNow.AddSeconds(-10));
        var payload = new
        {
            heartbeatOnly = false,
            pings = new[]
            {
                BuildPing(now, 14.469586, 121.195615),
                BuildPing(now.AddSeconds(5), 14.469600, 121.195620)
            }
        };

        using var batchResp = await client.SendAsync(CreateJsonPost("/api/v2/gps/pings/batch", payload, token));
        Assert.Equal(HttpStatusCode.OK, batchResp.StatusCode);
        var result = await ReadJsonAsync<GpsBatchIngestResponse>(batchResp);
        Assert.Equal(0, result.Accepted);
        Assert.Equal(2, result.Rejected);
        Assert.False(result.LiveUpdated);
        Assert.Contains(result.RejectionReasons, r => r.Contains("disabled by administrator", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task BatchLimits_20RapidRoundsOf250Succeed_LowerConfiguredMaxStillAccepts250_251Returns400()
    {
        // Lower configured maxBatchSize to 100 while devices may still flush cached 250-ping batches
        _factory.Repository.SetConfig(new TechGpsConfigDto(
            SchemaReady: true,
            TrackingEnabled: true,
            ShiftOnly: true,
            MovingIntervalSeconds: 20,
            MinDistanceMeters: 35,
            StationaryHeartbeatSeconds: 240,
            MaxAccuracyMeters: 100,
            RawRetentionDays: 60,
            LiveStaleMinutes: 5,
            MaxBatchSize: 100,
            UpdatedBy: "admin@switchfiber.ph",
            UpdatedAtUtc: DateTime.UtcNow));

        using var client = _factory.CreateClient();
        var cacheStore = _factory.Services.GetRequiredService<IOutputCacheStore>();
        await cacheStore.EvictByTagAsync(GpsEndpoints.GpsConfigCacheTag, CancellationToken.None);
        var token = _factory.MintRs256Token();
        var start = TruncateToSeconds(DateTime.UtcNow.AddMinutes(-120));

        for (var round = 0; round < 20; round++)
        {
            var pings = Enumerable.Range(0, 250)
                .Select(i => BuildPing(start.AddSeconds((round * 250) + i), 14.469586, 121.195615))
                .ToArray();
            var payload = new { heartbeatOnly = false, pings };

            using var resp = await client.SendAsync(CreateJsonPost("/api/v2/gps/pings/batch", payload, token));
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var r = await ReadJsonAsync<GpsBatchIngestResponse>(resp);
            Assert.Equal(250, r.Accepted);
            Assert.Equal(0, r.Rejected);
        }

        Assert.Equal(5000, _factory.Repository.GetStoredPings(42).Count);

        var oversizedPings = Enumerable.Range(0, 251)
            .Select(i => BuildPing(start.AddSeconds(6000 + i), 14.469586, 121.195615))
            .ToArray();
        using var resp400 = await client.SendAsync(CreateJsonPost("/api/v2/gps/pings/batch", new { heartbeatOnly = false, pings = oversizedPings }, token));
        Assert.Equal(HttpStatusCode.BadRequest, resp400.StatusCode);
    }

    private static HttpRequestMessage CreateMobileRequest(HttpMethod method, string url, string bearerToken)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        req.Headers.Add("X-App-Source", "MOBILE_TECH_APP");
        req.Headers.Add("X-Actor-Email", "tech@switchfiber.ph");
        req.Headers.Add("X-Actor-Id", "42");
        return req;
    }

    private static HttpRequestMessage CreateJsonPost(
        string url,
        object payload,
        string bearerToken,
        string actorEmail = "tech@switchfiber.ph",
        int actorId = 42)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        req.Headers.Add("X-App-Source", "MOBILE_TECH_APP");
        req.Headers.Add("X-Actor-Email", actorEmail);
        req.Headers.Add("X-Actor-Id", actorId.ToString());
        return req;
    }

    private static Dictionary<string, object?> BuildPing(
        DateTime recordedAtUtc,
        double lat,
        double lng,
        int? accuracyMeters = 12,
        double? speedKmh = 18.0,
        int? headingDeg = 90,
        int? batteryPct = 72,
        bool isMoving = true,
        bool isMocked = false,
        bool isCharging = false,
        bool isOfflineBackfill = false,
        string activityState = "MOVING",
        int? teamId = 4,
        long? workClockSessionId = 99,
        string? entityType = "JOB_ORDER",
        int? entityId = 888) =>
        new()
        {
            ["recordedAtUtc"] = recordedAtUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["latitude"] = lat,
            ["longitude"] = lng,
            ["accuracyMeters"] = accuracyMeters,
            ["speedKmh"] = speedKmh,
            ["headingDeg"] = headingDeg,
            ["batteryPct"] = batteryPct,
            ["isMoving"] = isMoving,
            ["isMocked"] = isMocked,
            ["isCharging"] = isCharging,
            ["isOfflineBackfill"] = isOfflineBackfill,
            ["activityState"] = activityState,
            ["teamId"] = teamId,
            ["workClockSessionId"] = workClockSessionId,
            ["entityType"] = entityType,
            ["entityId"] = entityId
        };

    private static DateTime TruncateToSeconds(DateTime utc) =>
        new(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, utc.Second, DateTimeKind.Utc);

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<T>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }
}
