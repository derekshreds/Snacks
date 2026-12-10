using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Snacks.MediaServer.Library.Identity;

namespace Snacks.MediaServer.Catalog.Music;

/// <summary> A MusicBrainz artist (lookup). </summary>
/// <param name="Id"> Artist MBID. </param>
/// <param name="Name"> Name. </param>
/// <param name="SortName"> Sort name (<c>Bowie, David</c>). </param>
/// <param name="Genres"> Genres, most votes first. </param>
/// <param name="WikidataId"> Wikidata item (<c>Q44190</c>) from the artist's URL relations. </param>
public sealed record MbArtist(string Id, string Name, string? SortName, IReadOnlyList<string> Genres, string? WikidataId);

/// <summary> An artist search hit. </summary>
/// <param name="Id"> Artist MBID. </param>
/// <param name="Name"> Name. </param>
/// <param name="Disambiguation"> MusicBrainz's comment telling namesakes apart. </param>
/// <param name="Aliases"> Other names. </param>
/// <param name="Type"> Person, Group, Orchestra, … </param>
/// <param name="Country"> ISO country code. </param>
/// <param name="Year"> Year the artist began (born, formed). </param>
public sealed record MbArtistHit(string Id, string Name, string? Disambiguation, IReadOnlyList<string> Aliases, string? Type = null, string? Country = null,
                                 int? Year = null);

/// <summary> A MusicBrainz release group (lookup or search hit). </summary>
/// <param name="Id"> Release-group MBID. </param>
/// <param name="Title"> Title. </param>
/// <param name="Year"> First release year. </param>
/// <param name="PrimaryType"> Album, Single, EP, … </param>
/// <param name="Genres"> Genres, most votes first (lookups only). </param>
/// <param name="ArtistId"> The first credited artist's MBID. </param>
/// <param name="ArtistName"> The full artist credit as displayed. </param>
/// <param name="Disambiguation"> MusicBrainz's comment telling same-named release groups apart. </param>
/// <param name="SecondaryTypes"> Compilation, Live, Soundtrack, … </param>
public sealed record MbReleaseGroup(string Id, string Title, int? Year, string? PrimaryType, IReadOnlyList<string> Genres, string? ArtistId, string? ArtistName,
                                    string? Disambiguation = null, IReadOnlyList<string>? SecondaryTypes = null);

/// <summary> A Wikipedia article's lead summary. </summary>
public sealed record WikiSummary(string Text, string Url, string Language);

/// <summary> A Commons file usable as a photo, with its licence facts. </summary>
public sealed record CommonsPhoto(Uri Url, int Width, int Height, string License, string? LicenseUrl, string? Author, string PageUrl, bool AttributionRequired, string? Sha1);

/// <summary> A fanart.tv image. </summary>
public sealed record FanartImage(Uri Url, int Likes);

/// <summary> fanart.tv's music images of one artist, best first. </summary>
public sealed record FanartArtist(IReadOnlyList<FanartImage> Thumbs, IReadOnlyList<FanartImage> Backgrounds, IReadOnlyList<FanartImage> Logos,
                                  IReadOnlyDictionary<string, IReadOnlyList<FanartImage>> AlbumCovers);

/// <summary> TheAudioDB's artist: its photo (thumb), backgrounds (fanart) and logo, and the MusicBrainz artist it names. </summary>
/// <param name="Id"> TheAudioDB artist id (its page: <c>https://www.theaudiodb.com/artist/{Id}</c>). </param>
/// <param name="Name"> Name as TheAudioDB writes it. </param>
/// <param name="MusicBrainzId"> The MusicBrainz artist TheAudioDB links, when it does. </param>
/// <param name="Thumb"> The artist photo. </param>
/// <param name="Fanart"> Backgrounds, best first. </param>
/// <param name="Logo"> Transparent logo. </param>
public sealed record AudioDbArtist(string Id, string Name, string? MusicBrainzId, Uri? Thumb, IReadOnlyList<Uri> Fanart, Uri? Logo);

/// <summary>
///     The music sources over <see cref="MusicWeb"/>: MusicBrainz (lookups and conservative searches), the Cover Art
///     Archive, Wikidata, Wikipedia, Wikimedia Commons and fanart.tv. Every URL is built here from validated parts
///     (MBIDs, Wikidata ids, language codes); image URLs a source returns are only followed to that source's own hosts.
/// </summary>
public sealed partial class MusicSources
{
    private const string MusicBrainzBase = "https://musicbrainz.org/ws/2/";
    private readonly MusicWeb _web;

    /// <summary> Creates the sources. </summary>
    public MusicSources(MusicWeb web)
    {
        ArgumentNullException.ThrowIfNull(web);
        _web = web;
    }

