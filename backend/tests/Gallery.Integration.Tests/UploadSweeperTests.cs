using Gallery.Api.Uploads;
using Gallery.Application.Storage;
using Gallery.Application.Uploads;
using Gallery.Contracts.Uploads;
using Gallery.Domain.Collections;
using Gallery.Domain.Uploads;
using Gallery.Infrastructure.Uploads;
using Gallery.Persistence;
using Gallery.Policy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ApiStorage = Gallery.Infrastructure.Storage;

namespace Gallery.Integration.Tests;

[Collection(nameof(FullStackCollection))]
public sealed class UploadSweeperTests(FullStackFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 10, 25, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Exhausted_silence_rejects_and_removes_original_and_derivatives()
    {
        await using var database = fixture.Postgres.CreateContext();
        var collection = Collection.Create("Sweeper", $"sweeper-{Ulid.NewUlid().ToString()[..10].ToLowerInvariant()}", Now);
        database.Collections.Add(collection);
        var originalKey = $"{Ulid.NewUlid()}/silent.jpg";
        var upload = Upload.Create(collection.Id, Ulid.NewUlid().ToString(), "silent.jpg", originalKey, 1, 0, Now);
        upload.MarkUploaded(Now);
        upload.Queue(Now);
        upload.RecordFailure("first silence", Now.AddMinutes(1));
        upload.RecordFailure("second silence", Now.AddMinutes(2));
        database.Uploads.Add(upload);
        await database.SaveChangesAsync();

        var apiStore = new Gallery.Infrastructure.Storage.S3ObjectStore(Options.Create(fixture.Seaweed.Options));
        var original = new byte[] { 1, 2, 3 };
        var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(original));
        var derivativeKey = UploadPolicy.DerivativeKey(sha256, 320, DerivativeFormat.Jpeg);
        await Put(apiStore, ObjectBucket.Private, originalKey, original);
        await Put(apiStore, ObjectBucket.Public, derivativeKey, original);

        var status = new RecordingStatus();
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<GalleryDbContext>>(new TestContextFactory(fixture.Postgres.CreateContext));
        services.AddSingleton<IObjectStore>(apiStore);
        services.AddSingleton<IUploadQueue, RecordingQueue>();
        services.AddSingleton<IUploadStatusPublisher>(status);
        services.AddScoped<ProcessingArtifactCleaner>();
        services.AddScoped<ProcessingArtifactCleanup>();
        services.AddLogging();
        await using var provider = services.BuildServiceProvider();
        var clock = new SetTimeProvider(Now.AddMinutes(10));
        var sweeper = new UploadSweeper(
            provider.GetRequiredService<IServiceScopeFactory>(),
            clock,
            NullLogger<UploadSweeper>.Instance);

        await sweeper.StartAsync(CancellationToken.None);
        await WaitUntil(() => status.Published.Any(view => view.Id == upload.Id && view.Status == "Rejected"));
        await sweeper.StopAsync(CancellationToken.None);

        await using var read = fixture.Postgres.CreateContext();
        var rejected = await read.Uploads.SingleAsync(candidate => candidate.Id == upload.Id);
        Assert.Equal(UploadRejection.ProcessingFailed, rejected.Rejection);
        Assert.Equal("The worker did not report back in time.", rejected.Failure);
        Assert.False(await apiStore.ExistsAsync(ObjectBucket.Private, originalKey, default));
        Assert.False(await apiStore.ExistsAsync(ObjectBucket.Public, derivativeKey, default));
    }

    private static Task Put(ApiStorage.S3ObjectStore store, ObjectBucket bucket, string key, byte[] bytes) =>
        store.PutAsync(bucket, key, new MemoryStream(bytes), "application/octet-stream", null, default);

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    private sealed class SetTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class TestContextFactory(Func<GalleryDbContext> create) : IDbContextFactory<GalleryDbContext>
    {
        public GalleryDbContext CreateDbContext() => create();

        public Task<GalleryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(create());
    }

    private sealed class RecordingQueue : IUploadQueue
    {
        public Task PublishAsync(ProcessUpload message, CancellationToken cancellationToken) => Task.CompletedTask;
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
}
