using System.Globalization;
using SupportToolkit.Core.Configuration;
using SupportToolkit.Providers.Acronis;
using SupportToolkit.Providers.Acronis.Tenants.Dtos;
using SupportToolkit.Providers.Acronis.Transport;
using SupportToolkit.Providers.Acronis.Usage;
using SupportToolkit.Providers.Acronis.UsageReports;

namespace SupportToolkit.Cli.Commands;

public sealed record AcronisUsageHistoryOptions(
    string Tenant,
    int Days,
    string Level,
    int WaitMinutes,
    int Ago = 0);

/// <summary>
/// Developer-only: can a temporary usage report be created, read and
/// deleted through the API, and how long does that take?
///
/// It WRITES to Acronis: one report definition, deleted again. It uses the
/// profile's Acronis connection (decided November 30, 2026); what limits it
/// is the report transport, separate from the read-only one that finds the
/// tenant. It prints no names and no figures, and runs only interactively.
/// </summary>
public sealed class AcronisUsageHistoryDevCommand
{
    public const string Usage =
        "Usage: SupportToolkit dev acronis-usage-history --production " +
        "--tenant <whole name or id> [--days <1-400>] [--ago <days, 0-1500>] [--wait <minutes, 1-30>] " +
        "[--level accounts|all_customers|direct_partners|all_partners]";

    private static readonly string[] Levels =
        ["accounts", "all_customers", "direct_partners", "all_partners"];

    private readonly SupportToolkitConfigurationResolver _resolver;

