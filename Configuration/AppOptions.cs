namespace SwitchReadApi.Configuration;

public sealed class CachingOptions
{
    public const string SectionName = "Caching";

    public int UnpagedTtlSeconds { get; set; } = 30;
    public int PagedTtlSeconds { get; set; } = 15;
    public int SingleItemTtlSeconds { get; set; } = 15;
    public int SizeLimitMb { get; set; } = 512;
    public int MaximumBodySizeMb { get; set; } = 128;
}

public sealed class CorsOptions
{
    public const string SectionName = "Cors";

    public string[] AllowedOrigins { get; set; } = [];
}

public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    public int CommandTimeoutSeconds { get; set; } = 60;
    public int ConnectTimeoutSeconds { get; set; } = 30;
    public int MinPoolSize { get; set; } = 10;
    public int MaxPoolSize { get; set; } = 200;
}
