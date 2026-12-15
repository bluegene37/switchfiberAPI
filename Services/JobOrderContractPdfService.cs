using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using SwitchReadApi.Configuration;

namespace SwitchReadApi.Services;

public sealed record JobOrderContractData(
    int JobOrderId,
    string? AccountNo,
    string? ApplicationId,
    string? FirstName,
    string? MiddleName,
    string? LastName,
    string? ContactNumber,
    string? SecondContactNumber,
    string? EmailAddress,
    string? Address,
    string? Barangay,
    string? City,
    string? Province,
    string? PlanName,
    decimal? PlanAmount,
    string? ChoosePlan,
    DateTime? DateInstalled,
    DateTime? InstallationDate,
    DateTime? EndTimeStamp,
    byte[]? ClientSignatureBytes);

public sealed record ContractClauseItem(
    string? PrefixBold,
    string Text,
    bool IsBullet = false);

public sealed record ContractTermsTemplate(
    string IntroText,
    IReadOnlyList<ContractClauseItem> NumberedClauses,
    IReadOnlyList<ContractClauseItem> BulletSections,
    string AssistanceHeading,
    string AssistanceBody,
    string ConformeLine);

public sealed partial class JobOrderContractPdfService
{
    private const string BrandRed = "#D32F2F";
    private const string InkDark = "#1F2937";
    private const string InkMuted = "#4B5563";
    private const string BorderGray = "#374151";
    private const string LightRule = "#D1D5DB";

    private static readonly JsonSerializerOptions TemplateJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly IReadOnlyList<(string Key, string Label, string Note, string Speed)> PlanRows =
    [
        ("switchlite", "SwitchLite Plan 699", "*(Applicable for New Client)", "Up to 50 MBPS"),
        ("switchconnect", "SwitchConnect Plan 799", string.Empty, "Up to 90 MBPS"),
        ("switchnet", "SwitchNet Plan 999", string.Empty, "Up to 120 MBPS"),
        ("switchspeed", "SwitchSpeed Plan 1299", string.Empty, "Up to 150 MBPS"),
        ("switchultra", "SwitchUltra Plan 1499", string.Empty, "Up to 220 MBPS")
    ];

    private readonly IWebHostEnvironment _env;
    private readonly ImagesOptions _imagesOptions;
    private readonly ILogger<JobOrderContractPdfService> _logger;
    private readonly Lazy<byte[]?> _logoBytes;
    private readonly Lazy<ContractTermsTemplate> _termsTemplate;

    public JobOrderContractPdfService(
        IWebHostEnvironment env,
        IOptions<ImagesOptions> imagesOptions,
        ILogger<JobOrderContractPdfService> logger)
    {
        _env = env;
        _imagesOptions = imagesOptions.Value;
        _logger = logger;
        _logoBytes = new Lazy<byte[]?>(LoadBrandLogoBytes);
        _termsTemplate = new Lazy<ContractTermsTemplate>(LoadTermsTemplate);
    }

    public byte[] GeneratePdf(JobOrderContractData data)
    {
        ArgumentNullException.ThrowIfNull(data);

        var terms = _termsTemplate.Value;
        var logoBytes = _logoBytes.Value;
        var selectedPlanKey = ResolveSelectedPlanKey(data.PlanName, data.PlanAmount, data.ChoosePlan);
        var formattedContacts = FormatContactNumbers(data.ContactNumber, data.SecondContactNumber);
        var conformeDate = FormatConformeDate(data.DateInstalled, data.InstallationDate, data.EndTimeStamp);
        var fullName = BuildPrintedFullName(data.FirstName, data.MiddleName, data.LastName);

        var document = Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.Letter);
                page.MarginHorizontal(26);
                page.MarginVertical(18);
                page.DefaultTextStyle(x => x.FontFamily(Fonts.Arial).FontSize(7.1f).FontColor(InkDark).LineHeight(1.18f));

