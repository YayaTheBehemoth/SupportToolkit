using SupportToolkit.Modules.UsageReport.Models;

namespace SupportToolkit.Modules.UsageReport.Services;

/// <summary>
/// Adds a customer's tenants together day by day and summarizes each
/// figure. A day any tenant lacks, or states twice, is unknown for the
/// customer: a partial sum would look like a drop.
/// </summary>
public static class UsageHistoryBuilder
{
    /// <summary>Null when the lookup gave no history to build from.</summary>
    public static UsageHistory? Build(
        IReadOnlyCollection<string> tenantIds,
        UsageHistoryPeriod period,
        UsageHistoryReading reading)
    {
        ArgumentNullException.ThrowIfNull(tenantIds);
        ArgumentNullException.ThrowIfNull(period);
        ArgumentNullException.ThrowIfNull(reading);

        var tenants = tenantIds.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        if (reading.Status != UsageHistoryStatus.Read || tenants.Length == 0)
        {
            return null;
        }

        var byTenant = new Dictionary<string, IReadOnlyList<UsageHistoryDay>>(
            reading.ByTenant,
            StringComparer.OrdinalIgnoreCase);

        var readings = tenants
            .Select(tenant => byTenant.GetValueOrDefault(tenant, []).ToLookup(day => day.Day))
            .ToArray();

        var days = period.EachDay()
            .Select(day =>
            {
                var parts = readings.Select(tenant => DayOf(tenant[day].ToArray(), day)).ToArray();

                return new UsageHistoryDay(
                    day,
                    UsageMeasurement.Sum(parts.Select(part => Checked(part.Total)).ToArray()),
                    UsageMeasurement.Sum(parts.Select(part => Checked(part.Backup)).ToArray()),
                    UsageMeasurement.Sum(parts.Select(part => Checked(part.Microsoft365)).ToArray()));
            })
            .ToArray();

        return new UsageHistory(
            period,
            days,
            Summarize(days, day => day.Total),
            Summarize(days, day => day.Backup),
            Summarize(days, day => day.Microsoft365));
    }

    private static UsageHistoryDay DayOf(UsageHistoryDay[] found, DateOnly day)
    {
        if (found.Length == 1)
        {
            return found[0];
        }

        var unknown = found.Length == 0
            ? UsageMeasurement.NothingReported("no usage recorded for the day")
            : UsageMeasurement.Unknown("usage recorded more than once for the day");

        return new UsageHistoryDay(day, unknown, unknown, unknown);
    }

    private static UsageMeasurement Checked(UsageMeasurement measurement) =>
        measurement.Bytes is < 0m
            ? UsageMeasurement.Unknown("negative usage recorded")
            : measurement;

    private static UsageHistoryFigure Summarize(
        IReadOnlyList<UsageHistoryDay> days,
        Func<UsageHistoryDay, UsageMeasurement> figure)
    {
        var known = days
            .Where(day => figure(day).IsKnown)
            .Select(day => new UsageHistoryPoint(day.Day, figure(day).Bytes!.Value))
            .ToArray();

        // The earliest of equally large drops and peaks.
        var drop = known
            .Zip(known.Skip(1))
            .Where(pair => pair.First.Day.AddDays(1) == pair.Second.Day
                && pair.Second.Bytes < pair.First.Bytes)
            .Select(pair => new UsageHistoryDrop(
                pair.First.Day,
                pair.Second.Day,
                pair.First.Bytes - pair.Second.Bytes))
            .MaxBy(candidate => candidate.Bytes);

        return new UsageHistoryFigure(
            known.Length,
            days.Count - known.Length,
            known.FirstOrDefault(),
            known.LastOrDefault(),
            figure(days[0]).IsKnown && figure(days[^1]).IsKnown,
            known.Length == 0 ? null : known.Sum(point => point.Bytes) / known.Length,
            known.MaxBy(point => point.Bytes),
            drop,
            days.Select(figure)
                .Where(measurement => !measurement.IsKnown)
                .Select(measurement => measurement.Problem ?? "unknown")
                .Distinct(StringComparer.Ordinal)
                .ToArray());
    }
}
