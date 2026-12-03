using SupportToolkit.Modules.UsageReport.Models;
using SupportToolkit.Modules.UsageReport.Services;
using SupportToolkit.Core.Units;

namespace SupportToolkit.Modules.UsageReport.Fixtures;

/// <summary>
/// Synthetic history for fixture mode, after a short wait like a real
/// lookup's: growth, then a sharp fall a third of the period before its
/// end, with one day missing. Entirely fictional; not the report's figures.
/// </summary>
public sealed class FixtureUsageHistorySource(Func<TimeSpan, CancellationToken, Task>? delay = null)
    : IUsageHistorySource
{
    public string Note => "Synthetic history; no external system is contacted.";

    public async Task<UsageHistoryReading> ReadAsync(
        IReadOnlyCollection<string> tenantIds,
        UsageHistoryPeriod period,
        CancellationToken cancellationToken = default,
        Action<string>? progress = null)
    {
        progress?.Invoke("Waiting for the synthetic history");

        try
        {
            await (delay ?? Task.Delay)(TimeSpan.FromSeconds(4), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new UsageHistoryReading(
                UsageHistoryStatus.Failed,
                new Dictionary<string, IReadOnlyList<UsageHistoryDay>>(),
                "stopped or out of time",
                []);
        }

        var fall = period.Days - (period.Days / 3);

        var days = period.EachDay()
            .Select((day, index) => (Day: day, Index: index))
            .Where(item => period.Days < 10 || item.Index != period.Days / 4)
            .Select(item =>
            {
                var backup = (item.Index < fall ? 400m + item.Index : 150m) * StorageUnits.BytesPerGib;
                var microsoft365 = (200m + (item.Index / 10)) * StorageUnits.BytesPerGib;

                return new UsageHistoryDay(
                    item.Day,
                    new UsageMeasurement(backup + microsoft365, null),
                    new UsageMeasurement(backup, null),
                    new UsageMeasurement(microsoft365, null));
            })
            .ToArray();

        return new UsageHistoryReading(
            UsageHistoryStatus.Read,
            tenantIds
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(tenant => tenant, _ => (IReadOnlyList<UsageHistoryDay>)days),
            null,
            []);
    }
}
