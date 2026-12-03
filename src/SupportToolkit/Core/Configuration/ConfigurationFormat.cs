using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SupportToolkit.Core.Configuration;

/// <summary>
/// The settings file's format version, and how older formats are upgraded.
///
/// Changes to the file are additive whenever possible: a new setting needs
/// no new format, because older builds keep settings they do not know (see
/// ConfigurationNode). Only a change an older build would misread, such as a
/// renamed or restructured setting, raises Current, together with the
/// upgrade from the previous format. The upgrade runs on the file as it was
/// written, before it is read, so the rest of the code only ever sees the
/// current format.
///
/// A file without formatVersion is format 1: every file written before the
/// version existed.
/// </summary>
public sealed class ConfigurationFormat
{
    public const string PropertyName = "formatVersion";

    public const int First = 1;

    /// <summary>
    /// The format this build writes. No upgrades exist yet.
    /// </summary>
    public static ConfigurationFormat Default { get; } =
        new(First, new Dictionary<int, Action<JsonObject>>());

    /// <param name="current">The format this build reads and writes.</param>
    /// <param name="upgrades">
    /// For each older format N, the step from N to N + 1, applied to the
    /// file's JSON in place.
    /// </param>
    public ConfigurationFormat(
        int current,
        IReadOnlyDictionary<int, Action<JsonObject>> upgrades)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(current, First);
        ArgumentNullException.ThrowIfNull(upgrades);

        for (var version = First; version < current; version++)
        {
            if (!upgrades.ContainsKey(version))
            {
                throw new ArgumentException(
                    $"No upgrade from settings format {version} to {version + 1}.",
                    nameof(upgrades));
            }
        }

        Current = current;
        Upgrades = upgrades;
    }

    public int Current { get; }

    public IReadOnlyDictionary<int, Action<JsonObject>> Upgrades { get; }

    /// <summary>
    /// The file's format, or the reason it cannot be told. Never includes
    /// the value itself.
    /// </summary>
    internal static int Read(JsonElement root, string path)
    {
        if (!root.TryGetProperty(PropertyName, out var value))
        {
            return First;
        }

        if (value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var version)
            && version >= First)
        {
            return version;
        }

        throw new InvalidOperationException(
            $"SupportToolkit configuration file has an unusable {PropertyName} " +
            $"(it must be a whole number of {First} or more): {path}");
    }

    /// <summary>
    /// Upgrades the file's JSON, in place, from its format to Current.
    /// </summary>
    internal void Upgrade(JsonObject root, int from)
    {
        for (var version = from; version < Current; version++)
        {
            Upgrades[version](root);
        }

        root[PropertyName] = Current;
    }

    /// <summary>
    /// Where a copy of the settings is kept before they are replaced:
    /// next to them, stamped with the local time, never overwriting one.
    /// </summary>
    internal static string BackupPathFor(string targetPath, DateTimeOffset localNow)
    {
        var stamp = localNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var path = $"{targetPath}.bak-{stamp}";

        for (var counter = 2; File.Exists(path); counter++)
        {
            path = $"{targetPath}.bak-{stamp}-{counter}";
        }

        return path;
    }
}

/// <summary>
/// The settings file was written by a newer SupportToolkit, in a format this
/// build cannot read safely. It is neither read nor overwritten.
/// </summary>
public sealed class ConfigurationTooNewException(
    string path,
    int fileVersion,
    int supportedVersion)
    : InvalidOperationException(
        "SupportToolkit's settings file was written by a newer version of " +
        $"SupportToolkit (settings format {fileVersion}; this version reads " +
        $"format {supportedVersion} or older). Update SupportToolkit, or put " +
        "back an older copy of the settings (the .bak- files next to it): " +
        path)
{
    public int FileVersion { get; } = fileVersion;

    public int SupportedVersion { get; } = supportedVersion;
}
