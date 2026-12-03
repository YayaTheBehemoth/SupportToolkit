using SupportToolkit.Composition;
using SupportToolkit.Core.Configuration;
using SupportToolkit.Modules.UsageReport.Fixtures;
using SupportToolkit.Modules.UsageReport.Models;
using SupportToolkit.Modules.UsageReport.Production;
using SupportToolkit.Modules.UsageReport.Services;
using SupportToolkit.Ui.Web;
using static SupportToolkit.Tests.Ui.Web.StatusTestSupport;

namespace SupportToolkit.Tests.Modules.UsageReport;

/// <summary>
/// History is looked up only when asked for, one at a time, from the
/// systems the report came from, and always gets to clean up.
/// </summary>
public class UsageHistoryLookupTests
{
    [Fact]
    public async Task GeneratingAReport_LooksUpNoHistory()
    {
        var (session, source, _) = await GeneratedAsync();

        Assert.Equal(0, source.Calls);
        Assert.Null(session.GetHistory(Row(session)));
    }

    [Fact]
    public async Task ALookup_IsForThatRowsTenants_AndIsKept()
    {
        var (session, source, _) = await GeneratedAsync();
        var row = Row(session);

        var lookup = await session.LookUpHistoryAsync(row, 10);

        Assert.Equal(UsageHistoryStatus.Read, lookup!.Status);
        Assert.Equal(row.TenantIds, source.Tenants);
        Assert.Equal(10, lookup.History!.Period.Days);
        Assert.Same(lookup, session.GetHistory(row));
        Assert.Same(lookup, await session.LookUpHistoryAsync(row, 10));
        Assert.Equal(1, source.Calls);
    }

    [Fact]
    public async Task AnotherPeriod_OrAFailedLookup_IsAskedForAgain()
    {
        var (session, source, _) = await GeneratedAsync();
        var row = Row(session);

        source.Status = UsageHistoryStatus.Failed;
        Assert.Null((await session.LookUpHistoryAsync(row, 10))!.History);

        source.Status = UsageHistoryStatus.Read;
        Assert.NotNull((await session.LookUpHistoryAsync(row, 10))!.History);
        await session.LookUpHistoryAsync(row, 20);

        Assert.Equal(3, source.Calls);
    }

    [Fact]
    public async Task ARowWithoutTenants_OrFromAnotherReport_CannotBeLookedUp()
    {
        var (session, source, _) = await GeneratedAsync();
        var old = Row(session);
        var noTenant = session.CurrentReport!.Rows.First(row => row.TenantIds.Count == 0);

        Assert.False(session.CanLookUpHistory(noTenant));
        Assert.Null(await session.LookUpHistoryAsync(noTenant, 10));

        await session.GenerateAsync();

        Assert.False(session.CanLookUpHistory(old));
        Assert.Null(await session.LookUpHistoryAsync(old, 10));
        Assert.Equal(0, source.Calls);
    }

    [Fact]
    public async Task ASystemWithoutHistory_OffersNoLookup()
    {
        var (session, _, _) = await GeneratedAsync(withHistory: false);

        Assert.False(session.CanLookUpHistory(Row(session)));
        Assert.Null(await session.LookUpHistoryAsync(Row(session), 10));
    }

    [Fact]
    public async Task OnlyOneLookup_RunsAtATime()
    {
        var (session, source, _) = await GeneratedAsync();
        source.Hold = new TaskCompletionSource();

        var first = session.LookUpHistoryAsync(Row(session), 10);

        Assert.Null(await session.LookUpHistoryAsync(Row(session, 1), 10));

        source.Hold.SetResult();
        Assert.NotNull(await first);
        Assert.NotNull(await session.LookUpHistoryAsync(Row(session, 1), 10));
    }

