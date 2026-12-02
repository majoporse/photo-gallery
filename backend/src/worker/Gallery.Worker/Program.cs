using Gallery.Contracts.Uploads;
using Gallery.Embeddings;
using Gallery.Worker.Application.Processing;
using Gallery.Worker.Application.Storage;
using Gallery.Worker.Infrastructure.Messaging;
using Gallery.Worker.Infrastructure.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Postgresql;

var builder = Host.CreateApplicationBuilder(args);

// A worker needs bytes and a queue. It must never need the admin password, the
// CORS origin, or a connection string for the gallery schema: rendering a JPEG
// is not an authenticated act, and the API owns the rows.
var connectionString = builder.Configuration.GetConnectionString("Gallery")
    ?? throw new InvalidOperationException("ConnectionStrings__Gallery is required.");

builder.Services.AddObjectStorage(builder.Configuration);
builder.Services.AddEmbeddings(builder.Configuration, builder.Environment.IsProduction());
// DI cannot supply the int on its own; the cap is a worker tuning knob.
var maxParallelRenders = builder.Configuration.GetValue("Uploads:MaxParallelRenders", 2);
builder.Services.AddSingleton(serviceProvider => new UploadPipeline(
    serviceProvider.GetRequiredService<IObjectStore>(),
    serviceProvider.GetRequiredService<IImageProcessor>(),
    serviceProvider.GetRequiredService<IImageFormatDetector>(),
    serviceProvider.GetRequiredService<IEmbeddingProvider>(),
    maxParallelRenders));
builder.Services.AddScoped<IUploadResults, WolverineUploadResults>();

builder.UseWolverine(options =>
{
    options.UseUploadQueues(connectionString);
    options.ListenToPostgresqlQueue(UploadQueues.Commands);

    // [WolverineHandler] marks a type, not an assembly: the handler lives in
    // Gallery.Worker.Application, so this host has to say the assembly exists.
    // The attribute and this line are the whole registration; there is no
    // naming convention to rename out from under the queue.
    options.Discovery.IncludeAssembly(typeof(ProcessUploadHandler).Assembly);
});

var host = builder.Build();
host.Services.GetRequiredService<EmbeddingOptions>()
    .Validate(builder.Environment.IsProduction(), requireApiKey: true);

await host.RunAsync();
