using System.Globalization;
using System.Text;
using SwitchReadApi.Models;

namespace SwitchReadApi.Common;

public static class GpsGeometryHelper
{
    private const double EarthRadiusMeters = 6_371_000.0;
    private const double DegToRad = Math.PI / 180.0;

    public static double ComputeHaversineMeters(double lat1, double lng1, double lat2, double lng2)
    {
        var dLat = (lat2 - lat1) * DegToRad;
        var dLng = (lng2 - lng1) * DegToRad;
        var rLat1 = lat1 * DegToRad;
        var rLat2 = lat2 * DegToRad;

        var sinHalfLat = Math.Sin(dLat / 2.0);
        var sinHalfLng = Math.Sin(dLng / 2.0);

        var a = (sinHalfLat * sinHalfLat) +
                (Math.Cos(rLat1) * Math.Cos(rLat2) * sinHalfLng * sinHalfLng);
        var clamped = Math.Clamp(a, 0.0, 1.0);
        var c = 2.0 * Math.Atan2(Math.Sqrt(clamped), Math.Sqrt(1.0 - clamped));
        return EarthRadiusMeters * c;
    }

    public static double ComputeTotalDistanceKm(IReadOnlyList<(double Lat, double Lng)> points)
    {
        if (points.Count < 2)
        {
            return 0.0;
        }

        double totalMeters = 0.0;
        for (var i = 1; i < points.Count; i++)
        {
            var prev = points[i - 1];
            var curr = points[i];
            if (Math.Abs(prev.Lat - curr.Lat) < 1e-7 && Math.Abs(prev.Lng - curr.Lng) < 1e-7)
            {
                continue;
            }

            totalMeters += ComputeHaversineMeters(prev.Lat, prev.Lng, curr.Lat, curr.Lng);
        }

        return Math.Round(totalMeters / 1000.0, 2, MidpointRounding.AwayFromZero);
    }

    public static List<T> SimplifyDouglasPeucker<T>(
        IReadOnlyList<T> points,
        Func<T, double> getLat,
        Func<T, double> getLng,
        double toleranceMeters,
        int maxPoints)
    {
        if (points.Count <= 2 || (maxPoints > 0 && points.Count <= maxPoints && toleranceMeters <= 0))
        {
            return [.. points];
        }

        var tol = Math.Max(1.0, toleranceMeters);
        var targetMax = Math.Max(2, maxPoints);

        var simplified = RunDouglasPeucker(points, getLat, getLng, tol);
        for (var pass = 0; pass < 8 && simplified.Count > targetMax; pass++)
        {
            tol *= 1.65;
            simplified = RunDouglasPeucker(points, getLat, getLng, tol);
        }

        if (simplified.Count > targetMax)
        {
            var strided = new List<T>(targetMax);
            var step = (double)(simplified.Count - 1) / (targetMax - 1);
            for (var i = 0; i < targetMax - 1; i++)
            {
                strided.Add(simplified[(int)Math.Round(i * step)]);
            }
            strided.Add(simplified[^1]);
            return strided;
        }

        return simplified;
    }

    private static List<T> RunDouglasPeucker<T>(
        IReadOnlyList<T> points,
        Func<T, double> getLat,
        Func<T, double> getLng,
        double toleranceMeters)
    {
        var count = points.Count;
        if (count <= 2)
        {
            return [.. points];
        }

        var keep = new bool[count];
        keep[0] = true;
        keep[count - 1] = true;

        var stack = new Stack<(int Start, int End)>();
        stack.Push((0, count - 1));

        while (stack.Count > 0)
        {
            var (start, end) = stack.Pop();
            if (end - start <= 1)
            {
                continue;
            }

            var startLat = getLat(points[start]);
            var startLng = getLng(points[start]);
            var endLat = getLat(points[end]);
            var endLng = getLng(points[end]);

            double maxDist = 0.0;
            var maxIdx = -1;

            for (var i = start + 1; i < end; i++)
            {
                var d = PerpendicularDistanceMeters(
                    getLat(points[i]),
                    getLng(points[i]),
                    startLat,
                    startLng,
                    endLat,
                    endLng);
                if (d > maxDist)
                {
                    maxDist = d;
                    maxIdx = i;
                }
            }

            if (maxIdx > start && maxDist > toleranceMeters)
            {
                keep[maxIdx] = true;
                stack.Push((start, maxIdx));
                stack.Push((maxIdx, end));
            }
        }

        var result = new List<T>(count);
        for (var i = 0; i < count; i++)
        {
            if (keep[i])
            {
                result.Add(points[i]);
            }
        }

        return result;
    }

