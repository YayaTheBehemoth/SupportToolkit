using System.Text;
using SupportToolkit.Composition;
using SupportToolkit.Core.Configuration;
using SupportToolkit.Core.Secrets;
using SupportToolkit.Ui.Web;
using static SupportToolkit.Tests.Ui.Web.StatusTestSupport;

namespace SupportToolkit.Tests.Composition;

/// <summary>
/// Importing settings from the web page: the same importer and checks as
/// `configure import`, then what the new settings still need.
/// </summary>
public class ConfigurationImportServiceTests : IDisposable
{
    private const string SettingsJson = """
        {
          "activeProfile": "Work",
          "connections": {
            "acronis": {
              "acr": { "datacenterUrl": "https://example.acronis.invalid", "clientId": "example-client" }
            }
          },
          "profiles": {
            "work": { "acronisConnection": "acr", "modules": { "backup-aggregator": "fixture" } }
          }
        }
        """;

    private const string OldSettingsJson = """
        { "activeProfile": "old", "profiles": { "old": { } } }
        """;

    private readonly string _root =
        Directory.CreateTempSubdirectory("st-import-service-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string AppFolder => Path.Combine(_root, "app");

    private string Target => Path.Combine(_root, "appdata", "local.config.json");

    private ConfigurationImportService Service(ISecretStore? secrets = null)
    {
        Directory.CreateDirectory(AppFolder);

        return new ConfigurationImportService(
            new JsonSupportToolkitConfigurationStore(Target),
            secrets ?? new MemorySecrets([]),
            AppFolder);
    }

    private static MemoryStream Content(string text) => new(Encoding.UTF8.GetBytes(text));

    private string[] LeftoverTemporaryFiles() =>
        Directory.Exists(Path.GetDirectoryName(Target))
            ? Directory.GetFiles(Path.GetDirectoryName(Target)!, "*.tmp")
            : [];

    [Fact]
    public async Task ChosenContent_IsPutInPlace_AndTheOldSettingsKept()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
        await File.WriteAllTextAsync(Target, OldSettingsJson);

        var report = await Service().ImportContentAsync(Content(SettingsJson));

        Assert.True(report.Imported);
        Assert.Null(report.Result.Source);
        Assert.Equal(SettingsJson, await File.ReadAllTextAsync(Target));
        Assert.Equal(OldSettingsJson, await File.ReadAllTextAsync(report.Result.Backup!));
        Assert.Empty(LeftoverTemporaryFiles());
    }

    [Fact]
    public async Task AfterAnImport_TheActiveProfileAndMissingSecretsAreReported_ByNameOnly()
    {
        var report = await Service().ImportContentAsync(Content(SettingsJson));

        Assert.Equal("work", report.ActiveProfile);

        var missing = Assert.Single(report.MissingSecrets);
        Assert.Equal("acr", missing.ConnectionName);
        Assert.Equal(SupportToolkitSecretKeys.AcronisClientSecret("acr"), missing.Key);
    }

    [Fact]
    public async Task ASecretAlreadyStored_IsNotReportedMissing()
    {
        var report = await Service(FullSecrets()).ImportContentAsync(Content(SettingsJson));

        Assert.Empty(report.MissingSecrets);
    }

    [Theory]
    [InlineData("""{ "activeProfile": "work" }""", "no profiles")]
    [InlineData("not json at all", "could not be read")]
    [InlineData("""{ "formatVersion": 9, "profiles": { "work": { } } }""", "newer SupportToolkit")]
    public async Task UnusableContent_ChangesNothing(string content, string reason)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
        await File.WriteAllTextAsync(Target, OldSettingsJson);

        var report = await Service().ImportContentAsync(Content(content));

