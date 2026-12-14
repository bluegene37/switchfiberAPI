using System.Text.Json.Serialization;

namespace SwitchReadApi.Models;

public sealed class JobOrderDto
{
    public int Id { get; set; }
    public string? Timestamp { get; set; }
    public string? EmailAddress { get; set; }
    public string? ReferredBy { get; set; }
    public string? FirstName { get; set; }
    public string? MiddleInitial { get; set; }
    public string? LastName { get; set; }
    public string? ContactNumber { get; set; }
    public string? ApplicantEmailAddress { get; set; }
    public string? Address { get; set; }
    public string? Location { get; set; }
    public string? Barangay { get; set; }
    public string? City { get; set; }
    public string? Region { get; set; }
    public string? PlanId { get; set; }
    public string? Remarks { get; set; }
    public string? InstallationFee { get; set; }
    public string? ContractTemplate { get; set; }
    public string? BillingDay { get; set; }
    public string? PreferredDay { get; set; }
    public string? JoRemarks { get; set; }
    public string? Status { get; set; }
    public string? VerifiedBy { get; set; }

    [JsonPropertyName("modemRouterSN")]
    public string? ModemRouterSN { get; set; }

    public string? Provider { get; set; }
    public string? LcpId { get; set; }
    public string? NapId { get; set; }
    public string? PortId { get; set; }
    public string? VlanId { get; set; }
    public string? Username { get; set; }
    public string? VisitBy { get; set; }
    public string? VisitWith { get; set; }
    public string? VisitWithOther { get; set; }
    public string? OnsiteStatus { get; set; }
    public string? OnsiteRemarks { get; set; }
    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedDate { get; set; }
    public string? ContractLink { get; set; }
    public string? ConnectionType { get; set; }
    public string? AssignedEmail { get; set; }
    public string? SetupImage { get; set; }
    public string? SpeedtestImage { get; set; }

    [JsonPropertyName("startTimeStamp")]
    public DateTime? StartTimeStamp { get; set; }

    [JsonPropertyName("endTimeStamp")]
    public DateTime? EndTimeStamp { get; set; }

    public string? Duration { get; set; }
    public string? ExternalId { get; set; }

    [JsonPropertyName("lcpnapId")]
    public string? LcpnapId { get; set; }

    public string? BillingStatus { get; set; }
    public string? RouterModel { get; set; }
    public DateTime? DateInstalled { get; set; }
    public DateTime? InstallationDate { get; set; }
    public string? ClientSignature { get; set; }
    public string? Ip { get; set; }
    public string? SignedContractImage { get; set; }
    public string? BoxReadingImage { get; set; }
    public string? RouterReadingImage { get; set; }
    public string? UsernameStatus { get; set; }

    [JsonPropertyName("lcpnapportId")]
    public string? LcpnapportId { get; set; }

    public string? ItemName1 { get; set; }
    public string? ItemQuantity1 { get; set; }
    public string? ItemName2 { get; set; }
    public string? ItemQuantity2 { get; set; }
    public string? ItemName3 { get; set; }
    public string? ItemQuantity3 { get; set; }
    public string? ItemName4 { get; set; }
    public string? ItemQuantity4 { get; set; }
    public string? ItemName5 { get; set; }
    public string? ItemQuantity5 { get; set; }
    public string? ItemName6 { get; set; }
    public string? ItemQuantity6 { get; set; }
    public string? ItemName7 { get; set; }
    public string? ItemQuantity7 { get; set; }
    public string? ItemName8 { get; set; }
    public string? ItemQuantity8 { get; set; }
    public string? ItemName9 { get; set; }
    public string? ItemQuantity9 { get; set; }
    public string? ItemName10 { get; set; }
    public string? ItemQuantity10 { get; set; }
    public string? UsageType { get; set; }
    public string? Renter { get; set; }
    public string? InstallationLandmark { get; set; }
    public string? StatusRemarks { get; set; }
    public string? PortLabelImage { get; set; }
    public string? SecondContactNumber { get; set; }
    public string? AccountNo { get; set; }
    public string? AddressCoordinates { get; set; }
    public string? ReferrersAccountNumber { get; set; }
    public string? ApplicationId { get; set; }
    public string? HouseFront { get; set; }

    [JsonPropertyName("choose_Plan")]
    public string? ChoosePlan { get; set; }

    [JsonPropertyName("lcpnapport")]
    public string? Lcpnapport { get; set; }

    [JsonPropertyName("lcnap")]
    public string? Lcnap { get; set; }

    public string? Lcp { get; set; }
    public string? Nap { get; set; }
    public string? Port { get; set; }

    [JsonPropertyName("preferred_Day")]
    public string? PreferredDayLegacy { get; set; }

    [JsonPropertyName("verified_By")]
    public string? VerifiedByLegacy { get; set; }

    public string? ApplicationIdValue { get; set; }
    public string? Vlan { get; set; }
    public int? CreatedBy { get; set; }
    public DateTime? CreatedDate { get; set; }
    public int? AssignedTeamId { get; set; }
}

public sealed record JobOrdersSummaryDto(
    int TotalJobOrders,
    IReadOnlyList<CountBucketDto> ByStatus,
    IReadOnlyList<CountBucketDto> ByOnsiteStatus,
    IReadOnlyList<CountBucketDto> ByPlan,
    IReadOnlyList<CountBucketDto> ByCity,
    IReadOnlyList<CountBucketDto> ByBarangay);
