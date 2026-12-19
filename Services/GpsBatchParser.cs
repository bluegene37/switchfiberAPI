using System.Globalization;
using System.Text.Json;
using SwitchReadApi.Models;

namespace SwitchReadApi.Services;

public sealed class NormalizedGpsPing
{
    public DateTime RecordedAtUtc { get; set; }
    public decimal Latitude { get; set; }
    public decimal Longitude { get; set; }
    public short? AccuracyMeters { get; set; }
    public decimal? SpeedKmh { get; set; }
    public short? HeadingDeg { get; set; }
    public byte? BatteryPct { get; set; }
    public byte Flags { get; set; }
    public string ActivityState { get; set; } = "IDLE";
    public int? TeamId { get; set; }
    public long? WorkClockSessionId { get; set; }
    public byte? EntityTypeCode { get; set; }
    public string? EntityTypeLabel { get; set; }
    public int? EntityId { get; set; }
}

public sealed class GpsBatchEnvelope : IDisposable
{
    public bool HeartbeatOnly { get; }
    public JsonDocument Document { get; }
    public JsonElement PingsElement { get; }

    public GpsBatchEnvelope(bool heartbeatOnly, JsonDocument document, JsonElement pingsElement)
    {
        HeartbeatOnly = heartbeatOnly;
        Document = document;
        PingsElement = pingsElement;
    }

    public void Dispose() => Document.Dispose();
}

public sealed record GpsBatchParseResult(
    bool Succeeded,
    GpsBatchEnvelope? Envelope,
    IResult? ErrorResult);

public sealed record GpsBatchNormalizationResult(
    bool ExceedsMaxBatch,
    IReadOnlyList<NormalizedGpsPing> OrderedPings,
    int IntraBatchDuplicates,
    int RejectedCount,
    IReadOnlyList<string> RejectionReasons);

public static class GpsBatchParser
{
    public const int MaxHardBatchSize = 250;

    private static readonly HashSet<string> AllowedActivityStates =
        new(StringComparer.OrdinalIgnoreCase) { "MOVING", "IDLE", "ON_SITE", "OFF_DUTY" };

