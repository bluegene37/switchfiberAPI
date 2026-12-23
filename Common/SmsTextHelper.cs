using System.Text.Json;
using System.Text.RegularExpressions;

namespace SwitchReadApi.Common;

public sealed record SmsTemplateRenderResult(
    string RenderedText,
    IReadOnlyList<string> MissingPlaceholders,
    int ReplacedCount);

public sealed record SmsSegmentAnalysis(
    string Encoding,
    int CharacterCount,
    int SeptetCount,
    int SegmentCount,
    int MaxPerSegment,
    bool HasNonGsm7);

public static partial class SmsTextHelper
{
    public const string DefaultHotline = "09154077565 / 09154077555";

    private const string Gsm7BasicChars =
        "@£$¥èéùìòÇ\nØø\rÅåΔ_ΦΓΛΩΠΨΣΘΞ ÆæßÉ !\"#¤%&'()*+,-./0123456789:;<=>?¡ABCDEFGHIJKLMNOPQRSTUVWXYZÄÖÑÜ§¿abcdefghijklmnopqrstuvwxyzäöñüà";

    private const string Gsm7ExtensionChars = "^{}\\[~]|€";

    private static readonly HashSet<char> Gsm7BasicSet = new(Gsm7BasicChars);
    private static readonly HashSet<char> Gsm7ExtensionSet = new(Gsm7ExtensionChars);

    [GeneratedRegex(@"\D", RegexOptions.CultureInvariant)]
    private static partial Regex NonDigitRegex();

    [GeneratedRegex(@"\{\{\s*([A-Za-z0-9_]+)\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ParameterKeyRegex();

    [GeneratedRegex(@"[ \t]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultiInlineSpaceRegex();

    /// <summary>
    /// Normalizes common Philippine mobile inputs (+639..., 639..., 9..., 09...) into 11-digit 09XXXXXXXXX.
    /// </summary>
    public static bool TryNormalizePhilippineMobile(string? raw, out string normalized09)
    {
        normalized09 = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var digits = NonDigitRegex().Replace(raw.Trim(), string.Empty);
        if (digits.StartsWith("639", StringComparison.Ordinal) && digits.Length == 12)
        {
            normalized09 = "0" + digits[2..];
            return true;
        }

        if (digits.StartsWith("09", StringComparison.Ordinal) && digits.Length == 11)
        {
            normalized09 = digits;
            return true;
        }

        if (digits.StartsWith('9') && digits.Length == 10)
        {
            normalized09 = "0" + digits;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Converts a normalized 09XXXXXXXXX number into 639XXXXXXXXX format (for gateways like m360).
    /// </summary>
    public static string ToInternational63(string normalized09)
    {
        if (string.IsNullOrWhiteSpace(normalized09))
        {
            return string.Empty;
        }

        var trimmed = normalized09.Trim();
        return trimmed.StartsWith("09", StringComparison.Ordinal) && trimmed.Length == 11
            ? "63" + trimmed[1..]
            : trimmed;
    }

    public static SmsSegmentAnalysis AnalyzeSegments(string? message)
    {
        var text = message ?? string.Empty;
        var charCount = text.Length;
        if (charCount == 0)
        {
            return new SmsSegmentAnalysis("GSM7", 0, 0, 0, 160, false);
        }

        var septetCount = 0;
        var hasNonGsm7 = false;

        foreach (var ch in text)
        {
            if (Gsm7BasicSet.Contains(ch))
            {
                septetCount += 1;
            }
            else if (Gsm7ExtensionSet.Contains(ch))
            {
                septetCount += 2;
            }
            else
            {
                hasNonGsm7 = true;
                break;
            }
        }

        if (!hasNonGsm7)
        {
            var singleLimit = 160;
            var multiLimit = 153;
            var segments = septetCount <= singleLimit
                ? 1
                : (int)Math.Ceiling(septetCount / (double)multiLimit);
            return new SmsSegmentAnalysis(
                Encoding: "GSM7",
                CharacterCount: charCount,
                SeptetCount: septetCount,
                SegmentCount: segments,
                MaxPerSegment: septetCount <= singleLimit ? singleLimit : multiLimit,
                HasNonGsm7: false);
        }

        const int ucsSingle = 70;
        const int ucsMulti = 67;
        var ucsSegments = charCount <= ucsSingle
            ? 1
            : (int)Math.Ceiling(charCount / (double)ucsMulti);

        return new SmsSegmentAnalysis(
            Encoding: "UCS2",
            CharacterCount: charCount,
            SeptetCount: charCount,
            SegmentCount: ucsSegments,
            MaxPerSegment: charCount <= ucsSingle ? ucsSingle : ucsMulti,
            HasNonGsm7: true);
    }

    public static bool TryExtractTemplateParameters(
        IReadOnlyDictionary<string, JsonElement>? rawParameters,
        out Dictionary<string, string> normalized,
        out Dictionary<string, string[]> errors)
    {
        normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);

        if (rawParameters is null || rawParameters.Count == 0)
        {
            return true;
        }

        if (rawParameters.Count > 50)
        {
            errors["parameters"] = ["At most 50 template parameters are allowed per request."];
            return false;
        }

        var invalidKeys = new List<string>();

        foreach (var (rawKey, val) in rawParameters)
        {
            var key = (rawKey ?? string.Empty).Trim();
            if (!ParameterKeyRegex().IsMatch(key))
            {
                invalidKeys.Add(string.IsNullOrEmpty(key) ? "(empty)" : key);
                continue;
            }

            string converted;
            switch (val.ValueKind)
            {
                case JsonValueKind.String:
                    converted = val.GetString() ?? string.Empty;
                    break;
                case JsonValueKind.Number:
                    converted = val.GetRawText();
                    break;
                case JsonValueKind.True:
                    converted = "true";
                    break;
                case JsonValueKind.False:
                    converted = "false";
                    break;
                case JsonValueKind.Null:
                case JsonValueKind.Undefined:
                    converted = string.Empty;
                    break;
                default:
                    errors[$"parameters.{key}"] = [$"Parameter '{key}' must be a string, number, boolean, or null."];
                    continue;
            }

            if (converted.Length > 500)
            {
                errors[$"parameters.{key}"] = [$"Parameter '{key}' must not exceed 500 characters."];
                continue;
            }

            normalized[key] = converted;
        }

        if (invalidKeys.Count > 0)
        {
            errors["parameters"] = [$"Invalid parameter key(s): {string.Join(", ", invalidKeys)}. Keys must be 1-64 alphanumeric or underscore characters."];
        }

        return errors.Count == 0;
    }

    public static SmsTemplateRenderResult RenderTemplate(
        string template,
        IReadOnlyDictionary<string, string>? parameters,
        bool collapseInlineSpaces = true)
    {
        var lookup = parameters is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(parameters, StringComparer.OrdinalIgnoreCase);

        var missing = new List<string>();
        var missingSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var replacedCount = 0;

        var replaced = PlaceholderRegex().Replace(template ?? string.Empty, match =>
        {
            var key = match.Groups[1].Value;
            if (lookup.TryGetValue(key, out var value))
            {
                replacedCount++;
                return value;
            }

            if (missingSet.Add(key))
            {
                missing.Add(key);
            }

            return match.Value;
        });

        string rendered;
        if (collapseInlineSpaces)
        {
            var lines = replaced.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                lines[i] = MultiInlineSpaceRegex().Replace(lines[i], " ").Trim();
            }

            rendered = string.Join('\n', lines).Trim();
        }
        else
        {
            rendered = replaced.Trim();
        }

        return new SmsTemplateRenderResult(rendered, missing, replacedCount);
    }

    public static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }
}
