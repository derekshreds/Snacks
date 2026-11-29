using System.Text.Json;
using FluentAssertions;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Realtime;
using Xunit;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary>
///     The node chunk wire format — the master's <see cref="NodeChunkWire.Create"/> and the node's
///     <see cref="NodeChunkWire.Decode"/> round-trip every engine value exactly (the recomputed plan hash and spec text equal the
///     master's), and the node refuses anything malformed, out of range, from another build, or able to reach an ffmpeg filter
///     graph with characters outside a closed alphabet. Pure; synthetic values only.
/// </summary>
public sealed class NodeChunkWireTests
{
    private const string Token = "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-AbCdE";

    private static readonly PlaybackInput Input = new(new SourceVersion(7, 123_456, 638_000_000_000_000_000), "/library/synthetic/title.mkv");

    private static SegmentPlan Plan(SegmentPlanMode mode = SegmentPlanMode.TwoLevel)
    {
        var index = new KeyframeIndex { FileId = 7, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = [0.042, 6.048, 12.054, 18.06, 24.066] };
        return SegmentPlanner.Plan(index, 30, mode, 23.976);
    }

    private static VideoTranscodeSpec Spec() => new()
    {
        Encoder = PlaybackEncoders.Libx264, Width = 1280, Height = 720, Bitrate = 4_000_000, Level = "3.1", Deinterlace = true,
        FrameDecimation = 2, DecimationSpacing = 0.0125, ColorPrimaries = "smpte170m", ColorTransfer = "bt709", ColorSpace = "smpte170m",
    };

    private static NodeChunkWork Work(VideoTranscodeSpec? spec = null, SegmentPlan? plan = null, int k = 1, int m = 2, byte[]? sup = null)
    {
        var chunk = ChunkWorks.Transcode(Input, plan ?? Plan(), spec ?? Spec(), k, m, seekPreroll: 16);
        return NodeChunkWire.Create(chunk, ChunkWorks.Producer(NodePlaybackFakes.Software), new NodeChunkSource { MediaSourceToken = Token }, sup, 12.5,
                                    TimeSpan.FromSeconds(90));
    }

    /// <summary> A wire copy through JSON (what the node really receives). </summary>
    private static NodeChunkWork Json(NodeChunkWork work)
        => JsonSerializer.Deserialize<NodeChunkWork>(JsonSerializer.Serialize(work, NodeChunkWire.Json), NodeChunkWire.Json)!;

    private static NodeChunkRefusal Refused(NodeChunkWork work)
    {
        NodeChunkWire.Decode(work, out var refusal).Should().BeNull();
        refusal.Should().NotBeNull();
        return refusal!;
    }

    /******************************************************************
     *  Round trip
     ******************************************************************/

    [Theory]
    [InlineData(SegmentPlanMode.TwoLevel)]
    [InlineData(SegmentPlanMode.Copy)]
    [InlineData(SegmentPlanMode.Fixed)]
    public void Every_engine_value_survives_the_wire_exactly(SegmentPlanMode mode)
    {
        var plan = Plan(mode) with { Origin = 600.25, SeekBySearch = true, CloseKeyframe = null };
        var spec = Spec() with { BurnIn = new BurnInSubtitle { Id = "s3", SidecarFile = "title.eng.sup", SidecarVersion = "123-456", SidecarShiftSeconds = 1.4, SourceStartSeconds = 1.4 } };
        var sup = "PG"u8.ToArray().Concat(new byte[40]).ToArray();
        var wire = Json(Work(spec, plan, 1, 2, sup));
        var decoded = NodeChunkWire.Decode(wire, out var refusal);
        refusal.Should().BeNull();
        decoded!.Plan.Hash.Should().Be(plan.Hash);
        decoded.Plan.Should().BeEquivalentTo(plan, o => o.Excluding(p => p.Hash));
        decoded.Spec.Should().Be(spec);
        decoded.Spec.Canonical.Should().Be(spec.Canonical);
        decoded.Version.Should().Be(Input.Version);
        (decoded.K, decoded.M, decoded.End).Should().Be((1, 2, 3));
        decoded.SeekPreroll.Should().Be(16);
        decoded.MediaSourceToken.Should().Be(Token);
        decoded.SharedPath.Should().BeNull();
        decoded.Sup.Should().Equal(sup);
        decoded.SupOffsetSeconds.Should().Be(12.5);
        decoded.Deadline.Should().Be(TimeSpan.FromSeconds(90));
        // The node rebuilds exactly the master's argv (everything but the input URL it builds itself).
        FfmpegPlaybackArgs.TranscodeChunk(Input, decoded.Plan, decoded.K, decoded.M, decoded.Spec, decoded.SeekPreroll, new BurnInChunk("/scratch/chunk.sup", 12.5))
            .Arguments.Arguments.Should().Equal(FfmpegPlaybackArgs.TranscodeChunk(Input, plan, 1, 2, spec, 16, new BurnInChunk("/scratch/chunk.sup", 12.5)).Arguments.Arguments);
    }

