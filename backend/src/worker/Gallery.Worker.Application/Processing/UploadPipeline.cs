using System.Security.Cryptography;
using Gallery.Contracts.Uploads;
using Gallery.Domain.Uploads;
using Gallery.Embeddings;
using Gallery.Policy;
using Gallery.Worker.Application.Storage;

namespace Gallery.Worker.Application.Processing;

/// <summary>
/// Upload is the only operation that touches bytes: validate, then render and
/// store the derivative ladder from the object the browser already put in the
/// private bucket. The original is never rewritten, so the archival master is
/// exactly the bytes that were uploaded.
/// </summary>
public sealed class UploadPipeline(
    IObjectStore store,
    IImageProcessor processor,
    IImageFormatDetector detector,
    IEmbeddingProvider embeddings,
    int maxParallelRenders = 2)
{
    // Each slot holds one 2048px encode and its pixel cache. The host sets this
    // from Uploads:MaxParallelRenders (default 2) to match the container's CPU
    // and memory limits; the chart keeps all three in step.
    private readonly SemaphoreSlim _concurrency = CreateConcurrency(maxParallelRenders);

    private static SemaphoreSlim CreateConcurrency(int maxParallelRenders)
    {
        if (maxParallelRenders < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxParallelRenders),
                maxParallelRenders,
                "Uploads:MaxParallelRenders must be at least 1.");
        }

        return new SemaphoreSlim(maxParallelRenders, maxParallelRenders);
    }

    public async Task<UploadResult> ProcessAsync(
        string photoId,
        string fileName,
        long contentLength,
        Stream content,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(photoId);

        if (contentLength <= 0)
        {
            return UploadResult.Failed(UploadRejection.CorruptImage);
        }

        if (contentLength > UploadPolicy.MaxBytes)
        {
            return UploadResult.Failed(UploadRejection.FileTooLarge);
        }

        var bytes = await ReadBoundedAsync(content, cancellationToken);

        var format = detector.Detect(bytes);
        if (format is null)
        {
            return UploadResult.Failed(UploadRejection.UnsupportedFormat);
        }

        ImageMetadata metadata;
        try
        {
            using var source = new MemoryStream(bytes, writable: false);
            metadata = processor.ReadMetadata(source);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return UploadResult.Failed(UploadRejection.CorruptImage);
        }

        if (Math.Max(metadata.Width, metadata.Height) < UploadPolicy.MinLongEdge)
        {
            return UploadResult.Failed(UploadRejection.TooSmall);
        }

        if ((long)metadata.Width * metadata.Height > UploadPolicy.MaxPixels)
        {
            return UploadResult.Failed(UploadRejection.DimensionsTooLarge);
        }

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var originalKey = $"{photoId}/{UploadPolicy.SafeFileName(fileName)}";
        var derivativeKeys = new List<string>(UploadPolicy.Ladder.Count * UploadPolicy.Formats.Count);
        byte[]? embeddingJpeg = null;

        await _concurrency.WaitAsync(cancellationToken);
        try
        {
            using var source = new MemoryStream(bytes, writable: false);
            foreach (var derivative in processor.Render(source, UploadPolicy.Ladder, UploadPolicy.Formats))
            {
                embeddingJpeg ??= derivative.Format == DerivativeFormat.Jpeg ? derivative.Bytes : null;
                var key = DerivativeKeys.For(sha256, derivative);
                using var buffer = new MemoryStream(derivative.Bytes, writable: false);
                await store.PutAsync(
                    ObjectBucket.Public,
                    key,
                    buffer,
                    derivative.ContentType,
                    DerivativeKeys.ImmutableCache,
                    cancellationToken);
                derivativeKeys.Add(key);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ProcessingFailure.Tag(exception, sha256);
            throw;
        }
        finally
        {
            _concurrency.Release();
        }

        EmbeddingResult embedding;
        try
        {
            if (embeddingJpeg is null)
            {
                using var source = new MemoryStream(bytes, writable: false);
                embeddingJpeg = processor.Render(
                    source,
                    [Math.Min(UploadPolicy.Ladder[0], metadata.Width)],
                    [DerivativeFormat.Jpeg]).Single().Bytes;
            }

            embedding = await embeddings.EmbedImageAsync(embeddingJpeg, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ProcessingFailure.Tag(exception, sha256);
            throw;
        }

        return UploadResult.Success(new ProcessedPhoto(
            originalKey,
            sha256,
            metadata.Width,
            metadata.Height,
            metadata.ExifJson,
            metadata.DominantColor,
            derivativeKeys,
            new ProcessedEmbedding(embedding.ModelId, embedding.Dimensions, embedding.Values)));
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream content, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        long total = 0;

        int read;
        while ((read = await content.ReadAsync(chunk, cancellationToken)) > 0)
        {
            total += read;
            if (total > UploadPolicy.MaxBytes)
            {
                throw new InvalidOperationException("Upload exceeded the declared size while streaming.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
