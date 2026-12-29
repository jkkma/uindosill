using System.Runtime.InteropServices;
using Parakeet.Core.Models;

namespace Parakeet.App.Services;

internal static class UninstallPrompt
{
    private const uint MbYesNo = 0x00000004;
    private const uint MbIconQuestion = 0x00000020;
    private const uint MbIconWarning = 0x00000030;
    private const uint MbDefaultButton2 = 0x00000100;
    private const uint MbTopMost = 0x00040000;
    private const uint MbSetForeground = 0x00010000;
    private const int IdYes = 6;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);

    internal static bool Ask(string caption, string message) => MessageBoxW(
        0, message, caption, MbYesNo | MbIconQuestion | MbDefaultButton2 | MbTopMost | MbSetForeground) == IdYes;

    internal static void Warn(string caption, string message) => MessageBoxW(
        0, message, caption, MbIconWarning | MbTopMost | MbSetForeground);

    internal static (string Caption, string Message) Downloads(long bytes, string root) =>
        ("Uindosill — delete known downloads?",
            $"Delete up to {ByteSize.Describe(bytes)} of matching model and runtime download files in:\n{root}\n\n"
            + "The command-line tool uses this folder too. Choose No to keep the files for the CLI or a reinstall.\n\n"
            + "Yes checks the downloads against their published checksums and removes matching files. This can take a few minutes. "
            + "Manually added files outside those catalogue paths, unpacked runtimes and unverified files stay in the folder.");

    internal static (string Caption, string Message) Preferences(string root) =>
        ("Uindosill — delete preferences?",
            $"Delete Uindosill preferences in:\n{root}\n\n"
            + "Yes resets choices such as the output folder and update settings. Output files stay where you saved them. "
            + "The saved Hugging Face token has its own choice. Choose No to keep preferences for a reinstall.");

    internal static (string Caption, string Message) Token(string root) =>
        ("Uindosill — remove the saved Hugging Face token?",
            $"Remove the Hugging Face token saved by Uindosill in:\n{root}\n\n"
            + "Yes removes any saved local copy. A token set in the environment or stored by another application remains available. "
            + "Choose No to keep the saved token.");

    internal static string Incomplete(string root) =>
        $"Some selected data remains in:\n{root}\n\n"
        + "The files may be open, inaccessible, changed, or unable to be verified. Close apps using the folder and review it before removing anything manually.";
}
