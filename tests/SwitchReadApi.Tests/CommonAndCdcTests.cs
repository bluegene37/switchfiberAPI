using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Primitives;
using SwitchReadApi.Audit;
using SwitchReadApi.Common;
using SwitchReadApi.Tests.TestSupport;
using Xunit;

namespace SwitchReadApi.Tests;

public sealed class CommonAndCdcTests : IClassFixture<GpsTestWebApplicationFactory>
{
    private readonly GpsTestWebApplicationFactory _factory;

    public CommonAndCdcTests(GpsTestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public void PaginationParams_ClampsAndParsesParameters()
    {
        var empty = PaginationParams.FromQuery(new QueryCollection());
        Assert.False(empty.IsPagedRequested);
        Assert.Equal(1, empty.PageNumber);
        Assert.Equal(PaginationParams.DefaultPageSize, empty.PageSize);

        var clampedHigh = PaginationParams.FromQuery(new QueryCollection(new Dictionary<string, StringValues>
        {
            ["pageNumber"] = "0",
            ["pageSize"] = "9999",
            ["sortBy"] = " id ",
            ["sortDir"] = "asc",
            ["search"] = "  alice  ",
            ["fresh"] = "true"
        }));
        Assert.True(clampedHigh.IsPagedRequested);
        Assert.Equal(1, clampedHigh.PageNumber);
        Assert.Equal(PaginationParams.MaxPageSize, clampedHigh.PageSize);
        Assert.Equal("id", clampedHigh.SortBy);
        Assert.Equal("asc", clampedHigh.SortDir);
        Assert.Equal("alice", clampedHigh.Search);
        Assert.True(clampedHigh.Fresh);

        var clampedLow = PaginationParams.FromQuery(new QueryCollection(new Dictionary<string, StringValues>
        {
            ["page"] = "3",
            ["pageSize"] = "-5",
            ["fresh"] = "1"
        }));
        Assert.True(clampedLow.IsPagedRequested);
        Assert.Equal(3, clampedLow.PageNumber);
        Assert.Equal(1, clampedLow.PageSize);
        Assert.Equal(2, clampedLow.Offset);
        Assert.True(clampedLow.Fresh);
    }

    [Fact]
    public void OrderByHelper_RejectsSqlInjectionAndUsesAllowlist()
    {
        var allowlist = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = "Id",
            ["name"] = "[Name]"
        };

        Assert.Equal(
            "ORDER BY Id DESC",
            OrderByHelper.Resolve("name; DROP TABLE Users;--", "asc", allowlist, "ORDER BY Id DESC", "Id"));

        Assert.Equal(
            "ORDER BY [Name] ASC, Id ASC",
            OrderByHelper.Resolve("name", "ASC", allowlist, "ORDER BY Id DESC", "Id"));

        // Invalid sortDir defaults safely to DESC
        Assert.Equal(
            "ORDER BY [Name] DESC, Id DESC",
            OrderByHelper.Resolve("name", "ASC; DROP TABLE Users", allowlist, "ORDER BY Id DESC", "Id"));

        Assert.Equal(
            "ORDER BY CASE WHEN Id = @SearchId THEN 0 ELSE 1 END, Id DESC",
            OrderByHelper.PrioritizeExactId("ORDER BY Id DESC", "Id", hasSearchId: true));
    }

    [Fact]
    public void SqlFilterBuilder_EscapesLikeWildcardsAndParsesSearchIds()
    {
        var filter = new SqlFilterBuilder();
        filter.AddLike("FullName", "Name", @"100%_test\[abc]");
        filter.AddIn("Status", "St", ["Open", "open", "Closed", " "]);

        var where = filter.BuildWhere();
        Assert.Contains("FullName LIKE @Name ESCAPE '\\'", where, StringComparison.Ordinal);
        Assert.Equal(@"%100\%\_test\\\[abc]%", filter.Parameters.Get<string>("Name"));
        Assert.Contains("Status IN (@St0, @St1)", where, StringComparison.Ordinal);
        Assert.Equal("Open", filter.Parameters.Get<string>("St0"));
        Assert.Equal("Closed", filter.Parameters.Get<string>("St1"));

        Assert.True(SqlFilterBuilder.TryParseSearchId("#1234", out var id1));
        Assert.Equal(1234, id1);
        Assert.False(SqlFilterBuilder.TryParseSearchId("0", out _));
        Assert.False(SqlFilterBuilder.TryParseSearchId("abc", out _));
    }

    [Fact]
    public void CdcAuditCollectorService_ComparePosition_ComparesFullLsnAndSeqValTuple()
    {
        byte[] lsn1 = [0, 0, 0, 1, 0, 0, 0, 2, 0, 1];
        byte[] lsn2 = [0, 0, 0, 1, 0, 0, 0, 3, 0, 1];
        byte[] seq1 = [0, 0, 0, 1, 0, 0, 0, 2, 0, 1];
        byte[] seq2 = [0, 0, 0, 1, 0, 0, 0, 2, 0, 2];

        // Same LSN, higher SeqVal -> positive (prevents mid-LSN stall!)
        Assert.True(CdcAuditCollectorService.ComparePosition(lsn1, seq2, lsn1, seq1) > 0);
        // Same LSN, same SeqVal -> zero (prevents redundant re-queries!)
        Assert.Equal(0, CdcAuditCollectorService.ComparePosition(lsn1, seq1, lsn1, seq1));
        // Higher LSN, lower SeqVal -> positive
        Assert.True(CdcAuditCollectorService.ComparePosition(lsn2, seq1, lsn1, seq2) > 0);
        // Lower LSN, higher SeqVal -> negative
        Assert.True(CdcAuditCollectorService.ComparePosition(lsn1, seq2, lsn2, seq1) < 0);
    }

