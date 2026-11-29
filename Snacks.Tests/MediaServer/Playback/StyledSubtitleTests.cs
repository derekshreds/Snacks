using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Subtitles;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     An ASS/SSA track is also served as its original script — every style, position, colour and
///     drawing kept, which the WebVTT conversion drops — with the file's font attachments, at session-scoped, session-authorized
///     URLs next to its WebVTT (which stays the default), and <c>styled</c> says whether the script uses any of that. Fonts are
///     addressed by their position in the file's list, never by a name; non-font attachments and oversized fonts are left out.
/// </summary>
[Collection("EnvConfigOverrides")]                    // the session harness sets SNACKS_WORK_DIR (MediaServerTestSupport)
public sealed class StyledSubtitleTests(PlaybackTestMedia media) : IClassFixture<PlaybackTestMedia>
{
    private static string Base(JsonObject session) => "/api/media/v1/playback/sessions/" + session["sessionId"]!.GetValue<string>() + "/";

    /// <summary>
    ///     Member <paramref name="name"/> of <paramref name="node"/>, asserted present first — a missing member fails the test with
    ///     its name instead of a NullReferenceException.
    /// </summary>
    private static JsonNode Member(JsonNode? node, string name)
    {
        node.Should().NotBeNull($"the object holding {name}");
        node!.AsObject().ContainsKey(name).Should().BeTrue($"the member {name} is there");
        node[name].Should().NotBeNull(name);
        return node[name]!;
    }

    [Fact]
    public void A_script_is_styled_when_it_positions_colours_or_aligns_anything_beyond_bold_italic_and_underline()
    {
        AssScript.IsStyled(PlaybackTestMedia.StyledAss).Should().BeTrue();
        AssScript.IsStyled(PlaybackTestMedia.PlainAss).Should().BeFalse("bold and italic survive the WebVTT conversion");
        AssScript.LooksLikeScript("﻿\n[Script Info]\nTitle: x").Should().BeTrue();
        AssScript.LooksLikeScript("WEBVTT\n").Should().BeFalse();

        string Event(string text) => PlaybackTestMedia.PlainAss.Replace("{\\b1}Bold{\\b0} and {\\i1}italic{\\i0}", text);
        foreach (var styled in new[] { "{\\an8}Top", "{\\move(1,2,3,4)}x", "{\\fnArial}x", "{\\1c&H00FF00&}x", "{\\p1}m 0 0 l 10 10{\\p0}", "{\\k20}ka{\\k30}ra", "{\\fad(200,200)}x",
                                       "{\\i1\\blur2}x" })
            AssScript.IsStyled(Event(styled)).Should().BeTrue(styled);
        foreach (var plain in new[] { "{\\b1}x{\\b0}", "{\\u1}x", "{\\s1}x{\\r}", "no tags at all", "a {comment} without a backslash" })
            AssScript.IsStyled(Event(plain)).Should().BeFalse(plain);
        AssScript.IsStyled(PlaybackTestMedia.PlainAss.Replace(",2,10,10,10,1", ",8,10,10,10,1")).Should().BeTrue("a style at the top of the screen");
    }

    [Fact]
    public void Times_a_shift_moved_before_zero_start_at_zero_and_events_over_by_then_are_dropped()
    {
        var shifted = "[Events]\nDialogue: 0,0:00:00.-50,0:00:01.50,Default,,0,0,0,,Starts early\nDialogue: 0,0:00:00.-90,0:00:00.-10,Default,,0,0,0,,Over\n"
                      + "Dialogue: 0,0:00:00.50,0:00:02.50,Sign,,0,0,0,,{\\pos(1,2)}Kept, with a comma\n";
        AssScript.ClampTimes(shifted).Should().Be("[Events]\nDialogue: 0,0:00:00.00,0:00:01.50,Default,,0,0,0,,Starts early\n"
                                                  + "Dialogue: 0,0:00:00.50,0:00:02.50,Sign,,0,0,0,,{\\pos(1,2)}Kept, with a comma\n");
        AssScript.ClampTimes(PlaybackTestMedia.StyledAss).Should().BeSameAs(PlaybackTestMedia.StyledAss, "nothing before 0: unchanged");
    }

    [Theory]
    [InlineData("application/x-truetype-font", "Sans.ttf", "font/ttf")]
    [InlineData("application/vnd.ms-opentype", "Sans.otf", "font/otf")]
    [InlineData(null, "Sans.woff2", "font/woff2")]
    [InlineData("font/collection", "Sans", "font/collection")]
    [InlineData("text/plain", "notes.txt", null)]
    [InlineData("image/png", "cover.png", null)]
    public void Only_font_attachments_are_offered(string? mimeType, string fileName, string? type)
        => SubtitleFont.ContentTypeOf(mimeType, fileName).Should().Be(type);

