using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Snacks.Models;

namespace Snacks.Services.Hardware;

/// <summary>
///     What <see cref="HardwareCardScanner"/> reads and runs: the real <c>/dev</c>, <c>/sys</c>, <c>/proc</c> and FFmpeg
///     in production, fake trees and scripted results in tests.
/// </summary>
internal sealed class HardwareScanHost
{
    /// <summary> Whether the host is Windows. </summary>
    public bool IsWindows { get; init; }

    /// <summary> Whether the host is macOS. Neither flag: Linux. </summary>
    public bool IsMacOS { get; init; }

    /// <summary> Root of the device nodes (<c>/dev</c>). </summary>
    public string DevRoot { get; init; } = "/dev";

    /// <summary> Root of sysfs (<c>/sys</c>). </summary>
    public string SysRoot { get; init; } = "/sys";

    /// <summary> Root of procfs (<c>/proc</c>). </summary>
    public string ProcRoot { get; init; } = "/proc";

    /// <summary>
    ///     Encoder names this FFmpeg build has (case-insensitive set). Empty when the inventory couldn't be read — then
    ///     nothing is skipped for a missing encoder.
    /// </summary>
    public IReadOnlySet<string> Encoders { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     Runs one FFmpeg probe with (arguments, log label, environment overrides — a null value removes the variable)
    ///     and returns whether it exited 0.
    /// </summary>
    public required Func<string, string, IReadOnlyDictionary<string, string?>?, Task<bool>> Probe { get; init; }

    /// <summary> Runs FFmpeg with (arguments, environment overrides) and returns its exit code and stderr. </summary>
    public required Func<string, IReadOnlyDictionary<string, string?>?, Task<(int ExitCode, string Stderr)>> Run { get; init; }

    /// <summary> Runs vainfo on (render node path, <c>LIBVA_DRIVER_NAME</c> — empty for libva's choice) and returns its output. </summary>
    public required Func<string, string, Task<string>> Vainfo { get; init; }

    /// <summary> <c>LIBVA_DRIVER_NAME</c> set on the host, or null. Tried first for every VAAPI card. </summary>
    public string? HostLibvaDriver { get; init; }

    /// <summary> Whether to look for Rockchip MPP. </summary>
    public bool IncludeRockchip { get; init; }

    /// <summary> Where the Rockchip pipeline probe writes its short sample. </summary>
    public string TempDirectory { get; init; } = Path.GetTempPath();

    /// <summary> Log sink. </summary>
    public Action<string> Info { get; init; } = _ => { };
}

/// <summary> One <c>/dev/dri/renderD*</c> node as sysfs describes it. </summary>
/// <param name="Path"> The node's path. </param>
/// <param name="Name"> <c>renderD128</c>, …. </param>
/// <param name="Vendor"> <c>intel</c>, <c>amd</c>, <c>nvidia</c>, or null. </param>
/// <param name="PciVendorId"> The raw PCI vendor id (<c>0x8086</c>), or null without sysfs. </param>
/// <param name="Driver"> The kernel driver (<c>i915</c>, <c>xe</c>, <c>amdgpu</c>, …), or null. </param>
/// <param name="PciSlot"> The PCI slot (<c>0000:03:00.0</c>), or null. </param>
/// <param name="PciId"> <c>vendor:device</c> (<c>8086:56A0</c>), or null. </param>
internal sealed record RenderNodeInfo(string Path, string Name, string? Vendor, string? PciVendorId, string? Driver, string? PciSlot, string? PciId);

/// <summary>
///     Finds every hardware encode card by probe encodes: each Intel and AMD render node with its own VAAPI driver (Quick
///     Sync first on Intel), each NVIDIA GPU NVENC lists, each confirmed Intel adapter on Windows, VideoToolbox on macOS,
///     and Rockchip MPP when enabled. Returns cards in detection order, without the CPU device. Probes run one at a time
///     with a per-process environment, so the process-wide <c>LIBVA_DRIVER_NAME</c> is never touched.
/// </summary>
internal sealed partial class HardwareCardScanner
{
    /// <summary> Highest NVIDIA index tried when NVENC's GPU list can't be read. </summary>
    private const int MaxNvidiaIndex = 8;

    /// <summary> DXGI adapter indices tried when looking for several Intel adapters on Windows. </summary>
    private const int MaxWindowsAdapters = 4;

    private const string ProbeSource = "-f lavfi -i color=c=black:s=256x256:d=0.1";

    private readonly HardwareScanHost _host;

