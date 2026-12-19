using SwitchReadApi.Services;
using Xunit;

namespace SwitchReadApi.Tests;

public sealed class GpsSqlContractTests
{
    [Fact]
    public void RepositorySql_ContainsConcurrencyAndBackfillGuards()
    {
        Assert.Contains("sp_getapplock", SqlGpsRepository.UserAppLockSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Transaction", SqlGpsRepository.UserAppLockSql, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("WHERE NOT EXISTS", SqlGpsRepository.InsertPingsSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("existing.UserId = @UserId", SqlGpsRepository.InsertPingsSql, StringComparison.Ordinal);
        Assert.Contains("existing.RecordedAtUtc = j.recordedAtUtc", SqlGpsRepository.InsertPingsSql, StringComparison.Ordinal);

        Assert.Contains("WITH (HOLDLOCK)", SqlGpsRepository.MergeLiveSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("@RecordedAtUtc >= target.RecordedAtUtc", SqlGpsRepository.MergeLiveSql, StringComparison.Ordinal);
        Assert.Contains("@RecordedAtUtc < target.RecordedAtUtc AND @HeartbeatOnly = 1", SqlGpsRepository.MergeLiveSql, StringComparison.Ordinal);
        Assert.Contains("COALESCE(@BatteryPct, target.BatteryPct)", SqlGpsRepository.MergeLiveSql, StringComparison.Ordinal);
        Assert.Contains("COALESCE(@TeamId, target.TeamId)", SqlGpsRepository.MergeLiveSql, StringComparison.Ordinal);
        Assert.Contains("SELECT @@ROWCOUNT;", SqlGpsRepository.MergeLiveSql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Migration012_ContainsIgnoreDupKeyUniqueIndex()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? migrationPath = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "Sql", "012_gps_tracking.sql");
            if (File.Exists(candidate))
            {
                migrationPath = candidate;
                break;
            }

            dir = dir.Parent;
        }

        Assert.NotNull(migrationPath);
        var sql = File.ReadAllText(migrationPath!);
        Assert.Contains("UX_TechGpsPings_User_Recorded", sql, StringComparison.Ordinal);
        Assert.Contains("IGNORE_DUP_KEY = ON", sql, StringComparison.OrdinalIgnoreCase);
    }
}
