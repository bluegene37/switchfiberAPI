using System.Text.Json.Serialization;

namespace SwitchReadApi.Models;

public sealed class RadiusUserRecordDto
{
    public string? Id { get; set; }
    public string? Attributes { get; set; }
    public bool? Disabled { get; set; }
    public string? Group { get; set; }
    public string? Name { get; set; }

    [JsonPropertyName("otp_secret")]
    public string? OtpSecret { get; set; }

    public string? Password { get; set; }

    [JsonPropertyName("shared_users")]
    public int? SharedUsers { get; set; }

    public DateTime? DateCreated { get; set; }
    public DateTime? DateModified { get; set; }
    public string? ModifiedBy { get; set; }
}

public sealed class RadiusBillingDetailDto
{
    public int Id { get; set; }
    public string? AccountNo { get; set; }
    public DateTime? DateInstalled { get; set; }
    public string? FullName { get; set; }
    public string? ContactNumber { get; set; }
    public string? EmailAddress { get; set; }
    public string? Address { get; set; }
    public string? Location { get; set; }
    public string? Plan { get; set; }
    public string? Provider { get; set; }
    public decimal? AccountBalance { get; set; }
    public DateTime? BalanceUpdateDate { get; set; }
    public string? Username { get; set; }
    public string? ConnectionType { get; set; }
    public string? RouterModemSn { get; set; }
    public string? Ip { get; set; }
    public string? Lcp { get; set; }
    public string? Nap { get; set; }
    public string? Port { get; set; }
    public string? Vlan { get; set; }
    public string? LcpNap { get; set; }
    public string? Status { get; set; }
    public string? Group { get; set; }
    public long? SplynxId { get; set; }
    public long? MikrotikId { get; set; }
    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedDate { get; set; }
    public string? UserEmail { get; set; }
    public int? BillingDay { get; set; }
    public string? BillingStatus { get; set; }
    public string? DeliveryStatus { get; set; }
    public string? RouterModel { get; set; }
    public string? Barangay { get; set; }
    public string? City { get; set; }
    public string? Region { get; set; }
    public string? LcpNapPort { get; set; }
    public string? UsageType { get; set; }
    public string? Renter { get; set; }
    public string? Attachment1 { get; set; }
    public string? Attachment2 { get; set; }
    public string? Attachment3 { get; set; }
    public string? ReferredBy { get; set; }
    public string? SecondContactNumber { get; set; }
    public string? AddressCoordinates { get; set; }
    public string? ReferrersAccountNumber { get; set; }
    public DateTime? Created { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? LastModified { get; set; }
    public string? LastModifiedBy { get; set; }
}

public sealed class RadiusUserItemDto
{
    public required RadiusUserRecordDto RadiusUser { get; set; }
    public required RadiusBillingDetailDto BillingDetails { get; set; }
}

public sealed record CountBucketDto(string Key, int Count);

public sealed record RadiusUserSummaryDto(
    int TotalUsers,
    int EnabledCount,
    int DisabledCount,
    IReadOnlyList<CountBucketDto> ByGroup,
    IReadOnlyList<CountBucketDto> ByStatus,
    IReadOnlyList<CountBucketDto> ByBillingStatus,
    IReadOnlyList<CountBucketDto> ByPlan);
