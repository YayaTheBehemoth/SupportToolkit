using System.Text;
using SupportToolkit.Composition;
using SupportToolkit.Core.Configuration;
using static SupportToolkit.Tests.Ui.Web.StatusTestSupport;

namespace SupportToolkit.Tests.Core.Configuration;

/// <summary>
/// After a file chosen in the page is imported, the original can be deleted:
/// only an unchanged copy, only where it was looked for, only on request,
/// and never the settings or the application.
/// </summary>
public class HandedOverCopiesTests : IDisposable
{
    private const string Settings = """
        { "activeProfile": "work", "profiles": { "work": { "modules": { "backup-aggregator": "fixture" } } } }
        """;

    private readonly string _root =
        Directory.CreateTempSubdirectory("st-handed-over-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Folder(string name) =>
        Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private string Downloads => Folder("Downloads");

    private string Desktop => Folder("Desktop");

    private string SettingsFolder => Folder("appdata");

    private string AppFolder => Folder("app");

    private static string Fingerprint(string text) =>
        HandedOverCopies.Fingerprint(Encoding.UTF8.GetBytes(text));

    private HandedOverCopies Copies() =>
        new([Downloads, Desktop, SettingsFolder], [SettingsFolder, AppFolder]);

    private string Put(string folder, string name, string text)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void AnUnchangedCopy_IsFound_InEachFolderSearched()
    {
        var inDownloads = Put(Downloads, "settings.json", Settings);
        var onDesktop = Put(Desktop, "settings.json", Settings);

        Assert.Equal([inDownloads, onDesktop], Copies().Find("settings.json", Fingerprint(Settings)));
    }

    [Fact]
    public void AFileWithOtherContent_OrAnotherName_IsNotACopy()
    {
        Put(Downloads, "settings.json", Settings + " ");
        Put(Desktop, "other.json", Settings);

        Assert.Empty(Copies().Find("settings.json", Fingerprint(Settings)));
    }

    [Fact]
    public void ASubfolder_IsNotSearched()
    {
        Put(Folder(Path.Combine("Downloads", "nested")), "settings.json", Settings);

        Assert.Empty(Copies().Find("settings.json", Fingerprint(Settings)));
    }

    [Fact]
    public void TheSettingsFolder_IsNeverACopy_EvenWhenSearched()
    {
        Put(SettingsFolder, "local.config.json", Settings);

        Assert.Empty(Copies().Find("local.config.json", Fingerprint(Settings)));
        Assert.False(Copies().Delete(
            Path.Combine(SettingsFolder, "local.config.json"), "local.config.json", Fingerprint(Settings)));
        Assert.True(File.Exists(Path.Combine(SettingsFolder, "local.config.json")));
    }

    [Theory]
    [InlineData("..\\appdata\\local.config.json")]
    [InlineData("../appdata/local.config.json")]
    [InlineData("")]
    [InlineData("..")]
    public void ANameThatIsNotJustAName_FindsNothing(string name)
    {
        Put(SettingsFolder, "local.config.json", Settings);

        Assert.Empty(Copies().Find(name, Fingerprint(Settings)));
    }

    [Fact]
    public void Deleting_RemovesTheCopy()
    {
        var copy = Put(Downloads, "settings.json", Settings);

        Assert.True(Copies().Delete(copy, "settings.json", Fingerprint(Settings)));
        Assert.False(File.Exists(copy));
    }

    [Fact]
    public void AFileChangedSinceItWasFound_IsKept()
    {
        var copy = Put(Downloads, "settings.json", Settings);
        Assert.Single(Copies().Find("settings.json", Fingerprint(Settings)));

        File.AppendAllText(copy, "changed");

        Assert.False(Copies().Delete(copy, "settings.json", Fingerprint(Settings)));
        Assert.True(File.Exists(copy));
    }

    [Fact]
    public void AFileOutsideTheFoldersSearched_IsNeverDeleted()
    {
        var elsewhere = Put(Folder("Documents"), "settings.json", Settings);

        Assert.False(Copies().Delete(elsewhere, "settings.json", Fingerprint(Settings)));
        Assert.True(File.Exists(elsewhere));
    }

    [Fact]
    public async Task AfterAnImport_TheCopyIsOffered_AndDeletedOnlyOnRequest()
    {
        var copy = Put(Downloads, "settings.json", Settings);
        var service = new ConfigurationImportService(
            new JsonSupportToolkitConfigurationStore(Path.Combine(SettingsFolder, "local.config.json")),
            new MemorySecrets([]),
            AppFolder,
            copyFolders: [Downloads, Desktop]);

        var report = await service.ImportContentAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(Settings)), "settings.json");

        Assert.True(report.Imported);
        Assert.Equal([copy], report.HandedOverCopies);
        Assert.True(File.Exists(copy));

        Assert.True(service.DeleteHandedOverCopy(report, copy));
        Assert.False(File.Exists(copy));
        Assert.True(File.Exists(Path.Combine(SettingsFolder, "local.config.json")));
    }

    [Fact]
    public async Task APathTheImportDidNotOffer_IsNotDeleted()
    {
        var service = new ConfigurationImportService(
            new JsonSupportToolkitConfigurationStore(Path.Combine(SettingsFolder, "local.config.json")),
            new MemorySecrets([]),
            AppFolder,
            copyFolders: [Downloads]);

        var report = await service.ImportContentAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(Settings)), "settings.json");

        // Appears only after the import, so it was never offered.
        var later = Put(Downloads, "settings.json", Settings);

        Assert.Empty(report.HandedOverCopies);
        Assert.False(service.DeleteHandedOverCopy(report, later));
        Assert.True(File.Exists(later));
    }

    [Fact]
    public async Task ARefusedImport_OffersNothing()
    {
        Put(Downloads, "notes.json", """{ "not": "settings" }""");
        var service = new ConfigurationImportService(
            new JsonSupportToolkitConfigurationStore(Path.Combine(SettingsFolder, "local.config.json")),
            new MemorySecrets([]),
            AppFolder,
            copyFolders: [Downloads]);

        var report = await service.ImportContentAsync(
            new MemoryStream(Encoding.UTF8.GetBytes("""{ "not": "settings" }""")), "notes.json");

        Assert.False(report.Imported);
        Assert.Empty(report.HandedOverCopies);
        Assert.Null(report.ChosenFileName);
    }
}
