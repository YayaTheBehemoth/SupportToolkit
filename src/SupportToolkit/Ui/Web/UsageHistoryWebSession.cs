using SupportToolkit.Modules.UsageReport.Models;
using SupportToolkit.Modules.UsageReport.Services;

namespace SupportToolkit.Ui.Web;

/// <summary>
/// Runs one usage history lookup at a time for the web UI, only when the
/// operator asks for it. Like a report run, it belongs to this object and
/// not to a browser tab. The rules are in UsageReportSession.
/// </summary>
public sealed class UsageHistoryWebSession
{
    private readonly UsageReportSession _report;
    private readonly TimeProvider _time;
    private readonly object _lock = new();

    private CancellationTokenSource? _cancellation;
    private Task _running = Task.CompletedTask;
    private long _started;
    private bool _closed;

    public UsageHistoryWebSession(UsageReportSession report, TimeProvider? time = null)
    {
        _report = report ?? throw new ArgumentNullException(nameof(report));
        _time = time ?? TimeProvider.System;
    }

    public event Action? Changed;

    /// <summary>What lookups may have left in the backup system.</summary>
    public IReadOnlyList<string> Notices => _report.HistoryNotices;

    /// <summary>The row being looked up, or null when none is.</summary>
    public UsageReportRow? Row { get; private set; }

    /// <summary>Cancel was asked for and the lookup is still cleaning up.</summary>
    public bool IsStopping { get; private set; }

    /// <summary>What the lookup is doing, or null.</summary>
    public string? Step { get; private set; }

    public TimeSpan Elapsed
    {
        get
        {
            lock (_lock)
            {
                return Row is null ? TimeSpan.Zero : _time.GetElapsedTime(_started);
            }
        }
    }

    /// <summary>
    /// Starts a lookup. False when one is running, the program is closing,
    /// or the row cannot be looked up.
    /// </summary>
    public bool Start(UsageReportRow row, int days)
    {
        ArgumentNullException.ThrowIfNull(row);

        lock (_lock)
        {
            if (_closed || Row is not null || !_report.CanLookUpHistory(row))
            {
                return false;
            }

            Row = row;
            IsStopping = false;
            Step = null;
            _started = _time.GetTimestamp();
            _cancellation = new CancellationTokenSource();

            var token = _cancellation.Token;

            _running = Task.Run(() => RunAsync(row, days, token));
        }

        Changed?.Invoke();

        return true;
    }

    public void Cancel()
    {
        lock (_lock)
        {
            if (Row is null)
            {
                return;
            }

            IsStopping = true;
            _cancellation?.Cancel();
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// For the program's end: starts no more lookups, stops a running one
    /// and waits until it has cleaned up. False when it had not in time.
    /// </summary>
    public async Task<bool> CloseAsync(TimeSpan patience)
    {
        Task running;

        lock (_lock)
        {
            _closed = true;
            running = _running;
        }

        Cancel();

        try
        {
            await running.WaitAsync(patience, _time);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private void Report(string step)
    {
        Step = step;
        Changed?.Invoke();
    }

    private async Task RunAsync(UsageReportRow row, int days, CancellationToken cancellationToken)
    {
        try
        {
            await _report.LookUpHistoryAsync(row, days, cancellationToken, Report);
        }
        finally
        {
            lock (_lock)
            {
                Row = null;
                IsStopping = false;
                _cancellation?.Dispose();
                _cancellation = null;
            }

            Changed?.Invoke();
        }
    }
}
