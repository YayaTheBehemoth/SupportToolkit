using System.Net;
using System.Text.Json;

namespace SupportToolkit.Providers.Acronis.UsageReports;

/// <summary>
/// How one temporary report's life went. ReportId is set only when the
/// report may still exist.
/// </summary>
public sealed record AcronisTemporaryUsageReportOutcome(
    bool Created,
    bool Downloaded,
    bool Deleted,
    bool CreateOutcomeUnknown,
    bool NoHistoryForDates,
    string? ReportId,
    TimeSpan? CreateTook,
    TimeSpan? ReadyAfter,
    IReadOnlyList<AcronisStoredReport> Seen,
    string? Problem,
    string? DeleteProblem,
    string? ReportAfterDelete,
    string? StoredAfterDelete)
{
    /// <summary>
    /// Something may remain in Acronis: an unclear create, a failed delete,
    /// or anything but "gone" when asked afterwards.
    /// </summary>
    public bool MayRemain =>
        CreateOutcomeUnknown
        || (Created
            && (!Deleted
                || ReportAfterDelete != AcronisUsageReportClient.Gone
                || (StoredAfterDelete is not null
                    && StoredAfterDelete != AcronisUsageReportClient.Gone)));
}

/// <summary>
/// The one place a temporary usage report is created, waited for, read and
/// deleted. Whatever happens after the create, cancellation included,
/// deletion is attempted.
/// </summary>
public sealed class AcronisTemporaryUsageReport
{
    /// <summary>The level that gives a customer tenant's own rows.</summary>
    public const string OwnLevel = "accounts";

    /// <summary>Acronis's words when it has no history for the dates.</summary>
    private const string NoHistory = "Usage history is not available";

    /// <summary>Status checks in a row that may fail before giving up.</summary>
    private const int ToleratedCheckFailures = 5;

    private const int DeleteAttempts = 3;

    private static readonly TimeSpan DeleteTimeout = TimeSpan.FromSeconds(90);

    private readonly AcronisUsageReportClient _client;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public AcronisTemporaryUsageReport(
        AcronisUsageReportClient client,
        TimeProvider? time = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _time = time ?? TimeProvider.System;
        _delay = delay ?? Task.Delay;
    }

