using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Parakeet.App.Services;

/// <summary>
/// The two things the window's frame has to ask Windows for, because a toolkit cannot draw either
/// of them: a square corner, and a shadow.
/// </summary>
/// <remarks>
/// <para>
/// Both live outside the client area, in the desktop compositor, which is why neither shows up in
/// a headless render and why both had to be checked on a real screen.
/// </para>
/// <para>
/// Best effort by construction, and deliberately so. This is decoration: a machine that refuses
/// either call gets whatever frame it would have had, and nothing downstream reads the result. A
/// failure here must never reach the person trying to transcribe something.
/// </para>
/// </remarks>
internal static class WindowFrame
{
    // DWMWA_WINDOW_CORNER_PREFERENCE. Introduced in Windows 11 (build 22000); on Windows 10 the
    // attribute is unknown and DwmSetWindowAttribute returns E_INVALIDARG, which is why the return
    // value is checked rather than the OS version. Asking and being refused is cheaper than
    // deciding in advance whether to ask, and it does not go stale as builds move.
    private const int WindowCornerPreference = 33;

    // DWMWCP_DONOTROUND. The others are DEFAULT (0), ROUND (2) and ROUNDSMALL (3).
    private const int DoNotRound = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [SupportedOSPlatform("windows")]
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    [SupportedOSPlatform("windows")]
    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(nint hwnd, ref Margins margins);

    /// <summary>
    /// Squares off the corners of the window with the given handle.
    /// </summary>
    /// <remarks>DWM requires a created window handle and exposes corner preferences.</remarks>
    /// <returns>True when DWM accepted the preference.</returns>
    internal static bool MakeSquare(nint handle)
    {
        if (!OperatingSystem.IsWindows() || handle == 0)
        {
            return false;
        }

        try
        {
            var preference = DoNotRound;
            return DwmSetWindowAttribute(handle, WindowCornerPreference, ref preference, sizeof(int)) == 0;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Asks the compositor for the standard window shadow.
    /// </summary>
    /// <remarks>
    /// Extending the frame one pixel into the client area restores the compositor shadow under
    /// custom chrome. The native window handle must already exist.
    /// </remarks>
    /// <returns>True when DWM accepted the call.</returns>
    internal static bool GiveShadow(nint handle)
    {
        if (!OperatingSystem.IsWindows() || handle == 0)
        {
            return false;
        }

        try
        {
            var margins = new Margins { Left = 1, Right = 1, Top = 1, Bottom = 1 };
            return DwmExtendFrameIntoClientArea(handle, ref margins) == 0;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }
}
