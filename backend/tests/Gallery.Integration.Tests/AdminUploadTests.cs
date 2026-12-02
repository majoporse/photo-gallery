using Gallery.Api.Uploads;
using Gallery.Application.Admin;
using Gallery.Application.Gallery;
using Gallery.Application.Storage;
using Gallery.Application.Uploads;
using Gallery.Contracts.Uploads;
using Gallery.Domain.Collections;
using Gallery.Domain.Uploads;
using Gallery.Embeddings;
using Gallery.Infrastructure.Uploads;
using Gallery.Persistence;
using Gallery.Policy;
using Gallery.Worker.Application.Processing;
using ImageMagick;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ApiStorage = Gallery.Infrastructure.Storage;
using WorkerApp = Gallery.Worker.Application.Storage;
using WorkerStorage = Gallery.Worker.Infrastructure.Storage;

namespace Gallery.Integration.Tests;

/// <summary>
/// The upload path end to end: a presigned destination, real bytes in real S3,
/// the worker's handler, the API's reply handler, real SQL. Only started for
/// tests that need both containers.
/// </summary>
public sealed class FullStackFixture : IAsyncLifetime
{
    public PostgresFixture Postgres { get; } = new();

    public SeaweedFixture Seaweed { get; } = new();

    public async Task InitializeAsync()
    {
        await Postgres.InitializeAsync();
        await Seaweed.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await Seaweed.DisposeAsync();
        await Postgres.DisposeAsync();
    }
}

[CollectionDefinition(nameof(FullStackCollection))]
public sealed class FullStackCollection : ICollectionFixture<FullStackFixture>;