    private static double PerpendicularDistanceMeters(
        double pLat,
        double pLng,
        double aLat,
        double aLng,
        double bLat,
        double bLng)
    {
        var refLatRad = ((aLat + bLat) * 0.5) * DegToRad;
        var metersPerDegLat = 111_132.92;
        var metersPerDegLng = 111_412.84 * Math.Cos(refLatRad);

        var px = (pLng - aLng) * metersPerDegLng;
        var py = (pLat - aLat) * metersPerDegLat;
        var bx = (bLng - aLng) * metersPerDegLng;
        var by = (bLat - aLat) * metersPerDegLat;

        var lenSq = (bx * bx) + (by * by);
        if (lenSq < 1e-6)
        {
            return Math.Sqrt((px * px) + (py * py));
        }

        var t = Math.Clamp(((px * bx) + (py * by)) / lenSq, 0.0, 1.0);
        var projX = t * bx;
        var projY = t * by;
        var dx = px - projX;
        var dy = py - projY;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    public static string EncodePolyline(IEnumerable<(double Lat, double Lng)> points)
    {
        var sb = new StringBuilder();
        var prevLat = 0;
        var prevLng = 0;

        foreach (var (lat, lng) in points)
        {
            var curLat = (int)Math.Round(lat * 1e5, MidpointRounding.AwayFromZero);
            var curLng = (int)Math.Round(lng * 1e5, MidpointRounding.AwayFromZero);
            EncodeSignedInt(curLat - prevLat, sb);
            EncodeSignedInt(curLng - prevLng, sb);
            prevLat = curLat;
            prevLng = curLng;
        }

        return sb.ToString();
    }

    private static void EncodeSignedInt(int value, StringBuilder sb)
    {
        var v = value < 0 ? ~(value << 1) : (value << 1);
        while (v >= 0x20)
        {
            sb.Append((char)((0x20 | (v & 0x1f)) + 63));
            v >>= 5;
        }
        sb.Append((char)(v + 63));
    }

    public static List<(double Lat, double Lng)> DecodePolyline(string? encoded)
    {
        var result = new List<(double Lat, double Lng)>();
        if (string.IsNullOrWhiteSpace(encoded))
        {
            return result;
        }

        var index = 0;
        var len = encoded.Length;
        var lat = 0;
        var lng = 0;

        while (index < len)
        {
            lat += DecodeNextSignedInt(encoded, ref index);
            if (index > len)
            {
                break;
            }
            lng += DecodeNextSignedInt(encoded, ref index);
            result.Add((lat / 1e5, lng / 1e5));
        }

        return result;
    }

    private static int DecodeNextSignedInt(string encoded, ref int index)
    {
        var result = 0;
        var shift = 0;
        int b;

        do
        {
            if (index >= encoded.Length)
            {
                return 0;
            }
            b = encoded[index++] - 63;
            result |= (b & 0x1f) << shift;
            shift += 5;
        } while (b >= 0x20);

        return (result & 1) != 0 ? ~(result >> 1) : (result >> 1);
    }

    public static List<GpsRouteStopDto> DetectStops(
        IReadOnlyList<GpsRoutePointDto> points,
        double radiusMeters = 50.0,
        int minDwellMinutes = 5)
    {
        var stops = new List<GpsRouteStopDto>();
        if (points.Count < 2)
        {
            return stops;
        }

        var clusterStart = 0;
        var anchorLat = (double)points[0].Latitude;
        var anchorLng = (double)points[0].Longitude;

        for (var i = 1; i <= points.Count; i++)
        {
            var breaksCluster = i == points.Count;
            if (!breaksCluster)
            {
                var dist = ComputeHaversineMeters(
                    anchorLat,
                    anchorLng,
                    (double)points[i].Latitude,
                    (double)points[i].Longitude);
                var gapMinutes = (points[i].RecordedAtUtc - points[i - 1].RecordedAtUtc).TotalMinutes;
                if (dist > radiusMeters || gapMinutes > 30)
                {
                    breaksCluster = true;
                }
            }

            if (breaksCluster)
            {
                var count = i - clusterStart;
                var startAt = points[clusterStart].RecordedAtUtc;
                var endAt = points[i - 1].RecordedAtUtc;
                var dwellMinutes = (int)Math.Round((endAt - startAt).TotalMinutes);

                if (count >= 2 && dwellMinutes >= minDwellMinutes)
                {
                    double sumLat = 0;
                    double sumLng = 0;
                    for (var k = clusterStart; k < i; k++)
                    {
                        sumLat += (double)points[k].Latitude;
                        sumLng += (double)points[k].Longitude;
                    }

                    stops.Add(new GpsRouteStopDto(
                        Latitude: Math.Round(sumLat / count, 6),
                        Longitude: Math.Round(sumLng / count, 6),
                        StartedAtUtc: startAt,
                        EndedAtUtc: endAt,
                        DurationMinutes: dwellMinutes,
                        PointCount: count));
                }

                if (i < points.Count)
                {
                    clusterStart = i;
                    anchorLat = (double)points[i].Latitude;
                    anchorLng = (double)points[i].Longitude;
                }
            }
        }

        return stops;
    }

    public static (int MovingMinutes, int IdleMinutes) ComputeMovingAndIdleMinutes(IReadOnlyList<GpsRoutePointDto> points)
    {
        if (points.Count < 2)
        {
            return (0, 0);
        }

        double movingSeconds = 0;
        double idleSeconds = 0;

        for (var i = 1; i < points.Count; i++)
        {
            var prev = points[i - 1];
            var curr = points[i];
            var dtSeconds = (curr.RecordedAtUtc - prev.RecordedAtUtc).TotalSeconds;
            if (dtSeconds <= 0 || dtSeconds > 900)
            {
                continue;
            }

            var distMeters = ComputeHaversineMeters(
                (double)prev.Latitude,
                (double)prev.Longitude,
                (double)curr.Latitude,
                (double)curr.Longitude);

            var impliedKmh = (distMeters / dtSeconds) * 3.6;
            var reportedKmh = curr.SpeedKmh.HasValue ? (double)curr.SpeedKmh.Value : 0.0;
            var isMovingFlag = (curr.Flags & 1) != 0;

            if (isMovingFlag || reportedKmh >= 3.0 || (distMeters >= 15.0 && impliedKmh >= 2.5 && impliedKmh <= 180.0))
            {
                movingSeconds += dtSeconds;
            }
            else
            {
                idleSeconds += dtSeconds;
            }
        }

        return (
            (int)Math.Round(movingSeconds / 60.0, MidpointRounding.AwayFromZero),
            (int)Math.Round(idleSeconds / 60.0, MidpointRounding.AwayFromZero));
    }

    public static bool TryParseManilaDateRange(
        string? dateText,
        out DateOnly routeDate,
        out DateTime fromUtc,
        out DateTime toUtc)
    {
        if (string.IsNullOrWhiteSpace(dateText))
        {
            routeDate = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8));
        }
        else if (!DateOnly.TryParseExact(
            dateText.Trim(),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out routeDate))
        {
            fromUtc = default;
            toUtc = default;
            return false;
        }

        fromUtc = DateTime.SpecifyKind(routeDate.ToDateTime(TimeOnly.MinValue).AddHours(-8), DateTimeKind.Utc);
        toUtc = fromUtc.AddDays(1);
        return true;
    }
}
