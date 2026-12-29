using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Parakeet.Core.Models;

namespace Parakeet.Engine.Python;

/// <summary>
/// Where the interpreter and the <c>uindosill_engines</c> package are, and what to say when they
/// are not there.
/// </summary>
/// <remarks>
/// <para>
/// The shipped answer is a Python bundled beside the application, so a user installs nothing and
/// no system Python is consulted, found, or blamed. Deliberately <b>not</b> PATH: picking up
/// whatever <c>python</c> happens to resolve to is how a working install turns into a support
/// thread about somebody's conda environment.
/// </para>
/// <para>
/// <b>Three places, in this order, and the order is the decision of 2026-08-21.</b> The installer
/// puts the bundle inside the desktop application's publish; the CLI ships as a zip with no
/// interpreter in it, and the bundle is a third download beside them both. So a bundle can be in
/// one of three places and this looks in all of them: <see cref="InterpreterVariable"/> first
/// because an explicit answer must win, then <c>&lt;app&gt;/python</c>, then <c>python</c> under
/// <see cref="UserDataPaths.RootDirectory"/> — which is where the downloaded bundle is meant to be
/// unpacked, and is already where the model weights live, so a user who has found one directory has
/// found both.
/// </para>
/// <para>
/// <see cref="InterpreterVariable"/> takes <b>either</b> a bundle directory or an interpreter file.
/// A directory answers both halves at once and is what a downloaded bundle is; a file is the
/// development case, where the interpreter is a venv's and the package root has to be named
/// separately with <see cref="PackagesVariable"/>. One variable rather than two because the thing a
/// user is pointing at is one thing, and because a shipping mechanism that is also the development
/// override is one mechanism to document and one to keep working.
/// </para>
/// <para>
/// Which of the three answered is carried on the result rather than inferred by the caller. A figure
/// taken against an unknown interpreter is a figure that cannot be reproduced, and until 2026-08-21
/// this type computed that fact and nothing read it.
/// </para>
/// </remarks>
public static class PythonRuntime
{
    /// <summary>
    /// A bundle directory, or the full path to an interpreter to use instead of the bundled one.
    /// </summary>
    public const string InterpreterVariable = "UINDOSILL_PYTHON";

    /// <summary>Directory containing the <c>uindosill_engines</c> package, if not beside the app.</summary>
    public const string PackagesVariable = "UINDOSILL_PYTHON_PACKAGES";

    /// <summary>The directory name a bundle takes, in every one of the three places.</summary>
    public const string BundleDirectoryName = "python";

    /// <summary>
    /// The archive the installer ships instead of a loose bundle, beside the application.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The bundle stopped being a directory in the package on 2026-09-07, and the reason is
    /// measured.</b> An rc.14 to rc.15 update — three C# files of settings-page wording — took
    /// 10m 05s on the maintainer's desktop, of which the download was 3 seconds. The rest was file
    /// count: the package carried 55,342 entries, 55,256 of them this bundle, and every one of them
    /// was written into the delta-rebuilt package, read back out, extracted into the install
    /// directory and then deleted from a temporary tree — 929,418 filesystem metadata operations in
    /// one sampled 8-second window, against zero bytes read or written. The 2.0 GB of CUDA and
    /// Vulkan natives beside it is 55 files and costs nothing measurable, which is the whole proof
    /// that this is a file-count problem and not a size one.
    /// </para>
    /// <para>
    /// So the bundle ships as one entry and is unpacked once, on the machine, into the user data
    /// directory — which is outside the install tree and therefore survives every subsequent
    /// update. <see cref="ArchiveManifestFileName"/> beside it names the identity of what is
    /// inside, so an update that does not change the bundle does not re-unpack it.
    /// </para>
    /// </remarks>
    public const string ArchiveFileName = "python-bundle.zip";

    /// <summary>
    /// The manifest beside <see cref="ArchiveFileName"/>, naming what the archive unpacks to.
    /// </summary>
    /// <remarks>
    /// Read at resolution time, so it has to be small and it has to be cheap: hashing the 1.5 GB
    /// archive on every launch to discover an identity that a 200-byte file can state is the
    /// obvious wrong answer. The manifest is written by the packaging script from the archive it
    /// just built, which is the only place both facts are known at once.
    /// </remarks>
    public const string ArchiveManifestFileName = "python-bundle.json";