[Collection(nameof(FullStackCollection))]
public sealed class AdminUploadTests(FullStackFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 10, 25, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task An_upload_becomes_a_photo_at_the_position_it_reserved()
    {
        await using var database = fixture.Postgres.CreateContext();
        var harness = Create(database);
        var collection = await CreateCollection(database);

        var begun = await harness.Commands.BeginAsync(
            collection.Id,
            new BeginUpload("good.jpg", CreateJpeg(1600, 1000).Length),
            default);

        Assert.True(begun.Ok);

        await PutAsync(harness.ApiStore, begun.Value!.Key, CreateJpeg(1600, 1000));

        var completed = await harness.Commands.CompleteAsync(begun.Value.UploadId, default);
        Assert.True(completed.Ok);
        Assert.Equal("Queued", completed.Value!.Status);
        Assert.Contains(begun.Value.UploadId, harness.Queue.Published.Select(message => message.UploadId));

        await harness.ProcessAsync(begun.Value.UploadId);

        await using var read = fixture.Postgres.CreateContext();
        var upload = await read.Uploads.SingleAsync(candidate => candidate.Id == begun.Value.UploadId);
        var photo = await read.Photos.SingleAsync(candidate => candidate.CollectionId == collection.Id);
        var embedding = await read.PhotoEmbeddings.SingleAsync(candidate => candidate.PhotoId == photo.Id);

        Assert.Equal(UploadStatus.Succeeded, upload.Status);
        Assert.Equal("cohere/embed-5-fast", embedding.ModelId);
        Assert.Equal(1536, embedding.Value.ToArray().Length);
        Assert.Equal(1, embedding.Value.ToArray()[0]);
        Assert.Equal(photo.Id, upload.PhotoId);
        Assert.Equal(0, photo.Position);
        Assert.Equal(1600, photo.Width);
        Assert.Equal(new[] { 320, 640, 1280 }, DerivativeWidths.For(photo.Width));

        Assert.True(await harness.ApiStore.ExistsAsync(
            ObjectBucket.Public,
            DerivativeKeys.For(photo.OriginalSha256, new WorkerApp.RenderedDerivative(320, DerivativeFormat.Jpeg, [])),
            default));

        // The browser hears about it through the status queue, not the row.
        Assert.Contains(
            harness.Status.Published,
            view => view.Id == begun.Value.UploadId && view.Status == "Succeeded");
    }

    [Fact]
    public async Task An_answer_that_arrives_twice_creates_one_photo()
    {
        await using var database = fixture.Postgres.CreateContext();
        var harness = Create(database);
        var collection = await CreateCollection(database);

        var begun = await harness.Commands.BeginAsync(
            collection.Id, new BeginUpload("twice.jpg", CreateJpeg(900, 700).Length), default);

        await PutAsync(harness.ApiStore, begun.Value!.Key, CreateJpeg(900, 700));
        await harness.Commands.CompleteAsync(begun.Value.UploadId, default);
        await harness.ProcessAsync(begun.Value.UploadId);

        // The queue is at-least-once: the API must treat a redelivered answer as
        // a no-op rather than a second insert.
        await harness.ApplyAsync(harness.Results.Published.OfType<PhotoProcessed>().Single());

        await using var read = fixture.Postgres.CreateContext();
        var photoId = await read.Uploads
            .Where(upload => upload.Id == begun.Value.UploadId)
            .Select(upload => upload.PhotoId)
            .SingleAsync();
        Assert.Equal(1, await read.Photos.CountAsync(photo => photo.CollectionId == collection.Id));
        Assert.Equal(1, await read.PhotoEmbeddings.CountAsync(embedding => embedding.PhotoId == photoId));
    }

    [Fact]
    public async Task Terminal_provider_failure_rejects_and_removes_processing_artifacts_idempotently()
    {
        await using var database = fixture.Postgres.CreateContext();
        var embeddings = new FailingEmbeddingProvider();
        var harness = Create(database, embeddings);
        var collection = await CreateCollection(database);
        var bytes = CreateJpeg(1600, 1000, MagickColors.OrangeRed);
        var begun = await harness.Commands.BeginAsync(
            collection.Id,
            new BeginUpload("provider-failure.jpg", bytes.Length),
            default);

        await PutAsync(harness.ApiStore, begun.Value!.Key, bytes);
        await harness.Commands.CompleteAsync(begun.Value.UploadId, default);
        await harness.ProcessAsync(begun.Value.UploadId);

        await using var read = fixture.Postgres.CreateContext();
        var upload = await read.Uploads.SingleAsync(candidate => candidate.Id == begun.Value.UploadId);
        Assert.Equal(UploadStatus.Rejected, upload.Status);
        Assert.Equal(UploadRejection.ProcessingFailed, upload.Rejection);
        Assert.Equal("provider unavailable", upload.Failure);
        Assert.False(await read.Photos.AnyAsync(photo => photo.CollectionId == collection.Id));
        Assert.False(await read.PhotoEmbeddings.AnyAsync(embedding => embedding.PhotoId == upload.PhotoId));
        await AssertProcessingArtifactsRemoved(harness, begun.Value.Key, bytes);

        var rejected = harness.Results.Published.OfType<UploadRejected>().Single();
        await harness.ApplyAsync(rejected);
        await harness.ApplyAsync(rejected);
        await AssertProcessingArtifactsRemoved(harness, begun.Value.Key, bytes);
    }

    [Fact]
    public async Task Partial_derivative_failure_cleans_every_attempt_and_a_late_retry_keeps_the_original_failure()
    {
        await using var database = fixture.Postgres.CreateContext();
        var workerStore = new WorkerStorage.S3ObjectStore(Options.Create(fixture.Seaweed.WorkerOptions));
        var failingStore = new FailAfterPutsObjectStore(workerStore, successfulPuts: 2);
        var harness = Create(database, pipelineStore: failingStore);
        var collection = await CreateCollection(database);
        var bytes = CreateJpeg(1600, 1000, MagickColors.MediumOrchid);
        var begun = await harness.Commands.BeginAsync(
            collection.Id,
            new BeginUpload("partial-ladder.jpg", bytes.Length),
            default);

        await PutAsync(harness.ApiStore, begun.Value!.Key, bytes);
        await harness.Commands.CompleteAsync(begun.Value.UploadId, default);
        await harness.ProcessAsync(begun.Value.UploadId);

        Assert.Equal(3, failingStore.PutAttempts);
        await AssertProcessingArtifactsRemoved(harness, begun.Value.Key, bytes);

        await using var firstRead = fixture.Postgres.CreateContext();
        var rejected = await firstRead.Uploads.SingleAsync(candidate => candidate.Id == begun.Value.UploadId);
        Assert.Equal(UploadRejection.ProcessingFailed, rejected.Rejection);
        Assert.Equal("derivative write failed", rejected.Failure);

        await harness.ProcessAsync(begun.Value.UploadId);

        await using var secondRead = fixture.Postgres.CreateContext();
        var lateRetry = await secondRead.Uploads.SingleAsync(candidate => candidate.Id == begun.Value.UploadId);
        Assert.Equal(UploadRejection.ProcessingFailed, lateRetry.Rejection);
        Assert.Equal("derivative write failed", lateRetry.Failure);
        await AssertProcessingArtifactsRemoved(harness, begun.Value.Key, bytes);
    }

    [Fact]
    public async Task Failed_duplicate_content_keeps_derivatives_used_by_a_published_photo()
    {
        await using var database = fixture.Postgres.CreateContext();
        var collection = await CreateCollection(database);
        var bytes = CreateJpeg(1200, 800);
        var firstHarness = Create(database);
        var first = await firstHarness.Commands.BeginAsync(
            collection.Id,
            new BeginUpload("published.jpg", bytes.Length),
            default);
        await PutAsync(firstHarness.ApiStore, first.Value!.Key, bytes);
        await firstHarness.Commands.CompleteAsync(first.Value.UploadId, default);
        await firstHarness.ProcessAsync(first.Value.UploadId);

        var failingHarness = Create(database, new FailingEmbeddingProvider());
        var second = await failingHarness.Commands.BeginAsync(
            collection.Id,
            new BeginUpload("failed-duplicate.jpg", bytes.Length),
            default);
        await PutAsync(failingHarness.ApiStore, second.Value!.Key, bytes);
        await failingHarness.Commands.CompleteAsync(second.Value.UploadId, default);
        await failingHarness.ProcessAsync(second.Value.UploadId);

        var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var sharedKey = DerivativeKeys.For(
            sha256,
            new WorkerApp.RenderedDerivative(320, DerivativeFormat.Jpeg, []));
        Assert.False(await failingHarness.ApiStore.ExistsAsync(ObjectBucket.Private, second.Value.Key, default));
        Assert.True(await failingHarness.ApiStore.ExistsAsync(ObjectBucket.Public, sharedKey, default));
        await using var read = fixture.Postgres.CreateContext();
        Assert.Equal(1, await read.Photos.CountAsync(photo => photo.CollectionId == collection.Id));
    }

    [Fact]
    public async Task Failed_upload_preserves_derivatives_for_an_in_flight_identical_upload()
    {
        await using var database = fixture.Postgres.CreateContext();
        var collection = await CreateCollection(database);
        var bytes = CreateJpeg(1200, 800, MagickColors.DarkCyan);
        var failingHarness = Create(database, new FailingEmbeddingProvider());
        var succeedingHarness = Create(database);

        var failed = await failingHarness.Commands.BeginAsync(
            collection.Id,
            new BeginUpload("failed-in-flight.jpg", bytes.Length),
            default);
        await PutAsync(failingHarness.ApiStore, failed.Value!.Key, bytes);
        await failingHarness.Commands.CompleteAsync(failed.Value.UploadId, default);

        var accepted = await succeedingHarness.Commands.BeginAsync(
            collection.Id,
            new BeginUpload("accepted-in-flight.jpg", bytes.Length),
            default);
        await PutAsync(succeedingHarness.ApiStore, accepted.Value!.Key, bytes);
        await succeedingHarness.Commands.CompleteAsync(accepted.Value.UploadId, default);

        await failingHarness.ProcessAsync(failed.Value.UploadId);

        var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var sharedKey = DerivativeKeys.For(
            sha256,
            new WorkerApp.RenderedDerivative(320, DerivativeFormat.Jpeg, []));
        Assert.True(await succeedingHarness.ApiStore.ExistsAsync(ObjectBucket.Public, sharedKey, default));

        await succeedingHarness.ProcessAsync(accepted.Value.UploadId);

        Assert.True(await succeedingHarness.ApiStore.ExistsAsync(ObjectBucket.Public, sharedKey, default));
        await using var read = fixture.Postgres.CreateContext();
        Assert.Equal(1, await read.Photos.CountAsync(photo => photo.CollectionId == collection.Id));
    }

    [Fact]
    public async Task Concurrent_success_and_cleanup_share_one_content_ownership_decision()
    {
        await using var database = fixture.Postgres.CreateContext();
        var collection = await CreateCollection(database);
        var bytes = CreateJpeg(1200, 800, MagickColors.DarkGoldenrod);
        var succeedingHarness = Create(database);
        var failingHarness = Create(database, new FailingEmbeddingProvider());

        var accepted = await succeedingHarness.Commands.BeginAsync(
            collection.Id,
            new BeginUpload("accepted-race.jpg", bytes.Length),
            default);
        await PutAsync(succeedingHarness.ApiStore, accepted.Value!.Key, bytes);
        await succeedingHarness.Commands.CompleteAsync(accepted.Value.UploadId, default);
        await succeedingHarness.Worker.Handle(succeedingHarness.Command(accepted.Value.UploadId), default);
        var processed = succeedingHarness.Results.Published.OfType<PhotoProcessed>().Single();

        var failed = await failingHarness.Commands.BeginAsync(
            collection.Id,
            new BeginUpload("failed-race.jpg", bytes.Length),
            default);
        await PutAsync(failingHarness.ApiStore, failed.Value!.Key, bytes);
        await failingHarness.Commands.CompleteAsync(failed.Value.UploadId, default);
        var failure = await Record.ExceptionAsync(() =>
            failingHarness.Worker.Handle(failingHarness.Command(failed.Value.UploadId), default));
        var rejected = ProcessingFailure.Reject(failingHarness.Command(failed.Value.UploadId), failure!);

        await using var blocker = fixture.Postgres.CreateContext();
        await using var blockingTransaction = await blocker.Database.BeginTransactionAsync();
        await ProcessingArtifactCleanup.AcquireAsync(blocker, default);

        var completing = succeedingHarness.Api.Handle(processed, default);
        var cleaning = failingHarness.Api.Handle(rejected, default);
        await Task.Delay(100);
        Assert.False(completing.IsCompleted);
        Assert.False(cleaning.IsCompleted);

        await blockingTransaction.CommitAsync();
        await Task.WhenAll(completing, cleaning);

        var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var sharedKey = DerivativeKeys.For(
            sha256,
            new WorkerApp.RenderedDerivative(320, DerivativeFormat.Jpeg, []));
        Assert.True(await succeedingHarness.ApiStore.ExistsAsync(ObjectBucket.Public, sharedKey, default));
        await using var read = fixture.Postgres.CreateContext();
        var acceptedUpload = await read.Uploads.SingleAsync(upload => upload.Id == accepted.Value.UploadId);
        Assert.Equal(UploadStatus.Succeeded, acceptedUpload.Status);
    }

    [Fact]
    public async Task Same_upload_never_becomes_successful_after_terminal_cleanup_or_rejected_after_success()
    {
        await using var database = fixture.Postgres.CreateContext();
        var collection = await CreateCollection(database);
        var bytes = CreateJpeg(1200, 800, MagickColors.DarkKhaki);
        var succeedingHarness = Create(database);
        var failingHarness = Create(database, new FailingEmbeddingProvider());
        var begun = await succeedingHarness.Commands.BeginAsync(
            collection.Id,
            new BeginUpload("same-upload-race.jpg", bytes.Length),
            default);
        await PutAsync(succeedingHarness.ApiStore, begun.Value!.Key, bytes);
        await succeedingHarness.Commands.CompleteAsync(begun.Value.UploadId, default);

        var command = succeedingHarness.Command(begun.Value.UploadId);
        await succeedingHarness.Worker.Handle(command, default);
        var processed = succeedingHarness.Results.Published.OfType<PhotoProcessed>().Single();
        var failure = await Record.ExceptionAsync(() => failingHarness.Worker.Handle(command, default));
        var rejected = ProcessingFailure.Reject(command, failure!);

        await using var blocker = fixture.Postgres.CreateContext();
        await using var blockingTransaction = await blocker.Database.BeginTransactionAsync();
        await ProcessingArtifactCleanup.AcquireAsync(blocker, default);
        var cleaning = failingHarness.Api.Handle(rejected, default);
        var completing = succeedingHarness.Api.Handle(processed, default);
        await Task.Delay(100);
        await blockingTransaction.CommitAsync();
        await Task.WhenAll(cleaning, completing);

        await using var read = fixture.Postgres.CreateContext();
        var upload = await read.Uploads.SingleAsync(candidate => candidate.Id == begun.Value.UploadId);
        var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var derivativeKey = DerivativeKeys.For(
            sha256,
            new WorkerApp.RenderedDerivative(320, DerivativeFormat.Jpeg, []));

        if (upload.Status == UploadStatus.Succeeded)
        {
            var photo = await read.Photos.SingleAsync(candidate => candidate.Id == upload.PhotoId);
            Assert.Single(await read.PhotoEmbeddings.Where(embedding => embedding.PhotoId == photo.Id).ToListAsync());
            Assert.True(await succeedingHarness.ApiStore.ExistsAsync(ObjectBucket.Private, begun.Value.Key, default));
            Assert.True(await succeedingHarness.ApiStore.ExistsAsync(ObjectBucket.Public, derivativeKey, default));
        }
        else
        {
            Assert.Equal(UploadStatus.Rejected, upload.Status);
            Assert.False(await read.Photos.AnyAsync(photo => photo.Id == upload.PhotoId));
            Assert.False(await read.PhotoEmbeddings.AnyAsync(embedding => embedding.PhotoId == upload.PhotoId));
            Assert.False(await succeedingHarness.ApiStore.ExistsAsync(ObjectBucket.Private, begun.Value.Key, default));
            Assert.False(await succeedingHarness.ApiStore.ExistsAsync(ObjectBucket.Public, derivativeKey, default));
        }
    }

    private static async Task AssertProcessingArtifactsRemoved(Harness harness, string originalKey, byte[] original)
    {
        Assert.False(await harness.ApiStore.ExistsAsync(ObjectBucket.Private, originalKey, default));
        var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(original));
        foreach (var width in UploadPolicy.Ladder)
        {
            foreach (var format in UploadPolicy.Formats)
            {
                var key = DerivativeKeys.For(sha256, new WorkerApp.RenderedDerivative(width, format, []));
                Assert.False(await harness.ApiStore.ExistsAsync(ObjectBucket.Public, key, default), key);
            }
        }
    }

    [Fact]
    public async Task A_presigned_object_that_is_not_an_image_is_rejected_and_deleted()
    {
        await using var database = fixture.Postgres.CreateContext();
        var harness = Create(database);
        var collection = await CreateCollection(database);

        var bytes = "definitely not a photograph"u8.ToArray();
        var begun = await harness.Commands.BeginAsync(
            collection.Id,
            new BeginUpload("notes.txt", bytes.Length),
            default);

        await PutAsync(harness.ApiStore, begun.Value!.Key, bytes);
        await harness.Commands.CompleteAsync(begun.Value.UploadId, default);
        await harness.ProcessAsync(begun.Value.UploadId);

        await using var read = fixture.Postgres.CreateContext();
        var upload = await read.Uploads.SingleAsync(candidate => candidate.Id == begun.Value.UploadId);

        Assert.Equal(UploadStatus.Rejected, upload.Status);
        Assert.Equal(UploadRejection.UnsupportedFormat, upload.Rejection);
        Assert.Contains(
            harness.Status.Published,
            view => view.Id == begun.Value.UploadId && view.Rejection == nameof(UploadRejection.UnsupportedFormat));
        Assert.False(await harness.ApiStore.ExistsAsync(ObjectBucket.Private, begun.Value.Key, default));
        Assert.False(await read.Photos.AnyAsync(photo => photo.CollectionId == collection.Id));
    }

    [Fact]
    public async Task An_upload_whose_bytes_vanished_is_rejected_as_missing()
    {
        await using var database = fixture.Postgres.CreateContext();
        var harness = Create(database);
        var collection = await CreateCollection(database);

        var begun = await harness.Commands.BeginAsync(
            collection.Id, new BeginUpload("gone.jpg", CreateJpeg(800, 600).Length), default);

        await PutAsync(harness.ApiStore, begun.Value!.Key, CreateJpeg(800, 600));
        await harness.Commands.CompleteAsync(begun.Value.UploadId, default);
        await harness.ApiStore.DeleteAsync(ObjectBucket.Private, begun.Value.Key, default);

        await harness.ProcessAsync(begun.Value.UploadId);

        await using var read = fixture.Postgres.CreateContext();
        var upload = await read.Uploads.SingleAsync(candidate => candidate.Id == begun.Value.UploadId);

        Assert.Equal(UploadStatus.Rejected, upload.Status);
        Assert.Equal(UploadRejection.MissingBytes, upload.Rejection);
    }

    [Fact]
    public async Task Completing_before_the_bytes_arrive_is_a_conflict()
    {
        await using var database = fixture.Postgres.CreateContext();
        var harness = Create(database);
        var collection = await CreateCollection(database);

        var begun = await harness.Commands.BeginAsync(
            collection.Id,
            new BeginUpload("missing.jpg", 10),
            default);

        var completed = await harness.Commands.CompleteAsync(begun.Value!.UploadId, default);

        Assert.False(completed.Ok);
        Assert.Equal(AdminError.NotUploaded, completed.Error);
        Assert.Empty(harness.Queue.Published);
    }

    [Fact]
    public async Task Two_uploads_keep_the_order_they_were_started_in()
    {
        await using var database = fixture.Postgres.CreateContext();
        var harness = Create(database);
        var collection = await CreateCollection(database);

        var first = await harness.Commands.BeginAsync(
            collection.Id, new BeginUpload("first.jpg", 1), default);
        var second = await harness.Commands.BeginAsync(
            collection.Id, new BeginUpload("second.jpg", 1), default);

        await PutAsync(harness.ApiStore, first.Value!.Key, CreateJpeg(800, 600));
        await PutAsync(harness.ApiStore, second.Value!.Key, CreateJpeg(800, 600));

        await harness.Commands.CompleteAsync(first.Value.UploadId, default);
        await harness.Commands.CompleteAsync(second.Value.UploadId, default);

        // Processed in the opposite order to prove position is not arrival order.
        await harness.ProcessAsync(second.Value.UploadId);
        await harness.ProcessAsync(first.Value.UploadId);

        await using var read = fixture.Postgres.CreateContext();
        var photos = await read.Photos
            .Where(photo => photo.CollectionId == collection.Id)
            .OrderBy(photo => photo.Position)
            .ToListAsync();

        var uploads = await read.Uploads
            .ToDictionaryAsync(upload => upload.Id, upload => upload.PhotoId);

        Assert.Equal(2, photos.Count);
        Assert.Equal(uploads[first.Value.UploadId], photos[0].Id);
        Assert.Equal(uploads[second.Value.UploadId], photos[1].Id);
    }

    [Fact]
    public async Task Uploading_to_a_missing_collection_is_a_404()
    {
        await using var database = fixture.Postgres.CreateContext();
        var harness = Create(database);

        var begun = await harness.Commands.BeginAsync(
            "01J0000000000000000000000",
            new BeginUpload("x.jpg", 3),
            default);

        Assert.False(begun.Ok);
        Assert.Equal(AdminError.NotFound, begun.Error);
    }

    [Fact]
    public async Task An_upload_over_the_size_limit_is_refused_before_any_row_is_written()
    {
        await using var database = fixture.Postgres.CreateContext();
        var harness = Create(database);
        var collection = await CreateCollection(database);

        var begun = await harness.Commands.BeginAsync(
            collection.Id,
            new BeginUpload("huge.jpg", UploadPolicy.MaxBytes + 1),
            default);

        Assert.False(begun.Ok);
        Assert.Equal(AdminError.InvalidUpload, begun.Error);
        Assert.False(await database.Uploads.AnyAsync(upload => upload.CollectionId == collection.Id));
    }

    private static async Task<Collection> CreateCollection(GalleryDbContext database)
    {
        var slug = $"upload-{Ulid.NewUlid().ToString()[..10].ToLowerInvariant()}";
        var collection = Collection.Create("Upload", slug, Now);

        database.Collections.Add(collection);
        await database.SaveChangesAsync();

        return collection;
    }

    private async Task PutAsync(ApiStorage.S3ObjectStore store, string key, byte[] bytes) =>
        await store.PutAsync(
            ObjectBucket.Private,
            key,
            new MemoryStream(bytes),
            "application/octet-stream",
            cacheControl: null,
            default);

    private Harness Create(
        GalleryDbContext database,
        IEmbeddingProvider? embeddings = null,
        WorkerApp.IObjectStore? pipelineStore = null)
    {
        var apiStore = new ApiStorage.S3ObjectStore(Options.Create(fixture.Seaweed.Options));
        var workerStore = new WorkerStorage.S3ObjectStore(Options.Create(fixture.Seaweed.WorkerOptions));
        var queue = new RecordingQueue();
        var results = new RecordingResults();
        var status = new RecordingStatus();

        return new Harness(
            new UploadCommands(
                database,
                apiStore,
                queue,
                status,
                Options.Create(fixture.Seaweed.Options),
                TimeProvider.System),
            new ProcessUploadHandler(
                workerStore,
                new UploadPipeline(
                    pipelineStore ?? workerStore,
                    new WorkerStorage.MagickImageProcessor(),
                    new WorkerStorage.FileSignaturesImageFormatDetector(),
                    embeddings ?? new DeterministicEmbeddingProvider(new EmbeddingOptions
                    {
                        Provider = EmbeddingOptions.Deterministic,
                    })),
                results),
            new UploadResultHandler(
                new TestContextFactory(fixture.Postgres.CreateContext),
                status,
                TimeProvider.System,
                Options.Create(new EmbeddingOptions()),
                new ProcessingArtifactCleanup(
                    new ProcessingArtifactCleaner(apiStore),
                    NullLogger<ProcessingArtifactCleanup>.Instance)),
            queue,
            results,
            status,
            apiStore,
            workerStore);
    }

    private sealed class FailAfterPutsObjectStore(
        WorkerApp.IObjectStore inner,
        int successfulPuts) : WorkerApp.IObjectStore
    {
        private int _putAttempts;

        public int PutAttempts => _putAttempts;

        public async Task PutAsync(
            WorkerApp.ObjectBucket bucket,
            string key,
            Stream content,
            string contentType,
            string? cacheControl,
            CancellationToken cancellationToken)
        {
            var attempt = Interlocked.Increment(ref _putAttempts);
            if (attempt > successfulPuts)
            {
                throw new InvalidOperationException("derivative write failed");
            }

            await inner.PutAsync(bucket, key, content, contentType, cacheControl, cancellationToken);
        }

        public Task<bool> ExistsAsync(
            WorkerApp.ObjectBucket bucket,
            string key,
            CancellationToken cancellationToken) =>
            inner.ExistsAsync(bucket, key, cancellationToken);

        public Task<long> LengthAsync(
            WorkerApp.ObjectBucket bucket,
            string key,
            CancellationToken cancellationToken) =>
            inner.LengthAsync(bucket, key, cancellationToken);

        public Task<Stream> GetAsync(
            WorkerApp.ObjectBucket bucket,
            string key,
            CancellationToken cancellationToken) =>
            inner.GetAsync(bucket, key, cancellationToken);

        public Task DeleteAsync(
            WorkerApp.ObjectBucket bucket,
            string key,
            CancellationToken cancellationToken) =>
            inner.DeleteAsync(bucket, key, cancellationToken);

        public Task<string> PresignPutAsync(
            WorkerApp.ObjectBucket bucket,
            string key,
            TimeSpan lifetime,
            CancellationToken cancellationToken) =>
            inner.PresignPutAsync(bucket, key, lifetime, cancellationToken);
    }

    private sealed class FailingEmbeddingProvider : IEmbeddingProvider
    {
        public Task<EmbeddingResult> EmbedTextAsync(string query, CancellationToken cancellationToken) =>
            throw new EmbeddingProviderException("provider unavailable");

        public Task<EmbeddingResult> EmbedImageAsync(
            ReadOnlyMemory<byte> jpegDerivative,
            CancellationToken cancellationToken) =>
            throw new EmbeddingProviderException("provider unavailable");
    }

    private sealed class TestContextFactory(Func<GalleryDbContext> create) : IDbContextFactory<GalleryDbContext>
    {
        public GalleryDbContext CreateDbContext() => create();

        public Task<GalleryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(create());
    }

    private sealed record Harness(
        UploadCommands Commands,
        ProcessUploadHandler Worker,
        UploadResultHandler Api,
        RecordingQueue Queue,
        RecordingResults Results,
        RecordingStatus Status,
        ApiStorage.S3ObjectStore ApiStore,
        WorkerStorage.S3ObjectStore WorkerStore)
    {
        /// <summary>The command the API published for this upload.</summary>
        public ProcessUpload Command(string uploadId) =>
            Queue.Published.Single(message => message.UploadId == uploadId);

        /// <summary>
        /// One round trip: the worker answers the published command and the API
        /// applies every answer it produced, exactly as the two queues would.
        /// </summary>
        public async Task ProcessAsync(string uploadId)
        {
            Results.Published.Clear();
            try
            {
                await Worker.Handle(Command(uploadId), default);
            }
            catch (Exception exception)
            {
                Results.Published.Add(ProcessingFailure.Reject(Command(uploadId), exception));
            }

            foreach (var message in Results.Published.ToList())
            {
                await ApplyAsync(message);
            }
        }

        public async Task ApplyAsync(object message)
        {
            switch (message)
            {
                case PhotoProcessed processed:
                    await Api.Handle(processed, default);
                    break;
                case UploadRejected rejected:
                    await Api.Handle(rejected, default);
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected message {message.GetType().Name}.");
            }
        }
    }

    private sealed class RecordingStatus : IUploadStatusPublisher
    {
        public List<UploadView> Published { get; } = [];

        public Task PublishAsync(UploadView view, CancellationToken cancellationToken)
        {
            Published.Add(view);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingQueue : IUploadQueue
    {
        public List<ProcessUpload> Published { get; } = [];

        public Task PublishAsync(ProcessUpload message, CancellationToken cancellationToken)
        {
            Published.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingResults : IUploadResults
    {
        public List<object> Published { get; } = [];

        public Task PublishAsync(PhotoProcessed message, CancellationToken cancellationToken)
        {
            Published.Add(message);
            return Task.CompletedTask;
        }

        public Task PublishAsync(UploadRejected message, CancellationToken cancellationToken)
        {
            Published.Add(message);
            return Task.CompletedTask;
        }
    }

    private static byte[] CreateJpeg(int width, int height, MagickColor? color = null)
    {
        using var image = new MagickImage(color ?? MagickColors.DarkSlateBlue, (uint)width, (uint)height);
        return image.ToByteArray(MagickFormat.Jpeg);
    }
}
