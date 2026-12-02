using System.Collections.Concurrent;
using Gallery.Contracts.Uploads;
using Gallery.Domain.Uploads;
using Gallery.Embeddings;
using Gallery.Worker.Application.Processing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Postgresql;
using WorkerTransport = Gallery.Worker.Infrastructure.Messaging.UploadTransport;

namespace Gallery.Integration.Tests;

[Collection(nameof(PostgresCollection))]
public sealed class WolverineRetryTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Provider_failure_uses_the_retry_budget_before_terminal_compensation()
    {
        var uploadId = Ulid.NewUlid().ToString();
        const string originalSha256 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var attempts = new RetryAttempts();
        var rejections = new RetryRejections();
        var connectionString = fixture.ConnectionString;
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(attempts);
        builder.Services.AddSingleton(rejections);
        builder.UseWolverine(options =>
        {
            WorkerTransport.UseUploadQueues(options, connectionString);
            options.PublishMessage<ProcessUpload>().ToPostgresqlQueue(UploadQueues.Commands);
            options.ListenToPostgresqlQueue(UploadQueues.Commands);
            options.ListenToPostgresqlQueue(UploadQueues.Results);
            options.Discovery.IncludeAssembly(typeof(WolverineRetryTests).Assembly);
        });
        using var host = builder.Build();
        await host.StartAsync();

        try
        {
            await host.Services.GetRequiredService<IMessageBus>().PublishAsync(
                new ProcessUpload(uploadId, Ulid.NewUlid().ToString(), "original.jpg", "provider.jpg"));
            var rejection = await WaitForRejection(rejections, uploadId);

            Assert.Equal(RejectionReason.ProcessingFailed, rejection.Reason);
            Assert.Equal("provider unavailable after retries", rejection.Detail);
            Assert.Equal(originalSha256, rejection.OriginalSha256);
            Assert.Equal(4, attempts.CountFor(uploadId));
        }
        finally
        {
            await host.StopAsync();
        }
    }

    private static async Task<UploadRejected> WaitForRejection(RetryRejections rejections, string uploadId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (true)
        {
            if (rejections.Messages.SingleOrDefault(message => message.UploadId == uploadId) is { } rejection)
            {
                return rejection;
            }

            await Task.Delay(100, timeout.Token);
        }
    }
}

public sealed class RetryAttempts
{
    private readonly ConcurrentDictionary<string, int> _attempts = new(StringComparer.Ordinal);

    public void Record(string uploadId) => _attempts.AddOrUpdate(uploadId, 1, (_, count) => count + 1);

    public int CountFor(string uploadId) => _attempts.GetValueOrDefault(uploadId);
}

public sealed class RetryRejections
{
    public ConcurrentBag<UploadRejected> Messages { get; } = [];
}

[WolverineHandler]
public sealed class AlwaysFailingProcessUploadHandler(RetryAttempts attempts)
{
    public void Handle(ProcessUpload message)
    {
        attempts.Record(message.UploadId);
        var exception = new EmbeddingProviderException("provider unavailable after retries");
        ProcessingFailure.Tag(exception, new string('a', 64));
        throw exception;
    }
}

[WolverineHandler]
public sealed class RecordUploadRejectedHandler(RetryRejections rejections)
{
    public void Handle(UploadRejected message) => rejections.Messages.Add(message);
}
