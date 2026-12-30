using System.Runtime.InteropServices;
using System.Text.Json;
using Parakeet.Engine.Python;

namespace Parakeet.Engine.Python.Tests;

/// <summary>
/// A scripted stand-in for the bundled Python, and the resolution that points a real
/// <see cref="PythonSidecar"/> at it.
/// </summary>
/// <remarks>
/// <para>
/// Everything in <c>Parakeet.Engine.Python</c> that is worth testing sits above the process
/// boundary — the handshake, correlating replies by id, progress interleaving with results, what a
/// dead child does to the requests still waiting on it — and none of it needs Python. What it needs
/// is a process that can be told to misbehave, which is <c>tools/FakeSidecar</c>.
/// </para>
/// <para>
/// <b>No weights, no network, no Python, and it runs on Linux.</b> That is the constraint the rest
/// of this suite honours and the reason a .NET stand-in was chosen over a small Python script:
/// <c>scripts/cloud-setup.sh</c> installs the SDK and PowerShell and no interpreter, so a test that
/// needed <c>python3</c> would be a test that skipped itself in CI.
/// </para>
/// <para>
/// The script travels in a temporary directory handed over as the package root, which the host puts
/// in the child's last command-line argument. That makes it a private channel between one test and one
/// child: no shared environment variable, so nothing races and nothing has to be serialised.
/// </para>
/// </remarks>
internal sealed class FakeSidecarProcess : IDisposable
{
    /// <summary>A reply that satisfies the handshake, so a test that is about something else can ignore it.</summary>
    /// <remarks>
    /// <b>The protocol number is interpolated from <see cref="PythonSidecar.ProtocolVersion"/> and is
    /// never a literal here.</b> It was a literal 1 until 2026-08-26, and that is what let a real
    /// mismatch ship: the Python side moved to 2, the host constant did not, and every test in this
    /// suite kept passing because this reply agreed with whatever the host believed. A fake that
    /// answers the host back cannot disagree with it, so it cannot report the one thing the
    /// handshake exists to find. The tests that exercise a *mismatch* name their own wrong numbers
    /// (99, -1) and are unaffected; <c>ProtocolVersionTests</c> is what checks the constant itself
    /// against the sidecar source.
    /// </remarks>
    public static readonly string Handshake =
        $$"""{"id":{id},"type":"result","protocol":{{PythonSidecar.ProtocolVersion}},"python":"3.12.10","engines":["diariser","translator"]}""";

    private readonly string _directory;

    private FakeSidecarProcess(string directory) => _directory = directory;

    /// <summary>Startup markers and request objects recorded when traffic capture is enabled.</summary>
    public IEnumerable<JsonElement> ReadTraffic()
    {
        foreach (var line in File.ReadLines(Path.Combine(_directory, "traffic.jsonl")))
        {
            using var document = JsonDocument.Parse(line);
            yield return document.RootElement.Clone();
        }
    }

    /// <summary>Writes a script and returns the resolution that runs it.</summary>
    public static FakeSidecarProcess Scripted(object script, bool recordTraffic = false)
    {
        var directory = TestTemp.NewDirectory("uindosill-fake-sidecar");

        File.WriteAllText(
            Path.Combine(directory, "script.json"),
            JsonSerializer.Serialize(script, new JsonSerializerOptions { WriteIndented = true }));

        if (recordTraffic)
        {
            File.WriteAllText(Path.Combine(directory, "traffic.jsonl"), string.Empty);
        }

        return new FakeSidecarProcess(directory);
    }

    /// <summary>Lets go of a rule that is holding until <paramref name="signal"/>.</summary>
    public void Release(string signal) => File.Create(Path.Combine(_directory, signal)).Dispose();

    /// <summary>
    /// The resolution to hand a <see cref="PythonSidecar"/>.
    /// </summary>
    /// <remarks>
    /// Built directly rather than through <see cref="PythonRuntime.Resolve"/>, which is what makes
    /// this possible at all: the record is public with <c>required</c> initialisers, so a test can
    /// name any executable without arranging a bundle on disk. The source is
    /// <see cref="PythonRuntime.BundleSource.Environment"/> because that is what it is — this is not
    /// a bundle in either of the two places one ships to.
    /// </remarks>
    public PythonRuntime.Resolution Resolution => new()
    {
        Interpreter = ExecutablePath,
        PackageRoot = _directory,
        Source = PythonRuntime.BundleSource.Environment,
    };

    /// <summary>A started sidecar, with the handshake already done.</summary>
    public static async Task<(FakeSidecarProcess Fake, PythonSidecar Sidecar)> StartAsync(
        object script, bool recordTraffic = false)
    {
        var fake = Scripted(script, recordTraffic);
        var sidecar = new PythonSidecar(fake.Resolution);
        await sidecar.StartAsync();
        return (fake, sidecar);
    }

    /// <summary>
    /// Where the build put the stand-in. Copied beside the tests by <c>CopyFakeSidecar</c>.
    /// </summary>
    private static string ExecutablePath
    {
        get
        {
            var name = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "FakeSidecar.exe" : "FakeSidecar";
            var path = Path.Combine(AppContext.BaseDirectory, "fake-sidecar", name);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException(
                    $"The scripted stand-in is not at {path}. It is built by tools/FakeSidecar and copied here by " +
                    "this project's CopyFakeSidecar target; a missing one means the target did not run, not that " +
                    "the test is wrong.",
                    path);
            }

            return path;
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A temp directory that outlives the run is untidy, not a failure worth failing a test for.
        }
    }
}