    public AcronisUsageHistoryDevCommand(SupportToolkitConfigurationResolver resolver)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    }

    /// <summary>The arguments after the command's name, or null.</summary>
    public static AcronisUsageHistoryOptions? Parse(IReadOnlyList<string> args)
    {
        if (args.Count % 2 == 0
            || !string.Equals(args[0], "--production", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (var index = 1; index < args.Count; index += 2)
        {
            if (args[index].ToLowerInvariant() is not ("--tenant" or "--days" or "--wait" or "--level" or "--ago")
                || string.IsNullOrWhiteSpace(args[index + 1])
                || !values.TryAdd(args[index], args[index + 1].Trim()))
            {
                return null;
            }
        }

        var level = values.GetValueOrDefault("--level", "accounts");

        return values.TryGetValue("--tenant", out var tenant)
               && Levels.Contains(level)
               && Number("--days", "7", 400) is { } days
               && Number("--wait", "10", 30) is { } wait
               && Number("--ago", "0", 1500, 0) is { } ago
            ? new AcronisUsageHistoryOptions(tenant, days, level, wait, ago)
            : null;

        int? Number(string name, string fallback, int max, int min = 1) =>
            int.TryParse(
                values.GetValueOrDefault(name, fallback),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var number)
            && number >= min
            && number <= max
                ? number
                : null;
    }

    /// <summary>
    /// The one customer tenant meant, by ID or whole name (ignoring case).
    /// Null when none or several match.
    /// </summary>
    public static TenantDto? Find(IReadOnlyList<TenantDto> tenants, string wanted)
    {
        var matches =
            tenants
                .Where(tenant =>
                    string.Equals(tenant.Kind, "customer", StringComparison.OrdinalIgnoreCase)
                    && Guid.TryParse(tenant.Id, out _)
                    && (string.Equals(tenant.Id, wanted, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(tenant.Name.Trim(), wanted, StringComparison.OrdinalIgnoreCase)))
                .ToArray();

        return matches.Length == 1 ? matches[0] : null;
    }

    public async Task<int> RunAsync(TextWriter output, AcronisUsageHistoryOptions options)
    {
        if (Console.IsInputRedirected)
        {
            await Console.Error.WriteLineAsync(
                "This command asks for confirmation and runs only interactively.");
            return 1;
        }

        var connection = await _resolver.GetAcronisConnectionAsync();

        output.WriteLine("This creates ONE temporary usage report in Acronis, reads it and deletes it.");
        output.WriteLine("It asks Acronis to email nobody. It uses the active profile's Acronis connection.");

        using var stop = new CancellationTokenSource();

        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };

        Console.CancelKeyPress += onCancel;

        try
        {
            TenantDto? tenant;
            IReadOnlyList<AcronisTenantUsage> current = [];

            using (var session = AcronisReadSession.Create(connection))
            {
                tenant = Find(
                    await session.Provider.GetTenantsAsync(stop.Token),
                    options.Tenant);

                if (tenant is not null)
                {
                    var usage = await session.UsageProvider.GetUsagesAsync([tenant.Id], stop.Token);

                    current = usage.ByTenant.Values.SelectMany(rows => rows).ToArray();
                }
            }

            if (tenant is null)
            {
                await Console.Error.WriteLineAsync(
                    "Not exactly one customer tenant has that ID or whole name. Nothing was created.");
                return 1;
            }

            output.Write("One customer tenant matched. Type CREATE to go on: ");

            if (Console.ReadLine() != "CREATE" || stop.IsCancellationRequested)
            {
                output.WriteLine("Nothing was created.");
                return 1;
            }

            output.WriteLine(
                $"Working, for up to {options.WaitMinutes} minute(s). " +
                "Ctrl+C stops the wait and still deletes the report.");

            var acronis = AcronisOptions.Create(
                connection.DatacenterUrl,
                connection.ClientId,
                connection.ClientSecret);

            using var http = AcronisUsageReportHttpPipeline.Create(acronis);

            return Write(
                output,
                await new AcronisUsageReportProbe(new AcronisUsageReportClient(http, acronis))
                    .RunAsync(
                        tenant.Id,
                        options.Level,
                        options.Days,
                        TimeSpan.FromMinutes(options.WaitMinutes),
                        stop.Token,
                        options.Ago == 0 ? current : NamesOnly(current),
                        options.Ago));
        }
        catch (OperationCanceledException)
        {
            output.WriteLine("Stopped or timed out while finding the tenant. Nothing was created.");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    /// <summary>
    /// Without the figures: a window in the past is not compared with
    /// current usage.
    /// </summary>
    private static AcronisTenantUsage[] NamesOnly(IReadOnlyList<AcronisTenantUsage> usages) =>
        usages.Select(usage => usage with { Value = null }).ToArray();

    /// <summary>Exit code 0 only when created, read and deleted.</summary>
    public static int Write(TextWriter output, AcronisUsageReportProbeResult result)
    {
        var created = result.CreateOutcomeUnknown ? "UNKNOWN" : YesNo(result.Created);

        var deleted = result.Deleted
            ? "yes"
            : result.Created ? "NO" : result.CreateOutcomeUnknown ? "UNKNOWN" : "nothing to delete";

        output.WriteLine();
        output.WriteLine($"Created:    {created}{Took(result.CreateTook)}");
        output.WriteLine($"Ready:      {YesNo(result.ReadyAfter is not null)}{Took(result.ReadyAfter)}");
        output.WriteLine($"Downloaded: {YesNo(result.Downloaded)}");
        output.WriteLine($"Deleted:    {deleted}");

        if (result.Deleted)
        {
            output.WriteLine($"  afterwards: report {result.ReportAfterDelete}, saved copy {result.StoredAfterDelete ?? "none seen"}");
        }

        output.WriteLine(
            $"Statuses:   {(result.Statuses.Count == 0 ? "none" : string.Join("; ", result.Statuses))}");

        if (result.Problem is not null)
        {
            output.WriteLine($"Problem:    {result.Problem}");
        }

        if (result.CreateOutcomeUnknown)
        {
            output.WriteLine(
                "The report may or may not exist. Check the usage reports in the Acronis portal.");
        }

        if (result.ReportId is not null)
        {
            output.WriteLine(
                $"DELETE FAILED ({result.DeleteProblem}): report {result.ReportId} may still exist in Acronis.");
        }

        if (result.Findings.Count > 0)
        {
            output.WriteLine();
            output.WriteLine("ROWS (metric names, coverage and checks; no figures)");

            foreach (var line in result.Findings)
            {
                output.WriteLine("  " + line);
            }
        }

        if (result.Shape.Count > 0)
        {
            output.WriteLine();
            output.WriteLine("FIELDS (names, types, counts and dates; no values)");

            foreach (var line in result.Shape)
            {
                output.WriteLine("  " + line);
            }
        }

        return result is { Created: true, Downloaded: true, Deleted: true } ? 0 : 2;

        static string YesNo(bool value) => value ? "yes" : "no";

        static string Took(TimeSpan? time) =>
            time is { } value
                ? $" ({value.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s)"
                : "";
    }
}
