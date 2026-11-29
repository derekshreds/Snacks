using System.Diagnostics;
using Snacks.Services.Ocr;

namespace Snacks.Services;

/// <summary>
///     Pre-pass subtitle extraction. For each subtitle stream in the source that
///     passes the language keep-list, writes a sidecar file alongside the planned
///     main output (<c>{basename}.{lang}[.{n}].{srt|ass}</c>). Text streams are
///     transcoded by FFmpeg directly; bitmap streams are handed off to
///     <see cref="NativeOcrService"/> for OCR.
/// </summary>
/// <remarks>
///     The caller is expected to strip all subtitle streams from the main encode
///     (<c>-sn</c>) when extraction is active — the sidecar files replace the
///     muxed subtitle tracks.
/// </remarks>
public sealed class SubtitleExtractionService
{
    private readonly FfprobeService    _ffprobeService;
    private readonly NativeOcrService  _ocr;
    private readonly string            _ffmpegPath;

    public SubtitleExtractionService(FfprobeService ffprobeService, NativeOcrService ocr)
    {
        ArgumentNullException.ThrowIfNull(ffprobeService);
        ArgumentNullException.ThrowIfNull(ocr);
        _ffprobeService = ffprobeService;
        _ocr            = ocr;
        _ffmpegPath     = Environment.GetEnvironmentVariable("FFMPEG_PATH") ?? "ffmpeg";
    }

