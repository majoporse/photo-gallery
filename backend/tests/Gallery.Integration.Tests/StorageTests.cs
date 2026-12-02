using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;
using Gallery.Worker.Application.Storage;
using Gallery.Domain.Uploads;
using Gallery.Embeddings;
using Gallery.Worker.Infrastructure.Storage;
using Gallery.Policy;
using Gallery.Worker.Application.Processing;
using ImageMagick;
using Microsoft.Extensions.Options;

namespace Gallery.Integration.Tests;

[CollectionDefinition(nameof(SeaweedCollection))]
public sealed class SeaweedCollection : ICollectionFixture<SeaweedFixture>;

[Collection(nameof(SeaweedCollection))]
public sealed class StorageTests(SeaweedFixture fixture)
{
    [Fact]
    public async Task Upload_renders_the_whole_ladder_for_a_stored_original()
    {
        var pipeline = CreatePipeline();
        var bytes = CreateJpeg(width: 1600, height: 1000);
        var store = CreateStore();

        // The browser has already PUT the original; the pipeline only reads it
        // and never rewrites the archival master.
        await store.PutAsync(
            ObjectBucket.Private,
            "photo-fixture/iceland.jpg",
            new MemoryStream(bytes),
            ImageFormats.JpegMediaType,
            cacheControl: null,
            default);

        var result = await Process(pipeline, bytes, "iceland.jpg");

        Assert.True(result.Succeeded);
        var photo = result.Photo!;
        Assert.Equal(1600, photo.Width);
        Assert.Equal(1000, photo.Height);

        // 1600px original: 320, 640 and 1280 survive; 2048 is skipped, not upscaled.
        Assert.Equal(3 * 3, photo.DerivativeKeys.Count);
        Assert.DoesNotContain(photo.DerivativeKeys, key => key.Contains("2048w", StringComparison.Ordinal));

        Assert.Equal("photo-fixture/iceland.jpg", photo.OriginalKey);
        Assert.True(await store.ExistsAsync(ObjectBucket.Private, photo.OriginalKey, default));

        foreach (var key in photo.DerivativeKeys)
        {
            Assert.True(await store.ExistsAsync(ObjectBucket.Public, key, default), key);
        }
    }

    [Fact]
    public async Task The_same_bytes_produce_identical_keys_and_no_new_objects()
    {
        var pipeline = CreatePipeline();
        var bytes = CreateJpeg(width: 900, height: 600);

        var first = await Process(pipeline, bytes, "same.jpg");

        using var client = fixture.CreateClient();
        var afterFirst = await CountObjectsAsync(client);

        var second = await Process(pipeline, bytes, "same.jpg");
        var afterSecond = await CountObjectsAsync(client);

        Assert.Equal(first.Photo!.DerivativeKeys, second.Photo!.DerivativeKeys);
        Assert.Equal(first.Photo.OriginalSha256, second.Photo.OriginalSha256);
        Assert.Equal(afterFirst, afterSecond);
    }

