using System.Security.Cryptography;

namespace SupportToolkit.Core.Configuration;

/// <summary>
/// Finds, and on request deletes, the copy of a settings file that was
/// handed over as content (chosen in the web page), which an import cannot
/// move because it never learns where the file was.
///
/// Only a file directly in one of the folders searched, with the chosen
/// file's name and exactly the imported content, counts. Nothing in a
/// protected folder (the settings folder, the application folder) ever
/// does, and nothing that is a link to somewhere else. Every rule is checked
/// again when deleting, so a file that changed since it was found is kept.
/// </summary>
public sealed class HandedOverCopies
{
    private readonly IReadOnlyList<string> _searchFolders;
    private readonly IReadOnlyList<string> _protectedFolders;

    public HandedOverCopies(
        IEnumerable<string> searchFolders,
        IEnumerable<string> protectedFolders)
    {
        ArgumentNullException.ThrowIfNull(searchFolders);
        ArgumentNullException.ThrowIfNull(protectedFolders);

        _searchFolders = Normalised(searchFolders);
        _protectedFolders = Normalised(protectedFolders);
    }

    public IReadOnlyList<string> SearchFolders => _searchFolders;

    /// <summary>The SHA-256 of content, as Find and Delete compare it.</summary>
    public static string Fingerprint(ReadOnlySpan<byte> content) =>
        Convert.ToHexString(SHA256.HashData(content));

    /// <summary>The copies there are now, in the order of the folders searched.</summary>
    public IReadOnlyList<string> Find(string fileName, string fingerprint)
    {
        if (!IsPlainName(fileName))
        {
            return [];
        }

        return _searchFolders
            .Select(folder => Path.Combine(folder, fileName))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(path => Matches(path, fileName, fingerprint))
            .ToArray();
    }

    /// <summary>
    /// Deletes one copy Find reported, if it still is one.
    /// </summary>
    /// <returns>False, and nothing deleted, when it no longer qualifies.</returns>
    public bool Delete(string path, string fileName, string fingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var full = Path.GetFullPath(path);

        if (!Matches(full, fileName, fingerprint))
        {
            return false;
        }

        File.Delete(full);

        return true;
    }

    private bool Matches(string path, string fileName, string fingerprint)
    {
        if (!IsPlainName(fileName) || string.IsNullOrWhiteSpace(fingerprint))
        {
            return false;
        }

        var full = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(full);

        if (folder is null
            || !string.Equals(Path.GetFileName(full), fileName, StringComparison.OrdinalIgnoreCase)
            || !_searchFolders.Contains(folder, StringComparer.OrdinalIgnoreCase)
            || _protectedFolders.Any(protectedFolder => IsWithin(full, protectedFolder)))
        {
            return false;
        }

        try
        {
            var file = new FileInfo(full);

            if (!file.Exists
                || file.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || file.Length > ConfigurationImporter.MaxContentBytes)
            {
                return false;
            }

            return string.Equals(
                Fingerprint(File.ReadAllBytes(full)),
                fingerprint,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>A name only: no folder, nothing that climbs out of one.</summary>
    private static bool IsPlainName(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName)
        && fileName == Path.GetFileName(fileName)
        && fileName is not ("." or "..")
        && fileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static bool IsWithin(string path, string folder) =>
        path.StartsWith(
            folder.EndsWith(Path.DirectorySeparatorChar) ? folder : folder + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static string[] Normalised(IEnumerable<string> folders) =>
        folders
            .Where(folder => !string.IsNullOrWhiteSpace(folder))
            .Select(folder => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
