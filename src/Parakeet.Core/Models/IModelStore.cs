namespace Parakeet.Core.Models;

/// <summary>Where weights live on disk.</summary>
public interface IModelStore
{
    /// <summary>Directory holding the models. Created on demand, never inside the install directory.</summary>
    string RootDirectory { get; }

    /// <summary>
    /// Where this entry lives: the file for a single-file entry, the directory for a multi-file one.
    /// What an engine is pointed at either way.
    /// </summary>
    string PathFor(ModelDescriptor model);

    /// <summary>Where one file of an entry lives.</summary>
    string PathFor(ModelDescriptor model, ModelFile file);

    /// <summary>
    /// True when every file of the entry is on disk.
    /// </summary>
    /// <remarks>
    /// Presence, not integrity: this is called on every window refresh and hashing 350 MB to answer
    /// it would be a stall the user pays for repeatedly. Verification belongs to
    /// <see cref="ModelInstaller"/>, which does it once, at install, over the bytes it just wrote.
    /// For a multi-file entry the honest answer is nonetheless per file rather than per directory —
    /// an install only ever appears complete, so a directory missing a file means someone deleted
    /// one by hand, and reporting that as installed would send it to an engine that cannot load it.
    /// </remarks>
    bool IsInstalled(ModelDescriptor model);

    IReadOnlyList<InstalledModel> ListInstalled();

    /// <summary>
    /// The same, against a catalogue the caller names rather than the shipped one.
    /// </summary>
    /// <remarks>The supplied catalogue determines which files count as sideloaded.</remarks>
    IReadOnlyList<InstalledModel> ListInstalled(ModelCatalog catalog);

    /// <summary>
    /// Deletes the file, or the whole directory for a multi-file entry. Returns false when there
    /// was nothing to delete.
    /// </summary>
    bool Remove(ModelDescriptor model);

    /// <summary>
    /// Moves the files a multi-file entry declares out of the store root and into that entry's own
    /// directory, where the entry expects them. Returns how many moved, and zero when there was
    /// nothing in the root to move.
    /// </summary>
    /// <remarks>
    /// <para>Recover multi-file weights left in the store root by gathering them into the catalogue directory.</para>
    /// <para>
    /// It refuses rather than overwrites when the destination is occupied, because a file already
    /// under the entry's directory is that entry's install and this is not the path that replaces
    /// one. Nothing is deleted here either way: a refusal leaves both copies where they are, for
    /// somebody who can see both to decide between.
    /// </para>
    /// </remarks>
    int GatherIntoPlace(ModelDescriptor model);

    /// <summary>
    /// Deletes a weights file in the store root that no catalogue entry claims. Returns false when
    /// there was nothing to delete, and refuses anything that is not a bare file name directly in
    /// the root or that a catalogue entry does claim.
    /// </summary>
    /// <remarks>
    /// <para>Sideloaded files have no descriptor to pass to <see cref="Remove(ModelDescriptor)"/>.</para>
    /// <para>
    /// A catalogue-claimed name is refused rather than accepted as a shortcut, so that the two
    /// removal paths cannot come to disagree about what an entry consists of: a multi-file entry is
    /// a directory and its removal is the descriptor's business.
    /// </para>
    /// </remarks>
    bool RemoveSideloaded(string fileName);

    /// <summary>The same, against a catalogue the caller names. See <see cref="ListInstalled(ModelCatalog)"/>.</summary>
    bool RemoveSideloaded(string fileName, ModelCatalog catalog);

    /// <summary>
    /// Directories in the store root that no catalogue entry claims, with what each costs on disk.
    /// </summary>
    /// <remarks>
    /// <para>These directories have no current catalogue entry. Use the directory removal API for them.</para>
    /// <para>
    /// Staging directories are not reported. A <c>.part</c> is a download in progress or a resumable
    /// one interrupted, so listing it as a leftover would invite deleting the eight good files that
    /// a resume is about to skip.
    /// </para>
    /// </remarks>
    IReadOnlyList<SideloadedDirectory> ListSideloadedDirectories(ModelCatalog catalog);

    /// <summary>
    /// Deletes a directory in the store root that no catalogue entry claims, and everything in it.
    /// Returns false when there was nothing to delete or the name is not one this may touch.
    /// </summary>
    /// <remarks>
    /// Recursive, like <see cref="Remove(ModelDescriptor)"/> is for a multi-file entry, and for the
    /// same reason: whatever else is in there arrived with those weights. The guards are
    /// <see cref="RemoveSideloaded(string, ModelCatalog)"/>'s — a bare name, present, and claimed by
    /// nothing — plus a refusal of <c>.part</c>, because an interrupted download is not a leftover.
    /// </remarks>
    bool RemoveSideloadedDirectory(string directoryName, ModelCatalog catalog);
}

