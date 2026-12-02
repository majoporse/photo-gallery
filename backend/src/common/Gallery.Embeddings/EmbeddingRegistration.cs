using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Gallery.Embeddings;

public static class EmbeddingRegistration
{
    public static IServiceCollection AddEmbeddings(
        this IServiceCollection services,
        IConfiguration configuration,
        bool isProduction)
    {
        services.AddOptions<EmbeddingOptions>()
            .Bind(configuration.GetSection(EmbeddingOptions.SectionName));
        services.AddSingleton(provider => provider.GetRequiredService<IOptions<EmbeddingOptions>>().Value);
        services.AddHttpClient<OpenRouterEmbeddingProvider>();
        services.AddSingleton<IEmbeddingProvider>(provider =>
        {
            var options = provider.GetRequiredService<EmbeddingOptions>();
            options.Validate(isProduction, requireApiKey: true);
            return string.Equals(options.Provider, EmbeddingOptions.Deterministic, StringComparison.OrdinalIgnoreCase)
                ? new DeterministicEmbeddingProvider(options)
                : provider.GetRequiredService<OpenRouterEmbeddingProvider>();
        });
        return services;
    }
}
