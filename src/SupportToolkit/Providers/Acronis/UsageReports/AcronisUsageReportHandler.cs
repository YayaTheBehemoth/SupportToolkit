using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SupportToolkit.Providers.Acronis.UsageReports;

/// <summary>Refused by the transport: the request was never sent.</summary>
public sealed class AcronisUsageReportBlockedException(string message)
    : InvalidOperationException(message);

/// <summary>
/// The write boundary for temporary Acronis usage reports: the only Acronis
/// transport that may write, and only this.
///
/// Allowed: the token request, creating a report that runs once, is saved
/// and emails nobody, and reading or deleting a report this same handler
/// saw being created. Everything else is refused before it is sent, so no
/// report made by a person can be read, changed or deleted through it.
/// </summary>
public sealed partial class AcronisUsageReportHandler : DelegatingHandler
{
    private const string Reports = "/api/2/reports";

    private readonly Uri _origin;
    private readonly HashSet<string> _own = new(StringComparer.Ordinal);

    public AcronisUsageReportHandler(string datacenterUrl, HttpMessageHandler innerHandler)
        : base(innerHandler)
    {
        _origin = new Uri(datacenterUrl.TrimEnd('/') + "/", UriKind.Absolute);

        if (_origin.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("The Acronis usage report transport requires HTTPS.");
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var creating = await ValidateAsync(request, cancellationToken);
        var response = await base.SendAsync(request, cancellationToken);

        if (creating && response.IsSuccessStatusCode)
        {
            // Buffered, so the caller can read the same content again. Not
            // cancellable: the report exists now, and its ID is needed to
            // delete it.
            await response.Content.LoadIntoBufferAsync(CancellationToken.None);

            if (TryReadId(await response.Content.ReadAsStringAsync(CancellationToken.None)) is { } id)
            {
                _own.Add(id);
            }
        }

        return response;
    }

    /// <summary>The report's ID, when the answer has one safe to put in a path.</summary>
    public static string? TryReadId(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);

            return document.RootElement.ValueKind == JsonValueKind.Object
                   && Text(document.RootElement, "id") is { } id
                   && IdPattern().IsMatch(id)
                ? id
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<bool> ValidateAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var uri = request.RequestUri
            ?? throw new InvalidOperationException("The Acronis request has no URI.");

        if (uri.Scheme != Uri.UriSchemeHttps
            || !string.Equals(uri.Host, _origin.Host, StringComparison.OrdinalIgnoreCase)
            || uri.Port != _origin.Port
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw Blocked("unexpected origin");
        }

        var path = uri.AbsolutePath;

        if (request.Method == HttpMethod.Post && uri.Query.Length == 0)
        {
            if (path == "/api/2/idp/token")
            {
                return false;
            }

            if (path == Reports
                && request.Content is not null
                && IsTemporaryReport(await request.Content.ReadAsStringAsync(cancellationToken)))
            {
                return true;
            }
        }

        if (request.Content is null && path.StartsWith(Reports + "/", StringComparison.Ordinal))
        {
            var parts = path[(Reports.Length + 1)..].Split('/');
            var own = _own.Contains(parts[0]);

            if (own
                && request.Method == HttpMethod.Get
                && uri.Query.Length == 0
                && (parts.Length == 1
                    || (parts.Length == 2 && parts[1] == "stored")
                    || (parts.Length == 3 && parts[1] == "stored" && IdPattern().IsMatch(parts[2]))))
            {
                return false;
            }

            if (own
                && request.Method == HttpMethod.Delete
                && parts.Length == 1
                && VersionQuery().IsMatch(uri.Query))
            {
                return false;
            }
        }

        throw Blocked("not part of the temporary usage report allowlist");

        AcronisUsageReportBlockedException Blocked(string reason) =>
            new($"Blocked Acronis {request.Method.Method} request: {reason}.");
    }

    /// <summary>
    /// Runs once, saved, no recipients, daily usage of one tenant. Only the
    /// properties named here may occur, so nothing can be slipped past.
    /// </summary>
    private static bool IsTemporaryReport(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            return HasOnly(root, "parameters", "schedule", "generation_date", "result_action")
                && Text(root, "result_action") == "save"
                && DateOnly.TryParseExact(
                    Text(root, "generation_date"),
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out _)
                && root.TryGetProperty("schedule", out var schedule)
                && HasOnly(schedule, "type")
                && Text(schedule, "type") == "once"
                && root.TryGetProperty("parameters", out var parameters)
                && HasOnly(parameters, "kind", "tenant_id", "level", "period", "formats", "hide_zero_usage")
                && Text(parameters, "kind") == "usage_daily"
                && Guid.TryParse(Text(parameters, "tenant_id"), out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasOnly(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var found = element.EnumerateObject().Select(property => property.Name).ToArray();

        return found.All(name => names.Contains(name))
            && found.Distinct().Count() == found.Length;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    [GeneratedRegex(@"\A[A-Za-z0-9-]{1,64}\z")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"\A\?version=[0-9]{1,18}\z")]
    private static partial Regex VersionQuery();
}
