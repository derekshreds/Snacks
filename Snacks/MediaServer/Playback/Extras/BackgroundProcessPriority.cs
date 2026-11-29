using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Snacks.MediaServer.Playback.Extras;

/// <summary>
///     The lowest scheduling priority for the background media-job service's child processes:
///     Windows <see cref="ProcessPriorityClass.Idle"/>, Unix nice 19 — on Linux on every thread of the process (a nice value is
///     per thread there; threads created later inherit the main thread's). Lowering never needs a privilege. Never throws.
/// </summary>
public static class BackgroundProcessPriority
{
    /// <summary> The Unix nice value of background media jobs (the lowest). </summary>
    public const int Nice = 19;

    private const int PrioProcess = 0;

    [DllImport("libc", SetLastError = true)]
    private static extern int setpriority(int which, int who, int prio);

    /// <summary> Lowers <paramref name="process"/> (and on Linux each of its threads) to the background priority. </summary>
    /// <param name="process"> A started process. </param>
    /// <returns> Whether the main thread (or process) was lowered. </returns>
    public static bool Apply(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        try
        {
            if (process.HasExited) return false;
            if (OperatingSystem.IsWindows())
            {
                process.PriorityClass = ProcessPriorityClass.Idle;
                return true;
            }
            var lowered = setpriority(PrioProcess, process.Id, Nice) == 0;
            if (OperatingSystem.IsLinux())
            {
                var tasks = $"/proc/{process.Id}/task";
                if (Directory.Exists(tasks))
                    foreach (var task in Directory.EnumerateDirectories(tasks))
                        if (int.TryParse(Path.GetFileName(task), out var tid)) setpriority(PrioProcess, tid, Nice);
            }
            return lowered;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException
                                      or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary> The nice value of a running process on Unix (diagnostics, tests); null on Windows or when unknown. </summary>
    /// <param name="pid"> Process id. </param>
    internal static int? NiceOf(int pid)
    {
        if (OperatingSystem.IsWindows()) return null;
        try
        {
            Marshal.SetLastPInvokeError(0);
            var value = getpriority(PrioProcess, pid);
            return value == -1 && Marshal.GetLastPInvokeError() != 0 ? null : value;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int getpriority(int which, int who);
}
