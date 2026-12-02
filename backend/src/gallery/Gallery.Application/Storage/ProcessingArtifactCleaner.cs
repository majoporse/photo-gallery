using System.Security.Cryptography;
using Gallery.Policy;

namespace Gallery.Application.Storage;

public sealed record ProcessingArtifactFailure(ObjectBucket Bucket, string Key, Exception Exception);

public sealed class ProcessingArtifactCleaner(IObjectStore store)
{
    public async Task<IReadOnlyList<ProcessingArtifactFailure>> CleanupAsync(
        string originalKey,
        string? originalSha256,
        IReadOnlySet<string>? sharedPhotoHashes,
        IReadOnlyCollection<string> inFlightOriginalKeys,
        CancellationToken cancellationToken)
    {
        var failures = new List<ProcessingArtifactFailure>();
        originalSha256 ??= await TryFindHash(originalKey, failures, cancellationToken);
        if (failures.Count > 0)
        {
            return failures;
        }

        var sharedHashes = sharedPhotoHashes is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(sharedPhotoHashes, StringComparer.Ordinal);
        foreach (var key in inFlightOriginalKeys)
        {
            var hash = await TryFindHash(key, failures, cancellationToken);
            if (failures.Count > 0)
            {
                return failures;
            }

            if (hash is not null)
            {
                sharedHashes.Add(hash);
            }
        }

        if (originalSha256 is not null && !sharedHashes.Contains(originalSha256))
        {
            foreach (var width in UploadPolicy.Ladder)
            {
                foreach (var format in UploadPolicy.Formats)
                {
                    await TryDelete(
                        ObjectBucket.Public,
                        UploadPolicy.DerivativeKey(originalSha256, width, format),
                        failures,
                        cancellationToken);
                }
            }
        }

        await TryDelete(ObjectBucket.Private, originalKey, failures, cancellationToken);
        return failures;
    }

    private async Task<string?> TryFindHash(
        string originalKey,
        List<ProcessingArtifactFailure> failures,
        CancellationToken cancellationToken)
    {
        try
        {
            var length = await store.LengthAsync(ObjectBucket.Private, originalKey, cancellationToken);
            if (length > UploadPolicy.MaxBytes)
            {
                return null;
            }

            await using var content = await store.GetAsync(ObjectBucket.Private, originalKey, cancellationToken);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(content, cancellationToken));
        }
        catch (ObjectNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            failures.Add(new ProcessingArtifactFailure(ObjectBucket.Private, originalKey, exception));
            return null;
        }
    }

    private async Task TryDelete(
        ObjectBucket bucket,
        string key,
        List<ProcessingArtifactFailure> failures,
        CancellationToken cancellationToken)
    {
        try
        {
            await store.DeleteAsync(bucket, key, cancellationToken);
        }
        catch (ObjectNotFoundException)
        {
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            failures.Add(new ProcessingArtifactFailure(bucket, key, exception));
        }
    }
}