    [Fact]
    public void A_font_is_named_by_its_safe_characters_and_must_start_with_a_font_signature()
    {
        SubtitleFont.SafeName("../../etc/Synthetic Sans.ttf", 0, "font/ttf").Should().Be("SyntheticSans.ttf");
        SubtitleFont.SafeName("..", 3, "font/otf").Should().Be("font-3.otf");
        SubtitleFont.LooksLikeFont(PlaybackTestMedia.SyntheticFont).Should().BeTrue();
        SubtitleFont.LooksLikeFont("OTTO"u8).Should().BeTrue();
        SubtitleFont.LooksLikeFont("wOF2"u8).Should().BeTrue();
        SubtitleFont.LooksLikeFont("<scr"u8).Should().BeFalse();
    }

    [FfmpegFact]
    public async Task The_original_script_and_the_fonts_are_extracted_once_under_their_caps()
    {
        var metadata = media.NewDirectory("ass-metadata");
        var vtt = new VttService(new VttOptions(), () => metadata);
        var path = media.Get("ass.mkv");
        var info = new FileInfo(path);
        var file = new LibraryFile { Id = 41, Path = path, Directory = Path.GetDirectoryName(path)!, Size = info.Length, Mtime = info.LastWriteTimeUtc.Ticks, Container = "matroska" };
        var track = new StoredSubtitleStream { Id = "e1", Source = "embedded", Index = 1, Codec = "ass" };

        vtt.Styled(file, track, 0).Should().BeNull("not extracted yet");
        var ass = await vtt.GetAssPathAsync(file, track, 0, CancellationToken.None);
        ass.Should().EndWith($"41-{file.Size}-{file.Mtime}-e1.ass");
        var text = await File.ReadAllTextAsync(ass);
        text.Should().Contain("Style: Sign,Synthetic Sans,36").And.Contain("{\\pos(640,100)\\c&H0000FF&}A positioned sign").And.Contain("Dialogue: 0,0:00:01.00,0:00:03.00");
        vtt.Styled(ass).Should().BeTrue();
        vtt.Styled(file, track, 0).Should().BeTrue();
        var written = File.GetLastWriteTimeUtc(ass);
        (await vtt.GetAssPathAsync(file, track, 0, CancellationToken.None)).Should().Be(ass);
        File.GetLastWriteTimeUtc(ass).Should().Be(written, "extracted once per file version, track and shift");

        // On a playback whose time starts 1.5 s into the file: the WebVTT's clock, an event moved before 0 starting at 0.
        var shifted = await File.ReadAllTextAsync(await vtt.GetAssPathAsync(file, track, 1.5, CancellationToken.None));
        shifted.Should().Contain("Dialogue: 0,0:00:00.00,0:00:01.50,Default").And.Contain("Dialogue: 0,0:00:00.50,0:00:02.50,Sign");

        // The fonts: the TrueType attachment (its name made safe), not the text attachment.
        var fonts = await vtt.GetFontsAsync(file, CancellationToken.None);
        fonts.Should().ContainSingle().Which.Should().Match<SubtitleFont>(f => f.Ordinal == 0 && f.StreamIndex == 2 && f.Name == "SyntheticSans.ttf"
                                                                               && f.ContentType == "font/ttf" && f.Size == PlaybackTestMedia.SyntheticFont.Length);
        var font = await vtt.GetFontPathAsync(file, fonts[0], CancellationToken.None);
        (await File.ReadAllBytesAsync(font)).Should().Equal(PlaybackTestMedia.SyntheticFont);
        Path.GetDirectoryName(font).Should().Be(Path.GetDirectoryName(ass), "kept next to the subtitles, under a name of ours");
        (await new VttService(new VttOptions { MaxFontBytes = 8 }, () => media.NewDirectory("ass-small")).GetFontsAsync(file, CancellationToken.None))
            .Should().BeEmpty("over the per-font cap");
        (await new VttService(new VttOptions { MaxFonts = 0 }, () => media.NewDirectory("ass-none")).GetFontsAsync(file, CancellationToken.None))
            .Should().BeEmpty();
        vtt.Running.Should().Be(0);

        // A plain script is not styled; a text track that is not ASS has none.
        var plainPath = media.Get("ass-plain.mkv");
        var plainInfo = new FileInfo(plainPath);
        var plain = new LibraryFile { Id = 42, Path = plainPath, Directory = Path.GetDirectoryName(plainPath)!, Size = plainInfo.Length, Mtime = plainInfo.LastWriteTimeUtc.Ticks };
        vtt.Styled(await vtt.GetAssPathAsync(plain, track, 0, CancellationToken.None)).Should().BeFalse();
        var srt = () => vtt.GetAssPathAsync(file, track with { Codec = "subrip" }, 0, CancellationToken.None);
        await srt.Should().ThrowAsync<SubtitleFailedException>();
    }