    [Fact]
    public async Task ANewReport_DoesNotGetAnOldReportsHistory()
    {
        var (session, source, _) = await GeneratedAsync();
        source.Hold = new TaskCompletionSource();

        var running = session.LookUpHistoryAsync(Row(session), 10);
        await session.GenerateAsync();
        source.Hold.SetResult();
        await running;

        Assert.Null(session.GetHistory(Row(session)));
    }

    [Fact]
    public async Task TheSource_IsTheOneTheReportCameFrom()
    {
        var (session, first, setup) = await GeneratedAsync();

        // As after a profile switch: the next run would open another one.
        var second = new FakeSource();
        setup.Source = second;

        await session.LookUpHistoryAsync(Row(session), 10);

        Assert.Equal((1, 0), (first.Calls, second.Calls));
    }

    [Fact]
    public async Task WhatMayRemain_IsKept_AlsoAfterANewReport()
    {
        var (session, source, _) = await GeneratedAsync();
        source.Notices = ["something may remain"];

        await session.LookUpHistoryAsync(Row(session), 10);
        await session.GenerateAsync();

        Assert.Equal(["something may remain"], session.HistoryNotices);
    }

    [Fact]
    public async Task ASourceThatThrows_IsAFailedLookup_AndSaysCleanupIsUnknown()
    {
        var (session, source, _) = await GeneratedAsync();
        source.Throw = new IOException("secret detail");

        var lookup = await session.LookUpHistoryAsync(Row(session), 10);

        Assert.Equal(UsageHistoryStatus.Failed, lookup!.Status);
        Assert.DoesNotContain("secret", lookup.Problem);
        Assert.Single(session.HistoryNotices);

        source.Throw = null;
        Assert.Equal(
            UsageHistoryStatus.Read,
            (await session.LookUpHistoryAsync(Row(session), 10))!.Status);
    }

    [Fact]
    public async Task TheWebLookup_RunsInTheBackground_AndCanBeCancelled()
    {
        var (session, source, _) = await GeneratedAsync();
        var web = new UsageHistoryWebSession(session);
        var row = Row(session);

        source.WaitForCancel = true;

        Assert.True(web.Start(row, 10));
        Assert.Same(row, web.Row);
        Assert.False(web.Start(Row(session, 1), 10));

        await source.Started.Task;
        Assert.Equal("Working on it", web.Step);
        web.Cancel();

        Assert.True(await web.CloseAsync(TimeSpan.FromSeconds(10)));
        Assert.Null(web.Row);
        Assert.True(source.CleanedUp);
        Assert.Equal(UsageHistoryStatus.Failed, session.GetHistory(row)!.Status);
    }

    [Fact]
    public async Task Exiting_WaitsForTheCleanup_AndStartsNothingMore()
    {
        var (session, source, _) = await GeneratedAsync();
        var web = new UsageHistoryWebSession(session);
        var output = new StringWriter();

        source.WaitForCancel = true;
        source.Notices = ["report-1 may still exist"];
        web.Start(Row(session), 10);
        await source.Started.Task;

        await WebHostRunner.CloseHistoryAsync(web, output, TimeSpan.FromSeconds(10));

        Assert.True(source.CleanedUp);
        Assert.Contains("leave this window open", output.ToString());
        Assert.Contains("report-1 may still exist", output.ToString());
        Assert.False(web.Start(Row(session), 10));
    }

    [Fact]
    public async Task ExitingWithoutALookup_SaysNothing()
    {
        var (session, _, _) = await GeneratedAsync();
        var output = new StringWriter();

        await WebHostRunner.CloseHistoryAsync(new UsageHistoryWebSession(session), output, TimeSpan.Zero);

        Assert.Empty(output.ToString());
    }

    [Fact]
    public async Task ExitingWhenTheCleanupHangs_SaysWhatMayRemain()
    {
        var (session, source, _) = await GeneratedAsync();
        var web = new UsageHistoryWebSession(session);
        var output = new StringWriter();

        source.Hold = new TaskCompletionSource();
        web.Start(Row(session), 10);
        await source.Started.Task;

        await WebHostRunner.CloseHistoryAsync(web, output, TimeSpan.FromMilliseconds(50));

        Assert.Contains("may still exist", output.ToString());
        source.Hold.SetResult();
    }

