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

    public static IReadOnlyList<ComputeBackend> BackendsPresentOnDisk()
    {
        var present = new List<ComputeBackend>();
        foreach (var backend in new[] { ComputeBackend.Cpu, ComputeBackend.Vulkan, ComputeBackend.Cuda })
        {
            var module = FileName("ggml-" + backend.ToString().ToLowerInvariant());
            if (Directories(backend, null).Any(dir => File.Exists(Path.Combine(dir, FileName(Library)))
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

    public static ComputeBackend PreferredBackendOnDisk() => PreferredBackend(BackendsPresentOnDisk());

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

    internal static Backend EnsureLoaded(ComputeBackend backend, string? directory, bool allowFallback)
    {
        lock (Gate)
        {
            var request = Request(backend);
            if (_library == 0)
            {
                var paths = Directories(backend, directory).Select(d => Path.Combine(d, FileName(Library))).ToArray();
                foreach (var path in paths)
                {
                    if (File.Exists(path) && TryLoad(path, out _library))
                    {
                        LoadedPath = path;
                        break;
                    }
                }

                if (_library == 0)
                {
                    throw new CohereException($"Could not load transcribe.cpp {ExpectedVersion} and its dependencies. " +
                        $"Run scripts/vendor-natives.ps1 (docs/NATIVE-BINARIES.md) or set {DirectoryEnvironmentVariable}. " +
                        $"Paths tried: {string.Join(", ", paths)}");
                }

                NativeLibrary.SetDllImportResolver(typeof(NativeMethods).Assembly,
                    (name, _, _) => name == Library ? _library : 0);
            }

            try
            {
                // transcribe.cpp fixes the allowed backend mask on the first registration.
                if (_registered is null)
                {
                    CheckAbi();
                    Initialise(Path.GetDirectoryName(LoadedPath!)!, request);
                    _registered = request;
                }
                else if (_registered != request && request != Backend.Cpu)
                {
                    throw new CohereException("Restart the application to change the speech recognition backend.");
                }

                if (transcribe_backend_available(request) != 0)
                {
                    return request;
                }

                if (allowFallback && transcribe_backend_available(Backend.Cpu) != 0)
                {
                    return Backend.Cpu;
                }

                throw new CohereException($"The {backend} backend is unavailable in {LoadedPath}. Check the modules and driver.");
            }
            catch (EntryPointNotFoundException ex)
            {
                throw new CohereException($"Expected transcribe.cpp {ExpectedVersion} at {LoadedPath}. {ex.Message}", ex);
            }
        }
    }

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
            if (File.Exists(plugin))
            {
                TryLoad(plugin, out preload);
            }
        }

        transcribe_backend_init_params_init(out var p);
        // Always register CPU. Avoid initialising an unrelated GPU driver even on a CPU-only run.
        p.Allowed = backend switch { Backend.Cuda => 1 | 8, Backend.Vulkan => 1 | 4, _ => 1 };
        p.Directory = Marshal.StringToCoTaskMemUTF8(directory);
        try
        {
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

        static void CheckSize(int which, int size)
        {
            if (transcribe_abi_struct_size(which) != (nuint)size)
            {
                throw new CohereException($"Incompatible transcribe.cpp ABI for structure {which} at {LoadedPath}.");
            }
        }
    }
}