    [Fact]
    public void The_master_builds_only_transcode_chunks_of_the_producers_encoder()
    {
        var copy = new ChunkWork
        {
            Id = ChunkWork.NewId(), Start = 0, End = 2,
            Primary = RenditionDescriptor.ForCopy(Input, Plan(SegmentPlanMode.Copy), new VideoCopySpec(), "synthetic"),
        };
        var producer = ChunkWorks.Producer(NodePlaybackFakes.Software);
        var act = () => NodeChunkWire.Create(copy, producer, new NodeChunkSource { MediaSourceToken = Token }, null, 0, TimeSpan.FromSeconds(10));
        act.Should().Throw<ArgumentException>("copy runs stay on the master");
        var vt = ChunkWorks.Transcode(Input, Plan(), Spec() with { Encoder = PlaybackEncoders.VideoToolboxH264 }, 1, 1);
        var wrong = () => NodeChunkWire.Create(vt, producer, new NodeChunkSource { MediaSourceToken = Token }, null, 0, TimeSpan.FromSeconds(10));
        wrong.Should().Throw<ArgumentException>("the spec is the rung as executed by the producer");
        var noSup = () => NodeChunkWire.Create(ChunkWorks.Transcode(Input, Plan(), Spec() with { BurnIn = new BurnInSubtitle { Id = "e2", StreamIndex = 2 } }, 1, 1),
                                               producer, new NodeChunkSource { MediaSourceToken = Token }, null, 0, TimeSpan.FromSeconds(10));
        noSup.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void The_wire_names_its_members_in_camel_case_and_omits_nulls()
    {
        var json = JsonSerializer.Serialize(Work(), NodeChunkWire.Json);
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            "protocolVersion", "compatibilityId", "chunkId", "producer", "source", "plan", "planHash", "k", "m", "spec", "specCanonical", "seekPreroll", "deadlineSeconds");
        doc.RootElement.GetProperty("source").EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("fileId", "size", "mtimeUtcTicks", "mediaSourceToken");
        doc.RootElement.GetProperty("protocolVersion").GetInt32().Should().Be(ClusterPlaybackProtocol.Version);
        json.Should().NotContain("secret", "nothing secret travels in the work");
    }

    /******************************************************************
     *  Version refusal
     ******************************************************************/

    [Fact]
    public void Another_protocol_build_plan_mapping_or_spec_mapping_is_incompatible()
    {
        var protocol = Work(); protocol.ProtocolVersion = 2;
        Refused(protocol).Should().Match<NodeChunkRefusal>(r => r.Status == 409 && r.Error == NodeChunkErrors.Incompatible);
        var build = Work(); build.CompatibilityId = "AAAAAAAAAAAAAAAAAAAAAA";
        Refused(build).Error.Should().Be(NodeChunkErrors.Incompatible);
        var plan = Work(); plan.PlanHash = "BBBBBBBBBBBBBBBBBBBBBB";
        Refused(plan).Should().Match<NodeChunkRefusal>(r => r.Error == NodeChunkErrors.Incompatible && r.Detail.Contains("plan"));
        var spec = Work(); spec.SpecCanonical += "|gv99";
        Refused(spec).Should().Match<NodeChunkRefusal>(r => r.Error == NodeChunkErrors.Incompatible && r.Detail.Contains("spec"));
        // A value the master changed without the node knowing it (here: the bitrate) is caught by the spec text.
        var drift = Work(); drift.Spec.Bitrate += 1000;
        Refused(drift).Error.Should().Be(NodeChunkErrors.Incompatible);
        var boundary = Work(); boundary.Plan.Boundaries[2] += 0.001;
        Refused(boundary).Error.Should().Be(NodeChunkErrors.Incompatible);
    }

    /******************************************************************
     *  Malformed or out of range → 400 (before anything else happens)
     ******************************************************************/

