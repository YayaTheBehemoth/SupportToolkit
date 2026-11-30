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
/// Runs one temporary usage report through its whole life. Whatever
/// happens after the create, cancellation included, deletion is attempted.
/// </summary>
public sealed partial class AcronisUsageReportProbe
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DeleteTimeout = TimeSpan.FromSeconds(90);

    private readonly AcronisUsageReportClient _client;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public AcronisUsageReportProbe(
        AcronisUsageReportClient client,
        TimeProvider? time = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _time = time ?? TimeProvider.System;
        _delay = delay ?? Task.Delay;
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
        var statuses = new SortedSet<string>(StringComparer.Ordinal);
        IReadOnlyList<string> shape = [];
        IReadOnlyList<string> findings = [];
        TimeSpan? createTook = null;
        TimeSpan? readyAfter = null;
        string? id = null;
        string? storedId = null;
        string? reportAfter = null;
        string? storedAfter = null;
        string? problem = null;
        string? deleteProblem = null;
        var createUnknown = false;
        var downloaded = false;
        var deleted = false;
        var signedIn = false;

        try
        {
            await _client.SignInAsync(cancellationToken);
            signedIn = true;

            var started = _time.GetTimestamp();

            id = await _client.CreateAsync(
                tenantId,
                level,
                today.AddDays(-days - ago),
                today.AddDays(-1 - ago),
                today,
                cancellationToken);

            createTook = _time.GetElapsedTime(started);

            var waiting = _time.GetTimestamp();

            while (true)
            {
                var stored = await _client.GetStoredAsync(id, cancellationToken);

                foreach (var item in stored)
                {
                    statuses.Add($"{Safe(item.Format)}: {Safe(item.Status)}");
                }

                if (stored.FirstOrDefault(item => item.Status == "saved") is { } ready)
                {
                    storedId = ready.Id;
                    readyAfter = _time.GetElapsedTime(waiting);

                    using var document = await _client.DownloadAsync(id, ready.Id, cancellationToken);
                    shape = Describe(document.RootElement);
                    findings = AcronisUsageReportFindings.Describe(
                        document.RootElement,
                        tenantId,
                        current ?? []);
                    downloaded = true;
                    break;
                }

                if (_time.GetElapsedTime(waiting) >= wait)
                {
                    problem = "the report was not ready in time";
                    break;
                }

                await _delay(Poll, cancellationToken);
            }
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            problem = Explain(exception, cancellationToken);

            // A refusal (4xx) means not created. Anything else, once the
            // request may have gone out, is unknown: never "not created".
            createUnknown =
                signedIn
                && id is null
                && exception is not AcronisUsageReportBlockedException
                && !(exception is AcronisUsageReportException { Status: { } status }
                     && (int)status is >= 400 and < 500 and not 408);
        }
        finally
        {
            if (id is not null)
            {
                using var timeout = new CancellationTokenSource(DeleteTimeout);

                try
                {
                    await _client.DeleteAsync(id, timeout.Token);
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

        return new AcronisUsageReportProbeResult(
            id is not null,
            downloaded,
            deleted,
            createUnknown,
            deleted ? null : id,
            createTook,
            readyAfter,
            statuses.ToArray(),
            shape,
            problem,
            deleteProblem)
        {
            Findings = findings,
            ReportAfterDelete = reportAfter,
            StoredAfterDelete = storedAfter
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

    private static string Safe(string? text) =>
        text is null ? "missing" : FieldName().IsMatch(text) ? text : "<other>";

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,40}\z")]
    private static partial Regex FieldName();

    [GeneratedRegex(@"\A(\d{4}-\d{2}-\d{2})(T[0-9:.]+(Z|[+-][0-9:]+)?)?\z")]
    private static partial Regex IsoDate();
}