    /// <summary>A directory of CUDA-built packages to put ahead of the bundle's own.</summary>
    public const string CudaPackVariable = "UINDOSILL_PYTHON_CUDA";

    /// <summary>The directory name the CUDA pack takes where it is not named by a variable.</summary>
    public const string CudaPackDirectoryName = "python-cuda";

    /// <summary>
    /// What a directory must contain to be a CUDA pack rather than an empty or half-unpacked one.
    /// </summary>
    /// <remarks>
    /// <b>The pack is an overlay, not a bundle</b>, so it cannot be recognised by an interpreter the
    /// way <see cref="BundleDirectoryName"/> is. Measured 2026-08-28 on this project's own pins, the
    /// entire difference between a CPU and a CUDA install of the bundle is three packages — `torch`
    /// at 2778 MB against 490 MB, `torchcodec` at 38 MB against 23 MB, and `torchaudio` at 9 MB
    /// against 2 MB — and on Windows there are no separate `nvidia_*` distributions at all, the CUDA
    /// libraries living inside `torch/lib`. So the pack is those three directories and their
    /// dist-info, put ahead of the bundle on <c>sys.path</c> by the host's isolated bootstrap,
    /// which shadows the CPU build without touching it: 2.8 GB rather than the 4 GB a second whole bundle would cost, and no change to
    /// the three-place resolution above.
    /// <para>
    /// `torch` alone is checked because it is the package that carries the CUDA libraries and the
    /// one whose absence makes the pack pointless; a pack missing one of the other two is a
    /// half-unpacked archive, which the digests on the download are the right place to catch.
    /// </para>
    /// </remarks>
    public static readonly string[] CudaPackMarker = ["torch", "__init__.py"];

    /// <summary>Which of the four places answered.</summary>
    public enum BundleSource
    {
        /// <summary>Named by <see cref="InterpreterVariable"/> or <see cref="PackagesVariable"/>.</summary>
        Environment,

        /// <summary>The bundle the installer puts beside the application.</summary>
        Application,

        /// <summary>
        /// The shipped archive, unpacked under <see cref="UserDataPaths.RootDirectory"/> into a
        /// directory named for the bundle's own identity.
        /// </summary>
        /// <remarks>
        /// This is what an installed copy resolves to from rc.16 on. It ranks with
        /// <see cref="Application"/> rather than with <see cref="UserData"/> because it *is* the
        /// application's own bundle — merely unpacked rather than shipped loose — and so must win
        /// over a hand-unpacked download that may be a different version.
        /// </remarks>
        Unpacked,

        /// <summary>A downloaded bundle unpacked under <see cref="UserDataPaths.RootDirectory"/>.</summary>
        UserData,
    }

    /// <summary>The interpreter, the package root, and which of the three places they came from.</summary>
    public sealed record Resolution
    {
        public required string Interpreter { get; init; }

        public required string PackageRoot { get; init; }

        /// <summary>Which of the three places answered.</summary>
        public required BundleSource Source { get; init; }

        /// <summary>True when either half came from an environment variable rather than a bundle.</summary>
        public bool Overridden => Source == BundleSource.Environment;

        /// <summary>True when the interpreter came from <see cref="InterpreterVariable"/>.</summary>
        public bool InterpreterOverridden { get; init; }

        /// <summary>True when the package root came from <see cref="PackagesVariable"/>.</summary>
        public bool PackagesOverridden { get; init; }

        /// <summary>
        /// A directory of CUDA-built packages to search before <see cref="PackageRoot"/>, or null
        /// where none is installed — which is every machine that has not downloaded one.
        /// </summary>
        /// <remarks>
        /// <b>Null is the shipped answer and not a failure.</b> The bundle pins the CPU torch build,
        /// so the diariser's <c>auto</c> elects the CPU on an installed copy; this is the one thing
        /// that changes that, and it is opt-in by download. Resolution never throws for its absence
        /// and never mentions it in the message when the bundle itself is missing, because a user
        /// without a bundle has a different problem and two problems in one message is neither.
        /// </remarks>
        public string? CudaPackRoot { get; init; }

