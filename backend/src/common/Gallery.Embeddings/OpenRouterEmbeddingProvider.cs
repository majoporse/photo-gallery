using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Gallery.Embeddings;

public sealed class OpenRouterEmbeddingProvider(HttpClient http, EmbeddingOptions options) : IEmbeddingProvider
{
    public Task<EmbeddingResult> EmbedTextAsync(string query, CancellationToken cancellationToken) =>
        EmbedAsync(query, "search_query", cancellationToken);

    public Task<EmbeddingResult> EmbedImageAsync(
        ReadOnlyMemory<byte> jpegDerivative,
        CancellationToken cancellationToken) =>
        EmbedAsync(new[]
        {
            new
            {
                content = new[]
                {
                    new
                    {
                        type = "image_url",
                        image_url = new
                        {
                            url = $"data:image/jpeg;base64,{Convert.ToBase64String(jpegDerivative.Span)}",
                        },
                    },
                },
            },
        }, "search_document", cancellationToken);

    private async Task<EmbeddingResult> EmbedAsync(object input, string inputType, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));

        try
        {
            return await SendAsync(input, inputType, timeout.Token);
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

    private async Task<EmbeddingResult> SendAsync(object input, string inputType, CancellationToken cancellationToken)
    {
        var endpoint = new Uri(new Uri(options.BaseEndpoint.TrimEnd('/') + '/'), "v1/embeddings");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        request.Content = new StringContent(
            JsonSerializer.Serialize(new
            {
                model = options.Model,
                input,
                input_type = inputType,
                dimensions = options.Dimensions,
                encoding_format = "float",
                provider = new
                {
                    allow_fallbacks = false,
                    require_parameters = true,
                    data_collection = "deny",
                },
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
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array ||
            data.GetArrayLength() != 1 ||
            data[0].ValueKind != JsonValueKind.Object ||
            !data[0].TryGetProperty("embedding", out var vector) ||
            vector.ValueKind != JsonValueKind.Array)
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
