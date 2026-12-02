using Gallery.Application.Storage;
using Gallery.Domain.Uploads;
using Gallery.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Gallery.Infrastructure.Uploads;

public sealed class ProcessingArtifactCleanup(
    ProcessingArtifactCleaner cleaner,
    ILogger<ProcessingArtifactCleanup> logger)
{
    public static Task AcquireAsync(GalleryDbContext database, CancellationToken cancellationToken) =>
        database.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(0)", cancellationToken);

    public async Task CleanupInTransactionAsync(
        GalleryDbContext database,
        string uploadId,
        string originalKey,
        string? originalSha256,
        CancellationToken cancellationToken)
    {
        var sharedPhotoHashes = (await database.Photos
                .IgnoreQueryFilters()
                .Select(photo => photo.OriginalSha256)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        var inFlightOriginalKeys = await database.Uploads
            .Where(upload => upload.Id != uploadId &&
                (upload.Status == UploadStatus.Pending ||
                 upload.Status == UploadStatus.Uploaded ||
                 upload.Status == UploadStatus.Queued))
            .Select(upload => upload.ObjectKey)
            .ToListAsync(cancellationToken);
        var failures = await cleaner.CleanupAsync(
            originalKey,
            originalSha256,
            sharedPhotoHashes,
            inFlightOriginalKeys,
            cancellationToken);

        foreach (var failure in failures)
        {
            logger.LogError(
                failure.Exception,
                "Could not delete processing artifact {Bucket}/{Key} for Upload {UploadId}.",
                failure.Bucket,
                failure.Key,
                uploadId);
        }
    }
}
