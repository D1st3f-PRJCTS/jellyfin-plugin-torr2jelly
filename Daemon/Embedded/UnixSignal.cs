using System;
using System.Runtime.InteropServices;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>kill(2) on Linux and macOS, without spawning kill(1).</summary>
internal static partial class UnixSignal
{
    private const int SigTerm = 15;

    // glibc and musl both provide libc.so.6 / libc.musl via the same soname on the systems Jellyfin runs on; macOS
    // has libc in libSystem.
    [DllImport("libc.so.6", EntryPoint = "kill", SetLastError = true)]
    private static extern int KillLinux(int pid, int sig);

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int KillLibc(int pid, int sig);

    [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "kill", SetLastError = true)]
    private static extern int KillMac(int pid, int sig);

    /// <summary>Sends SIGTERM; false when it could not be sent.</summary>
    public static bool Terminate(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            if (OperatingSystem.IsMacOS())
            {
                return KillMac(pid, SigTerm) == 0;
            }

            if (OperatingSystem.IsLinux())
            {
                try
                {
                    return KillLinux(pid, SigTerm) == 0;
                }
                catch (DllNotFoundException)
                {
                    // musl (Alpine) names its C library differently
                    return KillLibc(pid, SigTerm) == 0;
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }

        return false;
    }
}
