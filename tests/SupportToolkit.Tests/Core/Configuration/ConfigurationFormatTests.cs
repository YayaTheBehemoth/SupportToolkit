using System.Text.Json.Nodes;
using SupportToolkit.Core.Configuration;

namespace SupportToolkit.Tests.Core.Configuration;

/// <summary>
/// The settings file carries its format, so an update can change the format
/// safely, and an older build never misreads or overwrites a newer file.
/// </summary>
public class ConfigurationFormatTests : IDisposable
{
    private const string Minimal = """
        {
          "activeProfile": "work",
          "profiles": { "work": { "modules": { "backup-aggregator": "fixture" } } }
        }
        """;

    private readonly string _directory =
        Directory.CreateTempSubdirectory("st-config-format-").FullName;

    private string ConfigPath => Path.Combine(_directory, "config.json");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() =>
            new(2026, 12, 3, 9, 30, 0, TimeSpan.Zero);

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    /// <summary>
    /// A build two formats on, where format 2 renamed activeProfile.
    /// Nothing like it exists yet; it shows that an upgrade works.
    /// </summary>
    private static ConfigurationFormat RenamingFormat() =>
        new(
            2,
            new Dictionary<int, Action<JsonObject>>
            {
                [1] = root =>
                {
                    root["currentProfile"] = root["activeProfile"]?.DeepClone();
                }
            });

    private async Task WriteAsync(string json) =>
        await File.WriteAllTextAsync(ConfigPath, json);

    private string[] Backups() =>
        Directory.GetFiles(_directory, "config.json.bak-*");

    [Fact]
    public async Task AFileWithoutAVersion_IsFormatOne_AndLoadsAsBefore()
    {
        await WriteAsync(Minimal);

        var configuration =
            await new JsonSupportToolkitConfigurationStore(ConfigPath).LoadAsync();

        Assert.Equal(1, configuration.FormatVersion);
        Assert.Equal("work", configuration.ActiveProfile);
    }

    [Fact]
    public async Task Saving_WritesTheVersion_First()
    {
        var store = new JsonSupportToolkitConfigurationStore(ConfigPath);

        await store.SaveAsync(new SupportToolkitConfiguration());

        var text = await File.ReadAllTextAsync(ConfigPath);

        Assert.Equal(1, JsonNode.Parse(text)!["formatVersion"]!.GetValue<int>());
        Assert.StartsWith("{\n  \"formatVersion\": 1,", text.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task ReadingNeverWrites()
    {
        await WriteAsync(Minimal);
        var before = File.GetLastWriteTimeUtc(ConfigPath);

        await new JsonSupportToolkitConfigurationStore(ConfigPath, RenamingFormat()).LoadAsync();

        Assert.Equal(Minimal, await File.ReadAllTextAsync(ConfigPath));
        Assert.Equal(before, File.GetLastWriteTimeUtc(ConfigPath));
        Assert.Empty(Backups());
    }

    [Fact]
    public async Task ANewerFile_IsRefused_WithAClearReason()
    {
        await WriteAsync("""{ "formatVersion": 2, "renamedEverything": true }""");

        var refused = await Assert.ThrowsAsync<ConfigurationTooNewException>(
            () => new JsonSupportToolkitConfigurationStore(ConfigPath).LoadAsync());

        Assert.Equal(2, refused.FileVersion);
        Assert.Equal(1, refused.SupportedVersion);
        Assert.Contains("newer version of SupportToolkit", refused.Message);
        Assert.Contains("format 2", refused.Message);
        Assert.Contains(ConfigPath, refused.Message);
    }

    [Fact]
    public async Task ANewerFile_IsNeverOverwritten_ByAnOlderBuild()
    {
        const string Newer = """{ "formatVersion": 2, "renamedEverything": true }""";
        await WriteAsync(Newer);

        await Assert.ThrowsAsync<ConfigurationTooNewException>(
            () => new JsonSupportToolkitConfigurationStore(ConfigPath)
                .SaveAsync(new SupportToolkitConfiguration()));

        Assert.Equal(Newer, await File.ReadAllTextAsync(ConfigPath));
    }

    [Theory]
    [InlineData("\"one\"")]
    [InlineData("0")]
    [InlineData("1.5")]
    [InlineData("null")]
    public async Task AnUnusableVersion_IsRefused(string value)
    {
        await WriteAsync($$"""{ "formatVersion": {{value}}, "activeProfile": "work" }""");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new JsonSupportToolkitConfigurationStore(ConfigPath).LoadAsync());

        Assert.Contains("formatVersion", refused.Message);
    }

    [Fact]
    public async Task AnOlderFile_IsUpgradedWhenRead()
    {
        await WriteAsync(Minimal);

        var configuration =
            await new JsonSupportToolkitConfigurationStore(ConfigPath, RenamingFormat()).LoadAsync();

        Assert.Equal(2, configuration.FormatVersion);
        Assert.True(configuration.UnrecognizedSettings!.ContainsKey("currentProfile"));
    }

    [Fact]
    public async Task TheFirstSaveAfterAnUpgrade_KeepsTheOlderFile()
    {
        await WriteAsync(Minimal);
        var store = new JsonSupportToolkitConfigurationStore(ConfigPath, RenamingFormat(), new FixedTime());

        await store.SaveAsync(await store.LoadAsync());

        var backup = Assert.Single(Backups());
        Assert.EndsWith("config.json.bak-20261203-093000", backup);
        Assert.Equal(Minimal, await File.ReadAllTextAsync(backup));

        var saved = JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath))!;
        Assert.Equal(2, saved["formatVersion"]!.GetValue<int>());
        Assert.Equal("work", saved["currentProfile"]!.GetValue<string>());