        Assert.False(report.Imported);
        Assert.Equal(ConfigurationImportOutcome.NotAConfiguration, report.Result.Outcome);
        Assert.Contains(reason, Assert.Single(report.Result.Skipped));
        Assert.Equal(OldSettingsJson, await File.ReadAllTextAsync(Target));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Target)!, "*.bak-*"));
        Assert.Empty(LeftoverTemporaryFiles());
    }

    [Fact]
    public async Task TooLargeContent_IsRefused_BeforeItIsRead()
    {
        var huge = new MemoryStream(new byte[ConfigurationImporter.MaxContentBytes + 1]);

        var report = await Service().ImportContentAsync(huge);

        Assert.Equal(ConfigurationImportOutcome.NotAConfiguration, report.Result.Outcome);
        Assert.Contains("larger than 1 MB", Assert.Single(report.Result.Skipped));
        Assert.False(File.Exists(Target));
        Assert.Empty(LeftoverTemporaryFiles());
    }

    [Fact]
    public async Task SettingsThatCannotBeRead_CanStillBeReplaced()
    {
        // As after a rollback: the settings are in a format this build refuses.
        const string Newer = """{ "formatVersion": 9, "profiles": { "work": { } } }""";
        Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
        await File.WriteAllTextAsync(Target, Newer);

        var report = await Service().ImportContentAsync(Content(SettingsJson));

        Assert.True(report.Imported);
        Assert.Equal(Newer, await File.ReadAllTextAsync(report.Result.Backup!));
        Assert.Equal("work", report.ActiveProfile);
    }

    [Fact]
    public async Task TheApplicationFolder_IsImportedLikeImportConfigCmd_TheFileMoved()
    {
        var service = Service();
        var handedOver = Path.Combine(AppFolder, "settings-from-a-colleague.json");
        await File.WriteAllTextAsync(handedOver, SettingsJson);

        var report = await service.ImportFromApplicationFolderAsync();

        Assert.True(report.Imported);
        Assert.Equal(handedOver, report.Result.Source);
        Assert.False(File.Exists(handedOver));
        Assert.Equal(SettingsJson, await File.ReadAllTextAsync(Target));
    }

    [Fact]
    public async Task AnEmptyApplicationFolder_FindsNothing_AndChecksNoSecrets()
    {
        var report = await Service().ImportFromApplicationFolderAsync();

        Assert.Equal(ConfigurationImportOutcome.NothingFound, report.Result.Outcome);
        Assert.Empty(report.MissingSecrets);
        Assert.Null(report.ActiveProfile);
    }

    [Fact]
    public async Task ImportedSettingsNamingNoExistingProfile_HaveNoActiveProfile()
    {
        var report = await Service().ImportContentAsync(
            Content("""{ "activeProfile": "gone", "profiles": { "work": { } } }"""));

        Assert.True(report.Imported);
        Assert.Null(report.ActiveProfile);
    }
}

/// <summary>
/// The Profile page offers the import, also when the settings cannot be
/// read, which is when it is needed most.
/// </summary>
public class ProfilePageImportTests : IDisposable
{
    private readonly string _root =
        Directory.CreateTempSubdirectory("st-profile-page-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private async Task<string> PageAsync(string settings, bool withImport = true)
    {
        var path = Path.Combine(_root, "local.config.json");
        await File.WriteAllTextAsync(path, settings);

        var store = new JsonSupportToolkitConfigurationStore(path);
        var secrets = new MemorySecrets([]);

        await using var host = await WebHostRunner.StartAsync(
            new WebServeOptions(0, false),
            new WebAppState(
                new ConfigurationStatusService(
                    store,
                    new SupportToolkitConfigurationResolver(store, secrets, _ => null),
                    secrets,
                    _ => null),
                import: withImport
                    ? new ConfigurationImportService(store, secrets, Path.Combine(_root, "app"))
                    : null));

        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });

        using var launch = await client.GetAsync(host.LaunchUrl);
        var cookie = launch.Headers.GetValues("Set-Cookie").Single().Split(';')[0];

        var request = new HttpRequestMessage(HttpMethod.Get, host.BaseUrl + "/");
        request.Headers.Add("Cookie", cookie);

        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsStringAsync();
    }

    private const string Settings = """
        { "activeProfile": "work", "profiles": { "work": { "modules": { "backup-aggregator": "fixture" } } } }
        """;

    [Fact]
    public async Task TheProfilePage_OffersBothWaysToImport()
    {
        var page = await PageAsync(Settings);

        Assert.Contains("Import settings", page);
        Assert.Contains("Choose a settings file", page);
        Assert.Contains("Import from the SupportToolkit folder", page);
        Assert.Contains("type=\"file\"", page);
    }

    [Fact]
    public async Task UnreadableSettings_StillOfferTheImport()
    {
        var page = await PageAsync("""{ "formatVersion": 9 }""");

        Assert.Contains("The configuration could not be read.", page);
        Assert.Contains("newer version of SupportToolkit", page);
        Assert.Contains("Import settings", page);
    }

    [Fact]
    public async Task AHostWithoutTheImport_ShowsNone()
    {
        var page = await PageAsync(Settings, withImport: false);

        Assert.DoesNotContain("Import settings", page);
    }
}
