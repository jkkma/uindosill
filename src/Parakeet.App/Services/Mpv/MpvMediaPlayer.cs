using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using static Parakeet.App.Services.Mpv.MpvNative;

namespace Parakeet.App.Services.Mpv;

/// <summary>
/// Sound and picture through libmpv: the file is decoded, synchronised and sounded by mpv's own
/// player core, and each video frame is software-rendered into a buffer this class hands to the
/// window as BGRA.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a whole player rather than a decoder.</b> The hard part of video is not decoding, it is
/// being a player: keeping the picture on the sound's clock, seeking both together, and knowing
/// where the end is. Media Foundation gives the decode and leaves the player to be written;
/// libmpv is the player, finished, behind a C API of a dozen calls. That is the trade
/// <c>docs/PHASES.md</c> § <i>Decided 2026-08-23</i> records, along with what it costs — the
/// binary, and the licence.
/// </para>
/// <para>
/// <b>The render path is the software one, by decision.</b> libmpv's own header calls it "very
/// slow ... single-threaded" — against its OpenGL path, for full-rate high-resolution video. Here
/// the output is a pane a few hundred pixels wide, the render size follows the pane rather than
/// the file (<see cref="SetVideoOutputSize"/>), and the alternative is GL context interop with
/// Avalonia's compositor, which is exactly the kind of surface this application has no test for.
/// Measured before shipping rather than assumed: see <c>docs/UNPROVEN.md</c> § <i>Playing a
/// recording</i>.
/// </para>
/// <para>
/// <b>Threads.</b> mpv's client API is thread-safe, so property reads answer on whatever thread
/// asks — which is what lets <see cref="Position"/> stay a plain getter the window polls, the same
/// contract the audio player has. Two threads are this class's own: an event thread blocked in
/// <c>mpv_wait_event</c>, which is how load results and end-of-file arrive, and a render thread
/// that waits for mpv's update callback, renders the frame, and raises <see cref="FrameReady"/>.
/// The callback itself does nothing but set an event, as the header requires.
/// </para>
/// <para>
/// The window tests drive <see cref="FakeMediaPlayer"/>. Native playback tests use the vendored
/// library and its silent audio driver. <c>docs/UNPROVEN.md</c> records the checks on real machines.
/// </para>
/// </remarks>
public sealed class MpvMediaPlayer : IMediaPlayer
{
    /// <summary>How long a load may take before Open stops waiting and calls it a failure.</summary>
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(20);

    /// <summary>The same, for a link, which has a network round trip and a yt-dlp process in it.</summary>
    private static readonly TimeSpan OpenUrlTimeout = TimeSpan.FromSeconds(90);

    /// <summary>The box frames are rendered into until the window says how big its pane is.</summary>
    private static readonly (int Width, int Height) DefaultOutputBox = (1280, 720);

    private readonly IntPtr _handle;
    private readonly IntPtr _renderContext;
    private readonly Thread _eventThread;
    private readonly Thread _renderThread;
    private readonly AutoResetEvent _renderWake = new(false);
    private readonly GCHandle _self;

    /// <summary>Serializes file ownership with the event thread, including cancellation and teardown.</summary>
    private readonly object _loadLock = new();

    /// <summary>Guards the front buffer and everything describing it.</summary>
    private readonly object _frameLock = new();

    // Double buffer: the render thread owns the back buffer outside the lock, the window copies
    // from the front buffer inside it, and a finished frame is a pointer swap rather than a copy.
    private FrameBuffer _front;
    private FrameBuffer _back;
    private bool _hasFrame;

    private TaskCompletionSource? _loading;
    private long _playlistEntry;
    private bool? _rewindOnNextPlay;
    private volatile string? _path;
    private volatile bool _fileLoaded;
    private volatile bool _stopping;
    private (int Width, int Height) _requestedBox;
    private bool _disposed;

    private struct FrameBuffer
    {
        public IntPtr Pixels;
        public int Width;
        public int Height;
        public int Stride;
        public nuint Capacity;
    }