    [Fact]
    public void AuditWriter_BuildChangesJson_HandlesCreateUpdateDeleteAndIgnoredColumns()
    {
        var before = new Dictionary<string, object?>
        {
            ["Status"] = "Pending",
            ["Notes"] = "Old note",
            ["Same"] = "unchanged",
            ["RowVersion"] = new byte[] { 1, 2, 3 },
            ["__$start_lsn"] = new byte[] { 0, 1 }
        };
        var after = new Dictionary<string, object?>
        {
            ["Status"] = "Activated",
            ["Notes"] = "Old note",
            ["Same"] = "unchanged",
            ["RowVersion"] = new byte[] { 1, 2, 4 },
            ["__$start_lsn"] = new byte[] { 0, 2 }
        };

        var updateDiff = AuditWriter.BuildChangesJson(before, after, "UPDATE");
        Assert.Equal(["Status"], updateDiff.ChangedFieldNames);
        Assert.Equal("Status", updateDiff.ChangedFieldsCsv);
        using var doc = JsonDocument.Parse(updateDiff.ChangesJson!);
        Assert.Equal("Pending", doc.RootElement.GetProperty("Status").GetProperty("old").GetString());
        Assert.Equal("Activated", doc.RootElement.GetProperty("Status").GetProperty("new").GetString());

        var createDiff = AuditWriter.BuildChangesJson(null, new Dictionary<string, object?>
        {
            ["Code"] = "ST_NEW",
            ["Empty"] = "",
            ["RowVersion"] = new byte[] { 1 }
        }, "CREATE");
        Assert.Equal(["Code"], createDiff.ChangedFieldNames);

        var deleteDiff = AuditWriter.BuildChangesJson(new Dictionary<string, object?>
        {
            ["Code"] = "ST_OLD"
        }, null, "DELETE");
        Assert.Equal(["Code"], deleteDiff.ChangedFieldNames);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("?pageNumber=1&status=Open", "?pageNumber=1&status=Open")]
    [InlineData("?secret=mysecret&transid=123", "?secret=[REDACTED]&transid=123")]
    [InlineData("?Token=abc&APIKEY=xyz&api_key=123&Password=pw&key=k1&ok=yes", "?Token=[REDACTED]&APIKEY=[REDACTED]&api_key=[REDACTED]&Password=[REDACTED]&key=[REDACTED]&ok=yes")]
    public void QueryRedaction_RedactsSensitiveParamsAndPreservesOthers(string rawQuery, string expected)
    {
        var qs = string.IsNullOrEmpty(rawQuery) ? QueryString.Empty : new QueryString(rawQuery);
        Assert.Equal(expected, Program.RedactSensitiveQueryString(qs));
    }

    [Fact]
    public async Task SecurityHeaders_AndOpenApiEnvironmentGate_WorkAsExpected()
    {
        using var stagingClient = _factory.CreateClient();
        using var healthResp = await stagingClient.GetAsync("/api/v2/health");
        Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
        Assert.Equal("nosniff", string.Join(",", healthResp.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("DENY", string.Join(",", healthResp.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("strict-origin-when-cross-origin", string.Join(",", healthResp.Headers.GetValues("Referrer-Policy")));

        using var stagingOpenApi = await stagingClient.GetAsync("/api/v2/openapi/v2.json");
        Assert.Equal(HttpStatusCode.OK, stagingOpenApi.StatusCode);

        using var prodFactory = _factory.WithWebHostBuilder(b => b.UseEnvironment("Production"));
        using var prodClient = prodFactory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var prodOpenApi = await prodClient.GetAsync("/api/v2/openapi/v2.json");
        Assert.Equal(HttpStatusCode.NotFound, prodOpenApi.StatusCode);
        using var prodDocs = await prodClient.GetAsync("/api/v2/docs");
        Assert.Equal(HttpStatusCode.NotFound, prodDocs.StatusCode);
    }

    [Fact]
    public async Task RateLimiter_Returns429WithRetryAfterWhenAuthEndpointLimitExceeded()
    {
        using var client = _factory.CreateClient();
        HttpResponseMessage? lastResp = null;

        for (var i = 0; i < 35; i++)
        {
            lastResp?.Dispose();
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/v2/auth/reset-password/validate")
            {
                Content = new StringContent("{\"token\":\"short\"}", System.Text.Encoding.UTF8, "application/json")
            };
            req.Headers.Add("X-Forwarded-For", "198.51.100.250");
            lastResp = await client.SendAsync(req);
            if (lastResp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                break;
            }
        }

        Assert.NotNull(lastResp);
        Assert.Equal(HttpStatusCode.TooManyRequests, lastResp!.StatusCode);
        Assert.True(lastResp.Headers.Contains("Retry-After"));
        lastResp.Dispose();
    }
}