    [Fact]
    public async Task TheFixture_HasHistory_WithADropAndAMissingDay()
    {
        var period = new UsageHistoryPeriod(new DateOnly(2026, 1, 1), new DateOnly(2026, 3, 31));

        var reading = await new FixtureUsageHistorySource((_, _) => Task.CompletedTask)
            .ReadAsync(["a"], period);

        var history = UsageHistoryBuilder.Build(["a"], period, reading)!;

        Assert.Equal(1, history.Total.UnknownDays);
        Assert.NotNull(history.Backup.LargestDrop);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("acronis", true)]
    [InlineData("duplicati", false)]
    public async Task HistoryFollowsTheProfilesBackupSystem(string? provider, bool hasHistory)
    {
        var configuration = FullConfiguration(SupportToolkitMode.Production);

        if (provider is not null)
        {
            configuration.Profiles["work"].Backup = new BackupSelectionConfiguration { Provider = provider };
        }

        var (_, _, resolver) = Create(configuration, FullSecrets());

        var source = await UsageReportComposition.Systems(resolver).OpenHistory!(default);

        Assert.Equal(hasHistory, source is AcronisUsageHistorySource);
        Assert.Equal(hasHistory, source is not null);
    }

    private static UsageReportRow Row(UsageReportSession session, int index = 0) =>
        session.CurrentReport!.Rows.Where(row => row.TenantIds.Count > 0).ElementAt(index);

    private static async Task<(UsageReportSession, FakeSource, Setup)> GeneratedAsync(bool withHistory = true)
    {
        var source = new FakeSource();
        var setup = new Setup { Source = withHistory ? source : null };
        var session = new UsageReportSession(new UsageReportWorkflow(setup));

        await session.GenerateAsync();

        return (session, source, setup);
    }

    private sealed class Setup : IUsageReportSetup
    {
        private readonly FixtureUsageReportSetup _fixture = new();

        public FakeSource? Source { get; set; }

        public Task<SupportToolkitMode> GetModeAsync(CancellationToken cancellationToken) =>
            _fixture.GetModeAsync(cancellationToken);

        public Task<UsageReportAvailability> GetAvailabilityAsync(CancellationToken cancellationToken) =>
            _fixture.GetAvailabilityAsync(cancellationToken);

        public async Task<UsageReportRun> OpenAsync(CancellationToken cancellationToken) =>
            await _fixture.OpenAsync(cancellationToken) with { History = Source };
    }

    private sealed class FakeSource : IUsageHistorySource
    {
        public int Calls { get; private set; }
        public IReadOnlyCollection<string> Tenants { get; private set; } = [];
        public UsageHistoryStatus Status { get; set; } = UsageHistoryStatus.Read;
        public IReadOnlyList<string> Notices { get; set; } = [];
        public Exception? Throw { get; set; }
        public TaskCompletionSource? Hold { get; set; }
        public bool WaitForCancel { get; set; }
        public bool CleanedUp { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<UsageHistoryReading> ReadAsync(
            IReadOnlyCollection<string> tenantIds,
            UsageHistoryPeriod period,
            CancellationToken cancellationToken = default,
            Action<string>? progress = null)
        {
            Calls++;
            progress?.Invoke("Working on it");
            Tenants = tenantIds;
            Started.TrySetResult();

            if (Throw is not null)
            {
                throw Throw;
            }

            if (Hold is not null)
            {
                await Hold.Task;
            }

            var status = Status;

            if (WaitForCancel)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    await Task.Delay(50, CancellationToken.None);
                    CleanedUp = true;
                    status = UsageHistoryStatus.Failed;
                }
            }

            return new UsageHistoryReading(
                status,
                new Dictionary<string, IReadOnlyList<UsageHistoryDay>>(),
                null,
                Notices);
        }
    }
}
