using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Noah.Cli;

/// <summary>
/// TuiApp draws its animated/streaming lines with raw ANSI escape sequences
/// (cursor-up, line-erase). Modern Windows Terminal enables VT processing by
/// default, but plain conhost.exe (legacy PowerShell/cmd hosts) does not, so
/// those escapes are ignored and every redraw stacks a fresh, un-erased copy
/// of the line instead of overwriting it. Turn the mode on explicitly so
/// streaming output renders correctly everywhere.
/// </summary>
internal static class WindowsConsole
{
    private const int STD_OUTPUT_HANDLE = -11;
    private const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;

    public static void EnableVirtualTerminalProcessing()
    {
        if (!OperatingSystem.IsWindows()) return;

        try
        {
            EnableVirtualTerminalProcessingCore();
        }
        catch
        {
            // Best-effort only: if the handle isn't a real console (redirected
            // output, CI, etc.) there's nothing to configure and no harm done.
        }
    }

    [SupportedOSPlatform("windows")]
    private static void EnableVirtualTerminalProcessingCore()
    {
        var handle = GetStdHandle(STD_OUTPUT_HANDLE);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return;
        if (!GetConsoleMode(handle, out var mode)) return;
        if ((mode & ENABLE_VIRTUAL_TERMINAL_PROCESSING) != 0) return;

        SetConsoleMode(handle, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);
}
