using System.Runtime.InteropServices;
using Parakeet.Core.Transcription;
using static Parakeet.Engine.Cohere.Interop.NativeMethods;

namespace Parakeet.Engine.Cohere.Interop;

/// <summary>Loads one transcribe.cpp release and its ggml modules. Registration is process-wide.</summary>
public static class TranscribeNativeLibrary
{
    public const string DirectoryEnvironmentVariable = "UINDOSILL_TRANSCRIBE_NATIVE_DIR";
    private static readonly Lock Gate = new();
    private static nint _library;
    private static Backend? _registered;

    public static string? LoadedPath { get; private set; }

    private static string FileName(string name) => OperatingSystem.IsWindows() ? name + ".dll"
        : OperatingSystem.IsMacOS() ? $"lib{name}.dylib" : $"lib{name}.so";

    internal static IEnumerable<string> Directories(ComputeBackend requested, string? directory)
    {
        var root = directory ?? Environment.GetEnvironmentVariable(DirectoryEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(root))
        {
            // An explicit directory is the unpacked upstream archive, including its modules.
            yield return Path.GetFullPath(root);
            yield break;
        }

        var rid = OperatingSystem.IsWindows() ? "win-x64" : RuntimeInformation.RuntimeIdentifier;
        var native = Path.Combine(AppContext.BaseDirectory, "native", rid);
        if (requested == ComputeBackend.Cuda)
        {
            yield return Path.Combine(native, "asr-cuda");
        }

        yield return Path.Combine(native, "asr");
    }

    public static IReadOnlyList<ComputeBackend> BackendsPresentOnDisk() => BackendsPresentOnDisk(null);

    private static IReadOnlyList<ComputeBackend> BackendsPresentOnDisk(string? directory)
    {
        var present = new List<ComputeBackend>();
        foreach (var backend in new[] { ComputeBackend.Cpu, ComputeBackend.Vulkan, ComputeBackend.Cuda })
        {
            var module = FileName("ggml-" + backend.ToString().ToLowerInvariant());
            if (Directories(backend, directory).Any(dir => File.Exists(Path.Combine(dir, FileName(Library)))
                && (backend == ComputeBackend.Cpu || File.Exists(Path.Combine(dir, module)))))
            {
                present.Add(backend);
            }
        }

        return present;
    }

    public static ComputeBackend PreferredBackend(IReadOnlyList<ComputeBackend> present) =>
        present.Contains(ComputeBackend.Cuda) ? ComputeBackend.Cuda :
        present.Contains(ComputeBackend.Vulkan) || present.Count == 0 ? ComputeBackend.Vulkan : ComputeBackend.Cpu;

    public static ComputeBackend PreferredBackendOnDisk(string? directory = null) =>
        PreferredBackend(BackendsPresentOnDisk(directory));

    internal static Backend Request(ComputeBackend backend) => backend switch
    {
        ComputeBackend.Cpu => Backend.Cpu,
        ComputeBackend.Vulkan => Backend.Vulkan,
        ComputeBackend.Cuda => Backend.Cuda,
        _ => throw new ArgumentOutOfRangeException(nameof(backend)),
    };

    // Used by doctor in a fresh child per backend. A working CPU fallback cannot pass a GPU probe.
    public static string Probe(ComputeBackend backend, string? directory)
    {
        EnsureLoaded(backend, directory, allowFallback: false);
        return $"transcribe.cpp {ExpectedVersion} from {LoadedPath}";
    }

    internal static Backend EnsureLoaded(
        ComputeBackend backend, string? directory, bool allowFallback, Action? beforeVulkanRegistration = null,
        ComputeBackend? registrationBackend = null)
    {
        var registrationBackendToLoad = SelectRegistrationBackend(backend, registrationBackend);
        lock (Gate)
        {
            var request = Request(backend);
            if (_library == 0)
            {
                var paths = Directories(registrationBackendToLoad, directory)
                    .Select(d => Path.Combine(d, FileName(Library))).ToArray();
                string? unavailablePath = null;
                foreach (var path in paths)
                {
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    // A strict request must leave the process free to choose another backend.
                    // A known standard package has no CUDA module and cannot satisfy strict CUDA.
                    if (!allowFallback && RegistrationBackend(request, Path.GetDirectoryName(path)!) != request)
                    {
                        unavailablePath = path;
                        continue;
                    }

                    if (TryLoad(path, out _library))
                    {
                        LoadedPath = path;
                        break;
                    }
                }

                if (_library == 0)
                {
                    if (unavailablePath is not null)
                    {
                        throw Unavailable(backend, unavailablePath);
                    }

                    throw new CohereException($"Could not load transcribe.cpp {ExpectedVersion} and its dependencies. " +
                        $"Run scripts/vendor-natives.ps1 (docs/NATIVE-BINARIES.md) or set {DirectoryEnvironmentVariable}. " +
                        $"Paths tried: {string.Join(", ", paths)}");
                }

                NativeLibrary.SetDllImportResolver(typeof(NativeMethods).Assembly,
                    (name, _, _) => name == Library ? _library : 0);
            }

            try
            {
                var backendDirectory = Path.GetDirectoryName(LoadedPath!)!;
                var registration = RegistrationBackend(Request(registrationBackendToLoad), backendDirectory);
                if (request != Backend.Cpu && !allowFallback && registration != request)
                {
                    throw Unavailable(backend, LoadedPath!);
                }

                // transcribe.cpp fixes the allowed backend mask on the first registration.
                if (_registered is null)
                {
                    CheckAbi();
                    if (registration == Backend.Vulkan)
                    {
                        beforeVulkanRegistration?.Invoke();
                    }

                    Initialise(backendDirectory, registration);
                    _registered = registration;
                }
                else if (_registered != registration && request != Backend.Cpu)
                {
                    throw new CohereException(
                        $"transcribe.cpp already registered {_registered} in this process. Restart to use {backend}, " +
                        "or choose CPU for one workload and use the same GPU backend for both.");
                }

                if (transcribe_backend_available(request) != 0)
                {
                    return request;
                }

                if (allowFallback && transcribe_backend_available(Backend.Cpu) != 0)
                {
                    return Backend.Cpu;
                }

                throw Unavailable(backend, LoadedPath!);
            }
            catch (EntryPointNotFoundException ex)
            {
                throw new CohereException($"Expected transcribe.cpp {ExpectedVersion} at {LoadedPath}. {ex.Message}", ex);
            }
        }
    }

