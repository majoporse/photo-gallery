using System.Net;
using System.Net.Http.Json;
using Gallery.Application.Gallery;
using Gallery.Embeddings;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gallery.Api.Tests;

public sealed class SearchEndpointTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task Search_trims_unicode_text_and_uses_the_configured_model_and_default_limit()
    {
        var provider = new RecordingEmbeddingProvider();
        var queries = new RecordingGalleryQueries { SearchResults = [Summary()] };
        using var client = Factory(provider, queries).CreateClient();

        var response = await client.GetAsync("/api/v1/search?q=%20modr%C3%BD%20les%20");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("modrý les", provider.TextQueries.Single());
        Assert.Equal(0, provider.ImageCalls);
        Assert.Equal("gemini-embedding-2", queries.SearchModel);
        Assert.Equal(24, queries.SearchLimit);
        Assert.Same(provider.Result.Values, queries.SearchVector);
        Assert.NotNull(response.Content.Headers.ContentType);
        Assert.Equal("application/json", response.Content.Headers.ContentType.MediaType);
        var photos = await response.Content.ReadFromJsonAsync<PhotoSummary[]>();
        var photo = Assert.Single(photos!);
        var expected = Summary();
        Assert.Equal(expected.Id, photo.Id);
        Assert.Equal(expected.Sha256, photo.Sha256);
        Assert.Equal(expected.Width, photo.Width);
        Assert.Equal(expected.Height, photo.Height);
        Assert.Equal(expected.AvailableWidths, photo.AvailableWidths);
        Assert.Equal(expected.DominantColor, photo.DominantColor);
        Assert.Equal(expected.Title, photo.Title);
        Assert.Equal(expected.AltText, photo.AltText);
        Assert.Equal(expected.TakenAt, photo.TakenAt);
        Assert.Equal(expected.FeaturedRank, photo.FeaturedRank);
    }

    private static PhotoSummary Summary() => new(
        "photo-1",
        new string('a', 64),
        1600,
        1000,
        [320, 640, 1280],
        "#334455",
        "Forest",
        "Pine trees beside a lake",
        new DateTimeOffset(2026, 10, 25, 9, 0, 0, TimeSpan.Zero),
        7);

    [Theory]
    [InlineData("", "q")]
    [InlineData("q=%20%20", "q")]
    [InlineData("q=a", "q")]
    [InlineData("q=%21%21", "q")]
    [InlineData("q=valid&limit=0", "limit")]
    [InlineData("q=valid&limit=61", "limit")]
    public async Task Invalid_search_parameters_return_camel_case_validation_problems(
        string parameters,
        string field)
    {
        var provider = new RecordingEmbeddingProvider();
        using var client = Factory(provider, new RecordingGalleryQueries()).CreateClient();

        var response = await client.GetAsync($"/api/v1/search?{parameters}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<ValidationProblem>();
        Assert.Contains(field, problem!.Errors.Keys);
        Assert.Empty(provider.TextQueries);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(61)]
    public async Task Similar_rejects_invalid_limits(int limit)
    {
        var provider = new RecordingEmbeddingProvider();
        using var client = Factory(provider, new RecordingGalleryQueries()).CreateClient();

        var response = await client.GetAsync($"/api/v1/photos/known/similar?limit={limit}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Empty(provider.TextQueries);
    }

    [Fact]
    public async Task Text_search_has_a_dedicated_per_ip_rate_limit()
    {
        var provider = new RecordingEmbeddingProvider();
        var queries = new RecordingGalleryQueries();
        using var client = Factory(provider, queries, builder =>
        {
            builder.UseSetting("Search:PermitLimit", "1");
            builder.UseSetting("Search:WindowSeconds", "60");
        }).CreateClient();

        var first = await client.GetAsync("/api/v1/search?q=forest");
        var limited = await client.GetAsync("/api/v1/search?q=forest");
        var home = await client.GetAsync("/api/v1/home");
        var similar = await client.GetAsync("/api/v1/photos/known/similar");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("application/problem+json", limited.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        Assert.Equal(HttpStatusCode.OK, similar.StatusCode);
        Assert.Single(provider.TextQueries);
    }

    [Fact]
    public async Task Provider_failures_become_sanitized_temporary_unavailable_problem_details()
    {
        var provider = new RecordingEmbeddingProvider { Fail = true };
        using var client = Factory(provider, new RecordingGalleryQueries()).CreateClient();

        var response = await client.GetAsync("/api/v1/search?q=forest");
        var content = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("temporarily unavailable", content);
        Assert.DoesNotContain("secret provider payload", content);
    }

    [Fact]
    public async Task Similar_distinguishes_empty_results_from_an_unknown_photo_without_inference()
    {
        var provider = new RecordingEmbeddingProvider { Fail = true };
        var queries = new RecordingGalleryQueries { MissingPhotoId = "missing" };
        using var client = Factory(provider, queries).CreateClient();

        var known = await client.GetAsync("/api/v1/photos/known/similar");
        var body = await known.Content.ReadFromJsonAsync<PhotoSummary[]>();

        Assert.Equal(HttpStatusCode.OK, known.StatusCode);
        Assert.NotNull(body);
        Assert.Empty(body);
        Assert.Equal(24, queries.SimilarLimit);

        var maximum = await client.GetAsync("/api/v1/photos/known/similar?limit=60");
        Assert.Equal(HttpStatusCode.OK, maximum.StatusCode);
        Assert.Equal(60, queries.SimilarLimit);

        var missing = await client.GetAsync("/api/v1/photos/missing/similar");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("application/problem+json", missing.Content.Headers.ContentType?.MediaType);
        Assert.Empty(provider.TextQueries);
        Assert.Equal(0, provider.ImageCalls);
    }

    [Fact]
    public async Task Overlong_queries_are_rejected_before_provider_inference()
    {
        var provider = new RecordingEmbeddingProvider();
        using var client = Factory(provider, new RecordingGalleryQueries()).CreateClient();

        var response = await client.GetAsync($"/api/v1/search?q={new string('a', 201)}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(provider.TextQueries);
    }

    private WebApplicationFactory<Program> Factory(
        RecordingEmbeddingProvider provider,
        RecordingGalleryQueries queries,
        Action<Microsoft.AspNetCore.Hosting.IWebHostBuilder>? configure = null) =>
        factory.WithWebHostBuilder(builder =>
        {
            configure?.Invoke(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IEmbeddingProvider>();
                services.AddSingleton<IEmbeddingProvider>(provider);
                services.RemoveAll<IPublicGalleryQueries>();
                services.AddSingleton<IPublicGalleryQueries>(queries);
            });
        });

    private sealed record ValidationProblem(Dictionary<string, string[]> Errors);

    private sealed class RecordingEmbeddingProvider : IEmbeddingProvider
    {
        public EmbeddingResult Result { get; } = new(
            "gemini-embedding-2",
            1536,
            Enumerable.Repeat(0.25f, 1536).ToArray());
        public List<string> TextQueries { get; } = [];
        public int ImageCalls { get; private set; }
        public bool Fail { get; init; }

        public Task<EmbeddingResult> EmbedTextAsync(string query, CancellationToken cancellationToken)
        {
            if (Fail)
            {
                throw new EmbeddingProviderException("secret provider payload");
            }

            TextQueries.Add(query);
            return Task.FromResult(Result);
        }

        public Task<EmbeddingResult> EmbedImageAsync(
            ReadOnlyMemory<byte> jpegDerivative,
            CancellationToken cancellationToken)
        {
            ImageCalls++;
            return Task.FromResult(Result);
        }
    }

    private sealed class RecordingGalleryQueries : IPublicGalleryQueries
    {
        public string? SearchModel { get; private set; }
        public IReadOnlyList<float>? SearchVector { get; private set; }
        public int SearchLimit { get; private set; }
        public int SimilarLimit { get; private set; }
        public string? MissingPhotoId { get; init; }
        public IReadOnlyList<PhotoSummary> SearchResults { get; init; } = [];

        public Task<IReadOnlyList<PhotoSummary>> SearchAsync(
            string modelId,
            IReadOnlyList<float> vector,
            int limit,
            CancellationToken cancellationToken)
        {
            SearchModel = modelId;
            SearchVector = vector;
            SearchLimit = limit;
            return Task.FromResult(SearchResults);
        }

        public Task<IReadOnlyList<PhotoSummary>?> GetSimilarAsync(
            string id,
            int limit,
            CancellationToken cancellationToken)
        {
            SimilarLimit = limit;
            return Task.FromResult<IReadOnlyList<PhotoSummary>?>(
                id == MissingPhotoId ? null : []);
        }

        public Task<PagedResult<CollectionSummary>> ListCollectionsAsync(
            int page,
            int pageSize,
            CancellationToken cancellationToken) =>
            Task.FromResult(new PagedResult<CollectionSummary>([], page, pageSize, 0));

        public Task<CollectionSummary?> GetCollectionAsync(string slug, CancellationToken cancellationToken) =>
            Task.FromResult<CollectionSummary?>(null);

        public Task<PagedResult<PhotoSummary>?> ListPhotosAsync(
            string slug,
            int page,
            int pageSize,
            CancellationToken cancellationToken) =>
            Task.FromResult<PagedResult<PhotoSummary>?>(new PagedResult<PhotoSummary>([], page, pageSize, 0));

        public Task<PhotoDetail?> GetPhotoAsync(string id, CancellationToken cancellationToken) =>
            Task.FromResult<PhotoDetail?>(null);

        public Task<HomeFeed> GetHomeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new HomeFeed([], []));

        public Task<IReadOnlyList<PhotoSummary>> GetIntroAsync(
            int count,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PhotoSummary>>([]);
    }
}
