namespace Parakeet.Core.Retrieval;

/// <summary>
/// Experimental per-run index. The caller owns the provider. Vectors stay in memory for the
/// lifetime of this index, and are never persisted or shared between recordings.
/// </summary>
public sealed class SemanticWindowIndex
{
    private readonly IEmbeddingProvider _provider;
    private readonly IReadOnlyList<TranscriptWindow> _windows;
    private readonly float[][] _vectors;

    private SemanticWindowIndex(IEmbeddingProvider provider, IReadOnlyList<TranscriptWindow> windows, float[][] vectors)
    {
        _provider = provider;
        _windows = windows;
        _vectors = vectors;
    }

    public static async Task<SemanticWindowIndex> CreateAsync(
        IEmbeddingProvider provider, IReadOnlyList<TranscriptWindow> windows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(windows);
        var cover = windows.ToArray();
        var vectors = new float[cover.Length][];
        for (var i = 0; i < cover.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var vector = await provider.EmbedAsync(cover[i].SearchText, isQuery: false, ct).ConfigureAwait(false);
            vectors[i] = Normalize(vector, i == 0 ? vector.Length : vectors[0].Length);
        }
        return new SemanticWindowIndex(provider, cover, vectors);
    }

    public async Task<IReadOnlyList<TranscriptWindow>> RetrieveAsync(string question, int limit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        if (_vectors.Length == 0 || string.IsNullOrWhiteSpace(question))
        {
            return [];
        }

        ct.ThrowIfCancellationRequested();
        var query = Normalize(await _provider.EmbedAsync(question, isQuery: true, ct).ConfigureAwait(false), _vectors[0].Length);
        var scores = new double[_vectors.Length];
        for (var i = 0; i < scores.Length; i++)
        {
            for (var j = 0; j < query.Length; j++)
            {
                scores[i] += (double)query[j] * _vectors[i][j];
            }
        }

        // An experiment, not a calibrated probability. Do not hand every question a full
        // quota of "nearest" passages even when all similarities are poor.
        var floor = Math.Max(0.5, scores.Max() - 0.08);
        return Enumerable.Range(0, scores.Length).Where(i => scores[i] >= floor)
            .OrderByDescending(i => scores[i]).Take(limit).Select(i => _windows[i]).ToArray();
    }

    // Reciprocal-rank fusion uses rank, so BM25 and cosine need not share a numeric scale.
    // Only this transcript's windows are eligible. A tie goes to the lexical result.
    internal static IEnumerable<int> Fuse(
        IReadOnlyList<TranscriptWindow> windows, IEnumerable<int> lexical, IReadOnlyList<TranscriptWindow> semantic, int depth)
    {
        const int k = 60;
        var lookup = windows.Select((window, i) => (window, i)).ToDictionary(pair => pair.window, pair => pair.i);
        var scores = new Dictionary<int, double>();
        Add(lexical);
        Add(semantic.Where(lookup.ContainsKey).Select(window => lookup[window]).Distinct());
        return scores.OrderByDescending(pair => pair.Value).Select(pair => pair.Key);

        void Add(IEnumerable<int> ranking)
        {
            var rank = 0;
            foreach (var index in ranking.Take(depth))
            {
                scores[index] = scores.GetValueOrDefault(index) + (1.0 / (k + ++rank));
            }
        }
    }

    private static float[] Normalize(float[] vector, int dimensions)
    {
        var norm = Math.Sqrt(vector.Sum(value => (double)value * value));
        if (vector.Length != dimensions || !double.IsFinite(norm) || norm <= 0)
        {
            throw new InvalidDataException("The embedding is empty, invalid, or has inconsistent dimensions.");
        }
        return Array.ConvertAll(vector, value => (float)(value / norm));
    }
}
