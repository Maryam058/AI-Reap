using Microsoft.Extensions.Logging;

namespace AiReap.Application.Ai.Pipeline;

// Meaning-based comparison of requirement texts, for the suggestion duplicate check
// (RequirementGenerationService): two texts are compared by the cosine of their embeddings from the
// configured embedding provider (IEmbeddingClient - the same one document retrieval uses). It catches
// what RequirementOverlap's word comparison cannot: the same requirement in entirely different words.
//
// Bounded and optional:
//   - no embedding client, or the offline stub (its vectors are word hashes, not meanings): not used;
//   - at most MaxTexts texts are embedded per run, MaxParallel at a time, within TimeBudget - the caller
//     passes the texts that matter most first;
//   - any provider failure (rate limit, network, quota) stops embedding and the run continues with the
//     vectors it already has, i.e. with the word comparison only for the rest. It never fails generation.
// A meaning match is a judgement, so it never removes anything silently: a suggestion it finds covered is
// still saved, shown apart as "already covered" for a person to dismiss or accept anyway.
//
// Thresholds are for general-purpose sentence embeddings (Gemini text embeddings): paraphrases score
// about 0.9 and above, related but different requirements of one system about 0.8-0.88. They were not
// calibrated on this project's documents (no live calls were allowed when this was written).
public sealed class SemanticSimilarity
{
    public const double CoveredCosine = 0.90;
    public const double PartialCosine = 0.82;
    public const int MaxTexts = 240;
    public const int MaxParallel = 4;
    public static readonly TimeSpan TimeBudget = TimeSpan.FromSeconds(40);

    private readonly Dictionary<string, float[]> _vectors;

    private SemanticSimilarity(Dictionary<string, float[]> vectors, string? model)
    {
        _vectors = vectors;
        Model = model;
    }

    public static SemanticSimilarity None { get; } = new([], null);

    // The embedding model used, or null when meaning was not compared.
    public string? Model { get; }

    public bool Available => _vectors.Count > 0;

    public static bool Usable(IEmbeddingClient? client) =>
        client is not null && !client.ModelName.StartsWith("stub", StringComparison.OrdinalIgnoreCase);

    public static async Task<SemanticSimilarity> BuildAsync(
        IEmbeddingClient? client, IEnumerable<string> textsByImportance, ILogger logger, CancellationToken cancellationToken)
    {
        if (!Usable(client))
        {
            return None;
        }

        var texts = textsByImportance.Select(Key).Where(t => t.Length > 0).Distinct().Take(MaxTexts).ToList();
        var vectors = new Dictionary<string, float[]>();
        var gate = new SemaphoreSlim(MaxParallel);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeBudget);
        var failed = 0;

        var tasks = texts.Select(async text =>
        {
            try
            {
                await gate.WaitAsync(budget.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                if (Volatile.Read(ref failed) > 0) return;
                var vector = await client!.EmbedAsync(text, budget.Token);
                if (vector.Length > 0)
                {
                    lock (vectors) vectors[text] = vector;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (Interlocked.Increment(ref failed) == 1)
                {
                    logger.LogWarning(ex, "Suggestion duplicate check: embeddings unavailable ({Model}); continuing with the word comparison only.", client!.ModelName);
                }
            }
            finally
            {
                gate.Release();
            }
        }).ToList();
        await Task.WhenAll(tasks);
        cancellationToken.ThrowIfCancellationRequested();

        return vectors.Count == 0 ? None : new SemanticSimilarity(vectors, client!.ModelName);
    }

    // The cosine of the two texts' embeddings, or null when either was not embedded.
    public double? Cosine(string a, string b) =>
        _vectors.TryGetValue(Key(a), out var x) && _vectors.TryGetValue(Key(b), out var y) && x.Length == y.Length
            ? EmbeddingCodec.CosineSimilarity(x, y)
            : null;

    public static RequirementOverlap.Level LevelOf(double? cosine) =>
        cosine >= CoveredCosine ? RequirementOverlap.Level.Covered
        : cosine >= PartialCosine ? RequirementOverlap.Level.Partial
        : RequirementOverlap.Level.None;

    private static string Key(string text) => string.Join(' ', text.Split((char[])[' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
}
