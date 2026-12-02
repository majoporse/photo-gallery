using Gallery.Embeddings;

namespace Gallery.Api.Tests;

public sealed class DeterministicEmbeddingProviderTests
{
    [Fact]
    public void Production_rejects_the_fake_and_real_providers_require_credentials()
    {
        var fake = new EmbeddingOptions { Provider = EmbeddingOptions.Deterministic };
        var real = new EmbeddingOptions { Provider = EmbeddingOptions.OpenRouter, ApiKey = null };

        Assert.Throws<InvalidOperationException>(() => fake.Validate(isProduction: true, requireApiKey: true));
        Assert.Throws<InvalidOperationException>(() => real.Validate(isProduction: false, requireApiKey: true));
    }

    [Fact]
    public async Task Automated_provider_is_repeatable_and_has_a_controlled_outage()
    {
        var provider = new DeterministicEmbeddingProvider(new EmbeddingOptions
        {
            Provider = EmbeddingOptions.Deterministic,
        });

        var text = await provider.EmbedTextAsync("les", CancellationToken.None);
        var image = await provider.EmbedImageAsync(new byte[] { 1, 2, 3 }, CancellationToken.None);

        Assert.Equal("cohere/embed-5-fast", text.ModelId);
        Assert.Equal(1536, text.Dimensions);
        Assert.Equal(text.Values, image.Values);
        await Assert.ThrowsAsync<EmbeddingProviderException>(() =>
            provider.EmbedTextAsync("provider-unavailable", CancellationToken.None));
    }
}
