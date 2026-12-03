using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SupportToolkit.Providers.Acronis.Usage;

namespace SupportToolkit.Providers.Acronis.UsageReports;

/// <summary>
/// What a downloaded report's rows mean, without any of their figures:
/// metric names, units, day coverage, and whether the storage total is the
/// sum of its parts. A metric name that does not look like one is hidden.
/// </summary>
public static partial class AcronisUsageReportFindings
{
    private const string Total = "storage_total";
    private const string Backup = "total_storage";
    private const string Microsoft365 = "c2c_storage";

    private static readonly string[] Measures = ["absolute", "effective", "delta"];

    private sealed record Row(
        string Metric,
        string Unit,
        string Kind,
        bool Own,
        DateOnly? Day,
        string Infra,
        IReadOnlyDictionary<string, decimal> Values);

    /// <summary>
    /// The current usage supplies which item names make up each metric, and
    /// is compared with as "within 1%" or not: it is newer than the last day
    /// of a report.
    /// </summary>
    public static IReadOnlyList<string> Describe(
        JsonElement root,
        string tenantId,
        IReadOnlyList<AcronisTenantUsage> current)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("tenants", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return ["no rows to describe"];
        }

        var rows = items.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object)
            .Select(item => Read(item, tenantId))
            .ToArray();

        var days = rows.Select(row => row.Day).OfType<DateOnly>().Distinct().Order().ToArray();
        var lines = new List<string>
        {
            days.Length == 0
                ? "days: none readable"
                : $"days: {Date(days[0])}..{Date(days[^1])}, {days.Length} distinct, " +
                  $"{rows.Count(row => row.Day is null)} row(s) unreadable",
            $"rows of the requested tenant: {rows.Count(row => row.Own)} of {rows.Length}"
        };

        foreach (var group in rows
                     .GroupBy(row => (row.Metric, row.Unit, row.Kind, row.Own))
                     .OrderBy(group => group.Key.ToString(), StringComparer.Ordinal))
        {
            lines.Add(
                $"{group.Key.Metric} [{group.Key.Unit}] {group.Key.Kind}" +
                $"{(group.Key.Own ? "" : " (other tenant)")}: rows {group.Count()}, " +
                $"days {group.Select(row => row.Day).Distinct().Count()}, " +
                $"locations {group.Select(row => row.Infra).Distinct().Count()}");
        }

        foreach (var metric in new[] { Total, Backup, Microsoft365 })
        {
            lines.Add(
                $"current {metric} is reported as: " +
                (Items(metric) is { Count: > 0 } names
                    ? string.Join(", ", names.Select(Name).Order(StringComparer.Ordinal))
                    : "nothing"));
        }

        foreach (var measure in Measures)
        {
            var total = Sum(Total, measure);
            var backup = Sum(Backup, measure);
            var microsoft365 = Sum(Microsoft365, measure);

            var shared = total.Keys.Where(day => backup.ContainsKey(day) && microsoft365.ContainsKey(day)).ToArray();

            lines.Add(
                $"{measure}: total = backup + Microsoft 365 on " +
                $"{shared.Count(day => total[day] == backup[day] + microsoft365[day])} of {shared.Length} day(s)");

            foreach (var (metric, byDay) in new[] { (Total, total), (Backup, backup), (Microsoft365, microsoft365) })
            {
                if (byDay.Count > 0 && Now(metric) is { } now)
                {
                    var last = byDay[byDay.Keys.Max()];
                    var close = now == 0m ? last == 0m : Math.Abs(last - now) / Math.Abs(now) <= 0.01m;

                    lines.Add($"{measure}: {metric} last day within 1% of current usage: {(close ? "yes" : "no")}");
                }
            }
        }

        // Which report metrics could be each current figure, found by value
        // because the totals do not share a name.
        var byMetric = rows
            .Where(row => row.Own && row.Unit == "bytes" && row.Metric is not ("<other>" or "missing"))
            .Select(row => row.Metric)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToDictionary(metric => metric, metric => SumOf([metric], "absolute"));

        foreach (var metric in new[] { Total, Backup, Microsoft365 })
        {
            if (Now(metric) is not { } now || now == 0m)
            {
                lines.Add($"candidates for {metric}: not compared (no current figure, or zero)");
                continue;
            }

            var close = byMetric
                .Where(item => item.Value.Count > 0
                    && Math.Abs(item.Value[item.Value.Keys.Max()] - now) / Math.Abs(now) <= 0.01m)
                .Select(item => item.Key)
                .ToArray();

            lines.Add($"candidates for {metric} (last day within 1%): {(close.Length == 0 ? "none" : string.Join(", ", close))}");
        }

        foreach (var (whole, wholeDays) in byMetric.Where(item => item.Key.EndsWith("storage_total", StringComparison.Ordinal)))
        {
            foreach (var (part, partDays) in byMetric.Where(item => item.Key != whole && !item.Key.EndsWith("c2c_storage", StringComparison.Ordinal)))
            {
                foreach (var (cloud, cloudDays) in byMetric.Where(item => item.Key.EndsWith("c2c_storage", StringComparison.Ordinal)))
                {
                    var shared = wholeDays.Keys.Where(day => wholeDays[day] != 0m && partDays.ContainsKey(day) && cloudDays.ContainsKey(day)).ToArray();

                    if (shared.Length > 0
                        && shared.All(day => wholeDays[day] == partDays[day] + cloudDays[day]))
                    {
                        lines.Add($"{whole} = {part} + {cloud} to the byte on all {shared.Length} day(s)");
                    }
                }
            }
        }

        var both = rows.Where(row => row.Own && row.Unit == "bytes"
                && row.Values.ContainsKey("absolute") && row.Values.ContainsKey("effective"))
            .ToArray();

        lines.Add(
            $"absolute = effective on {both.Count(row => row.Values["absolute"] == row.Values["effective"])} " +
            $"of {both.Length} of the tenant's byte row(s)");

        return lines;

        HashSet<string> Items(string metric) =>
            current
                .Where(usage => usage.MetricName == metric && usage.ItemName is not null)
                .Select(usage => usage.ItemName!)
                .ToHashSet(StringComparer.Ordinal);

        decimal? Now(string metric)
        {
            var usages = current.Where(usage => usage.MetricName == metric).ToArray();

            return usages.Length > 0
                   && usages.All(usage => usage is { Value: not null, Unit: "bytes" })
                ? usages.Sum(usage => usage.Value!.Value)
                : null;
        }

        Dictionary<DateOnly, decimal> Sum(string metric, string measure) =>
            SumOf(Items(metric), measure);

        Dictionary<DateOnly, decimal> SumOf(HashSet<string> names, string measure) =>
            rows.Where(row => row.Own && names.Contains(row.Metric) && row.Unit == "bytes" && row.Day is not null)
                .GroupBy(row => row.Day!.Value)
                .Where(group => group.All(row => row.Values.ContainsKey(measure)))
                .ToDictionary(group => group.Key, group => group.Sum(row => row.Values[measure]));
    }

    private static Row Read(JsonElement item, string tenantId)
    {
        var tenant = Child(item, "tenant");
        var usage = Child(item, "usage");
        var values = new Dictionary<string, decimal>(StringComparer.Ordinal);

        foreach (var measure in Measures)
        {
            if (Child(Child(usage, measure), "total") is { ValueKind: JsonValueKind.Number } value
                && value.TryGetDecimal(out var number))
            {
                values[measure] = number;
            }
        }

        return new Row(
            Name(Text(item, "name")),
            Name(Text(item, "measurement_unit")),
            Name(Text(tenant, "kind")),
            string.Equals(Text(tenant, "id"), tenantId, StringComparison.OrdinalIgnoreCase),
            Day(Child(item, "date")),
            Text(Child(item, "infra"), "id") ?? "",
            values);
    }

    /// <summary>Unix seconds, as the report's own period is documented.</summary>
    private static DateOnly? Day(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var seconds)
        && seconds is > 946_684_800 and < 4_102_444_800
            ? DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime)
            : null;

    private static JsonElement Child(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value
            : default;

    private static string? Text(JsonElement element, string name) =>
        Child(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static string Name(string? text) =>
        text is null ? "missing" : MetricName().IsMatch(text) ? text : "<other>";

    private static string Date(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,60}\z")]
    private static partial Regex MetricName();
}