/// <summary>
/// Stores models under the user's local application data.
/// </summary>
/// <remarks>
/// Deliberately not the install directory: models there are destroyed by every update and
/// uninstall, and 670 MB re-downloaded on each patch is a product defect. Deliberately not a
/// hardcoded <c>%USERPROFILE%\.cache</c> either — that path ignores folder redirection and
/// roaming profiles, which is how managed Windows fleets are actually configured.
/// </remarks>
public sealed class LocalModelStore : IModelStore
{
    /// <summary>Environment variable that overrides the location, for portable installs and tests.</summary>
    public const string DirectoryEnvironmentVariable = "UINDOSILL_MODELS_DIR";

    /// <summary>File patterns recognised as top-level model weights.</summary>
    private static readonly string[] ModelExtensions = ["*.gguf", "*.onnx"];

    public LocalModelStore(string? rootDirectory = null)
    {
        RootDirectory = rootDirectory
            ?? Environment.GetEnvironmentVariable(DirectoryEnvironmentVariable)
            ?? DefaultRootDirectory();
    }

    public string RootDirectory { get; }

    /// <summary>
    /// <c>%LOCALAPPDATA%\Uindosill\models</c> on Windows, and the XDG equivalent elsewhere, always
    /// resolved through the platform API so redirected and roaming profiles keep working. The
    /// parent is <see cref="UserDataPaths.RootDirectory"/>, which the settings file shares.
    /// </summary>
    public static string DefaultRootDirectory() =>
        Path.Combine(UserDataPaths.RootDirectory(), "models");

    public string PathFor(ModelDescriptor model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return Path.Combine(RootDirectory, model.StorageName);
    }

    public string PathFor(ModelDescriptor model, ModelFile file)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(file);

