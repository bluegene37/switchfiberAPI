using System.Text.Json.Serialization;

namespace SwitchReadApi.Models;

public sealed class DiscountDto
{
    public int Id { get; set; }
    public string? FullName { get; set; }
    public string? ContactNumber { get; set; }
    public string? EmailAddress { get; set; }
    public string? Address { get; set; }
    public string? Location { get; set; }
    public string? Plan { get; set; }
    public string? Provider { get; set; }
    public string? DiscountId { get; set; }
    public string? DiscountAmount { get; set; }
    public string? DiscountStatus { get; set; }
    public DateTime? UsedDate { get; set; }
    public string? ProcessedBy { get; set; }
    public DateTime? ProcessDate { get; set; }
    public string? ApprovedBy { get; set; }
    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedDate { get; set; }
    public string? UserEmail { get; set; }
    public string? InvoiceUsed { get; set; }
    public string? Remarks { get; set; }
    public string? Remaining { get; set; }
    public string? Barangay { get; set; }
    public string? City { get; set; }
    public DateTime? CreatedDate { get; set; }
    public string? CreatedBy { get; set; }

    [JsonPropertyName("discounttype_id")]
    public int? DiscountTypeId { get; set; }

    public string? AccountNo { get; set; }
}