    public static IEnumerable<object[]> BadWorks()
    {
        static object[] Case(string name, Action<NodeChunkWork> edit) => [name, edit];
        yield return Case("no chunk id", w => w.ChunkId = "");
        yield return Case("short chunk id", w => w.ChunkId = "mc_abc");
        yield return Case("traversal chunk id", w => w.ChunkId = "mc_../../../../etc/passwd00");
        yield return Case("chunk id with a slash", w => w.ChunkId = "mc_AAAAAAAAAA/AAAAAAAAAAA");
        yield return Case("no signature", w => w.Producer.SignatureId = "");
        yield return Case("signature with a quote", w => w.Producer.SignatureId = "abc\"def");
        yield return Case("device of another encoder", w => w.Producer.DeviceId = "apple");
        yield return Case("no file id", w => w.Source.FileId = 0);
        yield return Case("negative size", w => w.Source.Size = -1);
        yield return Case("no mtime", w => w.Source.MtimeUtcTicks = 0);
        yield return Case("both sources", w => w.Source.SharedPath = "/library/synthetic/title.mkv");
        yield return Case("no source", w => w.Source.MediaSourceToken = null);
        yield return Case("short token", w => w.Source.MediaSourceToken = "abc");
        yield return Case("token with a slash", w => w.Source.MediaSourceToken = Token[..42] + "/");
        yield return Case("relative shared path", w => { w.Source.MediaSourceToken = null; w.Source.SharedPath = "library/title.mkv"; });
        yield return Case("shared path with a NUL", w => { w.Source.MediaSourceToken = null; w.Source.SharedPath = "/library/a\0b.mkv"; });
        yield return Case("unknown mode", w => w.Plan.Mode = "Copy");
        yield return Case("keyframes short", w => w.Plan.KeyframeAt = w.Plan.KeyframeAt[..^1]);
        yield return Case("chunk starts short", w => w.Plan.ChunkStart = w.Plan.ChunkStart[..^1]);
        yield return Case("copy index short", w => w.Plan.CopyIndex = w.Plan.CopyIndex[..^1]);
        yield return Case("seek-from short", w => w.Plan.SeekFrom = [0]);
        yield return Case("NaN boundary", w => w.Plan.Boundaries[1] = double.NaN);
        yield return Case("descending boundaries", w => (w.Plan.Boundaries[1], w.Plan.Boundaries[2]) = (w.Plan.Boundaries[2], w.Plan.Boundaries[1]));
        yield return Case("first boundary not 0", w => w.Plan.Boundaries[0] = 0.5);
        yield return Case("duration before the last boundary", w => w.Plan.Duration = w.Plan.Boundaries[^1]);
        yield return Case("infinite keyframe", w => w.Plan.KeyframeAt[1] = double.PositiveInfinity);
        yield return Case("copy index out of range", w => w.Plan.CopyIndex[1] = 999);
        yield return Case("negative origin", w => w.Plan.Origin = -1);
        yield return Case("zero frame rate", w => w.Plan.FrameRate = 0);
        yield return Case("no boundaries", w => w.Plan.Boundaries = []);
        yield return Case("k negative", w => w.K = -1);
        yield return Case("k past the plan", w => w.K = w.Plan.Boundaries.Length);
        yield return Case("m zero", w => w.M = 0);
        yield return Case("m over 64", w => w.M = 65);
        yield return Case("k + m past the plan", w => w.M = w.Plan.Boundaries.Length);
        yield return Case("preroll zero", w => w.SeekPreroll = 0);
        yield return Case("preroll over 60", w => w.SeekPreroll = 61);
        yield return Case("no deadline", w => w.DeadlineSeconds = 0);
        yield return Case("deadline over an hour", w => w.DeadlineSeconds = 3601);
        yield return Case("odd width", w => w.Spec.Width = 1281);
        yield return Case("huge height", w => w.Spec.Height = 16384);
        yield return Case("bitrate too low", w => w.Spec.Bitrate = 1);
        yield return Case("level with a colon", w => w.Spec.Level = "4.0:x");
        yield return Case("decimation 0", w => w.Spec.FrameDecimation = 0);
        yield return Case("spacing NaN", w => w.Spec.DecimationSpacing = double.NaN);
        yield return Case("colour primaries injecting a filter", w => w.Spec.ColorPrimaries = "bt709,drawtext=text=x");
        yield return Case("colour transfer with a colon", w => w.Spec.ColorTransfer = "bt709:x=1");
        yield return Case("colour space with a quote", w => w.Spec.ColorSpace = "bt709'");
        yield return Case("colour tag with a trailing newline", w => w.Spec.ColorPrimaries = "bt709\n");
        yield return Case("level with a trailing newline", w => w.Spec.Level = "4.0\n");
        yield return Case("signature with a trailing newline", w => w.Producer.SignatureId += "\n");
        yield return Case("token with a trailing newline", w => w.Source.MediaSourceToken += "\n");
        yield return Case("unknown tone mapper", w => w.Spec.ToneMapper = "hable");
        yield return Case("spec encoder unlike the producer", w => w.Spec.Encoder = PlaybackEncoders.VideoToolboxH264);
        yield return Case("burn-in bytes without a burn-in rung", w => w.BurnIn = new NodeChunkBurnIn { SupBase64 = Convert.ToBase64String(new byte[20]) });
        yield return Case("burn-in id with a slash", w => w.Spec.BurnIn = new NodeChunkBurnInTrack { Id = "e/2" });
        yield return Case("sidecar name with a path", w => w.Spec.BurnIn = new NodeChunkBurnInTrack { Id = "s1", SidecarFile = "../x.sup" });
    }

