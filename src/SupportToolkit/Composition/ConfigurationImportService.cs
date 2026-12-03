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

    /// <param name="applicationFolder">
    /// Where a handed-over file is put to be imported: the folder
    /// SupportToolkit.exe is in, as for Import config.cmd.
    /// </param>
    public ConfigurationImportService(
        ISupportToolkitConfigurationStore store,
        ISecretStore secrets,
        string applicationFolder,
        TimeProvider? time = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationFolder);
        ApplicationFolder = Path.GetFullPath(applicationFolder);
        _time = time;
    }

    public string ApplicationFolder { get; }

    public long MaxContentBytes => ConfigurationImporter.MaxContentBytes;

    /// <summary>Moves the one settings file in the application folder into place.</summary>
    public async Task<ConfigurationImportReport> ImportFromApplicationFolderAsync(
        CancellationToken cancellationToken = default) =>
        await ReportAsync(
            await Importer().ImportFromDirectoryAsync(ApplicationFolder, cancellationToken),
            cancellationToken);

    /// <summary>Puts settings handed over as content into place.</summary>
    public async Task<ConfigurationImportReport> ImportContentAsync(
        Stream content,
        CancellationToken cancellationToken = default) =>
        await ReportAsync(
            await Importer().ImportContentAsync(content, cancellationToken),
            cancellationToken);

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
