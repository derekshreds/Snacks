using FluentAssertions;
using Snacks.MediaServer;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary> <c>MetadataLanguage</c> / <c>RatingCountry</c>: defaults, validation, canonical casing, env overrides, the settings tab. </summary>
[Collection("EnvConfigOverrides")]
public sealed class MetadataSettingsTests
{
    [Fact]
    public void Defaults_are_en_US_and_US()
    {
        var settings = new MediaServerSettings();

        settings.MetadataLanguage.Should().Be("en-US");
        settings.RatingCountry.Should().Be("US");
        settings.Validate().Should().BeEmpty();
    }

    [Theory]
    [InlineData("de-DE", "GB", true)]
    [InlineData("fr", "fr", true)]
    [InlineData("pt-br", "nz", true)]
    [InlineData("english", "US", false)]
    [InlineData("en-USA", "US", false)]
    [InlineData("e", "US", false)]
    [InlineData("", "", true)]
    [InlineData("en-US", "JP", false)]
    [InlineData("  ", "US", true)]
    public void Language_and_country_are_validated(string language, string country, bool valid)
    {
        var settings = new MediaServerSettings { MetadataLanguage = language, RatingCountry = country };

        settings.Validate().Should().HaveCount(valid ? 0 : 1);
    }

    [Fact]
    public void Saved_values_are_stored_in_canonical_casing()
    {
        using var work = new TempWorkDir();
        var store = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
        var settings = store.Current.Clone();
        settings.MetadataLanguage = " pt-br ";
        settings.RatingCountry = "nz";

        var saved = store.Save(settings);

        saved.MetadataLanguage.Should().Be("pt-BR");
        saved.RatingCountry.Should().Be("NZ");
        File.ReadAllText(Path.Combine(work.ConfigDir, MediaServerSettingsStore.FileName)).Should().Contain("\"pt-BR\"").And.Contain("\"NZ\"");
        store.ReloadForTests().EffectiveMetadataLanguage.Should().Be("pt-BR");

        // A cleared field means "the default" and is saved as it.
        var cleared = store.Current.Clone();
        cleared.MetadataLanguage = "";
        cleared.RatingCountry = " ";
        var defaults = store.Save(cleared);
        defaults.MetadataLanguage.Should().Be("en-US");
        defaults.RatingCountry.Should().Be("US");
    }

    [Fact]
    public void Environment_overrides_apply_and_invalid_ones_fall_back_to_the_defaults()
    {
        using var work = new TempWorkDir();
        try
        {
            EnvConfigOverrides.SetEnvironmentForTesting(new Dictionary<string, string>
            {
                ["SNACKS_MEDIA_MetadataLanguage"] = "de-de",
                ["SNACKS_MEDIA_RatingCountry"]    = "jp",
            });
            var store = new MediaServerSettingsStore(new ConfigFileService(new FileService()));

            store.Current.MetadataLanguage.Should().Be("de-DE");
            store.Current.RatingCountry.Should().Be("US", "an unsupported country falls back to the default instead of blocking startup");
            store.EnvLockedPaths.Should().Contain(["metadataLanguage", "ratingCountry"]);
        }
        finally
        {
            EnvConfigOverrides.SetEnvironmentForTesting(null);
        }
    }

    [Fact]
    public void The_settings_tab_offers_both_fields_and_the_pane_saves_them()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Snacks.sln"))) root = root.Parent;
        var view = File.ReadAllText(Path.Combine(root!.FullName, "Snacks", "Views", "MediaServer", "_MediaServerSettings.cshtml"));
        var pane = File.ReadAllText(Path.Combine(root.FullName, "Snacks", "wwwroot", "js", "settings", "panels", "media-server-panel.js"));

        view.Should().Contain("id=\"mediaServerMetadataLanguage\"").And.Contain("id=\"mediaServerRatingCountry\"");
        foreach (var country in MediaServerSettings.SupportedRatingCountries)
            view.Should().Contain($"<option value=\"{country}\">");
        pane.Should().Contain("metadataLanguage:").And.Contain("'mediaServerMetadataLanguage'")
            .And.Contain("ratingCountry:").And.Contain("'mediaServerRatingCountry'");
    }
}
