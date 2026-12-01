using SupportToolkit.Modules.UsageReport.Models;

namespace SupportToolkit.Modules.UsageReport.Services;

/// <summary>
/// The answer to one history lookup. History is there only when the status
/// is Read.
/// </summary>
public sealed record UsageHistoryLookup(
    UsageHistoryPeriod Period,
    UsageHistoryStatus Status,
    UsageHistory? History,
    string? Problem);

/// <summary>
/// The usage report an operator is working with, held in memory only:
/// nothing is written anywhere, and a new run or leaving the program
/// discards it. Any interface (console, web page, a later automated run)
/// drives the same session.
///
/// A run that fails leaves no current report, so a stale one is never
/// shown as if it were current. One session belongs to one operator.
///
/// Usage history is looked up only when asked for, one customer at a time,
/// with the systems the report was generated from: a profile switched
/// since then does not change whose history is read. It is discarded with
/// the report.
/// </summary>
public sealed class UsageReportSession
{
    private readonly UsageReportWorkflow _workflow;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly Dictionary<string, UsageHistoryLookup> _lookups = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _historyNotices = [];

    private IUsageHistorySource? _history;
    private bool _lookingUp;

    public UsageReportSession(UsageReportWorkflow workflow, TimeProvider? time = null)
    {
        _workflow = workflow ?? throw new ArgumentNullException(nameof(workflow));
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The last report generated, or null.</summary>
    public Models.UsageReport? CurrentReport { get; private set; }

    /// <summary>
    /// What lookups may have left behind in the backup system. Kept until
    /// the program exits, also when the report is replaced: it still needs
    /// someone to look.
    /// </summary>
    public IReadOnlyList<string> HistoryNotices
    {
        get
        {
            lock (_lock)
            {
                return _historyNotices.ToArray();
            }
        }
    }

    public Task<UsageReportAvailability> GetAvailabilityAsync(
        CancellationToken cancellationToken = default) =>
        _workflow.GetAvailabilityAsync(cancellationToken);

    public async Task<Models.UsageReport> GenerateAsync(
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            CurrentReport = null;
            _history = null;
            _lookups.Clear();
        }

        var result = await _workflow.RunAsync(cancellationToken);

        lock (_lock)
        {
            CurrentReport = result.Report;
            _history = result.History;
        }

        return result.Report;
    }

    /// <summary>
    /// The row is in the current report, has tenants, and its backup system
    /// keeps history that can be read.
    /// </summary>
    public bool CanLookUpHistory(UsageReportRow row)
    {
        ArgumentNullException.ThrowIfNull(row);

        lock (_lock)
        {
            return _history is not null && IsCurrent(row) && row.TenantIds.Count > 0;
        }
    }

    /// <summary>What an operator should know before a lookup, or null.</summary>
    public string? HistoryNote
    {
        get
        {
            lock (_lock)
            {
                return _history?.Note;
            }
        }
    }

    /// <summary>The row's last lookup, or null.</summary>
    public UsageHistoryLookup? GetHistory(UsageReportRow row)
    {
        ArgumentNullException.ThrowIfNull(row);

        lock (_lock)
        {
            return IsCurrent(row) ? _lookups.GetValueOrDefault(Key(row)) : null;
        }
    }

    /// <summary>
    /// Looks up the row's last days. A history already read for the same
    /// period is returned without asking again. Cancellation is a failed
    /// lookup, not an exception, because the source cleans up first. Null
    /// when the row cannot be looked up or another lookup is running.
    /// </summary>
    public async Task<UsageHistoryLookup?> LookUpHistoryAsync(
        UsageReportRow row,
        int days,
        CancellationToken cancellationToken = default,
        Action<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(row);

        var period = UsageHistoryPeriod.Last(days, _time.GetUtcNow());
        IUsageHistorySource source;

        lock (_lock)
        {
            if (_lookingUp || _history is null || !IsCurrent(row) || row.TenantIds.Count == 0)
            {
                return null;
            }

            if (_lookups.GetValueOrDefault(Key(row)) is { Status: UsageHistoryStatus.Read } known
                && known.Period == period)
            {
                return known;
            }

            _lookingUp = true;
            source = _history;
        }

        try
        {
            var lookup = await ReadAsync(source, row, period, progress, cancellationToken);

            lock (_lock)
            {
                // A report generated meanwhile has rows of its own.
                if (IsCurrent(row))
                {
                    _lookups[Key(row)] = lookup;
                }
            }

            return lookup;
        }
        finally
        {
            lock (_lock)
            {
                _lookingUp = false;
            }
        }
    }

    private async Task<UsageHistoryLookup> ReadAsync(
        IUsageHistorySource source,
        UsageReportRow row,
        UsageHistoryPeriod period,
        Action<string>? progress,
        CancellationToken cancellationToken)
    {
        UsageHistoryReading reading;

        try
        {
            reading = await source.ReadAsync(row.TenantIds, period, cancellationToken, progress);
        }
        catch (Exception exception)
        {
            // Sources report failures in the reading. One that throws has
            // not said whether it cleaned up.
            var stopped = exception is OperationCanceledException && cancellationToken.IsCancellationRequested;

            reading = new UsageHistoryReading(
                UsageHistoryStatus.Failed,
                new Dictionary<string, IReadOnlyList<UsageHistoryDay>>(),
                stopped ? "the lookup was stopped" : "the lookup failed unexpectedly",
                ["A usage history lookup ended unexpectedly; whether it left anything in the backup system is unknown."]);
        }

        lock (_lock)
        {
            _historyNotices.AddRange(reading.Notices.Except(_historyNotices).ToArray());
        }

        return new UsageHistoryLookup(
            period,
            reading.Status,
            UsageHistoryBuilder.Build(row.TenantIds, period, reading),
            reading.Problem);
    }

    private bool IsCurrent(UsageReportRow row) =>
        CurrentReport?.Rows.Any(candidate => ReferenceEquals(candidate, row)) == true;

    private static string Key(UsageReportRow row) =>
        string.Join('|', row.TenantIds.Order(StringComparer.OrdinalIgnoreCase));
}