    /// <summary> Creates a scanner over <paramref name="host"/>. </summary>
    /// <param name="host"> What to read and run. </param>
    public HardwareCardScanner(HardwareScanHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
    }

    /// <summary> Detects every card. Never throws for a failed probe or an unreadable file. </summary>
    public async Task<List<HardwareDevice>> ScanAsync()
    {
        var cards = new List<HardwareDevice>();
        if (_host.IsWindows)
        {
            Info("Auto-detect: Running on Windows, testing GPU encoders...");
            await ScanNvidiaAsync(cards);
            await ScanWindowsIntelAsync(cards);
            await ScanWindowsAmdAsync(cards);
        }
        else if (_host.IsMacOS)
        {
            Info("Auto-detect: Running on macOS, testing VideoToolbox...");
            await ScanAppleAsync(cards);
        }
        else
        {
            await ScanRenderNodesAsync(cards);
            await ScanNvidiaAsync(cards);
            if (_host.IncludeRockchip) await ScanRockchipAsync(cards);
        }
        return cards;
    }

    /******************************************************************
     *  Linux render nodes (Intel, AMD)
     ******************************************************************/

    private async Task ScanRenderNodesAsync(List<HardwareDevice> cards)
    {
        var driDir = Path.Combine(_host.DevRoot, "dri");
        var nodes = EnumerateRenderNodes(driDir);
        if (nodes.Length == 0)
        {
            Info("Auto-detect: no /dev/dri/renderD* nodes found");
            try
            {
                Info(Directory.Exists(driDir)
                    ? $"Auto-detect: /dev/dri contents: {string.Join(", ", Directory.GetFileSystemEntries(driDir))}"
                    : "Auto-detect: /dev/dri directory does not exist");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return;
        }
        Info($"Auto-detect: render nodes found: {string.Join(", ", nodes)}");

        foreach (var path in nodes)
        {
            var node = ReadRenderNode(_host.SysRoot, path);
            HardwareDevice? card;
            switch (node.Vendor)
            {
                case "nvidia":
                    // NVIDIA nodes don't expose VAAPI/QSV encode — the NVENC scan handles them.
                    Info($"Auto-detect: {path} is NVIDIA — handled by the NVENC probe, skipping VAAPI/QSV");
                    continue;
                case "amd":
                    if (!HasAny("_vaapi"))
                    {
                        Info($"Auto-detect: {path} is AMD, but this FFmpeg has no VAAPI encoders — skipping");
                        continue;
                    }
                    card = await ProbeAmdNodeAsync(node);
                    break;
                case "intel":
                case null when node.PciVendorId == null:
                    // Intel, or a node sysfs doesn't describe (no /sys in the container): the Intel probes,
                    // as detection always did.
                    if (!HasAny("_qsv") && !HasAny("_vaapi"))
                    {
                        Info($"Auto-detect: this FFmpeg has no Quick Sync or VAAPI encoders — skipping {path}");
                        continue;
                    }
                    card = await ProbeIntelNodeAsync(node);
                    break;
                default:
                    Info($"Auto-detect: {path} has PCI vendor {node.PciVendorId} — no VAAPI encode path, skipping");
                    continue;
            }
            if (card != null) cards.Add(card);
        }
    }

    private async Task<HardwareDevice?> ProbeIntelNodeAsync(RenderNodeInfo node)
    {
        var id = CardIdFor("intel", node);
        HardwareDevice? card = null;

        // Quick Sync first: on modern Intel parts with Jellyfin-FFmpeg's oneVPL runtime it is the Intel-native encode
        // path and outperforms VAAPI on HEVC. oneVPL on Linux needs the iHD driver — i965 doesn't expose QSV.
        if (HasAny("_qsv"))
        {
            Info($"Auto-detect: Trying Intel QSV (Linux) on {node.Path}...");
            var (hevc, h264, av1) = await ProbeCodecsAsync("_qsv", $"-hwaccel qsv -qsv_device {node.Path}", "", DriverEnvironment("iHD"));
            if (hevc || h264 || av1)
            {
                Info($"Auto-detect: Intel QSV (Linux) available on {node.Path} (hevc={hevc}, h264={h264}, av1={av1})");
                card = NewCard(id, "intel", "qsv", "Intel QSV", "_qsv", hevc, h264, av1, node.Path);
                card.VaapiDriver = "iHD";
            }
        }

        // VAAPI fallback for builds without Quick Sync or older drivers: the host's driver first, then iHD, then i965.
        if (card == null && HasAny("_vaapi"))
        {
            foreach (var driver in DriverOrder("iHD", "i965"))
            {
                Info($"Auto-detect: Trying VAAPI on {node.Path} with {DriverLabel(driver)} driver...");
                var (hevc, h264, av1) = await ProbeCodecsAsync("_vaapi", VaapiInit(node.Path), "", DriverEnvironment(driver));
                if (!(hevc || h264 || av1)) continue;
                Info($"Auto-detect: VAAPI available on {node.Path} with {DriverLabel(driver)} driver (hevc={hevc}, h264={h264}, av1={av1})");
                card = NewCard(id, "intel", "vaapi", "Intel VAAPI", "_vaapi", hevc, h264, av1, node.Path);
                card.VaapiDriver = driver;
                break;
            }
        }

        var (decode, _) = await VainfoAsync(node, card?.VaapiDriver ?? _host.HostLibvaDriver ?? "iHD");
        if (card == null) return null;
        card.DecodeCodecs = decode;
        card.BusId        = node.PciSlot;
        card.Model        = node.PciId != null ? "Intel GPU " + node.PciId.ToLowerInvariant() : null;
        return card;
    }

    private async Task<HardwareDevice?> ProbeAmdNodeAsync(RenderNodeInfo node)
    {
        var id = CardIdFor("amd", node);
        HardwareDevice? card = null;

        // radeonsi is Mesa's VAAPI driver for Radeon; libva's own choice ("") is the fallback. The host's driver goes first.
        foreach (var driver in DriverOrder("radeonsi", ""))
        {
            Info($"Auto-detect: Trying AMD VAAPI on {node.Path} with {DriverLabel(driver)} driver...");
            var (hevc, h264, av1) = await ProbeCodecsAsync("_vaapi", VaapiInit(node.Path), "", DriverEnvironment(driver));
            if (!(hevc || h264 || av1)) continue;
            Info($"Auto-detect: AMD VAAPI available on {node.Path} with {DriverLabel(driver)} driver (hevc={hevc}, h264={h264}, av1={av1})");
            card = NewCard(id, "amd", "vaapi", "AMD VAAPI", "_vaapi", hevc, h264, av1, node.Path);
            card.VaapiDriver = driver;
            break;
        }

        var (decode, output) = await VainfoAsync(node, card?.VaapiDriver ?? _host.HostLibvaDriver ?? "radeonsi");
        if (card == null) return null;
        card.DecodeCodecs = decode;
        card.BusId        = node.PciSlot;
        card.Model        = ParseRadeonModel(output);
        return card;
    }

    private async Task<(IReadOnlyCollection<string>? Decode, string Output)> VainfoAsync(RenderNodeInfo node, string driver)
    {
        string output;
        try
        {
            output = await _host.Vainfo(node.Path, driver) ?? "";
        }
        catch (Exception ex)
        {
            Info($"Auto-detect: vainfo failed: {ex.Message}");
            return (null, "");
        }
        Info($"Auto-detect vainfo ({node.Path}) output:\n{output[..Math.Min(output.Length, 1000)]}");
        var codecs = TranscodingService.ParseVaapiDecodeCodecs(output);
        if (codecs.Count == 0) return (null, output);
        Info($"Auto-detect: VAAPI decode support on {node.Path}: {string.Join(", ", codecs.OrderBy(c => c, StringComparer.Ordinal))}");
        return (codecs, output);
    }

    private static string VaapiInit(string nodePath) => $"-init_hw_device vaapi=hw:{nodePath} -filter_hw_device hw";

    /// <summary> The host's <c>LIBVA_DRIVER_NAME</c> (when set), then <paramref name="defaults"/>, without repeats. </summary>
    private IEnumerable<string> DriverOrder(params string[] defaults)
    {
        var order = new List<string>();
        if (!string.IsNullOrEmpty(_host.HostLibvaDriver)) order.Add(_host.HostLibvaDriver);
        foreach (var driver in defaults)
            if (!order.Contains(driver, StringComparer.Ordinal)) order.Add(driver);
        return order;
    }

    private static string DriverLabel(string driver) => driver.Length == 0 ? "auto" : driver;

    /// <summary> The probe environment for <paramref name="driver"/>: set, or removed for libva's own choice. </summary>
    internal static IReadOnlyDictionary<string, string?> DriverEnvironment(string driver) =>
        new Dictionary<string, string?> { ["LIBVA_DRIVER_NAME"] = driver.Length == 0 ? null : driver };

    private static string CardIdFor(string vendor, RenderNodeInfo node) =>
        HardwareCards.CardId(vendor, node.PciSlot != null ? HardwareCards.ShortPciSlot(node.PciSlot) : node.Name);

    /******************************************************************
     *  NVIDIA (Linux, Windows)
     ******************************************************************/

    private async Task ScanNvidiaAsync(List<HardwareDevice> cards)
    {
        if (!HasAny("_nvenc")) return;
        var listEncoder = new[] { "h264_nvenc", "hevc_nvenc", "av1_nvenc" }.FirstOrDefault(Has) ?? "h264_nvenc";

        // NVENC lists the GPUs in the order -gpu N and -hwaccel_device N count them (CUDA's), so the names line up
        // with the indices every later command uses.
        var (_, stderr) = await RunAsync($"-hide_banner {ProbeSource} -c:v {listEncoder} -gpu list -f null -");
        var listed = ParseNvencGpuList(stderr);

        List<(int Index, string? Name, bool Explicit)> candidates;
        if (listed.Count > 0)
        {
            Info($"Auto-detect: NVENC lists {listed.Count} GPU(s): {string.Join(", ", listed.Select(g => $"#{g.Index} {g.Name}"))}");
            candidates = listed.Select(g => (g.Index, (string?)g.Name, listed.Count > 1 || g.Index != 0)).ToList();
        }
        else if (ReportsNoNvidiaDevice(stderr))
        {
            Info("Auto-detect: no NVIDIA NVENC device");
            return;
        }
        else
        {
            candidates = await FindNvidiaIndicesAsync(listEncoder);
        }

        foreach (var (index, name, explicitIndex) in candidates)
        {
            var hwFlags = explicitIndex ? $"-hwaccel cuda -hwaccel_device {index}" : "-hwaccel cuda";
            var encoderArgs = explicitIndex ? $"-gpu {index}" : "";
            // Admit the GPU when ANY codec passes: h264-only NVENC silicon (Kepler, first-gen Maxwell) is still a GPU.
            var (hevc, h264, av1) = await ProbeCodecsAsync("_nvenc", hwFlags, encoderArgs, null);
            if (!(hevc || h264 || av1))
            {
                Info($"Auto-detect: NVIDIA GPU {index} passed no NVENC probe");
                continue;
            }
            Info($"Auto-detect: NVIDIA NVENC available on GPU {index}{(name == null ? "" : $" ({name})")} (hevc={hevc}, h264={h264}, av1={av1})");
            var card = NewCard(HardwareCards.CardId("nvidia", index.ToString(CultureInfo.InvariantCulture)),
                               "nvidia", "nvenc", "NVIDIA NVENC", "_nvenc", hevc, h264, av1, devicePath: null);
            card.Index         = index;
            card.ExplicitIndex = explicitIndex;
            card.Model         = name;
            cards.Add(card);
        }
    }

    /// <summary>
    ///     Without a readable GPU list: try <c>-gpu N</c> upwards until one fails after a pass (or nothing passed by index 3);
    ///     when no index passes, one unindexed candidate — the probe detection always ran.
    /// </summary>
    private async Task<List<(int Index, string? Name, bool Explicit)>> FindNvidiaIndicesAsync(string encoder)
    {
        var found = new List<int>();
        for (var index = 0; index < MaxNvidiaIndex; index++)
        {
            if (await ProbeEncoderAsync($"-hwaccel cuda -hwaccel_device {index}", encoder, $"-gpu {index}", null))
                found.Add(index);
            else if (found.Count > 0 || index >= 3)
                break;
        }
        if (found.Count == 0) return [(0, null, false)];
        return found.Select(index => (index, (string?)null, found.Count > 1 || index != 0)).ToList();
    }

    [GeneratedRegex(@"GPU #(?<index>\d+) - < (?<name>.+?) > has Compute SM (?<major>\d+)\.(?<minor>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex NvencGpuLine();

    /// <summary> The GPUs NVENC's <c>-gpu list</c> printed (<c>[ GPU #0 - &lt; NVIDIA GeForce RTX 3080 &gt; has Compute SM 8.6 ]</c>). </summary>
    /// <param name="stderr"> FFmpeg's stderr. </param>
    internal static List<(int Index, string Name)> ParseNvencGpuList(string? stderr)
    {
        var gpus = new List<(int Index, string Name)>();
        foreach (Match match in NvencGpuLine().Matches(stderr ?? ""))
        {
            if (!int.TryParse(match.Groups["index"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var index)) continue;
            if (gpus.Any(g => g.Index == index)) continue;
            gpus.Add((index, match.Groups["name"].Value.Trim()));
        }
        return gpus;
    }

    /// <summary> Whether NVENC's stderr says there is no usable NVIDIA device at all (driver libraries missing, no GPU). </summary>
    /// <param name="stderr"> FFmpeg's stderr. </param>
    internal static bool ReportsNoNvidiaDevice(string? stderr)
    {
        var text = stderr ?? "";
        // NVENC's own messages (jellyfin-ffmpeg 7.1.4): "Cannot load libcuda.so.1" / "nvcuda.dll",
        // "No CUDA capable devices found", "No capable devices found"; and the driver's error name.
        return text.Contains("Cannot load", StringComparison.OrdinalIgnoreCase)
            || text.Contains("No CUDA capable devices found", StringComparison.OrdinalIgnoreCase)
            || text.Contains("No capable devices found", StringComparison.OrdinalIgnoreCase)
            || text.Contains("CUDA_ERROR_NO_DEVICE", StringComparison.Ordinal);
    }

    /******************************************************************
     *  Windows Quick Sync and AMF
     ******************************************************************/

    private async Task ScanWindowsIntelAsync(List<HardwareDevice> cards)
    {
        if (!HasAny("_qsv")) return;
        var (hevc, h264, av1) = await ProbeCodecsAsync("_qsv", "-hwaccel qsv -qsv_device auto", "", null);
        if (!(hevc || h264 || av1)) return;
        Info($"Auto-detect: Intel QSV available (hevc={hevc}, h264={h264}, av1={av1})");

        // Several Intel adapters become separate cards only when each is confirmed by index: the probe on adapter N
        // passes and its d3d11va child says it opened an Intel (8086) adapter. Anything less keeps the one card and
        // today's -qsv_device auto commands.
        var discoveryEncoder = new[] { "h264_qsv", "hevc_qsv", "av1_qsv" }.FirstOrDefault(Has) ?? "h264_qsv";
        var confirmed = new List<(int Index, string? Name)>();
        int? onlyPassing = null;
        var passing = 0;
        for (var index = 0; index < MaxWindowsAdapters; index++)
        {
            var (exit, stderr) = await RunAsync(
                $"-hide_banner -v verbose -hwaccel qsv -qsv_device {index} {ProbeSource} -c:v {discoveryEncoder} -frames:v 1 -f null -");
            if (exit != 0) continue;
            passing++;
            onlyPassing ??= index;
            var adapter = ParseD3d11Adapter(stderr);
            if (adapter is { VendorId: "8086" }) confirmed.Add((index, adapter.Value.Name));
        }

        if (confirmed.Count >= 2)
        {
            var added = 0;
            foreach (var (index, name) in confirmed)
            {
                var (cardHevc, cardH264, cardAv1) = await ProbeCodecsAsync("_qsv", $"-hwaccel qsv -qsv_device {index}", "", null);
                if (!(cardHevc || cardH264 || cardAv1)) continue;
                Info($"Auto-detect: Intel QSV adapter {index}{(name == null ? "" : $" ({name})")} (hevc={cardHevc}, h264={cardH264}, av1={cardAv1})");
                var card = NewCard(HardwareCards.CardId("intel", index.ToString(CultureInfo.InvariantCulture)),
                                   "intel", "qsv", "Intel QSV", "_qsv", cardHevc, cardH264, cardAv1, devicePath: null);
                card.Index         = index;
                card.ExplicitIndex = true;
                card.Model         = name;
                cards.Add(card);
                added++;
            }
            if (added > 0) return;
        }

        var single = confirmed.Count == 1 ? confirmed[0].Index : passing == 1 ? onlyPassing!.Value : 0;
        var one = NewCard(HardwareCards.CardId("intel", single.ToString(CultureInfo.InvariantCulture)),
                          "intel", "qsv", "Intel QSV", "_qsv", hevc, h264, av1, devicePath: null);
        one.Index = single;
        one.Model = confirmed.Count == 1 ? confirmed[0].Name : null;
        cards.Add(one);
    }

    // Adapter names carry their own parentheses ("Intel(R) UHD Graphics 770"), so the name runs to the line's last ")".
    [GeneratedRegex(@"Using device (?<vendor>[0-9a-fA-F]{4}):(?<device>[0-9a-fA-F]{4}) \((?<name>.*)\)\.?\r?$", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex D3d11AdapterLine();

    /// <summary> The adapter d3d11va logged it opened (<c>Using device 8086:46a6 (Intel(R) UHD Graphics).</c>), or null. </summary>
    /// <param name="stderr"> FFmpeg's verbose stderr. </param>
    internal static (string VendorId, string DeviceId, string? Name)? ParseD3d11Adapter(string? stderr)
    {
        var match = D3d11AdapterLine().Match(stderr ?? "");
        if (!match.Success) return null;
        var name = match.Groups["name"].Value.Trim();
        return (match.Groups["vendor"].Value.ToLowerInvariant(), match.Groups["device"].Value.ToLowerInvariant(), name.Length == 0 ? null : name);
    }

    private async Task ScanWindowsAmdAsync(List<HardwareDevice> cards)
    {
        if (!HasAny("_amf")) return;
        var (hevc, h264, av1) = await ProbeCodecsAsync("_amf", "-hwaccel auto", "", null);
        if (!(hevc || h264 || av1)) return;
        Info($"Auto-detect: AMD AMF available (hevc={hevc}, h264={h264}, av1={av1})");
        var card = NewCard(HardwareCards.CardId("amd", "0"), "amd", "amf", "AMD AMF", "_amf", hevc, h264, av1, devicePath: null);
        card.Index = 0;
        cards.Add(card);
    }

    /******************************************************************
     *  macOS
     ******************************************************************/

    private async Task ScanAppleAsync(List<HardwareDevice> cards)
    {
        var hevc = await ProbeEncoderAsync("-hwaccel videotoolbox", "hevc_videotoolbox", "", null);
        var h264 = await ProbeEncoderAsync("-hwaccel videotoolbox", "h264_videotoolbox", "", null);
        if (!(hevc || h264)) return;
        Info($"Auto-detect: VideoToolbox available (hevc={hevc}, h264={h264})");
        cards.Add(NewCard("apple", "apple", "videotoolbox", "Apple VideoToolbox", "_videotoolbox", hevc, h264, av1: false, devicePath: null));
    }

    /******************************************************************
     *  Rockchip MPP
     ******************************************************************/

    private async Task ScanRockchipAsync(List<HardwareDevice> cards)
    {
        if (!HasAny("_rkmpp")) return;
        if (!File.Exists(Path.Combine(_host.DevRoot, "mpp_service")))
        {
            Info("Auto-detect: Rockchip: /dev/mpp_service is missing — Rockchip MPP needs a Rockchip BSP kernel and the device passed through");
            return;
        }
        var rga     = File.Exists(Path.Combine(_host.DevRoot, "rga"));
        var dmaHeap = Directory.Exists(Path.Combine(_host.DevRoot, "dma_heap"));
        var mali    = File.Exists(Path.Combine(_host.DevRoot, "mali0"));
        Info($"Auto-detect: Rockchip: /dev/mpp_service present (rga={rga}, dma_heap={dmaHeap}, mali0={mali})");

        var hevc = await ProbeEncoderAsync("", "hevc_rkmpp", "", null);
        var h264 = await ProbeEncoderAsync("", "h264_rkmpp", "", null);
        if (!(hevc || h264))
        {
            Info("Auto-detect: Rockchip MPP passed no encode probe");
            return;
        }

        // The path real jobs take — MPP decode to drm_prime frames, RGA scaling, MPP encode — must work before the card
        // is used.
        var encoder = hevc ? "hevc_rkmpp" : "h264_rkmpp";
        var sampleEncoder = h264 ? "h264_rkmpp" : "hevc_rkmpp";
        var sample = Path.Combine(_host.TempDirectory, $"snacks-rkmpp-probe-{Guid.NewGuid():N}.mkv");
        bool pipeline;
        try
        {
            pipeline = await SafeProbeAsync(RockchipSampleArgs(sampleEncoder, sample), $"{sampleEncoder} (sample)")
                    && await SafeProbeAsync(RockchipPipelineArgs(encoder, sample), $"{encoder} (MPP decode + RGA scale)");
        }
        finally
        {
            try { File.Delete(sample); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (!pipeline)
        {
            Info("Auto-detect: Rockchip MPP encodes, but MPP decode + RGA scaling failed — not used. Pass /dev/rga and /dev/dma_heap through as well.");
            return;
        }

        var openCl = await SafeProbeAsync(RockchipOpenClArgs(encoder), "tonemap_opencl");
        Info($"Auto-detect: Rockchip MPP available (hevc={hevc}, h264={h264}, OpenCL tone mapping={openCl})");
        var card = NewCard(HardwareCards.CardId("rockchip", "0"), "rockchip", "rkmpp", "Rockchip MPP", "_rkmpp", hevc, h264, av1: false, devicePath: null);
        card.Index         = 0;
        card.Model         = ReadRockchipModel(_host.ProcRoot);
        card.RkmppDecode   = true;
        card.RgaScale      = true;
        card.OpenClToneMap = openCl;
        cards.Add(card);
    }

    /// <summary> One second of 1280×720 encoded to <paramref name="sample"/>, the input of the pipeline probe. </summary>
    internal static string RockchipSampleArgs(string encoder, string sample) =>
        $"-y -f lavfi -i testsrc2=s=1280x720:r=30:d=1 -pix_fmt nv12 -c:v {encoder} -f matroska \"{sample}\"";

    /// <summary> MPP decode to <c>drm_prime</c>, RGA downscale, MPP encode — shape B of a real job. </summary>
    internal static string RockchipPipelineArgs(string encoder, string sample) =>
        $"-y -hwaccel rkmpp -hwaccel_output_format drm_prime -i \"{sample}\" -vf scale_rkrga=w=640:h=360:format=nv12 -c:v {encoder} -frames:v 10 -f null -";

    /// <summary> An HDR10-tagged frame tone-mapped by <c>tonemap_opencl</c> into the MPP encoder (works only with the host's libmali). </summary>
    internal static string RockchipOpenClArgs(string encoder) =>
        "-y -init_hw_device opencl=ocl -filter_hw_device ocl -f lavfi -i color=c=black:s=1280x720:d=0.1 " +
        "-vf format=p010le,setparams=color_trc=smpte2084:color_primaries=bt2020:colorspace=bt2020nc,hwupload," +
        "tonemap_opencl=tonemap=hable:desat=0:t=bt709:m=bt709:p=bt709:r=tv:format=nv12,hwdownload,format=nv12 " +
        $"-c:v {encoder} -frames:v 1 -f null -";

    /// <summary> "Rockchip RK3588" from the device tree's <c>compatible</c> list, or null. </summary>
    /// <param name="procRoot"> Root of procfs. </param>
    internal static string? ReadRockchipModel(string procRoot)
    {
        try
        {
            var path = Path.Combine(procRoot, "device-tree", "compatible");
            if (!File.Exists(path)) return null;
            foreach (var entry in Encoding.ASCII.GetString(File.ReadAllBytes(path)).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!entry.StartsWith("rockchip,rk", StringComparison.OrdinalIgnoreCase)) continue;
                var soc = entry["rockchip,".Length..].Trim();
                if (soc.Length > 0) return "Rockchip " + soc.ToUpperInvariant();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /******************************************************************
     *  Shared
     ******************************************************************/

    /// <summary> Every <c>renderD*</c> node in <paramref name="driDirectory"/>, by index; empty when the directory is missing. </summary>
    /// <param name="driDirectory"> <c>/dev/dri</c>. </param>
    internal static string[] EnumerateRenderNodes(string driDirectory)
    {
        try
        {
            if (!Directory.Exists(driDirectory)) return [];
            return Directory.GetFiles(driDirectory, "renderD*")
                .OrderBy(path => int.TryParse(Path.GetFileName(path).AsSpan("renderD".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue)
                .ThenBy(path => path, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    ///     What sysfs says about a render node: <c>{sysRoot}/class/drm/{node}/device/vendor</c> (PCI vendor id) and the
    ///     device's <c>uevent</c> (<c>DRIVER</c>, <c>PCI_SLOT_NAME</c>, <c>PCI_ID</c>). Missing files leave fields null.
    /// </summary>
    /// <param name="sysRoot"> Root of sysfs. </param>
    /// <param name="nodePath"> The render node's path. </param>
    internal static RenderNodeInfo ReadRenderNode(string sysRoot, string nodePath)
    {
        var name = Path.GetFileName(nodePath);
        string? vendorId = null, driver = null, slot = null, pciId = null;
        try
        {
            var deviceDir = Path.Combine(sysRoot, "class", "drm", name, "device");
            var vendorFile = Path.Combine(deviceDir, "vendor");
            if (File.Exists(vendorFile)) vendorId = File.ReadAllText(vendorFile).Trim().ToLowerInvariant();
            var ueventFile = Path.Combine(deviceDir, "uevent");
            if (File.Exists(ueventFile))
            {
                foreach (var line in File.ReadAllLines(ueventFile))
                {
                    var eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    var value = line[(eq + 1)..].Trim();
                    if (value.Length == 0) continue;
                    switch (line[..eq])
                    {
                        case "DRIVER":        driver = value; break;
                        case "PCI_SLOT_NAME": slot   = value; break;
                        case "PCI_ID":        pciId  = value; break;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        // Without a vendor file, PCI_ID carries the same id ("8086:56A0").
        if (vendorId == null && pciId is { Length: >= 4 }) vendorId = "0x" + pciId[..4].ToLowerInvariant();
        var vendor = vendorId switch
        {
            "0x1002" => "amd",
            "0x8086" => "intel",
            "0x10de" => "nvidia",
            _        => null,
        };
        return new RenderNodeInfo(nodePath, name, vendor, vendorId, driver, slot, pciId);
    }

    [GeneratedRegex(@"for (?<model>[^()\r\n]+?)\s*\(radeonsi", RegexOptions.CultureInvariant)]
    private static partial Regex RadeonModel();

    /// <summary> The Radeon's name from Mesa's vainfo driver line (<c>… for AMD Radeon RX 6600 (radeonsi, navi23, …)</c>), or null. </summary>
    /// <param name="vainfoOutput"> vainfo's output. </param>
    internal static string? ParseRadeonModel(string? vainfoOutput)
    {
        var match = RadeonModel().Match(vainfoOutput ?? "");
        return match.Success ? match.Groups["model"].Value.Trim() : null;
    }

    private bool Has(string encoder) => _host.Encoders.Count == 0 || _host.Encoders.Contains(encoder);

    private bool HasAny(string suffix) =>
        _host.Encoders.Count == 0 || _host.Encoders.Any(e => e.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

    private async Task<(bool Hevc, bool H264, bool Av1)> ProbeCodecsAsync(
        string suffix, string hwFlags, string encoderArgs, IReadOnlyDictionary<string, string?>? environment)
    {
        var hevc = await ProbeEncoderAsync(hwFlags, "hevc" + suffix, encoderArgs, environment);
        var h264 = await ProbeEncoderAsync(hwFlags, "h264" + suffix, encoderArgs, environment);
        var av1  = await ProbeEncoderAsync(hwFlags, "av1" + suffix, encoderArgs, environment);
        return (hevc, h264, av1);
    }

    /// <summary> Each attempt of <see cref="TranscodingService.BuildEncoderProbeAttempts"/> until one passes; false for an encoder this build lacks. </summary>
    private async Task<bool> ProbeEncoderAsync(string hwFlags, string encoder, string encoderArgs, IReadOnlyDictionary<string, string?>? environment)
    {
        if (!Has(encoder)) return false;
        foreach (var (args, variant) in TranscodingService.BuildEncoderProbeAttempts(hwFlags, encoder, encoderArgs))
        {
            if (await SafeProbeAsync(args, variant.Length == 0 ? encoder : $"{encoder} ({variant})", environment))
                return true;
        }
        return false;
    }

    private async Task<bool> SafeProbeAsync(string args, string label, IReadOnlyDictionary<string, string?>? environment = null)
    {
        try { return await _host.Probe(args, label, environment); }
        catch (Exception ex)
        {
            Info($"Auto-detect: {label} probe failed to run: {ex.Message}");
            return false;
        }
    }

    private async Task<(int ExitCode, string Stderr)> RunAsync(string args)
    {
        try
        {
            var (exit, stderr) = await _host.Run(args, null);
            return (exit, stderr ?? "");
        }
        catch (Exception ex)
        {
            Info($"Auto-detect: ffmpeg failed to run: {ex.Message}");
            return (-1, "");
        }
    }

    private static HardwareDevice NewCard(string id, string vendor, string api, string displayName, string suffix,
                                          bool hevc, bool h264, bool av1, string? devicePath)
    {
        var codecs = new List<string>();
        var encoders = new List<string>();
        if (h264) { codecs.Add("h264"); encoders.Add("h264" + suffix); }
        if (hevc) { codecs.Add("h265"); encoders.Add("hevc" + suffix); }
        if (av1)  { codecs.Add("av1");  encoders.Add("av1"  + suffix); }
        return new HardwareDevice
        {
            DeviceId           = id,
            DisplayName        = displayName,
            SupportedCodecs    = codecs,
            Encoders           = encoders,
            // Every device starts at one concurrent encode; users raise it per device in the Hardware dialog.
            DefaultConcurrency = 1,
            IsHardware         = true,
            DevicePath         = devicePath,
            Vendor             = vendor,
            Api                = api,
        };
    }

    private void Info(string message)
    {
        try { _host.Info(message); } catch { /* logging never fails detection */ }
    }
}