    [Theory]
    [MemberData(nameof(BadWorks))]
    public void Malformed_or_out_of_range_work_is_a_bad_request(string name, Action<NodeChunkWork> edit)
    {
        var work = Json(Work());
        edit(work);
        var refusal = Refused(work);
        refusal.Status.Should().Be(400, name);
        refusal.Error.Should().Be(NodeChunkErrors.BadRequest, name);
        refusal.Detail.Should().NotContain("/library", "a refusal never echoes a path");
    }

    [Fact]
    public void A_chunk_of_more_than_64_segments_is_refused_even_inside_a_long_plan()
    {
        var index = new KeyframeIndex { FileId = 7, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan,
                                        Keyframes = Enumerable.Range(0, 200).Select(i => i * 2.0).ToArray() };
        var plan = SegmentPlanner.Plan(index, 400, SegmentPlanMode.Copy, 25);
        plan.Count.Should().BeGreaterThan(70, "precondition: k + m fits in the plan");
        NodeChunkWire.Decode(Json(Work(Spec() with { Deinterlace = false }, plan, 1, 64)), out _).Should().NotBeNull("64 segments is the most a chunk may have");
        var refusal = Refused(Json(Work(Spec() with { Deinterlace = false }, plan, 1, 65)));
        refusal.Status.Should().Be(400);
    }

    [Fact]
    public void An_empty_body_and_an_unknown_encoder_are_refused()
    {
        Refused(null!).Status.Should().Be(400);
        // The GPU vendors' encoders have playback argv (a node offers one only once its self-test passed); an encoder with no
        // playback argv at all is refused.
        var unknown = Json(Work());
        unknown.Producer.Encoder = "h264_v4l2m2m";
        unknown.Producer.DeviceId = "cpu";
        Refused(unknown).Should().Match<NodeChunkRefusal>(r => r.Status == 409 && r.Error == NodeChunkErrors.Unsupported, "no playback argv for it");
        var vaapi = Json(Work());
        vaapi.Producer.Encoder = "h264_vaapi";
        vaapi.Producer.DeviceId = "intel";
        vaapi.Spec.Encoder = "h264_vaapi";                                 // the rung as a VAAPI producer executes it
        vaapi.SpecCanonical = (Spec() with { Encoder = "h264_vaapi" }).Canonical;
        NodeChunkWire.Decode(vaapi, out var accepted)!.Spec.Encoder.Should().Be("h264_vaapi");
        accepted.Should().BeNull();
    }

    [Fact]
    public void A_burn_in_sup_must_be_pgs_and_at_most_2_mb()
    {
        var spec = Spec() with { BurnIn = new BurnInSubtitle { Id = "e2", StreamIndex = 2 }, Deinterlace = false };
        var good = "PG"u8.ToArray().Concat(new byte[40]).ToArray();
        NodeChunkWire.Decode(Json(Work(spec, sup: good)), out _).Should().NotBeNull();

        var vobsub = Json(Work(spec, sup: good));
        vobsub.BurnIn!.SupBase64 = Convert.ToBase64String(new byte[42]);
        Refused(vobsub).Should().Match<NodeChunkRefusal>(r => r.Status == 422 && r.Error == NodeChunkErrors.Unavailable, "never a PGS stream: terminal");

        var large = Json(Work(spec, sup: good));
        large.BurnIn!.SupBase64 = Convert.ToBase64String("PG"u8.ToArray().Concat(new byte[NodeChunkLimits.MaxSupBytes]).ToArray());
        Refused(large).Should().Match<NodeChunkRefusal>(r => r.Status == 413 && r.Error == NodeChunkErrors.TooLarge);

        var noBytes = Json(Work(spec, sup: good));
        noBytes.BurnIn = null;
        Refused(noBytes).Status.Should().Be(400);

        var garbage = Json(Work(spec, sup: good));
        garbage.BurnIn!.SupBase64 = "not base64!";
        Refused(garbage).Status.Should().Be(400);

        var offset = Json(Work(spec, sup: good));
        offset.BurnIn!.OffsetSeconds = -1;
        Refused(offset).Status.Should().Be(400);

        // A PGS chunk's work carries no format (as an older build sends and reads it).
        JsonSerializer.Serialize(Work(spec, sup: good), NodeChunkWire.Json).Should().NotContain("\"format\"");
    }

