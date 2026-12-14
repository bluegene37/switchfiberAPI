using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SwitchReadApi.Configuration;

namespace SwitchReadApi.Data;

/// <summary>
/// Creates pooled SQL Server connections for Azure SQL / SQL Server.
/// </summary>
public sealed class SqlConnectionFactory
{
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
        var builder = new SqlConnectionStringBuilder(raw)
        {
            Pooling = true,
            ConnectTimeout = opts.ConnectTimeoutSeconds,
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

    public SqlConnection CreateConnection() => new(_connectionString);

    public SqlConnection CreateWriteConnection() => new(_writeConnectionString);

    public string GetSafeDatabaseName() => _databaseName;
}
