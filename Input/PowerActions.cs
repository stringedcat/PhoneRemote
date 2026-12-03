using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PhoneRemote.Input;

/// <summary>
/// Machine power state changes. These are irreversible from the phone side --
/// once the PC sleeps or shuts down, the server is gone and there is nothing
/// left to send a follow-up command to. The client therefore gates all of them
/// behind a press-and-hold.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class PowerActions
{
    [LibraryImport("powrprof.dll", EntryPoint = "SetSuspendState")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetSuspendState(
        [MarshalAs(UnmanagedType.Bool)] bool hibernate,
        [MarshalAs(UnmanagedType.Bool)] bool forceCritical,
        [MarshalAs(UnmanagedType.Bool)] bool wakeupEventsDisabled);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LockWorkStation();

    public static bool TryExecute(ReadOnlySpan<char> action)
    {
        switch (action)
        {
            case "sleep":
                Console.WriteLine("  * sleep requested");
                // hibernate:false asks for S3. Note that with hibernation
                // enabled Windows may still choose S4 -- the API is a request,
                // not a guarantee.
                SetSuspendState(hibernate: false, forceCritical: false, wakeupEventsDisabled: false);
                return true;

            case "lock":
                Console.WriteLine("  * lock requested");
                LockWorkStation();
                return true;

            case "shutdown":
                Console.WriteLine("  * shutdown requested");
                RunShutdown("/s /t 0");
                return true;

            case "restart":
                Console.WriteLine("  * restart requested");
                RunShutdown("/r /t 0");
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Shells out to shutdown.exe rather than P/Invoking ExitWindowsEx, which
    /// would require enabling SeShutdownPrivilege on the process token first.
    /// shutdown.exe already does that work.
    /// </summary>
    private static void RunShutdown(string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "shutdown.exe",
                Arguments = arguments,
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  ! shutdown failed: {ex.Message}");
        }
    }
}
