using System.Runtime.InteropServices;
using Parakeet.Core.Models;

namespace Parakeet.App.Services;

/// <summary>What the person uninstalling said about the downloaded files.</summary>
public enum UninstallChoice
{
    /// <summary>Nothing was asked, because there was nothing worth asking about.</summary>
    NothingToAsk,

    /// <summary>Keep the downloads. The shipped default, and what a reinstall wants.</summary>
    Keep,

    /// <summary>Remove them.</summary>
    Delete,
}

/// <summary>
/// Asks, during an uninstall, whether to remove the downloaded models and the bundles beside them.
/// </summary>
/// <remarks>The uninstaller runs this before Avalonia starts. The native dialog defaults to
/// keeping the files, and cleanup requires an explicit Yes.</remarks>
public static class UninstallPrompt
{
    private const uint MbYesNo = 0x00000004;
    private const uint MbIconQuestion = 0x00000020;
    private const uint MbDefaultButton2 = 0x00000100;
    private const uint MbTopMost = 0x00040000;
    private const uint MbSetForeground = 0x00010000;

    private const int IdYes = 6;

    /// <summary>
    /// Below this, the question is not worth asking: a few megabytes is not what somebody is on
    /// the Installed apps screen worrying about, and a dialog nobody needed is its own defect.
    /// </summary>
    public const long AskAboveBytes = 64L * 1024 * 1024;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);

    /// <summary>Asks about <paramref name="userDataRoot"/>, returning what to do with it.</summary>
    public static UninstallChoice Ask(string userDataRoot)
    {
        long bytes;
        try
        {
            var directory = new DirectoryInfo(userDataRoot);
            if (!directory.Exists)
            {
                return UninstallChoice.NothingToAsk;
            }

            bytes = MeasureOrZero(directory);
        }
        catch
        {
            return UninstallChoice.NothingToAsk;
        }

        if (bytes <= AskAboveBytes)
        {
            return UninstallChoice.NothingToAsk;
        }

        try
        {
            var answer = MessageBoxW(
                0,
                Message(bytes, userDataRoot),
                Caption,
                MbYesNo | MbIconQuestion | MbDefaultButton2 | MbTopMost | MbSetForeground);

            return answer == IdYes ? UninstallChoice.Delete : UninstallChoice.Keep;
        }
        catch (Exception exception) when (exception is DllNotFoundException
                                              or EntryPointNotFoundException
                                              or MarshalDirectiveException)
        {
            // No interactive desktop, or user32 unavailable. Keeping is the old behaviour.
            return UninstallChoice.Keep;
        }
    }

    /// <summary>
    /// The title bar, kept beside <see cref="Message"/> so that the two are read and changed
    /// together rather than drifting apart as a literal at the call site.
    /// </summary>
    /// <remarks>
    /// <c>MB_YESNO</c> cannot relabel its buttons, so the title, the body and the buttons all have
    /// to point the same way. A title asking whether to <i>keep</i> the files, over buttons where
    /// Yes deletes them, is an inverted control rather than a wording preference: the title is the
    /// line a reader skims, so it is the one that most has to agree with what the buttons do.
    /// </remarks>
    internal const string Caption = "Uindosill: delete your downloaded models?";

    /// <summary>
    /// The question. Written so the safe answer is the obvious one.
    /// </summary>
    internal static string Message(long bytes, string userDataRoot) =>
        $"Uindosill is being removed. Its downloaded models and runtimes are kept somewhere else, "
        + $"so they are still on this computer: {ByteSize.Describe(bytes)} in {userDataRoot}.\n\n"
        + "If you are reinstalling, or trying a different version, choose No. The files are reused "
        + "as they are and you will not download them again.\n\n"
        + "Choose Yes only if you are done with Uindosill and want the space back.\n\n"
        + "Delete them?";

    private static long MeasureOrZero(DirectoryInfo directory)
    {
        try
        {
            // Links are not followed: a redirected models directory is somebody's own arrangement
            // and its size is not this dialog's to quote, nor its contents this hook's to delete.
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return 0;
            }

            var total = 0L;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true,
            };
            foreach (var file in directory.EnumerateFiles("*", options))
            {
                try
                {
                    total += file.Length;
                }
                catch (IOException)
                {
                }
            }

            return total;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
