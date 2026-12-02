using System.Net;
using System.Text;
using System.Text.Json;
using Gallery.Embeddings;

namespace Gallery.Api.Tests;

public sealed class OpenRouterEmbeddingProviderTests
{
    [Fact]
    public async Task Text_inference_sends_only_the_query_with_the_configured_model_and_dimensions()
    {
        using var handler = new RecordingHandler(_ => JsonResponse());
        using var http = new HttpClient(handler);
        var provider = new OpenRouterEmbeddingProvider(http, Options());

        var result = await provider.EmbedTextAsync("modrý les", CancellationToken.None);

        Assert.Equal("cohere/embed-5-fast", result.ModelId);
        Assert.Equal(1536, result.Dimensions);
        Assert.Equal(1536, result.Values.Count);
        Assert.Equal("Bearer secret-key", handler.Authorization);
        Assert.DoesNotContain("secret-key", handler.RequestUri);
        Assert.EndsWith("/v1/embeddings", handler.RequestUri);

        using var request = JsonDocument.Parse(handler.Body);
        var root = request.RootElement;
        Assert.Equal("cohere/embed-5-fast", root.GetProperty("model").GetString());
        Assert.Equal("modrý les", root.GetProperty("input").GetString());
        Assert.Equal(1536, root.GetProperty("dimensions").GetInt32());
        Assert.Equal("search_query", root.GetProperty("input_type").GetString());
        Assert.Equal("float", root.GetProperty("encoding_format").GetString());
        var providerPreferences = root.GetProperty("provider");
        Assert.False(providerPreferences.GetProperty("allow_fallbacks").GetBoolean());
        Assert.True(providerPreferences.GetProperty("require_parameters").GetBoolean());
        Assert.Equal("deny", providerPreferences.GetProperty("data_collection").GetString());
    }

    [Fact]
    public async Task Image_inference_sends_one_inline_jpeg()
    {
        using var handler = new RecordingHandler(_ => JsonResponse());
        using var http = new HttpClient(handler);
        var provider = new OpenRouterEmbeddingProvider(http, Options());
        var jpeg = new byte[] { 1, 2, 3, 4 };

        var result = await provider.EmbedImageAsync(jpeg, CancellationToken.None);

        Assert.Equal(1536, result.Values.Count);
        using var request = JsonDocument.Parse(handler.Body);
        var item = Assert.Single(request.RootElement.GetProperty("input").EnumerateArray());
        var part = Assert.Single(item.GetProperty("content").EnumerateArray());
        Assert.Equal("search_document", request.RootElement.GetProperty("input_type").GetString());
        Assert.Equal("image_url", part.GetProperty("type").GetString());
        Assert.Equal(
            $"data:image/jpeg;base64,{Convert.ToBase64String(jpeg)}",
            part.GetProperty("image_url").GetProperty("url").GetString());
        Assert.False(item.TryGetProperty("inline_data", out _));
    }

    [Fact]
    public async Task Outbound_calls_run_in_parallel()
    {
        var active = 0;
        var maximumActive = 0;
        using var handler = new RecordingHandler(_ => JsonResponse())
        {
            BeforeResponse = async cancellationToken =>
            {
                var current = Interlocked.Increment(ref active);
                RecordMaximum(ref maximumActive, current);
                try
                {
                    await Task.Delay(100, cancellationToken);
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            },
        };
        using var http = new HttpClient(handler);
        var provider = new OpenRouterEmbeddingProvider(http, Options());

        await Task.WhenAll(
            provider.EmbedTextAsync("first", CancellationToken.None),
            provider.EmbedTextAsync("second", CancellationToken.None));

        Assert.Equal(2, maximumActive);
    }

    [Fact]
    public async Task Provider_execution_time_is_bounded()
    {
        using var handler = new RecordingHandler(_ => JsonResponse())
        {
            BeforeResponse = cancellationToken => Task.Delay(TimeSpan.FromSeconds(2), cancellationToken),
        };
        using var http = new HttpClient(handler);
        var provider = new OpenRouterEmbeddingProvider(http, Options(timeoutSeconds: 1));

        await Assert.ThrowsAsync<EmbeddingProviderException>(() =>
            provider.EmbedTextAsync("forest", CancellationToken.None));
    }

    [Fact]
    public async Task Caller_cancellation_is_not_misreported_as_a_provider_failure()
    {
        using var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))
        {
            BeforeResponse = cancellationToken => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken),
        };
        using var http = new HttpClient(handler);
        var provider = new OpenRouterEmbeddingProvider(http, Options());
        using var cancellation = new CancellationTokenSource(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.EmbedTextAsync("forest", cancellation.Token));
    }

    [Fact]
    public async Task Provider_rate_limits_become_a_sanitized_failure()
    {
        using var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("provider payload must not escape"),
        });
        using var http = new HttpClient(handler);
        var provider = new OpenRouterEmbeddingProvider(http, Options());

        var failure = await Assert.ThrowsAsync<EmbeddingProviderException>(() =>
            provider.EmbedTextAsync("forest", CancellationToken.None));

        Assert.DoesNotContain("provider payload", failure.Message);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"data\":[null]}")]
    [InlineData("{}")]
    [InlineData("{\"data\":null}")]
    [InlineData("{\"data\":[]}")]
    [InlineData("{\"data\":[{}]}")]
    [InlineData("{\"data\":[{\"embedding\":{}}]}")]
    [InlineData("{\"data\":[{\"embedding\":[]}]}")]
    [InlineData("{\"data\":[{\"embedding\":[]},{\"embedding\":[]}]}")]
    [InlineData("{\"data\":[{\"embedding\":[1e999]}]}")]
    [InlineData("{\"data\":[{\"embedding\":[\"NaN\"]}]}")]
    public async Task Invalid_provider_payloads_are_rejected_without_leaking_parser_or_vector_details(string payload)
    {
        using var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        });
        using var http = new HttpClient(handler);
        var provider = new OpenRouterEmbeddingProvider(http, Options());

        await Assert.ThrowsAsync<EmbeddingProviderException>(() =>
            provider.EmbedTextAsync("forest", CancellationToken.None));
    }

    private static void RecordMaximum(ref int maximum, int current)
    {
        while (true)
        {
            var observed = Volatile.Read(ref maximum);
            if (current <= observed || Interlocked.CompareExchange(ref maximum, current, observed) == observed)
            {
                return;
            }
        }
    }

    private static EmbeddingOptions Options(int timeoutSeconds = 20) => new()
    {
        ApiKey = "secret-key",
        BaseEndpoint = "https://openrouter.ai/api",
        TimeoutSeconds = timeoutSeconds,
    };

    private static HttpResponseMessage JsonResponse()
    {
        var values = Enumerable.Repeat(0.25f, 1536).ToArray();
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                model = "cohere/embed-5-fast",
                data = new[] { new { index = 0, @object = "embedding", embedding = values } },
            }), Encoding.UTF8, "application/json"),
        };
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        public string Body { get; private set; } = string.Empty;
        public string RequestUri { get; private set; } = string.Empty;
        public string? Authorization { get; private set; }
        public Func<CancellationToken, Task>? BeforeResponse { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri!.ToString();
            Authorization = request.Headers.Authorization?.ToString();
            Body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            if (BeforeResponse is not null)
            {
                await BeforeResponse(cancellationToken);
            }

            return response(request);
        }
    }
}
