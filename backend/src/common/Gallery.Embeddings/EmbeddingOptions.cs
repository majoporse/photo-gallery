namespace Gallery.Embeddings;

public sealed class EmbeddingOptions
{
    public const string SectionName = "Embeddings";
    public const string Gemini = "Gemini";
    public const string Deterministic = "Deterministic";

    public string Provider { get; init; } = Gemini;
    public string Model { get; init; } = "gemini-embedding-2";
    public string BaseEndpoint { get; init; } = "https://generativelanguage.googleapis.com";
    public int Dimensions { get; init; } = 1536;
    public int TimeoutSeconds { get; init; } = 20;
    public int MaxConcurrency { get; init; } = 2;
    public string? ApiKey { get; init; }

    public void Validate(bool isProduction, bool requireApiKey)
    {
        if (!string.Equals(Provider, Gemini, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Provider, Deterministic, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Embeddings:Provider must be Gemini or Deterministic.");
        }

        if (isProduction && string.Equals(Provider, Deterministic, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The deterministic embedding provider cannot be used in Production.");
        }

        if (string.Equals(Provider, Gemini, StringComparison.OrdinalIgnoreCase) &&
            requireApiKey && string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException("Embeddings:ApiKey is required for the Gemini provider.");
        }

        if (string.IsNullOrWhiteSpace(Model) || Model.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Embeddings:Model must be a full model id without the models/ prefix.");
        }

        if (Dimensions != 1536 || TimeoutSeconds is < 1 or > 300 || MaxConcurrency is < 1 or > 64)
        {
            throw new InvalidOperationException("Embedding dimensions, timeout, or concurrency is outside its supported bounds.");
        }

        if (!Uri.TryCreate(BaseEndpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("Embeddings:BaseEndpoint must be an absolute HTTPS URL.");
        }
    }
}

public sealed class EmbeddingProviderException : Exception
{
    public EmbeddingProviderException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
