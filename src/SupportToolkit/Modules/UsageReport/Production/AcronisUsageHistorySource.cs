using System.Globalization;
using System.Text.Json;
using SupportToolkit.Core.Configuration;
using SupportToolkit.Modules.UsageReport.Models;
using SupportToolkit.Modules.UsageReport.Services;
using SupportToolkit.Providers.Acronis.Transport;
using SupportToolkit.Providers.Acronis.UsageReports;

namespace SupportToolkit.Modules.UsageReport.Production;

/// <summary>
/// The item names behind the report's three figures in an Acronis usage
/// report (per-workload edition), confirmed in production on November 30,
/// 2026: each was the only one matching the current figure, and total =
/// backup + Microsoft 365 to the byte on every day.
/// </summary>
public static class AcronisHistoryMetrics
{
    public const string Edition = "pw_base_";
    public const string Total = Edition + "storage_total";
    public const string Backup = Edition + "storage";
    public const string Microsoft365 = Edition + "c2c_storage";

    /// <summary>
    /// Storage that looks like one of the three under another edition.
    /// Local storage is not in any of the figures.
    /// </summary>
    public static bool IsOtherEdition(string metric) =>
        !metric.StartsWith(Edition, StringComparison.Ordinal)
        && !metric.StartsWith("local_", StringComparison.Ordinal)
        && (metric.EndsWith("storage_total", StringComparison.Ordinal)
            || metric.EndsWith("total_storage", StringComparison.Ordinal)
            || metric.EndsWith("c2c_storage", StringComparison.Ordinal)
            || metric.EndsWith("_base_storage", StringComparison.Ordinal));
}

/// <summary>
/// Turns a daily Acronis usage report into days. Only the asked tenant's
/// own rows count: the report also holds its units, whose storage is part
/// of the tenant's. Anything missing or contradictory makes the day
/// unknown with the reason, never zero.
/// </summary>
public static class AcronisUsageHistoryReader
{
    private sealed record Row(
        string Metric,
        DateOnly Day,
        string? Unit,
        decimal? Absolute,
        decimal? Effective,
        string Part);

    public static IReadOnlyList<UsageHistoryDay> Read(
        JsonElement root,
        string tenantId,
        UsageHistoryPeriod period)
    {
        ArgumentNullException.ThrowIfNull(period);

        if (Child(root, "tenants") is not { ValueKind: JsonValueKind.Array } items)
        {
            throw new AcronisUsageReportException("read", null, "no rows");
        }

        var byDay = items.EnumerateArray()
            .Where(item => string.Equals(
                Text(Child(item, "tenant"), "id"),
                tenantId,
                StringComparison.OrdinalIgnoreCase))
            .Select(ReadRow)
            .OfType<Row>()
            .ToLookup(row => row.Day);

        return period.EachDay()
            .Where(byDay.Contains)
            .Select(day => ReadDay(day, byDay[day].ToArray()))
            .ToArray();
    }

    private static UsageHistoryDay ReadDay(DateOnly day, Row[] rows)
    {
        if (rows.Any(row => AcronisHistoryMetrics.IsOtherEdition(row.Metric)
                            && row is not { Absolute: 0m, Effective: 0m }))
        {
            return Unknown("storage on another Acronis edition, which is not supported yet");
        }

        var total = Measure(rows, AcronisHistoryMetrics.Total);
        var backup = Measure(rows, AcronisHistoryMetrics.Backup);
        var microsoft365 = Measure(rows, AcronisHistoryMetrics.Microsoft365);

        // Without the total, its parts cannot be checked.
        if (!total.IsKnown)
        {
            return Unknown(total.Problem!);
        }

        // A part that was not reported must then be nothing, or the sum
        // fails. A part that was reported but unusable proves nothing.
        var unusable = new[] { backup, microsoft365 }
            .FirstOrDefault(part => !part.IsKnown && !part.NotReported);

        if (unusable is not null)
        {
            return Unknown(unusable.Problem!);
        }

        return total.Bytes == (backup.Bytes ?? 0m) + (microsoft365.Bytes ?? 0m)
            ? new UsageHistoryDay(day, total, backup, microsoft365)
            : Unknown("total is not backup plus Microsoft 365");

        UsageHistoryDay Unknown(string reason)
        {
            var unknown = UsageMeasurement.Unknown(reason);

            return new UsageHistoryDay(day, unknown, unknown, unknown);
        }
    }