    [FfmpegFact]
    public async Task An_attachment_that_claims_to_be_a_font_but_is_none_is_never_served_and_leaves_the_list()
    {
        // Type font/ttf and a .ttf name, but HTML bytes — only the signature check stops it.
        var metadata = media.NewDirectory("fakefont-metadata");
        var vtt = new VttService(new VttOptions(), () => metadata);
        var path = media.Get("ass-fakefont.mkv");
        var info = new FileInfo(path);
        var file = new LibraryFile { Id = 44, Path = path, Directory = Path.GetDirectoryName(path)!, Size = info.Length, Mtime = info.LastWriteTimeUtc.Ticks, Container = "matroska" };

        var fonts = await vtt.GetFontsAsync(file, CancellationToken.None);
        fonts.Select(f => (f.Ordinal, f.StreamIndex, f.Name)).Should().Equal((0, 2, "FakeSans.ttf"), (1, 3, "SyntheticSans.ttf"));
        var fake = () => vtt.GetFontPathAsync(file, fonts[0], CancellationToken.None);
        (await fake.Should().ThrowAsync<SubtitleFailedException>()).Which.Message.Should().Contain("not a font");
        Directory.EnumerateFiles(metadata, "*", SearchOption.AllDirectories).Should().BeEmpty("neither a .font nor a partial file is left behind");

        var after = await vtt.GetFontsAsync(file, CancellationToken.None);
        after.Should().ContainSingle("the attachment that is no font left the list").Which.Ordinal.Should().Be(1, "the others keep their ordinals");
        (await File.ReadAllBytesAsync(await vtt.GetFontPathAsync(file, after[0], CancellationToken.None))).Should().Equal(PlaybackTestMedia.SyntheticFont);
        vtt.Running.Should().Be(0);
    }

    [FfmpegFact]
    public async Task A_session_never_serves_an_attachment_that_is_no_font_and_stops_listing_it()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("ass-fakefont.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, subtitleId = "e1", profile = Profiles.Electron });
        var fontsUrl = session["subtitleFontsUrl"]!.GetValue<string>();

        var listed = JsonNode.Parse(await h.TextAsync(h.Browse.Adult, fontsUrl))!["fonts"]!.AsArray();
        listed.Select(f => f!["url"]!.GetValue<string>()).Should().Equal(Base(session) + "fonts/0", Base(session) + "fonts/1");
        var fake = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, Base(session) + "fonts/0");
        fake.StatusCode.Should().Be(HttpStatusCode.NotFound, "its bytes are no font, whatever its type says");
        fake.Content.Headers.ContentType?.MediaType.Should().NotStartWith("font/");

