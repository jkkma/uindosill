using Parakeet.Core.Models;

namespace Parakeet.Cli.Tests;

internal abstract class CliHarness : IDisposable
{
    protected CliHarness(string prefix, ModelCatalog? catalog = null)
    {
        Directory = TestTemp.NewDirectory(prefix);
        Out = new StringWriter();
        Error = new StringWriter();
        Context = new CliContext
        {
            Out = Out,
            Error = Error,
            Store = new LocalModelStore(Path.Combine(Directory, "models")),
            Catalog = catalog ?? ModelCatalog.Default,
            Interactive = false,
        };
    }

    public string Directory { get; }

    public StringWriter Out { get; }

    public StringWriter Error { get; }

    public CliContext Context { get; }

    public string Path_(string name) => Path.Combine(Directory, name);

    public Task<int> RunAsync(params string[] args) =>
        CliEntryPoint.RunAsync(args, Context, CancellationToken.None);

    public string WriteText(string name, string content)
    {
        var path = PrepareFilePath(name);
        File.WriteAllText(path, content);
        return path;
    }

    protected string PrepareFilePath(string name)
    {
        var path = Path_(name);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
