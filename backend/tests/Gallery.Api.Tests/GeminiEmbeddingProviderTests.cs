using System.Net;
using System.Text;
using System.Text.Json;
using Gallery.Embeddings;

namespace Gallery.Api.Tests;

public sealed class GeminiEmbeddingProviderTests
{
    [Fact]
    public async Task Text_inference_sends_only_the_query_with_the_configured_model_and_dimensions()
    {
        using var handler = new RecordingHandler(_ => JsonResponse(new
        {
            embedding = new { values = Enumerable.Repeat(0.25f, 1536).ToArray() },
        }));
        using var http = new HttpClient(handler);
        var provider = new GeminiEmbeddingProvider(http, Options());

        var result = await provider.EmbedTextAsync("modrý les", CancellationToken.None);

        Assert.Equal("gemini-embedding-2", result.ModelId);
        Assert.Equal(1536, result.Dimensions);
        Assert.Equal(1536, result.Values.Count);
        Assert.Equal("secret-key", handler.ApiKey);
        Assert.DoesNotContain("secret-key", handler.RequestUri);
        Assert.EndsWith("/v1beta/models/gemini-embedding-2:embedContent", handler.RequestUri);

        using var request = JsonDocument.Parse(handler.Body);
        var root = request.RootElement;
        Assert.Equal("models/gemini-embedding-2", root.GetProperty("model").GetString());
        Assert.Equal(1536, root.GetProperty("output_dimensionality").GetInt32());
        var parts = root.GetProperty("content").GetProperty("parts");
        var part = Assert.Single(parts.EnumerateArray());
        Assert.Equal("modrý les", part.GetProperty("text").GetString());
        Assert.False(part.TryGetProperty("inline_data", out _));
    }

    [Fact]
    public async Task Image_inference_sends_one_inline_jpeg_and_validates_the_current_multimodal_response()
    {
        using var handler = new RecordingHandler(_ => JsonResponse(new
        {
            embeddings = new[]
            {
                new { values = Enumerable.Repeat(0.5f, 1536).ToArray() },
            },
        }));
        using var http = new HttpClient(handler);
        var provider = new GeminiEmbeddingProvider(http, Options());
        var jpeg = new byte[] { 1, 2, 3, 4 };

        var result = await provider.EmbedImageAsync(jpeg, CancellationToken.None);

        Assert.Equal(1536, result.Values.Count);
        using var request = JsonDocument.Parse(handler.Body);
        var part = Assert.Single(request.RootElement
            .GetProperty("content")
            .GetProperty("parts")
            .EnumerateArray());
        Assert.False(part.TryGetProperty("text", out _));
        var inline = part.GetProperty("inline_data");
        Assert.Equal("image/jpeg", inline.GetProperty("mime_type").GetString());
        Assert.Equal(Convert.ToBase64String(jpeg), inline.GetProperty("data").GetString());
    }

    [Fact]
    public async Task Provider_execution_time_is_bounded()
    {
        using var handler = new RecordingHandler(_ => JsonResponse(new
        {
            embedding = new { values = Enumerable.Repeat(0.25f, 1536).ToArray() },
        }))
        {
            BeforeResponse = cancellationToken => Task.Delay(TimeSpan.FromSeconds(2), cancellationToken),
        };
        using var http = new HttpClient(handler);
        var provider = new GeminiEmbeddingProvider(http, Options(timeoutSeconds: 1));

        await Assert.ThrowsAsync<EmbeddingProviderException>(() =>
            provider.EmbedTextAsync("forest", CancellationToken.None));
    }

    [Fact]
    public async Task Caller_cancellation_is_not_misreported_as_a_provider_failure()
    {
        using var handler = new RecordingHandler(_ => JsonResponse(new { }))
        {
            BeforeResponse = cancellationToken => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken),
        };
        using var http = new HttpClient(handler);
        var provider = new GeminiEmbeddingProvider(http, Options());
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
        var provider = new GeminiEmbeddingProvider(http, Options());

        var failure = await Assert.ThrowsAsync<EmbeddingProviderException>(() =>
            provider.EmbedTextAsync("forest", CancellationToken.None));

        Assert.DoesNotContain("provider payload", failure.Message);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"embeddings\":[null]}")]
    [InlineData("{}")]
    [InlineData("{\"embedding\":[]}")]
    [InlineData("{\"embedding\":null}")]
    [InlineData("{\"embedding\":{\"values\":{}}}")]
    [InlineData("{\"embedding\":{\"values\":[]}}")]
    [InlineData("{\"embeddings\":[{\"values\":[]},{\"values\":[]}]}")]
    [InlineData("{\"embedding\":{\"values\":[1e999]}}")]
    [InlineData("{\"embedding\":{\"values\":[\"NaN\"]}}")]
    public async Task Invalid_provider_payloads_are_rejected_without_leaking_parser_or_vector_details(string payload)
    {
        using var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        });
        using var http = new HttpClient(handler);
        var provider = new GeminiEmbeddingProvider(http, Options());

        await Assert.ThrowsAsync<EmbeddingProviderException>(() =>
            provider.EmbedTextAsync("forest", CancellationToken.None));
    }

    [Fact]
    public async Task Outbound_calls_obey_the_configured_concurrency_limit()
    {
        var active = 0;
        var maximumActive = 0;
        using var handler = new RecordingHandler(_ => JsonResponse(new
        {
            embedding = new { values = Enumerable.Repeat(0.25f, 1536).ToArray() },
        }))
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
        var provider = new GeminiEmbeddingProvider(http, Options(maxConcurrency: 1));

        await Task.WhenAll(
            provider.EmbedTextAsync("first", CancellationToken.None),
            provider.EmbedTextAsync("second", CancellationToken.None));

        Assert.Equal(1, maximumActive);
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

    private static EmbeddingOptions Options(int timeoutSeconds = 20, int maxConcurrency = 2) => new()
    {
        ApiKey = "secret-key",
        BaseEndpoint = "https://generativelanguage.googleapis.com",
        TimeoutSeconds = timeoutSeconds,
        MaxConcurrency = maxConcurrency,
    };

    private static HttpResponseMessage JsonResponse(object body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
    };

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        public string Body { get; private set; } = string.Empty;
        public string RequestUri { get; private set; } = string.Empty;
        public string? ApiKey { get; private set; }
        public Func<CancellationToken, Task>? BeforeResponse { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri!.ToString();
            ApiKey = request.Headers.TryGetValues("x-goog-api-key", out var values)
                ? values.Single()
                : null;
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
