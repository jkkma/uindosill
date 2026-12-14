using System.Runtime.InteropServices;

namespace Parakeet.Engine.Cohere.Interop;

internal static unsafe partial class NativeMethods
{
    // include/transcribe/diarize.h and include/transcribe.h at v0.6.0.
    [StructLayout(LayoutKind.Sequential)]
    internal struct DiarizeInfo
    {
        internal ulong Size;
        internal int SampleRate;
        internal int MaxSpeakers;
        internal byte SupportsStreaming;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DiarizeSessionParams
    {
        internal ulong Size;
        internal int Threads;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SpeakerSegment
    {
        internal ulong Size;
        internal long StartMs;
        internal long EndMs;
        internal int SpeakerId;
        internal float Confidence;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DeviceInfo
    {
        internal ulong Size;
        internal nint Name;
        internal nint Description;
        internal nint Kind;
        internal nint DeviceId;
        internal ulong MemoryTotal;
        internal ulong MemoryFree;
        internal int DeviceType;
        internal nint DeviceUuid;
    }

    [LibraryImport(Library)] internal static partial nint transcribe_model_device(ModelHandle model);
    [LibraryImport(Library)] internal static partial void transcribe_device_info_init(out DeviceInfo info);
    [LibraryImport(Library)] internal static partial int transcribe_device_get_info(nint device, ref DeviceInfo info);

    [LibraryImport(Library)] internal static partial void transcribe_diarize_info_init(out DiarizeInfo info);
    [LibraryImport(Library)] internal static partial int transcribe_diarize_get_info(ModelHandle model, ref DiarizeInfo info);
    [LibraryImport(Library)] internal static partial void transcribe_diarize_session_params_init(out DiarizeSessionParams p);
    [LibraryImport(Library)] internal static partial int transcribe_diarize_session_init(
        ModelHandle model, in DiarizeSessionParams p, out nint session);
    [LibraryImport(Library)] internal static partial void transcribe_diarize_session_free(nint session);
    [LibraryImport(Library)] internal static partial void transcribe_diarize_set_abort_callback(
        nint session, delegate* unmanaged<nint, byte> callback, nint state);

    [LibraryImport(Library)] internal static partial int transcribe_diarize_stream_begin(nint session, nint parameters);
    [LibraryImport(Library)] internal static partial int transcribe_diarize_stream_feed(nint session, float* pcm, int count);
    [LibraryImport(Library)] internal static partial int transcribe_diarize_stream_flush(nint session);
    [LibraryImport(Library)] internal static partial int transcribe_diarize_n_segments(nint session);
    [LibraryImport(Library)] internal static partial void transcribe_speaker_segment_init(out SpeakerSegment segment);
    [LibraryImport(Library)] internal static partial int transcribe_diarize_get_segment(
        nint session, int index, ref SpeakerSegment segment);
}