    public unsafe MpvMediaPlayer()
    {
        // The SW render API arrived with client API 2.0 (mpv 0.33). A vendored build older than
        // that would fail at render-context creation with a worse message than this one.
        var version = mpv_client_api_version();
        if (version < 2u << 16)
        {
            throw new PlaybackException(
                $"The vendored libmpv speaks client API {version >> 16}.{version & 0xFFFF}; this build needs 2.0 or later.");
        }

        _handle = mpv_create();
        if (_handle == IntPtr.Zero)
        {
            throw new PlaybackException("libmpv refused to create a player core.");
        }

        try
        {
            // Every option here is the application deciding, not a default left alone. config=no
            // and load-scripts=no keep a user's own mpv.conf and scripts out of this process —
            // this is a pane in a transcription window, not their mpv. vo=libmpv routes video into
            // the render context instead of a window of mpv's own. keep-open holds the file at its
            // end instead of unloading it, which is what lets play-at-the-end mean "start over".
            // idle keeps the core alive between files. audio-display=no stops an mp3's embedded
            // cover art from becoming a video track — HasVideo means moving pictures here. And
            // pause=yes is the contract: Open leaves the recording stopped at zero.
            SetOption("config", "no");
            SetOption("load-scripts", "no");
            SetOption("osc", "no");
            SetOption("input-default-bindings", "no");
            SetOption("terminal", "no");
            SetOption("ytdl", "no");
            SetOption("vo", "libmpv");
            SetOption("keep-open", "yes");
            SetOption("idle", "yes");
            SetOption("audio-display", "no");
            SetOption("pause", "yes");

            // Streaming a link. mpv's ytdl_hook is built into the binary and gated on this option
            // rather than on load-scripts, so the user's own scripts stay out (config=no,
            // load-scripts=no above) while this one is admitted. It is pointed at the vendored
            // yt-dlp by absolute path rather than left to find one on PATH, so a different copy
            // installed on the machine cannot silently take over from the pinned one.
            //
            // Deno is placed on PATH when a link opens, using the currently resolved runtime.
            if (YtDlpHookOptions() is { } hookOptions)
            {
                SetOption("ytdl", "yes");
                SetOption("script-opts", hookOptions);
            }

            var initialised = mpv_initialize(_handle);
            if (initialised < 0)
            {
                throw new PlaybackException($"libmpv failed to initialise: {ErrorText(initialised)}.");
            }

            // The render context, before any file: with vo=libmpv a video track has nowhere to go
            // until one exists, and creating it once here is what makes that "until" empty.
            var apiType = "sw\0"u8;
            fixed (byte* api = apiType)
            {
                var parameters = stackalloc RenderParam[2];
                parameters[0] = new RenderParam { Type = RenderParamApiType, Data = (IntPtr)api };
                parameters[1] = new RenderParam { Type = RenderParamInvalid, Data = IntPtr.Zero };

                var created = mpv_render_context_create(out _renderContext, _handle, parameters);
                if (created < 0)
                {
                    throw new PlaybackException($"libmpv refused a software render context: {ErrorText(created)}.");
                }
            }

            _self = GCHandle.Alloc(this);
            mpv_render_context_set_update_callback(_renderContext, &OnRenderUpdate, GCHandle.ToIntPtr(_self));

            _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "mpv events" };
            _renderThread = new Thread(RenderLoop) { IsBackground = true, Name = "mpv render" };
            _eventThread.Start();
            try
            {
                _renderThread.Start();
            }
            catch
            {
                _stopping = true;
                mpv_wakeup(_handle);
                _eventThread.Join();
                throw;
            }
        }
        catch
        {
            if (_renderContext != IntPtr.Zero)
            {
                mpv_render_context_free(_renderContext);
            }

            mpv_terminate_destroy(_handle);

            if (_self.IsAllocated)
            {
                _self.Free();
            }

            throw;
        }
    }

    public string? Path => _path;

    public TimeSpan Duration
    {
        get
        {
            lock (_loadLock)
            {
                return Path is not null && mpv_get_property_double(_handle, "duration", FormatDouble, out var seconds) >= 0
                    ? TimeSpan.FromSeconds(seconds)
                    : TimeSpan.Zero;
            }
        }
    }

    public TimeSpan Position
    {
        get
        {
            lock (_loadLock)
            {
                return Path is not null && mpv_get_property_double(_handle, "time-pos", FormatDouble, out var seconds) >= 0
                    ? TimeSpan.FromSeconds(Math.Max(0, seconds))
                    : TimeSpan.Zero;
            }
        }
    }

    public bool IsPlaying
    {
        get
        {
            lock (_loadLock)
            {
                return Path is not null && _fileLoaded
                    && mpv_get_property_flag(_handle, "pause", FormatFlag, out var paused) >= 0
                    && paused == 0;
            }
        }
    }

    public bool CanDrawVideo => true;

    /// <summary>
    /// Whether mpv is decoding a video track right now. dwidth exists only while one is
    /// configured, so the read doubles as the check; cover art is already excluded by
    /// audio-display=no.
    /// </summary>
    public bool HasVideo
    {
        get
        {
            lock (_loadLock)
            {
                return Path is not null && _fileLoaded
                    && mpv_get_property_int64(_handle, "dwidth", FormatInt64, out var width) >= 0
                    && width > 0;
            }
        }
    }

    public (int Width, int Height) FrameSize
    {
        get
        {
            lock (_frameLock)
            {
                return _hasFrame ? (_front.Width, _front.Height) : (0, 0);
            }
        }
    }

    public event Action? FrameReady;

    public void Open(string path) => OpenAsync(path, CancellationToken.None).GetAwaiter().GetResult();

    public async Task OpenAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();

        // A link is handed straight to mpv, which resolves it through yt-dlp and streams it. That
        // is the whole of video-from-a-link: the file on disk beside it is the audio the transcript
        // was made from, and the picture never needs downloading.
        var isUrl = Uri.TryCreate(path, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

        if (!isUrl && !File.Exists(path))
        {
            throw new PlaybackException($"'{System.IO.Path.GetFileName(path)}' is no longer where it was.");
        }

        var hookOptions = isUrl ? YtDlpHookOptions() : null;
        if (isUrl && (hookOptions is null || Tools.BundledTools.DenoPath is null))
        {
            throw new PlaybackException(
                Tools.BundledTools.DescribeUnavailable() ?? "Uindosill cannot open links.");
        }

        // Resolving a link is a network round trip through a Python process, which is a different
        // order of wait from opening a file. Twenty seconds is generous for a file and tight for a
        // slow connection, so a link gets its own bound.
        var timeout = isUrl ? OpenUrlTimeout : OpenTimeout;

        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            lock (_loadLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                StopFile();
                if (hookOptions is not null)
                {
                    // The first tool update changes the path. Updating script-opts makes mpv's
                    // running ytdl_hook discard its cached executable before the next load.
                    Tools.BundledTools.PrependToPath();
                    SetOption("script-opts", hookOptions);
                }

                _loading = loading;

                // Append without starting so the entry ID is known even for a file that fails
                // immediately. A late END_FILE from an abandoned URL belongs to its old ID.
                SetProperty("pause", "yes");
                var result = Command("loadfile", path, "append");
                if (result < 0)
                {
                    throw new PlaybackException(ErrorText(result));
                }

                result = mpv_get_property_int64(_handle, "playlist/0/id", FormatInt64, out _playlistEntry);
                if (result >= 0)
                {
                    result = Command("playlist-play-index", "0");
                }

                if (result < 0)
                {
                    throw new PlaybackException(ErrorText(result));
                }
            }

            await loading.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);

            lock (_loadLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_loading, loading))
                {
                    throw new OperationCanceledException();
                }

                _path = path;
                _loading = null;
            }
        }
        catch (TimeoutException)
        {
            throw new PlaybackException(
                $"'{Describe(path)}' did not finish opening within {timeout.TotalSeconds:0} seconds.");
        }
        catch (PlaybackException ex)
        {
            throw new PlaybackException($"Could not play '{Describe(path)}'. {ex.Message}.", ex);
        }
        finally
        {
            lock (_loadLock)
            {
                if (ReferenceEquals(_loading, loading))
                {
                    StopFile();
                }
            }
        }
    }

    public void Close()
    {
        lock (_loadLock)
        {
            if (!_disposed)
            {
                StopFile();
            }
        }
    }

    private void StopFile()
    {
        if (_playlistEntry == 0 && _loading is null)
        {
            return;
        }

        _loading?.TrySetCanceled();
        _loading = null;
        _playlistEntry = 0;
        _path = null;
        _rewindOnNextPlay = null;
        Command("stop");
        _fileLoaded = false;

        lock (_frameLock)
        {
            _hasFrame = false;
        }
    }

    public void Play()
    {
        lock (_loadLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (Path is null)
            {
                return;
            }

            // With keep-open=yes, mpv pauses and reports EOF at the end. A seek can still be in
            // flight when Play arrives, leaving eof-reached stale in either direction.
            if (_rewindOnNextPlay
                ?? (mpv_get_property_flag(_handle, "eof-reached", FormatFlag, out var ended) >= 0 && ended != 0))
            {
                Command("seek", "0", "absolute");
            }

            _rewindOnNextPlay = null;
            SetProperty("pause", "no");
        }
    }

    public void Pause()
    {
        lock (_loadLock)
        {
            if (!_disposed && Path is not null)
            {
                SetProperty("pause", "yes");
            }
        }
    }

    public void Seek(TimeSpan position)
    {
        lock (_loadLock)
        {
            if (_disposed || Path is null)
            {
                return;
            }

            var duration = Duration;
            var target = position < TimeSpan.Zero ? TimeSpan.Zero
                : duration > TimeSpan.Zero && position > duration ? duration
                : position;
            var seeksToEnd = duration > TimeSpan.Zero && target == duration;
            // A paused seek sets the next playback position. An interior seek during playback
            // leaves EOF detection to mpv, since the recording may reach its end normally.
            bool? rewindOnPlay = seeksToEnd || !IsPlaying ? seeksToEnd : null;

            // absolute+exact, not absolute: mpv's default seek lands on a keyframe, which on a
            // long-GOP file is whole seconds away from the cue that was clicked — and a citation that
            // plays the wrong sentence is this feature failing at the one thing it is for. Exact
            // seeking decodes forward from the keyframe instead, which costs milliseconds.
            if (Command("seek", target.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture), "absolute+exact") >= 0)
            {
                _rewindOnNextPlay = rewindOnPlay;
            }
        }
    }

    public void SetVideoOutputSize(int width, int height)
    {
        if (width > 0 && height > 0)
        {
            // Read by the render thread at its next frame; no lock needed beyond the tuple being
            // written atomically enough for a size, and a torn read here would only mis-size one
            // frame. Kept simple on purpose.
            _requestedBox = (width, height);
        }
    }

    public unsafe bool TryCopyFrame(IntPtr destination, int destinationRowBytes, int destinationWidth, int destinationHeight)
    {
        lock (_frameLock)
        {
            if (!_hasFrame || destinationWidth != _front.Width || destinationHeight != _front.Height)
            {
                return false;
            }

            for (var y = 0; y < _front.Height; y++)
            {
                var source = new Span<uint>((byte*)_front.Pixels + (long)y * _front.Stride, _front.Width);
                var target = new Span<uint>((byte*)destination + (long)y * destinationRowBytes, _front.Width);

                // The copy is also the alpha fill: mpv's "bgr0" leaves the fourth byte as
                // uninitialised garbage, and Avalonia is handed Bgra8888 — a frame whose alpha
                // bytes happened to be zero would composite as nothing at all.
                for (var x = 0; x < source.Length; x++)
                {
                    target[x] = source[x] | 0xFF000000u;
                }
            }

            return true;
        }
    }

    public void Dispose()
    {
        lock (_loadLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _loading?.TrySetCanceled();
            _loading = null;
            _playlistEntry = 0;
            _path = null;
            _fileLoaded = false;
            _stopping = true;
        }

        mpv_wakeup(_handle);
        _renderWake.Set();
        if (Thread.CurrentThread == _eventThread || Thread.CurrentThread == _renderThread
            || !_eventThread.Join(TimeSpan.FromSeconds(5)) || !_renderThread.Join(TimeSpan.FromSeconds(5)))
        {
            // A stalled native call or callback still owns the native state. Finish on a
            // separate worker when both threads have exited.
            _ = Task.Run(() =>
            {
                _eventThread.Join();
                _renderThread.Join();
                ReleaseNative();
            });
            return;
        }

        ReleaseNative();
    }

    private unsafe void ReleaseNative()
    {
        // Render context before handle — the header's ordering — and the callback cleared first,
        // so a straggling core thread cannot call into a freed context's waker.
        mpv_render_context_set_update_callback(_renderContext, null, IntPtr.Zero);
        mpv_render_context_free(_renderContext);
        mpv_terminate_destroy(_handle);

        lock (_frameLock)
        {
            FreeBuffer(ref _front);
            FreeBuffer(ref _back);
            _hasFrame = false;
        }

        _self.Free();
        _renderWake.Dispose();
    }

    /// <summary>mpv's update callback: set the render thread's alarm and get out, as the header
    /// demands — no mpv call is legal from inside it.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnRenderUpdate(IntPtr opaque)
    {
        if (GCHandle.FromIntPtr(opaque).Target is MpvMediaPlayer player)
        {
            player._renderWake.Set();
        }
    }

    private void EventLoop()
    {
        long playingEntry = 0;
        while (!_stopping)
        {
            var eventPointer = mpv_wait_event(_handle, timeoutSeconds: -1);
            if (_stopping)
            {
                return;
            }

            var eventId = Marshal.ReadInt32(eventPointer);

            switch (eventId)
            {
                case EventShutdown:
                    return;

                case EventStartFile:
                    playingEntry = Marshal.ReadInt64(Marshal.ReadIntPtr(eventPointer, 16));
                    break;

                case EventFileLoaded:
                    lock (_loadLock)
                    {
                        if (playingEntry == _playlistEntry)
                        {
                            _fileLoaded = true;
                            _loading?.TrySetResult();
                        }
                    }
                    break;

                case EventEndFile:
                    // The event's payload is valid only until the next wait, so what matters is
                    // copied out here: why it ended, and mpv's own words when that is an error.
                    var data = Marshal.ReadIntPtr(eventPointer, 16);
                    var reason = Marshal.ReadInt32(data);
                    lock (_loadLock)
                    {
                        if (Marshal.ReadInt64(data, 8) != _playlistEntry)
                        {
                            break;
                        }

                        if (reason == EndFileError)
                        {
                            _fileLoaded = false;
                            _loading?.TrySetException(new PlaybackException(ErrorText(Marshal.ReadInt32(data, 4))));
                        }
                        else if (reason == EndFileRedirect)
                        {
                            _playlistEntry = Marshal.ReadInt64(data, 16);
                        }
                        else if (reason is EndFileStop or EndFileQuit)
                        {
                            _fileLoaded = false;
                            _loading?.TrySetException(new PlaybackException("Playback stopped before the file opened"));
                        }
                    }

                    break;
            }
        }
    }

    private void RenderLoop()
    {
        while (true)
        {
            _renderWake.WaitOne();

            if (_stopping)
            {
                return;
            }

            if ((mpv_render_context_update(_renderContext) & RenderUpdateFrame) != 0)
            {
                RenderFrame();
            }
        }
    }

    private unsafe void RenderFrame()
    {
        // The display size, not the storage size: dwidth/dheight carry the aspect correction for
        // anamorphic files, and they exist only while a video track is configured — their absence
        // is a frame nobody needs.
        if (mpv_get_property_int64(_handle, "dwidth", FormatInt64, out var videoWidth) < 0
            || mpv_get_property_int64(_handle, "dheight", FormatInt64, out var videoHeight) < 0
            || videoWidth <= 0 || videoHeight <= 0)
        {
            return;
        }

        // Fit into the pane's box without ever upscaling: pixels the pane does not have are pure
        // cost here, and pixels beyond the file's own are cost for nothing — Avalonia's Uniform
        // stretch does any remaining enlargement on the GPU.
        var box = _requestedBox is { Width: > 0, Height: > 0 } requested ? requested : DefaultOutputBox;
        var scale = Math.Min(1.0, Math.Min(box.Width / (double)videoWidth, box.Height / (double)videoHeight));
        var width = Math.Max(2, (int)Math.Round(videoWidth * scale));
        var height = Math.Max(2, (int)Math.Round(videoHeight * scale));

        // Stride a multiple of 64, and the allocation 64-aligned, which render.h names as the
        // alignment that keeps mpv's copy on its fast path.
        var stride = (width * 4 + 63) & ~63;
        var needed = (nuint)stride * (nuint)height;

        if (_back.Capacity < needed)
        {
            FreeBuffer(ref _back);
            _back.Pixels = (IntPtr)NativeMemory.AlignedAlloc(needed, 64);
            _back.Capacity = needed;
        }

        _back.Width = width;
        _back.Height = height;
        _back.Stride = stride;

        var size = stackalloc int[2] { width, height };
        var strideValue = (nuint)stride;
        var format = "bgr0\0"u8;

        int rendered;
        fixed (byte* formatPointer = format)
        {
            var parameters = stackalloc RenderParam[5];
            parameters[0] = new RenderParam { Type = RenderParamSwSize, Data = (IntPtr)size };
            parameters[1] = new RenderParam { Type = RenderParamSwFormat, Data = (IntPtr)formatPointer };
            parameters[2] = new RenderParam { Type = RenderParamSwStride, Data = (IntPtr)(&strideValue) };
            parameters[3] = new RenderParam { Type = RenderParamSwPointer, Data = _back.Pixels };
            parameters[4] = new RenderParam { Type = RenderParamInvalid, Data = IntPtr.Zero };

            rendered = mpv_render_context_render(_renderContext, parameters);
        }

        if (rendered < 0)
        {
            return;
        }

        lock (_frameLock)
        {
            (_front, _back) = (_back, _front);
            _hasFrame = true;
        }

        FrameReady?.Invoke();
    }

    internal static string? YtDlpHookOptions() => Tools.BundledTools.YtDlpPath is { } path
        ? $"ytdl_hook-ytdl_path={OptionLiteral(path)}"
        : null;

    // mpv parses the option as a UTF-8 byte-counted literal, including punctuation.
    internal static string OptionLiteral(string value) =>
        FormattableString.Invariant($"%{Encoding.UTF8.GetByteCount(value)}%{value}");

    private void SetOption(string name, string value)
    {
        var result = mpv_set_option_string(_handle, name, value);
        if (result < 0)
        {
            throw new PlaybackException($"libmpv rejected {name}={value}: {ErrorText(result)}.");
        }
    }

    private void SetProperty(string name, string value)
    {
        // Best-effort by design: the properties set here (pause) cannot fail on a loaded file,
        // and on an unloaded one failing quietly is the contract the audio player set.
        _ = mpv_set_property_string(_handle, name, value);
    }

    private unsafe int Command(params string[] arguments)
    {
        var pointers = new IntPtr[arguments.Length + 1];

        try
        {
            for (var i = 0; i < arguments.Length; i++)
            {
                pointers[i] = Marshal.StringToCoTaskMemUTF8(arguments[i]);
            }

            fixed (IntPtr* args = pointers)
            {
                return mpv_command(_handle, args);
            }
        }
        finally
        {
            foreach (var pointer in pointers)
            {
                if (pointer != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(pointer);
                }
            }
        }
    }

    /// <summary>A file by its name and a link by its host, for a message somebody has to read.</summary>
    private static string Describe(string path) =>
        Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.Scheme.StartsWith("http", StringComparison.Ordinal)
            ? uri.Host
            : System.IO.Path.GetFileName(path);

    private static unsafe void FreeBuffer(ref FrameBuffer buffer)
    {
        if (buffer.Pixels != IntPtr.Zero)
        {
            NativeMemory.AlignedFree((void*)buffer.Pixels);
            buffer = default;
        }
    }
}
