using Pgvector;

namespace Gallery.Persistence;

public sealed class PhotoEmbedding
{
    private PhotoEmbedding()
    {
    }

    public PhotoEmbedding(string photoId, string modelId, DateTimeOffset createdAt, Vector value)
    {
        PhotoId = photoId;
        ModelId = modelId;
        CreatedAt = createdAt;
        Value = value;
    }

    public string PhotoId { get; private set; } = string.Empty;
    public string ModelId { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }
    public Vector Value { get; private set; } = null!;
}
