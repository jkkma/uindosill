using System.Runtime.InteropServices;

namespace Parakeet.Engine.Cohere.Interop;

// include/transcribe.h at v0.6.0. Each _init writes a full native struct, so the loader
// checks sizes before the first call. Native bool is one byte. All returned strings are borrowed.
internal static unsafe partial class NativeMethods
{
    internal const string Library = "transcribe";
    internal const string ExpectedVersion = "0.6.0";
    internal const int OutOfMemory = 7;
    internal const int BackendFailure = 8;

    [UnmanagedCallersOnly]
    internal static byte ShouldAbort(nint state) =>
        GCHandle.FromIntPtr(state).Target is CancellationToken { IsCancellationRequested: true } ? (byte)1 : (byte)0;

    internal enum Backend { Cpu = 1, Vulkan = 3, Cuda = 5 }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BackendParams
    {
        internal ulong Size;
        internal nint Directory;
        internal uint Allowed;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LoadParams
    {
        internal ulong Size;
        internal Backend Backend;
        internal nint Device;
        internal byte NoMmap, MetadataOnly;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SessionParams
    {
        internal ulong Size;
        internal int Threads, KvType, Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RunParams
    {
        internal ulong Size;
        internal int Task, Timestamps, Punctuation, Normalisation, Diarise;
        internal nint Language, TargetLanguage;
        internal byte KeepSpecialTags;
        internal nint Family;
        internal int Drafts;
        internal nint Vocabulary;
        internal int VocabularyCount;
        internal nint Prompt, Prefix;
        internal int TranscriptStyle;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Word
    {
        internal ulong Size;
        internal long StartMs, EndMs;
        internal int Segment, FirstToken, Tokens;
        internal nint Text;
    }

    [LibraryImport(Library)] internal static partial nint transcribe_version();
    [LibraryImport(Library)] internal static partial nuint transcribe_abi_struct_size(int which);
    [LibraryImport(Library)] internal static partial nint transcribe_status_string(int status);

    [LibraryImport(Library)] internal static partial void transcribe_backend_init_params_init(out BackendParams p);
    [LibraryImport(Library)] internal static partial int transcribe_init_backends_ex(in BackendParams p);
    [LibraryImport(Library)] internal static partial byte transcribe_backend_available(Backend backend);

    [LibraryImport(Library)] internal static partial void transcribe_model_load_params_init(out LoadParams p);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int transcribe_model_load_file(string path, in LoadParams p, out ModelHandle model);
    [LibraryImport(Library)] internal static partial nint transcribe_model_arch_string(ModelHandle model);
    [LibraryImport(Library)] internal static partial nint transcribe_model_backend(ModelHandle model);
    [LibraryImport(Library)] internal static partial void transcribe_model_free(nint model);

    [LibraryImport(Library)] internal static partial void transcribe_session_params_init(out SessionParams p);
    [LibraryImport(Library)] internal static partial int transcribe_session_init(ModelHandle model, in SessionParams p, out nint session);
    [LibraryImport(Library)] internal static partial void transcribe_session_free(nint session);
    [LibraryImport(Library)] internal static partial void transcribe_set_abort_callback(
        nint session, delegate* unmanaged<nint, byte> callback, nint state);

    [LibraryImport(Library)] internal static partial void transcribe_run_params_init(out RunParams p);
    [LibraryImport(Library)] internal static partial int transcribe_run_batch(
        nint session, float** samples, int* lengths, int count, in RunParams p);
    [LibraryImport(Library)] internal static partial int transcribe_batch_n_results(nint session);
    [LibraryImport(Library)] internal static partial int transcribe_batch_status(nint session, int index);
    [LibraryImport(Library)] internal static partial nint transcribe_batch_full_text(nint session, int index);
    [LibraryImport(Library)] internal static partial int transcribe_batch_n_words(nint session, int index);
    [LibraryImport(Library)] internal static partial void transcribe_word_init(out Word word);
    [LibraryImport(Library)] internal static partial int transcribe_batch_get_word(nint session, int index, int wordIndex, ref Word word);

    internal static ModelHandle OpenModel(string path, Backend backend, string operationSuffix,
        string engine = "Cohere Transcribe 2")
    {
        transcribe_model_load_params_init(out var parameters);
        parameters.Backend = backend;
        var status = transcribe_model_load_file(path, parameters, out var model);
        if (status != 0)
        {
            model.Dispose();
            Check(status, $"load '{path}'{operationSuffix} on {backend}", engine);
        }

        return model;
    }

    internal static void Check(int status, string operation, string engine = "Cohere Transcribe 2")
    {
        if (status != 0)
        {
            var detail = Marshal.PtrToStringUTF8(transcribe_status_string(status));
            throw new CohereException($"{engine} could not {operation}: {detail} ({status}).", status);
        }
    }
}

// A session borrows the model. Keep both under one owner so even finalisation frees them in order.
// Calls including disposal are serialised by the engine. Thread count is a session setting.
internal sealed class ModelHandle : SafeHandle
{
    private nint _session;
    private int _threads;

    public ModelHandle() : base(0, ownsHandle: true) { }
    public override bool IsInvalid => handle == 0;

    internal nint Session(int threads)
    {
        if (_session == 0 || _threads != threads)
        {
            NativeMethods.transcribe_session_params_init(out var parameters);
            parameters.Threads = threads;
            NativeMethods.Check(NativeMethods.transcribe_session_init(this, parameters, out var session), "create a session");
            NativeMethods.transcribe_session_free(_session);
            _session = session;
            _threads = threads;
        }

        return _session;
    }

    protected override bool ReleaseHandle()
    {
        NativeMethods.transcribe_session_free(_session);
        NativeMethods.transcribe_model_free(handle);
        return true;
    }
}
