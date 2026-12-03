using System.Net;
using System.Text;
using System.Text.Json;
using SupportToolkit.Modules.UsageReport.Models;
using SupportToolkit.Modules.UsageReport.Production;
using SupportToolkit.Modules.UsageReport.Services;
using SupportToolkit.Providers.Acronis.Transport;
using SupportToolkit.Providers.Acronis.UsageReports;

namespace SupportToolkit.Tests.Modules.UsageReport;

/// <summary>
/// Acronis's daily usage report as history: what is counted, what becomes
/// unknown, and what is said when something may remain in Acronis.
/// Synthetic reports only.
/// </summary>
public class AcronisUsageHistorySourceTests
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private const string Second = "22222222-2222-2222-2222-222222222222";
    private const string Unit = "33333333-3333-3333-3333-333333333333";
    private const string Total = "pw_base_storage_total";
    private const string Backup = "pw_base_storage";
    private const string Cloud = "pw_base_c2c_storage";

    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly UsageHistoryPeriod Period = new(Start, Start.AddDays(1));

    [Fact]
    public void ADay_HasItsThreeFigures()
    {
        var day = One(Row(Total, 300), Row(Backup, 100), Row(Cloud, 200));

        Assert.Equal(Start, day.Day);
        Assert.Equal((300m, 100m, 200m), (day.Total.Bytes, day.Backup.Bytes, day.Microsoft365.Bytes));
    }

    [Fact]
    public void OnlyTheTenantsOwnRows_Count()
    {
        var day = One(
            Row(Total, 300), Row(Backup, 100), Row(Cloud, 200),
            Row(Total, 300, tenant: Unit), Row(Backup, 100, tenant: Unit), Row(Cloud, 200, tenant: Unit));

        Assert.Equal(300m, day.Total.Bytes);
    }

    [Fact]
    public void StorageLocations_AreAdded()
    {
        var day = One(
            Row(Total, 100, location: "a"), Row(Total, 200, location: "b"),
            Row(Backup, 100, location: "a"), Row(Backup, 200, location: "b"),
            Row(Cloud, 0));

        Assert.Equal(300m, day.Total.Bytes);
    }

    [Fact]
    public void TheSameRowTwice_IsUnknown()
    {
        AssertUnknown(
            One(Row(Total, 100), Row(Total, 100), Row(Backup, 200), Row(Cloud, 0)),
            "pw_base_storage_total is reported more than once");
    }

    [Fact]
    public void AllZero_IsZero()
    {
        Assert.Equal(0m, One(Row(Total, 0), Row(Backup, 0), Row(Cloud, 0)).Total.Bytes);
    }

    [Fact]
    public void APartNotReported_IsUnknown_AndTheTotalStandsOnlyIfTheRestAddsUp()
    {
        var day = One(Row(Total, 100), Row(Backup, 100));

        Assert.Equal(100m, day.Total.Bytes);
        Assert.False(day.Microsoft365.IsKnown);

        AssertUnknown(
            One(Row(Total, 300), Row(Backup, 100)),
            "total is not backup plus Microsoft 365");
    }

    [Fact]
    public void AMissingTotal_IsNeverZero()
    {
        AssertUnknown(One(Row(Backup, 0), Row(Cloud, 0)), "pw_base_storage_total not reported");
    }

    [Fact]
    public void ASumThatDoesNotHold_IsUnknown()
    {
        AssertUnknown(
            One(Row(Total, 301), Row(Backup, 100), Row(Cloud, 200)),
            "total is not backup plus Microsoft 365");
    }

    [Theory]
    [InlineData("pg_base_storage_total")]
    [InlineData("pg_base_storage")]
    [InlineData("pg_base_c2c_storage")]
    [InlineData("bndl_c2c_storage")]
    [InlineData("total_storage")]
    public void StorageOnAnotherEdition_MakesTheDayUnknown(string metric)
    {
        AssertUnknown(
            One(Row(Total, 0), Row(Backup, 0), Row(Cloud, 0), Row(metric, 500)),
            "storage on another Acronis edition, which is not supported yet");
    }

    [Theory]
    [InlineData("pg_base_storage_total", 0)]
    [InlineData("local_storage_total", 500)]
    [InlineData("pw_base_storage_gr", 500)]
    [InlineData("pu_base_fc_storage", 500)]
    [InlineData("pw_base_vm_storage", 500)]
    public void OtherStorageRows_DoNotCount(string metric, long bytes)
    {
        Assert.Equal(
            300m,
            One(Row(Total, 300), Row(Backup, 100), Row(Cloud, 200), Row(metric, bytes)).Total.Bytes);
    }

    [Fact]
    public void AnUnusableValue_IsUnknown_WithTheReason()
    {
        AssertUnknown(
            One(Row(Total, 300, effective: 299), Row(Backup, 100), Row(Cloud, 200)),
            "pw_base_storage_total: absolute and effective usage differ");
        AssertUnknown(
            One(Row(Total, 300), Row(Backup, 100, unit: "quantity"), Row(Cloud, 200)),
            "pw_base_storage is not in bytes");
        AssertUnknown(
            One(Row(Total, null), Row(Backup, 100), Row(Cloud, 200)),
            "a pw_base_storage_total value is missing");
        AssertUnknown(
            One(Row(Total, 100), Row(Backup, -100), Row(Cloud, 200)),
            "a pw_base_storage value is negative");
    }

    [Fact]
    public void ADayWithoutRows_IsLeftOut_AndDaysOutsideThePeriodToo()
    {
        Assert.Empty(Read(Row(Total, 1, day: 5), Row(Backup, 1, day: 5), Row(Cloud, 0, day: 5)));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"tenants":{}}""")]
    [InlineData("""{"tenants":[{"tenant":{"id":"11111111-1111-1111-1111-111111111111"},"date":1767225600}]}""")]
    [InlineData("""{"tenants":[{"tenant":{"id":"11111111-1111-1111-1111-111111111111"},"name":"pw_base_storage","date":"x"}]}""")]
    public void AnUnreadableReport_FailsAsAWhole(string json)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Throws<AcronisUsageReportException>(
            () => AcronisUsageHistoryReader.Read(document.RootElement, Tenant, Period));
    }

    [Fact]
    public async Task ALookup_ReadsEveryTenant_AndDeletesEveryReport()
    {
        var fake = new Fake();
        var reading = await LookUpAsync(fake, [Tenant, Second, Tenant.ToUpperInvariant()]);

        Assert.Equal(UsageHistoryStatus.Read, reading.Status);
        Assert.Empty(reading.Notices);
        Assert.Equal(2, fake.Created);
        Assert.Equal(2, fake.Deleted);
        Assert.Contains("\"start\":\"2026-01-01\",\"end\":\"2026-01-02\"", fake.LastBody);

        var history = UsageHistoryBuilder.Build([Tenant, Second], Period, reading)!;

        Assert.Equal([600m, 600m], history.Days.Select(day => day.Total.Bytes));
    }

    [Fact]
    public async Task NoHistoryForTheDates_IsItsOwnAnswer_AndLeavesNothing()
    {
        var reading = await LookUpAsync(
            new Fake
            {
                CreateStatus = HttpStatusCode.BadRequest,
                CreateBody =
                    """{"error":{"message":"Bad Request","details":{"info":"Usage history is not available for specified date interval"}}}"""
            });

        Assert.Equal(UsageHistoryStatus.NoHistoryForPeriod, reading.Status);
        Assert.Contains("2026-01-01", reading.Problem);
        Assert.Empty(reading.Notices);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, 0)]
    [InlineData(HttpStatusCode.BadRequest, 0)]
    [InlineData(HttpStatusCode.InternalServerError, 1)]
    public async Task AFailedCreate_Fails_AndAnUnclearOneSaysSo(HttpStatusCode status, int notices)
    {
        var reading = await LookUpAsync(new Fake { CreateStatus = status });

        Assert.Equal(UsageHistoryStatus.Failed, reading.Status);
        Assert.Equal(notices, reading.Notices.Count);
    }

    [Fact]
    public async Task ASecondTenantThatFails_FailsTheLookup_WithoutHalfAResult()
    {
        var fake = new Fake { FailCreateNumber = 2 };
        var reading = await LookUpAsync(fake, [Tenant, Second]);

        Assert.Equal(UsageHistoryStatus.Failed, reading.Status);
        Assert.Empty(reading.ByTenant);
        Assert.Equal(1, fake.Deleted);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.OK, HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.OK, HttpStatusCode.Forbidden)]
    public async Task AReportThatMayRemain_IsNamed_EvenWhenTheHistoryWasRead(
        HttpStatusCode delete,
        HttpStatusCode after)
    {
        var reading = await LookUpAsync(new Fake { DeleteStatus = delete, AfterDelete = after });

        Assert.Equal(UsageHistoryStatus.Read, reading.Status);
        Assert.Equal(["The temporary usage report report-1 may still exist in Acronis."], reading.Notices);
    }

    [Fact]
    public async Task Cancelling_StillDeletes_AndReportsInsteadOfThrowing()
    {
        using var stop = new CancellationTokenSource();
        var fake = new Fake { Status = "generating" };

        var reading = await LookUpAsync(
            fake,
            delay: (_, _) => { stop.Cancel(); return Task.CompletedTask; },
            cancellationToken: stop.Token);

        Assert.Equal(UsageHistoryStatus.Failed, reading.Status);
        Assert.Equal(1, fake.Deleted);
        Assert.Empty(reading.Notices);
    }

    [Fact]
    public async Task CancellingWhileTheReportIsBeingCreated_StillDeletesIt()
    {
        using var stop = new CancellationTokenSource();
        var fake = new Fake { WhileCreating = stop.Cancel };

        var reading = await LookUpAsync(fake, cancellationToken: stop.Token);

        Assert.Equal(UsageHistoryStatus.Failed, reading.Status);
        Assert.Equal((1, 1), (fake.Created, fake.Deleted));
        Assert.Empty(reading.Notices);
    }

    [Fact]
    public async Task CancelledBeforehand_CreatesNothing_AndLeavesNoDoubt()
    {
        var fake = new Fake();

        var reading = await LookUpAsync(fake, cancellationToken: new CancellationToken(true));

        Assert.Equal(UsageHistoryStatus.Failed, reading.Status);
        Assert.Equal(0, fake.Created);
        Assert.Empty(reading.Notices);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("generation_error")]
    public async Task AFailureStatus_EndsTheWaitAtOnce(string status)
    {
        var waits = 0;
        var fake = new Fake { Status = status };

        var reading = await LookUpAsync(fake, delay: (_, _) => { waits++; return Task.CompletedTask; });

        Assert.Equal("Acronis could not generate the report", reading.Problem);
        Assert.Equal((0, 1), (waits, fake.Deleted));
    }

    [Theory]
    [InlineData(4, UsageHistoryStatus.Read)]
    [InlineData(5, UsageHistoryStatus.Failed)]
    public async Task AFewFailedStatusChecks_DoNotEndTheWait(int failures, UsageHistoryStatus expected)
    {
        var fake = new Fake { FailChecks = failures };

        Assert.Equal(expected, (await LookUpAsync(fake)).Status);
        Assert.Equal(1, fake.Deleted);
    }

    [Fact]
    public async Task ARefusedStatusCheck_EndsTheWait()
    {
        var fake = new Fake { FailChecks = 1, CheckStatus = HttpStatusCode.Forbidden };

        Assert.Equal(UsageHistoryStatus.Failed, (await LookUpAsync(fake)).Status);
        Assert.Equal(1, fake.Deleted);
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(3, 1)]
    public async Task AFailedDelete_IsTriedAgain(int failures, int notices)
    {
        var reading = await LookUpAsync(new Fake { FailDeletes = failures });

        Assert.Equal(UsageHistoryStatus.Read, reading.Status);
        Assert.Equal(notices, reading.Notices.Count);
    }

    [Fact]
    public async Task ADeleteThatWorkedButAnsweredBadly_LeavesNoDoubt()
    {
        var fake = new Fake { FailDeletes = 1, DeletesAnyway = true };

        Assert.Empty((await LookUpAsync(fake)).Notices);
        Assert.Equal(1, fake.Deleted);
    }

    [Fact]
    public async Task TheSteps_AreTold_WithTheTenant()
    {
        var steps = new List<string>();

        await LookUpAsync(new Fake(), [Tenant, Second], progress: steps.Add);

        Assert.Equal("Asking Acronis for the report (tenant 1 of 2)", steps[0]);
        Assert.Equal("Deleting the temporary report (tenant 2 of 2)", steps[^1]);
        Assert.Contains("Waiting for Acronis to generate the report (tenant 2 of 2)", steps);
    }

    [Fact]
    public async Task ItAsksLessOften_AndGivesUpAfterThirtyMinutes()
    {
        var time = new MovingTime();
        var pauses = new List<double>();
        var fake = new Fake { Status = "generating" };

        var reading = await LookUpAsync(
            fake,
            delay: (pause, _) =>
            {
                pauses.Add(pause.TotalSeconds);
                time.Now += pause;
                return Task.CompletedTask;
            },
            time: time);

        Assert.Equal("the report was not ready in time", reading.Problem);
        Assert.Equal([5, 15, 30], pauses.Distinct());
        Assert.Equal(1800, pauses.Sum());
        Assert.Equal(1, fake.Deleted);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void TheNote_WarnsInTheFirstDaysOfAMonth(int day, bool warns)
    {
        var source = new AcronisUsageHistorySource(
            AcronisOptions.Create("https://acronis.invalid", "synthetic-client", "synthetic-secret"),
            time: new MovingTime { Now = new DateTimeOffset(2026, 12, day, 8, 0, 0, TimeSpan.Zero) });

        Assert.Equal(warns, source.Note.Contains("expect a longer wait"));
        Assert.Contains("30", source.Note);
    }

    private sealed class MovingTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => Now;

        public override long GetTimestamp() => Now.UtcTicks;
    }

    [Fact]
    public async Task AnUnreadableReport_IsStillDeleted()
    {
        var fake = new Fake { Content = "{}" };
        var reading = await LookUpAsync(fake);

        Assert.Equal(UsageHistoryStatus.Failed, reading.Status);
        Assert.Equal(1, fake.Deleted);
    }

    [Theory]
    [InlineData()]
    [InlineData("not-a-tenant")]
    [InlineData(Tenant, "not-a-tenant")]
    public async Task WithoutValidTenants_NothingIsSent(params string[] tenants)
    {
        var fake = new Fake();

        Assert.Equal(UsageHistoryStatus.Failed, (await LookUpAsync(fake, tenants)).Status);
        Assert.Equal(0, fake.Requests);
    }

    private static void AssertUnknown(UsageHistoryDay day, string reason)
    {
        Assert.All(
            new[] { day.Total, day.Backup, day.Microsoft365 },
            figure =>
            {
                Assert.Null(figure.Bytes);
                Assert.Equal(reason, figure.Problem);
            });
    }

    private static UsageHistoryDay One(params object[] rows) => Assert.Single(Read(rows));

    private static IReadOnlyList<UsageHistoryDay> Read(params object[] rows)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new { tenants = rows }));

        return AcronisUsageHistoryReader.Read(document.RootElement, Tenant, Period);
    }

    private static object Row(
        string name,
        long? bytes,
        long? effective = null,
        string unit = "bytes",
        string tenant = Tenant,
        string location = "a",
        int day = 0) =>
        new
        {
            name,
            date = new DateTimeOffset(Start.AddDays(day), TimeOnly.MinValue, TimeSpan.Zero).ToUnixTimeSeconds(),
            measurement_unit = unit,
            edition = "pck_per_workload",
            application = new { id = "app" },
            infra = new { id = location },
            tenant = new { id = tenant },
            usage = new
            {
                absolute = new { total = bytes },
                effective = new { total = effective ?? bytes }
            }
        };

    private static Task<UsageHistoryReading> LookUpAsync(
        Fake fake,
        string[]? tenants = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        CancellationToken cancellationToken = default,
        Action<string>? progress = null,
        TimeProvider? time = null) =>
        new AcronisUsageHistorySource(
                AcronisOptions.Create("https://acronis.invalid", "synthetic-client", "synthetic-secret"),
                options => AcronisUsageReportHttpPipeline.Create(options, fake),
                time,
                delay ?? ((_, _) => Task.CompletedTask))
            .ReadAsync(tenants ?? [Tenant], Period, cancellationToken, progress);

    private sealed class Fake : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _tenantOf = [];
        private readonly HashSet<string> _deleted = [];

        public int Requests { get; private set; }
        public int Created { get; private set; }
        public int Deleted => _deleted.Count;
        public string LastBody { get; private set; } = "";
        public string Status { get; init; } = "saved";
        public string? Content { get; init; }
        public Action? WhileCreating { get; init; }
        public int FailChecks { get; set; }
        public HttpStatusCode CheckStatus { get; init; } = HttpStatusCode.ServiceUnavailable;
        public int FailDeletes { get; set; }
        public bool DeletesAnyway { get; init; }
        public int FailCreateNumber { get; init; }
        public string CreateBody { get; init; } = "";
        public HttpStatusCode CreateStatus { get; init; } = HttpStatusCode.OK;
        public HttpStatusCode DeleteStatus { get; init; } = HttpStatusCode.OK;
        public HttpStatusCode AfterDelete { get; init; } = HttpStatusCode.NotFound;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests++;

            var parts = request.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

            if (parts[^1] == "token")
            {
                return Answer("""{"access_token":"t","token_type":"bearer","expires_on":4102444800}""");
            }

            if (request.Method == HttpMethod.Post)
            {
                LastBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                WhileCreating?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();

                if (CreateStatus != HttpStatusCode.OK || Created + 1 == FailCreateNumber)
                {
                    return Answer(
                        CreateBody,
                        CreateStatus == HttpStatusCode.OK ? HttpStatusCode.Forbidden : CreateStatus);
                }

                var id = $"report-{++Created}";

                using var body = JsonDocument.Parse(LastBody);
                _tenantOf[id] = body.RootElement.GetProperty("parameters").GetProperty("tenant_id").GetString()!;

                return Answer($$"""{"id":"{{id}}","version":1}""");
            }

            var report = parts[3];

            if (request.Method == HttpMethod.Delete && FailDeletes-- > 0)
            {
                if (DeletesAnyway)
                {
                    _deleted.Add(report);
                }

                return Answer("", HttpStatusCode.ServiceUnavailable);
            }

            if (parts.Length == 5 && FailChecks-- > 0)
            {
                return Answer("", CheckStatus);
            }

            if (request.Method == HttpMethod.Delete)
            {
                if (DeleteStatus == HttpStatusCode.OK)
                {
                    _deleted.Add(report);
                }

                return Answer("", DeleteStatus);
            }

            if (_deleted.Contains(report))
            {
                return Answer("", AfterDelete);
            }

            return parts.Length switch
            {
                4 => Answer("""{"version":2}"""),
                5 => Answer($$"""{"items":[{"id":"s","status":"{{Status}}","report_format":"json_v2_0"}]}"""),
                _ => Answer(Content ?? Report(_tenantOf[report]))
            };
        }

        private static string Report(string tenant) =>
            JsonSerializer.Serialize(new
            {
                tenants = new[] { 0, 1 }.SelectMany(day => new[]
                {
                    Row(Total, 300, tenant: tenant, day: day),
                    Row(Backup, 100, tenant: tenant, day: day),
                    Row(Cloud, 200, tenant: tenant, day: day)
                })
            });

        private static HttpResponseMessage Answer(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
