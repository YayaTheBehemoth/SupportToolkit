using System.Text.Json.Nodes;
using SupportToolkit.Core.Configuration;

namespace SupportToolkit.Tests.Core.Configuration;

/// <summary>
/// Settings files as released versions wrote them must keep loading, and
/// keep every setting, in every later version. The files in Formats/ are
/// synthetic and are never edited: a release adds a new one instead.
/// </summary>
public class ReleasedFormatTests
{
    public static TheoryData<string> ReleasedFiles() =>
        new(Directory
            .GetFiles(Path.Combine(AppContext.BaseDirectory, "Core", "Configuration", "Formats"), "*.json")
            .Select(Path.GetFileName)
            .OfType<string>()
            .Order(StringComparer.Ordinal));

    private static string PathOf(string file) =>
        Path.Combine(AppContext.BaseDirectory, "Core", "Configuration", "Formats", file);

    [Fact]
    public void AtLeastOneReleasedFile_IsChecked()
    {
        Assert.Contains("format-1-v0.6.1.json", ReleasedFiles());
    }

    [Theory]
    [MemberData(nameof(ReleasedFiles))]
    public async Task AReleasedFile_LoadsInThisVersion(string file)
    {
        var configuration =
            await new JsonSupportToolkitConfigurationStore(PathOf(file)).LoadAsync();

        Assert.NotEmpty(configuration.Profiles);
        Assert.Contains(configuration.ActiveProfile, configuration.Profiles.Keys);
    }

    [Theory]
    [MemberData(nameof(ReleasedFiles))]
    public async Task AReleasedFile_KeepsEverySetting_WhenSaved(string file)
    {
        var directory = Directory.CreateTempSubdirectory("st-released-").FullName;

        try
        {
            var copy = Path.Combine(directory, "config.json");
            File.Copy(PathOf(file), copy);
            var store = new JsonSupportToolkitConfigurationStore(copy);

            await store.SaveAsync(await store.LoadAsync());

            var original = JsonNode.Parse(await File.ReadAllTextAsync(PathOf(file)))!.AsObject();
            var saved = JsonNode.Parse(await File.ReadAllTextAsync(copy))!.AsObject();

            // Only the version may be added; nothing else may change.
            saved.Remove(ConfigurationFormat.PropertyName);
            original.Remove(ConfigurationFormat.PropertyName);

            Assert.True(
                JsonNode.DeepEquals(original, saved),
                $"{file} changed when saved:\n{saved.ToJsonString()}");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task TheReleasedFile_ReadsAsItWasMeant()
    {
        var configuration =
            await new JsonSupportToolkitConfigurationStore(PathOf("format-1-v0.6.1.json")).LoadAsync();

        var work = configuration.Profiles["work"];
        Assert.Equal("acr", work.AcronisConnection);
        Assert.Equal("zd", work.ZendeskConnection);
        Assert.Equal(SupportToolkitMode.Production, work.Modules["usage-report"]);
        Assert.Equal(11, configuration.Connections.Zendesk["zd"].Destinations["dev"].GroupId);

        var selected = configuration.Profiles["selected"];
        Assert.Equal("duplicati", selected.Backup!.Provider);
        Assert.Equal("businesscentral", selected.Commercial!.Provider);
        Assert.Equal("dev", selected.Ticketing!.Destination);
        Assert.True(configuration.Connections.UnrecognizedSettings!.ContainsKey("duplicati"));
    }
}
