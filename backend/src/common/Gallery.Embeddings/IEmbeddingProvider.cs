namespace Gallery.Embeddings;

public interface IEmbeddingProvider
{
    Task<EmbeddingResult> EmbedTextAsync(string query, CancellationToken cancellationToken);

    Task<EmbeddingResult> EmbedImageAsync(ReadOnlyMemory<byte> jpegDerivative, CancellationToken cancellationToken);
}

public sealed record EmbeddingResult(string ModelId, int Dimensions, IReadOnlyList<float> Values);