    private async Task<int> CountObjectsAsync(IAmazonS3 client)
    {
        var listed = await client.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = fixture.Options.PublicBucket,
        });

        return listed.S3Objects.Count;
    }

    [Fact]
    public async Task Content_wins_over_the_file_extension()
    {
        // A PNG named .jpg is still a PNG: validation, hashing and rendering read
        // the bytes, and the name only decides where the object is stored.
        var pipeline = CreatePipeline();
        using var image = new MagickImage(MagickColors.SeaGreen, 800, 600);
        var bytes = image.ToByteArray(MagickFormat.Png);

        var result = await Process(pipeline, bytes, "lie.jpg");

        Assert.True(result.Succeeded);
        Assert.Equal(2 * 3, result.Photo!.DerivativeKeys.Count);
        Assert.Equal(
            Convert.ToHexStringLower(SHA256.HashData(bytes)),
            result.Photo.OriginalSha256);
    }

    [Fact]
    public async Task A_renamed_tiff_is_accepted_whatever_it_is_called()
    {
        var pipeline = CreatePipeline();
        using var image = new MagickImage(MagickColors.Khaki, 900, 700);
        var bytes = image.ToByteArray(MagickFormat.Tiff);

        var result = await Process(pipeline, bytes, "scan.tiff");

        Assert.True(result.Succeeded);
    }

    [Theory]
    [InlineData("animation.gif", MagickFormat.Gif)]
    [InlineData("scan.tif", MagickFormat.Tiff)]
    [InlineData("sketch.bmp", MagickFormat.Bmp)]
    public async Task Every_detected_image_format_is_accepted(string fileName, MagickFormat magickFormat)
    {
        var pipeline = CreatePipeline();
        using var image = new MagickImage(MagickColors.SeaShell, 800, 600);
        var bytes = image.ToByteArray(magickFormat);

        var result = await Process(pipeline, bytes, fileName);

        Assert.True(result.Succeeded);
        Assert.Equal(6, result.Photo!.DerivativeKeys.Count);
    }

    [Fact]
    public async Task Embedding_uses_one_small_stripped_jpeg_derivative_instead_of_the_original()
    {
        var embeddings = new RecordingEmbeddingProvider();
        var pipeline = CreatePipeline(embeddings);
        var original = CreateJpeg(width: 1600, height: 1000);

        var result = await Process(pipeline, original, "embedding.jpg");

        Assert.True(result.Succeeded);
        var jpeg = Assert.Single(embeddings.Images);
        Assert.NotEqual(original, jpeg);
        using var derivative = new MagickImage(jpeg);
        Assert.Equal(MagickFormat.Jpeg, derivative.Format);
        Assert.True(derivative.Width <= 320);
        Assert.Null(derivative.GetExifProfile());
    }

    [Fact]
    public async Task Invalid_files_never_reach_embedding_inference()
    {
        var embeddings = new RecordingEmbeddingProvider();
        var pipeline = CreatePipeline(embeddings);
        var invalid = "not an image"u8.ToArray();

        var result = await Process(pipeline, invalid, "invalid.txt");

        Assert.Equal(UploadRejection.UnsupportedFormat, result.Rejection);
        Assert.Empty(embeddings.Images);
    }

    [Fact]
    public async Task A_tiny_image_is_rejected()
    {
        var pipeline = CreatePipeline();
        var bytes = CreateJpeg(width: 400, height: 300);

        var result = await Process(pipeline, bytes, "small.jpg");

        Assert.Equal(UploadRejection.TooSmall, result.Rejection);
    }

    [Fact]
    public async Task A_declared_length_over_the_limit_is_rejected_before_reading()
    {
        var pipeline = CreatePipeline();
        using var stream = new MemoryStream(CreateJpeg(width: 1000, height: 800));

        var result = await pipeline.ProcessAsync(
            "photo-1",
            "huge.jpg",
            UploadPolicy.MaxBytes + 1,
            stream,
            default);

        Assert.Equal(UploadRejection.FileTooLarge, result.Rejection);
    }

    [Fact]
    public async Task Derivatives_carry_an_immutable_cache_header()
    {
        // Settles the spec's open question: does SeaweedFS round-trip Cache-Control?
        var pipeline = CreatePipeline();
        var result = await Process(pipeline, CreateJpeg(width: 700, height: 500), "cached.jpg");
        var key = result.Photo!.DerivativeKeys[0];

        using var client = fixture.CreateClient();
        var metadata = await client.GetObjectMetadataAsync(fixture.Options.PublicBucket, key);

        Assert.Equal(DerivativeKeys.ImmutableCache, metadata.Headers.CacheControl);
        Assert.StartsWith($"{DerivativeKeys.Prefix}/", key, StringComparison.Ordinal);
    }

    private UploadPipeline CreatePipeline(IEmbeddingProvider? embeddings = null) => new(
        CreateStore(),
        new MagickImageProcessor(),
        new FileSignaturesImageFormatDetector(),
        embeddings ?? new DeterministicEmbeddingProvider(new EmbeddingOptions { Provider = EmbeddingOptions.Deterministic }));

    private sealed class RecordingEmbeddingProvider : IEmbeddingProvider
    {
        public List<byte[]> Images { get; } = [];

        public Task<EmbeddingResult> EmbedTextAsync(string query, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Upload processing must not embed text.");

        public Task<EmbeddingResult> EmbedImageAsync(
            ReadOnlyMemory<byte> jpegDerivative,
            CancellationToken cancellationToken)
        {
            Images.Add(jpegDerivative.ToArray());
            var values = new float[1536];
            values[0] = 1;
            return Task.FromResult(new EmbeddingResult("cohere/embed-5-fast", 1536, values));
        }
    }

    private S3ObjectStore CreateStore() => new(Options.Create(fixture.WorkerOptions));

    private static Task<UploadResult> Process(UploadPipeline pipeline, byte[] bytes, string fileName)
    {
        using var stream = new MemoryStream(bytes);
        return pipeline.ProcessAsync("photo-fixture", fileName, bytes.Length, stream, default);
    }

    private static byte[] CreateJpeg(int width, int height)
    {
        using var image = new MagickImage(MagickColors.SteelBlue, (uint)width, (uint)height);
        return image.ToByteArray(MagickFormat.Jpeg);
    }
}
