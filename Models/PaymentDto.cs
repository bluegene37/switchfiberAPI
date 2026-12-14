using System.Text.Json.Serialization;

namespace SwitchReadApi.Models;

public sealed class PaymentDto
{
    public int Id { get; set; }

    [JsonPropertyName("transactionID")]
    public string? TransactionID { get; set; }

    public string? AccountNo { get; set; }
    public string? FullName { get; set; }
    public string? ContactNo { get; set; }
    public decimal? ReceivedPayment { get; set; }
    public DateTime? DateProcessed { get; set; }
    public string? ProcessedBy { get; set; }
    public string? PaymentMethod { get; set; }
    public string? ReferenceNo { get; set; }

    [JsonPropertyName("orNo")]
    public string? OrNo { get; set; }

    public string? Remarks { get; set; }
    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedDate { get; set; }
    public string? UserEmail { get; set; }
    public string? Status { get; set; }
    public string? Provider { get; set; }
    public string? TransactionType { get; set; }
    public string? Location { get; set; }
    public DateTime? PaymentDate { get; set; }
    public string? Barangay { get; set; }
    public string? City { get; set; }
    public string? Image { get; set; }
    public string? Plan { get; set; }
    public decimal? AccountBalance { get; set; }
}

public sealed record PaymentsSummaryDto(
    int TotalPayments,
    decimal TotalReceivedPayment,
    IReadOnlyList<CountBucketDto> ByStatus,
    IReadOnlyList<CountBucketDto> ByPaymentMethod,
    IReadOnlyList<MonthlyAmountBucketDto> ByMonth);
