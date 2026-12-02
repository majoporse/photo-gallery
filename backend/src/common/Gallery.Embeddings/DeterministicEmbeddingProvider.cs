namespace Gallery.Embeddings;

public sealed class DeterministicEmbeddingProvider(EmbeddingOptions options) : IEmbeddingProvider
{
    public Task<EmbeddingResult> EmbedTextAsync(string query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.Equals(query.Trim(), "provider-unavailable", StringComparison.OrdinalIgnoreCase))
        {
            throw new EmbeddingProviderException("The deterministic embedding provider is unavailable.");
        }

        return Task.FromResult(Vector());
    }

    public Task<EmbeddingResult> EmbedImageAsync(
        ReadOnlyMemory<byte> jpegDerivative,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Vector());
    }

    private EmbeddingResult Vector()
    {
        var values = new float[options.Dimensions];
        values[0] = 1;
        return new EmbeddingResult(options.Model, options.Dimensions, values);
    }
}
