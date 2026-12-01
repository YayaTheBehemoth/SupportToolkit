using System.Text.Json;
using System.Text.RegularExpressions;
using SupportToolkit.Providers.Acronis.Usage;

namespace SupportToolkit.Providers.Acronis.UsageReports;

/// <summary>
/// What one create, wait, download, delete run showed. It holds no figure
/// and no customer's name or ID. ReportId is set only when the report may
/// still exist.
/// </summary>
public sealed record AcronisUsageReportProbeResult(
    bool Created,
    bool Downloaded,
    bool Deleted,
    bool CreateOutcomeUnknown,
    string? ReportId,
    TimeSpan? CreateTook,
    TimeSpan? ReadyAfter,
    IReadOnlyList<string> Statuses,
    IReadOnlyList<string> Shape,
    string? Problem,
    string? DeleteProblem)
{
    /// <summary>What the rows mean, without figures.</summary>
    public IReadOnlyList<string> Findings { get; init; } = [];

    /// <summary>What Acronis answered about it after the delete.</summary>
    public string? ReportAfterDelete { get; init; }

    public string? StoredAfterDelete { get; init; }
}

/// <summary>
/// Runs one temporary usage report and says what it showed, without figures.
/// </summary>
public sealed partial class AcronisUsageReportProbe
{
    private readonly AcronisTemporaryUsageReport _report;
    private readonly TimeProvider _time;

    public AcronisUsageReportProbe(
        AcronisUsageReportClient client,
        TimeProvider? time = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _report = new AcronisTemporaryUsageReport(client, time, delay);
        _time = time ?? TimeProvider.System;
    }

    public async Task<AcronisUsageReportProbeResult> RunAsync(
        string tenantId,
        string level,
        int days,
        TimeSpan wait,
        CancellationToken cancellationToken,
        IReadOnlyList<AcronisTenantUsage>? current = null,
        int ago = 0)
    {
        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        IReadOnlyList<string> shape = [];
        IReadOnlyList<string> findings = [];

        var outcome = await _report.RunAsync(
            tenantId,
            level,
            today.AddDays(-days - ago),
            today.AddDays(-1 - ago),
            wait,
            root =>
            {
                shape = Describe(root);
                findings = AcronisUsageReportFindings.Describe(root, tenantId, current ?? []);
            },
            cancellationToken);

        return new AcronisUsageReportProbeResult(
            outcome.Created,
            outcome.Downloaded,
            outcome.Deleted,
            outcome.CreateOutcomeUnknown,
            outcome.Deleted ? null : outcome.ReportId,
            outcome.CreateTook,
            outcome.ReadyAfter,
            outcome.Seen
                .Select(item => $"{Safe(item.Format)}: {Safe(item.Status)}")
                .Distinct()
                .Order(StringComparer.Ordinal)
                .ToArray(),
            shape,
            outcome.Problem,
            outcome.DeleteProblem)
        {
            Findings = findings,
            ReportAfterDelete = outcome.ReportAfterDelete,
            StoredAfterDelete = outcome.StoredAfterDelete
        };
    }

    /// <summary>
    /// Field paths and JSON types with how often each occurs, and for dates
    /// the first and last. Values are never included, and a property name
    /// that does not look like a field name is hidden: it could be a name
    /// or an ID.
    /// </summary>
    public static IReadOnlyList<string> Describe(JsonElement root)
    {
        var fields = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var dates = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);

        Walk(root, "$");

        return fields
            .Select(field =>
                $"{field.Key} x{field.Value}" +
                (dates.TryGetValue(field.Key, out var seen)
                    ? $"  dates {seen.Min}..{seen.Max}, {seen.Count} distinct"
                    : ""))
            .ToArray();

        void Walk(JsonElement element, string path)
        {
            var key = $"{path} ({element.ValueKind})";
            fields[key] = fields.GetValueOrDefault(key) + 1;

            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    Walk(
                        property.Value,
                        $"{path}.{(FieldName().IsMatch(property.Name) ? property.Name : "<key>")}");
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    Walk(item, path + "[]");
                }
            }
            else if (element.ValueKind == JsonValueKind.String
                     && IsoDate().Match(element.GetString()!) is { Success: true } match)
            {
                if (!dates.TryGetValue(key, out var seen))
                {
                    seen = new SortedSet<string>(StringComparer.Ordinal);
                    dates[key] = seen;
                }

                seen.Add(match.Groups[1].Value);
            }
        }
    }

    private static string Safe(string? text) =>
        text is null ? "missing" : FieldName().IsMatch(text) ? text : "<other>";

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,40}\z")]
    private static partial Regex FieldName();

    [GeneratedRegex(@"\A(\d{4}-\d{2}-\d{2})(T[0-9:.]+(Z|[+-][0-9:]+)?)?\z")]
    private static partial Regex IsoDate();
}
