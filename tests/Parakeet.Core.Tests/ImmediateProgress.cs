namespace Parakeet.Core.Tests;

/// <summary>Delivers reports inline so tests can observe them at the boundary that emitted them.</summary>
internal sealed class ImmediateProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