    /// <summary>
    /// The content is passed to read before the report is deleted, and is
    /// not kept. Failures and cancellation are in the outcome, not thrown,
    /// because what may remain must always reach the caller.
    /// </summary>
    public async Task<AcronisTemporaryUsageReportOutcome> RunAsync(
        string tenantId,
        string level,
        DateOnly start,
        DateOnly end,
        TimeSpan wait,
        Action<JsonElement> read,
        CancellationToken cancellationToken,
        Action<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(read);

        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        var seen = new HashSet<AcronisStoredReport>();
        TimeSpan? createTook = null;
        TimeSpan? readyAfter = null;
        string? id = null;
        string? storedId = null;
        string? reportAfter = null;
        string? storedAfter = null;
        string? problem = null;
        string? deleteProblem = null;
        var createUnknown = false;
        var noHistory = false;
        var downloaded = false;
        var deleted = false;
        var creating = false;

        try
        {
            await _client.SignInAsync(cancellationToken);

            var started = _time.GetTimestamp();

            // Not cancellable once sent: without the answer the report's ID
            // is unknown, and it could not be deleted.
            cancellationToken.ThrowIfCancellationRequested();
            creating = true;
            id = await _client.CreateAsync(tenantId, level, start, end, today, CancellationToken.None);
            createTook = _time.GetElapsedTime(started);

            progress?.Invoke("Waiting for Acronis to generate the report");

            var waiting = _time.GetTimestamp();
            var failures = 0;

            while (true)
            {
                IReadOnlyList<AcronisStoredReport> stored = [];

                try
                {
                    stored = await _client.GetStoredAsync(id, cancellationToken);
                    failures = 0;
                }
                catch (Exception exception)
                    when (IsTransient(exception, cancellationToken) && ++failures < ToleratedCheckFailures)
                {
                    // A busy service: the report is still being made.
                }

                seen.UnionWith(stored);

                if (stored.Count > 0 && stored.All(item => IsFailure(item.Status)))
                {
                    problem = "Acronis could not generate the report";
                    break;
                }

                if (stored.FirstOrDefault(item => item.Status == "saved") is { } ready)
                {
                    storedId = ready.Id;
                    readyAfter = _time.GetElapsedTime(waiting);
                    progress?.Invoke("Reading the report");

                    using var document = await _client.DownloadAsync(id, ready.Id, cancellationToken);
                    read(document.RootElement);
                    downloaded = true;
                    break;
                }

                var waited = _time.GetElapsedTime(waiting);

                if (waited >= wait)
                {
                    problem = "the report was not ready in time";
                    break;
                }

                await _delay(Pause(waited), cancellationToken);
            }
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            problem = Explain(exception, cancellationToken);

            noHistory =
                id is null
                && exception is AcronisUsageReportException { Status: HttpStatusCode.BadRequest }
                && exception.Message.Contains(NoHistory, StringComparison.OrdinalIgnoreCase);

            // A refusal (4xx) means not created. Anything else, once the
            // request may have gone out, is unknown: never "not created".
            createUnknown =
                creating
                && id is null
                && exception is not AcronisUsageReportBlockedException
                && !(exception is AcronisUsageReportException { Status: { } status }
                     && (int)status is >= 400 and < 500 and not 408);
        }
        finally
        {
            if (id is not null)
            {
                progress?.Invoke("Deleting the temporary report");

                using var timeout = new CancellationTokenSource(DeleteTimeout);

                try
                {
                    await DeleteAsync(id, timeout.Token);
                    deleted = true;

                    reportAfter = await _client.CheckGoneAsync(id, null, timeout.Token);

                    if (storedId is not null)
                    {
                        storedAfter = await _client.CheckGoneAsync(id, storedId, timeout.Token);
                    }
                }
                catch (Exception exception) when (IsExpected(exception))
                {
                    deleteProblem = Explain(exception, timeout.Token);
                }
            }
        }

        return new AcronisTemporaryUsageReportOutcome(
            id is not null,
            downloaded,
            deleted,
            createUnknown,
            noHistory,
            deleted && reportAfter == AcronisUsageReportClient.Gone
                    && storedAfter is null or AcronisUsageReportClient.Gone
                ? null
                : id,
            createTook,
            readyAfter,
            seen.ToArray(),
            problem,
            deleteProblem,
            reportAfter,
            storedAfter);
    }

    /// <summary>
    /// Tries again when the service is busy. A failed attempt may still
    /// have deleted the report, so "gone" counts.
    /// </summary>
    private async Task DeleteAsync(string id, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await _client.DeleteAsync(id, cancellationToken);
                return;
            }
            catch (Exception exception)
                when (attempt < DeleteAttempts && IsTransient(exception, cancellationToken))
            {
                await _delay(TimeSpan.FromSeconds(3), cancellationToken);

                if (await _client.CheckGoneAsync(id, null, cancellationToken) == AcronisUsageReportClient.Gone)
                {
                    return;
                }
            }
        }
    }

    /// <summary>Often at first, then less: a busy service is not helped by asking.</summary>
    private static TimeSpan Pause(TimeSpan waited) =>
        TimeSpan.FromSeconds(waited.TotalMinutes switch
        {
            < 2 => 5,
            < 10 => 15,
            _ => 30
        });

    /// <summary>
    /// Acronis documents only "saved". Anything that says it failed ends
    /// the wait; any other status is waited on.
    /// </summary>
    private static bool IsFailure(string? status) =>
        status is not null
        && (status.Contains("fail", StringComparison.OrdinalIgnoreCase)
            || status.Contains("error", StringComparison.OrdinalIgnoreCase));

    /// <summary>Too busy, a server fault, or no answer in time.</summary>
    private static bool IsTransient(Exception exception, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested
        && exception switch
        {
            AcronisUsageReportException { Status: { } status } => (int)status is 408 or 429 or >= 500,
            HttpRequestException or OperationCanceledException => true,
            _ => false
        };

    private static bool IsExpected(Exception exception) =>
        exception is AcronisUsageReportException
            or HttpRequestException
            or InvalidOperationException
            or OperationCanceledException;

    private static string Explain(Exception exception, CancellationToken token) =>
        exception switch
        {
            AcronisUsageReportException => exception.Message,
            OperationCanceledException =>
                token.IsCancellationRequested ? "stopped or out of time" : "a request timed out",
            AcronisUsageReportBlockedException => "the request was refused before it was sent",
            _ => "the request could not be completed"
        };
}