    /// <summary> The fanart.tv project key in effect; <see langword="null"/> = <see cref="FanartBuiltInCredential.Key"/>. Tests set a stand-in. </summary>
    internal string? FanartProjectKey { get; set; }

    private string? ProjectKey => FanartProjectKey ?? FanartBuiltInCredential.Key;

    /// <summary> Whether fanart.tv can be asked (a project key is in effect). </summary>
    public bool HasFanart => !string.IsNullOrWhiteSpace(ProjectKey);

    /// <summary> Whether any source may be asked (see <see cref="MusicWeb.CanSend"/>). </summary>
    public bool CanSend => _web.CanSend;

    /// <summary> An administrator waits on this flow's requests: they go ahead of the background work (<see cref="MusicWeb.Interactive"/>). </summary>
    public IDisposable Interactive() => _web.Interactive();

    /******************************************************************
     *  MusicBrainz
     ******************************************************************/

    /// <summary> An artist by MBID with its genres and Wikidata link; <see langword="null"/> when MusicBrainz has none. </summary>
    public async Task<MbArtist?> GetArtistAsync(string mbid, bool bypass, CancellationToken cancellationToken)
    {
        var id = RequireMbid(mbid);
        var json = await _web.GetJsonAsync(MusicBucket.MusicBrainz, new Uri($"{MusicBrainzBase}artist/{id}?inc=url-rels+genres&fmt=json"), null, bypass, cancellationToken);
        if (json == null) return null;
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        string? wikidata = null;
        if (root.TryGetProperty("relations", out var relations) && relations.ValueKind == JsonValueKind.Array)
            foreach (var relation in relations.EnumerateArray())
                if (Text(relation, "type") == "wikidata" && relation.TryGetProperty("url", out var url) && WikidataFromUrl(Text(url, "resource")) is { } qid)
                {
                    wikidata = qid;
                    break;
                }
        return new MbArtist(Text(root, "id") ?? id, Text(root, "name") ?? "", Text(root, "sort-name"), Genres(root), wikidata);
    }

    /// <summary> Artist search hits for an exact phrase. </summary>
    public async Task<IReadOnlyList<MbArtistHit>> SearchArtistsAsync(string name, bool bypass, CancellationToken cancellationToken)
    {
        var query = $"artist:{Phrase(name)}";
        var json = await _web.GetJsonAsync(MusicBucket.MusicBrainz, new Uri($"{MusicBrainzBase}artist?query={Uri.EscapeDataString(query)}&limit=10&fmt=json"),
                                           null, bypass, cancellationToken);
        if (json == null) return [];
        using var document = JsonDocument.Parse(json);
        var hits = new List<MbArtistHit>();
        if (document.RootElement.TryGetProperty("artists", out var artists) && artists.ValueKind == JsonValueKind.Array)
            foreach (var artist in artists.EnumerateArray())
            {
                if (IdentityKeys.NormalizeMusicBrainzId(Text(artist, "id")) is not { } id || Text(artist, "name") is not { } artistName) continue;
                var aliases = new List<string>();
                if (artist.TryGetProperty("aliases", out var list) && list.ValueKind == JsonValueKind.Array)
                    aliases.AddRange(list.EnumerateArray().Select(a => Text(a, "name")).OfType<string>());
                hits.Add(new MbArtistHit(id, artistName, Text(artist, "disambiguation"), aliases, Text(artist, "type"), Text(artist, "country"),
                                         artist.TryGetProperty("life-span", out var span) ? Year(Text(span, "begin")) : null));
            }
        return hits;
    }

    /// <summary> The release group of a release; <see langword="null"/> when MusicBrainz has no such release. </summary>
    public async Task<string?> GetReleaseGroupIdOfReleaseAsync(string releaseMbid, bool bypass, CancellationToken cancellationToken)
    {
        var id = RequireMbid(releaseMbid);
        var json = await _web.GetJsonAsync(MusicBucket.MusicBrainz, new Uri($"{MusicBrainzBase}release/{id}?inc=release-groups&fmt=json"), null, bypass, cancellationToken);
        if (json == null) return null;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("release-group", out var group) ? IdentityKeys.NormalizeMusicBrainzId(Text(group, "id")) : null;
    }

    /// <summary> A release group by MBID with its genres and artist credit; <see langword="null"/> when MusicBrainz has none. </summary>
    public async Task<MbReleaseGroup?> GetReleaseGroupAsync(string mbid, bool bypass, CancellationToken cancellationToken)
    {
        var id = RequireMbid(mbid);
        var json = await _web.GetJsonAsync(MusicBucket.MusicBrainz, new Uri($"{MusicBrainzBase}release-group/{id}?inc=genres+artist-credits&fmt=json"),
                                           null, bypass, cancellationToken);
        if (json == null) return null;
        using var document = JsonDocument.Parse(json);
        return ReleaseGroup(document.RootElement, Genres(document.RootElement)) ?? null;
    }

