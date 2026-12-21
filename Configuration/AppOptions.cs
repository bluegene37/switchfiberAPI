namespace SwitchReadApi.Configuration;

public sealed class SecurityOptions
{
    public const string SectionName = "Security";

    public string ConfigEncryptionKey { get; set; } = string.Empty;
    public int SettingsSessionMinutes { get; set; } = 20;
}

public sealed class PasswordAuthOptions
{
    public const string SectionName = "PasswordAuth";

    public string ResetBaseUrl { get; set; } = string.Empty;
    public int ForgotPasswordTtlMinutes { get; set; } = 30;
    public int AdminResetTtlMinutes { get; set; } = 60;
    public int NewAccountSetupTtlHours { get; set; } = 24;
    public int ResetCooldownSeconds { get; set; } = 60;
    public bool SendPasswordChangedConfirmationEmail { get; set; } = true;
}

public sealed class GpsAuthOptions
{
    public const string SectionName = "GpsAuth";

    public bool Enabled { get; set; } = true;
    public bool RequireBearerForMobile { get; set; } = true;
    public string JwksUrl { get; set; } = string.Empty;
    public string PublicKeyPemPath { get; set; } = string.Empty;
    public string PublicKeyPem { get; set; } = string.Empty;
    public string[] AllowedAudiences { get; set; } = ["switch-api", "powersync"];
    public string Hs256SigningKey { get; set; } = string.Empty;
    public int JwksCacheSeconds { get; set; } = 300;
    public int ClockSkewSeconds { get; set; } = 0;
}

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

public sealed class AuditOptions
{
    public const string SectionName = "Audit";

    public bool Enabled { get; set; } = true;
    public int PollIntervalSeconds { get; set; } = 15;
    public int BatchSize { get; set; } = 200;
    public int MaxBatchesPerTablePerTick { get; set; } = 5;
    public int BatchYieldMs { get; set; } = 200;
    public int UserCacheMinutes { get; set; } = 5;
    public int CacheTtlSeconds { get; set; } = 10;
}

public sealed class ImagesOptions
{
    public const string SectionName = "Images";

    public string ServiceOrderRootFolder { get; set; } = string.Empty;
    public string JobOrderRootFolder { get; set; } = string.Empty;
    public long MaxFileSizeBytes { get; set; } = 15L * 1024L * 1024L;

    public string ResolveJobOrderRootFolder()
    {
        if (!string.IsNullOrWhiteSpace(JobOrderRootFolder))
        {
            return JobOrderRootFolder.Trim();
        }

        if (!string.IsNullOrWhiteSpace(ServiceOrderRootFolder))
        {
            var trimmed = ServiceOrderRootFolder.Trim().TrimEnd('\\', '/');
            var parent = Directory.GetParent(trimmed);
            if (parent is not null)
            {
                return Path.Combine(parent.FullName, "JobOrder");
            }
        }

        return string.Empty;
    }
}

public sealed class EmailOptions
{
    public const string SectionName = "Email";

    public bool Enabled { get; set; }
    public string Provider { get; set; } = "Smtp";
    public string FromEmail { get; set; } = "contactus@switchfiber.ph";
    public string FromName { get; set; } = "SwitchFiber Support";
    public string? ReplyToEmail { get; set; }
    public string? RedirectAllTo { get; set; }
    public string? AllowedRecipients { get; set; }
    public bool AllowManualRecipientOverride { get; set; }
    public string? SubjectPrefix { get; set; }
    public bool RequireActiveActor { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 30;
    public SmtpEmailOptions Smtp { get; set; } = new();
    public AzureEmailOptions Azure { get; set; } = new();
}

public sealed class SmtpEmailOptions
{
    public string Host { get; set; } = "smtp.gmail.com";
    public int Port { get; set; } = 587;
    public bool UseSsl { get; set; } = true;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

public sealed class AzureEmailOptions
{
    public string ConnectionString { get; set; } = string.Empty;
    public string? SenderAddress { get; set; }
    public bool WaitForCompletion { get; set; } = true;
}

public sealed class ResendOptions
{
    public const string SectionName = "Resend";

    public bool Enabled { get; set; }
    public string ApiKey { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://api.resend.com";
    public string FromEmail { get; set; } = "noreply@switchfiber.ph";
    public string FromName { get; set; } = "SwitchFiber Support";
    public int TimeoutSeconds { get; set; } = 10;
}

public sealed class SmsOptions
{
    public const string SectionName = "Sms";

    public bool Enabled { get; set; }
    public string Provider { get; set; } = "DryRun";
    public bool DryRun { get; set; } = true;
    public string SenderName { get; set; } = "SwitchFiber";
    public string? RedirectAllTo { get; set; }
    public string? MessagePrefix { get; set; }
    public string InternalApiKey { get; set; } = string.Empty;
    public bool RequireActiveActor { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 20;
    public int MaxMessageLength { get; set; } = 640;
    public int DuplicateCooldownSeconds { get; set; } = 300;
    public int PerRecipientHourlyLimit { get; set; } = 5;
    public int DailyGlobalLimit { get; set; } = 500;
    public int BalanceCacheSeconds { get; set; } = 120;
    public string M360WebhookSecret { get; set; } = string.Empty;
    public ItexmoSmsOptions Itexmo { get; set; } = new();
    public SemaphoreSmsOptions Semaphore { get; set; } = new();
    public M360SmsOptions M360 { get; set; } = new();
}

public sealed class ItexmoSmsOptions
{
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string ApiCode { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://api.itexmo.com/api";
    public string SenderId { get; set; } = string.Empty;
}

public sealed class SemaphoreSmsOptions
{
    public string ApiKey { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://api.semaphore.co/api/v4";
    public string SenderName { get; set; } = string.Empty;
    public bool UsePriorityEndpoint { get; set; }
}

public sealed class M360SmsOptions
{
    public string AppKey { get; set; } = string.Empty;
    public string AppSecret { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://api.m360.com.ph/v3/api";
    public string ShortcodeMask { get; set; } = string.Empty;
    public bool IsIntl { get; set; }
}