    /// <summary>
    ///     Extracts all kept subtitle streams as sidecar files next to <paramref name="sidecarBase"/>.
    ///     Returns the list of sidecar paths actually written (may be empty).
    /// </summary>
    /// <param name="workItem">         The job this extraction belongs to — used for logging via <paramref name="log"/>. </param>
    /// <param name="inputPath">        Source file. </param>
    /// <param name="sidecarBase">      Full path sans extension (e.g. <c>"/out/Movie [snacks]"</c>); language + <c>.srt</c>/<c>.ass</c> appended. </param>
    /// <param name="languagesToKeep">  Two-letter language keep-list; null/empty keeps all. </param>
    /// <param name="format">           <c>"srt"</c> or <c>"ass"</c>. OCR output is always <c>"srt"</c> regardless. </param>
    /// <param name="convertBitmaps">   When <c>true</c>, bitmap streams are OCR'd via Subtitle Edit. </param>
    /// <param name="excludeSdh">       When <c>true</c>, drops tracks tagged hearing-impaired. </param>
    /// <param name="log">              Async logger callback (usually wired to <c>LogAsync</c>). </param>
    /// <param name="ct">               Cancellation token. </param>
    /// <param name="twoLetterTags">    When <c>true</c>, names files <c>.en.srt</c>; otherwise <c>.eng.srt</c>. </param>
    /// <param name="bestPerLanguage">  When <c>true</c>, writes only the best track of each language. </param>
    /// <param name="skipLanguages">    2-letter languages that already have a sidecar; not extracted again. </param>
    public async Task<IReadOnlyList<string>> ExtractAsync(
        Models.WorkItem         workItem,
        string                  inputPath,
        string                  sidecarBase,
        IReadOnlyList<string>?  languagesToKeep,
        string                  format,
        bool                    convertBitmaps,
        bool                    excludeSdh,
        Func<string, Task>      log,
        CancellationToken       ct,
        bool                    twoLetterTags   = false,
        bool                    bestPerLanguage = false,
        IReadOnlySet<string>?   skipLanguages   = null)
    {
        if (workItem.Probe == null) return Array.Empty<string>();

        var specs = _ffprobeService.SelectSidecarStreams(workItem.Probe, languagesToKeep, convertBitmaps, excludeSdh, bestPerLanguage);
        if (skipLanguages is { Count: > 0 })
        {
            var present = specs.Where(s => skipLanguages.Contains(s.Lang)).Select(s => s.Lang).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (present.Count > 0)
                await log($"Sidecar extraction: {string.Join(", ", present)} already {(present.Count == 1 ? "has a sidecar" : "have sidecars")} — not extracting again.");
            specs = specs.Where(s => !skipLanguages.Contains(s.Lang)).ToList();
        }
        if (specs.Count == 0)
        {
            await log("Sidecar extraction: no matching subtitle streams — skipping.");
            return Array.Empty<string>();
        }

        string fmt = string.Equals(format, "ass", StringComparison.OrdinalIgnoreCase) ? "ass" : "srt";
        var written = new List<string>();

        // Disambiguate same-language tracks by suffixing .2, .3, … on collision.
        var langCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // Acquired lazily on the first bitmap stream and released after the loop,
        // so two parallel encodes don't drive the shared Tesseract engines at the
        // same time. Text streams skip the lock since ffmpeg handles them directly.
        IDisposable? ocrSlot = null;
        try
        {
            foreach (var spec in specs)
            {
                langCounts.TryGetValue(spec.Lang, out int seen);
                langCounts[spec.Lang] = seen + 1;
                string suffix  = seen == 0 ? "" : $".{seen + 1}";

                // OCR output is always .srt — the native OCR path can't produce styled ASS.
                string outFmt   = spec.IsBitmap ? "srt" : fmt;
                // Plex & Jellyfin prefer ISO 639-2/B 3-letter codes in sidecar filenames
                // (Movie.eng.srt), the default; some players want 2-letter ones (Movie.en.srt).
                // Fall back to whatever tag the source carried when the language isn't in
                // LanguageMatcher's table.
                string langCode = twoLetterTags ? spec.Lang : LanguageMatcher.ToThreeLetterB(spec.Lang) ?? spec.Lang;
                string outPath  = $"{sidecarBase}.{langCode}{suffix}.{outFmt}";

                try
                {
                    if (spec.IsBitmap)
                    {
                        ocrSlot ??= await _ocr.AcquireOcrSlotAsync(
                            Path.GetFileName(inputPath), log, ct);
                        var produced = await _ocr.ConvertBitmapToSrtAsync(
                            inputPath, spec.StreamIndex, spec.Lang, spec.CodecName, outPath, log, ct);
                        if (!string.IsNullOrEmpty(produced))
                            written.Add(produced);
                    }
                    else
                    {
                        await ExtractTextStreamAsync(inputPath, spec.StreamIndex, outFmt, outPath, log, ct);
                        if (File.Exists(outPath)) written.Add(outPath);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Partial sidecar sets are worse than none — delete the completed ones so a
                    // retry starts from a clean state instead of the user thinking they have the
                    // full set from a prior run.
                    foreach (var p in written)
                        try { if (File.Exists(p)) File.Delete(p); } catch { }
                    throw;
                }
                catch (Exception ex)
                {
                    await log($"Sidecar extraction failed for stream {spec.StreamIndex} ({spec.Lang}): {ex.Message}");
                }
            }
        }
        finally
        {
            ocrSlot?.Dispose();
        }

        await log($"Sidecar extraction: wrote {written.Count} file(s).");
        return written;
    }

    /// <summary>
    ///     Runs OCR on bitmap subtitle streams and returns the produced <c>.srt</c> files
    ///     so the caller can mux them back into the main encode as text subtitle tracks
    ///     — used when <c>ConvertImageSubtitlesToSrt</c> is on without sidecar extraction.
    /// </summary>
    /// <remarks>
    ///     Text subtitle streams are intentionally ignored here: they stay muxed via
    ///     <c>MapSub</c>'s existing stream-copy path. Only bitmap streams need conversion.
    /// </remarks>
    public async Task<IReadOnlyList<OcrMuxResult>> OcrBitmapsForMuxAsync(
        Models.WorkItem        workItem,
        string                 inputPath,
        string                 tmpDir,
        IReadOnlyList<string>? languagesToKeep,
        bool                   excludeSdh,
        Func<string, Task>     log,
        CancellationToken      ct)
    {
        if (workItem.Probe == null) return Array.Empty<OcrMuxResult>();

        var bitmapSpecs = _ffprobeService
            .SelectSidecarStreams(workItem.Probe, languagesToKeep, includeBitmaps: true, excludeSdh: excludeSdh)
            .Where(s => s.IsBitmap)
            .ToList();

        if (bitmapSpecs.Count == 0)
        {
            await log("OCR-for-mux: no image-based subtitle streams found — nothing to embed.");
            return Array.Empty<OcrMuxResult>();
        }

        Directory.CreateDirectory(tmpDir);
        var results    = new List<OcrMuxResult>();
        var langCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // Held for the entire bitmap pass so a parallel encode's OCR work waits
        // until this movie's tracks are all done.
        using var ocrSlot = await _ocr.AcquireOcrSlotAsync(
            Path.GetFileName(inputPath), log, ct);

        foreach (var spec in bitmapSpecs)
        {
            langCounts.TryGetValue(spec.Lang, out int seen);
            langCounts[spec.Lang] = seen + 1;
            string suffix  = seen == 0 ? "" : $".{seen + 1}";
            string outPath = Path.Combine(tmpDir, $"ocr.{spec.Lang}{suffix}.srt");

            try
            {
                var produced = await _ocr.ConvertBitmapToSrtAsync(
                    inputPath, spec.StreamIndex, spec.Lang, spec.CodecName, outPath, log, ct);
                if (!string.IsNullOrEmpty(produced))
                    results.Add(new OcrMuxResult(produced, spec.Lang, spec.Title));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                await log($"OCR-for-mux failed for stream {spec.StreamIndex} ({spec.Lang}): {ex.Message}");
            }
        }

        await log($"OCR-for-mux: produced {results.Count} track(s) ready to embed.");
        return results;
    }

    /// <summary> One OCR'd SRT file ready to be added to the main encode as a text subtitle track. </summary>
    /// <param name="SrtPath"> Path to the produced SRT file. </param>
    /// <param name="Lang">    2-letter ISO language code. </param>
    /// <param name="Title">   Source track title if the original had one (e.g. "English [SDH]"),
    ///                        <c>null</c> for untitled tracks. The muxer uses this to label the
    ///                        OCR'd output so "English" and "English [SDH]" tracks stay
    ///                        distinguishable instead of both showing as "OCR (eng)". </param>
    public readonly record struct OcrMuxResult(string SrtPath, string Lang, string? Title);

    private async Task ExtractTextStreamAsync(
        string            inputPath,
        int               streamIndex,
        string            fmt,            // "srt" or "ass"
        string            outPath,
        Func<string,Task> log,
        CancellationToken ct)
    {
        // mov_text cannot be transcoded to ASS; SRT is the safe default for any source codec.
        string codec = fmt == "ass" ? "ass" : "srt";

        await log($"Extracting subtitle stream {streamIndex} → {Path.GetFileName(outPath)}");

        // ArgumentList so quotes in filenames can't split/inject arguments.
        var psi = new ProcessStartInfo(_ffmpegPath)
        {
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true,
        };
        foreach (var flag in new[] { "-y", "-i", inputPath, "-map", $"0:{streamIndex}", "-c:s", codec, outPath })
            psi.ArgumentList.Add(flag);
        using var proc = new Process { StartInfo = psi };
        proc.Start();
        // Drain streams to avoid deadlock on large stderr output.
        var stdErrTask = proc.StandardError.ReadToEndAsync(ct);
        _ = proc.StandardOutput.ReadToEndAsync(ct);

        try
        {
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // WaitForExitAsync(ct) only cancels the wait — ffmpeg keeps writing to the sidecar
            // and holds the file handle. Kill it and delete the partial output so we don't
            // leave a half-written .srt next to the user's video.
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
            throw;
        }
        if (proc.ExitCode != 0)
        {
            // Same cleanup as the cancel path: ffmpeg ran with -y straight to the
            // final sidecar location, so a failed extraction otherwise leaves a
            // truncated .srt/.ass next to the video for Plex/Jellyfin to pick up.
            try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
            var err = await stdErrTask;
            var tail = string.Join("\n", err.Split('\n').TakeLast(10));
            throw new Exception($"ffmpeg exit {proc.ExitCode}: {tail}");
        }
    }
}

/// <summary>
///     Sidecar subtitle files already on disk, by language, for
///     <see cref="Models.EncoderOptions.SkipExistingSidecars"/>. A sidecar is a text subtitle named
///     <c>{base}.{lang}[.{anything}].{srt|ass|ssa|vtt}</c> with a 2- or 3-letter language
///     (<c>Movie.en.srt</c>, <c>Movie.eng.2.srt</c>, <c>Movie.eng.sdh.srt</c>); forced-only files
///     (<c>Movie.eng.forced.srt</c>) do not count.
/// </summary>
public static class ExistingSidecars
{
    private static readonly string[] Extensions = [".srt", ".ass", ".ssa", ".vtt"];

