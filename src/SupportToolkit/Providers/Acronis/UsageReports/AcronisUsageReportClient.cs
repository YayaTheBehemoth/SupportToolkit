using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SupportToolkit.Providers.Acronis.Transport;
using SupportToolkit.Providers.Acronis.Transport.Dtos;

namespace SupportToolkit.Providers.Acronis.UsageReports;

/// <summary>
/// A refused or unusable answer. Carries the step and HTTP status, never
/// the body, which may hold customer data.
/// </summary>
public sealed class AcronisUsageReportException(
    string step,
    HttpStatusCode? status,
    string? detail = null)
    : Exception(
        $"{step}: " +
        (status is { } code ? $"HTTP {(int)code}" : "unusable answer") +
        (detail is null ? "" : $" ({detail})"))
{
    public HttpStatusCode? Status { get; } = status;
}

public sealed record AcronisStoredReport(string Id, string? Status, string? Format);

/// <summary>Creates, reads and deletes temporary usage reports.</summary>
public sealed partial class AcronisUsageReportClient
{
    /// <summary>The answer of CheckGoneAsync that means it is deleted.</summary>
    public const string Gone = "gone";

    private readonly HttpClient _http;
    private readonly AcronisOptions _options;
    private readonly TimeProvider _time;
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public AcronisUsageReportClient(HttpClient http, AcronisOptions options, TimeProvider? time = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Signs in before anything is created: a wrong credential must not
    /// look like a create whose outcome is unknown.
    /// </summary>
    public async Task SignInAsync(CancellationToken cancellationToken) =>
        await TokenAsync(cancellationToken);

    /// <summary>The new report's ID.</summary>
    public async Task<string> CreateAsync(
        string tenantId,
        string level,
        DateOnly start,
        DateOnly end,
        DateOnly generationDate,
        CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(new
        {
            parameters = new
            {
                kind = "usage_daily",
                tenant_id = tenantId,
                level,
                period = new { start = Date(start), end = Date(end) },
                formats = new[] { "json_v2_0" },
                hide_zero_usage = false
            },
            schedule = new { type = "once" },
            generation_date = Date(generationDate),
            result_action = "save"
        });

        var json = await SendAsync(
            "create",
            HttpMethod.Post,
            "/api/2/reports",
            new StringContent(body, Encoding.UTF8, "application/json"),
            cancellationToken);

        return AcronisUsageReportHandler.TryReadId(json)
            ?? throw new AcronisUsageReportException("create", null, "no usable report ID");
    }

    public async Task<IReadOnlyList<AcronisStoredReport>> GetStoredAsync(
        string reportId,
        CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync(
            "list stored",
            $"/api/2/reports/{reportId}/stored",
            cancellationToken);

        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            throw new AcronisUsageReportException("list stored", null, "no items");
        }

        return items.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object)
            .Select(item => new AcronisStoredReport(
                Text(item, "id") ?? "",
                Text(item, "status"),
                Text(item, "report_format")))
            .Where(item => item.Id.Length > 0)
            .ToArray();
    }

    public Task<JsonDocument> DownloadAsync(
        string reportId,
        string storedId,
        CancellationToken cancellationToken) =>
        GetJsonAsync(
            "download",
            $"/api/2/reports/{reportId}/stored/{Uri.EscapeDataString(storedId)}",
            cancellationToken);

    /// <summary>
    /// Deletes at the report's current version, read first because it may
    /// have changed when the report ran.
    /// </summary>
    public async Task DeleteAsync(string reportId, CancellationToken cancellationToken)
    {
        long version;

        using (var document = await GetJsonAsync(
                   "read version",
                   $"/api/2/reports/{reportId}",
                   cancellationToken))
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("version", out var value)
                || value.ValueKind != JsonValueKind.Number
                || !value.TryGetInt64(out version))
            {
                throw new AcronisUsageReportException("read version", null, "no version");
            }
        }

        await SendAsync(
            "delete",
            HttpMethod.Delete,
            $"/api/2/reports/{reportId}?version={version.ToString(CultureInfo.InvariantCulture)}",
            null,
            cancellationToken);
    }

    /// <summary>
    /// Asks for something that was deleted: "gone" (404 or 410), "STILL
    /// THERE", or why that is not known. Any other refusal is not "gone".
    /// </summary>
    public async Task<string> CheckGoneAsync(
        string reportId,
        string? storedId,
        CancellationToken cancellationToken)
    {
        var path = $"/api/2/reports/{reportId}" +
            (storedId is null ? "" : $"/stored/{Uri.EscapeDataString(storedId)}");

        try
        {
            await SendAsync("check", HttpMethod.Get, path, null, cancellationToken);
            return "STILL THERE";
        }
        catch (AcronisUsageReportException exception)
        {
            return exception.Status is HttpStatusCode.NotFound or HttpStatusCode.Gone
                ? Gone
                : $"unknown ({exception.Message})";
        }
        catch (Exception exception) when (exception is HttpRequestException
                                              or InvalidOperationException
                                              or OperationCanceledException)
        {
            return "unknown (could not be asked)";
        }
    }

    private async Task<JsonDocument> GetJsonAsync(
        string step,
        string path,
        CancellationToken cancellationToken)
    {
        var json = await SendAsync(step, HttpMethod.Get, path, null, cancellationToken);

        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            // The parser's own message can quote the content.
            throw new AcronisUsageReportException(step, null, "not JSON");
        }
    }

    private async Task<string> SendAsync(
        string step,
        HttpMethod method,
        string path,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, Address(path)) { Content = content };
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", await TokenAsync(cancellationToken));

        using var response = await _http.SendAsync(request, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new AcronisUsageReportException(
                step,
                response.StatusCode,
                Reason(
                    await response.Content.ReadAsStringAsync(CancellationToken.None),
                    withText: step == "create"));
        }

        // Already buffered; not cancellable, so a created report's ID is
        // never lost to a cancellation that arrives just after the answer.
        return await response.Content.ReadAsStringAsync(CancellationToken.None);
    }

    private async Task<string> TokenAsync(CancellationToken cancellationToken)
    {
        if (_token is not null && _time.GetUtcNow() < _tokenExpires.AddMinutes(-1))
        {
            return _token;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, Address("/api/2/idp/token"));
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}")));
        request.Content = new FormUrlEncodedContent(
            new Dictionary<string, string> { ["grant_type"] = "client_credentials" });

        using var response = await _http.SendAsync(request, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new AcronisUsageReportException("sign in", response.StatusCode);
        }

        AcronisTokenDto? token;

        try
        {
            token = await response.Content.ReadFromJsonAsync<AcronisTokenDto>(cancellationToken);
        }
        catch (JsonException)
        {
            token = null;
        }

        if (token is null)
        {
            throw new AcronisUsageReportException("sign in", null);
        }

        _tokenExpires = DateTimeOffset.FromUnixTimeSeconds(token.ExpiresOn);
        _token = token.AccessToken;

        return _token;
    }

    /// <summary>
    /// What an error answer says was wrong: its codes, and the names of its
    /// other fields. Free text is left out, except when a create is refused:
    /// that request holds no name, and IDs in the answer are masked.
    /// </summary>
    private static string? Reason(string json, bool withText)
    {
        var found = new List<string>();

        try
        {
            using var document = JsonDocument.Parse(json);
            Walk(document.RootElement, "", 0);
        }
        catch (JsonException)
        {
            // No readable reason; the status still stands.
        }

        return found.Count == 0 ? null : string.Join(", ", found.Take(12));

        void Walk(JsonElement element, string path, int depth)
        {
            if (element.ValueKind == JsonValueKind.Object && depth < 5)
            {
                foreach (var property in element.EnumerateObject()
                             .Where(property => Word().IsMatch(property.Name)))
                {
                    Walk(
                        property.Value,
                        path.Length == 0 ? property.Name : $"{path}.{property.Name}",
                        depth + 1);
                }
            }
            else if (element.ValueKind == JsonValueKind.String && path.Length > 0)
            {
                var text = element.GetString()!;
                var last = path[(path.LastIndexOf('.') + 1)..];

                found.Add(
                    last is "code" or "domain" or "reason" && Word().IsMatch(text)
                        ? $"{path}={text}"
                        : withText && (last is "message" or "info")
                            ? $"{path}=\"{Mask(text)}\""
                            : path);
            }
        }
    }

    private static string Mask(string text)
    {
        var masked = IdLike().Replace(text, "<id>");
        masked = new string(masked.Where(character => !char.IsControl(character)).ToArray());

        return masked.Length > 300 ? masked[..300] + "..." : masked;
    }

    /// <summary>UUIDs, email addresses and long numbers.</summary>
    [GeneratedRegex(@"[0-9A-Fa-f]{8}-[0-9A-Fa-f-]{20,}|\S+@\S+|\d{5,}")]
    private static partial Regex IdLike();

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z_]{0,40}\z")]
    private static partial Regex Word();

    private Uri Address(string path) =>
        new(_options.DatacenterUrl.TrimEnd('/') + path);

    private static string Date(DateOnly date) =>
        date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
