using System.Net;
using System.Security.Cryptography;
using Parakeet.Core.Models;

namespace Parakeet.Core.Tests;

/// <summary>
/// What happens when the connection dies mid-download, which until 2026-08-29 was that the
/// application closed.
/// </summary>
/// <remarks>
/// <para>
/// <b>The bug this file exists for.</b> Hugging Face ended a response after 149,148 bytes of a
/// 6,716,356,800-byte file. `HttpIOException` came out of the installer's read loop, matched
/// neither of the Models tab's two catch clauses, escaped an async command — where nothing awaits
/// it — and the process was terminated. The download had every ingredient needed to survive it
/// already on disk: a `.part` file, resume metadata, and a range request. None of them was used,
/// because nothing caught the exception.
/// </para>
/// <para>
/// <b>There were no HTTP-level tests of this class before these</b>, which is how a download path
/// that cannot survive a dropped connection shipped. `HttpClient` is injectable on the constructor,
/// so the transport can be faked entirely: no socket is opened by anything here.
/// </para>
/// </remarks>
public class ModelInstallerRetryTests
{
    private static readonly byte[] Payload = CreatePayload();

    private static byte[] CreatePayload()
    {
        var bytes = new byte[64 * 1024];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(i % 251);
        }

        return bytes;
    }

    private static string PayloadSha => Convert.ToHexStringLower(SHA256.HashData(Payload));

    private sealed class OnRequestHandler(Action<int> action) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            action(++Requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) });
        }
    }

    [Fact]
    public async Task AConnectionFailureBeforeTheHeadersIsRetried()
    {
        using var temp = new TempDirectory();
        var handler = new OnRequestHandler(n =>
        {
            if (n == 1) throw new HttpRequestException("connection dropped");
        });
        using var client = new HttpClient(handler);
        using var installer = new ModelInstaller(new LocalModelStore(temp.Path), client);
        var result = await installer.InstallAsync(Descriptor());
        Assert.Equal(2, handler.Requests);
        Assert.Equal(PayloadSha, Assert.Single(result.Files).Sha256);
    }

    [Fact]
    public async Task ALocalMetadataWriteFailureDoesNotRetryTheConnection()
    {
        using var temp = new TempDirectory();
        var store = new LocalModelStore(temp.Path);
        var descriptor = Descriptor();
        var metadata = store.PathFor(descriptor) + ".part.json";
        FileStream? locked = null;
        var handler = new OnRequestHandler(_ => locked ??= File.Open(metadata, FileMode.Create, FileAccess.Write, FileShare.None));
        using var client = new HttpClient(handler);
        using var installer = new ModelInstaller(store, client);
        try
        {
            await Assert.ThrowsAnyAsync<IOException>(() => installer.InstallAsync(descriptor));
            Assert.Equal(1, handler.Requests);
        }
        finally
        {
            locked?.Dispose();
        }
    }

    /// <summary>A stream that hands back a prefix and then dies, as a cut-off response does.</summary>
    private sealed class TruncatingStream(byte[] data, int failAfter) : Stream
    {
        private int _position;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= failAfter)
            {
                throw new IOException("The response ended prematurely.");
            }

            var take = Math.Min(count, failAfter - _position);
            Array.Copy(data, _position, buffer, offset, take);
            _position += take;
            return take;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// Serves the payload, cutting the first <c>cutFirst</c> responses short. Honours Range so a
    /// retry resumes, which is the behaviour under test rather than an incidental convenience.
    /// </summary>
    private sealed class FlakyHandler(int cutFirst, int failAfterBytes) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        public List<long> RangeStarts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var from = (int)(request.Headers.Range?.Ranges.FirstOrDefault()?.From ?? 0);
            RangeStarts.Add(from);

            var remaining = Payload.Length - from;
            var body = new byte[remaining];
            Array.Copy(Payload, from, body, 0, remaining);

            HttpContent content = Requests <= cutFirst
                ? new StreamContent(new TruncatingStream(body, Math.Min(failAfterBytes, remaining)))
                : new ByteArrayContent(body);

            var response = new HttpResponseMessage(
                from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = content,
            };

            response.Content.Headers.ContentLength = remaining;
            if (from > 0)
            {
                response.Content.Headers.ContentRange =
                    new System.Net.Http.Headers.ContentRangeHeaderValue(from, Payload.Length - 1, Payload.Length);
            }

            return Task.FromResult(response);
        }
    }

    private static ModelDescriptor Descriptor() => new()
    {
        Id = "flaky-test-model",
        Family = "test",
        DisplayName = "Flaky",
        Quantisation = "none",
        License = "none",
        AttributionIds = [],
        Files =
        [
            new ModelFile
            {
                FileName = "flaky.bin",
                Url = new Uri("https://example.invalid/flaky.bin"),
                SizeBytes = Payload.Length,
                Sha256 = PayloadSha,
            },
        ],
    };

    [Fact]
    public async Task ADroppedConnectionIsResumedRatherThanFatal()
    {
        // The reproduction: the first response dies part way through, exactly as the real one did.
        var handler = new FlakyHandler(cutFirst: 1, failAfterBytes: 1024);
        var store = new LocalModelStore(TestTemp.NewDirectory("uindosill-flaky"));
        using var installer = new ModelInstaller(store, new HttpClient(handler));

        var result = await installer.InstallAsync(Descriptor());

        Assert.Equal(PayloadSha, result.Files.Single().Sha256);
        Assert.Equal(Payload.Length, result.Files.Single().SizeBytes);

        // Two requests, and the second asked to continue rather than to start again. That second
        // assertion is the one that matters: a retry that re-fetched from zero would also make this
        // test pass on the digest alone, and would still be re-downloading 6.3 GB in the real case.
        Assert.Equal(2, handler.Requests);
        Assert.Equal(0, handler.RangeStarts[0]);
        Assert.True(handler.RangeStarts[1] > 0, "the retry did not resume from the partial file");
    }

    [Fact]
    public async Task RepeatedDropsStillFinishWhileProgressIsBeingMade()
    {
        // A genuinely flaky link: several cut-offs, each after some progress. The budget resets on
        // progress, so this must complete rather than exhaust the attempt count.
        var handler = new FlakyHandler(cutFirst: 8, failAfterBytes: 4096);
        var store = new LocalModelStore(TestTemp.NewDirectory("uindosill-flaky"));
        using var installer = new ModelInstaller(store, new HttpClient(handler));

        var result = await installer.InstallAsync(Descriptor());

        Assert.Equal(PayloadSha, result.Files.Single().Sha256);
        Assert.True(handler.Requests > 2);
        Assert.True(
            handler.RangeStarts.Zip(handler.RangeStarts.Skip(1)).All(pair => pair.Second > pair.First),
            "each retry should have resumed further on than the last");
    }

    [Fact]
    public async Task AConnectionThatNeverDeliversFailsAsAModelInstallException()
    {
        // The other half of the fix. When retrying cannot help, the caller must get this class's
        // own exception type — which is the one the Models tab catches and turns into a row that
        // says "Failed" — rather than a raw HttpIOException that nothing above it handles.
        var handler = new FlakyHandler(cutFirst: int.MaxValue, failAfterBytes: 0);
        var store = new LocalModelStore(TestTemp.NewDirectory("uindosill-flaky"));
        using var installer = new ModelInstaller(store, new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<ModelInstallException>(
            () => installer.InstallAsync(Descriptor()));

        // The message has to tell the user the download is resumable, because it is: the partial
        // file is deliberately kept.
        Assert.Contains("resume", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CancellationIsStillCancellationAndNotARetry()
    {
        // `OperationCanceledException` is retryable *only* when the caller's token is not the
        // reason — an HttpClient timeout presents that way. A real cancel must come straight out,
        // or Cancel in the window would take five attempts and a backoff to do nothing.
        using var cancellation = new CancellationTokenSource();
        var handler = new OnRequestHandler(_ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });
        var store = new LocalModelStore(TestTemp.NewDirectory("uindosill-flaky"));
        using var client = new HttpClient(handler);
        using var installer = new ModelInstaller(store, client);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => installer.InstallAsync(Descriptor(), ct: cancellation.Token));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task ACancelThatLandsDuringAReadIsStillACancel()
    {
        // Cancel while reading the response body, so the read's own IOException reaches the
        // retry loop with the token already set. The loop used to decline that exception — its
        // filter asked for `!ct.IsCancellationRequested` — and the connection error escaped in
        // place of the cancellation, which the Models tab shows as a download that failed rather
        // than one that was stopped. It cost the release job a run on 2026-09-06 before it was
        // understood, because on a loaded runner the timer above loses that race by itself.
        using var cancellation = new CancellationTokenSource();
        var store = new LocalModelStore(TestTemp.NewDirectory("uindosill-flaky"));
        using var installer = new ModelInstaller(
            store, new HttpClient(new CancelThenCutHandler(cancellation)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => installer.InstallAsync(Descriptor(), ct: cancellation.Token));
    }

    /// <summary>Serves one response that cancels the caller's token and only then dies.</summary>
    private sealed class CancelThenCutHandler(CancellationTokenSource cancellation) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new CancellingStream(Payload, 512, cancellation)),
            };

            response.Content.Headers.ContentLength = Payload.Length;
            return Task.FromResult(response);
        }
    }

    /// <summary>
    /// A stream that hands back a prefix, cancels, and dies — in that order, which is the whole
    /// point of it: the token is set before the failure it causes reaches the retry loop.
    /// </summary>
    private sealed class CancellingStream(byte[] data, int failAfter, CancellationTokenSource cancellation)
        : Stream
    {
        private int _position;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= failAfter)
            {
                cancellation.Cancel();
                throw new IOException("The response ended prematurely.");
            }

            var take = Math.Min(count, failAfter - _position);
            Array.Copy(data, _position, buffer, offset, take);
            _position += take;
            return take;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
