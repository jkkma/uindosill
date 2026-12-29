using System.Text;

namespace Parakeet.Core.Formatting;

/// <summary>How every text file this product writes is encoded: UTF-8, no byte order mark.</summary>
/// <remarks>
/// Named once and shared, because the encoding is a property of the output rather than of whichever
/// call happens to write it. <c>File.WriteAllText</c> with no encoding argument already writes UTF-8
/// without a mark, so a caller that says nothing is correct by default and a caller that spells the
/// encoding out as <c>Encoding.UTF8</c> — which emits one — is not. That difference is invisible: a
/// mark does not show in a diff, in a terminal, or in the string a formatter returns, and most
/// readers strip it silently, so the one format it breaks breaks alone and late.
/// <para>
/// RTTM is that format. Its first field is a record type, and NIST md-eval and pyannote both compare
/// it to the literal <c>SPEAKER</c>; behind a mark it matches nothing, and a reader whose tolerance
/// for unknown record types is a feature drops the first turn of the file and scores the rest
/// without a word. Hence <see cref="Utf8NoBom"/> at the writers rather than a default at each.
/// </para>
/// </remarks>
public static class TextOutput
{
    /// <summary>UTF-8 with no byte order mark.</summary>
    public static Encoding Utf8NoBom { get; } = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Writes beside the final name and moves into place, so a write that stops — cancelled, or
    /// the disk filling — leaves nothing under the final name.
    /// </summary>
    /// <remarks>
    /// Until 2026-08-22 the content went straight to the final name with a cancellable write, and a
    /// Ctrl-C mid-write left a truncated transcript that the Rename policy then treated as a finished
    /// one and wrote the next run beside.
    /// </remarks>
    public static async Task WriteAtomicallyAsync(string path, string content, bool overwrite, CancellationToken ct)
    {
        // The directory keeps the final move on one volume. A unique, exclusively created file
        // also keeps an unrelated output.txt.tmp (or another writer's staging file) intact.
        var staging = Path.Combine(Path.GetDirectoryName(path) ?? ".", $".uindosill-{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous,
        };
        if (overwrite && !OperatingSystem.IsWindows())
        {
            var existing = new FileInfo(path);
            if (existing.Exists && (existing.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0)
            {
                options.UnixCreateMode = existing.UnixFileMode;
            }
        }

        var ownsStaging = false;
        try
        {
            await using (var stream = new FileStream(staging, options))
            {
                ownsStaging = true;
                if (!OperatingSystem.IsWindows() && options.UnixCreateMode is { } existingMode)
                {
                    // Creation applied the process umask. Restore the exact mode before writing.
                    File.SetUnixFileMode(stream.SafeFileHandle, existingMode);
                }

                await using var writer = new StreamWriter(stream, Utf8NoBom, leaveOpen: true);
                await writer.WriteAsync(content.AsMemory(), ct).ConfigureAwait(false);
                await writer.FlushAsync(ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            File.Move(staging, path, overwrite);
        }
        catch
        {
            try
            {
                if (ownsStaging)
                {
                    File.Delete(staging);
                }
            }
            catch (IOException)
            {
                // The staging file is the only thing left behind, and only when the disk or the
                // directory is already refusing; the original failure is the one to report.
            }
            catch (UnauthorizedAccessException)
            {
                // As above.
            }

            throw;
        }
    }
}