        // Already upgraded: later saves keep no further copies.
        await store.SaveAsync(await store.LoadAsync());
        Assert.Single(Backups());
    }

    [Fact]
    public async Task ASaveInTheSameFormat_KeepsNoCopy()
    {
        await WriteAsync(Minimal);
        var store = new JsonSupportToolkitConfigurationStore(ConfigPath);

        await store.SaveAsync(await store.LoadAsync());

        Assert.Empty(Backups());
    }

    [Fact]
    public void AFormatWithoutEveryUpgrade_CannotBeMade()
    {
        Assert.Throws<ArgumentException>(
            () => new ConfigurationFormat(3, new Dictionary<int, Action<JsonObject>> { [1] = _ => { } }));
    }

    [Fact]
    public async Task AValueOfTheWrongType_NamesTheSetting_NotTheValue()
    {
        await WriteAsync("""
            {
              "connections": {
                "zendesk": {
                  "zd": { "destinations": { "dev": { "groupId": "not-a-number-value" } } }
                }
              }
            }
            """);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new JsonSupportToolkitConfigurationStore(ConfigPath).LoadAsync());

        Assert.Contains("wrong type", refused.Message);
        Assert.Contains("groupId", refused.Message);
        Assert.DoesNotContain("not-a-number-value", refused.Message);
        Assert.DoesNotContain("invalid JSON", refused.Message);
    }

    [Fact]
    public async Task BrokenJson_SaysSo_WithTheLine()
    {
        await WriteAsync("{\n  \"activeProfile\": \"work\",\n  oops\n}");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new JsonSupportToolkitConfigurationStore(ConfigPath).LoadAsync());

        Assert.Contains("invalid JSON (line 3)", refused.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    public async Task AnEmptyFile_IsRefused(string json)
    {
        await WriteAsync(json);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new JsonSupportToolkitConfigurationStore(ConfigPath).LoadAsync());
    }

    [Fact]
    public async Task ARepeatedSetting_IsReadAsBefore_NotACrash()
    {
        await WriteAsync("""{ "activeProfile": "first", "activeProfile": "second" }""");

        var configuration =
            await new JsonSupportToolkitConfigurationStore(ConfigPath).LoadAsync();

        Assert.Equal("second", configuration.ActiveProfile);
    }

    [Fact]
    public async Task ANewerFile_IsNotImported()
    {
        var incoming = Path.Combine(_directory, "incoming");
        Directory.CreateDirectory(incoming);
        var file = Path.Combine(incoming, "settings.json");
        await File.WriteAllTextAsync(file, """{ "formatVersion": 2, "profiles": { "work": { } } }""");

        var result = await new ConfigurationImporter(
                new JsonSupportToolkitConfigurationStore(ConfigPath))
            .ImportFileAsync(file);

        Assert.Equal(ConfigurationImportOutcome.NotAConfiguration, result.Outcome);
        Assert.Contains("newer SupportToolkit", Assert.Single(result.Skipped));
        Assert.True(File.Exists(file));
        Assert.False(File.Exists(ConfigPath));
    }
}