        /// <summary>
        /// One phrase naming where this came from, for a run to report rather than a caller to guess.
        /// </summary>
        /// <remarks>
        /// Which half was overridden matters to the phrase: a run whose package root alone was named
        /// still ran the bundled interpreter, and saying it was "named by UINDOSILL_PYTHON" — a
        /// variable nobody set — would send whoever reads the report looking for the wrong thing.
        /// </remarks>
        public string SourceDescription => Source switch
        {
            BundleSource.Environment => (InterpreterOverridden, PackagesOverridden) switch
            {
                (true, true) => $"named by {InterpreterVariable} and {PackagesVariable}",
                (false, true) => $"bundled interpreter, with the package root named by {PackagesVariable}",
                _ => $"named by {InterpreterVariable}",
            },
            BundleSource.Application => "bundled beside the application",
            BundleSource.Unpacked => "shipped with the application, unpacked under " + UserDataPaths.DirectoryName,
            BundleSource.UserData => "downloaded, under " + UserDataPaths.DirectoryName,
            _ => "unknown",
        };
    }

    /// <summary>
    /// Resolves both halves, or reports why not. False is an answer rather than a failure.
    /// </summary>
    /// <remarks>
    /// The window needs this shape and the command line does not. A missing bundled Python is a
    /// reason to disable the speaker and English opt-ins <i>with the reason beside them</i> — the
    /// same treatment a model that has not been downloaded gets — and a checkbox cannot be drawn
    /// out of an exception. The command line meets the same situation as a command that fails, so
    /// it uses <see cref="Resolve"/> and gets the message thrown.
    /// </remarks>
    public static bool TryResolve(
        out Resolution? resolution,
        out string? reason,
        string? baseDirectory = null,
        string? userDataDirectory = null)
    {
        try
        {
            resolution = Resolve(baseDirectory, userDataDirectory);
            reason = null;
            return true;
        }
        catch (PythonSidecarException exception)
        {
            resolution = null;
            reason = exception.Message;
            return false;
        }
    }

    /// <summary>
    /// Resolves all three places, or throws with the reason. <paramref name="baseDirectory"/>
    /// defaults to the application's own directory and <paramref name="userDataDirectory"/> to
    /// <see cref="UserDataPaths.RootDirectory"/>.
    /// </summary>
    /// <remarks>
    /// Both are parameters rather than reads so that a test is not a question about the machine it
    /// runs on. A resolver that consults <c>%LOCALAPPDATA%</c> unconditionally passes or fails
    /// depending on whether the person running the suite happens to have downloaded a bundle, which
    /// is the one thing this project's tests are not allowed to depend on.
    /// </remarks>
    public static Resolution Resolve(string? baseDirectory = null, string? userDataDirectory = null)
    {
        baseDirectory ??= AppContext.BaseDirectory;

        // Resolved before the branch and carried onto whichever answer wins, because the pack is
        // orthogonal to which of the three places held the bundle: a developer pointing
        // UINDOSILL_PYTHON at a venv wants the pack found too, and a downloaded bundle and a
        // downloaded pack land in the same directory as each other.
        var cudaPack = ResolveCudaPack(baseDirectory, userDataDirectory);

        var interpreterOverride = Environment.GetEnvironmentVariable(InterpreterVariable);
        var packagesOverride = Environment.GetEnvironmentVariable(PackagesVariable);

        if (interpreterOverride is { Length: > 0 })
        {
            return FromEnvironment(interpreterOverride, packagesOverride, baseDirectory)
                with { CudaPackRoot = cudaPack };
        }

        return FromBundles(baseDirectory, userDataDirectory, cudaPack, packagesOverride);
    }

