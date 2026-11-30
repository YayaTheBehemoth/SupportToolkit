using System.Net;
using System.Text;
using System.Text.Json;
using SupportToolkit.Cli.Commands;
using SupportToolkit.Providers.Acronis.Tenants.Dtos;
using SupportToolkit.Providers.Acronis.Transport;
using SupportToolkit.Providers.Acronis.Usage;
using SupportToolkit.Providers.Acronis.UsageReports;

namespace SupportToolkit.Tests.Providers.Acronis.UsageReports;

/// <summary>
/// The temporary usage report: what its transport lets through, and that a
/// created report is deleted or said not to be. Fake responses only.
/// </summary>
public class AcronisUsageReportTests
{
    private const string Origin = "https://acronis.invalid";
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private const string Report = "22222222-2222-2222-2222-222222222222";

    private const string Body =
        """
        {"parameters":{"kind":"usage_daily","tenant_id":"11111111-1111-1111-1111-111111111111","level":"accounts","period":{"start":"2026-01-01","end":"2026-01-02"},"formats":["json_v2_0"],"hide_zero_usage":false},"schedule":{"type":"once"},"generation_date":"2026-01-03","result_action":"save"}
        """;

    [Fact]
    public async Task HappyPath_CreatesReadsAndDeletes_WithTheCurrentVersion()
    {
        var fake = new Fake();
        var result = await RunAsync(fake);

        Assert.True(result is { Created: true, Downloaded: true, Deleted: true, ReportId: null });
        Assert.Equal(
            [
                "POST /api/2/idp/token",
                "POST /api/2/reports",
                $"GET /api/2/reports/{Report}/stored",
                $"GET /api/2/reports/{Report}/stored/stored-1",
                $"GET /api/2/reports/{Report}",
                $"DELETE /api/2/reports/{Report}?version=7",
                $"GET /api/2/reports/{Report}",
                $"GET /api/2/reports/{Report}/stored/stored-1"
            ],
            fake.Sent);
        Assert.Equal("gone", result.ReportAfterDelete);
        Assert.Equal("gone", result.StoredAfterDelete);
    }

    [Fact]
    public async Task TheReport_RunsOnce_IsSaved_AndHasNoRecipients()
    {
        var fake = new Fake();
        await RunAsync(fake);

        using var body = JsonDocument.Parse(fake.CreateBody!);
        var root = body.RootElement;

        Assert.Equal("save", root.GetProperty("result_action").GetString());
        Assert.Equal("once", root.GetProperty("schedule").GetProperty("type").GetString());
        Assert.False(root.TryGetProperty("recipients", out _));
        Assert.False(root.GetProperty("parameters").GetProperty("hide_zero_usage").GetBoolean());
    }

    [Theory]
    [InlineData("save\"", "send\"")]
    [InlineData("\"once\"", "\"monthly\"")]
    [InlineData("usage_daily", "billing")]
    [InlineData("\"schedule\":", "\"recipients\":[\"x\"],\"schedule\":")]
    [InlineData("\"level\":", "\"surprise\":1,\"level\":")]
    [InlineData("\"result_action\":", "\"result_action\":\"send\",\"result_action\":")]
    [InlineData("11111111-1111-1111-1111-111111111111", "everyone")]
    public async Task AnyOtherReport_IsRefusedBeforeItIsSent(string from, string to)
    {
        var fake = new Fake();
        var changed = Body.Replace(from, to);

        Assert.NotEqual(Body, changed);
        await Assert.ThrowsAsync<AcronisUsageReportBlockedException>(
            () => SendAsync(fake, HttpMethod.Post, Origin + "/api/2/reports", changed));
        Assert.Empty(fake.Sent);
    }

