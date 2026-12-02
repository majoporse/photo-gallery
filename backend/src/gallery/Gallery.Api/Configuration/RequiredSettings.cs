using Gallery.Embeddings;

namespace Gallery.Api.Configuration;

/// <summary>
/// Settings without which the application cannot serve a working gallery.
/// Only names are ever reported, never values.
/// </summary>
public static class RequiredSettings
{
    private static readonly string[] Keys =
    [
        ConfigurationKeys.Storage.Endpoint,
        ConfigurationKeys.Storage.PublicBucket,
        ConfigurationKeys.Storage.PrivateBucket,
        ConfigurationKeys.Storage.AccessKey,
        ConfigurationKeys.Storage.SecretKey,
        ConfigurationKeys.Admin.Username,
        ConfigurationKeys.Admin.PasswordHash,
        ConfigurationKeys.Auth.SigningKey,
        ConfigurationKeys.Cors.AllowedOrigin,
    ];

    public static IReadOnlyList<string> Missing(IConfiguration configuration)
    {
        var missing = Keys.Where(key => string.IsNullOrWhiteSpace(configuration[key])).ToList();
        var deterministic = string.Equals(
            configuration[ConfigurationKeys.Embeddings.Provider],
            EmbeddingOptions.Deterministic,
            StringComparison.OrdinalIgnoreCase);
        if (!deterministic && string.IsNullOrWhiteSpace(configuration[ConfigurationKeys.Embeddings.ApiKey]))
        {
            missing.Add(ConfigurationKeys.Embeddings.ApiKey);
        }

        return missing;
    }
}