    /// <summary> Release-group search hits for a title by an artist (the artist is left out for Various Artists). </summary>
    public async Task<IReadOnlyList<MbReleaseGroup>> SearchReleaseGroupsAsync(string title, string? artist, bool bypass, CancellationToken cancellationToken)
    {
        var query = $"releasegroup:{Phrase(title)}" + (string.IsNullOrWhiteSpace(artist) ? "" : $" AND artist:{Phrase(artist)}");
        var json = await _web.GetJsonAsync(MusicBucket.MusicBrainz, new Uri($"{MusicBrainzBase}release-group?query={Uri.EscapeDataString(query)}&limit=15&fmt=json"),
                                           null, bypass, cancellationToken);
        if (json == null) return [];
        using var document = JsonDocument.Parse(json);
        var hits = new List<MbReleaseGroup>();
        if (document.RootElement.TryGetProperty("release-groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
            foreach (var group in groups.EnumerateArray())
                if (ReleaseGroup(group, []) is { } hit) hits.Add(hit);
        return hits;
    }

    /// <summary>
    ///     The Fix-match picker's artist search: MusicBrainz's own ranking for free text (name, alias or sort name; every
    ///     word must appear), best first.
    /// </summary>
    public Task<IReadOnlyList<MbArtistHit>> FindArtistsAsync(string text, CancellationToken cancellationToken)
        => ArtistHitsAsync(Words(text), cancellationToken);

    /// <summary> The Fix-match picker's album search: release groups whose title has every word, by an artist when given. </summary>
    public async Task<IReadOnlyList<MbReleaseGroup>> FindReleaseGroupsAsync(string title, string? artist, CancellationToken cancellationToken)
    {
        var query = $"releasegroup:({Words(title)})" + (string.IsNullOrWhiteSpace(artist) ? "" : $" AND artist:({Words(artist)})");
        var json = await _web.GetJsonAsync(MusicBucket.MusicBrainz, new Uri($"{MusicBrainzBase}release-group?query={Uri.EscapeDataString(query)}&limit=20&fmt=json"),
                                           null, false, cancellationToken);
        if (json == null) return [];
        using var document = JsonDocument.Parse(json);
        var hits = new List<MbReleaseGroup>();
        if (document.RootElement.TryGetProperty("release-groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
            foreach (var group in groups.EnumerateArray())
                if (ReleaseGroup(group, []) is { } hit) hits.Add(hit);
        return hits;
    }

    private async Task<IReadOnlyList<MbArtistHit>> ArtistHitsAsync(string query, CancellationToken cancellationToken)
    {
        var json = await _web.GetJsonAsync(MusicBucket.MusicBrainz, new Uri($"{MusicBrainzBase}artist?query={Uri.EscapeDataString(query)}&limit=20&fmt=json"),
                                           null, false, cancellationToken);
        if (json == null) return [];
        using var document = JsonDocument.Parse(json);
        var hits = new List<MbArtistHit>();
        if (document.RootElement.TryGetProperty("artists", out var artists) && artists.ValueKind == JsonValueKind.Array)
            foreach (var artist in artists.EnumerateArray())
                if (IdentityKeys.NormalizeMusicBrainzId(Text(artist, "id")) is { } id && Text(artist, "name") is { } name)
                    hits.Add(new MbArtistHit(id, name, Text(artist, "disambiguation"), [], Text(artist, "type"), Text(artist, "country"),
                                             artist.TryGetProperty("life-span", out var span) ? Year(Text(span, "begin")) : null));
        return hits;
    }

    /// <summary> Free text as Lucene terms that must all match: <c>OK Computer!</c> → <c>+OK +Computer\!</c>. </summary>
    internal static string Words(string text)
    {
        var words = SpacePattern().Split(text.Trim()).Where(w => w.Length > 0).Take(12)
                                  .Select(w => "+" + LuceneSpecial().Replace(w, @"\$0"));
        return string.Join(' ', words);
    }

    /******************************************************************
     *  Cover Art Archive
     ******************************************************************/

    /// <summary>
    ///     The front cover (1200 px) of a release (<paramref name="releaseGroup"/> = false) or release group;
    ///     <see langword="null"/> when there is none. Redirects are followed only within coverartarchive.org and archive.org.
    /// </summary>
    public Task<byte[]?> GetFrontCoverAsync(string mbid, bool releaseGroup, CancellationToken cancellationToken)
    {
        var id = RequireMbid(mbid);
        return _web.GetImageAsync(MusicBucket.CoverArt, new Uri($"https://coverartarchive.org/{(releaseGroup ? "release-group" : "release")}/{id}/front-1200"),
                                  IsCoverArtHost, cancellationToken);
    }

    /// <summary> coverartarchive.org, archive.org and its *.archive.org storage nodes. </summary>
    public static bool IsCoverArtHost(Uri url)
        => url.Host is "coverartarchive.org" or "archive.org" || url.Host.EndsWith(".archive.org", StringComparison.Ordinal);

    /******************************************************************
     *  Wikidata, Wikipedia, Commons
     ******************************************************************/

    /// <summary>
    ///     The article titles of a Wikidata item in <paramref name="language"/>'s and English Wikipedia
    ///     (<c>wiki code → title</c>; <see langword="null"/> when the item is gone).
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>?> GetSitelinksAsync(string wikidataId, string language, bool bypass, CancellationToken cancellationToken)
    {
        var qid = RequireQid(wikidataId);
        var sites = string.Join('|', new[] { language, "en" }.Distinct().Select(l => RequireLanguage(l) + "wiki"));
        var json = await _web.GetJsonAsync(MusicBucket.Wikimedia,
            new Uri($"https://www.wikidata.org/w/api.php?action=wbgetentities&ids={qid}&props=sitelinks&sitefilter={Uri.EscapeDataString(sites)}&format=json"),
            null, bypass, cancellationToken);
        if (json == null) return null;
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("entities", out var entities) || !entities.TryGetProperty(qid, out var entity)) return null;
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        if (entity.TryGetProperty("sitelinks", out var sitelinks) && sitelinks.ValueKind == JsonValueKind.Object)
            foreach (var link in sitelinks.EnumerateObject())
                if (Text(link.Value, "title") is { Length: > 0 } title) titles[link.Name] = title;
        return titles;
    }

    /// <summary> The Commons file name of a Wikidata item's image (P18), or <see langword="null"/>. </summary>
    public async Task<string?> GetImageFileAsync(string wikidataId, bool bypass, CancellationToken cancellationToken)
    {
        var qid = RequireQid(wikidataId);
        var json = await _web.GetJsonAsync(MusicBucket.Wikimedia,
            new Uri($"https://www.wikidata.org/w/api.php?action=wbgetclaims&entity={qid}&property=P18&format=json"), null, bypass, cancellationToken);
        if (json == null) return null;
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("claims", out var claims) || !claims.TryGetProperty("P18", out var p18) || p18.ValueKind != JsonValueKind.Array) return null;
        foreach (var claim in p18.EnumerateArray())
            if (claim.TryGetProperty("mainsnak", out var snak) && snak.TryGetProperty("datavalue", out var value) && Text(value, "value") is { Length: > 0 } file)
                return file;
        return null;
    }

    /// <summary> The lead summary of a Wikipedia article (plain text), or <see langword="null"/> (no article, a disambiguation page). </summary>
    public async Task<WikiSummary?> GetWikipediaSummaryAsync(string language, string title, bool bypass, CancellationToken cancellationToken)
    {
        var lang = RequireLanguage(language);
        var path = Uri.EscapeDataString(title.Trim().Replace(' ', '_'));
        var json = await _web.GetJsonAsync(MusicBucket.Wikimedia, new Uri($"https://{lang}.wikipedia.org/api/rest_v1/page/summary/{path}"), null, bypass, cancellationToken);
        if (json == null) return null;
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (Text(root, "type") is "disambiguation" or "no-extract") return null;
        // The summary drops parentheticals and can leave "Thom Yorke ; brothers": no space before punctuation.
        var extract = Text(root, "extract") is { } raw ? SpaceBeforePunctuation().Replace(SpacePattern().Replace(raw, " "), "$1").Trim() : null;
        if (string.IsNullOrEmpty(extract)) return null;
        var page = root.TryGetProperty("content_urls", out var urls) && urls.TryGetProperty("desktop", out var desktop) ? Text(desktop, "page") : null;
        page = page != null && Uri.TryCreate(page, UriKind.Absolute, out var pageUrl) && MusicWeb.IsPlainHttps(pageUrl) && pageUrl.Host == $"{lang}.wikipedia.org"
            ? pageUrl.GetLeftPart(UriPartial.Path)
            : $"https://{lang}.wikipedia.org/wiki/{path}";
        return new WikiSummary(extract.Length > 4000 ? extract[..4000] : extract, page, lang);
    }

    /// <summary> A Commons file's 1200 px rendition with its licence facts, or <see langword="null"/>. </summary>
    public async Task<CommonsPhoto?> GetCommonsPhotoAsync(string fileName, bool bypass, CancellationToken cancellationToken)
    {
        var name = fileName.Trim();
        if (name.Length is 0 or > 240 || name.Any(ch => char.IsControl(ch) || ch is '|' or '#' or '<' or '>' or '[' or ']' or '{' or '}')) return null;
        var json = await _web.GetJsonAsync(MusicBucket.Wikimedia,
            new Uri("https://commons.wikimedia.org/w/api.php?action=query&prop=imageinfo&iiprop=url%7Csize%7Csha1%7Cextmetadata&iiurlwidth=1200"
                    + "&iiextmetadatafilter=LicenseShortName%7CArtist%7CAttributionRequired%7CLicenseUrl&format=json&titles="
                    + Uri.EscapeDataString("File:" + name)), null, bypass, cancellationToken);
        if (json == null) return null;
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("query", out var query) || !query.TryGetProperty("pages", out var pages) || pages.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var page in pages.EnumerateObject())
        {
            if (!page.Value.TryGetProperty("imageinfo", out var infos) || infos.ValueKind != JsonValueKind.Array || infos.GetArrayLength() == 0) continue;
            var info = infos[0];
            var source = Text(info, "thumburl") ?? Text(info, "url");
            if (source == null || !Uri.TryCreate(source, UriKind.Absolute, out var url)) continue;
            url = new Uri(url.GetLeftPart(UriPartial.Path));   // no tracking query
            if (!IsCommonsImage(url)) continue;
            var width = Int(info, "thumbwidth") ?? Int(info, "width") ?? 0;
            var height = Int(info, "thumbheight") ?? Int(info, "height") ?? 0;
            var meta = info.TryGetProperty("extmetadata", out var extmetadata) ? extmetadata : default;
            var license = Meta(meta, "LicenseShortName");
            if (string.IsNullOrWhiteSpace(license)) continue;
            var pageUrl = Text(info, "descriptionurl") is { } description && Uri.TryCreate(description, UriKind.Absolute, out var descriptionUrl)
                          && MusicWeb.IsPlainHttps(descriptionUrl) && descriptionUrl.Host == "commons.wikimedia.org"
                ? descriptionUrl.GetLeftPart(UriPartial.Path)
                : "https://commons.wikimedia.org/wiki/" + Uri.EscapeDataString("File:" + name.Replace(' ', '_'));
            var licenseUrl = Meta(meta, "LicenseUrl") is { } link && Uri.TryCreate(link.StartsWith("//", StringComparison.Ordinal) ? "https:" + link : link, UriKind.Absolute, out var parsed)
                             && parsed.Scheme == Uri.UriSchemeHttps ? parsed.AbsoluteUri : null;
            var attribution = !string.Equals(Meta(meta, "AttributionRequired"), "false", StringComparison.OrdinalIgnoreCase);
            return new CommonsPhoto(url, width, height, Clean(license, 80)!, licenseUrl, Clean(StripTags(Meta(meta, "Artist")), 200), pageUrl, attribution, Text(info, "sha1"));
        }
        return null;
    }

    /// <summary> Downloads a Commons rendition (upload.wikimedia.org / thumb.wikimedia.org only). </summary>
    public Task<byte[]?> GetCommonsImageAsync(Uri url, CancellationToken cancellationToken)
        => IsCommonsImage(url) ? _web.GetImageAsync(MusicBucket.WikimediaImages, url, IsCommonsImage, cancellationToken) : Task.FromResult<byte[]?>(null);

    /// <summary> An https Commons media URL. </summary>
    public static bool IsCommonsImage(Uri url)
        => MusicWeb.IsPlainHttps(url) && url.Host is "upload.wikimedia.org" or "thumb.wikimedia.org"
           && url.AbsolutePath.StartsWith("/wikipedia/commons/", StringComparison.Ordinal) && string.IsNullOrEmpty(url.Query);

    /******************************************************************
     *  fanart.tv
     ******************************************************************/

    /// <summary>
    ///     fanart.tv's images of an artist (and its albums' covers by release group); <see langword="null"/> when fanart.tv
    ///     knows the artist not or no project key is in effect. The project key travels in the <c>api-key</c> header and the
    ///     user's personal key, when set, in <c>client-key</c> alongside it — never in a URL.
    /// </summary>
    public async Task<FanartArtist?> GetFanartArtistAsync(string artistMbid, string? personalKey, bool bypass, CancellationToken cancellationToken)
    {
        var id = RequireMbid(artistMbid);
        if (ProjectKey is not { } projectKey || string.IsNullOrWhiteSpace(projectKey)) return null;
        var headers = new List<KeyValuePair<string, string>> { new("api-key", projectKey.Trim()) };
        var personal = personalKey?.Trim();
        if (!string.IsNullOrEmpty(personal) && personal.Length <= 128 && personal.All(char.IsAsciiLetterOrDigit)) headers.Add(new("client-key", personal));
        var json = await _web.GetJsonAsync(MusicBucket.Fanart, new Uri($"https://webservice.fanart.tv/v3.2/music/{id}"), headers, bypass, cancellationToken);
        if (json == null) return null;
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        var covers = new Dictionary<string, IReadOnlyList<FanartImage>>(StringComparer.Ordinal);
        if (root.TryGetProperty("albums", out var albums))
        {
            // v3.2 lists albums as an array with release_group_id; v3 keyed them by release group.
            IEnumerable<(string? Id, JsonElement Album)> entries = albums.ValueKind switch
            {
                JsonValueKind.Array  => albums.EnumerateArray().Select(a => (Text(a, "release_group_id"), a)),
                JsonValueKind.Object => albums.EnumerateObject().Select(p => ((string?)p.Name, p.Value)),
                _                    => [],
            };
            foreach (var (albumId, album) in entries)
                if (IdentityKeys.NormalizeMusicBrainzId(albumId) is { } group && FanartImages(album, "albumcover") is { Count: > 0 } list)
                    covers[group] = list;
        }
        var logos = FanartImages(root, "hdmusiclogo");
        return new FanartArtist(FanartImages(root, "artistthumb"), FanartImages(root, "artistbackground"),
                                logos.Count > 0 ? logos : FanartImages(root, "musiclogo"), covers);
    }

    /// <summary> Downloads a fanart.tv image (assets.fanart.tv only). </summary>
    public Task<byte[]?> GetFanartImageAsync(Uri url, CancellationToken cancellationToken)
        => IsFanartImage(url) ? _web.GetImageAsync(MusicBucket.FanartImages, url, IsFanartImage, cancellationToken) : Task.FromResult<byte[]?>(null);

    /// <summary> An https assets.fanart.tv image URL. </summary>
    public static bool IsFanartImage(Uri url)
        => MusicWeb.IsPlainHttps(url) && url.Host == "assets.fanart.tv" && url.AbsolutePath.StartsWith("/fanart/", StringComparison.Ordinal);

    /******************************************************************
     *  TheAudioDB
     ******************************************************************/

    /// <summary> TheAudioDB's key when the user set none; <see langword="null"/> = <see cref="AudioDbBuiltInCredential.Key"/>. Tests set a stand-in. </summary>
    internal string? AudioDbBuiltInKey { get; set; }

    /// <summary> Whether TheAudioDB can be asked: the user's key (<paramref name="userKey"/>), else a built-in key in effect. </summary>
    public bool HasAudioDb(string? userKey) => AudioDbKey(userKey) != null;

    /// <summary>
    ///     The key to send: the user's own (letters and digits; a premium key, asked through the v2 API), else the built-in free
    ///     key (the v1 API), else <see langword="null"/>.
    /// </summary>
    private (string Key, bool Premium)? AudioDbKey(string? userKey)
    {
        var own = userKey?.Trim();
        if (!string.IsNullOrEmpty(own) && own.Length <= 64 && own.All(char.IsAsciiLetterOrDigit)) return (own, true);
        var builtIn = (AudioDbBuiltInKey ?? AudioDbBuiltInCredential.Key)?.Trim();
        return string.IsNullOrEmpty(builtIn) || !builtIn.All(char.IsAsciiLetterOrDigit) ? null : (builtIn, false);
    }

    /// <summary>
    ///     TheAudioDB's artist for a MusicBrainz artist; <see langword="null"/> when it has none or no key is in effect. The free
    ///     key goes through the v1 API, in its URL path (<c>artist-mb.php</c>, answering <c>artists</c>); the user's premium key
    ///     through the v2 API, in the <c>X-API-KEY</c> header (<c>lookup/artist_mb</c>, answering <c>lookup</c>) — never in a URL.
    /// </summary>
    public async Task<AudioDbArtist?> GetAudioDbArtistAsync(string artistMbid, string? userKey, bool bypass, CancellationToken cancellationToken)
    {
        var id = RequireMbid(artistMbid);
        if (AudioDbKey(userKey) is not { } key) return null;
        var json = key.Premium
            ? await _web.GetJsonAsync(MusicBucket.AudioDbPremium, new Uri($"https://www.theaudiodb.com/api/v2/json/lookup/artist_mb/{id}"), AudioDbHeader(key.Key), bypass, cancellationToken)
            : await _web.GetJsonAsync(MusicBucket.AudioDb, new Uri($"https://www.theaudiodb.com/api/v1/json/{key.Key}/artist-mb.php?i={id}"), null, bypass, cancellationToken);
        return AudioDbArtists(json, key.Premium ? "lookup" : "artists").FirstOrDefault();
    }

    /// <summary>
    ///     TheAudioDB's artists for a name (as Jellyfin searches it); empty without a key. v1: <c>search.php</c>, answering
    ///     <c>artists</c>; v2: <c>search/artist/{name}</c>, answering <c>search</c> (a shorter record, the MusicBrainz id kept).
    /// </summary>
    public async Task<IReadOnlyList<AudioDbArtist>> SearchAudioDbArtistsAsync(string name, string? userKey, bool bypass, CancellationToken cancellationToken)
    {
        if (AudioDbKey(userKey) is not { } key || string.IsNullOrWhiteSpace(name)) return [];
        var escaped = Uri.EscapeDataString(name.Trim());
        var json = key.Premium
            ? await _web.GetJsonAsync(MusicBucket.AudioDbPremium, new Uri($"https://www.theaudiodb.com/api/v2/json/search/artist/{escaped}"), AudioDbHeader(key.Key), bypass, cancellationToken)
            : await _web.GetJsonAsync(MusicBucket.AudioDb, new Uri($"https://www.theaudiodb.com/api/v1/json/{key.Key}/search.php?s={escaped}"), null, bypass, cancellationToken);
        return AudioDbArtists(json, key.Premium ? "search" : "artists");
    }

    private static IReadOnlyList<KeyValuePair<string, string>> AudioDbHeader(string key) => [new("X-API-KEY", key)];

    /// <summary> Downloads a TheAudioDB image (its own image hosts only). </summary>
    public Task<byte[]?> GetAudioDbImageAsync(Uri url, CancellationToken cancellationToken)
        => IsAudioDbImage(url) ? _web.GetImageAsync(MusicBucket.AudioDbImages, url, IsAudioDbImage, cancellationToken) : Task.FromResult<byte[]?>(null);

    /// <summary> An https image URL on TheAudioDB's own hosts (<c>r2.theaudiodb.com</c>, <c>www.theaudiodb.com</c>). </summary>
    public static bool IsAudioDbImage(Uri url)
        => MusicWeb.IsPlainHttps(url) && (url.Host is "r2.theaudiodb.com" or "www.theaudiodb.com")
           && url.AbsolutePath.StartsWith("/images/media/", StringComparison.Ordinal);

    /// <summary> The artists of a TheAudioDB answer, listed under <paramref name="list"/> (<c>artists</c> in v1; <c>lookup</c>, <c>search</c> in v2). </summary>
    private static IReadOnlyList<AudioDbArtist> AudioDbArtists(string? json, string list)
    {
        if (json == null) return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(list, out var artists) || artists.ValueKind != JsonValueKind.Array) return [];
            var found = new List<AudioDbArtist>();
            foreach (var artist in artists.EnumerateArray())
            {
                if (Text(artist, "idArtist") is not { Length: > 0 } id || Text(artist, "strArtist") is not { Length: > 0 } name) continue;
                var fanart = new[] { "strArtistFanart", "strArtistFanart2", "strArtistFanart3", "strArtistFanart4" }.Select(f => AudioDbImage(artist, f)).OfType<Uri>().ToList();
                found.Add(new AudioDbArtist(id, name, IdentityKeys.NormalizeMusicBrainzId(Text(artist, "strMusicBrainzID")), AudioDbImage(artist, "strArtistThumb"), fanart,
                                           AudioDbImage(artist, "strArtistLogo")));
            }
            return found;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static Uri? AudioDbImage(JsonElement artist, string name)
    {
        var text = Text(artist, name)?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (text.StartsWith("http://", StringComparison.Ordinal)) text = "https://" + text["http://".Length..];
        return Uri.TryCreate(text, UriKind.Absolute, out var url) && IsAudioDbImage(url) ? url : null;
    }

    private static IReadOnlyList<FanartImage> FanartImages(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array) return [];
        var images = new List<FanartImage>();
        foreach (var image in list.EnumerateArray())
        {
            var text = Text(image, "url");
            if (text == null) continue;
            if (text.StartsWith("http://assets.fanart.tv/", StringComparison.Ordinal)) text = "https://" + text["http://".Length..];
            if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || !IsFanartImage(url)) continue;
            var language = Text(image, "lang");
            if (name == "hdmusiclogo" || name == "musiclogo")
                if (language is { Length: > 0 } && language is not ("en" or "00")) continue;
            images.Add(new FanartImage(url, Int(image, "likes") ?? 0));
        }
        return images.OrderByDescending(i => i.Likes).ToList();
    }

    /******************************************************************
     *  Parsing helpers
     ******************************************************************/

    private static MbReleaseGroup? ReleaseGroup(JsonElement group, IReadOnlyList<string> genres)
    {
        if (IdentityKeys.NormalizeMusicBrainzId(Text(group, "id")) is not { } id || Text(group, "title") is not { } title) return null;
        string? artistId = null, artistName = null;
        if (group.TryGetProperty("artist-credit", out var credits) && credits.ValueKind == JsonValueKind.Array && credits.GetArrayLength() > 0)
        {
            var parts = credits.EnumerateArray().ToList();
            if (parts[0].TryGetProperty("artist", out var first)) artistId = IdentityKeys.NormalizeMusicBrainzId(Text(first, "id"));
            artistName = string.Concat(parts.Select(p => (Text(p, "name") ?? (p.TryGetProperty("artist", out var a) ? Text(a, "name") : null) ?? "") + (Text(p, "joinphrase") ?? "")));
        }
        var secondary = group.TryGetProperty("secondary-types", out var types) && types.ValueKind == JsonValueKind.Array
            ? types.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToList()
            : [];
        return new MbReleaseGroup(id, title, Year(Text(group, "first-release-date")), Text(group, "primary-type"), genres, artistId, artistName,
                                  Text(group, "disambiguation") is { Length: > 0 } comment ? comment : null, secondary);
    }

    /// <summary> The year of a MusicBrainz date (<c>1997</c>, <c>1997-05</c>, <c>1997-05-21</c>). </summary>
    private static int? Year(string? date)
        => date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var y) && y > 1000 ? y : null;

    /// <summary> Genre names, most votes first (ties by name). </summary>
    private static IReadOnlyList<string> Genres(JsonElement root)
    {
        if (!root.TryGetProperty("genres", out var genres) || genres.ValueKind != JsonValueKind.Array) return [];
        return genres.EnumerateArray()
                     .Select(g => (Name: Text(g, "name"), Count: Int(g, "count") ?? 0))
                     .Where(g => !string.IsNullOrWhiteSpace(g.Name) && g.Name!.Length <= 64)
                     .OrderByDescending(g => g.Count).ThenBy(g => g.Name, StringComparer.Ordinal)
                     .Select(g => g.Name!).ToList();
    }

    /// <summary> A Lucene phrase: the text in quotes with <c>\</c> and <c>"</c> escaped. </summary>
    internal static string Phrase(string text)
        => "\"" + text.Trim().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static string RequireMbid(string value)
        => IdentityKeys.NormalizeMusicBrainzId(value) ?? throw new ArgumentException("Not a MusicBrainz id.", nameof(value));

    private static string RequireQid(string value)
        => QidPattern().IsMatch(value) ? value : throw new ArgumentException("Not a Wikidata id.", nameof(value));

    private static string RequireLanguage(string value)
        => LanguagePattern().IsMatch(value) ? value : throw new ArgumentException("Not a language code.", nameof(value));

    /// <summary> The Wikidata id of a <c>https://www.wikidata.org/wiki/Q…</c> URL. </summary>
    internal static string? WikidataFromUrl(string? url)
    {
        if (url == null || !Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Host != "www.wikidata.org") return null;
        var last = parsed.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? "";
        return QidPattern().IsMatch(last) ? last : null;
    }

    /// <summary> The Wikipedia language of a metadata language (<c>de-DE</c> → <c>de</c>); English when unusable. </summary>
    public static string WikipediaLanguage(string? metadataLanguage)
    {
        var lang = (metadataLanguage ?? "").Split('-', 2)[0].Trim().ToLowerInvariant();
        return LanguagePattern().IsMatch(lang) ? lang : "en";
    }

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Int(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        return value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private static string? Meta(JsonElement meta, string name)
        => meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty(name, out var entry) ? Text(entry, "value") : null;

    private static string? StripTags(string? html)
        => html == null ? null : WebUtility.HtmlDecode(TagPattern().Replace(html, " "));

    private static string? Clean(string? text, int max)
    {
        if (text == null) return null;
        var collapsed = SpacePattern().Replace(text, " ").Trim();
        if (collapsed.Length == 0) return null;
        return collapsed.Length > max ? collapsed[..max] : collapsed;
    }

    [GeneratedRegex(@"^Q[1-9][0-9]{0,11}$")]
    private static partial Regex QidPattern();

    [GeneratedRegex(@"^[a-z]{2,3}$")]
    private static partial Regex LanguagePattern();

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpacePattern();

    [GeneratedRegex(@"\s+([;,.:!?])")]
    private static partial Regex SpaceBeforePunctuation();

    [GeneratedRegex(@"[+\-&|!(){}\[\]^""~*?:\\/]")]
    private static partial Regex LuceneSpecial();
}
