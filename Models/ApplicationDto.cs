using System.Text.Json.Serialization;

namespace SwitchReadApi.Models;

public sealed class ApplicationDto
{
    public int Id { get; set; }
    public string? DateTime { get; set; }
    public string? EmailAddress { get; set; }
    public string? Region { get; set; }
    public string? City { get; set; }
    public string? Barangay { get; set; }
    public string? ReferredBy { get; set; }
    public string? FirstName { get; set; }
    public string? MiddleName { get; set; }
    public string? LastName { get; set; }
    public string? MobileNumber { get; set; }
    public string? SecondaryMobileNumber { get; set; }
    public string? InstallationAddress { get; set; }
    public string? Landmark { get; set; }
    public string? DesiredPlan { get; set; }
    public string? ProofOfBilling { get; set; }
    public string? GovernmentValidId { get; set; }
    public string? SecondGovernmentValidId { get; set; }
    public string? HouseFrontPicture { get; set; }
    public string? TermsAndConditionsAgreement { get; set; }
    public string? FirstNearestLandmark { get; set; }
    public string? SecondNearestLandmark { get; set; }
    public string? ApplicablePromo { get; set; }
    public string? DocumentPicture { get; set; }
    public string Barangay1 { get; set; } = string.Empty;
    public string Barangay2 { get; set; } = string.Empty;
    public string PictureOfStatementBillingFromOtherProvider { get; set; } = string.Empty;
    public string? ReferrersAccountNumber { get; set; }
    public string? ApplyingFor { get; set; }
    public string? Status { get; set; }
    public string? VisitBy { get; set; }
    public string? VisitWith { get; set; }
    public string? VisitWithOther { get; set; }
    public string? Remarks { get; set; }
    public string? ModifiedBy { get; set; }
    public string? ModifiedDate { get; set; }
    public string? UserEmail { get; set; }

    [JsonPropertyName("applicationid")]
    public string? Applicationid { get; set; }
}

public sealed record ApplicationsSummaryDto(
    int TotalApplications,
    IReadOnlyList<CountBucketDto> ByStatus,
    IReadOnlyList<CountBucketDto> ByPlan,
    IReadOnlyList<CountBucketDto> ByCity,
    IReadOnlyList<CountBucketDto> ByBarangay);
