
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SupportToolkit.Core.Configuration;

/// <summary>
/// Persists non-secret SupportToolkit configuration as JSON.
///
/// Debug builds use local.config.json at the repository root.
/// Release builds use the current user's LocalApplicationData directory.
///
/// SUPPORTTOOLKIT_CONFIG overrides the default configuration location.
///
/// Authentication secrets are stored separately through ISecretStore.
/// </summary>
public sealed class JsonSupportToolkitConfigurationStore
    : ISupportToolkitConfigurationStore
{
    public const string ConfigurationPathEnvironmentVariable =
        "SUPPORTTOOLKIT_CONFIG";

    public const string DefaultConfigurationFileName =
        "local.config.json";

    private const string SolutionFileName =
        "SupportToolkit.slnx";

    private const string ApplicationDirectoryName =
        "SupportToolkit";

    private readonly JsonSerializerOptions _serializerOptions;
    private readonly ConfigurationFormat _format;
    private readonly TimeProvider _timeProvider;

    public string ConfigurationPath { get; }

    public JsonSupportToolkitConfigurationStore(
        string configurationPath)
        : this(configurationPath, ConfigurationFormat.Default)
    {
    }

    /// <summary>
    /// With another format than this build's, to test upgrades that do not
    /// exist yet.
    /// </summary>
    public JsonSupportToolkitConfigurationStore(
        string configurationPath,
        ConfigurationFormat format,
        TimeProvider? timeProvider = null)
    {
        _format = format ?? throw new ArgumentNullException(nameof(format));
        _timeProvider = timeProvider ?? TimeProvider.System;

        if (string.IsNullOrWhiteSpace(
                configurationPath))
        {
            throw new ArgumentException(
                "Configuration path cannot be empty.",
                nameof(configurationPath)
            );
        }

        ConfigurationPath =
            Path.GetFullPath(
                configurationPath
            );

        _serializerOptions =
            CreateSerializerOptions();
    }

    public static JsonSupportToolkitConfigurationStore
        CreateDefault(
            Func<string, string?>? environmentReader = null,
            string? currentDirectory = null,
            string? applicationDirectory = null,
            bool? isDevelopmentBuild = null)
    {
        environmentReader ??=
            Environment.GetEnvironmentVariable;

        var workingDirectory =
            string.IsNullOrWhiteSpace(
                currentDirectory)
                ? Directory.GetCurrentDirectory()
                : Path.GetFullPath(
                    currentDirectory
                );

        var configuredPath =
            environmentReader(
                ConfigurationPathEnvironmentVariable
            );

        if (!string.IsNullOrWhiteSpace(
                configuredPath))
        {
            var trimmedPath =
                configuredPath.Trim();

            var resolvedPath =
                Path.IsPathRooted(
                    trimmedPath)
                    ? trimmedPath
                    : Path.Combine(
                        workingDirectory,
                        trimmedPath
                    );

            return new JsonSupportToolkitConfigurationStore(
                resolvedPath
            );
        }

        var developmentBuild =
            isDevelopmentBuild
            ?? IsDevelopmentBuild();

        var configurationDirectory =
            GetApplicationConfigurationDirectory();

        if (developmentBuild)
        {
            var executableDirectory =
                string.IsNullOrWhiteSpace(
                    applicationDirectory)
                    ? AppContext.BaseDirectory
                    : Path.GetFullPath(
                        applicationDirectory
                    );

            var repositoryRoot =
                TryFindRepositoryRoot(
                    executableDirectory
                );

            if (repositoryRoot is not null)
            {
                configurationDirectory =
                    repositoryRoot;
            }
        }

        return new JsonSupportToolkitConfigurationStore(
            Path.Combine(
                configurationDirectory,
                DefaultConfigurationFileName
            )
        );
    }

    public async Task<SupportToolkitConfiguration> LoadAsync(
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(
                ConfigurationPath))
        {
            return new SupportToolkitConfiguration();
        }

        var text =
            await File.ReadAllTextAsync(
                ConfigurationPath,
                cancellationToken);

        var version =
            ReadFormat(text);

        if (version > _format.Current)
        {
            throw new ConfigurationTooNewException(
                ConfigurationPath,
                version,
                _format.Current);
        }

        SupportToolkitConfiguration? configuration;

        try
        {
            /*
             * A file in this build's format is read exactly as before.
             * An older one is upgraded in memory only: reading never
             * writes. The next save rewrites it in the current format,
             * keeping a copy of the older file first.
             */
            configuration =
                version == _format.Current
                    ? JsonSerializer.Deserialize<SupportToolkitConfiguration>(
                        text,
                        _serializerOptions)
                    : Upgraded(text, version)
                        .Deserialize<SupportToolkitConfiguration>(
                            _serializerOptions);
        }
        catch (JsonException exception)
        {
            // The path names the setting; the value is never repeated.
            throw new InvalidOperationException(
                "SupportToolkit configuration file has a setting with a value " +
                $"of the wrong type ({exception.Path ?? "unknown setting"}): " +
                ConfigurationPath,
                exception
            );
        }

        if (configuration is null)
        {
            throw new InvalidOperationException(
                "SupportToolkit configuration file was empty."
            );
        }

        NormalizeConfiguration(
            configuration
        );

        // What was read is now in this build's format.
        configuration.FormatVersion =
            _format.Current;

        return configuration;
    }

    /// <summary>
    /// The file's format. Broken JSON is reported with its line, never its
    /// content.
    /// </summary>
    private int ReadFormat(string text)
    {
        JsonDocument document;

        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                "SupportToolkit configuration file is invalid JSON" +
                (exception.LineNumber is { } line
                    ? $" (line {line + 1})"
                    : "") +
                ": " +
                ConfigurationPath,
                exception
            );
        }

        using (document)
        {
            return document.RootElement.ValueKind switch
            {
                JsonValueKind.Object => ConfigurationFormat.Read(
                    document.RootElement,
                    ConfigurationPath),
                JsonValueKind.Null => throw new InvalidOperationException(
                    "SupportToolkit configuration file was empty."),
                _ => throw new InvalidOperationException(
                    "SupportToolkit configuration file is not a JSON object: " +
                    ConfigurationPath)
            };
        }
    }

    private JsonObject Upgraded(string text, int version)
    {
        JsonObject root;

        try
        {
            root = JsonNode.Parse(text)!.AsObject();

            // Reads every setting, so a repeated one is found here.
            _ = root.ToJsonString();
        }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException(
                "SupportToolkit configuration file has a setting written twice, " +
                "so it cannot be upgraded; remove one of them: " +
                ConfigurationPath,
                exception
            );
        }

        _format.Upgrade(root, version);

        return root;
    }

    /// <summary>
    /// The format of the file on disk, or null when there is none or it
    /// cannot be told (a broken file is replaced as before).
    /// </summary>
    private async Task<int?> TryReadFormatOnDiskAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(ConfigurationPath))
        {
            return null;
        }

        try
        {
            return ReadFormat(
                await File.ReadAllTextAsync(
                    ConfigurationPath,
                    cancellationToken));
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public async Task SaveAsync(
        SupportToolkitConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(
            configuration
        );

        NormalizeConfiguration(
            configuration
        );

        var onDisk =
            await TryReadFormatOnDiskAsync(cancellationToken);

        // A newer build's file is never overwritten by an older build.
        if (onDisk > _format.Current)
        {
            throw new ConfigurationTooNewException(
                ConfigurationPath,
                onDisk.Value,
                _format.Current);
        }

        configuration.FormatVersion =
            _format.Current;

        var directory =
            Path.GetDirectoryName(
                ConfigurationPath
            );

        if (string.IsNullOrWhiteSpace(
                directory))
        {
            throw new InvalidOperationException(
                "SupportToolkit configuration directory " +
                "could not be resolved."
            );
        }

        Directory.CreateDirectory(
            directory
        );

        var temporaryPath =
            ConfigurationPath
            + ".tmp";

        try
        {
            var json =
                JsonSerializer.Serialize(
                    configuration,
                    _serializerOptions
                );

            await File.WriteAllTextAsync(
                temporaryPath,
                json,
                new UTF8Encoding(
                    encoderShouldEmitUTF8Identifier:
                        false
                ),
                cancellationToken
            );

            // The first save after an upgrade keeps the older file.
            if (onDisk < _format.Current)
            {
                File.Copy(
                    ConfigurationPath,
                    ConfigurationFormat.BackupPathFor(
                        ConfigurationPath,
                        _timeProvider.GetLocalNow()));
            }

            File.Move(
                temporaryPath,
                ConfigurationPath,
                overwrite:
                    true
            );
        }
        finally
        {
            if (File.Exists(
                    temporaryPath))
            {
                File.Delete(
                    temporaryPath
                );
            }
        }
    }

    private static void NormalizeConfiguration(
        SupportToolkitConfiguration configuration)
    {
        configuration.Connections ??=
            new SupportToolkitConnections();

        configuration.Connections.Acronis ??=
            new Dictionary<
                string,
                AcronisConnectionConfiguration>();

        configuration.Connections.Zendesk ??=
            new Dictionary<
                string,
                ZendeskConnectionConfiguration>();

        configuration.Connections.BusinessCentral ??=
            new Dictionary<
                string,
                BusinessCentralConnectionConfiguration>();

        configuration.Connections.ZendeskDeletion ??=
            new Dictionary<
                string,
                ZendeskDeletionConnectionConfiguration>();

        configuration.Profiles ??=
            new Dictionary<
                string,
                SupportToolkitProfile>();

        foreach (var profile in configuration.Profiles.Values)
        {
            profile.Modules ??=
                new Dictionary<
                    string,
                    SupportToolkitMode>();

            profile.MonitoringScope ??=
                new Dictionary<
                    string,
                    ModuleMonitoringScopeConfiguration>();

            profile.Review ??=
                new Dictionary<
                    string,
                    ModuleReviewConfiguration>();

            /*
             * Retired module entries are tolerated on load and dropped
             * on the next save, like the retired allowWrites property.
             * Connections and every other setting are left untouched.
             */
            foreach (var retired in profile.Modules.Keys
                         .Where(
                             key => RetiredModules.Contains(
                                 key.Trim(),
                                 StringComparer.OrdinalIgnoreCase))
                         .ToArray())
            {
                profile.Modules.Remove(retired);
            }

            /*
             * Settings this build does not recognise are kept (see
             * ConfigurationNode), except the ones retired on purpose.
             */
            if (profile.UnrecognizedSettings is not null)
            {
                foreach (var retired in profile.UnrecognizedSettings.Keys
                             .Where(
                                 key => RetiredProfileSettings.Contains(
                                     key,
                                     StringComparer.OrdinalIgnoreCase))
                             .ToArray())
                {
                    profile.UnrecognizedSettings.Remove(retired);
                }
            }
        }
    }

    /// <summary>
    /// Module commands that no longer exist. BackupHealth was retired
    /// in favour of BackupAggregator.
    /// </summary>
    private static readonly string[] RetiredModules =
    [
        "backup-health"
    ];

    /// <summary>
    /// Profile settings that no longer exist and are dropped on save
    /// instead of being kept as unrecognised. The old allowWrites switch
    /// was retired because its safeguards live elsewhere.
    /// </summary>
    private static readonly string[] RetiredProfileSettings =
    [
        "allowWrites"
    ];

    private static bool IsDevelopmentBuild()
    {
#if DEBUG
        return true;
#else
        return false;
#endif
    }

    private static string?
        TryFindRepositoryRoot(
            string startingDirectory)
    {
        var directory =
            new DirectoryInfo(
                startingDirectory
            );

        while (directory is not null)
        {
            var solutionPath =
                Path.Combine(
                    directory.FullName,
                    SolutionFileName
                );

            if (File.Exists(
                    solutionPath))
            {
                return directory.FullName;
            }

            directory =
                directory.Parent;
        }

        return null;
    }

    private static string
        GetApplicationConfigurationDirectory()
    {
        var localApplicationData =
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData
            );

        if (string.IsNullOrWhiteSpace(
                localApplicationData))
        {
            throw new InvalidOperationException(
                "Could not resolve the user's local application " +
                "data directory. Set SUPPORTTOOLKIT_CONFIG " +
                "to an explicit configuration file path."
            );
        }

        return Path.Combine(
            localApplicationData,
            ApplicationDirectoryName
        );
    }

    /// <summary>
    /// The file's JSON conventions, for settings read outside the store
    /// (ProviderSettings), so they read exactly as the store writes them.
    /// </summary>
    internal static JsonSerializerOptions SerializerOptions { get; } =
        CreateSerializerOptions();

    private static JsonSerializerOptions
        CreateSerializerOptions()
    {
        var options =
            new JsonSerializerOptions
            {
                PropertyNamingPolicy =
                    JsonNamingPolicy.CamelCase,

                WriteIndented =
                    true,

                DefaultIgnoreCondition =
                    JsonIgnoreCondition.WhenWritingNull
            };

        options.Converters.Add(
            new JsonStringEnumConverter(
                JsonNamingPolicy.CamelCase
            )
        );

        return options;
    }
}
