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


    // ---------------------------------------------------------------------
    //  FetchTmdbMetadata: on by default, also for files written before it.
    // ---------------------------------------------------------------------

    [Fact]
    public void Fetching_from_TMDB_is_on_for_new_installs_and_for_settings_files_without_the_field()
    {
        new MediaServerSettings().FetchTmdbMetadata.Should().BeTrue();

        using var work = new TempWorkDir();
        Directory.CreateDirectory(work.ConfigDir);
        File.WriteAllText(Path.Combine(work.ConfigDir, MediaServerSettingsStore.FileName), """{ "enabled": false, "metadataLanguage": "de-DE" }""");
        var store = new MediaServerSettingsStore(new ConfigFileService(new FileService()));

        store.Current.MetadataLanguage.Should().Be("de-DE", "the file was read");
        store.Current.FetchTmdbMetadata.Should().BeTrue();
    }

    [Fact]
    public void Fetching_from_TMDB_saves_and_can_be_pinned_by_the_environment()
    {
        using var work = new TempWorkDir();
        var store = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
        var off = store.Current.Clone();
        off.FetchTmdbMetadata = false;
        store.Save(off).FetchTmdbMetadata.Should().BeFalse();
        store.ReloadForTests().FetchTmdbMetadata.Should().BeFalse();

        try
        {
            EnvConfigOverrides.SetEnvironmentForTesting(new Dictionary<string, string> { ["SNACKS_MEDIA_FetchTmdbMetadata"] = "true" });
            var pinned = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
            pinned.Current.FetchTmdbMetadata.Should().BeTrue();
            pinned.EnvLockedPaths.Should().Contain("fetchTmdbMetadata");
        }
        finally
        {
            EnvConfigOverrides.SetEnvironmentForTesting(null);
        }
    }

    [Fact]
    public void The_settings_tab_offers_the_TMDB_switch_and_the_pane_saves_it()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Snacks.sln"))) root = root.Parent;
        var view = File.ReadAllText(Path.Combine(root!.FullName, "Snacks", "Views", "MediaServer", "_MediaServerSettings.cshtml"));
        var pane = File.ReadAllText(Path.Combine(root.FullName, "Snacks", "wwwroot", "js", "settings", "panels", "media-server-panel.js"));

        view.Should().Contain("id=\"mediaServerFetchTmdbMetadata\"").And.Contain("Fetch titles and artwork from TMDB");
        pane.Should().Contain("fetchTmdbMetadata:").And.Contain("'mediaServerFetchTmdbMetadata'");
    }

    // ---------------------------------------------------------------------
    //  FetchMusicMetadata: on by default, also for files written before it.
    // ---------------------------------------------------------------------

    [Fact]
    public void Fetching_music_info_is_on_for_new_installs_and_for_settings_files_without_the_field()
    {
        new MediaServerSettings().FetchMusicMetadata.Should().BeTrue();

        using var work = new TempWorkDir();
        Directory.CreateDirectory(work.ConfigDir);
        File.WriteAllText(Path.Combine(work.ConfigDir, MediaServerSettingsStore.FileName), """{ "enabled": false, "fetchTmdbMetadata": false }""");
        var store = new MediaServerSettingsStore(new ConfigFileService(new FileService()));

        store.Current.FetchTmdbMetadata.Should().BeFalse("the file was read");
        store.Current.FetchMusicMetadata.Should().BeTrue();
    }

    [Fact]
    public void Fetching_music_info_saves_and_can_be_pinned_by_the_environment()
    {
        using var work = new TempWorkDir();
        var store = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
        var off = store.Current.Clone();
        off.FetchMusicMetadata = false;
        store.Save(off).FetchMusicMetadata.Should().BeFalse();
        store.ReloadForTests().FetchMusicMetadata.Should().BeFalse();
        store.Current.FetchTmdbMetadata.Should().BeTrue("the two switches are independent");

        try
        {
            EnvConfigOverrides.SetEnvironmentForTesting(new Dictionary<string, string> { ["SNACKS_MEDIA_FetchMusicMetadata"] = "true" });
            var pinned = new MediaServerSettingsStore(new ConfigFileService(new FileService()));
            pinned.Current.FetchMusicMetadata.Should().BeTrue();
            pinned.EnvLockedPaths.Should().Contain("fetchMusicMetadata");
        }
        finally
        {
            EnvConfigOverrides.SetEnvironmentForTesting(null);
        }
    }

    [Fact]
    public void The_settings_tab_offers_the_music_switch_and_connections_the_optional_fanart_key()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Snacks.sln"))) root = root.Parent;
        string Read(params string[] parts) => File.ReadAllText(Path.Combine(new[] { root!.FullName }.Concat(parts).ToArray()));
        var view = Read("Snacks", "Views", "MediaServer", "_MediaServerSettings.cshtml");
        var pane = Read("Snacks", "wwwroot", "js", "settings", "panels", "media-server-panel.js");
        var connections = Read("Snacks", "Views", "Shared", "_IntegrationSettings.cshtml");
        var integrations = Read("Snacks", "wwwroot", "js", "settings", "panels", "integrations-panel.js");

        view.Should().Contain("id=\"mediaServerFetchMusicMetadata\"").And.Contain("Fetch music info and artwork online");
        pane.Should().Contain("fetchMusicMetadata:").And.Contain("'mediaServerFetchMusicMetadata'");
        connections.Should().Contain("id=\"fanartOwnKey\"").And.Contain("Use your own fanart.tv key (optional)")
                   .And.Contain("Leave empty to use Snacks' built-in fanart.tv key.").And.Contain("id=\"fanartPersonalKey\"");
        connections.Should().NotContain(Snacks.MediaServer.Catalog.Music.FanartBuiltInCredential.ShippedKey, "the built-in key is never shown");
        integrations.Should().Contain("personalKey: val('fanartPersonalKey')").And.Contain("cfg.fanartTv?.personalKey");
    }
}