    internal static ComputeBackend SelectRegistrationBackend(ComputeBackend backend, ComputeBackend? companion)
    {
        if (backend == ComputeBackend.Cpu)
        {
            return companion ?? ComputeBackend.Cpu;
        }
        if (companion is { } other && other != ComputeBackend.Cpu && other != backend)
        {
            throw new CohereException(
                $"transcribe.cpp cannot use both {backend} and {other} from the separate GPU packages in one process. " +
                "Choose CPU for one workload or use the same GPU backend for both.");
        }
        return backend;
    }

    internal static ComputeBackend AutoDiarisationBackend(string? directory, ComputeBackend? companion)
    {
        lock (Gate)
        {
            if (companion is ComputeBackend.Cpu or ComputeBackend.Cuda || _registered is Backend.Cpu or Backend.Cuda)
            {
                return ComputeBackend.Cpu;
            }
            if (_registered == Backend.Vulkan || companion == ComputeBackend.Vulkan ||
                BackendsPresentOnDisk(directory).Contains(ComputeBackend.Vulkan))
            {
                return ComputeBackend.Vulkan;
            }
            return ComputeBackend.Cpu;
        }
    }

    private static CohereException Unavailable(ComputeBackend backend, string path) =>
        new($"The {backend} backend is unavailable in {path}. Check the modules and driver.");

    internal static Backend RegistrationBackend(Backend request, string directory) =>
        // A CUDA request can land in the standard dynamic package. Keep its Vulkan module
        // registered for later use. The current request still resolves to CPU if CUDA is absent.
        request == Backend.Cuda
            && File.Exists(Path.Combine(directory, FileName("ggml-vulkan")))
            && !File.Exists(Path.Combine(directory, FileName("ggml-cuda")))
                ? Backend.Vulkan
                : request;

    private static bool TryLoad(string path, out nint handle) =>
        NativeLibrary.TryLoad(path, typeof(NativeMethods).Assembly,
            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32, out handle);

    private static unsafe void Initialise(string directory, Backend backend)
    {
        // ggml uses LoadLibraryW on its plugins. Load the CUDA module with sibling dependency
        // search first so Windows finds the private runtime without changing the process PATH.
        nint preload = 0;
        if (OperatingSystem.IsWindows() && backend == Backend.Cuda)
        {
            var plugin = Path.Combine(directory, "ggml-cuda.dll");
            if (File.Exists(plugin) && !TryLoad(plugin, out preload))
            {
                System.Diagnostics.Trace.TraceWarning(
                    $"Could not preload {plugin} with its sibling dependencies. Continuing with ggml's loader.");
            }
        }

        transcribe_backend_init_params_init(out var p);
        // Always register CPU. Avoid initialising an unrelated GPU driver even on a CPU-only run.
        p.Allowed = backend switch { Backend.Cuda => 1 | 8, Backend.Vulkan => 1 | 4, _ => 1 };
        p.Directory = Marshal.StringToCoTaskMemUTF8(directory);
        try
        {
            // CPU is already allowed. When initialization itself fails, the upstream mask is
            // still fixed and the failure does not describe a recoverable GPU model load.
            Check(transcribe_init_backends_ex(p), $"initialise {backend} modules in '{directory}'");
        }
        finally
        {
            Marshal.FreeCoTaskMem(p.Directory);
            if (preload != 0) NativeLibrary.Free(preload);
        }
    }

    private static unsafe void CheckAbi()
    {
        var actual = Marshal.PtrToStringUTF8(transcribe_version());
        if (actual != ExpectedVersion)
        {
            throw new CohereException($"Expected transcribe.cpp {ExpectedVersion}, found {actual} at {LoadedPath}.");
        }

        CheckSize(0, sizeof(LoadParams));
        CheckSize(1, sizeof(SessionParams));
        CheckSize(2, sizeof(RunParams));
        CheckSize(7, sizeof(Word));
        CheckSize(15, sizeof(BackendParams));
    }

    internal static unsafe void CheckDiarizeAbi()
    {
        CheckSize(13, sizeof(DeviceInfo));
        CheckSize(14, sizeof(SpeakerSegment));
        CheckSize(16, sizeof(DiarizeInfo));
        CheckSize(17, sizeof(DiarizeSessionParams));
    }

    private static void CheckSize(int which, int size)
    {
        if (transcribe_abi_struct_size(which) != (nuint)size)
        {
            throw new CohereException($"Incompatible transcribe.cpp ABI for structure {which} at {LoadedPath}.");
        }
    }
}