        var after = JsonNode.Parse(await h.TextAsync(h.Browse.Adult, fontsUrl))!["fonts"]!.AsArray();
        after.Select(f => f!["url"]!.GetValue<string>()).Should().Equal([Base(session) + "fonts/1"], "a URL that can only answer 404 is no longer offered");
        var real = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, Base(session) + "fonts/1");
        real.StatusCode.Should().Be(HttpStatusCode.OK);
        real.Content.Headers.ContentType!.MediaType.Should().Be("font/ttf");
        (await real.Content.ReadAsByteArrayAsync()).Should().Equal(PlaybackTestMedia.SyntheticFont);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, Base(session) + "fonts/0")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'));
    }

    [FfmpegFact]
    public async Task An_ass_sidecar_is_read_never_through_a_link_and_shifted_like_its_webvtt()
    {
        var folder = media.NewDirectory("ass-sidecar");
        var video = Path.Combine(folder, "Sidecar Movie.mkv");
        File.Copy(media.Get("ass-plain.mkv"), video);
        await File.WriteAllTextAsync(Path.Combine(folder, "Sidecar Movie.eng.ass"), PlaybackTestMedia.StyledAss, new UTF8Encoding(false));
        var info = new FileInfo(video);
        var file = new LibraryFile { Id = 43, Path = video, Directory = folder, Size = info.Length, Mtime = info.LastWriteTimeUtc.Ticks, StartTimeSeconds = 0 };
        var sidecar = new StoredSubtitleStream { Id = "xass1", Source = "sidecar", File = "Sidecar Movie.eng.ass", Codec = "ass" };
        var vtt = new VttService(new VttOptions(), () => media.NewDirectory("ass-sidecar-metadata"));
        var text = await File.ReadAllTextAsync(await vtt.GetAssPathAsync(file, sidecar, 0, CancellationToken.None));
        text.Should().Contain("{\\pos(640,100)\\c&H0000FF&}A positioned sign").And.Contain("Dialogue: 0,0:00:02.00,0:00:04.00,Sign");

        File.CreateSymbolicLink(Path.Combine(folder, "Linked.eng.ass"), Path.Combine(folder, "Sidecar Movie.eng.ass"));
        var linked = () => vtt.GetAssPathAsync(file, sidecar with { Id = "xass2", File = "Linked.eng.ass" }, 0, CancellationToken.None);
        await linked.Should().ThrowAsync<SubtitleFailedException>();
        var traversal = () => vtt.GetAssPathAsync(file, sidecar with { Id = "xass3", File = "../Sidecar Movie.eng.ass" }, 0, CancellationToken.None);
        await traversal.Should().ThrowAsync<SubtitleFailedException>();
    }

    [FfmpegFact]
    public async Task A_session_offers_the_script_and_the_fonts_next_to_the_webvtt_to_its_own_profile_only()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("ass.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, subtitleId = "e1", profile = Profiles.Electron });
        var track = Member(session, "subtitleTracks").AsArray().Single(t => Member(t, "id").GetValue<string>() == "e1")!;
        Member(track, "url").GetValue<string>().Should().Be(Base(session) + "subtitles/e1.vtt", "the WebVTT stays the default");
        Member(track, "assUrl").GetValue<string>().Should().Be(Base(session) + "subtitles/e1.ass");
        Member(session, "subtitleFontsUrl").GetValue<string>().Should().Be(Base(session) + "fonts");

        var response = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, Member(track, "assUrl").GetValue<string>());
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/x-ssa");
        response.Headers.GetValues("X-Snacks-Subtitle-Styled").Should().Equal("true");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await response.Content.ReadAsStringAsync()).Should().Contain("{\\pos(640,100)");

        var fonts = Member(JsonNode.Parse(await h.TextAsync(h.Browse.Adult, Member(session, "subtitleFontsUrl").GetValue<string>())), "fonts").AsArray();
        fonts.Should().ContainSingle();
        Member(fonts[0], "name").GetValue<string>().Should().Be("SyntheticSans.ttf");
        Member(fonts[0], "contentType").GetValue<string>().Should().Be("font/ttf");
        var url = Member(fonts[0], "url").GetValue<string>();
        url.Should().Be(Base(session) + "fonts/0");
        var bytes = await h.SendAsync(h.Browse.Adult, HttpMethod.Get, url);
        bytes.Content.Headers.ContentType!.MediaType.Should().Be("font/ttf");
        (await bytes.Content.ReadAsByteArrayAsync()).Should().Equal(PlaybackTestMedia.SyntheticFont);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, Base(session) + "fonts/1")).StatusCode.Should().Be(HttpStatusCode.NotFound, "the text attachment is no font");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, Base(session) + "fonts/-1")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Get, Base(session) + "subtitles/e9.ass")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Another profile's credentials: the session is not theirs (404, as for the WebVTT).
        foreach (var path in new[] { Member(track, "assUrl").GetValue<string>(), Member(session, "subtitleFontsUrl").GetValue<string>(), url })
            (await h.SendAsync(h.Browse.Kid, HttpMethod.Get, path)).StatusCode.Should().Be(HttpStatusCode.NotFound, path);

        // The next session of the same version knows the script is styled.
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'));
        var again = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, subtitleId = "e1", profile = Profiles.Electron });
        Member(Member(again, "subtitleTracks").AsArray().Single(t => Member(t, "id").GetValue<string>() == "e1"), "styled").GetValue<bool>().Should().BeTrue();
        again["trickplayUrl"]?.GetValue<string>().Should().Be(Base(again) + "trickplay.json");
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(again).TrimEnd('/'));
    }

    [FfmpegFact]
    public async Task A_session_without_an_ass_track_has_neither_member()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("h264.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, profile = Profiles.Electron });
        session.ContainsKey("subtitleFontsUrl").Should().BeFalse();
        session["subtitleTracks"]!.AsArray().Should().OnlyContain(t => !t!.AsObject().ContainsKey("assUrl") && !t.AsObject().ContainsKey("styled"));
        await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'));
    }
}
