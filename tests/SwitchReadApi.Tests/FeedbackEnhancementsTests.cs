using SwitchReadApi.Endpoints;
using SwitchReadApi.Infrastructure;
using SwitchReadApi.Services;
using Xunit;

namespace SwitchReadApi.Tests;

public sealed class FeedbackEnhancementsTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("0", false)]
    [InlineData("000000000", false)]
    [InlineData("JO-5261", false)]
    [InlineData("12345678", false)]
    [InlineData("20231295a", false)]
    [InlineData("202312950", true)]
    [InlineData(" 202312950 ", true)]
    [InlineData("2023129501", true)]
    public void IsValidNumericAccountNo_ValidatesStrictly(string? input, bool expected)
    {
        Assert.Equal(expected, JobOrderWorkflowService.IsValidNumericAccountNo(input));
    }

    [Theory]
    [InlineData(null, "createdDate")]
    [InlineData("", "createdDate")]
    [InlineData("   ", "createdDate")]
    [InlineData("createdDate", "createdDate")]
    [InlineData("CREATEDDATE", "createdDate")]
    [InlineData("modifiedDate", "COALESCE(ModifiedDate, DateInstalled, createdDate)")]
    [InlineData("  ModifiedDate  ", "COALESCE(ModifiedDate, DateInstalled, createdDate)")]
    [InlineData("dateInstalled", "COALESCE(DateInstalled, installationdate, createdDate)")]
    [InlineData(" DATEINSTALLED ", "COALESCE(DateInstalled, installationdate, createdDate)")]
    [InlineData("unknown; DROP TABLE JobOrder;--", "createdDate")]
    public void ResolveDateFilterColumn_MapsAllowlistedColumnsOnly(string? dateField, string expectedColumn)
    {
        Assert.Equal(expectedColumn, JobOrdersEndpoints.ResolveDateFilterColumn(dateField));
    }

    [Fact]
    public void ManilaTime_ConvertUtcToManila_AddsEightHoursAndReturnsUnspecifiedKind()
    {
        var utc = new DateTime(2026, 12, 22, 16, 30, 45, DateTimeKind.Utc);
        var manila = ManilaTime.ConvertUtcToManila(utc);

        Assert.Equal(DateTimeKind.Unspecified, manila.Kind);
        Assert.Equal(new DateTime(2026, 12, 23, 0, 30, 45, DateTimeKind.Unspecified), manila);

        var now = ManilaTime.Now();
        Assert.Equal(DateTimeKind.Unspecified, now.Kind);
        Assert.Equal(now.Date, ManilaTime.Today());
    }

    [Theory]
    [InlineData("14.5995, 120.9842", true, 14.5995, 120.9842)]
    [InlineData("14.5995,120.9842", true, 14.5995, 120.9842)]
    [InlineData("0, 0", false, 0, 0)]
    [InlineData("91, 120", false, 0, 0)]
    [InlineData("14, 181", false, 0, 0)]
    [InlineData("abc, 120", false, 0, 0)]
    [InlineData("14.5995", false, 0, 0)]
    [InlineData(null, false, 0, 0)]
    public void LcpNapLocations_TryParseCoordinates_ValidatesRangeAndFormat(
        string? raw,
        bool expectedOk,
        double expectedLat,
        double expectedLng)
    {
        var ok = LcpNapLocationsEndpoints.TryParseCoordinates(raw, out var lat, out var lng);

        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(expectedLat, lat, precision: 6);
            Assert.Equal(expectedLng, lng, precision: 6);
        }
    }

    [Fact]
    public void LcpNapLocations_FindNearestLocations_SortsFiltersAndComputesFreePorts()
    {
        const double originLat = 14.5995;
        const double originLng = 120.9842;

        var locations = new List<LcpNapLocationsEndpoints.LcpNapLocationRow>
        {
            new()
            {
                Id = 1,
                Lcp = "LCP 01",
                Nap = "NAP 02",
                LcpNap = "LCP 01 NAP 02",
                PortTotal = 8,
                Coordinates = "14.6150, 120.9842", // ~1.72 km north
                Barangay = "Brgy B",
                City = "Manila"
            },
            new()
            {
                Id = 2,
                Lcp = "LCP 01",
                Nap = "NAP 01",
                LcpNap = "LCP 01 NAP 01",
                PortTotal = 8,
                Coordinates = "14.6005, 120.9842", // ~111 m north (nearest)
                Barangay = "Brgy A",
                City = "Manila"
            },
            new()
            {
                Id = 3,
                Lcp = "LCP 02",
                Nap = "NAP 01",
                LcpNap = "LCP 02 NAP 01",
                PortTotal = 2,
                Coordinates = "14.6040, 120.9842", // ~500 m north
                Barangay = "Brgy C",
                City = "Manila"
            },
            new()
            {
                Id = 4,
                Lcp = "LCP 03",
                Nap = "NAP 01",
                LcpNap = "LCP 03 NAP 01",
                PortTotal = null,
                Coordinates = "0, 0" // invalid, excluded from totalIndexed
            },
            new()
            {
                Id = 5,
                Lcp = "LCP 04",
                Nap = "NAP 01",
                LcpNap = "LCP 04 NAP 01",
                PortTotal = null,
                Coordinates = "14.6080, 120.9842" // ~945 m north
            }
        };

        var usedPorts = new List<LcpNapLocationsEndpoints.UsedPortRow>
        {
            // Box 2: 2 distinct used ports across normalized Port & LcpNapPort
            new() { Lcp = "LCP 01", Nap = "NAP 01", LcpNap = "LCP 01 NAP 01", Port = "PORT 001", LcpNapPort = "LCP 01 NAP 01 PORT 001" },
            new() { Lcp = " lcp  01 ", Nap = "nap 01", LcpNap = "", Port = "port  001", LcpNapPort = "" },
            new() { Lcp = "", Nap = "", LcpNap = "LCP 01 NAP 01", Port = "", LcpNapPort = "LCP 01 NAP 01 PORT 002" },
            // Box 3: over-allocated (3 ports on portTotal=2 -> freePorts clamped to 0)
            new() { Lcp = "LCP 02", Nap = "NAP 01", LcpNap = "LCP 02 NAP 01", Port = "PORT 001" },
            new() { Lcp = "LCP 02", Nap = "NAP 01", LcpNap = "LCP 02 NAP 01", Port = "PORT 002" },
            new() { Lcp = "LCP 02", Nap = "NAP 01", LcpNap = "LCP 02 NAP 01", Port = "PORT 003" }
        };

        // Test distance filter (1000m excludes Box 1 at ~1723m) and sorting
        var result = LcpNapLocationsEndpoints.FindNearestLocations(
            originLat,
            originLng,
            limit: 10,
            maxDistanceMeters: 1000,
            locations,
            usedPorts);

        Assert.Equal(4, result.TotalIndexed);
        Assert.Equal(3, result.Items.Count);

        Assert.Equal(2, result.Items[0].Id);
        Assert.Equal(2, result.Items[0].UsedPorts);
        Assert.Equal(6, result.Items[0].FreePorts);

        Assert.Equal(3, result.Items[1].Id);
        Assert.Equal(3, result.Items[1].UsedPorts);
        Assert.Equal(0, result.Items[1].FreePorts);

        Assert.Equal(5, result.Items[2].Id);
        Assert.Equal(0, result.Items[2].UsedPorts);
        Assert.Null(result.Items[2].FreePorts);

        Assert.True(result.Items[0].DistanceMeters < result.Items[1].DistanceMeters);
        Assert.True(result.Items[1].DistanceMeters < result.Items[2].DistanceMeters);

        // Test limit clamping (<= 0 clamps to 1; > 20 clamps to 20)
        var minClamped = LcpNapLocationsEndpoints.FindNearestLocations(
            originLat, originLng, limit: 0, maxDistanceMeters: null, locations, usedPorts);
        Assert.Single(minClamped.Items);
        Assert.Equal(2, minClamped.Items[0].Id);

        var maxClamped = LcpNapLocationsEndpoints.FindNearestLocations(
            originLat, originLng, limit: 50, maxDistanceMeters: null, locations, usedPorts);
        Assert.Equal(4, maxClamped.Items.Count);
    }

    [Fact]
    public void LcpNapLocations_FindNearestLocations_ExcludesLcpOnlyEntriesByDefault()
    {
        const double originLat = 14.474637;
        const double originLng = 121.195953;

        var locations = new List<LcpNapLocationsEndpoints.LcpNapLocationRow>
        {
            new() { Id = 10, Lcp = "LCP 031", Nap = null, LcpNap = "LCP 031 NONE", PortTotal = 8, Coordinates = "14.474890, 121.195800" },
            new() { Id = 11, Lcp = "LCP 032", Nap = "NONE", LcpNap = "LCP 032 NONE", PortTotal = 8, Coordinates = "14.474700, 121.195900" },
            new() { Id = 1, Lcp = "LCP 031", Nap = "NAP 001", LcpNap = "LCP 031 NAP 001", PortTotal = 8, Coordinates = "14.474414, 121.196214" }
        };

        var defaultRes = LcpNapLocationsEndpoints.FindNearestLocations(
            originLat, originLng, limit: 3, maxDistanceMeters: null, locations, []);
        Assert.Single(defaultRes.Items);
        Assert.Equal(1, defaultRes.Items[0].Id);

        var includeRes = LcpNapLocationsEndpoints.FindNearestLocations(
            originLat, originLng, limit: 3, maxDistanceMeters: null, locations, [], includeLcpOnly: true);
        Assert.Equal(3, includeRes.Items.Count);
        Assert.Equal(11, includeRes.Items[0].Id);
        Assert.Equal(10, includeRes.Items[1].Id);
        Assert.Equal(1, includeRes.Items[2].Id);
    }
}