    public static async Task<GpsBatchParseResult> ParseEnvelopeAsync(HttpRequest request, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
        }
        catch (JsonException)
        {
            return Fail(Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["body"] = ["Invalid JSON request body."]
            }));
        }

        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            doc.Dispose();
            return Fail(Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["body"] = ["Request body must be a JSON object."]
            }));
        }

        var heartbeatOnly = false;
        if (TryGetPropertyCaseInsensitive(doc.RootElement, "heartbeatOnly", out var hbProp) &&
            hbProp.ValueKind != JsonValueKind.Null)
        {
            if (hbProp.ValueKind == JsonValueKind.True)
            {
                heartbeatOnly = true;
            }
            else if (hbProp.ValueKind == JsonValueKind.False)
            {
                heartbeatOnly = false;
            }
            else
            {
                doc.Dispose();
                return Fail(Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["heartbeatOnly"] = ["heartbeatOnly must be a boolean."]
                }));
            }
        }

        if (!TryGetPropertyCaseInsensitive(doc.RootElement, "pings", out var pingsProp) ||
            pingsProp.ValueKind != JsonValueKind.Array ||
            pingsProp.GetArrayLength() == 0)
        {
            doc.Dispose();
            return Fail(Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["pings"] = ["At least 1 GPS ping is required."]
            }));
        }

        return new GpsBatchParseResult(true, new GpsBatchEnvelope(heartbeatOnly, doc, pingsProp), null);
    }

    public static GpsBatchNormalizationResult NormalizeBatch(
        JsonElement pingsArray,
        TechGpsConfigDto config,
        DateTime utcNow)
    {
        if (pingsArray.GetArrayLength() > MaxHardBatchSize)
        {
            return new GpsBatchNormalizationResult(true, [], 0, 0, []);
        }

        var minTime = utcNow.AddDays(-30);
        var maxTime = utcNow.AddMinutes(10);
        var maxAccuracy = Math.Clamp(config.MaxAccuracyMeters, 10, 5000);

        var dedupedByTime = new Dictionary<DateTime, NormalizedGpsPing>();
        var rejected = 0;
        var intraBatchDupes = 0;
        var reasons = new List<string>(5);

        void AddReason(string reason)
        {
            if (reasons.Count < 5 && !reasons.Contains(reason, StringComparer.Ordinal))
            {
                reasons.Add(reason);
            }
        }

        foreach (var raw in pingsArray.EnumerateArray())
        {
            if (raw.ValueKind != JsonValueKind.Object)
            {
                rejected++;
                AddReason("Invalid ping entry.");
                continue;
            }

            if (!TryGetOptionalTimestampUtc(raw, "recordedAtUtc", out var recordedAtOpt) || !recordedAtOpt.HasValue)
            {
                rejected++;
                AddReason("Missing or invalid recordedAtUtc.");
                continue;
            }

            var rawUtc = recordedAtOpt.Value;
            var recordedAtUtc = new DateTime(
                rawUtc.Year,
                rawUtc.Month,
                rawUtc.Day,
                rawUtc.Hour,
                rawUtc.Minute,
                rawUtc.Second,
                DateTimeKind.Utc);

            if (recordedAtUtc < minTime || recordedAtUtc > maxTime)
            {
                rejected++;
                AddReason("recordedAtUtc outside allowed 30-day window.");
                continue;
            }

            if (!TryGetRequiredFiniteDouble(raw, "latitude", out var lat) ||
                !TryGetRequiredFiniteDouble(raw, "longitude", out var lng))
            {
                rejected++;
                AddReason("Invalid coordinates.");
                continue;
            }

            if (lat is < -90 or > 90 || lng is < -180 or > 180 ||
                (Math.Abs(lat) < 0.0001 && Math.Abs(lng) < 0.0001))
            {
                rejected++;
                AddReason("Coordinates out of valid bounds.");
                continue;
            }

            short? accuracyMeters = null;
            if (TryGetPropertyCaseInsensitive(raw, "accuracyMeters", out var accProp) &&
                accProp.ValueKind != JsonValueKind.Null)
            {
                if (!TryReadFiniteDouble(accProp, out var accVal))
                {
                    rejected++;
                    AddReason("Invalid accuracyMeters.");
                    continue;
                }

                if (accVal < 0 || accVal > maxAccuracy)
                {
                    rejected++;
                    AddReason($"Accuracy exceeded {maxAccuracy}m threshold.");
                    continue;
                }

                accuracyMeters = (short)Math.Round(accVal, MidpointRounding.AwayFromZero);
            }

            decimal? speedKmh = null;
            if (TryGetOptionalFiniteDouble(raw, "speedKmh", out var speedOpt) &&
                speedOpt.HasValue &&
                speedOpt.Value >= 0 &&
                speedOpt.Value <= 1_000_000)
            {
                speedKmh = Math.Round(Math.Clamp((decimal)speedOpt.Value, 0m, 350m), 1);
            }

            short? headingDeg = null;
            if (TryGetOptionalFiniteDouble(raw, "headingDeg", out var headingOpt) && headingOpt.HasValue)
            {
                var modded = headingOpt.Value % 360.0;
                var h = (int)Math.Round(modded, MidpointRounding.AwayFromZero);
                h %= 360;
                if (h < 0)
                {
                    h += 360;
                }

                headingDeg = (short)h;
            }

            byte? batteryPct = null;
            if (TryGetOptionalFiniteDouble(raw, "batteryPct", out var battOpt) &&
                battOpt.HasValue &&
                battOpt.Value >= 0)
            {
                batteryPct = (byte)Math.Round(Math.Clamp(battOpt.Value, 0.0, 100.0), MidpointRounding.AwayFromZero);
            }

            var rawIsMoving = TryGetOptionalBool(raw, "isMoving");
            var rawIsMocked = TryGetOptionalBool(raw, "isMocked");
            var rawIsCharging = TryGetOptionalBool(raw, "isCharging");
            var rawIsOfflineBackfill = TryGetOptionalBool(raw, "isOfflineBackfill");

            var isMoving = rawIsMoving ?? (speedKmh.HasValue && speedKmh.Value >= 3m);
            var isOfflineBackfill = rawIsOfflineBackfill == true || (utcNow - recordedAtUtc).TotalMinutes >= 3.0;

            byte flags = 0;
            if (isMoving) flags |= 1;
            if (rawIsMocked == true) flags |= 2;
            if (rawIsCharging == true) flags |= 4;
            if (isOfflineBackfill) flags |= 8;

            var rawActivityState = TryGetOptionalString(raw, "activityState");
            var activityState = !string.IsNullOrWhiteSpace(rawActivityState) &&
                                AllowedActivityStates.Contains(rawActivityState.Trim())
                ? rawActivityState.Trim().ToUpperInvariant()
                : (isMoving ? "MOVING" : "IDLE");

            var teamId = TryGetOptionalPositiveInt(raw, "teamId");
            var workClockSessionId = TryGetOptionalPositiveLong(raw, "workClockSessionId");

            byte? entityTypeCode = null;
            string? entityTypeLabel = null;
            var rawEntityType = TryGetOptionalString(raw, "entityType");
            if (!string.IsNullOrWhiteSpace(rawEntityType))
            {
                var et = rawEntityType.Trim().ToUpperInvariant();
                if (et is "JOB_ORDER" or "JO")
                {
                    entityTypeCode = 1;
                    entityTypeLabel = "JOB_ORDER";
                }
                else if (et is "SERVICE_ORDER" or "SO")
                {
                    entityTypeCode = 2;
                    entityTypeLabel = "SERVICE_ORDER";
                }
            }

            var entityId = entityTypeCode.HasValue ? TryGetOptionalPositiveInt(raw, "entityId") : null;

            if (dedupedByTime.ContainsKey(recordedAtUtc))
            {
                intraBatchDupes++;
            }

            dedupedByTime[recordedAtUtc] = new NormalizedGpsPing
            {
                RecordedAtUtc = recordedAtUtc,
                Latitude = Math.Round((decimal)lat, 6),
                Longitude = Math.Round((decimal)lng, 6),
                AccuracyMeters = accuracyMeters,
                SpeedKmh = speedKmh,
                HeadingDeg = headingDeg,
                BatteryPct = batteryPct,
                Flags = flags,
                ActivityState = activityState,
                TeamId = teamId,
                WorkClockSessionId = workClockSessionId,
                EntityTypeCode = entityTypeCode,
                EntityTypeLabel = entityTypeLabel,
                EntityId = entityId
            };
        }

        var ordered = dedupedByTime.Values.OrderBy(p => p.RecordedAtUtc).ToList();
        return new GpsBatchNormalizationResult(false, ordered, intraBatchDupes, rejected, reasons);
    }

    private static GpsBatchParseResult Fail(IResult error) => new(false, null, error);

    private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool TryGetOptionalTimestampUtc(JsonElement obj, string name, out DateTime? value)
    {
        value = null;
        if (!TryGetPropertyCaseInsensitive(obj, name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var raw = prop.GetString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(
                raw.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dto))
        {
            return false;
        }

        value = dto.UtcDateTime;
        return true;
    }

    private static bool TryGetRequiredFiniteDouble(JsonElement obj, string name, out double value)
    {
        value = 0;
        return TryGetPropertyCaseInsensitive(obj, name, out var prop) && TryReadFiniteDouble(prop, out value);
    }

    private static bool TryGetOptionalFiniteDouble(JsonElement obj, string name, out double? value)
    {
        value = null;
        if (!TryGetPropertyCaseInsensitive(obj, name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (TryReadFiniteDouble(prop, out var parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }

    private static bool TryReadFiniteDouble(JsonElement prop, out double value)
    {
        value = 0;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out value) && double.IsFinite(value))
        {
            return true;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            double.TryParse(prop.GetString()?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            double.IsFinite(value))
        {
            return true;
        }

        return false;
    }

    private static bool? TryGetOptionalBool(JsonElement obj, string name)
    {
        if (!TryGetPropertyCaseInsensitive(obj, name, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static string? TryGetOptionalString(JsonElement obj, string name)
    {
        if (!TryGetPropertyCaseInsensitive(obj, name, out var prop) || prop.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return prop.GetString();
    }

    private static int? TryGetOptionalPositiveInt(JsonElement obj, string name)
    {
        if (!TryGetPropertyCaseInsensitive(obj, name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number)
        {
            if (prop.TryGetInt32(out var intVal))
            {
                return intVal > 0 ? intVal : null;
            }

            if (prop.TryGetDouble(out var dblVal) && double.IsFinite(dblVal) && dblVal >= 1 && dblVal <= int.MaxValue)
            {
                var truncated = (int)Math.Truncate(dblVal);
                return Math.Abs(dblVal - truncated) < 1e-9 ? truncated : null;
            }
        }

        if (prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed > 0 ? parsed : null;
        }

        return null;
    }

    private static long? TryGetOptionalPositiveLong(JsonElement obj, string name)
    {
        if (!TryGetPropertyCaseInsensitive(obj, name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number)
        {
            if (prop.TryGetInt64(out var longVal))
            {
                return longVal > 0 ? longVal : null;
            }

            if (prop.TryGetDouble(out var dblVal) && double.IsFinite(dblVal) && dblVal >= 1 && dblVal <= 9_007_199_254_740_991d)
            {
                var truncated = (long)Math.Truncate(dblVal);
                return Math.Abs(dblVal - truncated) < 1e-9 ? truncated : null;
            }
        }

        if (prop.ValueKind == JsonValueKind.String &&
            long.TryParse(prop.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed > 0 ? parsed : null;
        }

        return null;
    }
}
