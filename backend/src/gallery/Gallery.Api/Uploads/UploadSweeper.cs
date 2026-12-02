using Gallery.Application.Storage;
using Gallery.Application.Uploads;
using Gallery.Contracts.Uploads;
using Gallery.Domain.Uploads;
using Gallery.Infrastructure.Uploads;
using Gallery.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gallery.Api.Uploads;

/// <summary>
/// Repair and housekeeping, not the processing trigger. A new upload is picked
/// up the moment the queue notifies the worker's listener; this only fixes what
/// a queue cannot see — a publish that failed after the row was written, a reply
/// that never came back, abandoned bytes, old rows.
///
/// It is also the only place an upload is given up on for silence. Attempts are
/// counted on the row because the worker cannot write it, and the decision to
/// stop trying belongs to the process that owns the table.
/// </summary>
public sealed class UploadSweeper(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<UploadSweeper> logger) : BackgroundService
{
    // Two cadences because the jobs have nothing in common: a stranded message
    // should not wait minutes, and deleting month-old rows every 30 seconds is
    // pointless work.
    private static readonly TimeSpan RecoveryInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HousekeepingInterval = TimeSpan.FromHours(1);

    private static readonly TimeSpan AbandonedAfter = TimeSpan.FromHours(24);
    private static readonly TimeSpan StaleUploadedAfter = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan StaleQueuedAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan KeepSucceeded = TimeSpan.FromDays(7);
    private static readonly TimeSpan KeepRejected = TimeSpan.FromDays(30);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(
            RunAsync(RecoveryInterval, RecoverAsync, stoppingToken),
            RunAsync(HousekeepingInterval, HousekeepAsync, stoppingToken));

    private async Task RunAsync(
        TimeSpan interval,
        Func<CancellationToken, Task> work,
        CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(interval);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await work(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Upload maintenance failed; trying again in {Interval}.", interval);
            }

            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Re-publishes work whose message was never written or never answered. The
    /// handler is idempotent, so a duplicate costs a re-render that overwrites
    /// content-addressed keys, never a second Photo.
    /// </summary>
    private async Task RecoverAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();

        var contexts = scope.ServiceProvider.GetRequiredService<IDbContextFactory<GalleryDbContext>>();
        var queue = scope.ServiceProvider.GetRequiredService<IUploadQueue>();
        var status = scope.ServiceProvider.GetRequiredService<IUploadStatusPublisher>();
        var artifacts = scope.ServiceProvider.GetRequiredService<ProcessingArtifactCleanup>();
        var now = clock.GetUtcNow();

        await using var database = await contexts.CreateDbContextAsync(cancellationToken);

        var stale = await database.Uploads
            .Where(upload =>
                (upload.Status == UploadStatus.Uploaded && upload.UpdatedAt < now - StaleUploadedAfter)
                || (upload.Status == UploadStatus.Queued && upload.UpdatedAt < now - StaleQueuedAfter))
            .OrderBy(upload => upload.UpdatedAt)
            .Take(100)
            .ToListAsync(cancellationToken);

        var rejected = new List<UploadView>();

        foreach (var upload in stale)
        {
            await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
            await ProcessingArtifactCleanup.AcquireAsync(database, cancellationToken);
            await database.Entry(upload).ReloadAsync(cancellationToken);
            if (upload.IsTerminal)
            {
                continue;
            }

            // RecordFailure counts this as an attempt; when none is left the
            // upload is rejected here rather than waiting for an answer that is
            // not coming.
            var exhausted = upload.RecordFailure(SilenceReason, now);
            if (exhausted)
            {
                upload.Reject(UploadRejection.ProcessingFailed, now);
                await CleanupArtifacts(artifacts, upload.Id, upload.ObjectKey, database, cancellationToken);
            }
            else
            {
                await queue.PublishAsync(
                    new ProcessUpload(upload.Id, upload.PhotoId, upload.ObjectKey, upload.FileName),
                    cancellationToken);
                upload.Requeue(now);
            }

            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            if (exhausted)
            {
                rejected.Add(UploadViews.From(upload));
            }
        }

        foreach (var view in rejected)
        {
            await status.PublishAsync(view, cancellationToken);
        }
    }

    private async Task HousekeepAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();

        var contexts = scope.ServiceProvider.GetRequiredService<IDbContextFactory<GalleryDbContext>>();
        var artifacts = scope.ServiceProvider.GetRequiredService<ProcessingArtifactCleanup>();
        var status = scope.ServiceProvider.GetRequiredService<IUploadStatusPublisher>();
        var now = clock.GetUtcNow();

        await using var database = await contexts.CreateDbContextAsync(cancellationToken);

        var abandoned = await database.Uploads
            .Where(upload =>
                (upload.Status == UploadStatus.Pending || upload.Status == UploadStatus.Uploaded)
                && upload.CreatedAt < now - AbandonedAfter)
            .OrderBy(upload => upload.CreatedAt)
            .Take(200)
            .ToListAsync(cancellationToken);

        var expired = new List<UploadView>();

        foreach (var upload in abandoned)
        {
            await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
            await ProcessingArtifactCleanup.AcquireAsync(database, cancellationToken);
            await database.Entry(upload).ReloadAsync(cancellationToken);
            if (upload.IsTerminal)
            {
                continue;
            }

            await CleanupArtifacts(artifacts, upload.Id, upload.ObjectKey, database, cancellationToken);
            upload.Expire(now);
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            expired.Add(UploadViews.From(upload));
        }

        foreach (var view in expired)
        {
            await status.PublishAsync(view, cancellationToken);
        }

        await database.Uploads
            .Where(upload => upload.Status == UploadStatus.Succeeded
                && upload.CompletedAt < now - KeepSucceeded)
            .ExecuteDeleteAsync(cancellationToken);

        await database.Uploads
            .Where(upload => (upload.Status == UploadStatus.Rejected || upload.Status == UploadStatus.Expired)
                && upload.CompletedAt < now - KeepRejected)
            .ExecuteDeleteAsync(cancellationToken);
    }

    private Task CleanupArtifacts(
        ProcessingArtifactCleanup artifacts,
        string uploadId,
        string originalKey,
        GalleryDbContext database,
        CancellationToken cancellationToken) =>
        artifacts.CleanupInTransactionAsync(database, uploadId, originalKey, originalSha256: null, cancellationToken);

    private const string SilenceReason = "The worker did not report back in time.";
}