    /// <summary>
    /// Resolves the interpreter through the normal application, unpacked-archive and user-data
    /// order, optionally replacing only the package half from the environment.
    /// </summary>
    private static Resolution FromBundles(
        string baseDirectory,
        string? userDataDirectory,
        string? cudaPack,
        string? packagesOverride)
    {
        if (packagesOverride is { Length: > 0 } && !HasEngines(packagesOverride))
        {
            throw new PythonSidecarException(
                $"No 'uindosill_engines' package under {packagesOverride}, which {PackagesVariable} names.");
        }

        // Beside the application first, then this build's own archive unpacked into the user data
        // directory, then a downloaded bundle. All are checked before any is complained about, so
        // the message can name every place that was looked in rather than only the first — a user
        // who unpacked the download somewhere else needs to be told where it was expected, not told
        // again that the installer's copy is missing.
        var userDataRoot = userDataDirectory ?? UserDataPaths.RootDirectory();
        var applicationBundle = Path.Combine(baseDirectory, BundleDirectoryName);
        var unpackedBundle = UnpackedDirectory(baseDirectory, userDataRoot);
        var userDataBundle = Path.Combine(userDataRoot, BundleDirectoryName);

        var places = new List<(string Directory, BundleSource Source)>
        {
            (applicationBundle, BundleSource.Application),
        };

        // Only where this build actually ships an archive. Without a manifest there is no identity
        // to look under, and guessing one — taking whatever single directory happens to sit in the
        // user data folder — would let a stale unpack from a different build answer for this one.
        if (unpackedBundle is not null)
        {
            places.Add((unpackedBundle, BundleSource.Unpacked));
        }

        places.Add((userDataBundle, BundleSource.UserData));

        // A directory holding an interpreter but no package is half a bundle, and it is worth its
        // own message: an interrupted unzip and a missing download send a reader in different
        // directions. Collected rather than thrown from inside the loop, because a later place
        // may still hold a whole one.
        var halves = new List<string>();

        foreach (var (directory, source) in places)
        {
            var interpreter = Path.Combine(directory, ExecutableName);
            if (!File.Exists(interpreter))
            {
                continue;
            }

            if (packagesOverride is { Length: > 0 })
            {
                return new Resolution
                {
                    Interpreter = interpreter,
                    PackageRoot = packagesOverride,
                    Source = BundleSource.Environment,
                    PackagesOverridden = true,
                    CudaPackRoot = cudaPack,
                };
            }

            if (HasEngines(directory))
            {
                return new Resolution
                {
                    Interpreter = interpreter,
                    PackageRoot = directory,
                    Source = source,
                    CudaPackRoot = cudaPack,
                };
            }

            halves.Add(directory);
        }

        if (halves.Count > 0)
        {
            throw new PythonSidecarException(
                $"No 'uindosill_engines' package under {string.Join(" or ", halves)}, which holds " +
                $"{ExecutableName} and so is half a bundle rather than none. An interrupted unpack " +
                $"looks like this; so does a bundle assembled without its source. Set " +
                $"{PackagesVariable} if the package lives somewhere else.");
        }

        // An installed copy that ships the archive but has not unpacked it yet is a different
        // situation from a missing bundle, and it is the one a user is most likely to be in: the
        // unpack is lazy, so the first speaker or translation request on a fresh install arrives
        // here. Saying "not installed" would send them to a download they already have.
        if (FindArchive(baseDirectory) is not null)
        {
            throw new PythonSidecarException(
                "The bundled Python that speaker labelling and translation run in has not been " +
                "unpacked yet. Running either one unpacks it, which takes about half a minute and " +
                "happens once.");
        }

        throw new PythonSidecarException(
            (packagesOverride is { Length: > 0 }
                ? $"{PackagesVariable} names the package root {packagesOverride}, and the bundled interpreter is not at "
                : "The bundled Python is not at ") + applicationBundle + " or " + userDataBundle + ". " +
            "Speaker labelling and translation run in one, so neither is available until it is " +
            "there. The desktop installer carries a bundle and the command-line zip does not, so " +
            $"unpack the separate bundle download at the second path, or set {InterpreterVariable} " +
            "to a bundle directory, or to an interpreter with this project's requirements installed.");
    }

