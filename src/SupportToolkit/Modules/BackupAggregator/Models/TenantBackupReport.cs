namespace SupportToolkit.Modules.BackupAggregator.Models;

/// <summary>
/// Consolidated backup-reporting result for one tenant.
/// </summary>
public sealed class TenantBackupReport
{
    public required string TenantName { get; init; }

    public required IReadOnlyList<BackupReportEntry> Entries { get; init; }

    public int RowsChecked =>
        Entries.Count;

    public int HealthyRowsSuppressed =>
        Entries.Count(
            entry =>
                entry.Classification
                == BackupReportEntryClassification.Healthy
        );

    public int FindingsCount =>
        Entries.Count(
            entry =>
                entry.Classification
                == BackupReportEntryClassification.NeedsReview
        );

    public int UnknownRowsCount =>
        Entries.Count(
            entry =>
                entry.Classification
                == BackupReportEntryClassification.Unknown
        );

    public int InProgressCount =>
        Entries.Count(
            entry =>
                entry.IsInProgress
        );

    /// <summary>
    /// Resources counted as healthy while a backup is still running:
    /// they had an earlier successful backup, so they are not findings,
    /// but their current result is not final.
    /// </summary>
    public IReadOnlyList<BackupReportEntry> InProgressHealthyRows =>
        Entries
            .Where(
                entry =>
                    entry.IsInProgress
                    && entry.Classification
                    == BackupReportEntryClassification.Healthy
            )
            .ToList()
            .AsReadOnly();

    public bool RequiresReview =>
        FindingsCount > 0
        || UnknownRowsCount > 0;

    public IReadOnlyList<BackupReportEntry> Findings =>
        Entries
            .Where(
                entry =>
                    entry.Classification
                    == BackupReportEntryClassification.NeedsReview
            )
            .ToList()
            .AsReadOnly();

    public IReadOnlyList<BackupReportEntry> UnknownRows =>
        Entries
            .Where(
                entry =>
                    entry.Classification
                    == BackupReportEntryClassification.Unknown
            )
            .ToList()
            .AsReadOnly();
}