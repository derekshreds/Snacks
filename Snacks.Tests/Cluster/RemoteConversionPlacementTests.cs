using System.IO;
using FluentAssertions;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.Cluster;

/// <summary>
///     Workers stage tagged output. The master validates the result, places it in
///     the library and accounts for the bytes saved by successful encodes.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class RemoteConversionPlacementTests
{
    // =====================================================================
    //  Encode history: a cluster output the output check refuses is no
    //  successful encode — no history row, no bytes saved on the dashboard.
    // =====================================================================

    [Snacks.Tests.Pipeline.FfmpegFact]
    public async Task A_cluster_output_refused_by_the_output_check_records_no_encode_and_no_bytes_saved()
    {
        var root = Directory.CreateTempSubdirectory("snacks-remote-history-").FullName;
        var priorWorkDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR");
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", Path.Combine(root, "work"));
        try
        {
            using var db    = new Snacks.Tests.Fixtures.InMemoryDb();
            using var shell = new ClusterServiceShell(new Snacks.Models.ClusterConfig { Enabled = true, Role = "master", NodeId = "master-1" });
            var repo = db.CreateRepository();
            shell.Set("_mediaFileRepo", repo);
            shell.Set("_stateTransitions", new StateTransitionService(repo));
            shell.Set("_encodeHistoryRepo", new Snacks.Data.EncodeHistoryRepository(db.Factory));
            var history = new Snacks.Data.EncodeHistoryRepository(db.Factory);
            var finalize = typeof(ClusterService).GetMethod("FinalizeCompletionAsync",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

            async Task<Snacks.Models.WorkItem> FinalizeAsync(string name, params string[] outputArgs)
            {
                var library = Directory.CreateDirectory(Path.Combine(root, "library")).FullName;
                var staging = Directory.CreateDirectory(Path.Combine(root, "staging")).FullName;
                var source  = Path.Combine(library, name + ".mkv");
                Snacks.Tests.Pipeline.FfmpegTestSupport.Run("-y", "-hide_banner", "-loglevel", "error",
                    "-f", "lavfi", "-i", "testsrc2=s=320x180:r=24000/1001:d=20", "-f", "lavfi", "-i", "sine=f=440:d=20",
                    "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", source);
                var output = Path.Combine(staging, name + " [snacks].mkv");
                Snacks.Tests.Pipeline.FfmpegTestSupport.Run(["-y", "-hide_banner", "-loglevel", "error", "-i", source, .. outputArgs, output]);

                var probe = await new FfprobeService().ProbeAsync(source);
                var item = new Snacks.Models.WorkItem
                {
                    Id       = "job-" + name.Replace(' ', '-'),
                    FileName = name + ".mkv",
                    Path     = source,
                    Size     = new FileInfo(source).Length,
                    Length   = new FfprobeService().DurationStringToSeconds(probe.Format?.Duration),
                    Kind     = Snacks.Models.MediaKind.Video,
                    Probe    = probe,
                    Status   = Snacks.Models.WorkItemStatus.Processing,
                };
                await (Task)finalize.Invoke(shell.Service,
                    [item.Id, item, output, new Snacks.Models.EncoderOptions { DeleteOriginalFile = true }, "http://127.0.0.1:9", false])!;
                return item;
            }

            // Refused: a 12 s output of a 20 s source.
            var refused = await FinalizeAsync("Cut Film", "-t", "12", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "40", "-c:a", "copy");
            refused.Status.Should().Be(Snacks.Models.WorkItemStatus.Failed);
            refused.ErrorMessage.Should().Contain("Output rejected");
            File.Exists(refused.Path).Should().BeTrue("the original is kept");
            (await history.GetRecentAsync(10)).Should().BeEmpty("a refused output is no successful encode");
            (await history.GetSummaryAsync()).TotalBytesSaved.Should().Be(0);

            // Accepted: a full-length, smaller output is recorded with its real size, after placement moved it.
            var kept = await FinalizeAsync("Kept Film", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "40", "-c:a", "copy");
            kept.Status.Should().Be(Snacks.Models.WorkItemStatus.Completed);
            var row = (await history.GetRecentAsync(10)).Should().ContainSingle().Subject;
            row.Outcome.Should().Be("Completed");
            row.EncodedSizeBytes.Should().Be(kept.OutputSize!.Value).And.BeGreaterThan(0);
            row.BytesSaved.Should().Be(kept.Size - kept.OutputSize.Value);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", priorWorkDir);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("Film [snacks].mkv", "Film.mkv")]
    [InlineData("01 - Track [snacks].m4a", "01 - Track.m4a")]
    public void In_place_placement_removes_the_tag_only_from_the_filename(string stagedName, string finalName)
    {
        var folder = Path.Combine(Path.GetTempPath(), "Library [snacks]");
        TranscodingService.GetCleanOutputName(Path.Combine(folder, stagedName)).Should().Be(Path.Combine(folder, finalName));
    }

    [Fact]
    public void Remote_video_encoding_leaves_the_tagged_file_for_publication()
    {
        var source = File.ReadAllText(LocateSourceFile("Snacks/Services/TranscodingService.cs"));
        var start = source.IndexOf("public async Task ConvertVideoForRemoteAsync(", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0);
        var end = source.IndexOf("\n    }", start, StringComparison.Ordinal);
        source[start..end].Should().Contain("ConvertVideoAsync(workItem, options, skipPlacement: true",
            "the worker publishes the file by its exact staged name before the master places it");
    }

    /// <summary>
    ///     Walks up from the test binary to find the repo-relative source file. Test runs
    ///     happen from <c>Snacks.Tests/bin/.../</c>, so we step out until we find the .sln.
    /// </summary>
    private static string LocateSourceFile(string repoRelativePath)
    {
        var dir = AppContext.BaseDirectory;
        for (int i = 0; i < 10 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir, "Snacks.sln")))
                return Path.Combine(dir, repoRelativePath);
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new FileNotFoundException("Could not locate Snacks.sln from test base dir");
    }
}
