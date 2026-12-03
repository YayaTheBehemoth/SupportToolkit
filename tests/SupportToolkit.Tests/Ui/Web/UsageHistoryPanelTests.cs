using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SupportToolkit.Core.Configuration;
using SupportToolkit.Modules.UsageReport.Fixtures;
using SupportToolkit.Modules.UsageReport.Models;
using SupportToolkit.Modules.UsageReport.Services;
using SupportToolkit.Ui.Web;
using SupportToolkit.Ui.Web.Components.Pages;

namespace SupportToolkit.Tests.Ui.Web;

/// <summary>
/// The history panel: the button before, the figures after, and a chart
/// that never draws across an unknown day.
/// </summary>
public class UsageHistoryPanelTests
{
    private static readonly UsageSystemNames Names = new("Example Backup", "Example Billing");

    [Fact]
    public async Task BeforeALookup_ItOffersOne_AndSaysWhatItDoes()
    {
        var (web, row) = await GeneratedAsync();
        var html = await RenderAsync(web, row);

        Assert.Contains("Look up usage history", html);
        Assert.Contains("Synthetic history", html);
        Assert.DoesNotContain("<svg", html);
    }

    [Fact]
    public async Task AfterALookup_ItShowsTheFigures_TheChartAndTheUnknownDay()
    {
        var (web, row) = await GeneratedAsync();
        await web.Report.LookUpHistoryAsync(row, 30);

        var html = await RenderAsync(web, row);

        Assert.Contains("<svg", html);
        Assert.Contains("Largest one-day drop", html);
        Assert.Contains("1 of 30 days is unknown.", html);
        Assert.Contains("no usage recorded for the day", html);
        Assert.Equal(2, Count(html, "line total"));
        Assert.Equal(30, Count(html, "class=\"hit\""));
    }

    [Fact]
    public async Task AnUnsuccessfulLookup_SaysWhy_AndShowsNoFigures()
    {
        var (web, row) = await GeneratedAsync(new Answer(UsageHistoryStatus.NoHistoryForPeriod, "try a later start"));
        await web.Report.LookUpHistoryAsync(row, 30);

        var html = await RenderAsync(web, row);

        Assert.Contains("try a later start", html);
        Assert.DoesNotContain("<svg", html);
    }

    [Fact]
    public async Task EveryDayUnknown_DrawsNoChart_AndNoZero()
    {
        var (web, row) = await GeneratedAsync(new Answer(UsageHistoryStatus.Read, null));
        await web.Report.LookUpHistoryAsync(row, 30);

        var html = await RenderAsync(web, row);

        Assert.Contains("30 of 30 days are unknown.", html);
        Assert.DoesNotContain("<svg", html);
        Assert.DoesNotContain("0.00 GB", html);
    }

    [Fact]
    public async Task ASystemWithoutHistory_IsNamed_AndOffersNothing()
    {
        var (web, row) = await GeneratedAsync(null, withHistory: false);
        var html = await RenderAsync(web, row);

        Assert.Contains("Example Backup keeps no usage history that can be read.", html);
        Assert.DoesNotContain("<button", html);
    }

    [Fact]
    public void TheChart_BreaksAtUnknownDays_AndStartsAtZero()
    {
        var model = new UsageHistoryChartModel([Day(0, 100), Day(1, 50), Day(2, null), Day(3, 25)]);
        var runs = model.Runs(day => day.Total);

        Assert.Equal([2, 1], runs.Select(run => run.Count));
        Assert.Equal(0, model.Y(100));
        Assert.Equal(UsageHistoryChartModel.Height, model.Y(0));
        Assert.Equal("112.5,0 337.5,110", UsageHistoryChartModel.Points(runs[0]));
    }

    [Fact]
    public void TheChart_WithOnlyZeroes_IsOnTheBaseline()
    {
        Assert.Equal(UsageHistoryChartModel.Height, new UsageHistoryChartModel([Day(0, 0)]).Y(0));
    }

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    private static UsageHistoryDay Day(int offset, decimal? bytes)
    {
        var figure = bytes is null ? UsageMeasurement.Unknown("x") : new UsageMeasurement(bytes, null);

        return new UsageHistoryDay(new DateOnly(2026, 1, 1).AddDays(offset), figure, figure, figure);
    }

    private static async Task<string> RenderAsync(UsageReportWebSession web, UsageReportRow row)
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<UsageHistoryPanel>(
                ParameterView.FromDictionary(
                    new Dictionary<string, object?>
                    {
                        ["Row"] = row,
                        ["Web"] = web,
                        ["Systems"] = Names
                    })))
            .ToHtmlString());
    }

    private static async Task<(UsageReportWebSession Web, UsageReportRow Row)> GeneratedAsync(
        IUsageHistorySource? source = null,
        bool withHistory = true)
    {
        var session = new UsageReportSession(
            new UsageReportWorkflow(
                new Setup(
                    withHistory
                        ? source ?? new FixtureUsageHistorySource((_, _) => Task.CompletedTask)
                        : null)));

        await session.GenerateAsync();

        return (
            new UsageReportWebSession(session, new ProgressFeed()),
            session.CurrentReport!.Rows.First(row => row.TenantIds.Count > 0));
    }

    private sealed class Answer(UsageHistoryStatus status, string? problem) : IUsageHistorySource
    {
        public Task<UsageHistoryReading> ReadAsync(
            IReadOnlyCollection<string> tenantIds,
            UsageHistoryPeriod period,
            CancellationToken cancellationToken = default,
            Action<string>? progress = null) =>
            Task.FromResult(
                new UsageHistoryReading(
                    status,
                    new Dictionary<string, IReadOnlyList<UsageHistoryDay>>(),
                    problem,
                    []));
    }

    private sealed class Setup(IUsageHistorySource? source) : IUsageReportSetup
    {
        private readonly FixtureUsageReportSetup _fixture = new();

        public Task<SupportToolkitMode> GetModeAsync(CancellationToken cancellationToken) =>
            _fixture.GetModeAsync(cancellationToken);

        public Task<UsageReportAvailability> GetAvailabilityAsync(CancellationToken cancellationToken) =>
            _fixture.GetAvailabilityAsync(cancellationToken);

        public async Task<UsageReportRun> OpenAsync(CancellationToken cancellationToken) =>
            await _fixture.OpenAsync(cancellationToken) with { History = source };
    }
}