    /// <summary>
    /// What this build's shipped archive unpacks to, and the identity that says whether an unpacked
    /// copy is already the right one.
    /// </summary>
    /// <remarks>
    /// <see cref="Id"/> is the archive's SHA-256, computed once by the packaging script rather than
    /// by every launch. It names the unpacked directory, which is what makes an update that does
    /// not change the bundle cost nothing: rc.15 to rc.16 moved three C# files and left this
    /// identical, so the directory already on disk answers and no unpack happens.
    /// </remarks>
    public sealed record ArchiveManifest
    {
        /// <summary>The archive's SHA-256, lowercase hex. Also the unpacked directory's name.</summary>
        [JsonPropertyName("id")]
        public required string Id { get; init; }

        /// <summary>The archive's size on disk, checked before it is opened.</summary>
        [JsonPropertyName("archiveBytes")]
        public required long ArchiveBytes { get; init; }

        /// <summary>What the archive unpacks to, for a progress bar to total against.</summary>
        [JsonPropertyName("unpackedBytes")]
        public required long UnpackedBytes { get; init; }

        /// <summary>How many entries it carries, for the same reason.</summary>
        [JsonPropertyName("entries")]
        public required int Entries { get; init; }
    }

    /// <summary>
    /// Whether the sidecar can run — now, or after the shipped archive is unpacked on first use.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This exists because asking <see cref="TryResolve"/> was the wrong question, and rc.16
    /// shipped with the wrong answer.</b> The window disabled speaker labelling and translation
    /// whenever the resolver could not find a bundle, and on a fresh install of a build whose
    /// bundle is still an archive that is exactly the state — so both opt-ins were greyed out, and
    /// the unpack that would have fixed it only runs when one of them is used. Neither could ever
    /// happen. The command line was unaffected: it builds a sidecar rather than asking whether it
    /// could.
    /// </para>
    /// <para>
    /// So availability means "can this feature run", not "is it already unpacked". A build carrying
    /// the archive can run it; the first run pays about half a minute. What the window must not do
    /// is unpack from here — this is called while drawing a page, and
    /// <see cref="PythonBundleInstaller"/> writes 1.3 GB.
    /// </para>
    /// </remarks>
    public static bool CanRun(
        out string? reason,
        string? baseDirectory = null,
        string? userDataDirectory = null)
    {
        if (TryResolve(out _, out reason, baseDirectory, userDataDirectory))
        {
            return true;
        }

        if (CanSupplyInterpreterFromArchive() && FindArchive(baseDirectory) is not null)
        {
            // A fresh install still needs the manifest to name the unpacked interpreter.
            try
            {
                _ = ReadArchiveManifest(baseDirectory);
            }
            catch (PythonSidecarException exception)
            {
                reason = exception.Message;
                return false;
            }

            reason = null;
            return true;
        }

        return false;
    }

    internal static bool CanSupplyInterpreterFromArchive()
    {
        // Unpacking cannot repair an explicit bad interpreter or package override.
        var packages = Environment.GetEnvironmentVariable(PackagesVariable);
        return Environment.GetEnvironmentVariable(InterpreterVariable) is not { Length: > 0 }
            && (packages is not { Length: > 0 } || HasEngines(packages));
    }

    /// <summary>The shipped archive beside the application, or null where this build has none.</summary>
    /// <remarks>
    /// Null for a run from source, for the command-line zip, and for every build before rc.16.
    /// All three are ordinary and none of them is an error here: the bundle is simply somewhere
    /// else, and <see cref="Resolve"/> says so in the language of the place it looked.
    /// </remarks>
    public static string? FindArchive(string? baseDirectory = null)
    {
        var archive = Path.Combine(baseDirectory ?? AppContext.BaseDirectory, ArchiveFileName);
        return File.Exists(archive) ? archive : null;
    }

