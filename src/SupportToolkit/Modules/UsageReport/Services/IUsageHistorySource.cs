using SupportToolkit.Modules.UsageReport.Models;

namespace SupportToolkit.Modules.UsageReport.Services;

/// <summary>
/// A backup system's past usage, read when asked for and kept nowhere. A
/// lookup can take minutes. Whatever a system must create to answer, it
/// removes again, or says in the notices that it could not.
/// </summary>
public interface IUsageHistorySource
{
    Task<UsageHistoryReading> ReadAsync(
        IReadOnlyCollection<string> tenantIds,
        UsageHistoryPeriod period,
        CancellationToken cancellationToken = default);
}
