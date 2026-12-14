using System.Text.Json.Serialization;

namespace SwitchReadApi.Models;

public sealed class ServiceOrderDto
{
    public int Id { get; set; }
    public DateTime? CreatedDate { get; set; }
    public string? AccountNumber { get; set; }
    public DateTime? DateInstalled { get; set; }
    public string? FullName { get; set; }
    public string? ContactNumber { get; set; }
    public string? EmailAddress { get; set; }
    public string? Address { get; set; }
    public string? Plan { get; set; }
    public string? Provider { get; set; }
    public string? Username { get; set; }
    public string? ConnectionType { get; set; }

    [JsonPropertyName("routerModemSN")]
    public string? RouterModemSN { get; set; }

    public string? Lcp { get; set; }
    public string? Nap { get; set; }
    public string? Port { get; set; }
    public string? Vlan { get; set; }
    public string? SupportStatus { get; set; }
    public string? Concern { get; set; }
    public string? ConnectionRemarks { get; set; }
    public string? PriorityLevel { get; set; }
    public string? VisitStatus { get; set; }
    public string? VisitBy { get; set; }
    public string? VisitWith { get; set; }

    [JsonPropertyName("visitWithOthers")]
    public string? VisitWithOthers { get; set; }

    public string? VisitRemarks { get; set; }
    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedDate { get; set; }
    public string? UserEmail { get; set; }

    [JsonPropertyName("requestedBy")]
    public string? RequestedBy { get; set; }

    public string? AssignedEmail { get; set; }

    [JsonPropertyName("startTimestamp")]
    public DateTime? StartTimestamp { get; set; }

    [JsonPropertyName("stopTimestamp")]
    public DateTime? StopTimestamp { get; set; }

    public DateTime? Duration { get; set; }
    public string? RepairCategory { get; set; }

    [JsonPropertyName("newRouterModemSN")]
    public string? NewRouterModemSN { get; set; }

    [JsonPropertyName("newLCP")]
    public string? NewLCP { get; set; }

    [JsonPropertyName("newNAP")]
    public string? NewNAP { get; set; }

    [JsonPropertyName("newPORT")]
    public string? NewPORT { get; set; }

    [JsonPropertyName("newVLAN")]
    public string? NewVLAN { get; set; }

    public string? RouterModel { get; set; }
    public string? ClientSignature { get; set; }

    [JsonPropertyName("newPLAN")]
    public string? NewPLAN { get; set; }

    public string? SupportRemarks { get; set; }
    public string? PulloutRemarks { get; set; }
    public string? PulloutRouterModel { get; set; }

    [JsonPropertyName("pulloutRouterModelSN")]
    public string? PulloutRouterModelSN { get; set; }

    [JsonPropertyName("pulloutCPESN")]
    public string? PulloutCPESN { get; set; }

    public string? ItemName { get; set; }
    public int? ItemQuantity { get; set; }
    public string? ItemName1 { get; set; }
    public int? ItemQuantity1 { get; set; }
    public string? ItemName2 { get; set; }
    public int? ItemQuantity2 { get; set; }
    public string? ItemName3 { get; set; }
    public int? ItemQuantity3 { get; set; }
    public string? ItemName4 { get; set; }
    public int? ItemQuantity4 { get; set; }
    public string? ItemName5 { get; set; }
    public int? ItemQuantity5 { get; set; }
    public string? ItemName6 { get; set; }
    public int? ItemQuantity6 { get; set; }
    public string? ItemName7 { get; set; }
    public int? ItemQuantity7 { get; set; }
    public string? ItemName8 { get; set; }
    public int? ItemQuantity8 { get; set; }
    public string? ItemName9 { get; set; }
    public int? ItemQuantity9 { get; set; }
    public string? ItemName10 { get; set; }
    public int? ItemQuantity10 { get; set; }
    public string? Image1 { get; set; }
    public string? Image2 { get; set; }
    public string? Image3 { get; set; }
    public string? Image4 { get; set; }
    public decimal? ServiceCharge { get; set; }
    public string? Barangay { get; set; }
    public string? City { get; set; }
    public string? AddressCoordinates { get; set; }

    [JsonPropertyName("houseFrontPicture")]
    public string? HouseFrontPicture { get; set; }

    public DateTime? TechModifiedDate { get; set; }
    public string? AssignedBy { get; set; }
    public DateTime? AssignedDate { get; set; }
    public int? AssignedTeamId { get; set; }
}

public sealed record ServiceOrdersSummaryDto(
    int TotalServiceOrders,
    IReadOnlyList<CountBucketDto> BySupportStatus,
    IReadOnlyList<CountBucketDto> ByVisitStatus,
    IReadOnlyList<CountBucketDto> ByConcern,
    IReadOnlyList<CountBucketDto> ByPriorityLevel);