    /// <summary>
    ///     2-letter languages (the raw tag when it is not a known language) that already have a sidecar
    ///     for <paramref name="sourcePath"/>: under the source's own name (an in-place replace keeps it) or its
    ///     <c>[snacks]</c> name (a kept output), beside the source or in <paramref name="outputDirectory"/>.
    /// </summary>
    /// <param name="sourcePath"> The source video. </param>
    /// <param name="outputDirectory"> The configured output directory, if any. </param>
    public static IReadOnlySet<string> ForSource(string sourcePath, string? outputDirectory)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var baseName  = Path.GetFileNameWithoutExtension(sourcePath);
            var directories = new[] { Path.GetDirectoryName(sourcePath), outputDirectory }
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var directory in directories)
                foreach (var name in new[] { baseName, baseName + " [snacks]" })
                    found.UnionWith(Languages(directory!, name));
        }
        catch
        {
            // Unreadable folder: nothing counts as present, so extraction runs as before.
        }
        return found;
    }

    /// <summary> Languages with a sidecar named after <paramref name="baseName"/> in <paramref name="directory"/>. </summary>
    /// <param name="directory"> The folder to look in. </param>
    /// <param name="baseName"> The video's file name without its extension. </param>
    public static IReadOnlySet<string> Languages(string directory, string baseName)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(directory)) return found;

        foreach (var file in Directory.EnumerateFiles(directory))
            if (LanguageOf(Path.GetFileName(file), baseName) is { } lang)
                found.Add(lang);
        return found;
    }

    /// <summary>
    ///     The language of sidecar <paramref name="fileName"/> for a video named <paramref name="baseName"/>,
    ///     or <see langword="null"/> when it is not one (another file, no language, forced-only).
    /// </summary>
    /// <param name="fileName"> A file name, e.g. <c>Movie.eng.2.srt</c>. </param>
    /// <param name="baseName"> The video's file name without its extension, e.g. <c>Movie</c>. </param>
    public static string? LanguageOf(string fileName, string baseName)
    {
        if (!fileName.StartsWith(baseName + ".", StringComparison.OrdinalIgnoreCase)) return null;
        if (!Extensions.Contains(Path.GetExtension(fileName), StringComparer.OrdinalIgnoreCase)) return null;

        // ".eng.2.srt" → ["eng", "2"]; the first token is the language. "Movie.srt" has none.
        var stem = Path.GetFileNameWithoutExtension(fileName);
        if (stem.Length <= baseName.Length + 1) return null;
        var tokens = stem[(baseName.Length + 1)..].Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0 || tokens.Any(t => t.Equals("forced", StringComparison.OrdinalIgnoreCase))) return null;

        var tag = tokens[0];
        return LanguageMatcher.ToTwoLetter(tag) ?? (tag.Length is 2 or 3 && tag.All(char.IsLetter) ? tag.ToLowerInvariant() : null);
    }
}