    private static UsageMeasurement Measure(Row[] rows, string metric)
    {
        var own = rows.Where(row => row.Metric == metric).ToArray();

        if (own.Length == 0)
        {
            return UsageMeasurement.NothingReported($"{metric} not reported");
        }

        if (own.Any(row => row.Absolute is null || row.Effective is null))
        {
            return UsageMeasurement.Unknown($"a {metric} value is missing");
        }

        if (own.Any(row => row.Absolute < 0m))
        {
            return UsageMeasurement.Unknown($"a {metric} value is negative");
        }

        if (own.Any(row => row.Unit != "bytes"))
        {
            return UsageMeasurement.Unknown($"{metric} is not in bytes");
        }

        if (own.Any(row => row.Absolute != row.Effective))
        {
            return UsageMeasurement.Unknown($"{metric}: absolute and effective usage differ");
        }

        // One row per edition, application and storage location.
        return own.Select(row => row.Part).Distinct(StringComparer.Ordinal).Count() == own.Length
            ? new UsageMeasurement(own.Sum(row => row.Absolute!.Value), null)
            : UsageMeasurement.Unknown($"{metric} is reported more than once");
    }

    /// <summary>
    /// Null for rows that cannot matter (other metrics). A storage row
    /// without a readable day fails the reading: it could belong to any day.
    /// </summary>
    private static Row? ReadRow(JsonElement item)
    {
        var metric = Text(item, "name")
            ?? throw new AcronisUsageReportException("read", null, "a row has no metric");

        if (metric is not (AcronisHistoryMetrics.Total
                or AcronisHistoryMetrics.Backup
                or AcronisHistoryMetrics.Microsoft365)
            && !AcronisHistoryMetrics.IsOtherEdition(metric))
        {
            return null;
        }

        var infra = Child(item, "infra");
        var usage = Child(item, "usage");

        return new Row(
            metric,
            Day(Child(item, "date"))
                ?? throw new AcronisUsageReportException("read", null, "a row has no readable day"),
            Text(item, "measurement_unit"),
            Number(Child(Child(usage, "absolute"), "total")),
            Number(Child(Child(usage, "effective"), "total")),
            JsonSerializer.Serialize(
                new[]
                {
                    Text(item, "edition"),
                    Text(Child(item, "application"), "id"),
                    Text(infra, "id")
                }));
    }

