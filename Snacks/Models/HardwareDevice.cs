using System.Text.Json.Serialization;

namespace Snacks.Models;

/// <summary>
///     A discrete encode resource on a worker node (e.g. NVIDIA NVENC, Intel QSV,
///     CPU). Each device exposes a configurable <see cref="DefaultConcurrency"/>
///     that the master uses as a slot-pool capacity when scheduling jobs.
///
///     <para>Hardware detection finds one entry per <em>card</em> (<c>intel:00:02.0</c>,
///     <c>nvidia:1</c>, …; see <see cref="Snacks.Services.Hardware.HardwareCards"/>) and fills
///     the card fields below. Older peers, and payloads written for them, carry one entry
///     per vendor whose id is the bare vendor name.</para>
/// </summary>
public sealed class HardwareDevice
{
    /// <summary>
    ///     Stable identifier for this device. A card is its vendor plus a card key
    ///     (<c>intel:00:02.0</c>, <c>amd:03:00.0</c>, <c>nvidia:1</c>, <c>rockchip:0</c>);
    ///     single-instance devices and older peers' per-vendor entries use the bare
    ///     vendor (<c>nvidia</c>, <c>intel</c>, <c>amd</c>, <c>apple</c>, <c>cpu</c>).
    ///     Used as the key in <see cref="NodeSettings.DeviceSettings"/> and
    ///     in slot-allocation tracking on the master.
    /// </summary>
    public string DeviceId { get; set; } = "";

    /// <summary> Human-readable label for the cluster UI (e.g. "NVIDIA NVENC", "Intel QSV"). </summary>
    public string DisplayName { get; set; } = "";

    /// <summary>
    ///     Logical codecs this device can encode (e.g. <c>["h264", "h265", "av1"]</c>).
    ///     Used by the master to filter slots when matching a job's codec to a device.
    /// </summary>
    public List<string> SupportedCodecs { get; set; } = new();

    /// <summary>
    ///     FFmpeg encoder names backed by this device (e.g. <c>hevc_nvenc</c>,
    ///     <c>h264_nvenc</c>). Informational — slot selection uses
    ///     <see cref="SupportedCodecs"/> plus the device's vendor mapping.
    /// </summary>
    public List<string> Encoders { get; set; } = new();

    /// <summary>
    ///     Concurrency capacity reported by the worker. NVIDIA defaults to 2,
    ///     QSV/AMF/VideoToolbox to 1, CPU to a fraction of logical cores.
    ///     The user can override this via per-node device settings.
    /// </summary>
    public int DefaultConcurrency { get; set; } = 1;

    /// <summary> <see langword="true"/> for hardware-backed devices, <see langword="false"/> for the CPU device. </summary>
    public bool IsHardware { get; set; } = true;

    /// <summary>
    ///     Filesystem path to the underlying device node when one applies (Linux VAAPI:
    ///     <c>/dev/dri/renderD128</c>, <c>/dev/dri/renderD129</c>, …). <see langword="null"/>
    ///     for vendor families that don't use a device-node selector (NVIDIA cuda, Windows
    ///     QSV/AMF/NVENC, macOS VideoToolbox, the synthetic CPU device).
    ///
    ///     <para>Detection records whichever render node passed the VAAPI probe; dispatch
    ///     copies it onto <see cref="EncoderOptions.HardwareDevicePath"/> so the ffmpeg
    ///     init flags target the correct GPU on hybrid systems where the iGPU isn't
    ///     necessarily on renderD128.</para>
    /// </summary>
    public string? DevicePath { get; set; }

    /// <summary>
    ///     Vendor family of the card: <c>intel</c>, <c>amd</c>, <c>nvidia</c>, <c>rockchip</c>,
    ///     <c>apple</c>, <c>cpu</c>, or <c>music</c>. Null on payloads from older peers — read it
    ///     through <see cref="Snacks.Services.Hardware.HardwareCards.VendorOf(HardwareDevice)"/>,
    ///     which falls back to the id.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Vendor { get; set; }

    /// <summary> The card's name when detection could read one (e.g. "NVIDIA GeForce RTX 3080", "AMD Radeon RX 6600"). </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; set; }

