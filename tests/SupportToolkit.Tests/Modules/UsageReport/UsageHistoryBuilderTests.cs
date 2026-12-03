using SupportToolkit.Modules.UsageReport.Models;
using SupportToolkit.Modules.UsageReport.Services;

namespace SupportToolkit.Tests.Modules.UsageReport;

/// <summary>
/// Usage history: levels are never added over time, and a missing reading
/// never looks like a drop. Synthetic figures.
/// </summary>
public class UsageHistoryBuilderTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);

    [Fact]
    public void ADrop_IsFound_WithItsDates()
    {
        var total = Build(100, 120, 120, 30, 40)!.Total;

        Assert.Equal(new UsageHistoryPoint(Start, 100), total.First);
        Assert.Equal(new UsageHistoryPoint(Start.AddDays(4), 40), total.Last);
        Assert.Equal(-60, total.ChangeBytes);
        Assert.Equal(82, total.AverageBytes);
        Assert.Equal(new UsageHistoryPoint(Start.AddDays(1), 120), total.Peak);
        Assert.Equal(new UsageHistoryDrop(Start.AddDays(2), Start.AddDays(3), 90), total.LargestDrop);
        Assert.True(total.IsComplete && total.CoversEnds);
    }

    [Fact]
    public void AMissingDay_IsUnknown_AndNotADrop()
    {
        var total = Build(100, null, 100)!.Total;

        Assert.Equal((2, 1), (total.KnownDays, total.UnknownDays));
        Assert.Equal(100, total.AverageBytes);
        Assert.Null(total.LargestDrop);
        Assert.False(total.IsComplete);
        Assert.True(total.CoversEnds);
        Assert.Equal(["no usage recorded for the day"], total.Problems);
    }

    [Fact]
    public void AFallAcrossAGap_IsAChange_ButNotAOneDayDrop()
    {
        var total = Build(100, null, 10)!.Total;

        Assert.Equal(-90, total.ChangeBytes);
        Assert.Null(total.LargestDrop);
    }

    [Fact]
    public void ARecordedZero_IsADrop()
    {
        Assert.Equal(
            new UsageHistoryDrop(Start, Start.AddDays(1), 100),
            Build(100, 0)!.Total.LargestDrop);
    }

    [Fact]
    public void MissingEnds_AreSaid_AndTheKnownDaysAreNamed()
    {
        var total = Build(null, 100, 90, null)!.Total;

        Assert.False(total.CoversEnds);
        Assert.Equal(Start.AddDays(1), total.First!.Day);
        Assert.Equal(Start.AddDays(2), total.Last!.Day);
    }

    [Fact]
    public void Growth_HasNoDrop_AndOneKnownDayHasNoChange()
    {
        Assert.Null(Build(1, 2, 3)!.Total.LargestDrop);

        var single = Build(null, 5, null)!.Total;

        Assert.Null(single.ChangeBytes);
        Assert.Equal(5, single.Peak!.Bytes);
    }

    [Fact]
    public void NothingKnown_HasNoFigures()
    {
        var total = Build(null, null)!.Total;

        Assert.Equal(0, total.KnownDays);
        Assert.Null(total.First);
        Assert.Null(total.AverageBytes);
        Assert.Null(total.Peak);
        Assert.Null(total.ChangeBytes);
        Assert.False(total.IsComplete);
    }

    [Fact]
    public void Tenants_AreAdded_AndADayOneLacks_IsUnknown()
    {
        var history = UsageHistoryBuilder.Build(
            ["a", "b"],
            Period(3),
            Read(("A", Days(100, 100, 100)), ("b", Days(50, null, 40))))!;

        Assert.Equal([150m, null, 140m], history.Days.Select(day => day.Total.Bytes));
        Assert.Null(history.Total.LargestDrop);
    }

    [Fact]
    public void ATenantWithoutAnyReading_MakesEveryDayUnknown()
    {
        var history = UsageHistoryBuilder.Build(["a", "b"], Period(2), Read(("a", Days(100, 100))))!;

        Assert.Equal(0, history.Total.KnownDays);
    }

    [Fact]
    public void TheSameTenantTwice_IsCountedOnce()
    {
        var history = UsageHistoryBuilder.Build(["a", "A"], Period(1), Read(("a", Days(100))))!;

        Assert.Equal(100, history.Total.Last!.Bytes);
    }

    [Fact]
    public void ADayStatedTwice_IsUnknown()
    {
        var history = UsageHistoryBuilder.Build(
            ["a"],
            Period(1),
            Read(("a", [.. Days(100), .. Days(100)])))!;

        Assert.Equal(["usage recorded more than once for the day"], history.Total.Problems);
    }

    [Fact]
    public void ANegativeFigure_IsUnknown()
    {
        Assert.Equal(["negative usage recorded"], Build(-1)!.Total.Problems);
    }

    [Fact]
    public void FiguresAreSeparate_AndAnUnknownKeepsItsReason()
    {
        var day = new UsageHistoryDay(
            Start,
            new UsageMeasurement(100, null),
            UsageMeasurement.Unknown("the metric changed"),
            new UsageMeasurement(100, null));

        var history = UsageHistoryBuilder.Build(["a"], Period(1), Read(("a", [day])))!;

        Assert.True(history.Total.IsComplete);
        Assert.Equal(["the metric changed"], history.Backup.Problems);
    }

    [Fact]
    public void DaysOutsideThePeriod_AreIgnored()
    {
        var history = UsageHistoryBuilder.Build(["a"], Period(1), Read(("a", Days(100, 900))))!;

        Assert.Equal(100, history.Total.Peak!.Bytes);
    }

    [Theory]
    [InlineData(UsageHistoryStatus.NoHistoryForPeriod)]
    [InlineData(UsageHistoryStatus.NotSupported)]
    [InlineData(UsageHistoryStatus.Failed)]
    public void AnUnsuccessfulLookup_GivesNoHistory(UsageHistoryStatus status)
    {
        var reading = Read(("a", Days(100))) with { Status = status };

        Assert.Null(UsageHistoryBuilder.Build(["a"], Period(1), reading));
    }

    [Fact]
    public void NoTenant_GivesNoHistory()
    {
        Assert.Null(UsageHistoryBuilder.Build([], Period(1), Read()));
    }

    [Fact]
    public void TheDefaultPeriod_IsNinetyDays_EndingYesterdayUtc()
    {
        var period = UsageHistoryPeriod.Last(
            UsageHistoryPeriod.DefaultDays,
            new DateTimeOffset(2026, 4, 1, 0, 30, 0, TimeSpan.FromHours(2)));

        Assert.Equal(new DateOnly(2026, 3, 30), period.End);
        Assert.Equal(new DateOnly(2025, 12, 31), period.Start);
        Assert.Equal(90, period.Days);
    }

    [Fact]
    public void AnImpossiblePeriod_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => new UsageHistoryPeriod(Start, Start.AddDays(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => UsageHistoryPeriod.Last(0, DateTimeOffset.UnixEpoch));
    }

    private static UsageHistory? Build(params int?[] totals) =>
        UsageHistoryBuilder.Build(["a"], Period(totals.Length), Read(("a", Days(totals))));

    private static UsageHistoryPeriod Period(int days) => new(Start, Start.AddDays(days - 1));

    private static UsageHistoryDay[] Days(params int?[] totals) =>
        totals
            .Select((bytes, index) => (bytes, index))
            .Where(item => item.bytes is not null)
            .Select(item =>
            {
                var figure = new UsageMeasurement(item.bytes, null);

                return new UsageHistoryDay(Start.AddDays(item.index), figure, figure, figure);
            })
            .ToArray();

    private static UsageHistoryReading Read(params (string Tenant, UsageHistoryDay[] Days)[] tenants) =>
        new(
            UsageHistoryStatus.Read,
            tenants.ToDictionary(
                item => item.Tenant,
                item => (IReadOnlyList<UsageHistoryDay>)item.Days),
            null,
            []);
}
