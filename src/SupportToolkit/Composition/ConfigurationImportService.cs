using SupportToolkit.Core.Configuration;
using SupportToolkit.Core.Secrets;

namespace SupportToolkit.Composition;

/// <summary>
/// What an import did, and what the imported settings still need on this
/// computer. Secrets are listed by name only; none is ever read out.
/// </summary>
public sealed record ConfigurationImportReport(
    ConfigurationImportResult Result,
    string? ActiveProfile,
    IReadOnlyList<MissingSecret> MissingSecrets,
    string? CheckProblem)
{
    public bool Imported => Result.Outcome == ConfigurationImportOutcome.Imported;

    /// <summary>The name of the file chosen in the page, when content was imported.</summary>
    public string? ChosenFileName { get; init; }

    /// <summary>
    /// Where the chosen file is still found, unchanged: copies the operator
    /// may delete (see HandedOverCopies).
    /// </summary>
    public IReadOnlyList<string> HandedOverCopies { get; init; } = [];

    /// <summary>The folders that were searched for them.</summary>
    public IReadOnlyList<string> SearchedFolders { get; init; } = [];
}

/// <summary>
/// Imports a settings file for an interface other than the console, with
/// the same importer as `configure import`, then reports what the new
/// settings need. It enters no secrets: that stays in the console.
/// </summary>
public sealed class ConfigurationImportService
{
    private readonly ISupportToolkitConfigurationStore _store;
    private readonly ISecretStore _secrets;
    private readonly TimeProvider? _time;
    private readonly HandedOverCopies _copies;

    /// <param name="applicationFolder">
    /// Where a handed-over file is put to be imported: the folder
    /// SupportToolkit.exe is in, as for Import config.cmd.
    /// </param>
    /// <param name="copyFolders">
    /// Where a file chosen in the page is looked for afterwards, so it can
    /// be deleted. By default the user's Downloads folder and Desktop.
    /// </param>
    public ConfigurationImportService(
        ISupportToolkitConfigurationStore store,
        ISecretStore secrets,
        string applicationFolder,
        TimeProvider? time = null,
        IEnumerable<string>? copyFolders = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationFolder);
        ApplicationFolder = Path.GetFullPath(applicationFolder);
        _time = time;

        // The settings and the application are never cleaned up.
        _copies = new HandedOverCopies(
            copyFolders ?? DefaultCopyFolders(),
            [Path.GetDirectoryName(Path.GetFullPath(store.ConfigurationPath))!, ApplicationFolder]);
    }

    /// <summary>
    /// Where a browser usually saves a file someone sent: Downloads (at its
    /// default place) and the Desktop.
    /// </summary>
    private static IEnumerable<string> DefaultCopyFolders()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (!string.IsNullOrWhiteSpace(profile))
        {
            yield return Path.Combine(profile, "Downloads");
        }

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        if (!string.IsNullOrWhiteSpace(desktop))
        {
            yield return desktop;
        }
    }

    public string ApplicationFolder { get; }

    public long MaxContentBytes => ConfigurationImporter.MaxContentBytes;

    /// <summary>Moves the one settings file in the application folder into place.</summary>
    public async Task<ConfigurationImportReport> ImportFromApplicationFolderAsync(
        CancellationToken cancellationToken = default) =>
        await ReportAsync(
            await Importer().ImportFromDirectoryAsync(ApplicationFolder, cancellationToken),
            cancellationToken);

    /// <summary>
    /// Puts settings handed over as content into place, then looks for the
    /// chosen file in Downloads and on the Desktop, so it can be deleted.
    /// </summary>
    public async Task<ConfigurationImportReport> ImportContentAsync(
        Stream content,
        string? chosenFileName = null,
        CancellationToken cancellationToken = default)
    {
        var report =
            await ReportAsync(
                await Importer().ImportContentAsync(content, cancellationToken),
                cancellationToken);

        if (!report.Imported
            || chosenFileName is null
            || report.Result.ContentFingerprint is not { } fingerprint)
        {
            return report;
        }

        return report with
        {
            ChosenFileName = chosenFileName,
            HandedOverCopies = _copies.Find(chosenFileName, fingerprint),
            SearchedFolders = _copies.SearchFolders
        };
    }

    /// <summary>
    /// Deletes one of the copies an import reported, if it still is an
    /// unchanged copy of what was imported.
    /// </summary>
    /// <returns>False, and nothing deleted, when it no longer is.</returns>
    public bool DeleteHandedOverCopy(ConfigurationImportReport report, string path)
    {
        ArgumentNullException.ThrowIfNull(report);

        return report.ChosenFileName is { } name
               && report.Result.ContentFingerprint is { } fingerprint
               && report.HandedOverCopies.Contains(path, StringComparer.OrdinalIgnoreCase)
               && _copies.Delete(path, name, fingerprint);
    }

    private ConfigurationImporter Importer() => new(_store, _time);

    private async Task<ConfigurationImportReport> ReportAsync(
        ConfigurationImportResult result,
        CancellationToken cancellationToken)
    {
        if (result.Outcome != ConfigurationImportOutcome.Imported)
        {
            return new ConfigurationImportReport(result, null, [], null);
        }

        try
        {
            var configuration = await _store.LoadAsync(cancellationToken);

            return new ConfigurationImportReport(
                result,
                configuration.Profiles.Keys.FirstOrDefault(
                    name => string.Equals(
                        name,
                        configuration.ActiveProfile?.Trim(),
                        StringComparison.OrdinalIgnoreCase)),
                await RequiredSecrets.FindMissingAsync(
                    configuration,
                    _secrets,
                    ProviderConnectionsComposition.All,
                    cancellationToken),
                null);
        }
        catch (InvalidOperationException exception)
        {
            // Imported, but what it needs could not be worked out.
            return new ConfigurationImportReport(result, null, [], exception.Message);
        }
    }
}