    /// <summary>Unix seconds, UTC.</summary>
    private static DateOnly? Day(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var seconds)
        && seconds is > 946_684_800 and < 4_102_444_800
            ? DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime)
            : null;

    private static decimal? Number(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)
            ? number
            : null;

    private static JsonElement Child(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value
            : default;

    private static string? Text(JsonElement element, string name) =>
        Child(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}

/// <summary>
/// Acronis's usage history: one temporary usage report per tenant, created,
/// read and deleted, one tenant after another. The first tenant that fails
/// ends the lookup, because a customer's usage needs all of them.
/// </summary>
public sealed class AcronisUsageHistorySource : IUsageHistorySource
{
    /// <summary>
    /// Seen in production: 21 to 185 seconds on an ordinary day, and over
    /// ten minutes without a result on the first of a month.
    /// </summary>
    private static readonly TimeSpan Wait = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Acronis says it processes many reports, its own billing included, in
    /// the first days of a month.
    /// </summary>
    private const int BusyUntilDay = 3;

    private readonly AcronisOptions _options;
    private readonly Func<AcronisOptions, HttpClient> _transport;
    private readonly TimeProvider? _time;
    private readonly Func<TimeSpan, CancellationToken, Task>? _delay;

    public AcronisUsageHistorySource(
        AcronisOptions options,
        Func<AcronisOptions, HttpClient>? transport = null,
        TimeProvider? time = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _transport = transport ?? (acronis => AcronisUsageReportHttpPipeline.Create(acronis));
        _time = time;
        _delay = delay;
    }

    public string Note =>
        "This creates a temporary usage report in Acronis, reads it and deletes it again. " +
        "Nothing is emailed. It often takes a few minutes, and at most " +
        $"{Wait.TotalMinutes:0} for each tenant." +
        ((_time ?? TimeProvider.System).GetUtcNow().Day <= BusyUntilDay
            ? " Acronis is busiest in the first days of a month, so expect a longer wait today."
            : "");

    /// <summary>
    /// With the profile's Acronis connection (decided November 30, 2026).
    /// The report transport limits what it can be used for here.
    /// </summary>
    public static async Task<IUsageHistorySource> CreateAsync(
        SupportToolkitConfigurationResolver resolver,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resolver);

        var connection = await resolver.GetAcronisConnectionAsync(cancellationToken);

        return new AcronisUsageHistorySource(
            AcronisOptions.Create(
                connection.DatacenterUrl,
                connection.ClientId,
                connection.ClientSecret));
    }

    public async Task<UsageHistoryReading> ReadAsync(
        IReadOnlyCollection<string> tenantIds,
        UsageHistoryPeriod period,
        CancellationToken cancellationToken = default,
        Action<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(tenantIds);
        ArgumentNullException.ThrowIfNull(period);

        var notices = new List<string>();
        var byTenant = new Dictionary<string, IReadOnlyList<UsageHistoryDay>>(StringComparer.OrdinalIgnoreCase);
        var tenants = tenantIds.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        if (tenants.Length == 0 || !tenants.All(tenant => Guid.TryParseExact(tenant, "D", out _)))
        {
            return Result(UsageHistoryStatus.Failed, "no valid Acronis tenant to look up");
        }

        using var http = _transport(_options);

        var report = new AcronisTemporaryUsageReport(
            new AcronisUsageReportClient(http, _options, _time),
            _time,
            _delay);

        foreach (var (tenant, index) in tenants.Select((tenant, index) => (tenant, index)))
        {
            var which = tenants.Length == 1 ? "" : $" (tenant {index + 1} of {tenants.Length})";

            progress?.Invoke("Asking Acronis for the report" + which);

            var outcome = await report.RunAsync(
                tenant,
                AcronisTemporaryUsageReport.OwnLevel,
                period.Start,
                period.End,
                Wait,
                root => byTenant[tenant] = AcronisUsageHistoryReader.Read(root, tenant, period),
                cancellationToken,
                step => progress?.Invoke(step + which));

            if (outcome.MayRemain)
            {
                notices.Add(
                    outcome.ReportId is { } id
                        ? $"The temporary usage report {id} may still exist in Acronis."
                        : "A temporary usage report may exist in Acronis: whether it was created is unknown.");
            }

            if (outcome.NoHistoryForDates)
            {
                return Result(
                    UsageHistoryStatus.NoHistoryForPeriod,
                    "Acronis has no usage history for the period from " +
                    period.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) +
                    "; try a later start.");
            }

            if (!outcome.Downloaded)
            {
                return Result(UsageHistoryStatus.Failed, outcome.Problem ?? "the report could not be read");
            }
        }

        return Result(UsageHistoryStatus.Read, null);

        UsageHistoryReading Result(UsageHistoryStatus status, string? problem) =>
            new(
                status,
                status == UsageHistoryStatus.Read
                    ? byTenant
                    : new Dictionary<string, IReadOnlyList<UsageHistoryDay>>(),
                problem,
                notices.ToArray());
    }
}