    [Theory]
    [InlineData("GET", "/api/2/reports/" + Report)]
    [InlineData("GET", "/api/2/reports/" + Report + "/stored")]
    [InlineData("DELETE", "/api/2/reports/" + Report + "?version=1")]
    [InlineData("PUT", "/api/2/reports/" + Report)]
    [InlineData("GET", "/api/2/reports")]
    [InlineData("GET", "/api/2/tenants")]
    [InlineData("DELETE", "/api/2/tenants/" + Tenant + "?version=1")]
    [InlineData("POST", "/api/2/idp/token?x=1")]
    public async Task ReportsItDidNotCreate_AndOtherEndpoints_AreRefused(string method, string path)
    {
        var fake = new Fake();

        await Assert.ThrowsAsync<AcronisUsageReportBlockedException>(
            () => SendAsync(fake, new HttpMethod(method), Origin + path));
        Assert.Empty(fake.Sent);
    }

    [Theory]
    [InlineData("http://acronis.invalid/api/2/idp/token")]
    [InlineData("https://other.invalid/api/2/idp/token")]
    [InlineData("https://acronis.invalid:8443/api/2/idp/token")]
    public async Task AnotherOrigin_IsRefused(string url)
    {
        var fake = new Fake();

        await Assert.ThrowsAsync<AcronisUsageReportBlockedException>(
            () => SendAsync(fake, HttpMethod.Post, url, "x"));
        Assert.Empty(fake.Sent);
    }

    [Theory]
    [InlineData("DELETE", "")]
    [InlineData("DELETE", "?version=1&all=true")]
    [InlineData("DELETE", "/stored/stored-1?version=1")]
    [InlineData("PUT", "")]
    [InlineData("GET", "/../../tenants")]
    public async Task ItsOwnReport_CanOnlyBeReadAndDeleted(string method, string suffix)
    {
        var fake = new Fake();
        using var http = AcronisUsageReportHttpPipeline.Create(Options(), fake);

        await http.PostAsync(
            Origin + "/api/2/reports",
            new StringContent(Body, Encoding.UTF8, "application/json"));

        await Assert.ThrowsAsync<AcronisUsageReportBlockedException>(
            () => http.SendAsync(
                new HttpRequestMessage(new HttpMethod(method), $"{Origin}/api/2/reports/{Report}{suffix}")));
        Assert.Single(fake.Sent);
    }

    [Theory]
    [InlineData("/stored", "list stored: HTTP 500")]
    [InlineData("/stored/stored-1", "download: HTTP 500")]
    public async Task AFailureAfterTheCreate_StillDeletes(string suffix, string problem)
    {
        var result = await RunAsync(new Fake { FailPath = $"GET /api/2/reports/{Report}{suffix}" });

        Assert.True(result.Deleted);
        Assert.False(result.Downloaded);
        Assert.Equal(problem, result.Problem);
    }

    [Fact]
    public async Task ACancelledWait_StillDeletes()
    {
        using var stop = new CancellationTokenSource();

        var result = await RunAsync(
            new Fake { Status = "generating" },
            (_, _) => { stop.Cancel(); return Task.CompletedTask; },
            stop.Token);

        Assert.True(result.Deleted);
        Assert.Equal("stopped or out of time", result.Problem);
    }

    [Fact]
    public async Task NotReadyInTime_StillDeletes_AndReportsTheStatusSeen()
    {
        var result = await RunAsync(new Fake { Status = "generating" }, wait: TimeSpan.Zero);

        Assert.True(result.Deleted);
        Assert.Equal("the report was not ready in time", result.Problem);
        Assert.Equal(["json_v2_0: generating"], result.Statuses);
    }

    [Fact]
    public async Task AFailedDelete_IsReported_WithTheReportLeftBehind()
    {
        var result = await RunAsync(new Fake { FailPath = $"DELETE /api/2/reports/{Report}?version=7" });
        var output = new StringWriter();

        Assert.Equal(Report, result.ReportId);
        Assert.Equal(2, AcronisUsageHistoryDevCommand.Write(output, result));
        Assert.Contains("DELETE FAILED (delete: HTTP 500)", output.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.RequestTimeout, true)]
    public async Task ARefusedCreate_IsNotCreated_AndAnUnclearOneIsUnknown(HttpStatusCode status, bool unknown)
    {
        var result = await RunAsync(
            new Fake { FailPath = "POST /api/2/reports", FailStatus = status });

        Assert.False(result.Created);
        Assert.Equal(unknown, result.CreateOutcomeUnknown);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("""{"id":"../tenants"}""")]
    public async Task ACreateWithoutAUsableId_IsUnknown(string answer)
    {
        var output = new StringWriter();
        var result = await RunAsync(new Fake { CreateAnswer = answer });

        Assert.True(result.CreateOutcomeUnknown);
        Assert.Equal(2, AcronisUsageHistoryDevCommand.Write(output, result));
        Assert.Contains("may or may not exist", output.ToString());
    }