    /// <summary> Encode API the card passed its probe with: <c>qsv</c>, <c>vaapi</c>, <c>nvenc</c>, <c>amf</c>, <c>videotoolbox</c>, or <c>rkmpp</c>. </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Api { get; set; }

    /// <summary> Device index of the card: the CUDA index (NVIDIA) or the DXGI adapter index (Windows Quick Sync). </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Index { get; set; }

    /// <summary> PCI slot of the card (Linux sysfs, e.g. <c>0000:03:00.0</c>). </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BusId { get; set; }

    /// <summary>
    ///     <c>LIBVA_DRIVER_NAME</c> the card passed its VAAPI or Quick Sync probe with; empty when it
    ///     passed with libva's own driver choice. Local only.
    /// </summary>
    [JsonIgnore]
    public string? VaapiDriver { get; set; }

    /// <summary>
    ///     <see langword="true"/> when commands must name this card's <see cref="Index"/>
    ///     (<c>-hwaccel_device</c>, <c>-gpu</c>, <c>-qsv_device</c>): more than one card of the
    ///     vendor exists, or the card isn't the default one. Local only.
    /// </summary>
    [JsonIgnore]
    public bool ExplicitIndex { get; set; }

    /// <summary> Source codecs this card decodes (from vainfo on its render node); null when unknown. Local only. </summary>
    [JsonIgnore]
    public IReadOnlyCollection<string>? DecodeCodecs { get; set; }

    /// <summary> Rockchip: decode through MPP to <c>drm_prime</c> frames passed its probe. Local only. </summary>
    [JsonIgnore]
    public bool RkmppDecode { get; set; }

    /// <summary> Rockchip: RGA scaling (<c>scale_rkrga</c>) passed its probe. Local only. </summary>
    [JsonIgnore]
    public bool RgaScale { get; set; }

    /// <summary> Rockchip: OpenCL tone mapping (<c>tonemap_opencl</c>, needs the host's libmali) passed its probe. Local only. </summary>
    [JsonIgnore]
    public bool OpenClToneMap { get; set; }

    /// <summary> A copy with every field, the local-only ones included. </summary>
    public HardwareDevice Clone() => new()
    {
        DeviceId           = DeviceId,
        DisplayName        = DisplayName,
        SupportedCodecs    = new List<string>(SupportedCodecs ?? []),
        Encoders           = new List<string>(Encoders ?? []),
        DefaultConcurrency = DefaultConcurrency,
        IsHardware         = IsHardware,
        DevicePath         = DevicePath,
        Vendor             = Vendor,
        Model              = Model,
        Api                = Api,
        Index              = Index,
        BusId              = BusId,
        VaapiDriver        = VaapiDriver,
        ExplicitIndex      = ExplicitIndex,
        DecodeCodecs       = DecodeCodecs?.ToArray(),
        RkmppDecode        = RkmppDecode,
        RgaScale           = RgaScale,
        OpenClToneMap      = OpenClToneMap,
    };
}

/// <summary>
///     A per-job snapshot reported by a worker node in its heartbeat. Lets the
///     master track multiple in-flight jobs per node and reconcile its own
///     optimistic slot accounting against ground truth.
/// </summary>
public sealed class ActiveJobInfo
{
    /// <summary> The work item ID this slot is encoding. </summary>
    public string JobId { get; set; } = "";

    /// <summary>
    ///     The <see cref="HardwareDevice.DeviceId"/> consuming this slot. The master
    ///     decremented this device's free-slot count when it dispatched the job.
    /// </summary>
    public string DeviceId { get; set; } = "";

    /// <summary> Display name of the file being encoded. </summary>
    public string? FileName { get; set; }

    /// <summary> Encoding progress percentage (0–100). </summary>
    public int Progress { get; set; }

    /// <summary>
    ///     Pipeline phase: <c>"Receiving"</c>, <c>"Encoding"</c>, or
    ///     <c>"Downloading"</c>. Allows the UI to render the right progress bar.
    /// </summary>
    public string? Phase { get; set; }
}