    /// <summary>
    /// The manifest beside the shipped archive, or null where either is absent or unreadable.
    /// </summary>
    /// <remarks>
    /// Unreadable is null rather than a throw because this is on the resolution path, and a build
    /// whose manifest is damaged still has three other places to find a bundle in. The unpack
    /// itself does throw on a bad manifest — see <see cref="PythonBundleInstaller"/> — because by
    /// then the manifest is the only thing that says what is being unpacked.
    /// </remarks>
    public static ArchiveManifest? TryReadArchiveManifest(string? baseDirectory = null)
    {
        var manifest = Path.Combine(
            baseDirectory ?? AppContext.BaseDirectory, ArchiveManifestFileName);

        if (!File.Exists(manifest))
        {
            return null;
        }

        try
        {
            return ReadArchiveManifest(baseDirectory);
        }
        catch (PythonSidecarException)
        {
            return null;
        }
    }

    /// <summary>
    /// The manifest, or a <see cref="PythonSidecarException"/> saying exactly what is wrong with it.
    /// </summary>
    /// <remarks>
    /// <b>The throwing twin exists because the silent one hid a real fault.</b> The packaging script
    /// wrote <c>unpackedBytes</c> as <c>1397504487.0</c> — PowerShell's <c>Measure-Object -Sum</c>
    /// returns a Double and <c>ConvertTo-Json</c> renders it with a decimal point —
    /// <c>System.Text.Json</c> refused it into a <see cref="long"/>, and
    /// <see cref="TryReadArchiveManifest"/> turned that into "no manifest", which on an installed
    /// copy is indistinguishable from a build that ships no archive at all. Found 2026-09-07 by
    /// deserialising a real packed manifest. The unpack path uses this one, so a manifest that
    /// cannot be read says why.
    /// </remarks>
    public static ArchiveManifest ReadArchiveManifest(string? baseDirectory = null)
    {
        var path = Path.Combine(
            baseDirectory ?? AppContext.BaseDirectory, ArchiveManifestFileName);

        if (!File.Exists(path))
        {
            throw new PythonSidecarException(
                $"{ArchiveFileName} is beside the application but {ArchiveManifestFileName} is not. " +
                "The manifest names the directory the archive unpacks to and is what the archive is " +
                "checked against, so the bundle cannot be unpacked without it. This is a packaging " +
                "fault rather than anything a user did.");
        }

        ArchiveManifest? read;
        try
        {
            read = JsonSerializer.Deserialize<ArchiveManifest>(File.ReadAllText(path));
        }
        catch (JsonException exception)
        {
            throw new PythonSidecarException(
                $"{ArchiveManifestFileName} could not be read: {exception.Message} A number rendered " +
                "with a decimal point is the way this has gone wrong before — the byte counts are " +
                "whole numbers and the reader takes them as such. This is a packaging fault.",
                exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PythonSidecarException(
                $"{ArchiveManifestFileName} could not be read: {exception.Message}", exception);
        }

        return read is not null && PythonBundleInstaller.IsUnpackedBundleName(read.Id)
            ? read
            : throw new PythonSidecarException(
                $"{ArchiveManifestFileName} has an invalid bundle id. Expected a 64-character lowercase SHA-256 digest.");
    }

    /// <summary>
    /// Where this build's archive unpacks to under the user data directory, or null where this
    /// build ships no archive.
    /// </summary>
    /// <remarks>
    /// Under <see cref="BundleDirectoryName"/> rather than beside it, so that the hand-unpacked
    /// download's contract — a whole bundle at <c>&lt;user data&gt;/python</c>, which is what the
    /// separate download's zip produces and what the CLI's install instruction says — keeps
    /// working unchanged. A directory named for a digest cannot collide with that bundle's own
    /// contents.
    /// </remarks>
    public static string? UnpackedDirectory(string? baseDirectory = null, string? userDataDirectory = null)
    {
        if (TryReadArchiveManifest(baseDirectory) is not { } manifest)
        {
            return null;
        }

        return Path.Combine(
            userDataDirectory ?? UserDataPaths.RootDirectory(), BundleDirectoryName, manifest.Id);
    }

    /// <summary>
    /// The environment's answer, where <see cref="InterpreterVariable"/> may name a bundle
    /// directory or an interpreter file.
    /// </summary>
    /// <remarks>
    /// A directory is the downloaded bundle and answers both halves. A file is the development case
    /// and answers only one: the package root then falls back to <see cref="PackagesVariable"/> and
    /// finally to the application's own bundle, which is the behaviour that existed before a
    /// directory was accepted and is what a venv interpreter with the repository's <c>python/</c>
    /// directory relies on.
    /// </remarks>
    private static Resolution FromEnvironment(
        string interpreterOverride, string? packagesOverride, string baseDirectory)
    {
        string interpreter;
        string packageRoot;

        if (Directory.Exists(interpreterOverride))
        {
            // The directory form: a bundle, answering both halves unless the package root is named.
            interpreter = Path.Combine(interpreterOverride, ExecutableName);
            packageRoot = packagesOverride is { Length: > 0 } ? packagesOverride : interpreterOverride;

            if (!File.Exists(interpreter))
            {
                throw new PythonSidecarException(
                    $"{InterpreterVariable} names the directory {interpreterOverride}, which is read " +
                    $"as a bundle: but there is no {ExecutableName} in it. A bundle holds the " +
                    "interpreter at its root; point the variable at an interpreter file instead if " +
                    "that is what it is.");
            }

            if (!HasEngines(packageRoot))
            {
                throw new PythonSidecarException(packagesOverride is { Length: > 0 }
                    ? $"No 'uindosill_engines' package under {packageRoot}, which {PackagesVariable} names."
                    : $"No 'uindosill_engines' package under {packageRoot}, the bundle directory " +
                      $"{InterpreterVariable} names; set {PackagesVariable} if it lives somewhere else.");
            }
        }
        else
        {
            // The file form. The interpreter is named outright; the package root is named too, or
            // is beside the interpreter — the repository's `python/` next to a venv's interpreter,
            // the development case — or is the application's own bundle, in that order. Until
            // 2026-08-22 the middle one was not tried, and the message then blamed a directory the
            // interpreter was never "pointed at".
            interpreter = interpreterOverride;
            if (!File.Exists(interpreter))
            {
                throw new PythonSidecarException(
                    $"{InterpreterVariable} points at {interpreter}, which is neither a file nor a " +
                    "directory holding one.");
            }

            var beside = Path.GetDirectoryName(interpreter) ?? baseDirectory;
            packageRoot = packagesOverride is { Length: > 0 } ? packagesOverride
                : HasEngines(beside) ? beside
                : Path.Combine(baseDirectory, BundleDirectoryName);

            if (!HasEngines(packageRoot))
            {
                throw new PythonSidecarException(packagesOverride is { Length: > 0 }
                    ? $"No 'uindosill_engines' package under {packageRoot}, which {PackagesVariable} names."
                    : $"No 'uindosill_engines' package beside {interpreter} or under {packageRoot}; set " +
                      $"{PackagesVariable} to the directory that holds it.");
            }
        }
        return new Resolution
        {
            Interpreter = interpreter,
            PackageRoot = packageRoot,
            Source = BundleSource.Environment,
            InterpreterOverridden = true,
            PackagesOverridden = packagesOverride is { Length: > 0 },
        };
    }

    private static bool HasEngines(string packageRoot) =>
        Directory.Exists(Path.Combine(packageRoot, "uindosill_engines"));

    /// <summary>
    /// The CUDA pack directory, or null where none is installed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Two places and a variable, mirroring the bundle's three</b> — <see cref="CudaPackVariable"/>
    /// first so an explicit answer wins, then <c>&lt;user data&gt;/python-cuda</c>, then
    /// <c>&lt;app&gt;/python-cuda</c>. The user-data copy is checked <i>before</i> the application's,
    /// which is the opposite of the bundle's order and deliberate: the pack cannot ship inside the
    /// installer — the win-cuda channel's Setup.exe was measured at 1,976,256,205 bytes against
    /// GitHub's 2 GiB asset limit, with the pack 2.8 GB on its own — so an <c>&lt;app&gt;/python-cuda</c>
    /// can only be something a user or a build put there by hand, and a download must not be shadowed
    /// by it.
    /// </para>
    /// <para>
    /// <b>A directory that exists but does not hold a torch that can import is ignored rather than
    /// reported</b> — no marker at all, or the marker over a gutted <c>torch/lib</c> (see
    /// <see cref="IsCudaPackHealthy"/>). The pack is an accelerator for something that already
    /// works; the honest failure for a broken one is a diariser that runs on the CPU, and until
    /// 2026-08-29 that sentence was only true of the first shape — a half-deleted pack still won
    /// the resolution, sat in front of the bundle, and turned both opt-ins into tracebacks.
    /// A user who downloaded a pack and is not getting CUDA is told by the run's own provenance —
    /// the elected device is reported — rather than by a resolver that has to guess whether the
    /// directory was meant to be a pack at all.
    /// </para>
    /// </remarks>
    private static string? ResolveCudaPack(string baseDirectory, string? userDataDirectory)
    {
        var named = Environment.GetEnvironmentVariable(CudaPackVariable);
        var candidates = named is { Length: > 0 }
            ? [named]
            : new[]
            {
                Path.Combine(userDataDirectory ?? UserDataPaths.RootDirectory(), CudaPackDirectoryName),
                Path.Combine(baseDirectory, CudaPackDirectoryName),
            };

        return candidates.FirstOrDefault(IsCudaPackHealthy);
    }

    /// <summary>Whether a directory holds the package whose absence makes a pack pointless.</summary>
    public static bool IsCudaPack(string directory) =>
        Directory.Exists(directory)
        && File.Exists(Path.Combine([directory, .. CudaPackMarker]));

    /// <summary>
    /// Whether a directory holds a pack that can plausibly import: the marker, and a
    /// <c>torch/lib</c> with something in it.
    /// </summary>
    /// <remarks>
    /// The marker alone survives damage the pack does not — an interrupted delete that took the
    /// native libraries and stopped, a quarantined DLL — and a tree in that state used to pass
    /// <see cref="IsCudaPack"/> forever: it went in front of the bundle on <c>PYTHONPATH</c>,
    /// <c>import torch</c> failed in the sidecar, both opt-ins died with a traceback, and the
    /// installer's already-installed answer left no way back short of deleting the directory by
    /// hand. <c>torch/lib</c> is where every native library of a Windows torch build lives, so
    /// its emptiness is the cheapest honest signal of that damage; per-file digests belong to the
    /// download, which cannot vouch for a directory damaged after it.
    /// </remarks>
    public static bool IsCudaPackHealthy(string directory)
    {
        if (!IsCudaPack(directory))
        {
            return false;
        }

        var lib = Path.Combine(directory, "torch", "lib");
        try
        {
            return Directory.Exists(lib) && Directory.EnumerateFileSystemEntries(lib).Any();
        }
        catch (IOException)
        {
            // A lib that exists but cannot be listed — an ACL the same intervention that guts
            // packs can leave, a directory pending deletion, a drive that vanished between the
            // two calls — is an unhealthy pack. Resolution promises never to throw (a checkbox
            // cannot be drawn out of an exception), and this probe runs inside it and inside a
            // GUI binding getter, so the answer is false, not a stack.
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Where the interpreter sits inside a bundle, which is platform-shaped and not a file name.
    /// </summary>
    /// <remarks>
    /// Public since 2026-09-07 for <see cref="PythonBundleInstaller"/>, which has to decide whether
    /// a tree it has just unpacked is a bundle before it moves it into place. That is the same
    /// question <see cref="Resolve"/> asks, and it must be asked with the same answer — a second
    /// literal <c>python.exe</c> in the installer would be right on Windows and quietly wrong
    /// everywhere else.
    /// </remarks>
    public static string ExecutableName =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "python.exe" : "bin/python3";
}

/// <summary>
/// A failure of the sidecar itself — it could not be started, it died, or it broke the protocol.
/// </summary>
/// <remarks>
/// Distinct from a failure the sidecar <i>reported</i>, which arrives as an error message and
/// becomes an ordinary exception about that file. The difference is what a batch does next: a file
/// that could not be read is one file, and a dead interpreter is every remaining file.
/// </remarks>
public sealed class PythonSidecarException : Exception
{
    public PythonSidecarException(string message) : base(message)
    {
    }

    public PythonSidecarException(string message, Exception inner) : base(message, inner)
    {
    }
}
