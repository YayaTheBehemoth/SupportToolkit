namespace SupportToolkit.Modules.UsageReport.Models;

/// <summary>The days a history is asked for, both included.</summary>
public sealed record UsageHistoryPeriod
{
    public const int DefaultDays = 90;

    public UsageHistoryPeriod(DateOnly start, DateOnly end)
    {
        if (end < start)
        {
            throw new ArgumentException("The period ends before it starts.", nameof(end));
        }

        Start = start;
        End = end;
    }

    public DateOnly Start { get; }

    public DateOnly End { get; }

    public int Days => End.DayNumber - Start.DayNumber + 1;

    /// <summary>
    /// The last days up to and including yesterday (UTC): today has no
    /// finished reading yet.
    /// </summary>
    public static UsageHistoryPeriod Last(int days, DateTimeOffset now)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);

        var yesterday = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-1);

        return new UsageHistoryPeriod(yesterday.AddDays(1 - days), yesterday);
    }

    public IEnumerable<DateOnly> EachDay() =>
        Enumerable.Range(0, Days).Select(offset => Start.AddDays(offset));
}

/// <summary>
/// One tenant's storage on one day, as the backup system recorded it. A
/// figure that cannot be trusted, such as one whose metric changed, is
/// unknown with the reason, never zero.
/// </summary>
public sealed record UsageHistoryDay(
    DateOnly Day,
    UsageMeasurement Total,
    UsageMeasurement Backup,
    UsageMeasurement Microsoft365);

public enum UsageHistoryStatus
{
    /// <summary>The backup system answered; days may still be unknown.</summary>
    Read,

    /// <summary>The backup system has no history for these dates.</summary>
    NoHistoryForPeriod,

    /// <summary>The backup system keeps no history that can be read.</summary>
    NotSupported,

    /// <summary>The lookup failed; nothing is known.</summary>
    Failed
}

/// <summary>
/// What a lookup for several tenants gave. Notices are always shown, also
/// on failure: something may have been left behind in the backup system.
/// </summary>
public sealed record UsageHistoryReading(
    UsageHistoryStatus Status,
    IReadOnlyDictionary<string, IReadOnlyList<UsageHistoryDay>> ByTenant,
    string? Problem,
    IReadOnlyList<string> Notices);

/// <summary>A figure on a day.</summary>
public sealed record UsageHistoryPoint(DateOnly Day, decimal Bytes);

/// <summary>The fall from one day to the next, as a positive number.</summary>
public sealed record UsageHistoryDrop(DateOnly From, DateOnly To, decimal Bytes);

/// <summary>
/// One figure over the period. Storage is a level, so days are never added
/// together.
///
/// First and Last are the first and last known days, which are the
/// period's own first and last day only when CoversEnds. Average, peak and
/// drop describe the known days; with unknown days the real peak or drop
/// may be larger. LargestDrop compares neighbouring days only, so a fall
/// across a gap is never called a one-day drop.
/// </summary>
public sealed record UsageHistoryFigure(
    int KnownDays,
    int UnknownDays,
    UsageHistoryPoint? First,
    UsageHistoryPoint? Last,
    bool CoversEnds,
    decimal? AverageBytes,
    UsageHistoryPoint? Peak,
    UsageHistoryDrop? LargestDrop,
    IReadOnlyList<string> Problems)
{
    /// <summary>
    /// Last minus first known day; negative is a fall. Null with fewer than
    /// two known days.
    /// </summary>
    public decimal? ChangeBytes =>
        First is not null && Last is not null && First.Day != Last.Day
            ? Last.Bytes - First.Bytes
            : null;

    public bool IsComplete => KnownDays > 0 && UnknownDays == 0;
}

/// <summary>A customer's usage over a period: every day, and the summary.</summary>
public sealed record UsageHistory(
    UsageHistoryPeriod Period,
    IReadOnlyList<UsageHistoryDay> Days,
    UsageHistoryFigure Total,
    UsageHistoryFigure Backup,
    UsageHistoryFigure Microsoft365);