    [Fact]
    public void A_vobsub_or_dvb_chunk_file_must_be_matroska_and_its_format_travels_with_the_spec()
    {
        // The chunk's trimmed copy of a VobSub or DVB track is a Matroska file (EBML magic).
        var matroska = new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }.Concat(new byte[60]).ToArray();
        var pgs = "PG"u8.ToArray().Concat(new byte[40]).ToArray();
        foreach (var format in new[] { BurnInFormat.VobSub, BurnInFormat.Dvb })
        {
            var spec = Spec() with { BurnIn = new BurnInSubtitle { Id = "e2", StreamIndex = 2, Format = format }, Deinterlace = false };
            var wire = Json(Work(spec, sup: matroska));
            wire.Spec.BurnIn!.Format.Should().Be(BurnInSubtitle.FormatName(format));
            var decoded = NodeChunkWire.Decode(wire, out _)!;
            decoded.Should().NotBeNull();
            decoded.Spec.BurnIn!.Format.Should().Be(format);
            decoded.Spec.Canonical.Should().Be(spec.Canonical, "the node runs the master's rung");
            decoded.Sup.Should().Equal(matroska);

            Refused(Json(Work(spec, sup: pgs))).Should().Match<NodeChunkRefusal>(r => r.Status == 422 && r.Error == NodeChunkErrors.Unavailable,
                                                                                   "a PGS file for a Matroska rung: terminal");
            var unknown = Json(Work(spec, sup: matroska));
            unknown.Spec.BurnIn!.Format = "xsub";
            Refused(unknown).Status.Should().Be(400);
        }
        var pgsSpec = Spec() with { BurnIn = new BurnInSubtitle { Id = "e2", StreamIndex = 2 }, Deinterlace = false };
        Refused(Json(Work(pgsSpec, sup: matroska))).Status.Should().Be(422, "a Matroska file for a PGS rung: terminal");
    }

    /******************************************************************
     *  Ids, outcomes, segment headers
     ******************************************************************/

    [Theory]
    [InlineData("mc_AAAAAAAAAAAAAAAAAAAAAA", true)]
    [InlineData("mc_0123456789abcdefABCDEF", true)]
    [InlineData("mc_AAAAAAAAAAAAAAAAAAAAA", false)]
    [InlineData("mc_AAAAAAAAAAAAAAAAAAAAAAA", false)]
    [InlineData("MC_AAAAAAAAAAAAAAAAAAAAAA", false)]
    [InlineData("mc_AAAAAAAAAAAAAAAAAAAA..", false)]
    [InlineData("mc_AAAAAAAAAAAAAAAAAAAA%2", false)]
    [InlineData("mc_AAAAAAAAAAAAAAAAAAAAAA\n", false)]
    [InlineData(null, false)]
    public void Chunk_ids_have_exactly_the_mc_base62_shape(string? id, bool valid) => NodeChunkWire.IsChunkId(id).Should().Be(valid);

    [Theory]
    [InlineData(Token, true)]
    [InlineData("AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-AbCd", false)]
    [InlineData("AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-AbCdEF", false)]
    [InlineData("AbCdEfGhIjKlMnOpQrStUvWxYz0123456789+/AbCdE", false)]
    [InlineData("AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-AbC=E", false)]
    public void Tokens_are_43_base64url_characters(string token, bool valid) => NodeChunkWire.IsTokenShape(token).Should().Be(valid);

    [Fact]
    public void Outcomes_cross_the_wire_with_their_issues_and_redacted_stderr()
    {
        var outcome = new ChunkOutcome(ChunkOutcomeKind.Failed, "StartMismatch: late", [new SplitterIssue(SplitterIssueKind.StartMismatch, "run starts late " + Token, 4, 12.5, 12.0)],
                                       1, "http://master/api/cluster/media-source/" + Token + ": error", 420);
        var dto = NodeChunkWire.ToDto(outcome, text => Snacks.MediaServer.Realtime.Node.MediaSourceTokenText.Redact(text, Token));
        dto.StandardError.Should().NotContain(Token).And.Contain("tok_…AbCdE"[..5]);
        dto.Issues.Single().Message.Should().NotContain(Token);
        var back = NodeChunkWire.FromDto(JsonSerializer.Deserialize<NodeChunkOutcomeDto>(JsonSerializer.Serialize(dto, NodeChunkWire.Json), NodeChunkWire.Json)!);
        back.Kind.Should().Be(ChunkOutcomeKind.Failed);
        back.Issues.Single().Should().Match<SplitterIssue>(i => i.Kind == SplitterIssueKind.StartMismatch && i.Segment == 4 && i.LateStart);
        (back.ExitCode, back.ElapsedMilliseconds).Should().Be((1, 420));
        foreach (var kind in Enum.GetValues<ChunkOutcomeKind>())
            NodeChunkWire.FromDto(NodeChunkWire.ToDto(new ChunkOutcome(kind, null, [], 0, "", 1))).Kind.Should().Be(kind);
        NodeChunkWire.FromDto(new NodeChunkOutcomeDto { Kind = "exploded", Issues = [new NodeChunkIssueDto { Kind = "Bogus" }] })
                     .Should().Match<ChunkOutcome>(o => o.Kind == ChunkOutcomeKind.Failed && o.Issues[0].Kind == SplitterIssueKind.ProducerFailed);
    }

    [Fact]
    public void Segment_info_headers_round_trip_and_malformed_ones_are_rejected()
    {
        var info = new SplitSegmentInfo(17, 123_456, 96, 68.0417, 4.0042, 68.0, true, 812, 6_123_456);
        NodeChunkWire.ParseSegmentInfo(NodeChunkWire.SegmentInfoHeader(info)).Should().Be(info);
        NodeChunkWire.ParseSegmentInfo(null).Should().BeNull();
        NodeChunkWire.ParseSegmentInfo("1;2;3").Should().BeNull();
        NodeChunkWire.ParseSegmentInfo("17;123456;96;NaN;4;68;1;812;6").Should().BeNull();
        NodeChunkWire.ParseSegmentInfo("-1;123456;96;68;4;68;1;812;6").Should().BeNull();
        NodeChunkWire.ParseSegmentInfo("17;123456;96;68;4;68;yes;812;6").Should().BeNull();
    }

    /******************************************************************
     *  The HTTP input variant of the chunk argv
     ******************************************************************/

    [Fact]
    public void An_http_source_changes_only_the_video_input_and_its_protocol_options()
    {
        var plan = Plan();
        var file = FfmpegPlaybackArgs.TranscodeChunk(Input, plan, 1, 2, Spec(), 16).Arguments.Arguments.ToList();
        var url = new Uri("http://192.0.2.10:6767/api/cluster/media-source/" + Token);
        var http = FfmpegPlaybackArgs.TranscodeChunk(Input, plan, 1, 2, Spec(), 16, null, new PlaybackHttpInput(url)).Arguments.Arguments.ToList();
        var i = file.IndexOf("-i");
        http.Take(i).Should().Equal(file.Take(i), "every seek, read limit and timestamp option is the same");
        // Redirects are never followed and no proxy is used, whatever ffmpeg's defaults.
        http.Skip(i).Should().StartWith(["-protocol_whitelist", "http,tcp", "-max_redirects", "0", "-http_proxy", "", "-seekable", "1", "-multiple_requests", "1",
                                         "-reconnect", "1", "-reconnect_on_network_error", "1", "-reconnect_delay_max", "2", "-rw_timeout", "15000000", "-icy", "0",
                                         "-request_size", "262144", "-initial_request_size", "65536", "-i", url.AbsoluteUri]);
        http.Skip(i + 26).Should().Equal(file.Skip(i + 2), "filters, encoder, forced keyframes and mux are the same");
        http.Should().NotContain(a => a.Contains("X-Snacks", StringComparison.OrdinalIgnoreCase) || a.StartsWith("-headers", StringComparison.Ordinal), "no secret on argv");
        http.Should().NotContain("-tls_verify", "plain http has no certificate");
        var https = FfmpegPlaybackArgs.TranscodeChunk(Input, plan, 1, 2, Spec(), 16, null, new PlaybackHttpInput(new Uri("https://master.example/api/cluster/media-source/" + Token)))
                                      .Arguments.Arguments.ToList();
        https.Skip(i).Should().StartWith(["-tls_verify", "1", "-protocol_whitelist", "https,tls,tcp", "-max_redirects", "0", "-http_proxy", ""],
                                         "on https the master's certificate is verified (ffmpeg's default is not to)");
        https.IndexOf("-tls_verify").Should().BeLessThan(https.IndexOf("-i"), "an input option");
    }

    [Fact]
    public void An_https_source_is_verified_against_the_platforms_ca_bundle()
    {
        var https = new PlaybackHttpInput(new Uri("https://master.example/api/cluster/media-source/" + Token), caFile: "/etc/ssl/cert.pem");
        https.Options.Take(6).Should().Equal([("-tls_verify", "1"), ("-ca_file", "/etc/ssl/cert.pem"), ("-protocol_whitelist", "https,tls,tcp"),
                                              ("-max_redirects", "0"), ("-http_proxy", ""), ("-seekable", "1")]);
        new PlaybackHttpInput(new Uri("http://192.0.2.10/api/cluster/media-source/" + Token), caFile: "/etc/ssl/cert.pem").Options
            .Should().NotContain(o => o.Name == "-ca_file" || o.Name == "-tls_verify", "plain http has no certificate");
        var relative = () => new PlaybackHttpInput(new Uri("https://master.example/x"), caFile: "cert.pem");
        relative.Should().Throw<ArgumentException>();

        // SSL_CERT_FILE when it names a file, else the first platform bundle that exists, else none.
        PlaybackHttpInput.SystemCaBundle(_ => "/srv/ca.pem", f => f == "/srv/ca.pem" || f == "/etc/ssl/cert.pem").Should().Be("/srv/ca.pem");
        PlaybackHttpInput.SystemCaBundle(_ => "/srv/missing.pem", f => f == "/etc/pki/tls/certs/ca-bundle.crt").Should().Be("/etc/pki/tls/certs/ca-bundle.crt");
        PlaybackHttpInput.SystemCaBundle(_ => null, f => f is "/etc/ssl/cert.pem" or "/etc/ssl/certs/ca-certificates.crt").Should().Be("/etc/ssl/cert.pem");
        PlaybackHttpInput.SystemCaBundle(_ => "relative.pem", _ => false).Should().BeNull("Windows without SSL_CERT_FILE: no bundle");
    }

    [Fact]
    public void Range_request_sizes_are_bounded_below_and_tunable()
    {
        var url = new Uri("http://192.0.2.10/api/cluster/media-source/" + Token);
        new PlaybackHttpInput(url, 1 << 20, 1 << 16).Options.Should().Contain([("-request_size", "1048576"), ("-initial_request_size", "65536")]);
        var tiny = () => new PlaybackHttpInput(url, 1024);
        tiny.Should().Throw<ArgumentOutOfRangeException>();
        var tinyInitial = () => new PlaybackHttpInput(url, initialRequestSize: 100);
        tinyInitial.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void An_ffmpeg_without_the_bounded_range_options_reads_with_open_ended_ranges_and_every_other_rule_kept()
    {
        // Linux CI parity: the Docker image's jellyfin-ffmpeg 7.1 has no -request_size / -initial_request_size and
        // refuses the whole command line over them, so they are passed only to a build that lists them.
        var url = new Uri("http://192.0.2.10/api/cluster/media-source/" + Token);
        var open = new PlaybackHttpInput(url, boundedRequests: false);
        open.BoundedRequests.Should().BeFalse();
        open.Options.Should().NotContain(o => o.Name == "-request_size" || o.Name == "-initial_request_size");
        open.Options.Should().Equal(new PlaybackHttpInput(url).Options.Where(o => o.Name is not ("-request_size" or "-initial_request_size")),
                                    "the protocol whitelist, no redirects, no proxy, reconnects and the read timeout stay");
        new PlaybackHttpInput(new Uri("https://master.example/api/cluster/media-source/" + Token), caFile: "/etc/ssl/cert.pem", boundedRequests: false)
            .Options.Take(2).Should().Equal([("-tls_verify", "1"), ("-ca_file", "/etc/ssl/cert.pem")]);
    }

    [Theory]
    [InlineData("http AVOptions:\n  -seekable          <boolean>    .D......... control seekability\n  -request_size      <int64>      .D......... size\n  -initial_request_size <int64>      .D......... size\n  -max_redirects     <int>        .D......... redirects\n", true)]
    [InlineData("http AVOptions:\n  -seekable          <boolean>    .D......... control seekability\n  -max_redirects     <int>        .D......... redirects\n", false)]
    [InlineData("http AVOptions:\n  -request_size      <int64>      .D......... size\n", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void The_bounded_range_options_are_recognised_from_the_builds_http_help(string? help, bool expected)
        => PlaybackHttpInput.ListsBoundedRequests(help).Should().Be(expected);

    [Fact]
    public async Task A_builds_http_help_is_read_once_per_executable_and_a_build_that_cannot_answer_counts_as_without_them()
    {
        if (OperatingSystem.IsWindows()) return;                                      // stand-in tools are POSIX sh
        var folder = Directory.CreateTempSubdirectory("snacks-http-help-").FullName;
        try
        {
            string Tool(string name, string help)
            {
                var path = Path.Combine(folder, name);
                File.WriteAllText(path, "#!/bin/sh\necho run >> \"$0.runs\"\nprintf '%s' '" + help + "'\n");
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                return path;
            }
            var eight = Tool("ffmpeg-8", "http AVOptions:\n  -request_size      <int64>      .D...\n  -initial_request_size <int64>      .D...\n");
            var seven = Tool("ffmpeg-7", "http AVOptions:\n  -seekable          <boolean>    .D...\n");
            (await PlaybackHttpInput.SupportsBoundedRequestsAsync(eight)).Should().BeTrue();
            (await PlaybackHttpInput.SupportsBoundedRequestsAsync(seven)).Should().BeFalse();
            (await PlaybackHttpInput.SupportsBoundedRequestsAsync(eight)).Should().BeTrue();
            File.ReadAllLines(eight + ".runs").Should().ContainSingle("the answer is kept per executable and version");
            (await PlaybackHttpInput.SupportsBoundedRequestsAsync(seven)).Should().BeFalse();
            File.ReadAllLines(seven + ".runs").Should().ContainSingle("a \"without\" read to its end is kept too");
            (await PlaybackHttpInput.SupportsBoundedRequestsAsync(Path.Combine(folder, "missing-ffmpeg"))).Should().BeFalse("an ffmpeg that cannot run");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_question_that_got_no_answer_is_not_kept_and_the_next_chunk_asks_again()
    {
        // A probe that timed out (a Windows node's first run while an antivirus scans the new ffmpeg.exe) must not be kept as
        // "no bounded ranges" for the process lifetime — open-ended reads, 1.3–3× the master's egress, until a restart.
        if (OperatingSystem.IsWindows()) return;                                      // stand-in tools are POSIX sh
        var folder = Directory.CreateTempSubdirectory("snacks-http-help-").FullName;
        try
        {
            // First run: says nothing and outlives the question's bound (it is killed); every later run answers at once.
            var slow = Path.Combine(folder, "ffmpeg-slow-start");
            const string Help = "http AVOptions:\n  -request_size      <int64>      .D...\n  -initial_request_size <int64>      .D...\n";
            File.WriteAllText(slow, "#!/bin/sh\necho run >> \"$0.runs\"\nif [ \"$(wc -l < \"$0.runs\")\" -eq 1 ]; then exec sleep 60; fi\nprintf '%s' '" + Help + "'\n");
            File.SetUnixFileMode(slow, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            (await PlaybackHttpInput.SupportsBoundedRequestsAsync(slow, TimeSpan.FromSeconds(1), CancellationToken.None)).Should().BeFalse("no answer yet: this chunk reads open-ended ranges");
            (await PlaybackHttpInput.SupportsBoundedRequestsAsync(slow, TimeSpan.FromSeconds(30), CancellationToken.None)).Should().BeTrue("the next chunk asks again and gets the answer");
            (await PlaybackHttpInput.SupportsBoundedRequestsAsync(slow)).Should().BeTrue();
            File.ReadAllLines(slow + ".runs").Should().HaveCount(2, "the answer read to its end is kept");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://192.0.2.10/source")]
    [InlineData("http://user:pass@192.0.2.10/api/cluster/media-source/x")]
    [InlineData("http://192.0.2.10/api/cluster/media-source/x?secret=1")]
    [InlineData("http://192.0.2.10/api/cluster/media-source/x#frag")]
    public void An_http_input_is_an_http_url_without_credentials_query_or_fragment(string url)
    {
        var act = () => new PlaybackHttpInput(new Uri(url));
        act.Should().Throw<ArgumentException>();
    }
}
