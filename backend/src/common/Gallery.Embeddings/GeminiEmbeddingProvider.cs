using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Gallery.Embeddings;

public sealed class GeminiEmbeddingProvider(HttpClient http, EmbeddingOptions options) : IEmbeddingProvider
{
    private readonly SemaphoreSlim gate = new(options.MaxConcurrency, options.MaxConcurrency);

    public Task<EmbeddingResult> EmbedTextAsync(string query, CancellationToken cancellationToken) =>
        EmbedAsync(new { text = query }, cancellationToken);

    public Task<EmbeddingResult> EmbedImageAsync(
        ReadOnlyMemory<byte> jpegDerivative,
        CancellationToken cancellationToken) =>
        EmbedAsync(new
        {
            inline_data = new
            {
                mime_type = "image/jpeg",
                data = Convert.ToBase64String(jpegDerivative.Span),
            },
        }, cancellationToken);

    private async Task<EmbeddingResult> EmbedAsync(object part, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));

        try
        {
            await gate.WaitAsync(timeout.Token);
            try
            {
                return await SendAsync(part, timeout.Token);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new EmbeddingProviderException("The embedding provider timed out.", innerException: exception);
        }
        catch (HttpRequestException exception)
        {
            throw new EmbeddingProviderException(
                "The embedding provider is temporarily unavailable.",
                innerException: exception);
        }
        catch (JsonException exception)
        {
            throw new EmbeddingProviderException(
                "The embedding provider returned an invalid response.",
                innerException: exception);
        }
    }

    private async Task<EmbeddingResult> SendAsync(object part, CancellationToken cancellationToken)
    {
        var endpoint = new Uri(
            new Uri(options.BaseEndpoint.TrimEnd('/') + '/'),
            $"v1beta/models/{Uri.EscapeDataString(options.Model)}:embedContent");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Add("x-goog-api-key", options.ApiKey);
        request.Content = new StringContent(
            JsonSerializer.Serialize(new
            {
                model = $"models/{options.Model}",
                content = new { parts = new[] { part } },
                output_dimensionality = options.Dimensions,
            }),
            Encoding.UTF8,
            new MediaTypeHeaderValue("application/json"));

        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new EmbeddingProviderException("The embedding provider is temporarily unavailable.");
        }

        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new EmbeddingProviderException("The embedding provider returned an invalid response.");
        }

        JsonElement embedding;
        if (root.TryGetProperty("embedding", out var single))
        {
            if (single.ValueKind != JsonValueKind.Object)
            {
                throw new EmbeddingProviderException("The embedding provider returned an invalid response.");
            }

            embedding = single;
        }
        else if (root.TryGetProperty("embeddings", out var multiple) &&
                 multiple.ValueKind == JsonValueKind.Array &&
                 multiple.GetArrayLength() == 1 &&
                 multiple[0].ValueKind == JsonValueKind.Object)
        {
            embedding = multiple[0];
        }
        else
        {
            throw new EmbeddingProviderException("The embedding provider returned an invalid response.");
        }

        if (!embedding.TryGetProperty("values", out var vector) || vector.ValueKind != JsonValueKind.Array)
        {
            throw new EmbeddingProviderException("The embedding provider returned an invalid response.");
        }

        var values = vector
            .EnumerateArray()
            .Select(value =>
            {
                if (value.ValueKind != JsonValueKind.Number ||
                    !value.TryGetSingle(out var number) ||
                    !float.IsFinite(number))
                {
                    throw new EmbeddingProviderException("The embedding provider returned an invalid vector.");
                }

                return number;
            })
            .ToArray();

        if (values.Length != options.Dimensions)
        {
            throw new EmbeddingProviderException("The embedding provider returned an invalid vector size.");
        }

        return new EmbeddingResult(options.Model, options.Dimensions, values);
    }
}