    [Fact]
    public async Task ALostConnectionDuringTheCreate_IsUnknown()
    {
        var result = await RunAsync(new Fake { ThrowOn = "POST /api/2/reports" });

        Assert.True(result.CreateOutcomeUnknown);
    }

    [Fact]
    public async Task ARefusedCreate_SaysWhy_WithIdsMasked()
    {
        var result = await RunAsync(
            new Fake
            {
                FailPath = "POST /api/2/reports",
                FailStatus = HttpStatusCode.BadRequest,
                FailBody =
                    """{"error":{"code":"InvalidPeriod","message":"Too old: 11111111-1111-1111-1111-111111111111 a@b.invalid 987654321","context":{"period":"x y"}}}"""
            });

        Assert.Equal(
            "create: HTTP 400 (error.code=InvalidPeriod, error.message=\"Too old: <id> <id> <id>\", error.context.period)",
            result.Problem);
    }

    [Fact]
    public async Task AnyOtherRefusal_HasNoFreeText()
    {
        var result = await RunAsync(
            new Fake
            {
                FailPath = $"GET /api/2/reports/{Report}/stored",
                FailBody = """{"error":{"message":"Contoso"}}"""
            });

        Assert.Equal("list stored: HTTP 500 (error.message)", result.Problem);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "STILL THERE")]
    [InlineData(HttpStatusCode.Gone, "gone")]
    [InlineData(HttpStatusCode.Forbidden, "unknown (check: HTTP 403)")]
    [InlineData(HttpStatusCode.InternalServerError, "unknown (check: HTTP 500)")]
    public async Task AfterTheDelete_OnlyNotFoundCountsAsGone(HttpStatusCode status, string expected)
    {
        var result = await RunAsync(new Fake { AfterDelete = status });

        Assert.Equal(expected, result.ReportAfterDelete);
        Assert.Equal(expected, result.StoredAfterDelete);
    }

    [Fact]
    public async Task AWindowInThePast_IsAskedFor()
    {
        var fake = new Fake();
        var time = new FixedTime();

        using var http = AcronisUsageReportHttpPipeline.Create(Options(), fake);

        await new AcronisUsageReportProbe(new AcronisUsageReportClient(http, Options(), time), time)
            .RunAsync(Tenant, "accounts", 7, TimeSpan.Zero, default, ago: 100);

        using var body = JsonDocument.Parse(fake.CreateBody!);
        var period = body.RootElement.GetProperty("parameters").GetProperty("period");

        Assert.Equal("2026-01-01", period.GetProperty("start").GetString());
        Assert.Equal("2026-01-07", period.GetProperty("end").GetString());
    }

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 4, 18, 12, 0, 0, TimeSpan.Zero);
    }

    [Fact]
    public async Task AFailedSignIn_CreatesNothing()
    {
        var fake = new Fake { FailPath = "POST /api/2/idp/token", FailStatus = HttpStatusCode.Unauthorized };
        var result = await RunAsync(fake);

        Assert.False(result.Created || result.CreateOutcomeUnknown);
        Assert.Equal("sign in: HTTP 401", result.Problem);
        Assert.Single(fake.Sent);
    }

    [Fact]
    public async Task TheOutput_HoldsNoNamesFiguresIdsOrSecrets()
    {
        var output = new StringWriter();
        var result = await RunAsync(new Fake());

        Assert.Equal(0, AcronisUsageHistoryDevCommand.Write(output, result));

        var text = output.ToString();

        Assert.Contains("dates 2026-01-01..2026-01-02, 2 distinct", text);

        foreach (var secret in new[] { "Contoso", "987654321", Tenant, Report, "synthetic-secret", "token-value" })
        {
            Assert.DoesNotContain(secret, text);
        }
    }

    [Fact]
    public void TheFindings_NameMetricsAndCheckTheSum_WithoutFigures()
    {
        // 1767225600 is 2026-01-01 UTC; the second day's parts do not add up.
        using var document = JsonDocument.Parse(
            "{\"tenants\":[" + string.Join(
                ",",
                Row("storage_total", 1767225600, 300),
                Row("total_storage", 1767225600, 100),
                Row("c2c_storage", 1767225600, 200),
                Row("storage_total", 1767312000, 300),
                Row("total_storage", 1767312000, 100),
                Row("c2c_storage", 1767312000, 150),
                Row("Contoso Ltd", 1767312000, 987654321)) + "]}");

        var text = string.Join(
            Environment.NewLine,
            AcronisUsageReportFindings.Describe(
                document.RootElement,
                Tenant,
                [Now("storage_total", 301), Now("total_storage", 100), Now("c2c_storage", 200)]));

        Assert.Contains("current storage_total is reported as: pw_base_storage_total", text);
        Assert.Contains("candidates for storage_total (last day within 1%): pw_base_storage_total", text);
        Assert.Contains("candidates for total_storage (last day within 1%): pw_base_total_storage", text);
        Assert.Contains("candidates for c2c_storage (last day within 1%): none", text);
        Assert.DoesNotContain("to the byte", text);
        Assert.Contains("absolute = effective on 0 of 0", text);
        Assert.Contains("days: 2026-01-01..2026-01-02, 2 distinct", text);
        Assert.Contains("absolute: total = backup + Microsoft 365 on 1 of 2 day(s)", text);
        Assert.Contains("absolute: storage_total last day within 1% of current usage: yes", text);
        Assert.Contains("absolute: c2c_storage last day within 1% of current usage: no", text);
        Assert.Contains("<other> [bytes] customer: rows 1", text);
        Assert.DoesNotContain("Contoso", text);
        Assert.DoesNotContain("987654321", text);
        Assert.DoesNotContain(Tenant, text);

        static AcronisTenantUsage Now(string metric, decimal value) =>
            new(Tenant, metric, null, null, value, null, "bytes", null) { ItemName = "pw_base_" + metric };

        static string Row(string name, long date, long value) =>
            JsonSerializer.Serialize(new
            {
                name = name.Contains(' ') ? name : "pw_base_" + name,
                date,
                measurement_unit = "bytes",
                tenant = new { id = Tenant, name = "Contoso", kind = "customer" },
                infra = new { id = "location-1" },
                usage = new { absolute = new { total = value } }
            });
    }

    [Theory]
    [InlineData(true, "--production", "--tenant", "Contoso")]
    [InlineData(true, "--production", "--tenant", "Contoso", "--days", "400", "--wait", "30", "--level", "all_customers")]
    [InlineData(false)]
    [InlineData(false, "--tenant", "Contoso")]
    [InlineData(false, "--production")]
    [InlineData(false, "--production", "--tenant")]
    [InlineData(false, "--production", "--tenant", "Contoso", "--days", "0")]
    [InlineData(false, "--production", "--tenant", "Contoso", "--days", "401")]
    [InlineData(false, "--production", "--tenant", "Contoso", "--level", "everything")]
    [InlineData(false, "--production", "--tenant", "Contoso", "--tenant", "Fabrikam")]
    public void Arguments_AreValidated(bool valid, params string[] args)
    {
        Assert.Equal(valid, AcronisUsageHistoryDevCommand.Parse(args) is not null);
    }

    [Fact]
    public void TheTenant_IsOneCustomer_ByIdOrWholeName()
    {
        TenantDto[] tenants =
        [
            Make(Tenant, "Contoso", "customer"),
            Make("33333333-3333-3333-3333-333333333333", "Contoso Nordic", "customer"),
            Make("44444444-4444-4444-4444-444444444444", "Fabrikam", "partner"),
            Make("55555555-5555-5555-5555-555555555555", "Twin", "customer"),
            Make("66666666-6666-6666-6666-666666666666", "Twin", "customer")
        ];

        Assert.Equal(Tenant, AcronisUsageHistoryDevCommand.Find(tenants, "contoso")?.Id);
        Assert.Equal(Tenant, AcronisUsageHistoryDevCommand.Find(tenants, Tenant)?.Id);
        Assert.Null(AcronisUsageHistoryDevCommand.Find(tenants, "Conto"));
        Assert.Null(AcronisUsageHistoryDevCommand.Find(tenants, "Fabrikam"));
        Assert.Null(AcronisUsageHistoryDevCommand.Find(tenants, "Twin"));
    }

    private static TenantDto Make(string id, string name, string kind) =>
        new() { Id = id, Name = name, Kind = kind };

    private static AcronisOptions Options() =>
        AcronisOptions.Create(Origin, "synthetic-client", "synthetic-secret");

    private static async Task SendAsync(Fake fake, HttpMethod method, string url, string? body = null)
    {
        using var http = AcronisUsageReportHttpPipeline.Create(Options(), fake);
        using var request = new HttpRequestMessage(method, url);

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        await http.SendAsync(request);
    }

    private static async Task<AcronisUsageReportProbeResult> RunAsync(
        Fake fake,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        CancellationToken cancellationToken = default,
        TimeSpan? wait = null)
    {
        using var http = AcronisUsageReportHttpPipeline.Create(Options(), fake);

        return await new AcronisUsageReportProbe(
                new AcronisUsageReportClient(http, Options()),
                delay: delay ?? ((_, _) => Task.CompletedTask))
            .RunAsync(Tenant, "accounts", 7, wait ?? TimeSpan.FromMinutes(1), cancellationToken);
    }

    private sealed class Fake : HttpMessageHandler
    {
        public List<string> Sent { get; } = [];
        public string? CreateBody { get; private set; }
        public string Status { get; init; } = "saved";
        public string CreateAnswer { get; init; } = $$"""{"id":"{{Report}}","version":1}""";
        public string? FailPath { get; init; }
        public HttpStatusCode FailStatus { get; init; } = HttpStatusCode.InternalServerError;
        public HttpStatusCode AfterDelete { get; init; } = HttpStatusCode.NotFound;
        private bool _deleted;
        public string FailBody { get; init; } = "Contoso";
        public string? ThrowOn { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var call = $"{request.Method} {request.RequestUri!.PathAndQuery}";
            Sent.Add(call);

            if (call == ThrowOn)
            {
                throw new HttpRequestException("synthetic");
            }

            if (_deleted && request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(AfterDelete) { Content = new StringContent("Contoso") };
            }

            if (call == FailPath)
            {
                return new HttpResponseMessage(FailStatus) { Content = new StringContent(FailBody) };
            }

            _deleted |= request.Method == HttpMethod.Delete;

            if (call == "POST /api/2/reports")
            {
                CreateBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            }

            var answer = call switch
            {
                "POST /api/2/idp/token" =>
                    """{"access_token":"token-value","token_type":"bearer","expires_on":4102444800}""",
                "POST /api/2/reports" => CreateAnswer,
                $"GET /api/2/reports/{Report}/stored" =>
                    $$"""{"items":[{"id":"stored-1","status":"{{Status}}","report_format":"json_v2_0"}]}""",
                $"GET /api/2/reports/{Report}/stored/stored-1" =>
                    $$"""{"Contoso":1,"tenants":[{"id":"{{Tenant}}","name":"Contoso","day":"2026-01-01","absolute":987654321},{"name":"Contoso","day":"2026-01-02"}]}""",
                $"GET /api/2/reports/{Report}" => $$"""{"id":"{{Report}}","version":7}""",
                _ => ""
            };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(answer, Encoding.UTF8, "application/json")
            };
        }
    }
}
