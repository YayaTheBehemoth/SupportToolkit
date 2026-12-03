using System.Globalization;
using SupportToolkit.Modules.UsageReport.Models;

namespace SupportToolkit.Ui.Web;

/// <summary>
/// Where a history's lines go in the chart. An unknown day breaks the line:
/// nothing is drawn across it or at zero. A known day between two unknown
/// ones is a dot.
/// </summary>
public sealed class UsageHistoryChartModel
{
    public const int Width = 900;
    public const int Height = 220;

    private readonly IReadOnlyList<UsageHistoryDay> _days;

    public UsageHistoryChartModel(IReadOnlyList<UsageHistoryDay> days)
    {
        _days = days ?? throw new ArgumentNullException(nameof(days));

        Max = days
            .SelectMany(day => new[] { day.Total, day.Backup, day.Microsoft365 })
            .Max(figure => figure.Bytes) ?? 0m;
    }

    /// <summary>The highest known figure; the axis runs from zero to it.</summary>
    public decimal Max { get; }

    public double ColumnWidth => _days.Count == 0 ? Width : (double)Width / _days.Count;

    public double X(int index) => (index + 0.5) * ColumnWidth;

    public double Y(decimal bytes) =>
        Max == 0m ? Height : Height - ((double)(bytes / Max) * Height);

    /// <summary>One run of neighbouring known days per entry.</summary>
    public IReadOnlyList<IReadOnlyList<(double X, double Y)>> Runs(
        Func<UsageHistoryDay, UsageMeasurement> figure)
    {
        ArgumentNullException.ThrowIfNull(figure);

        var runs = new List<List<(double X, double Y)>>();
        var open = false;

        for (var index = 0; index < _days.Count; index++)
        {
            if (figure(_days[index]).Bytes is not { } bytes)
            {
                open = false;
                continue;
            }

            if (!open)
            {
                runs.Add([]);
                open = true;
            }

            runs[^1].Add((X(index), Y(bytes)));
        }

        return runs;
    }

    public static string Points(IReadOnlyList<(double X, double Y)> run) =>
        string.Join(' ', run.Select(point => $"{Number(point.X)},{Number(point.Y)}"));

    public static string Number(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);
}