        return model.IsMultiFile
            ? Path.Combine(RootDirectory, model.DirectoryName!, file.FileName)
            : Path.Combine(RootDirectory, file.FileName);
    }

    public bool IsInstalled(ModelDescriptor model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return model.Files.All(file => File.Exists(PathFor(model, file)));
    }

    public IReadOnlyList<InstalledModel> ListInstalled() => ListInstalled(ModelCatalog.Default);

    public IReadOnlyList<InstalledModel> ListInstalled(ModelCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        if (!Directory.Exists(RootDirectory))
        {
            return [];
        }

        var singleFileEntries = catalog.Models
            .Where(m => !m.IsMultiFile)
            .ToDictionary(m => m.StorageName, StringComparer.OrdinalIgnoreCase);
        var installed = new List<InstalledModel>();

        // Top-level GGUF and ONNX files are listed here. Catalogue directories are handled below.
        foreach (var path in AvailableEntries(() => ModelExtensions
            .SelectMany(extension => Directory.EnumerateFiles(RootDirectory, extension, SearchOption.TopDirectoryOnly))))
        {
            if (FileSize(path) is not { } size)
            {
                continue;
            }

            var name = Path.GetFileName(path);
            singleFileEntries.TryGetValue(name, out var descriptor);

            installed.Add(new InstalledModel
            {
                Id = descriptor?.Id ?? Path.GetFileNameWithoutExtension(name),
                Path = path,
                SizeBytes = size,
                Descriptor = descriptor,
            });
        }

        // Catalogue entries define which files make a model directory. Unclaimed directories
        // and staging directories are excluded from installed models.
        foreach (var model in catalog.Models.Where(m => m.IsMultiFile))
        {
            var directory = PathFor(model);
            if (!Directory.Exists(directory))
            {
                continue;
            }

            long size = 0;
            var complete = true;
            foreach (var file in model.Files)
            {
                if (FileSize(PathFor(model, file)) is not { } length)
                {
                    complete = false;
                    break;
                }

                size += length;
            }

            if (!complete) continue;

            installed.Add(new InstalledModel
            {
                Id = model.Id,
                Path = directory,
                SizeBytes = size,
                Descriptor = model,
            });
        }

        return [.. installed.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase)];
    }

    private static long? FileSize(string path)
    {
        // Exists and Length share one FileInfo snapshot. Never price a file using a
        // second lookup after it may have disappeared.
        var file = new FileInfo(path);
        return file.Exists ? file.Length : null;
    }

    private static IEnumerable<string> AvailableEntries(Func<IEnumerable<string>> enumerate)
    {
        var entries = new List<string>();
        try
        {
            entries.AddRange(enumerate());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A drive can disappear during enumeration. Preserve the entries already read.
        }

        return entries.OrderBy(path => path, StringComparer.OrdinalIgnoreCase);
    }

    public bool Remove(ModelDescriptor model)
    {
        var path = PathFor(model);

        if (model.IsMultiFile)
        {
            // The whole directory, not just the files the manifest lists. Whatever else is in there
            // arrived with this entry — an `ort_config.json` a future revision adds, say — and
            // leaving it behind would make the next install look partial and the disk usage a lie.
            if (!Directory.Exists(path))
            {
                return false;
            }

            Directory.Delete(path, recursive: true);
            return true;
        }

        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    /// <inheritdoc />
    public int GatherIntoPlace(ModelDescriptor model)
    {
        ArgumentNullException.ThrowIfNull(model);

        // A single-file entry already lives in the store root.
        if (!model.IsMultiFile)
        {
            return 0;
        }

        // Bare names only, matching the index that found this entry: a declared file carrying a
        // subpath belongs below the entry's directory and was never a candidate for the root.
        var candidates = model.Files
            .Where(file => !file.FileName.Contains('/', StringComparison.Ordinal))
            .Select(file => (
                Source: Path.Combine(RootDirectory, file.FileName),
                Destination: PathFor(model, file)))
            .Where(pair => File.Exists(pair.Source))
            .ToList();

        if (candidates.Count == 0)
        {
            return 0;
        }

        // Checked across the whole set before a single file moves, so a refusal leaves the folder
        // exactly as it was found rather than half-repaired.
        if (candidates.Any(pair => File.Exists(pair.Destination)))
        {
            return 0;
        }

        Directory.CreateDirectory(PathFor(model));

        foreach (var (source, destination) in candidates)
        {
            File.Move(source, destination);
        }

        return candidates.Count;
    }

    /// <summary>Suffix the installer assembles under, and the one shape here that is not a leftover.</summary>
    private const string StagingSuffix = ".part";

    /// <inheritdoc />
    public IReadOnlyList<SideloadedDirectory> ListSideloadedDirectories(ModelCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        if (!Directory.Exists(RootDirectory))
        {
            return [];
        }

        var claimed = catalog.Models
            .Where(model => model.IsMultiFile)
            .Select(model => model.StorageName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var found = new List<SideloadedDirectory>();
        foreach (var path in AvailableEntries(() => Directory.EnumerateDirectories(RootDirectory)))
        {
            var name = Path.GetFileName(path);

            if (claimed.Contains(name) || name.EndsWith(StagingSuffix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            long size;
            try
            {
                size = Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                    .Sum(file => new FileInfo(file).Length);
            }
            catch (IOException)
            {
                // A directory that changed under the walk is one this cannot price, and a panel
                // about disk usage that throws is worse than one that omits a row.
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            if (size > 0)
            {
                found.Add(new SideloadedDirectory { Name = name, SizeBytes = size });
            }
        }

        return found;
    }

    /// <inheritdoc />
    public bool RemoveSideloadedDirectory(string directoryName, ModelCatalog catalog)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryName);
        ArgumentNullException.ThrowIfNull(catalog);

        // A bare name and nothing else, on the same reasoning as the file path: this deletes, and
        // recursively, so the only safe reading of an unexpected shape is "not mine".
        if (directoryName is "." or ".."
            || !string.Equals(Path.GetFileName(directoryName), directoryName, StringComparison.Ordinal)
            || (OperatingSystem.IsWindows() && directoryName[^1] is '.' or ' '))
        {
            return false;
        }

        if (directoryName.EndsWith(StagingSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Claimed by an entry means it is that entry's to remove, through its descriptor.
        if (catalog.Models.Any(model =>
                model.IsMultiFile
                && string.Equals(model.StorageName, directoryName, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(RootDirectory));
        var path = Path.GetFullPath(Path.Combine(root, directoryName));
        if (!string.Equals(Path.GetDirectoryName(path), root, StringComparison.Ordinal) || !Directory.Exists(path))
        {
            return false;
        }

        Directory.Delete(path, recursive: true);
        return true;
    }

    /// <inheritdoc />
    public bool RemoveSideloaded(string fileName) => RemoveSideloaded(fileName, ModelCatalog.Default);

    /// <summary>
    /// As <see cref="RemoveSideloaded(string)"/>, against a catalogue the caller names.
    /// </summary>
    /// <remarks>
    /// The overload exists so a test can establish what "no entry claims this" means without
    /// depending on the shipped catalogue, which is a list that changes.
    /// </remarks>
    public bool RemoveSideloaded(string fileName, ModelCatalog catalog)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(catalog);

        // A bare name and nothing else. Anything carrying a separator — a relative walk out of the
        // root, an absolute path elsewhere on the disk — is refused rather than normalised, because
        // this method deletes and the only safe reading of an unexpected shape is "not mine".
        if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            return false;
        }

        // Only the two shapes the store enumerates. A stray .txt beside the weights is not this
        // method's to delete, and neither is a `.part` staging directory.
        if (!ModelExtensions.Any(extension =>
                fileName.EndsWith(extension.TrimStart('*'), StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        // Claimed by an entry means it is that entry's to remove, through its descriptor.
        if (catalog.Models.Any(model =>
                string.Equals(model.StorageName, fileName, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var path = Path.Combine(RootDirectory, fileName);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    public void EnsureDirectoryExists() => Directory.CreateDirectory(RootDirectory);
}
