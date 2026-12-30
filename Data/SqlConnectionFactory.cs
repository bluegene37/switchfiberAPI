using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SwitchReadApi.Configuration;

namespace SwitchReadApi.Data;

/// <summary>
/// Creates pooled SQL Server connections for Azure SQL / SQL Server with transient fault retry.
/// </summary>
public sealed class SqlConnectionFactory
{
    private static readonly int[] AzureSqlTransientErrorNumbers =
    [
        40613, // Azure SQL database unavailable (incl. serverless auto-pause wakeup)
        40197, // Service encountered an error processing request
        40501, // Service is currently busy
        40615, // Cannot connect to server
        49918, // Cannot process request. Not enough resources
        49919, // Cannot process create/update request
        49920, // Cannot process request. Too many operations in progress
        10928, // Resource ID limit reached
        10929, // Resource ID minimum guarantee hit
        -2,    // Connection/command timeout
        1205   // Deadlock victim
    ];

    private static readonly SqlRetryLogicBaseProvider TransientRetryProvider =
        SqlConfigurableRetryFactory.CreateExponentialRetryProvider(new SqlRetryLogicOption
        {
            NumberOfTries = 4,
            DeltaTime = TimeSpan.FromSeconds(1),
            MaxTimeInterval = TimeSpan.FromSeconds(15),
            TransientErrors = AzureSqlTransientErrorNumbers
        });

    private readonly string _connectionString;
    private readonly string _writeConnectionString;
    private readonly string _databaseName;

    public int CommandTimeoutSeconds { get; }

    public SqlConnectionFactory(IConfiguration configuration, IOptions<DatabaseOptions> dbOptions)
    {
        var raw = configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new InvalidOperationException(
                "ConnectionStrings:DefaultConnection is not configured. Set it in environment variables or appsettings.<Environment>.json.");
        }

        var opts = dbOptions.Value;
        var connectTimeout = opts.ConnectTimeoutSeconds > 0 ? opts.ConnectTimeoutSeconds : 45;
        var builder = new SqlConnectionStringBuilder(raw)
        {
            Pooling = true,
            ConnectTimeout = connectTimeout,
            ApplicationName = "SwitchReadApi",
            ApplicationIntent = ApplicationIntent.ReadOnly
        };

        if (builder.MinPoolSize < opts.MinPoolSize)
        {
            builder.MinPoolSize = opts.MinPoolSize;
        }

        if (builder.MaxPoolSize < opts.MaxPoolSize)
        {
            builder.MaxPoolSize = opts.MaxPoolSize;
        }

        _connectionString = builder.ConnectionString;
        builder.ApplicationIntent = ApplicationIntent.ReadWrite;
        _writeConnectionString = builder.ConnectionString;
        _databaseName = string.IsNullOrWhiteSpace(builder.InitialCatalog) ? "unknown" : builder.InitialCatalog;
        CommandTimeoutSeconds = Math.Clamp(opts.CommandTimeoutSeconds, 5, 300);
    }

    public SqlConnection CreateConnection() => new(_connectionString)
    {
        RetryLogicProvider = TransientRetryProvider
    };

    public SqlConnection CreateWriteConnection() => new(_writeConnectionString)
    {
        RetryLogicProvider = TransientRetryProvider
    };

    public string GetSafeDatabaseName() => _databaseName;
}
