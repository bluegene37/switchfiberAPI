using System.Text.Json.Serialization;

namespace SwitchReadApi.Models;

public sealed class InvoiceDto
{
    public int Id { get; set; }
    public string? AccountNo { get; set; }
    public string? InvoiceNo { get; set; }
    public DateTime? InvoiceDate { get; set; }
    public string? FullName { get; set; }
    public string? ContactNumber { get; set; }
    public string? EmailAddress { get; set; }
    public string? Address { get; set; }
    public string? Location { get; set; }
    public string? Plan { get; set; }
    public int? InvoiceBalance { get; set; }

    [JsonPropertyName("othersandBasicCharges")]
    public decimal? OthersandBasicCharges { get; set; }

    public decimal? TotalAmount { get; set; }
    public decimal? ReceivedPayment { get; set; }
    public DateTime? DateProcessed { get; set; }
    public string? ProcessedBy { get; set; }
    public DateTime? DueDate { get; set; }
    public string? InvoiceStatus { get; set; }
    public string? EmailStatus { get; set; }

    [JsonPropertyName("smsStatus")]
    public string? SmsStatus { get; set; }

    public string? PaymentMethod { get; set; }
    public string? ReferenceNo { get; set; }

    [JsonPropertyName("orNo")]
    public string? OrNo { get; set; }

    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedDate { get; set; }
    public string? UserEmail { get; set; }

    [JsonPropertyName("transactionID")]
    public string? TransactionID { get; set; }

    public int? Barangay { get; set; }
    public string? City { get; set; }
}

public sealed record MonthlyAmountBucketDto(
    string Month,
    int Count,
    decimal TotalAmount,
    decimal ReceivedPayment);

public sealed record InvoicesSummaryDto(
    int TotalInvoices,
    decimal TotalAmount,
    decimal TotalReceivedPayment,
    decimal TotalInvoiceBalance,
    IReadOnlyList<CountBucketDto> ByStatus,
    IReadOnlyList<CountBucketDto> ByPaymentMethod,
    IReadOnlyList<MonthlyAmountBucketDto> ByMonth);
