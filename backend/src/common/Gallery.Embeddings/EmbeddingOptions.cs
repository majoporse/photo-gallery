namespace Gallery.Embeddings;

public sealed class EmbeddingOptions
{
    public const string SectionName = "Embeddings";
    public const string OpenRouter = "OpenRouter";
    public const string Deterministic = "Deterministic";

    public string Provider { get; init; } = OpenRouter;
    public string Model { get; init; } = "cohere/embed-5-fast";
    public string BaseEndpoint { get; init; } = "https://openrouter.ai/api";
    public int Dimensions { get; init; } = 1536;
    public int TimeoutSeconds { get; init; } = 20;
    public string? ApiKey { get; init; }

    public void Validate(bool isProduction, bool requireApiKey)
    {
        if (!string.Equals(Provider, OpenRouter, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Provider, Deterministic, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Embeddings:Provider must be OpenRouter or Deterministic.");
        }

        if (isProduction && string.Equals(Provider, Deterministic, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The deterministic embedding provider cannot be used in Production.");
        }

        if (string.Equals(Provider, OpenRouter, StringComparison.OrdinalIgnoreCase) &&
            requireApiKey && string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException("Embeddings:ApiKey is required for the OpenRouter provider.");
        }

        if (string.IsNullOrWhiteSpace(Model) || Model.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Embeddings:Model must be a full model id without the models/ prefix.");
        }

        if (Dimensions != 1536 || TimeoutSeconds is < 1 or > 300)
        {
            throw new InvalidOperationException("Embedding dimensions or timeout is outside its supported bounds.");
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