                page.Content().Column(col =>
                {
                    col.Spacing(2.5f);

                    RenderHeader(col, logoBytes);
                    RenderPersonalInformation(col, data, formattedContacts);
                    RenderCompleteAddress(col, data);
                    RenderPlansTable(col, selectedPlanKey);
                    RenderTermsAndConditions(col, terms);
                    RenderConformeBlock(col, terms, data.ClientSignatureBytes, fullName, conformeDate);
                });
            });
        });

        return document.GeneratePdf();
    }

    public byte[]? TryLoadSignatureBytes(string? rawSignatureValue, int jobOrderId)
    {
        var rootFolder = _imagesOptions.ResolveJobOrderRootFolder();
        return LoadSignatureBytes(rawSignatureValue, jobOrderId, rootFolder, _logger);
    }

    public static string BuildPdfFilename(JobOrderContractData data)
    {
        var rawRef = !string.IsNullOrWhiteSpace(data.AccountNo)
            ? data.AccountNo.Trim()
            : (!string.IsNullOrWhiteSpace(data.ApplicationId) ? data.ApplicationId.Trim() : $"JO-{data.JobOrderId}");

        var safeRef = Regex.Replace(rawRef, @"[^A-Za-z0-9_\-]", "_").Trim('_');
        if (string.IsNullOrWhiteSpace(safeRef))
        {
            safeRef = $"JO-{data.JobOrderId}";
        }

        return $"SwitchFiber-Subscription-Agreement-{safeRef}.pdf";
    }

    public static string BuildPrintedFullName(string? firstName, string? middleName, string? lastName)
    {
        var parts = new[] { firstName, middleName, lastName }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim());

        return string.Join(" ", parts);
    }

    public static string FormatContactNumbers(string? primary, string? secondary)
    {
        var p = string.IsNullOrWhiteSpace(primary) ? string.Empty : primary.Trim();
        var s = string.IsNullOrWhiteSpace(secondary) ? string.Empty : secondary.Trim();

        if (string.IsNullOrEmpty(p))
        {
            return s;
        }

        if (string.IsNullOrEmpty(s))
        {
            return p;
        }

        var normP = NormalizePhilippineDigits(p);
        var normS = NormalizePhilippineDigits(s);
        if (!string.IsNullOrEmpty(normP) && string.Equals(normP, normS, StringComparison.Ordinal))
        {
            return p;
        }

        return string.Equals(p, s, StringComparison.OrdinalIgnoreCase) ? p : $"{p} / {s}";
    }

    public static string ResolveSelectedPlanKey(string? planName, decimal? planAmount, string? choosePlan)
    {
        var candidates = new[] { planName, choosePlan }
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!.Trim());

        foreach (var raw in candidates)
        {
            var compact = Regex.Replace(raw.ToLowerInvariant(), @"[^a-z0-9]", string.Empty);
            if (compact.Contains("switchlite") || compact.Contains("699")) return "switchlite";
            if (compact.Contains("switchconnect") || compact.Contains("799")) return "switchconnect";
            if (compact.Contains("switchnet") || compact.Contains("999")) return "switchnet";
            if (compact.Contains("switchspeed") || compact.Contains("1299")) return "switchspeed";
            if (compact.Contains("switchultra") || compact.Contains("1499")) return "switchultra";
        }

        if (planAmount.HasValue)
        {
            var rounded = decimal.Round(planAmount.Value, 0);
            return rounded switch
            {
                699m => "switchlite",
                799m => "switchconnect",
                999m => "switchnet",
                1299m => "switchspeed",
                1499m => "switchultra",
                _ => string.Empty
            };
        }

        return string.Empty;
    }

    public static string FormatConformeDate(DateTime? dateInstalled, DateTime? installationDate, DateTime? endTimeStamp)
    {
        var effective = dateInstalled ?? installationDate ?? endTimeStamp;
        if (!effective.HasValue || effective.Value.Year < 2000)
        {
            effective = GetManilaNow();
        }

        return effective.Value.ToString("MMMM dd, yyyy", CultureInfo.InvariantCulture);
    }

    public static byte[]? LoadSignatureBytes(
        string? rawSignatureValue,
        int jobOrderId,
        string jobOrderRootFolder,
        ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(rawSignatureValue))
        {
            return null;
        }

        var trimmed = rawSignatureValue.Trim();
        if (trimmed == "-" || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (trimmed.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            var commaIdx = trimmed.IndexOf(',');
            if (commaIdx > 0 && commaIdx + 1 < trimmed.Length)
            {
                try
                {
                    return Convert.FromBase64String(trimmed[(commaIdx + 1)..]);
                }
                catch (FormatException ex)
                {
                    logger?.LogDebug(ex, "Invalid base64 signature data URI on JobOrder {JobOrderId}.", jobOrderId);
                    return null;
                }
            }

            return null;
        }

        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var candidatePaths = new List<string>();
        var allowedRoots = new List<string>();

        if (!string.IsNullOrWhiteSpace(jobOrderRootFolder))
        {
            var normalizedRoot = Path.GetFullPath(jobOrderRootFolder.Trim());
            allowedRoots.Add(normalizedRoot);

            if (!Path.IsPathRooted(trimmed))
            {
                var cleanedRel = trimmed.TrimStart('\\', '/');
                candidatePaths.Add(Path.GetFullPath(Path.Combine(normalizedRoot, cleanedRel)));
                if (jobOrderId > 0)
                {
                    candidatePaths.Add(Path.GetFullPath(Path.Combine(normalizedRoot, jobOrderId.ToString(CultureInfo.InvariantCulture), Path.GetFileName(cleanedRel))));
                }
            }
        }

        foreach (var knownRoot in new[] { @"D:\Switch\Images\JobOrder", @"D:\SwitchStaging\Images\JobOrder" })
        {
            if (Directory.Exists(knownRoot))
            {
                var fullKnown = Path.GetFullPath(knownRoot);
                if (!allowedRoots.Contains(fullKnown, StringComparer.OrdinalIgnoreCase))
                {
                    allowedRoots.Add(fullKnown);
                }
            }
        }

        if (Path.IsPathRooted(trimmed))
        {
            candidatePaths.Insert(0, Path.GetFullPath(trimmed));
        }

        foreach (var candidate in candidatePaths)
        {
            if (!IsPathInsideAnyRoot(candidate, allowedRoots))
            {
                continue;
            }

            try
            {
                if (File.Exists(candidate))
                {
                    return File.ReadAllBytes(candidate);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger?.LogWarning(ex, "Unable to read ClientSignature file '{Path}' for JobOrder {JobOrderId}.", candidate, jobOrderId);
            }
        }

        if (jobOrderId > 0)
        {
            foreach (var root in allowedRoots)
            {
                var joDir = Path.GetFullPath(Path.Combine(root, jobOrderId.ToString(CultureInfo.InvariantCulture)));
                if (!IsPathInsideAnyRoot(joDir, allowedRoots) || !Directory.Exists(joDir))
                {
                    continue;
                }

                try
                {
                    var match = Directory.GetFiles(joDir, $"{jobOrderId}-ClientSignature.*")
                        .FirstOrDefault(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                    {
                        return File.ReadAllBytes(match);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger?.LogWarning(ex, "Failed probing ClientSignature folder for JobOrder {JobOrderId}.", jobOrderId);
                }
            }
        }

        return null;
    }

    private static void RenderHeader(ColumnDescriptor col, byte[]? logoBytes)
    {
        col.Item().Row(row =>
        {
            row.RelativeItem(3).Column(left =>
            {
                left.Item().Row(brandRow =>
                {
                    if (logoBytes is { Length: > 0 })
                    {
                        brandRow.ConstantItem(28).AlignMiddle().Height(24).Image(logoBytes).FitArea();
                    }

                    brandRow.RelativeItem().PaddingLeft(logoBytes is { Length: > 0 } ? 6 : 0).AlignMiddle().Column(brandText =>
                    {
                        brandText.Item().Text("Switch").FontSize(13).Bold().FontColor(BrandRed).LineHeight(0.95f);
                        brandText.Item().PaddingLeft(12).Text("Fiber").FontSize(9.5f).Bold().FontColor(InkMuted).LineHeight(0.95f);
                    });
                });

                left.Item().PaddingTop(2).Text("48 Langka St. Sta. Ursula Subdivision, Brgy. Batingan, Binangonan, Rizal")
                    .FontSize(7.2f).Bold().FontColor(InkDark);
            });

            row.RelativeItem(2).AlignRight().AlignBottom().Column(right =>
            {
                right.Item().AlignRight().Text("Switch Internet Services Co.").FontSize(8.2f).SemiBold().FontColor(InkDark);
                right.Item().AlignRight().Text("All rights reserved. Copyright © 2023-Present").FontSize(7.2f).FontColor(InkMuted);
            });
        });
    }

    private static void RenderPersonalInformation(ColumnDescriptor col, JobOrderContractData data, string formattedContacts)
    {
        col.Item().PaddingTop(2).Text(text =>
        {
            text.Span("PERSONAL INFORMATION: ").FontSize(7.4f).Bold();
            text.Span("(This will serve as your billing name)").FontSize(7.1f).Italic().FontColor(InkMuted);
        });

        col.Item().Row(row =>
        {
            row.Spacing(10);
            RenderLabeledLineField(row.RelativeItem(2.2f), "*First Name", data.FirstName);
            RenderLabeledLineField(row.RelativeItem(1.7f), "*Middle Name", data.MiddleName);
            RenderLabeledLineField(row.RelativeItem(2.0f), "*Surname", data.LastName);
            RenderLabeledLineField(row.RelativeItem(0.75f), "Age", string.Empty);
            RenderLabeledLineField(row.RelativeItem(1.35f), "Birthdate", string.Empty);
        });

        col.Item().PaddingTop(1).Row(row =>
        {
            row.Spacing(12);
            RenderLabeledLineField(row.RelativeItem(2.6f), "*Contact Number", formattedContacts);
            RenderLabeledLineField(row.RelativeItem(1.4f), "Civil Status", string.Empty);
            RenderLabeledLineField(row.RelativeItem(3.2f), "*Email Address", data.EmailAddress);
        });
    }

    private static void RenderCompleteAddress(ColumnDescriptor col, JobOrderContractData data)
    {
        col.Item().PaddingTop(2).Text(text =>
        {
            text.Span("COMPLETE ADDRESS: ").FontSize(7.4f).Bold();
            text.Span("(This will serve as your billing address)").FontSize(7.1f).Italic().FontColor(InkMuted);
        });

        col.Item().Row(row =>
        {
            row.Spacing(8);
            RenderLabeledLineField(row.RelativeItem(2.8f), "No./Block/Lot/Street", data.Address);
            RenderLabeledLineField(row.RelativeItem(1.5f), "Subdivision/Village", string.Empty);
            RenderLabeledLineField(row.RelativeItem(1.45f), "Barangay", data.Barangay);
            RenderLabeledLineField(row.RelativeItem(1.45f), "City", data.City);
            RenderLabeledLineField(row.RelativeItem(1.0f), "Province", data.Province);
        });
    }

    private static void RenderLabeledLineField(IContainer container, string label, string? value)
    {
        var displayVal = string.IsNullOrWhiteSpace(value) ? " " : value.Trim();
        container.Column(cell =>
        {
            cell.Item().Text(label).FontSize(6.6f).Bold().FontColor(InkDark);
            cell.Item().BorderBottom(0.6f).BorderColor(BorderGray).PaddingBottom(1).PaddingTop(0.5f)
                .Text(displayVal).FontSize(7.2f).SemiBold().FontColor(InkDark);
        });
    }

    private static void RenderPlansTable(ColumnDescriptor col, string selectedPlanKey)
    {
        col.Item().PaddingTop(3).Row(wrapper =>
        {
            wrapper.ConstantItem(65);
            wrapper.RelativeItem().Table(table =>
            {
                table.ColumnsDefinition(cols =>
                {
                    cols.ConstantColumn(18);
                    cols.RelativeColumn(2.3f);
                    cols.RelativeColumn(1.2f);
                });

                table.Cell().Text(string.Empty);
                table.Cell().PaddingLeft(4).Text("INTERNET PLANS").FontSize(7.3f).Bold();
                table.Cell().Text("SPEED").FontSize(7.3f).Bold();

                foreach (var (key, label, note, speed) in PlanRows)
                {
                    var isSelected = string.Equals(key, selectedPlanKey, StringComparison.OrdinalIgnoreCase);

                    table.Cell().Border(0.6f).BorderColor(BorderGray).AlignCenter().AlignMiddle().Height(11)
                        .Text(isSelected ? "X" : string.Empty).FontSize(7.5f).Bold();

                    table.Cell().PaddingLeft(5).AlignMiddle().Text(text =>
                    {
                        text.Span(label).FontSize(7.1f);
                        if (!string.IsNullOrEmpty(note))
                        {
                            text.Span($"  {note}").FontSize(6.9f).Italic();
                        }
                    });

                    table.Cell().AlignMiddle().Text(speed).FontSize(7.1f);
                }
            });
            wrapper.ConstantItem(55);
        });
    }

    private static void RenderTermsAndConditions(ColumnDescriptor col, ContractTermsTemplate terms)
    {
        col.Item().PaddingTop(3).Text(text =>
        {
            text.Span("SUBSCRIPTION TERMS AND CONDITIONS ").FontSize(7.3f).Bold();
            text.Span(terms.IntroText).FontSize(6.9f);
        });

        foreach (var clause in terms.NumberedClauses)
        {
            col.Item().Text(text =>
            {
                text.DefaultTextStyle(s => s.FontSize(6.65f).LineHeight(1.13f));
                if (!string.IsNullOrWhiteSpace(clause.PrefixBold))
                {
                    text.Span(clause.PrefixBold).Bold();
                }

                text.Span(clause.Text);
            });
        }

        foreach (var bullet in terms.BulletSections)
        {
            col.Item().Text(text =>
            {
                text.DefaultTextStyle(s => s.FontSize(6.65f).LineHeight(1.13f));
                if (bullet.IsBullet)
                {
                    text.Span("• ").Bold();
                }

                if (!string.IsNullOrWhiteSpace(bullet.PrefixBold))
                {
                    text.Span(bullet.PrefixBold).Bold();
                }

                text.Span(bullet.Text);
            });
        }

        col.Item().PaddingTop(1).Column(assist =>
        {
            assist.Item().Text(terms.AssistanceHeading).FontSize(6.9f).Bold();
            assist.Item().Text(terms.AssistanceBody).FontSize(6.65f).LineHeight(1.13f);
        });
    }

    private static void RenderConformeBlock(
        ColumnDescriptor col,
        ContractTermsTemplate terms,
        byte[]? signatureBytes,
        string printedFullName,
        string conformeDate)
    {
        col.Item().PaddingTop(3).AlignCenter().Text(terms.ConformeLine).FontSize(6.9f).Italic().Underline();
        col.Item().AlignCenter().Text("CONFORME").FontSize(7.4f).Bold();

        col.Item().PaddingTop(3).Row(row =>
        {
            row.Spacing(36);

            row.RelativeItem(1.3f).Column(sigCol =>
            {
                if (signatureBytes is { Length: > 0 })
                {
                    sigCol.Item().AlignCenter().Height(26).Image(signatureBytes).FitArea();
                }
                else
                {
                    sigCol.Item().Height(26);
                }

                sigCol.Item().AlignCenter().PaddingBottom(1)
                    .Text(string.IsNullOrWhiteSpace(printedFullName) ? " " : printedFullName.ToUpperInvariant())
                    .FontSize(7.5f).Bold();

                sigCol.Item().BorderTop(0.7f).BorderColor(InkDark).PaddingTop(2).AlignCenter()
                    .Text("SUBSCRIBER'S SIGNATURE OVER PRINTED NAME").FontSize(6.7f).Bold();
            });

            row.RelativeItem(0.9f).Column(dateCol =>
            {
                dateCol.Item().Height(26);
                dateCol.Item().AlignCenter().PaddingBottom(1)
                    .Text(conformeDate).FontSize(7.5f).SemiBold();

                dateCol.Item().BorderTop(0.7f).BorderColor(InkDark).PaddingTop(2).AlignCenter()
                    .Text("DATE").FontSize(6.7f).Bold();
            });
        });
    }

    private byte[]? LoadBrandLogoBytes()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Assets", "switchfiber-logo.png"),
            Path.Combine(_env.ContentRootPath, "Assets", "switchfiber-logo.png")
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                return File.ReadAllBytes(path);
            }
        }

        _logger.LogWarning("SwitchFiber logo asset not found in Assets/switchfiber-logo.png.");
        return null;
    }

    private ContractTermsTemplate LoadTermsTemplate()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Assets", "contract-terms.json"),
            Path.Combine(_env.ContentRootPath, "Assets", "contract-terms.json")
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var parsed = JsonSerializer.Deserialize<ContractTermsTemplate>(json, TemplateJsonOptions);
                if (parsed is not null)
                {
                    return parsed;
                }
            }
        }

        throw new InvalidOperationException("Contract terms template file 'Assets/contract-terms.json' is missing or invalid.");
    }

    private static string NormalizePhilippineDigits(string value)
    {
        var digits = Regex.Replace(value, @"\D", string.Empty);
        if (digits.StartsWith("639", StringComparison.Ordinal) && digits.Length == 12)
        {
            return "0" + digits[2..];
        }

        if (digits.StartsWith('9') && digits.Length == 10)
        {
            return "0" + digits;
        }

        return digits;
    }

    private static bool IsPathInsideAnyRoot(string candidatePath, IReadOnlyList<string> allowedRoots)
    {
        var fullCandidate = Path.GetFullPath(candidatePath);
        foreach (var root in allowedRoots)
        {
            var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (fullCandidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static DateTime GetManilaNow()
    {
        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById("Singapore Standard Time");
            return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz);
        }
        catch (TimeZoneNotFoundException)
        {
            return DateTime.UtcNow.AddHours(8);
        }
    }
}
